using System;
using System.Collections.Generic;
using Beatmap.Base.Customs;
using SimpleJSON;
using TracksRs;
using TracksRs.Unity;
using Unity.Profiling;
using UnityEngine;
using NativeTrack = TracksRs.Track;

namespace Beatmap.Animations
{
    // One ChroMapper track as the engine knows it: its tracks-rs key, its slot in the per-frame value batch,
    // and which properties its events animate, with the JSON key that animates each.
    internal sealed class EngineTrack
    {
        internal readonly string Name;
        internal readonly TrackKey Key;
        internal readonly int Index;
        internal readonly List<TracksEngine.ValueSpan>[] Spans = new List<TracksEngine.ValueSpan>[TracksEngine.PropertyCount];
        internal readonly string[] ValueKeys = new string[TracksEngine.PropertyCount];
        internal readonly int[] PathCounts = new int[TracksEngine.PropertyCount];
        internal readonly string[] PathKeys = new string[TracksEngine.PropertyCount];
        internal readonly float[] PathStarts = new float[TracksEngine.PropertyCount];

        // Bumped whenever one of this track's events is added or removed.
        internal int Version;

        // A position or rotation path reads live base values (head position), so it changes without song time.
        internal bool HasLivePosePath;

        internal EngineTrack(string name, TrackKey key, int index)
        {
            Name = name;
            Key = key;
            Index = index;
            ResetEvents();
        }

        internal bool HasValueEvents(PropertyNames name) => Spans[(int)name] is { Count: > 0 };

        internal bool HasPathEvents(PropertyNames name) => PathCounts[(int)name] > 0;

        internal void ResetEvents()
        {
            foreach (var spans in Spans)
                spans?.Clear();
            Array.Clear(ValueKeys, 0, ValueKeys.Length);
            Array.Clear(PathCounts, 0, PathCounts.Length);
            Array.Clear(PathKeys, 0, PathKeys.Length);
            for (var i = 0; i < PathStarts.Length; i++)
                PathStarts[i] = float.PositiveInfinity;
            HasLivePosePath = false;
            Version++;
        }
    }

    // tracks-rs is the animation engine. Every AnimateTrack and AssignPathAnimation event is an event on one
    // tracks-rs timeline, which is applied to the native tracks once per frame; track values and object paths
    // are then read in batches. AnimateComponent events (fog, tube bloom) use a second timeline with the same
    // rules, queried per property, because tracks-rs tracks have no component properties to apply them to.
    //
    // Like Heck, every event runs on song time: here the song-BPM beat. The timelines run at 60 BPM, so one
    // song-BPM beat is one timeline second. Callers that work in JSON beats convert at this boundary.
    internal static class TracksEngine
    {
        internal const float TimelineBpm = 60f;
        internal const int PropertyCount = (int)PropertyNames.UnknownPropertyName + 1;
        internal const string AnimateTrackType = "AnimateTrack";
        internal const string AssignPathAnimationType = "AssignPathAnimation";

        private static readonly ProfilerMarker applyMarker = new("TracksEngine.Apply");
        private static readonly ProfilerMarker trackValuesMarker = new("TracksEngine.TrackValues");
        private static readonly ProfilerMarker pathsMarker = new("TracksEngine.Paths");

        // The timing of one AnimateTrack event on one property, for transform anchors and start times.
        internal readonly struct ValueSpan
        {
            internal readonly float JsonStart;
            internal readonly float Start;
            internal readonly float Duration;
            internal readonly int Repeat;
            internal readonly bool HasPoints;
            internal readonly bool Constant;
            // Set for requests that write once (constant, or zero duration) and read no base values: two such
            // requests with equal keys write the same value, so the second write changes nothing.
            internal readonly string InstantKey;
            internal readonly long Order;

            internal ValueSpan(float jsonStart, float start, float duration, int repeat, bool hasPoints,
                bool constant, string instantKey, long order)
            {
                JsonStart = jsonStart;
                Start = start;
                Duration = duration;
                Repeat = repeat;
                HasPoints = hasPoints;
                Constant = constant;
                InstantKey = instantKey;
                Order = order;
            }
        }

        private enum EntryKind : byte
        {
            Value,
            Path,
            Component
        }

