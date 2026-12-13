using System;
using System.Collections.Generic;
using Beatmap.Base;
using Beatmap.Base.Customs;
using Beatmap.Helper;
using SimpleJSON;
using TracksRs;

namespace Beatmap.Animations
{
    // Which path properties an object's tracks animate. The events themselves live in the tracks-rs engine
    // (TracksEngine); this only caches, per ordered track list, one definition per (track, path property).
    internal sealed class ObjectPathAnimationRegistry
    {
        private readonly Dictionary<string, TrackPreparation> preparations = new();
        private int mapVersion;

        internal sealed class Definition
        {
            internal string PropertyName;
            internal IPointDefinition.UntypedParams Parameters;
            internal BaseCustomEvent Source;
            // The track whose path this samples. Null for the object's own animation.
            internal EngineTrack Track;
            internal PropertyNames Name;
            // The object's own points, parsed on first use and kept while the object's animation is unchanged.
            internal ParsedPoints Parsed;
        }

        internal sealed class TrackPreparation
        {
            internal readonly string[] Names;
            private readonly EngineTrack[] tracks;
            private readonly int[] versions;
            internal Definition[] Definitions = Array.Empty<Definition>();
            internal bool HasDefinitePosition;

            internal TrackPreparation(string[] names)
            {
                Names = names;
                tracks = new EngineTrack[names.Length];
                versions = new int[names.Length];
                for (var i = 0; i < names.Length; i++)
                {
                    tracks[i] = TracksEngine.GetTrack(names[i]);
                    versions[i] = -1;
                }
            }

            internal void Refresh()
            {
                var changed = false;
                for (var i = 0; i < tracks.Length; i++) changed |= versions[i] != tracks[i].Version;
                if (!changed) return;

                var definitions = new List<Definition>();
                HasDefinitePosition = false;
                for (var i = 0; i < tracks.Length; i++)
                {
                    var track = tracks[i];
                    for (var name = 0; name < TracksEngine.PropertyCount; name++)
                    {
                        if (track.PathCounts[name] <= 0)
                            continue;

                        var key = track.PathKeys[name];
                        HasDefinitePosition |= IsDefinitePosition(key);
                        definitions.Add(new Definition
                        {
                            PropertyName = key,
                            Track = track,
                            Name = (PropertyNames)name,
                            Parameters = new IPointDefinition.UntypedParams
                            {
                                // Each track owns its path transition, so multi-track objects keep one property per
                                // track and combine their values.
                                Key = i > 0 || IsColor(key) ? $"track_{key}_{i}" : $"track_{key}",
                                Time = track.PathStarts[name],
                                PreparedIndex = -1
                            }
                        });
                    }

                    versions[i] = track.Version;
                }

                Definitions = definitions.ToArray();
            }
        }

        // Map reset invalidates preparations retained by beatmap objects.
        internal void Reset()
        {
            preparations.Clear();
            mapVersion++;
        }

        internal void Add(string track, BaseCustomEvent ev) => TracksEngine.AddTrackEvent(ev, track);

        internal void Remove(string track, BaseCustomEvent ev) => TracksEngine.RemoveTrackEvent(ev, track);

        internal ObjectPathAnimationPreparation Prepare(BaseGrid obj, BaseDifficulty map)
        {
            var preparation = obj.PreparedPathAnimation;
            if (preparation == null || !preparation.Matches(this, mapVersion, obj))
            {
                var tracks = GetTrackPreparation(obj.CustomTrack);
                preparation = new ObjectPathAnimationPreparation(this, mapVersion, obj, tracks);
                obj.PreparedPathAnimation = preparation;
            }

            preparation.TrackDefinitions.Refresh();
            return preparation;
        }

        internal string[] GetTrackNames(BaseGrid obj)
        {
            if (obj.CustomTrack == null)
                return Array.Empty<string>();

            var preparation = obj.PreparedPathAnimation;
            return preparation != null && preparation.Matches(this, mapVersion, obj)
                ? preparation.TrackDefinitions.Names
                : GetTrackPreparation(obj.CustomTrack).Names;
        }

        internal TrackPreparation PrepareTracks(JSONNode trackData, BaseDifficulty map)
        {
            var tracks = GetTrackPreparation(trackData);
            tracks.Refresh();
            return tracks;
        }

        private TrackPreparation GetTrackPreparation(JSONNode trackData)
        {
            var key = trackData?.ToString() ?? string.Empty;
            if (!preparations.TryGetValue(key, out var tracks))
            {
                tracks = new TrackPreparation(TrackDataReader.ReadNames(trackData));
                preparations.Add(key, tracks);
            }

            return tracks;
        }

        internal static bool IsColor(string key) =>
            key is AnimationPropertyKeys.LegacyColorKey or AnimationPropertyKeys.ColorKey;

        internal static bool IsDefinitePosition(string key) =>
            key is AnimationPropertyKeys.LegacyDefinitePositionKey or AnimationPropertyKeys.DefinitePositionKey;
    }

    internal sealed class ObjectPathAnimationPreparation
    {
        private readonly ObjectPathAnimationRegistry registry;
        private readonly int mapVersion;
        private readonly JSONNode customTrack;
        private readonly JSONNode customAnimation;
        internal readonly ObjectPathAnimationRegistry.TrackPreparation TrackDefinitions;
        internal readonly ObjectPathAnimationRegistry.Definition[] ObjectDefinitions;
        private readonly bool objectHasDefinitePosition;
        internal bool HasDefinitePosition => TrackDefinitions.HasDefinitePosition || objectHasDefinitePosition;

        internal ObjectPathAnimationPreparation(ObjectPathAnimationRegistry registry, int mapVersion,
            BaseGrid obj, ObjectPathAnimationRegistry.TrackPreparation tracks)
        {
            this.registry = registry;
            this.mapVersion = mapVersion;
            customTrack = obj.CustomTrack;
            customAnimation = obj.CustomAnimation;
            TrackDefinitions = tracks;
            var definitions = new List<ObjectPathAnimationRegistry.Definition>();
            if (customAnimation != null)
            {
                foreach (var pair in customAnimation.AsObject)
                {
                    objectHasDefinitePosition |= ObjectPathAnimationRegistry.IsDefinitePosition(pair.Key);
                    definitions.Add(new ObjectPathAnimationRegistry.Definition
                    {
                        PropertyName = pair.Key,
                        Parameters = new IPointDefinition.UntypedParams
                        {
                            Key = pair.Key,
                            Overwrite = true,
                            Points = pair.Value,
                            LogSource = obj,
                            PreparedLength = 1
                        }
                    });
                }
            }

            ObjectDefinitions = definitions.ToArray();
        }

        internal bool Matches(ObjectPathAnimationRegistry owner, int version, BaseGrid obj) =>
            ReferenceEquals(registry, owner) && mapVersion == version
            && ReferenceEquals(customTrack, obj.CustomTrack) && ReferenceEquals(customAnimation, obj.CustomAnimation);
    }
}
