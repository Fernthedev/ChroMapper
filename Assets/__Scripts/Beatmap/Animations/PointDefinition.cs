using System;
using Beatmap.Base;
using Beatmap.Base.Customs;
using SimpleJSON;
using TracksRs;
using TracksRs.Unity;
using UnityEngine;

namespace Beatmap.Animations
{
    public interface IPointDefinition
    {
        public struct UntypedParams
        {
            public string Key;
            public bool Overwrite;
            public JSONNode Points;
            public string Easing;
            public float Time;
            public float Transition;
            public float Duration;
            public float TimeBegin;
            public float TimeEnd;
            public int Repeat;
            internal int PreparedIndex;
            internal int PreparedLength;
            internal BaseObject LogSource;
        }
    }

    // A set of points outside any event, evaluated by tracks-rs: an object's own `animation` property.
    // AnimateTrack and AssignPathAnimation points live in the engine's timeline instead (see TracksEngine).
    //
    // tracks-rs parses and samples the points: per-point easings, splineCatmullRom, lerpHSV, modifiers and
    // base providers ("baseHeadPosition", swizzles, ".s" smoothing), following Heck. This class maps a beat to the
    // points' own time over [TimeBegin, TimeEnd].
    public class PointDefinition<T> : IPointDefinition, IComparable<PointDefinition<T>>
        where T : struct
    {
        private const string LinearEasingKey = "easeLinear";

        public BaseCustomEvent Source;

        public float StartTime { get; private set; }

        // For AnimateTrack
        public float Duration;

        // For AssignPathAnimation
        public float Transition;
        public Func<float, float> Easing;

        // Point times are authored in [0, 1] and stretched over [timeBegin, timeEnd]. A zero timeEnd means the
        // caller samples with the points' own time.
        private readonly float timeBegin;
        private readonly float timeEnd;
        private readonly BasePointDefinition native;
        private readonly float lastPointTime;

        // Legacy signature, kept for the callers that pass a value parser: tracks-rs decodes the points by T.
        public delegate T Parser(JSONArray data, ref int i);

        // Lookup key only, contains no animation points.
        public PointDefinition(float start)
        {
            StartTime = start;
        }

        public PointDefinition(
            Parser parser,
            IPointDefinition.UntypedParams p,
            BaseCustomEvent source)
        {
            Source = source;
            StartTime = p.Time;
            Transition = p.Transition;
            Duration = p.Duration;
            timeBegin = p.TimeBegin;
            timeEnd = p.TimeEnd;
            // Use Heck's curve variants for event easing, including Back, Bounce, Elastic, and Expo.
            Easing = global::Easing.HeckNamed(p.Easing ?? LinearEasingKey);

            var data = ResolvePointsNode(p);
            if (data == null || data.Count == 0)
                return;

            try
            {
                native = BasePointDefinition.Parse(data.ToString(), PointValueType<T>.Type, BaseProviderManager.Context);
            }
            catch (TracksException e)
            {
                Debug.LogError($"Points for [{typeof(T).Name}] could not be parsed and were skipped: {e.Message} "
                    + new AnimationLogContext(p, source).Describe());
                return;
            }

            PointCount = (int)native.Count;
            HasBaseProvider = native.HasBaseProvider;
            lastPointTime = ResolveTime(LastPointRawTime(data));
        }

        public int PointCount { get; }

        internal bool HasBaseProvider { get; }
        internal bool ReadsLivePose => HasBaseProvider && (typeof(T) == typeof(Vector3) || typeof(T) == typeof(Quaternion));
        internal bool IsConstant => PointCount == 1 && !HasBaseProvider;

        internal float SettledTime
        {
            get
            {
                var end = Mathf.Max(StartTime + Duration, StartTime + Transition);
                return PointCount > 0 ? Mathf.Max(end, lastPointTime) : end;
            }
        }

        // TODO(tracks-rs): batch these. Each object with its own animation samples every property separately, one
        // native call each per frame. Gather a frame's (definition, time) samples and evaluate them in one call.
        public T Interpolate(float time)
        {
            if (PointCount == 0)
                return default;

            // Base values are written and smoothed once per frame, before the first read.
            if (HasBaseProvider)
                BaseProviderManager.Tick();

            return PointValueType<T>.FromTracks(native.Interpolate(ToPointTime(time), BaseProviderManager.Context));
        }

        public int CompareTo(PointDefinition<T> other) => StartTime.CompareTo(other.StartTime);

        // The inverse of ResolveTime: the beat that the timeline samples, as the points' own time.
        private float ToPointTime(float time)
        {
            if (timeEnd == 0f)
                return time;

            var span = timeEnd - timeBegin;
            if (span != 0f)
                return (time - timeBegin) / span;

            // Every point sits at timeBegin: before it the first point holds, from it the last.
            return time >= timeBegin ? float.MaxValue : float.MinValue;
        }

        private float ResolveTime(float rawTime) =>
            timeEnd == 0f ? rawTime : Mathf.LerpUnclamped(timeBegin, timeEnd, rawTime);

        private static JSONArray ResolvePointsNode(IPointDefinition.UntypedParams p)
        {
            switch (p.Points)
            {
                case JSONArray arr:
                    return arr;
                case JSONString named:
                    return BeatSaberSongContainer.Instance.Map.PointDefinitions.TryGetValue(named.Value, out var definition)
                        ? definition.AsArray
                        : null;
                default:
                    return null;
            }
        }

        // The last point's authored time, for SettledTime. A point's time is its value count plus one; the
        // single-point shorthand ([x, y, z]) and points made only of base providers have none and sit at zero.
        private static float LastPointRawTime(JSONArray data)
        {
            if (!data[0].IsArray)
                return 0f;

            var row = data[data.Count - 1].AsArray;
            var numbers = 0;
            var last = 0f;
            var hasProvider = false;
            for (var i = 0; i < row.Count; i++)
            {
                var item = row[i];
                if (item is JSONNumber)
                {
                    numbers++;
                    last = item.AsFloat;
                }
                else if (item is JSONString && item.Value.StartsWith("base", StringComparison.Ordinal))
                {
                    hasProvider = true;
                }
            }

            if (hasProvider)
                return row.Count > 0 && row[row.Count - 1] is JSONNumber ? last : 0f;

            return numbers == PointValueType<T>.Dimension + 1 ? last : 0f;
        }
    }

