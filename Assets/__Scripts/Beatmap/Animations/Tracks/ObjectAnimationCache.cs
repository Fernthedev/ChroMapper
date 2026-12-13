using System;
using Beatmap.Base;
using SimpleJSON;
using TracksRs;
using UnityEngine;

namespace Beatmap.Animations.Tracks
{
    // An object's own "animation" field parsed by tracks-rs. Kept on the object, so pooled containers that
    // re-attach to it do not parse again; rebuilt when the field or the loaded map changes.
    internal sealed class ObjectAnimationCache
    {
        private readonly JSONNode source;
        private readonly int generation;

        internal PathPropertiesMap Map { get; }

        // V2 spells offsets _position and _rotation, which tracks-rs reads as Position and Rotation.
        internal bool Legacy { get; }

        internal bool HasDefinitePosition { get; }

        private ObjectAnimationCache(JSONNode source, int generation, PathPropertiesMap map, bool legacy,
            bool hasDefinitePosition)
        {
            this.source = source;
            this.generation = generation;
            Map = map;
            Legacy = legacy;
            HasDefinitePosition = hasDefinitePosition;
        }

        internal static ObjectAnimationCache For(BaseGrid obj)
        {
            var host = TracksRuntimeHost.Current;
            var animation = obj.CustomAnimation;
            if (host == null || animation == null || animation.IsNull)
                return null;

            var cached = obj.PreparedPathAnimation;
            if (cached != null && ReferenceEquals(cached.source, animation) && cached.generation == host.MapGeneration)
                return cached;

            cached?.Map?.Dispose();
            var legacy = false;
            var definite = false;
            foreach (var pair in animation)
            {
                legacy |= pair.Key.StartsWith("_", StringComparison.Ordinal);
                definite |= pair.Key is AnimationPropertyKeys.DefinitePositionKey
                    or AnimationPropertyKeys.LegacyDefinitePositionKey;
            }

            PathPropertiesMap map = null;
            try
            {
                map = PathPropertiesMap.Parse(animation.ToString(), host.Context, host.NamedPointDefinitionsJson);
            }
            catch (TracksException e)
            {
                Debug.LogError($"Could not load the object's animation. {BeatmapLogContext.Describe(obj)}\n{e.Message}");
            }

            cached = new ObjectAnimationCache(animation, host.MapGeneration, map, legacy, definite);
            obj.PreparedPathAnimation = cached;
            return cached;
        }
    }
}
