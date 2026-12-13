using System;
using System.Collections.Generic;
using Beatmap.Base.Customs;
using SimpleJSON;
using TracksRs;
using UnityEngine;

namespace Beatmap.Animations.Tracks
{
    // Turns AnimateTrack and AssignPathAnimation events into tracks-rs timeline events, one per
    // (track, property), and keeps what edits need: the event ids, how many events each property has,
    // which spelling (V2 or V3) set it, and the value events' timing (in song-BPM beats) for anchor lookups.
    //
    // Timing follows Heck's CoroutineEvent, evaluated at any song-BPM beat instead of stepped by coroutines:
    // the last started event on a property wins, repeats restart on each iteration boundary and then hold the
    // final value, events with no points clear the property, and path events blend from the previous path.
    //
    // Known deviation: points with a base provider. Heck's coroutine stops after the last repeat, so the value
    // freezes at the base value of that moment; an event that is already over when it fires samples the base
    // once. tracks-rs keeps evaluating the final point against the current base instead. This only shows for
    // bases that change over time (song time, variable NJS, head position, which is the editor camera here).
    // A seekable timeline cannot reproduce it for live bases, which have no history.
    internal sealed class AnimationEventCompiler
    {
        internal const string AnimateTrackType = "AnimateTrack";
        internal const string AssignPathAnimationType = "AssignPathAnimation";

        internal readonly struct ValueSpan
        {
            internal float Start { get; }
            internal float Duration { get; }
            internal int Repeat { get; }
            internal long Order { get; }

            internal ValueSpan(float start, float duration, int repeat, long order)
            {
                Start = start;
                Duration = duration;
                Repeat = repeat;
                Order = order;
            }
        }

        internal sealed class TrackState
        {
            internal TrackKey Key { get; set; }
            // Position of this track in TracksRuntimeHost.AllTracks, and so in the per-frame value batch.
            internal int Index { get; set; }
            internal int[] ValueCounts { get; } = new int[AnimationPropertyMap.Count];
            internal bool[] ValueLegacy { get; } = new bool[AnimationPropertyMap.Count];
            internal int[] PathCounts { get; } = new int[AnimationPropertyMap.Count];
            internal bool[] PathLegacy { get; } = new bool[AnimationPropertyMap.Count];
            internal List<ValueSpan>[] Spans { get; } = new List<ValueSpan>[AnimationPropertyMap.Count];

            internal bool HasValue(PropertyNames name) => ValueCounts[(int)name] > 0;

            internal bool HasValue(PropertyNames name, bool legacy) =>
                ValueCounts[(int)name] > 0 && ValueLegacy[(int)name] == legacy;

            internal bool HasDefinitePosition => PathCounts[(int)PropertyNames.DefinitePosition] > 0;
        }

        private sealed class Entry
        {
            public BaseCustomEvent Source { get; set; }
            public string Track { get; set; }
            public bool Path { get; set; }
            public PropertyNames Name { get; set; }
            public EventId Id { get; set; }
            public long Order { get; set; }
        }

        private readonly TracksRuntimeHost host;
        private readonly Dictionary<BaseCustomEvent, List<Entry>> entries = new();
        private readonly Dictionary<string, TrackState> tracks = new();
        private readonly List<(EventData Data, Entry Entry)> pending = new();
        private long order;
        private bool bulk;

        internal AnimationEventCompiler(TracksRuntimeHost host) => this.host = host;

        internal TrackState GetTrack(string name)
        {
            if (!tracks.TryGetValue(name, out var state))
            {
                var index = host.GetOrCreateTrackIndex(name);
                state = new TrackState { Key = host.AllTracks[index], Index = index };
                tracks.Add(name, state);
            }

            return state;
        }

        internal bool TryGetTrack(string name, out TrackState state) => tracks.TryGetValue(name, out state);

        // Map loading adds thousands of events; collect them and add them to the timeline in one call.
        internal void BeginBulk() => bulk = true;

        internal void CommitBulk()
        {
            bulk = false;
            Flush(host.Timeline, pending);
        }

