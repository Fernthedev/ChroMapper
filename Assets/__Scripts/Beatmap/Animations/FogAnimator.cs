using System.Collections.Generic;
using UnityEngine;

using Beatmap.Animations.Tracks;
using Beatmap.Base.Customs;
using SimpleJSON;

namespace Beatmap.Animations
{
    // Fog animation writes the preview renderer's environment parameters rather than object transforms.
    public class FogAnimator : MonoBehaviour, ITracksDriven
    {
        private const string ComponentKey = "BloomFogEnvironment";
        private const string AttenuationKey = "attenuation";
        private const string OffsetKey = "offset";
        private const string HeightKey = "height";
        private const string StartYKey = "startY";
        private const string LegacyAttenuationKey = "_attenuation";
        private const string LegacyOffsetKey = "_offset";
        private const string LegacyHeightKey = "_height";
        private const string LegacyStartYKey = "_startY";

        public AudioTimeSyncController Atsc;
        public BeatmapRuntimeContext Context;

        private readonly Dictionary<string, ComponentAnimationTimeline> animatedProperties = new();
        private readonly Dictionary<string, float> baselines = new();
        // Keep a reusable snapshot so removing events can delete dictionary entries during iteration.
        private readonly List<KeyValuePair<string, ComponentAnimationTimeline>> properties = new(4);
        private bool baselineCaptured;
        // Fog events take effect only when this track owns the fog component or is selected by AssignFogTrack.
        private bool hasComponentEvents;
        private bool hasFogComponentTarget;
        private LegacyFogBinding legacyBinding;
        private bool controlsLegacyBinding;

        private void Awake()
        {
            if (TracksSystem.Active != null) TracksSystem.Active.Register(this);
        }

        private void OnDestroy()
        {
            if (TracksSystem.Active != null) TracksSystem.Active.Unregister(this);
            foreach (var property in animatedProperties.Values) property.Dispose();
        }

        bool ITracksDriven.IsDriven => isActiveAndEnabled;

        // Driven by TracksSystem each frame.
        void ITracksDriven.TracksTick(float songBpmTime) => PushAt(songBpmTime);

        public void AddEvent(BaseCustomEvent ev, bool refresh = true)
        {
            if (ev.Data?[ComponentKey] is not JSONObject component) return;

            hasComponentEvents = true;

            foreach (var jprop in component)
            {
                switch (jprop.Key)
                {
                    case AttenuationKey:
                    case OffsetKey:
                    case HeightKey:
                    case StartYKey:
                        break;
                    default:
                        continue;
                }

                // Null points stop the animation and leave the current fog value in place.
                AddProperty(jprop.Key, jprop.Value, ev, false);
            }

            if (refresh) RefreshProperties();
        }

        // V2 stores fog parameters on AnimateTrack; normalize their names to the V3 component names.
        public void AddLegacyEvent(BaseCustomEvent ev, bool refresh = true)
        {
            foreach (var jprop in ev.Data)
            {
                var key = jprop.Key switch
                {
                    LegacyAttenuationKey => AttenuationKey,
                    LegacyOffsetKey => OffsetKey,
                    LegacyHeightKey => HeightKey,
                    LegacyStartYKey => StartYKey,
                    _ => null
                };
                if (key == null) continue;

                // AnimateTrack repeats. Null clears the track property; this assumes Chroma's V2 fog then stops
                // writing (keeping the current value) rather than restoring the authored value. Not checked against Chroma.
                AddProperty(key, jprop.Value, ev, true);
            }

            if (refresh) RefreshProperties();
        }

        public void CompleteEventLoad() => RefreshProperties();

        // Events may load before fog is attached. Apply them only after this track becomes the component owner.
        public void BindFogComponentTarget()
        {
            hasFogComponentTarget = true;
            RefreshEnabled();
        }

        // Only the controller updates the shared assignment timeline, preventing competing fog writes.
        public void SetLegacyBinding(LegacyFogBinding binding, bool controller)
        {
            legacyBinding = binding;
            controlsLegacyBinding = controller;
            RefreshEnabled();
        }

        private void AddProperty(string key, JSONNode points, BaseCustomEvent ev, bool repeats)
        {
            // Points that fail to load are logged and skipped. Do not keep an empty property for them.
            var property = GetProperty(key);
            if (!property.Add(ev, key, points, repeats) && property.IsEmpty)
                RemoveProperty(key);
        }

        private void RemoveProperty(string key)
        {
            if (!animatedProperties.TryGetValue(key, out var property)) return;
            property.Dispose();
            animatedProperties.Remove(key);
        }

        // Drop properties left without events, restoring the authored fog value.
        public void RemoveEvent(BaseCustomEvent ev)
        {
            var ownsFog = hasFogComponentTarget
                || (legacyBinding != null && legacyBinding.IsAssignedTo(this, Atsc.CurrentSongBpmTime));
            foreach (var pair in properties)
            {
                var prop = pair.Value;
                prop.Remove(ev);
                if (prop.IsEmpty)
                {
                    if (ownsFog && baselines.TryGetValue(pair.Key, out var baseline))
                    {
                        WriteParam(pair.Key, baseline);
                    }

                    RemoveProperty(pair.Key);
                }
            }

            RefreshProperties();
            Context.NotifyBloomFogParamsChanged();
            PushOnStoppedTimeChanged();
        }

        private void RefreshProperties()
        {
            properties.Clear();
            foreach (var pair in animatedProperties)
                properties.Add(pair);

            RefreshEnabled();
        }

