using Beatmap.Animations;
using Beatmap.Animations.Tracks;
using Beatmap.Base;
using TracksRs;
using TracksRs.Unity;
using UnityEngine;

namespace Tests.Infrastructure
{
    // Reads animated values in tests through the tracks-rs runtime, by the property keys a map uses
    // (V2 "_position" or V3 "position"), so assertions read like the map they load.
    internal static class TrackValueReader
    {
        // Whether the track has AnimateTrack events for the key, spelled as given.
        public static bool HasProperty(TrackAnimator track, string key) =>
            AnimationPropertyMap.TryGetTrackProperty(key, out var property)
            && track.HasProperty(property.Name, property.Legacy);

        // The key's AnimateTrack value at a JSON beat, or null when no event is active or the key is unset.
        public static TracksValue? Read(TrackAnimator track, string key, float jsonTime)
        {
            if (!AnimationPropertyMap.TryGetTrackProperty(key, out var property)) return null;
            var map = BeatSaberSongContainer.Instance.Map;
            var songBpmTime = map.JsonTimeToSongBpmTime(jsonTime) ?? jsonTime;
            return track.TryRead(property.Name, property.Legacy, songBpmTime, out var value) ? value : null;
        }

        public static float ReadFloat(TrackAnimator track, string key, float jsonTime, float fallback = 0f) =>
            Read(track, key, jsonTime)?.AsFloat() ?? fallback;

        public static Vector3 ReadVector3(TrackAnimator track, string key, float jsonTime) =>
            Read(track, key, jsonTime)?.AsVector3().ToUnity() ?? Vector3.zero;

        public static Quaternion ReadQuaternion(TrackAnimator track, string key, float jsonTime) =>
            Read(track, key, jsonTime)?.AsQuaternion().ToUnity() ?? Quaternion.identity;

        public static Color ReadColor(TrackAnimator track, string key, float jsonTime) =>
            Read(track, key, jsonTime)?.AsVector4().ToUnityColor() ?? Color.white;

        // A track's AssignPathAnimation values for an object at a normalized lifetime (0 spawn, 1 despawn).
        public static TrackPathValues TrackPath(TrackAnimator track, float normalizedTime)
        {
            var host = TracksRuntimeHost.Current;
            return host.Holder.GetTrack(track.Key).GetPathValues(normalizedTime, host.Context);
        }

        // An object's own "animation" values at a normalized lifetime.
        public static TrackPathValues OwnPath(BaseGrid obj, float normalizedTime)
        {
            var host = TracksRuntimeHost.Current;
            return ObjectAnimationCache.For(obj).Map.GetValues(normalizedTime, host.Context);
        }

        // One path property of a sampled snapshot by key, or null when it is unset.
        public static TracksValue? ReadPath(in TrackPathValues values, string key)
        {
            if (!AnimationPropertyMap.TryGetPathProperty(key, out var property)) return null;
            return property.Name switch
            {
                PropertyNames.Position => From(values.Position),
                PropertyNames.OffsetPosition => From(values.OffsetPosition),
                PropertyNames.DefinitePosition => From(values.DefinitePosition),
                PropertyNames.LocalPosition => From(values.LocalPosition),
                PropertyNames.Scale => From(values.Scale),
                PropertyNames.Rotation => From(values.Rotation),
                PropertyNames.OffsetRotation => From(values.OffsetRotation),
                PropertyNames.LocalRotation => From(values.LocalRotation),
                PropertyNames.Color => From(values.Color),
                PropertyNames.Dissolve => From(values.Dissolve),
                PropertyNames.DissolveArrow => From(values.DissolveArrow),
                PropertyNames.Cuttable => From(values.Cuttable),
                _ => null
            };
        }

        private static TracksValue? From(float? value) => value is { } v ? TracksValue.FromFloat(v) : null;
        private static TracksValue? From(System.Numerics.Vector3? value) => value is { } v ? TracksValue.FromVector3(v) : null;
        private static TracksValue? From(System.Numerics.Vector4? value) => value is { } v ? TracksValue.FromVector4(v) : null;
        private static TracksValue? From(System.Numerics.Quaternion? value) => value is { } v ? TracksValue.FromQuaternion(v) : null;
    }
}