        // One (event, track, property) on a timeline, with what is needed to rebuild it after a BPM edit.
        private sealed class Entry
        {
            internal BaseCustomEvent Source;
            internal EntryKind Kind;
            internal EngineTrack Track;
            internal string Component;
            internal string Key;
            internal JSONNode Points;
            internal PropertyNames Name;
            internal TracksValueType Type;
            internal EventId Id;
            internal bool Added;
            internal long Order;
        }

        private static TracksHolder holder;
        private static TimelineCoroutineManager timeline;
        private static TimelineCoroutineManager componentTimeline;
        private static TrackKey componentTrack;
        private static bool shutdownHooked;

        private static readonly Dictionary<string, EngineTrack> tracks = new();
        private static readonly List<EngineTrack> trackList = new();
        private static TrackKey[] keys = Array.Empty<TrackKey>();
        private static TrackValues[] values = Array.Empty<TrackValues>();

        private static readonly Dictionary<BaseCustomEvent, List<Entry>> entries = new();
        // Events wait here until the next read, so loading a map adds them to the timeline in one call.
        private static readonly List<(EventData Data, Entry Entry)> pending = new();
        private static long order;

        private static int evaluatedFrame = -1;
        private static int evaluatedVersion = -1;
        private static float evaluatedSongTime = float.NaN;

        private static PathQuery[] pathQueries = new PathQuery[256];
        private static TrackPathValues[] pathResults = new TrackPathValues[256];
        private static int pathQueryCount;
        private static int pathBatchId;
        private static int pathBatchFrame = -1;
        private static int pathBatchVersion = -1;
        private static float pathBatchSongTime = float.NaN;

        // Bumped on every event change, so values evaluated before it are known to be stale.
        internal static int Version { get; private set; }

        // The song-BPM beat and JSON beat that the current frame's batched values were evaluated at.
        internal static float FrameSongTime { get; private set; } = float.NaN;
        internal static float FrameJsonTime { get; private set; } = float.NaN;

        // The id the next path batch will have. Path requests read their results from the batch with this id.
        internal static int NextPathBatchId => pathBatchId + 1;

        private static TracksHolder Holder
        {
            get
            {
                if (holder != null)
                    return holder;

                // The context installs the shutdown hooks that release these handles.
                _ = BaseProviderManager.Context;
                HookShutdown();
                holder = new TracksHolder();
                timeline = new TimelineCoroutineManager();
                componentTimeline = new TimelineCoroutineManager();
                // The component timeline is only queried, never applied, so its events only need some valid key.
                componentTrack = holder.AddTrack(new NativeTrack("__components"));
                return holder;
            }
        }

        private static TimelineCoroutineManager Timeline
        {
            get
            {
                _ = Holder;
                return timeline;
            }
        }

        private static TimelineCoroutineManager ComponentTimeline
        {
            get
            {
                _ = Holder;
                return componentTimeline;
            }
        }

        internal static EngineTrack GetTrack(string name)
        {
            if (tracks.TryGetValue(name, out var track))
                return track;

            // AddTrack takes ownership of the wrapper. Tracks are never removed, so indices stay valid.
            var key = Holder.AddTrack(new NativeTrack(name));
            track = new EngineTrack(name, key, trackList.Count);
            tracks.Add(name, track);
            trackList.Add(track);
            Array.Resize(ref keys, trackList.Count);
            Array.Resize(ref values, trackList.Count);
            keys[track.Index] = key;
            return track;
        }

        internal static bool TryGetTrack(string name, out EngineTrack track) => tracks.TryGetValue(name, out track);

        // Add an AnimateTrack or AssignPathAnimation event's properties on one track.
        internal static void AddTrackEvent(BaseCustomEvent ev, string trackName)
        {
            var path = ev.Type == AssignPathAnimationType;
            if ((!path && ev.Type != AnimateTrackType) || ev.Data == null)
                return;

            var track = GetTrack(trackName);
            foreach (var pair in ev.Data)
            {
                var found = path
                    ? AnimationPropertyMap.TryGetPathProperty(pair.Key, out var property)
                    : AnimationPropertyMap.TryGetTrackProperty(pair.Key, out property);
                if (!found)
                    continue;

                Add(new Entry
                {
                    Source = ev,
                    Kind = path ? EntryKind.Path : EntryKind.Value,
                    Track = track,
                    Key = pair.Key,
                    Points = pair.Value,
                    Name = property.Name,
                    Type = property.Type,
                    Order = order++
                });
            }
        }

