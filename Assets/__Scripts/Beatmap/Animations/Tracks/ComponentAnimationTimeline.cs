using System;
using System.Collections.Generic;
using Beatmap.Base.Customs;
using SimpleJSON;
using TracksRs;
using UnityEngine;
using TracksEasing = TracksRs.Easing;

namespace Beatmap.Animations.Tracks
{
    // One animated component parameter (fog attenuation, tube bloom alpha, ...). AnimateComponent is not
    // part of tracks-rs, so ChroMapper sequences these events itself; tracks-rs parses and samples the points.
    //
    // Rules follow Chroma's AnimateComponent (Chroma.Animation.AnimateComponent), on the song-BPM beat clock:
    // - Before the first event the value is Default (the component's authored value).
    // - The last event that has started is active; of two events at the same time, the later one wins.
    //   Starting an event stops the previous one on the same property.
    // - Progress is Easing(min(elapsed / duration, 1)), so the start shows the event's own first point and a
    //   zero duration shows its last point at once. After the duration the last point is held.
    // - AnimateComponent has no repeat. V2 fog properties come from AnimateTrack instead, which repeats as in
    //   Heck's CoroutineEvent: each iteration restarts at its boundary, then the last point is held.
    // - An event without points stops the animation and writes nothing, so the value showing at its start stays.
    internal sealed class ComponentAnimationTimeline : IDisposable
    {
        private sealed class Event
        {
            public BaseCustomEvent Source { get; set; }
            public float Start { get; set; }
            public float Duration { get; set; }
            public int Repeat { get; set; }
            public TracksEasing Easing { get; set; }
            // Null for an event that only stops the animation.
            public FloatPointDefinition Points { get; set; }
        }

        private readonly List<Event> events = new();

        public float Default;

        internal ComponentAnimationTimeline(float @default) => Default = @default;

        // The runtime's context is replaced on map load, so look it up each time.
        private static BaseProviderContext Context => TracksRuntimeHost.Current.Context;

        public bool IsEmpty => events.Count == 0;

        public float StartTime => events.Count > 0 ? events[0].Start : float.PositiveInfinity;

        // Adds an event's points for this property; null points add a stop. Repeats apply only when
        // repeats is set (V2 fog AnimateTrack). Returns false, after logging, when the points cannot be used.
        public bool Add(BaseCustomEvent ev, string key, JSONNode points, bool repeats)
        {
            if (points == null || points.IsNull)
            {
                var stop = new Event { Source = ev };
                SetTiming(stop);
                Insert(stop);
                return true;
            }

            var source = points;
            if (points is JSONString named)
            {
                if (!BeatSaberSongContainer.Instance.Map.PointDefinitions.TryGetValue(named.Value, out var definition))
                {
                    Debug.LogError($"Could not find point definition [{named.Value}]. {new AnimationLogContext(ev, key, points).Describe()}");
                    return false;
                }

                source = definition;
            }

            FloatPointDefinition parsed;
            try
            {
                parsed = FloatPointDefinition.Parse(source.ToString(), Context);
            }
            catch (TracksException e)
            {
                Debug.LogError($"Could not load animation property. {new AnimationLogContext(ev, key, points).Describe()}\n{e.Message}");
                return false;
            }

            Easings.TryParse(ev.DataEasing, out var easing);
            var item = new Event
            {
                Source = ev,
                Repeat = repeats ? Math.Max(ev.DataRepeat ?? 0, 0) : 0,
                Easing = easing,
                Points = parsed
            };
            SetTiming(item);
            Insert(item);
            return true;
        }

        // BPM changes move song-BPM beats: recompute every event's timing, keeping the order of equal starts.
        public void RefreshTiming()
        {
            var previous = events.ToArray();
            events.Clear();
            foreach (var item in previous)
            {
                SetTiming(item);
                Insert(item);
            }
        }

        private static void SetTiming(Event item)
        {
            item.Start = item.Source.SongBpmTime;
            item.Duration = TracksRuntimeHost.ToSongBpmDuration(item.Source.JsonTime, item.Source.DataDuration ?? 0f);
        }

        // Equal starts keep insertion order: the later event wins.
        private void Insert(Event item)
        {
            var insert = events.Count;
            while (insert > 0 && events[insert - 1].Start > item.Start) insert--;
            events.Insert(insert, item);
        }

        public void Remove(BaseCustomEvent ev)
        {
            for (var i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Source != ev) continue;
                events[i].Points?.Dispose();
                events.RemoveAt(i);
            }
        }

        public float Evaluate(float time)
        {
            var index = -1;
            for (var i = 0; i < events.Count; i++)
            {
                if (events[i].Start > time) break;
                index = i;
            }

            // A stop holds whatever was showing when it started: the earlier events evaluated at its start.
            while (index >= 0 && events[index].Points == null)
            {
                time = events[index].Start;
                index--;
            }

            if (index < 0) return Default;
            var ev = events[index];
            return ev.Points.InterpolateResult(Progress(ev, time), Context).Value;
        }

        // Eased progress of an event that has started; repeats restart at each iteration boundary.
        private static float Progress(Event ev, float time)
        {
            if (ev.Duration <= 0f) return 1f;
            var elapsed = time - ev.Start;
            if (elapsed >= ev.Duration * (ev.Repeat + 1)) return 1f;
            var local = elapsed - (ev.Duration * Mathf.Floor(elapsed / ev.Duration));
            return Easings.Evaluate(ev.Easing, Mathf.Clamp01(local / ev.Duration));
        }

        public void Clear()
        {
            foreach (var ev in events) ev.Points?.Dispose();
            events.Clear();
        }

        public void Dispose() => Clear();
    }
}