        internal void Add(BaseCustomEvent ev, string track)
        {
            var path = ev.Type == AssignPathAnimationType;
            if (!path && ev.Type != AnimateTrackType) return;
            if (ev.Data == null) return;

            var state = GetTrack(track);
            var start = ev.SongBpmTime;
            var duration = TracksRuntimeHost.ToSongBpmDuration(ev.JsonTime, ev.DataDuration ?? 0f);
            // Path events do not repeat.
            var repeat = path ? 0 : Math.Max(ev.DataRepeat ?? 0, 0);

            Easings.TryParse(ev.DataEasing, out var easing);

            foreach (var pair in ev.Data)
            {
                var found = path
                    ? AnimationPropertyMap.TryGetPathProperty(pair.Key, out var property)
                    : AnimationPropertyMap.TryGetTrackProperty(pair.Key, out property);
                if (!found) continue;

                // A null value is an event without points: from its start the property is no longer written,
                // and objects already holding a value keep it.
                BasePointDefinition points = null;
                if (pair.Value != null && !pair.Value.IsNull
                    && !TryParsePoints(pair.Key, pair.Value, property.Type, ev, out points))
                {
                    continue;
                }

                var entry = new Entry
                {
                    Source = ev, Track = track, Path = path, Name = property.Name, Order = order++
                };
                var kind = path ? TracksEventKind.AssignPathAnimation : TracksEventKind.AnimateTrack;
                EventData data;
                try
                {
                    data = EventData.Create(duration, easing, (uint)repeat, start,
                        EventTarget.ByProperty(kind, property.Name), points, state.Key);
                }
                finally
                {
                    points?.Dispose();
                }

                Record(state, entry, property, new ValueSpan(start, duration, repeat, entry.Order));
                if (bulk)
                {
                    pending.Add((data, entry));
                }
                else
                {
                    using (data)
                        entry.Id = host.Timeline.AddEvent(TracksRuntimeHost.TimelineBpm, data);
                }
            }
        }

        // Remove an event's timeline entries for one track. Value properties left without events are
        // returned, so their targets can restore what the animation overwrote.
        internal void Remove(BaseCustomEvent ev, string track, List<(PropertyNames Name, bool Legacy)> emptied = null)
        {
            if (!entries.TryGetValue(ev, out var list)) return;
            if (!tracks.TryGetValue(track, out var state)) return;

            for (var i = list.Count - 1; i >= 0; i--)
            {
                var entry = list[i];
                if (entry.Track != track) continue;
                list.RemoveAt(i);
                if (!RemovePending(entry))
                    host.Timeline.RemoveEvent(entry.Id);

                var index = (int)entry.Name;
                if (entry.Path)
                {
                    state.PathCounts[index]--;
                    continue;
                }

                state.ValueCounts[index]--;
                var spans = state.Spans[index];
                spans?.RemoveAll(span => span.Order == entry.Order);
                if (state.ValueCounts[index] == 0)
                    emptied?.Add((entry.Name, state.ValueLegacy[index]));
            }

            if (list.Count == 0) entries.Remove(ev);
        }

        // Events start at song-BPM beats, which move when BPM events change. Re-add every event, in its
        // original order: of two events at the same time, the one added later wins.
        internal void RefreshTiming()
        {
            var first = new Dictionary<(BaseCustomEvent Event, string Track), long>();
            foreach (var pair in entries)
            {
                foreach (var entry in pair.Value)
                {
                    var key = (pair.Key, entry.Track);
                    if (!first.TryGetValue(key, out var existing) || entry.Order < existing)
                        first[key] = entry.Order;
                }
            }

            var sources = new List<(BaseCustomEvent Event, string Track)>(first.Keys);
            sources.Sort((a, b) => first[a].CompareTo(first[b]));

            foreach (var (ev, track) in sources) Remove(ev, track);
            foreach (var (ev, track) in sources) Add(ev, track);
        }