        internal static void RemoveTrackEvent(BaseCustomEvent ev, string trackName)
        {
            if (TryGetTrack(trackName, out var track))
                RemoveWhere(ev, entry => entry.Track == track && entry.Kind != EntryKind.Component);
        }

        // A component property's own channel on the component timeline. Each ComponentAnimationProperty has one.
        internal static string CreateComponentChannel() => "component" + order++;

        internal static void AddComponentEvent(BaseCustomEvent ev, string channel, string key, JSONNode points)
        {
            Add(new Entry
            {
                Source = ev,
                Kind = EntryKind.Component,
                Component = channel,
                Key = key,
                Points = points,
                Type = TracksValueType.Float,
                Order = order++
            });
        }

        internal static void RemoveComponentEvent(BaseCustomEvent ev, string channel) =>
            RemoveWhere(ev, entry => entry.Component == channel);

        // Value of a component channel at a song-BPM beat. Null before its first event and after a null request.
        //
        // TODO(tracks-rs): AnimateComponent. tracks-rs tracks cannot hold component properties (ValueProperty has no
        // public constructor), so these events sit on a separate timeline that is never applied, and each property
        // is a separate native call per frame. With component properties on tracks they could join Apply and the
        // per-frame value batch.
        internal static float? ComponentValueAt(string channel, float songTime)
        {
            FlushPending();
            BaseProviderManager.Tick();
            var value = ComponentTimeline.ValueAt(songTime, componentTrack,
                EventTarget.ByName(TracksEventKind.AnimateTrack, channel), BaseProviderManager.Context);
            return value?.AsFloat();
        }

        // Events start at song-BPM beats, which move when BPM events change. Re-add every event in its original
        // order: of two events at the same time, the one added later wins.
        internal static void RefreshTiming()
        {
            FlushPending();
            var all = new List<Entry>();
            foreach (var list in entries.Values)
                all.AddRange(list);
            all.Sort(static (a, b) => a.Order.CompareTo(b.Order));

            foreach (var entry in all)
            {
                RemoveNative(entry);
                if (entry.Track != null)
                    entry.Track.ResetEvents();
            }

            entries.Clear();
            foreach (var entry in all)
                Add(entry);
        }

        internal static void ResetForMapLoad()
        {
            foreach (var (data, _) in pending)
                data.Dispose();
            pending.Clear();
            entries.Clear();
            if (holder != null)
            {
                timeline.Clear();
                componentTimeline.Clear();
                foreach (var track in trackList)
                {
                    track.ResetEvents();
                    holder.TryGetTrackMut(track.Key)?.Reset();
                }
            }

            Version++;
        }

        // Write base values and apply the timeline at the current song time, then read every track's values in one
        // call. Runs once per frame and again whenever the song time or the events change.
        internal static void EnsureFrame()
        {
            FlushPending();
            var atsc = AudioTimeSyncController.Instance;
            if (atsc == null)
                return;

            var songTime = atsc.CurrentSongBpmTime;
            if (evaluatedFrame == Time.frameCount && evaluatedSongTime == songTime && evaluatedVersion == Version)
                return;

            BaseProviderManager.Tick();
            using (applyMarker.Auto())
                Timeline.Apply(songTime, BaseProviderManager.Context, Holder);

            using (trackValuesMarker.Auto())
            {
                if (trackList.Count > 0)
                    holder.GetValues(keys.AsSpan(0, trackList.Count), values.AsSpan(0, trackList.Count));
            }

            evaluatedFrame = Time.frameCount;
            evaluatedSongTime = songTime;
            evaluatedVersion = Version;
            FrameSongTime = songTime;
            FrameJsonTime = atsc.CurrentJsonTime;
        }

        // A track's AnimateTrack value at a JSON beat. The current frame reads the batch; other times ask the timeline.
        internal static bool TryGetValue<T>(EngineTrack track, PropertyNames name, float jsonTime, out T value)
            where T : struct
        {
            EnsureFrame();
            if (jsonTime == FrameJsonTime)
                return TrackValueReader<T>.Read(values[track.Index], name, out value);

            // TODO(tracks-rs): batch off-frame samples (preview delays, parent poses, note look history). There is
            // no batched timeline query yet, so each one is a separate native call.
            BaseProviderManager.Tick();
            var result = Timeline.ValueAt(ToSongTime(jsonTime), track.Key,
                EventTarget.ByProperty(TracksEventKind.AnimateTrack, name), BaseProviderManager.Context);
            if (result is TracksValue sample)
            {
                value = PointValueType<T>.FromTracks(sample);
                return true;
            }

            value = default;
            return false;
        }

