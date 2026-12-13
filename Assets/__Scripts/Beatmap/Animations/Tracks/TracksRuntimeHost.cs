using System;
using System.Collections.Generic;
using TracksRs;
using UnityEngine;
using NativeTrack = TracksRs.Track;

namespace Beatmap.Animations.Tracks
{
    // Owns the tracks-rs objects for the editor scene: the base values, every named track, and the event
    // timeline. Like Heck, every event runs on song time: here the song-BPM beat, which follows BPM changes.
    // The timeline uses 60 BPM, so one song-BPM beat is one timeline second.
    public sealed class TracksRuntimeHost : IDisposable
    {
        internal const float TimelineBpm = 60f;

        public static TracksRuntimeHost Current { get; private set; }

        // Base values and smoothing state. Recreated on every map load, so smoothed bases (".s" suffixes) start
        // fresh like a new Heck level; read it when needed rather than keeping a reference.
        public BaseProviderContext Context { get; private set; }
        public TracksHolder Holder { get; }
        public TimelineCoroutineManager Timeline { get; }
        internal AnimationEventCompiler Events { get; }
        internal BaseProviderFeeder Bases { get; }

        private readonly Dictionary<string, int> indices = new();
        private readonly List<TrackKey> allKeys = new();
        private bool disposed;

        public TracksRuntimeHost(CameraManager cameraManager, VariableNJSProvider njsProvider)
        {
            Context = new BaseProviderContext();
            Holder = new TracksHolder();
            Timeline = new TimelineCoroutineManager();
            Events = new AnimationEventCompiler(this);
            Bases = new BaseProviderFeeder(cameraManager, njsProvider);
            Current = this;
            ShutdownHooks.Install();
        }

        public IReadOnlyList<TrackKey> AllTracks => allKeys;

        public TrackKey GetOrCreateTrack(string name) => allKeys[GetOrCreateTrackIndex(name)];

        // Tracks are never removed, so an index into AllTracks stays valid for the host's lifetime.
        public int GetOrCreateTrackIndex(string name)
        {
            if (indices.TryGetValue(name, out var index)) return index;

            // AddTrack takes ownership of the wrapper.
            var key = Holder.AddTrack(new NativeTrack(name));
            index = allKeys.Count;
            indices.Add(name, index);
            allKeys.Add(key);
            return index;
        }

        // Write base values, then the timeline's state, into the tracks.
        public void Apply(float songBpmTime)
        {
            Bases.Write(Context);
            Timeline.Apply(songBpmTime, Context, Holder);
        }

        // Advance base value smoothing (".s" suffixes) once per frame.
        public void Tick(float deltaTime) => Context.Update(deltaTime);

        // An AnimateTrack value at any song-BPM beat, without touching the tracks. Null before the first event.
        public TracksValue? ValueAt(float songBpmTime, TrackKey key, PropertyNames property) =>
            Timeline.ValueAt(songBpmTime, key,
                EventTarget.ByProperty(TracksEventKind.AnimateTrack, property), Context);

        // An event duration, authored in beats, in song-BPM beats. Used for every animation event type.
        //
        // Heck (Heck.Animation.Events.CoroutineEvent.StartEventCoroutine) converts the duration to seconds once,
        // when the event's callback is evaluated, using the BPM current at that moment
        // (60 * duration / _bpmController.currentBpm). The callback runs at the event's start, so that is
        // the BPM at the start, and BPM changes during the event do not stretch it. In song-BPM beats that is
        // duration * songBpm / bpmAtStart.
        //
        // A BPM change on the same beat as the event counts as current (inclusive lookup). This assumes Heck's
        // BPM controller has already applied it when the custom event fires.
        //
        // Not the integrated conversion, JsonTimeToSongBpmTime(start + duration) - JsonTimeToSongBpmTime(start),
        // which old ChroMapper used for path events; its AnimateTrack code used raw JSON beats instead.
        internal static float ToSongBpmDuration(float jsonStart, float duration)
        {
            var map = BeatSaberSongContainer.Instance != null ? BeatSaberSongContainer.Instance.Map : null;
            if (duration == 0f || map?.SongBpm is not { } songBpm) return duration;
            var bpm = map.BpmAtJsonTime(jsonStart) ?? songBpm;
            return bpm > 0f ? duration * (songBpm / bpm) : duration;
        }

        // Bumped on every map load, so caches built for the previous map can tell they are stale.
        public int MapGeneration { get; private set; }

        private string namedPointDefinitionsJson;

        // The map's pointDefinitions as one JSON object, for parsing objects' own animation.
        internal string NamedPointDefinitionsJson
        {
            get
            {
                if (namedPointDefinitionsJson != null) return namedPointDefinitionsJson;
                var node = new SimpleJSON.JSONObject();
                var map = BeatSaberSongContainer.Instance != null ? BeatSaberSongContainer.Instance.Map : null;
                if (map != null)
                {
                    foreach (var pair in map.PointDefinitions) node[pair.Key] = pair.Value;
                }

                return namedPointDefinitionsJson = node.ToString();
            }
        }

        // Track keys stay valid across maps; only their events and values are discarded.
        public void ResetForMapLoad()
        {
            MapGeneration++;
            namedPointDefinitionsJson = null;
            Events.Reset();
            Timeline.Clear();
            foreach (var key in allKeys)
                Holder.TryGetTrackMut(key)?.Reset();

            // Everything parsed against the old context was cleared above, or is rebuilt per map generation.
            var previous = Context;
            Context = new BaseProviderContext();
            previous.Dispose();
            Bases.Reset(Context);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Events.Reset();
            Timeline.Dispose();
            Holder.Dispose();
            Bases.Dispose();
            Context.Dispose();
            indices.Clear();
            allKeys.Clear();
            if (Current == this) Current = null;
        }

        // Stop finalizers from calling into the native plugin while Unity unloads it.
        private static class ShutdownHooks
        {
            private static bool installed;

            internal static void Install()
            {
                if (installed) return;
                installed = true;
                Application.quitting += Shutdown;
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
#endif
            }

            private static void Shutdown()
            {
                Current?.Dispose();
                TracksRuntime.Shutdown();
            }
        }
    }
}