        // Song-BPM beat at which an AnimateTrack value was last written, for a property that has finished:
        // a completed world position stays in its parent's frame at that write.
        internal static float GetTransformAnchorTime(TrackState state, PropertyNames name, float time)
        {
            var spans = state.Spans[(int)name];
            if (spans == null || spans.Count == 0) return time;

            var current = 0;
            for (var i = 0; i < spans.Count; i++)
            {
                if (spans[i].Start > time) break;
                current = i;
            }

            var span = spans[current];
            var occurrence = 0;
            if (span.Duration > 0f && time > span.Start)
                occurrence = Mathf.Clamp(Mathf.FloorToInt((time - span.Start) / span.Duration), 0, span.Repeat);

            var start = span.Start + (occurrence * span.Duration);
            var end = start + span.Duration;
            if (time < end) return time;
            if (span.Duration == 0f) return end;
            if (end == 0f) return -float.Epsilon;

            // The previous representable value keeps a parent cut at the endpoint after the write.
            var bits = BitConverter.SingleToInt32Bits(end);
            return BitConverter.Int32BitsToSingle(end > 0f ? bits - 1 : bits + 1);
        }

        internal void Reset()
        {
            foreach (var (data, _) in pending) data.Dispose();
            pending.Clear();
            entries.Clear();
            // Track states outlive maps (TrackAnimators keep them); only their event bookkeeping resets.
            foreach (var state in tracks.Values)
            {
                Array.Clear(state.ValueCounts, 0, state.ValueCounts.Length);
                Array.Clear(state.ValueLegacy, 0, state.ValueLegacy.Length);
                Array.Clear(state.PathCounts, 0, state.PathCounts.Length);
                Array.Clear(state.PathLegacy, 0, state.PathLegacy.Length);
                foreach (var spans in state.Spans) spans?.Clear();
            }

            bulk = false;
        }

        private void Record(TrackState state, Entry entry, AnimationProperty property, ValueSpan span)
        {
            if (!entries.TryGetValue(entry.Source, out var list))
            {
                list = new();
                entries.Add(entry.Source, list);
            }

            list.Add(entry);
            var index = (int)property.Name;
            if (entry.Path)
            {
                state.PathCounts[index]++;
                state.PathLegacy[index] = property.Legacy;
                return;
            }

            state.ValueCounts[index]++;
            state.ValueLegacy[index] = property.Legacy;
            var spans = state.Spans[index] ??= new();
            // Keep start order; equal starts keep insertion order, matching which event the timeline uses.
            var insert = spans.Count;
            while (insert > 0 && spans[insert - 1].Start > span.Start) insert--;
            spans.Insert(insert, span);
        }

        private bool TryParsePoints(string key, JSONNode node, TracksValueType type, BaseCustomEvent ev,
            out BasePointDefinition points)
        {
            points = null;
            var source = node;
            if (node is JSONString named)
            {
                if (!BeatSaberSongContainer.Instance.Map.PointDefinitions.TryGetValue(named.Value, out var definition))
                {
                    Debug.LogError($"Could not find point definition [{named.Value}]. {new AnimationLogContext(ev, key, node).Describe()}");
                    return false;
                }

                source = definition;
            }

            try
            {
                points = BasePointDefinition.Parse(source.ToString(), type, host.Context);
                return true;
            }
            catch (TracksException e)
            {
                Debug.LogError($"Could not load animation property. {new AnimationLogContext(ev, key, node).Describe()}\n{e.Message}");
                return false;
            }
        }

        // An event removed before its bulk commit is dropped from the queue instead of the timeline.
        private bool RemovePending(Entry entry)
        {
            if (!bulk) return false;
            for (var i = 0; i < pending.Count; i++)
            {
                if (pending[i].Entry != entry) continue;
                pending[i].Data.Dispose();
                pending.RemoveAt(i);
                return true;
            }

            return false;
        }

        private static void Flush(TimelineCoroutineManager timeline, List<(EventData Data, Entry Entry)> pending)
        {
            if (pending.Count == 0) return;

            var data = new EventData[pending.Count];
            var ids = new EventId[pending.Count];
            for (var i = 0; i < data.Length; i++) data[i] = pending[i].Data;
            try
            {
                timeline.AddEvents(TracksRuntimeHost.TimelineBpm, data, ids, data.Length);
                for (var i = 0; i < ids.Length; i++) pending[i].Entry.Id = ids[i];
            }
            finally
            {
                foreach (var item in data) item.Dispose();
                pending.Clear();
            }
        }
    }
}