        // A track's path at a song-BPM beat, sampled at a point time (normalized object lifetime). Null when no
        // path is active.
        internal static bool TryGetPath<T>(EngineTrack track, PropertyNames name, float songTime, float pointTime,
            out T value) where T : struct
        {
            FlushPending();
            BaseProviderManager.Tick();
            var result = Timeline.PathInterpolate(songTime, track.Key,
                EventTarget.ByProperty(TracksEventKind.AssignPathAnimation, name), pointTime,
                BaseProviderManager.Context);
            if (result is TracksValue sample)
            {
                value = PointValueType<T>.FromTracks(sample);
                return true;
            }

            value = default;
            return false;
        }

        // Queue a path sample at the current frame's song time for the next batch. Returns its slot.
        internal static int RequestPath(EngineTrack track, float pointTime)
        {
            if (pathQueryCount == pathQueries.Length)
            {
                Array.Resize(ref pathQueries, pathQueries.Length * 2);
                Array.Resize(ref pathResults, pathQueries.Length);
            }

            pathQueries[pathQueryCount] = new PathQuery(track.Key, pointTime);
            return pathQueryCount++;
        }

        // Sample every queued path in one call, from the track states the frame's Apply wrote.
        internal static void FlushPaths()
        {
            EnsureFrame();
            using (pathsMarker.Auto())
            {
                if (pathQueryCount > 0)
                {
                    holder.GetPathValues(pathQueries.AsSpan(0, pathQueryCount), pathResults.AsSpan(0, pathQueryCount),
                        BaseProviderManager.Context);
                }
            }

            pathQueryCount = 0;
            pathBatchId++;
            pathBatchFrame = Time.frameCount;
            pathBatchVersion = Version;
            pathBatchSongTime = FrameSongTime;
        }

        // Read a batched path sample. False when the batch is stale or the property has no active path.
        internal static bool TryReadPath<T>(int batchId, int slot, PropertyNames name, float songTime, out T value)
            where T : struct
        {
            if (batchId != pathBatchId || pathBatchFrame != Time.frameCount || pathBatchVersion != Version
                || pathBatchSongTime != songTime || evaluatedVersion != Version)
            {
                value = default;
                return false;
            }

            return PathValueReader<T>.Read(pathResults[slot], name, out value);
        }

        internal static bool IsPathBatchCurrent(int batchId, float songTime) =>
            batchId == pathBatchId && pathBatchFrame == Time.frameCount && pathBatchVersion == Version
            && pathBatchSongTime == songTime;

        internal static float ToSongTime(float jsonTime)
        {
            var map = BeatSaberSongContainer.Instance != null ? BeatSaberSongContainer.Instance.Map : null;
            return map?.JsonTimeToSongBpmTime(jsonTime) ?? jsonTime;
        }

        internal static float ToJsonTime(float songTime)
        {
            var map = BeatSaberSongContainer.Instance != null ? BeatSaberSongContainer.Instance.Map : null;
            return map?.SongBpmTimeToJsonTime(songTime) ?? songTime;
        }

        // An event duration, authored in beats, in song-BPM beats.
        //
        // Heck (Heck.Animation.Events.CoroutineEvent.StartEventCoroutine) converts the duration to seconds once,
        // when the event's callback runs, with the BPM current then (60 * duration / _bpmController.currentBpm).
        // The callback runs at the event's start, so BPM changes during the event do not stretch it. In song-BPM
        // beats that is duration * songBpm / bpmAtStart. A BPM change on the event's beat counts as current.
        internal static float ToSongBpmDuration(float jsonStart, float duration)
        {
            var map = BeatSaberSongContainer.Instance != null ? BeatSaberSongContainer.Instance.Map : null;
            if (duration == 0f || map?.SongBpm is not { } songBpm)
                return duration;

            var bpm = map.BpmAtJsonTime(jsonStart) ?? songBpm;
            return bpm > 0f ? duration * (songBpm / bpm) : duration;
        }