        private void RefreshEnabled() =>
            enabled = (properties.Count > 0 && hasComponentEvents && hasFogComponentTarget)
                || controlsLegacyBinding;

        // Apply stopped-time seeks before the frame renders.
        public void PushOnStoppedTimeChanged()
        {
            if (!isActiveAndEnabled || Atsc == null || Atsc.IsPlaying) return;
            PushAt(Atsc.CurrentSongBpmTime);
        }

        private void PushAt(float time)
        {
            if (controlsLegacyBinding)
            {
                legacyBinding.PushAt(time);
            }

            if (!hasComponentEvents || !hasFogComponentTarget || properties.Count == 0) return;

            PushValuesAt(time);
        }

        // The assignment timeline can read an inactive track without enabling its Update.
        public void PushLegacyValuesAt(float time)
        {
            PushValuesAt(time);
        }

        private void PushValuesAt(float time)
        {

            // Capture authored fog values after enhancements load, before the first animation write.
            // These become the defaults when seeking before the first event.
            if (!baselineCaptured)
            {
                baselineCaptured = true;
                foreach (var pair in animatedProperties)
                {
                    if (!baselines.TryGetValue(pair.Key, out var baseline))
                    {
                        baseline = ReadParam(pair.Key);
                        baselines.Add(pair.Key, baseline);
                    }

                    pair.Value.Default = baseline;
                }
            }

            for (var i = 0; i < properties.Count; ++i)
            {
                // Evaluate before the first event too, so backward seeks restore the captured defaults.
                WriteParam(properties[i].Key, properties[i].Value.Evaluate(time));
            }

            // Publish descriptor changes to the renderer's shader globals.
            Context.NotifyBloomFogParamsChanged();
        }

        // Named tracks survive map loads; their animations and captured defaults must not.
        public void ResetForMapLoad()
        {
            foreach (var property in animatedProperties.Values) property.Dispose();
            animatedProperties.Clear();
            baselines.Clear();
            properties.Clear();
            baselineCaptured = false;
            hasComponentEvents = false;
            hasFogComponentTarget = false;
            legacyBinding = null;
            controlsLegacyBinding = false;
            enabled = false;
        }

        // Component events run on song-BPM beats, which BPM edits move.
        public void RefreshBpmTiming()
        {
            foreach (var pair in properties) pair.Value.RefreshTiming();
            PushOnStoppedTimeChanged();
        }

        private ComponentAnimationTimeline GetProperty(string key)
        {
            if (!animatedProperties.TryGetValue(key, out var prop))
            {
                prop = new ComponentAnimationTimeline(
                    baselines.TryGetValue(key, out var baseline) ? baseline : 0f);
                animatedProperties[key] = prop;
                baselineCaptured = false;
            }

            return prop;
        }

        private float ReadParam(string key)
        {
            var parameters = Context.Descriptor.BloomFogParams;
            return key switch
            {
                AttenuationKey => parameters.Attenuation,
                OffsetKey => parameters.Offset,
                HeightKey => parameters.Height,
                StartYKey => parameters.StartY,
                _ => 0f
            };
        }

        private void WriteParam(string key, float value)
        {
            var parameters = Context.Descriptor.BloomFogParams;
            switch (key)
            {
                case AttenuationKey:
                    parameters.Attenuation = value;
                    break;
                case OffsetKey:
                    parameters.Offset = value;
                    break;
                case HeightKey:
                    parameters.Height = value;
                    break;
                case StartYKey:
                    parameters.StartY = value;
                    break;
            }
        }
    }

    // Keep assignments in beat order so playback and backward seeks choose the same fog track.
    public sealed class LegacyFogBinding
    {
        // Ordered by beat. Compared on the events' song-BPM beats, which follow BPM edits.
        private readonly List<(BaseCustomEvent Event, FogAnimator Animator)> assignments = new();
        private readonly BeatmapRuntimeContext context;
        private bool baselineCaptured;
        private float attenuation;
        private float offset;
        private float height;
        private float startY;

        public LegacyFogBinding(BeatmapRuntimeContext context) => this.context = context;

        public void Add(BaseCustomEvent ev, FogAnimator animator) => assignments.Add((ev, animator));

        private int GetAssignmentIndex(float songBpmTime) =>
            assignments.AsSpan().UpperBoundBy(songBpmTime, assignment => assignment.Event.SongBpmTime) - 1;

        internal bool IsAssignedTo(FogAnimator animator, float time)
        {
            var index = GetAssignmentIndex(time);
            return index >= 0 && assignments[index].Animator == animator;
        }

        public void PushAt(float time)
        {
            if (!baselineCaptured)
            {
                var parameters = context.Descriptor.BloomFogParams;
                attenuation = parameters.Attenuation;
                offset = parameters.Offset;
                height = parameters.Height;
                startY = parameters.StartY;
                baselineCaptured = true;
            }

            var index = GetAssignmentIndex(time);

            // A replacement track may animate only some fog fields, or none. Start from the authored
            // environment parameters so the previous assignment cannot leave its values behind.
            RestoreBaselineValues();
            if (index >= 0)
            {
                assignments[index].Animator.PushLegacyValuesAt(time);
                return;
            }
            context.NotifyBloomFogParamsChanged();
        }

        public void RestoreBaseline()
        {
            if (!baselineCaptured)
                return;
            RestoreBaselineValues();
            context.NotifyBloomFogParamsChanged();
        }

        private void RestoreBaselineValues()
        {
            var fog = context.Descriptor.BloomFogParams;
            fog.Attenuation = attenuation;
            fog.Offset = offset;
            fog.Height = height;
            fog.StartY = startY;
        }
    }
}