    // Maps a point value type to its tracks-rs type and converts results without boxing.
    internal static class PointValueType<T>
        where T : struct
    {
        internal static readonly TracksValueType Type;
        internal static readonly int Dimension;
        internal static readonly Func<TracksValue, T> FromTracks;

        static PointValueType()
        {
            if (typeof(T) == typeof(float))
            {
                Type = TracksValueType.Float;
                Dimension = 1;
                FromTracks = (Func<TracksValue, T>)(object)new Func<TracksValue, float>(static v => v.AsFloat());
            }
            else if (typeof(T) == typeof(Vector3))
            {
                Type = TracksValueType.Vector3;
                Dimension = 3;
                FromTracks = (Func<TracksValue, T>)(object)new Func<TracksValue, Vector3>(static v => v.AsVector3().ToUnity());
            }
            else if (typeof(T) == typeof(Quaternion))
            {
                // Authored as Euler angles; tracks-rs converts and interpolates them as rotations.
                Type = TracksValueType.Quaternion;
                Dimension = 3;
                FromTracks = (Func<TracksValue, T>)(object)new Func<TracksValue, Quaternion>(static v => v.AsQuaternion().ToUnity());
            }
            else if (typeof(T) == typeof(Color))
            {
                Type = TracksValueType.Vector4;
                Dimension = 4;
                FromTracks = (Func<TracksValue, T>)(object)new Func<TracksValue, Color>(static v => v.AsVector4().ToUnityColor());
            }
            else
            {
                throw new NotSupportedException($"Unhandled point definition type {typeof(T).Name}");
            }
        }
    }

    // Legacy value parsers, kept for callers that still pass one to PointDefinition<T>. tracks-rs does the parsing.
    public class PointDataParsers
    {
        // Map overrides mutate the runtime context's color-scheme copy. Color bases read that copy.
        public static ColorSchemeSO ColorScheme;

        public static float ParseFloat(JSONArray data, ref int i)
        {
            i += 1;
            return data[0];
        }

        public static Color ParseColor(JSONArray data, ref int i)
        {
            i += 4;
            return new Color(data[0], data[1], data[2], data[3]);
        }

        public static Vector3 ParseVector3(JSONArray data, ref int i)
        {
            i += 3;
            return new Vector3(data[0], data[1], data[2]);
        }

        public static Quaternion ParseQuaternion(JSONArray data, ref int i)
        {
            i += 3;
            return Quaternion.Euler(data[0], data[1], data[2]);
        }
    }
}