        private static void Add(Entry entry)
        {
            _ = Holder;
            var ev = entry.Source;
            var start = ToSongTime(ev.JsonTime);
            var duration = ToSongBpmDuration(ev.JsonTime, ev.DataDuration ?? 0f);
            // Path animations finish after one iteration.
            var repeat = entry.Kind == EntryKind.Path ? 0 : Math.Max(ev.DataRepeat ?? 0, 0);
            // Heck accepts an easing's name or its ordinal, which is the tracks-rs Easing number.
            global::Easing.TryGetHeckEasing(ev.DataEasing, out var easing);

            // A null value is an event without points: from its start, the property is no longer written.
            BasePointDefinition points = null;
            var hasPoints = entry.Points != null && !entry.Points.IsNull;
            if (hasPoints && !TryParsePoints(entry, out points))
                return;

            var constant = false;
            string instantKey = null;
            if (points != null)
            {
                constant = points.Count == 1 && !points.HasBaseProvider;
                if ((constant || duration == 0f) && !points.HasBaseProvider)
                    instantKey = ResolvePoints(entry.Points)?.ToString();

                var livePose = points.HasBaseProvider
                    && entry.Type is TracksValueType.Vector3 or TracksValueType.Quaternion;
                if (livePose && entry.Kind == EntryKind.Value)
                    BaseProviderManager.HasLiveTrackPoseInputs = true;
                if (livePose && entry.Kind == EntryKind.Path)
                    entry.Track.HasLivePosePath = true;
            }

            EventData data;
            try
            {
                var (timelineTrack, target) = entry.Kind switch
                {
                    EntryKind.Path => (entry.Track.Key,
                        EventTarget.ByProperty(TracksEventKind.AssignPathAnimation, entry.Name)),
                    EntryKind.Value => (entry.Track.Key,
                        EventTarget.ByProperty(TracksEventKind.AnimateTrack, entry.Name)),
                    _ => (componentTrack, EventTarget.ByName(TracksEventKind.AnimateTrack, entry.Component))
                };
                data = EventData.Create(duration, easing, (uint)repeat, start, target, points, timelineTrack);
            }
            finally
            {
                points?.Dispose();
            }

            if (!entries.TryGetValue(ev, out var list))
            {
                list = new List<Entry>();
                entries.Add(ev, list);
            }

            list.Add(entry);
            pending.Add((data, entry));
            Record(entry, new ValueSpan(ev.JsonTime, start, duration, repeat, hasPoints, constant, instantKey,
                entry.Order));
            Version++;
        }

        private static void Record(Entry entry, ValueSpan span)
        {
            var track = entry.Track;
            if (track == null)
                return;

            var index = (int)entry.Name;
            track.Version++;
            if (entry.Kind == EntryKind.Path)
            {
                track.PathCounts[index]++;
                track.PathKeys[index] = entry.Key;
                track.PathStarts[index] = Mathf.Min(track.PathStarts[index], span.Start);
                return;
            }

            track.ValueKeys[index] = entry.Key;
            var spans = track.Spans[index] ??= new List<ValueSpan>();
            // Keep start order; equal starts keep insertion order, matching which event the timeline uses.
            var insert = spans.Count;
            while (insert > 0 && spans[insert - 1].Start > span.Start)
                insert--;
            spans.Insert(insert, span);
        }

        private static void RemoveWhere(BaseCustomEvent ev, Predicate<Entry> match)
        {
            if (!entries.TryGetValue(ev, out var list))
                return;

            for (var i = list.Count - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (!match(entry))
                    continue;

                list.RemoveAt(i);
                RemoveNative(entry);
                Unrecord(entry);
                Version++;
            }

            if (list.Count == 0)
                entries.Remove(ev);
        }

        private static void RemoveNative(Entry entry)
        {
            if (!entry.Added)
            {
                for (var i = 0; i < pending.Count; i++)
                {
                    if (pending[i].Entry != entry)
                        continue;

                    pending[i].Data.Dispose();
                    pending.RemoveAt(i);
                    break;
                }

                return;
            }

            var target = entry.Kind == EntryKind.Component ? componentTimeline : timeline;
            target.RemoveEvent(entry.Id);
            entry.Added = false;
        }

