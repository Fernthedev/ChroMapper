using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

using Beatmap.Animations.Tracks;
using Beatmap.Base.Customs;
using SimpleJSON;

namespace Beatmap.Animations
{
    public class TubeBloomAnimator : MonoBehaviour, ITracksDriven
    {
        private const string ComponentKey = "TubeBloomPrePassLight";
        private const string ColorAlphaMultiplierKey = "colorAlphaMultiplier";
        private const string BloomFogIntensityMultiplierKey = "bloomFogIntensityMultiplier";

        public AudioTimeSyncController Atsc;

        private readonly Dictionary<string, ComponentAnimationTimeline> animatedProperties = new();
        private readonly Dictionary<string, float[]> baselines = new();
        // Keep a reusable snapshot so removing events can delete dictionary entries during iteration.
        private readonly List<KeyValuePair<string, ComponentAnimationTimeline>> properties = new(2);
        private ParametricBloomFogLightController[] controllers = Array.Empty<ParametricBloomFogLightController>();
        private TrackAnimator trackAnimator;
        private bool resolved;

        private void Awake()
        {
            trackAnimator = GetComponent<TrackAnimator>();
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

        private void RemoveProperty(string key)
        {
            if (!animatedProperties.TryGetValue(key, out var property)) return;
            property.Dispose();
            animatedProperties.Remove(key);
        }

        public void AddEvent(BaseCustomEvent ev, bool refresh = true)
        {
            if (ev.Data?[ComponentKey] is not JSONObject component) return;

            foreach (var jprop in component)
            {
                switch (jprop.Key)
                {
                    case ColorAlphaMultiplierKey:
                    case BloomFogIntensityMultiplierKey:
                        break;
                    default:
                        continue;
                }

                // Null points stop the animation and leave the current value in place. Points that fail to
                // load are logged and skipped; do not keep an empty property for them.
                var property = GetProperty(jprop.Key);
                if (!property.Add(ev, jprop.Key, jprop.Value, false) && property.IsEmpty)
                    RemoveProperty(jprop.Key);
            }

            if (refresh) RefreshProperties();
        }

        public void CompleteEventLoad() => RefreshProperties();

        // Drop empty properties before RefreshProperties tries to sort them.
        public void RemoveEvent(BaseCustomEvent ev)
        {
            foreach (var pair in properties)
            {
                var prop = pair.Value;
                prop.Remove(ev);
                if (prop.IsEmpty)
                {
                    RestoreBaseline(pair.Key);
                    RemoveProperty(pair.Key);
                }
            }

            RefreshProperties();
            RefreshControllers();
            PushOnStoppedTimeChanged();
        }

        private void RefreshProperties()
        {
            properties.Clear();
            foreach (var pair in animatedProperties)
                properties.Add(pair);

            enabled = properties.Count > 0;
        }

        // Apply stopped-time seeks before the frame renders.
        public void PushOnStoppedTimeChanged()
        {
            if (!isActiveAndEnabled || Atsc == null || Atsc.IsPlaying) return;
            PushAt(Atsc.CurrentSongBpmTime);
        }

        private void PushAt(float time)
        {
            if (properties.Count == 0) return;

            // Resolve lights after enhancements have spawned them, and save their authored values for backward seeks.
            if (!resolved)
            {
                ResolveControllers();
            }

            if (controllers.Length == 0) return;

            foreach (var pair in properties)
            {
                if (time >= pair.Value.StartTime)
                {
                    WriteParam(pair.Key, pair.Value.Evaluate(time));
                }
                else
                {
                    RestoreBaseline(pair.Key);
                }
            }

            RefreshControllers();
        }

        private void RefreshControllers()
        {
            for (var i = 0; i < controllers.Length; ++i)
            {
                var controller = controllers[i];
                if (controller.HasInitialized && !controller.UpdateAlways && controller.ShouldRefresh)
                {
                    controller.Refresh();
                }
            }
        }

        private void ResolveControllers()
        {
            if (trackAnimator.Children.Count == 0)
            {
                return;
            }

            resolved = true;

            controllers = trackAnimator.Children
                .Select(animator => animator.LocalTarget)
                .Where(target => target != null)
                .SelectMany(target => target.GetComponentsInChildren<ParametricBloomFogLightController>(true))
                .Distinct()
                .ToArray();

            foreach (var key in animatedProperties.Keys)
            {
                baselines[key] = controllers.Select(controller => ReadParam(controller, key)).ToArray();
                if (animatedProperties.TryGetValue(key, out var prop) && controllers.Length > 0)
                {
                    prop.Default = baselines[key][0];
                }
            }
        }

        // Named tracks survive map loads; discard the previous map's lights, animations, and captured values.
        public void ResetForMapLoad()
        {
            foreach (var property in animatedProperties.Values) property.Dispose();
            animatedProperties.Clear();
            baselines.Clear();
            properties.Clear();
            controllers = Array.Empty<ParametricBloomFogLightController>();
            resolved = false;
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
                // Re-adding a deleted event must retain the authored values instead of capturing its last animated write.
                if (resolved && !baselines.ContainsKey(key))
                {
                    baselines[key] = controllers.Select(controller => ReadParam(controller, key)).ToArray();
                }

                prop = new ComponentAnimationTimeline(
                    baselines.TryGetValue(key, out var values) && values.Length > 0 ? values[0] : 0f);
                animatedProperties[key] = prop;
            }

            return prop;
        }

        private float ReadParam(ParametricBloomFogLightController controller, string key) => key switch
        {
            ColorAlphaMultiplierKey => controller.ColorAlphaMultiplier,
            BloomFogIntensityMultiplierKey => controller.BloomFogIntensityMultiplier,
            _ => 0f
        };

        // Lights can have different authored values. Restore each light's own value before its first event.
        private void RestoreBaseline(string key)
        {
            if (!baselines.TryGetValue(key, out var values)) return;
            for (var i = 0; i < controllers.Length && i < values.Length; ++i)
            {
                WriteParam(controllers[i], key, values[i]);
            }
        }

        private void WriteParam(string key, float value)
        {
            for (var i = 0; i < controllers.Length; ++i)
            {
                WriteParam(controllers[i], key, value);
            }
        }

        private static void WriteParam(ParametricBloomFogLightController controller, string key, float value)
        {
            switch (key)
            {
                case ColorAlphaMultiplierKey:
                    controller.SetColorAlphaMultiplier(value);
                    break;
                case BloomFogIntensityMultiplierKey:
                    controller.SetBloomFogIntensityMultiplier(value);
                    break;
            }
        }
    }
}
