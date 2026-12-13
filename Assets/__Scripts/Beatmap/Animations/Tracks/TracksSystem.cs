using System;
using System.Collections.Generic;
using TracksRs;
using Unity.Profiling;
using UnityEngine;

namespace Beatmap.Animations.Tracks
{
    // Something that animates from the tracks clock but is not a track or a gameplay object (fog, tube bloom).
    internal interface ITracksDriven
    {
        bool IsDriven { get; }
        void TracksTick(float songBpmTime);
    }

    // The only per-frame driver of track animation. It runs before other scripts and, each frame:
    // 1. writes base values and advances smoothing,
    // 2. applies the event timeline to the native tracks at the song-BPM beat,
    // 3. reads every track's values in one native call and lets each TrackAnimator push them to its children,
    // 4. ticks component animators (fog, tube bloom),
    // 5. samples the path animation of every registered gameplay object in one native call per kind.
    // ObjectAnimators then read their path values in their own Update.
    [DefaultExecutionOrder(-50)]
    public sealed class TracksSystem : MonoBehaviour
    {
        private static readonly ProfilerMarker applyMarker = new("TracksSystem.Apply");
        private static readonly ProfilerMarker trackValuesMarker = new("TracksSystem.TrackValues");
        private static readonly ProfilerMarker componentsMarker = new("TracksSystem.Components");
        private static readonly ProfilerMarker pathsMarker = new("TracksSystem.Paths");

        public static TracksSystem Active { get; private set; }

        private TracksRuntimeHost host;
        private AudioTimeSyncController atsc;

        private readonly List<TrackAnimator> trackAnimators = new();
        private readonly List<ITracksDriven> driven = new();
        private readonly List<ObjectAnimator> objectAnimators = new();

        private TrackKey[] keys = Array.Empty<TrackKey>();
        private TrackValues[] values = Array.Empty<TrackValues>();

        // Path batch buffers, grown on demand and reused every frame.
        private PathQuery[] queries = new PathQuery[256];
        private TrackPathValues[] pathResults = new TrackPathValues[256];
        private int queryCount;
        private PathPropertiesMap[] maps = new PathPropertiesMap[64];
        private float[] mapTimes = new float[64];
        private TrackPathValues[] mapResults = new TrackPathValues[64];
        private int mapCount;

        internal int PathFrame { get; private set; } = -1;
        internal ReadOnlySpan<TrackPathValues> PathResults => pathResults.AsSpan(0, queryCount);
        internal ReadOnlySpan<TrackPathValues> MapResults => mapResults.AsSpan(0, mapCount);

        private void Awake() => Active = this;

        private void OnEnable()
        {
            if (atsc != null) atsc.OnTimeChangedEarly += OnStoppedTimeChanged;
        }

        private void OnDisable()
        {
            if (atsc != null) atsc.OnTimeChangedEarly -= OnStoppedTimeChanged;
        }

        private void OnDestroy()
        {
            if (Active == this) Active = null;
        }

        internal void Bind(TracksRuntimeHost host, AudioTimeSyncController atsc)
        {
            OnDisable();
            this.host = host;
            this.atsc = atsc;
            if (isActiveAndEnabled) OnEnable();
        }

        internal void Register(TrackAnimator animator)
        {
            if (!trackAnimators.Contains(animator)) trackAnimators.Add(animator);
        }

        internal void Register(ITracksDriven animator)
        {
            if (!driven.Contains(animator)) driven.Add(animator);
        }

        internal void Unregister(ITracksDriven animator) => driven.Remove(animator);

        internal void Register(ObjectAnimator animator)
        {
            if (animator.SystemIndex >= 0) return;
            animator.SystemIndex = objectAnimators.Count;
            objectAnimators.Add(animator);
        }

        internal void Unregister(ObjectAnimator animator)
        {
            var index = animator.SystemIndex;
            if (index < 0 || index >= objectAnimators.Count || objectAnimators[index] != animator) return;
            var last = objectAnimators.Count - 1;
            objectAnimators[index] = objectAnimators[last];
            objectAnimators[index].SystemIndex = index;
            objectAnimators.RemoveAt(last);
            animator.SystemIndex = -1;
        }

        private void Update()
        {
            if (host == null || atsc == null) return;

            host.Tick(Time.deltaTime);
            EvaluateTracks();
            PushTracks(false);

            using (componentsMarker.Auto())
            {
                var songBpmTime = atsc.CurrentSongBpmTime;
                foreach (var target in driven)
                {
                    if (target.IsDriven) target.TracksTick(songBpmTime);
                }
            }

            SamplePaths();
        }

        // Stopped seeks apply track values before the frame renders, ahead of ObjectAnimator.OnTimeChanged.
        private void OnStoppedTimeChanged()
        {
            if (host == null || atsc.IsPlaying) return;
            EvaluateTracks();
            PushTracks(true);
        }

        // Apply the timeline at the current time and read every track's values.
        // Edits call this so their structural changes are visible at once.
        internal void EvaluateTracks()
        {
            if (host == null || atsc == null) return;

            using (applyMarker.Auto())
                host.Apply(atsc.CurrentSongBpmTime);

            using (trackValuesMarker.Auto())
            {
                var all = host.AllTracks;
                // rebuild the buffers if the number of tracks changed, so we can read all values in one native call.
                if (keys.Length != all.Count)
                {
                    keys = new TrackKey[all.Count];
                    values = new TrackValues[all.Count];
                    for (var i = 0; i < keys.Length; i++) keys[i] = all[i];
                }

                host.Holder.GetValues(keys, values);
            }
        }

        internal ref readonly TrackValues GetValues(int index) => ref values[index];

        internal bool HasValues(int index) => index >= 0 && index < values.Length;

        private void PushTracks(bool stoppedSeek)
        {
            foreach (var animator in trackAnimators)
            {
                if (animator == null || !animator.isActiveAndEnabled) continue;
                animator.ReceiveValues(stoppedSeek);
            }
        }

        private void SamplePaths()
        {
            using var _ = pathsMarker.Auto();
            queryCount = 0;
            mapCount = 0;

            foreach (var animator in objectAnimators)
            {
                if (!animator.isActiveAndEnabled) continue;

                var needed = animator.PathQueryCount;
                if (queryCount + needed > queries.Length)
                {
                    var size = Math.Max(queries.Length * 2, queryCount + needed);
                    Array.Resize(ref queries, size);
                    Array.Resize(ref pathResults, size);
                }

                if (mapCount == maps.Length)
                {
                    Array.Resize(ref maps, maps.Length * 2);
                    Array.Resize(ref mapTimes, maps.Length);
                    Array.Resize(ref mapResults, maps.Length);
                }

                animator.WritePathQueries(queries, ref queryCount, maps, mapTimes, ref mapCount);
            }

            if (queryCount > 0)
                host.Holder.GetPathValues(queries.AsSpan(0, queryCount), pathResults.AsSpan(0, queryCount), host.Context);
            if (mapCount > 0)
            {
                PathPropertiesMap.GetValues(maps.AsSpan(0, mapCount), mapTimes.AsSpan(0, mapCount),
                    mapResults.AsSpan(0, mapCount), host.Context);
            }

            // Release map references so pooled objects' maps are not kept alive by the buffer.
            Array.Clear(maps, 0, mapCount);
            PathFrame = Time.frameCount;
        }
    }
}