        private static void Unrecord(Entry entry)
        {
            var track = entry.Track;
            if (track == null)
                return;

            var index = (int)entry.Name;
            track.Version++;
            if (entry.Kind == EntryKind.Path)
            {
                track.PathCounts[index]--;
                return;
            }

            track.Spans[index]?.RemoveAll(span => span.Order == entry.Order);
        }

        private static void FlushPending()
        {
            if (pending.Count == 0)
                return;

            AddPending(EntryKind.Value, Timeline);
            AddPending(EntryKind.Component, ComponentTimeline);
            foreach (var (data, _) in pending)
                data.Dispose();
            pending.Clear();
        }

        private static void AddPending(EntryKind kind, TimelineCoroutineManager target)
        {
            var count = 0;
            foreach (var (_, entry) in pending)
            {
                if ((entry.Kind == EntryKind.Component) == (kind == EntryKind.Component))
                    count++;
            }

            if (count == 0)
                return;

            var data = new EventData[count];
            var ids = new EventId[count];
            var added = new Entry[count];
            var next = 0;
            foreach (var (eventData, entry) in pending)
            {
                if ((entry.Kind == EntryKind.Component) != (kind == EntryKind.Component))
                    continue;

                data[next] = eventData;
                added[next++] = entry;
            }

            target.AddEvents(TimelineBpm, data, ids, count);
            for (var i = 0; i < count; i++)
            {
                added[i].Id = ids[i];
                added[i].Added = true;
            }
        }

        private static JSONNode ResolvePoints(JSONNode points)
        {
            if (points is not JSONString named)
                return points;

            return BeatSaberSongContainer.Instance.Map.PointDefinitions.TryGetValue(named.Value, out var definition)
                ? definition
                : null;
        }

        private static bool TryParsePoints(Entry entry, out BasePointDefinition points)
        {
            points = null;
            var source = ResolvePoints(entry.Points);
            if (source == null)
            {
                Debug.LogError($"Could not find point definition [{entry.Points.Value}]. "
                    + new AnimationLogContext(entry.Source, entry.Key, entry.Points).Describe());
                return false;
            }

            try
            {
                points = BasePointDefinition.Parse(source.ToString(), entry.Type, BaseProviderManager.Context);
                return true;
            }
            catch (TracksException e)
            {
                Debug.LogError("Could not load animation property. "
                    + $"{new AnimationLogContext(entry.Source, entry.Key, entry.Points).Describe()}\n{e.Message}");
                return false;
            }
        }

        private static void HookShutdown()
        {
            if (shutdownHooked)
                return;

            shutdownHooked = true;
            BaseProviderManager.ShuttingDown += Shutdown;
        }

        // Release the native objects before the base provider context and the plugin go away.
        private static void Shutdown()
        {
            foreach (var (data, _) in pending)
                data.Dispose();
            pending.Clear();
            entries.Clear();
            tracks.Clear();
            trackList.Clear();
            keys = Array.Empty<TrackKey>();
            values = Array.Empty<TrackValues>();
            timeline?.Dispose();
            componentTimeline?.Dispose();
            holder?.Dispose();
            timeline = null;
            componentTimeline = null;
            holder = null;
            evaluatedFrame = -1;
            Version++;
        }
    }

