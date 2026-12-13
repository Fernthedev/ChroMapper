using System;
using System.Collections.Generic;
using Beatmap.Base.Customs;
using SimpleJSON;

namespace Beatmap.Animations
{
    // One AnimateComponent property (fog or tube bloom), evaluated by the tracks-rs engine's component timeline.
    //
    // Heck runs AnimateComponent with the same coroutine rules as AnimateTrack: the last started event wins, repeats
    // restart, the final value holds. A null request stops the timeline without deleting earlier writes, so the
    // value written before it stays. Before the first request, the captured baseline (Default) applies.
    internal sealed class ComponentAnimationProperty
    {
        private readonly Action<float> setter;
        private readonly string channel = TracksEngine.CreateComponentChannel();
        private readonly List<BaseCustomEvent> requests = new();
        // Song-BPM beats of null requests, sorted, so a sample after one can hold the value written before it.
        private readonly List<(float Time, BaseCustomEvent Source)> stops = new();
        private int heldStop = -1;

        internal ComponentAnimationProperty(Action<float> setter, float baseline)
        {
            this.setter = setter;
            Default = baseline;
        }

        internal float Default { get; set; }

        internal float StartTime { get; private set; } = float.PositiveInfinity;

        internal bool IsEmpty() => requests.Count == 0;

        internal void Add(BaseCustomEvent source, string key, JSONNode points)
        {
            TracksEngine.AddComponentEvent(source, channel, key, points);
            requests.Add(source);
            if (points == null || points.IsNull)
                stops.Add((TracksEngine.ToSongTime(source.JsonTime), source));
            Refresh();
        }

        internal void RemoveEvent(BaseCustomEvent source)
        {
            TracksEngine.RemoveComponentEvent(source, channel);
            requests.RemoveAll(candidate => ReferenceEquals(candidate, source));
            stops.RemoveAll(stop => ReferenceEquals(stop.Source, source));
            Refresh();
        }

        // Drop every request, for a property its owner stops tracking.
        internal void Clear()
        {
            foreach (var source in requests)
                TracksEngine.RemoveComponentEvent(source, channel);
            requests.Clear();
            stops.Clear();
            Refresh();
        }

        // BPM edits move the requests' song-BPM beats. The engine re-times the events themselves.
        internal void RefreshBpmTiming()
        {
            for (var i = 0; i < stops.Count; i++)
                stops[i] = (TracksEngine.ToSongTime(stops[i].Source.JsonTime), stops[i].Source);
            Refresh();
        }

        // `time` is a JSON beat.
        internal void UpdateProperty(float time, bool stoppedSeek = false)
        {
            if (requests.Count == 0)
                return;

            var songTime = TracksEngine.ToSongTime(time);
            if (TracksEngine.ComponentValueAt(channel, songTime) is float value)
            {
                heldStop = -1;
                setter(value);
                return;
            }

            var stop = LastStopAtOrBefore(songTime);
            if (stop < 0)
            {
                // Before the first request.
                heldStop = -1;
                setter(Default);
                return;
            }

            // A stop holds what was written before it. Write that once, and again when a seek may have changed it.
            if (!stoppedSeek && heldStop == stop)
                return;

            heldStop = stop;
            if (TracksEngine.ComponentValueAt(channel, AnimateProperty<float>.GetPreviousTime(stops[stop].Time))
                is float held)
            {
                setter(held);
            }
        }

        private int LastStopAtOrBefore(float songTime)
        {
            var last = -1;
            for (var i = 0; i < stops.Count && stops[i].Time <= songTime; i++)
                last = i;
            return last;
        }

        private void Refresh()
        {
            stops.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            StartTime = float.PositiveInfinity;
            foreach (var source in requests)
                StartTime = Math.Min(StartTime, source.JsonTime);
            heldStop = -1;
        }
    }
}
