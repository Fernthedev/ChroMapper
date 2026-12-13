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
        private readonly ParsedPoints parsed;
        private readonly float lastPointTime;
        private int batchId = -1;
        private int batchSlot = -1;
        private float batchTime = float.NaN;

        // Legacy signature, kept for the callers that pass a value parser: tracks-rs decodes the points by T.
        public delegate T Parser(JSONArray data, ref int i);

        // Lookup key only, contains no animation points.
        public PointDefinition(float start)
        {
            StartTime = start;
        }

        // `cache` keeps the parsed points with an object's prepared definition, so a pooled object that spawns again
        // reuses them instead of parsing its JSON again.
        internal PointDefinition(
            Parser parser,
            IPointDefinition.UntypedParams p,
            BaseCustomEvent source,
            ObjectPathAnimationRegistry.Definition cache)
            : this(parser, p, source, cache?.Parsed as ParsedPoints)
        {
            if (cache != null && parsed != null)
                cache.Parsed = parsed;
        }

        public PointDefinition(
            Parser parser,
            IPointDefinition.UntypedParams p,
            BaseCustomEvent source)
            : this(parser, p, source, (ParsedPoints)null)
        {
        }

        private PointDefinition(
            Parser parser,
            IPointDefinition.UntypedParams p,
            BaseCustomEvent source,
            ParsedPoints reuse)
        {
            Source = source;
            StartTime = p.Time;
            Transition = p.Transition;
            Duration = p.Duration;
            timeBegin = p.TimeBegin;
            timeEnd = p.TimeEnd;
            // Use Heck's curve variants for event easing, including Back, Bounce, Elastic, and Expo.
            Easing = global::Easing.HeckNamed(p.Easing ?? LinearEasingKey);

            parsed = reuse != null && reuse.Type == PointValueType<T>.Type ? reuse : Parse(p, source);
            if (parsed == null)
                return;

            PointCount = parsed.Count;
            HasBaseProvider = parsed.HasBaseProvider;
            lastPointTime = ResolveTime(parsed.LastRawTime);
        }

        private static ParsedPoints Parse(IPointDefinition.UntypedParams p, BaseCustomEvent source)
        {
            var data = ResolvePointsNode(p);
            if (data == null || data.Count == 0)
                return null;

            try
            {
                var native = BasePointDefinition.Parse(data.ToString(), PointValueType<T>.Type,
                    BaseProviderManager.Context);
                return new ParsedPoints(native, PointValueType<T>.Type, LastPointRawTime(data));
            }
            catch (TracksException e)
            {
                Debug.LogError($"Points for [{typeof(T).Name}] could not be parsed and were skipped: {e.Message} "
                    + new AnimationLogContext(p, source).Describe());
                return null;
            }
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

        // Queue this frame's sample at `time` in the engine's path batch (TracksEngine.FlushPaths), so every object's
        // own points are evaluated in one native call. Interpolate at the same time then reads it.
        internal void RequestFrame(float time)
        {
            if (PointCount == 0)
                return;

            batchTime = time;
            batchSlot = parsed.Request(ToPointTime(time));
            batchId = TracksEngine.NextPathBatchId;
        }

        public T Interpolate(float time)
        {
            if (PointCount == 0)
                return default;

            var pointTime = ToPointTime(time);
            if (batchSlot >= 0 && batchTime == time && parsed.TryReadBatch(batchId, batchSlot, pointTime, out var batched))
                return PointValueType<T>.FromTracks(batched);

            return PointValueType<T>.FromTracks(parsed.Interpolate(pointTime));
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

    // Parsed points, shared by every PointDefinition made from the same JSON. Without base values, every time at
    // or past the last point gives the last point's value, so it is evaluated once.
    internal sealed class ParsedPoints
    {
        private static readonly Unity.Profiling.ProfilerMarker interpolateMarker = new("PointDefinition.Interpolate");

        internal readonly TracksValueType Type;
        internal readonly int Count;
        internal readonly bool HasBaseProvider;
        internal readonly float LastRawTime;
        private readonly BasePointDefinition native;

        private bool hasLastValue;
        private float lastFrom = float.PositiveInfinity;
        private TracksValue lastValue;

        internal ParsedPoints(BasePointDefinition native, TracksValueType type, float lastRawTime)
        {
            this.native = native;
            Type = type;
            Count = (int)native.Count;
            HasBaseProvider = native.HasBaseProvider;
            LastRawTime = lastRawTime;
        }

        // Queue a sample in the engine's path batch. Returns its slot, or -1 when the value is already known.
        internal int Request(float pointTime) =>
            hasLastValue && pointTime >= lastFrom ? -1 : TracksEngine.RequestPoints(native, pointTime);

        internal bool TryReadBatch(int batchId, int slot, float pointTime, out TracksValue value)
        {
            if (!TracksEngine.TryReadPoints(batchId, slot, out value, out var isLast))
                return false;

            Remember(pointTime, value, isLast);
            return true;
        }

        internal TracksValue Interpolate(float pointTime)
        {
            if (hasLastValue && pointTime >= lastFrom)
                return lastValue;

            // Base values are written and smoothed once per frame, before the first read.
            if (HasBaseProvider)
                BaseProviderManager.Tick();

            using var _ = interpolateMarker.Auto();
            var value = native.Interpolate(pointTime, BaseProviderManager.Context, out var isLast);
            Remember(pointTime, value, isLast);
            return value;
        }

        private void Remember(float pointTime, TracksValue value, bool isLast)
        {
            // A single point is the same at every time.
            if (HasBaseProvider || (!isLast && Count != 1))
                return;

            hasLastValue = true;
            lastValue = value;
            lastFrom = Count == 1 ? float.NegativeInfinity : Math.Min(lastFrom, pointTime);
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