    // Reads one property of a track's batched values as a ChroMapper value type, without boxing.
    internal static class TrackValueReader<T>
        where T : struct
    {
        internal delegate bool Reader(in TrackValues values, PropertyNames name, out T value);

        internal static readonly Reader Read;

        static TrackValueReader()
        {
            if (typeof(T) == typeof(float))
                Read = (Reader)(object)new TrackValueReader<float>.Reader(ReadFloat);
            else if (typeof(T) == typeof(Vector3))
                Read = (Reader)(object)new TrackValueReader<Vector3>.Reader(ReadVector3);
            else if (typeof(T) == typeof(Quaternion))
                Read = (Reader)(object)new TrackValueReader<Quaternion>.Reader(ReadQuaternion);
            else if (typeof(T) == typeof(Color))
                Read = (Reader)(object)new TrackValueReader<Color>.Reader(ReadColor);
            else
                throw new NotSupportedException($"Unhandled track value type {typeof(T).Name}");
        }

        private static bool ReadFloat(in TrackValues values, PropertyNames name, out float value)
        {
            var result = name switch
            {
                PropertyNames.Dissolve => values.Dissolve,
                PropertyNames.DissolveArrow => values.DissolveArrow,
                PropertyNames.Time => values.Time,
                PropertyNames.Cuttable => values.Cuttable,
                PropertyNames.Attentuation => values.Attentuation,
                PropertyNames.FogOffset => values.FogOffset,
                PropertyNames.HeightFogStartY => values.HeightFogStartY,
                PropertyNames.HeightFogHeight => values.HeightFogHeight,
                _ => null
            };
            value = result.GetValueOrDefault();
            return result.HasValue;
        }

        private static bool ReadVector3(in TrackValues values, PropertyNames name, out Vector3 value)
        {
            var result = name switch
            {
                PropertyNames.Position => values.Position,
                PropertyNames.OffsetPosition => values.OffsetPosition,
                PropertyNames.LocalPosition => values.LocalPosition,
                PropertyNames.Scale => values.Scale,
                _ => null
            };
            value = result.GetValueOrDefault().ToUnity();
            return result.HasValue;
        }

        private static bool ReadQuaternion(in TrackValues values, PropertyNames name, out Quaternion value)
        {
            var result = name switch
            {
                PropertyNames.Rotation => values.Rotation,
                PropertyNames.OffsetRotation => values.OffsetRotation,
                PropertyNames.LocalRotation => values.LocalRotation,
                _ => null
            };
            value = result.GetValueOrDefault().ToUnity();
            return result.HasValue;
        }

        private static bool ReadColor(in TrackValues values, PropertyNames name, out Color value)
        {
            var result = name == PropertyNames.Color ? values.Color : null;
            value = result.GetValueOrDefault().ToUnityColor();
            return result.HasValue;
        }
    }

    // Reads one property of a batched path sample as a ChroMapper value type, without boxing.
    internal static class PathValueReader<T>
        where T : struct
    {
        internal delegate bool Reader(in TrackPathValues values, PropertyNames name, out T value);

        internal static readonly Reader Read;

        static PathValueReader()
        {
            if (typeof(T) == typeof(float))
                Read = (Reader)(object)new PathValueReader<float>.Reader(ReadFloat);
            else if (typeof(T) == typeof(Vector3))
                Read = (Reader)(object)new PathValueReader<Vector3>.Reader(ReadVector3);
            else if (typeof(T) == typeof(Quaternion))
                Read = (Reader)(object)new PathValueReader<Quaternion>.Reader(ReadQuaternion);
            else if (typeof(T) == typeof(Color))
                Read = (Reader)(object)new PathValueReader<Color>.Reader(ReadColor);
            else
                throw new NotSupportedException($"Unhandled path value type {typeof(T).Name}");
        }

        private static bool ReadFloat(in TrackPathValues values, PropertyNames name, out float value)
        {
            var result = name switch
            {
                PropertyNames.Dissolve => values.Dissolve,
                PropertyNames.DissolveArrow => values.DissolveArrow,
                PropertyNames.Cuttable => values.Cuttable,
                _ => null
            };
            value = result.GetValueOrDefault();
            return result.HasValue;
        }

        private static bool ReadVector3(in TrackPathValues values, PropertyNames name, out Vector3 value)
        {
            var result = name switch
            {
                PropertyNames.Position => values.Position,
                PropertyNames.OffsetPosition => values.OffsetPosition,
                PropertyNames.LocalPosition => values.LocalPosition,
                PropertyNames.DefinitePosition => values.DefinitePosition,
                PropertyNames.Scale => values.Scale,
                _ => null
            };
            value = result.GetValueOrDefault().ToUnity();
            return result.HasValue;
        }

        private static bool ReadQuaternion(in TrackPathValues values, PropertyNames name, out Quaternion value)
        {
            var result = name switch
            {
                PropertyNames.Rotation => values.Rotation,
                PropertyNames.OffsetRotation => values.OffsetRotation,
                PropertyNames.LocalRotation => values.LocalRotation,
                _ => null
            };
            value = result.GetValueOrDefault().ToUnity();
            return result.HasValue;
        }

        private static bool ReadColor(in TrackPathValues values, PropertyNames name, out Color value)
        {
            var result = name == PropertyNames.Color ? values.Color : null;
            value = result.GetValueOrDefault().ToUnityColor();
            return result.HasValue;
        }
    }
}
