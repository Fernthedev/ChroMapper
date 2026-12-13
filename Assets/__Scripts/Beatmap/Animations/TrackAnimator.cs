using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

using Beatmap.Base;
using Beatmap.Base.Customs;
using Beatmap.Containers;
using Beatmap.Enums;
using SimpleJSON;
using TracksRs;

namespace Beatmap.Animations
{
    public class TrackAnimator : MonoBehaviour
    {
        public AudioTimeSyncController Atsc;
        public Track Track;
        public ObjectAnimator Animator;
        internal int AnimationUpdateIndex = -1;
        internal TrackAnimationUpdateLoop UpdateLoop;

        private void OnEnable()
        {
            SyncUpdateLoopRegistration();
        }

        private void OnDisable()
        {
            if (UpdateLoop != null)
            {
                UpdateLoop.Targets.Unregister(this);
            }
        }

        private void SyncUpdateLoopRegistration()
        {
            if (UpdateLoop == null)
                return;

            if (isActiveAndEnabled && properties.Count > 0)
                UpdateLoop.Targets.Register(this);
            else
                UpdateLoop.Targets.Unregister(this);
        }

        public Dictionary<string, IAnimateProperty> AnimatedProperties = new Dictionary<string, IAnimateProperty>();
        // Removing an event can remove dictionary entries, so keep a reusable snapshot of the properties.
        private readonly List<KeyValuePair<string, IAnimateProperty>> properties = new();
        private List<ObjectAnimator.NotePoseContributor> notePoseContributors;
        internal ReadOnlySpan<ObjectAnimator.NotePoseContributor> NotePoseContributors =>
            notePoseContributors == null
                ? default
                : notePoseContributors.AsSpan();

        public int UpdateVersion { get; private set; }

        private float transformAnchorSampleTime = float.NaN;
        private float transformAnchorTime;
        private float previousFrameQueryTime = float.NaN;
        private float previousFrameSampleTime;
        private float previousColorQueryTime = float.NaN;
        private float previousColorSampleTime;

        internal float GetPreviousFrameSampleTime(float jsonTime)
        {
            if (!UIMode.PreviewMode)
                return jsonTime;

            if (previousFrameQueryTime == jsonTime)
                return previousFrameSampleTime;

            var map = BeatSaberSongContainer.Instance.Map;
            var songBeat = (float)map.JsonTimeToSongBpmTime(jsonTime);
            var seconds = TimeHelper.GetPreviousPreviewSeconds(Atsc.GetSecondsFromBeat(songBeat));
            previousFrameSampleTime = (float)map.SongBpmTimeToJsonTime(Atsc.GetBeatFromSeconds(seconds))
                .GetValueOrDefault(jsonTime);
            previousFrameQueryTime = jsonTime;
            return previousFrameSampleTime;
        }

        private float GetGameplayColorSampleTime(float jsonTime)
        {
            if (previousColorQueryTime == jsonTime)
                return previousColorSampleTime;

            var map = BeatSaberSongContainer.Instance.Map;
            var songBeat = (float)map.JsonTimeToSongBpmTime(jsonTime);
            var sampleBeat = songBeat - Atsc.GetBeatFromSeconds(TimeHelper.GameplayRenderSampleInterval);
            previousColorSampleTime = (float)map.SongBpmTimeToJsonTime(sampleBeat).GetValueOrDefault(jsonTime);
            previousColorQueryTime = jsonTime;
            return previousColorSampleTime;
        }

        internal static readonly string[] TransformPropertyKeys =
        {
            AnimationPropertyKeys.PositionKey, AnimationPropertyKeys.LegacyPositionKey,
            AnimationPropertyKeys.LocalPositionKey, AnimationPropertyKeys.LegacyLocalPositionKey,
            AnimationPropertyKeys.RotationKey, AnimationPropertyKeys.LegacyRotationKey,
            AnimationPropertyKeys.LocalRotationKey, AnimationPropertyKeys.LegacyLocalRotationKey,
            AnimationPropertyKeys.ScaleKey, AnimationPropertyKeys.LegacyScaleKey
        };

        internal float GetTransformAnchorTime(float time)
        {
            if (transformAnchorSampleTime == time)
            {
                return transformAnchorTime;
            }

            transformAnchorTime = float.NegativeInfinity;
            foreach (var key in TransformPropertyKeys)
            {
                if (AnimatedProperties.TryGetValue(key, out var property) && time >= property.StartTime)
                {
                    transformAnchorTime = Mathf.Max(transformAnchorTime, property.GetTransformAnchorTime(time));
                }
            }
            transformAnchorSampleTime = time;
            return transformAnchorTime;
        }

        internal bool TryGetTime(bool legacyFirst, float? jsonTime, out float normalized)
        {
            var first = legacyFirst ? legacyTimeProperty : timeProperty;
            var second = legacyFirst ? timeProperty : legacyTimeProperty;
            return TryGetTime(first, jsonTime, out normalized) || TryGetTime(second, jsonTime, out normalized);
        }

        private static bool TryGetTime(AnimateProperty<float> property, float? jsonTime, out float normalized)
        {
            if (property != null)
            {
                if (jsonTime is not float sampleTime)
                    return property.TryGetEvaluatedValue(out normalized);

                if (property.TryGetValueAt(sampleTime, out normalized))
                    return true;
            }

            normalized = float.NaN;
            return false;
        }

        public List<TrackAnimator> Parents = new List<TrackAnimator>();
        public List<ObjectAnimator> Children = new List<ObjectAnimator>();
        public readonly List<ObjectAnimator> CachedChildren = new();
        // Standard geometry reads held samples when needed. Other targets still need a contribution every frame.
        private readonly List<ObjectAnimator> pushedChildren = new();

        private readonly Dictionary<string, Action<ObjectAnimator, bool>> childPushers = new();
        private AnimateProperty<float> timeProperty;
        private AnimateProperty<float> legacyTimeProperty;

        // Enhancements attach after parenting events load, so keep worldPositionStays for new children.
        public bool ParentWorldPositionStays;

        // The tracks-rs engine evaluates this track's events; this animator applies their values to its children.
        internal EngineTrack EngineTrack;

        public void AddEvent(BaseCustomEvent ev, bool refresh = true)
        {
            TracksEngine.AddTrackEvent(ev, EngineTrack.Name);
            foreach (var jprop in ev.Data)
            {
                if (!AnimatedProperties.ContainsKey(jprop.Key)
                    && AnimationPropertyMap.TryGetTrackProperty(jprop.Key, out var property)
                    && EngineTrack.HasValueEvents(property.Name))
                {
                    AddProperty(jprop.Key, property.Name);
                }
            }

            if (refresh)
                RefreshProperties();
        }

        public void CompleteEventLoad() => RefreshProperties();

        public void RemoveEvent(BaseCustomEvent ev)
        {
            TracksEngine.RemoveTrackEvent(ev, EngineTrack.Name);
            foreach (var pair in properties)
            {
                var prop = pair.Key;
                if (pair.Value.IsEmpty())
                {
                    foreach (var child in CachedChildren)
                        child.RestoreRemovedTrackProperty(prop);

                    AnimatedProperties.Remove(prop);
                    childPushers.Remove(prop);
                }
            }
            RefreshProperties(true);
        }

        private void RefreshProperties(bool refreshTargets = false)
        {
            // Structural edits invalidate held target poses even when the remaining sampled values are unchanged.
            UpdateVersion++;
            properties.Clear();
            notePoseContributors?.Clear();
            foreach (var prop in AnimatedProperties)
            {
                properties.Add(prop);
                ObjectAnimator.NotePoseContributor.AddTo(ref notePoseContributors, prop.Value);
            }

            timeProperty = AnimatedProperties.GetValueOrDefault(AnimationPropertyKeys.TimeKey) as AnimateProperty<float>;
            legacyTimeProperty = AnimatedProperties.GetValueOrDefault(AnimationPropertyKeys.LegacyTimeKey) as AnimateProperty<float>;

            InvalidateChildGeometryAnchors();

            SyncUpdateLoopRegistration();
            DoUpdate();
            if (refreshTargets)
                foreach (var child in CachedChildren)
                    child.RefreshTrackAnimation();
        }

        private bool preload = false;

        // Parent edits change the sampled frame of held descendants without changing their own constant requests.
        internal void InvalidateChildGeometryAnchors()
        {
            // Thousands of geometry pieces can share a track, but an event edit changes their shared anchor.
            transformAnchorSampleTime = float.NaN;
            previousFrameQueryTime = float.NaN;
            previousColorQueryTime = float.NaN;
            foreach (var child in CachedChildren)
                child.InvalidateGeometryAnchors();
        }

        // Queue the lagged samples this frame's setters read (Preview delays note scale and gameplay colors), so
        // every track's lagged values are evaluated in one batch before UpdateAnimation.
        internal void PrefetchFrameSamples()
        {
            if (!UIMode.PreviewMode || EngineTrack == null || CachedChildren.Count == 0)
                return;

            var time = Atsc.CurrentJsonTime;
            if (EngineTrack.HasValueEvents(TracksRs.PropertyNames.Scale))
                TracksEngine.PrefetchValue(EngineTrack, GetPreviousFrameSampleTime(time));
            if (EngineTrack.HasValueEvents(TracksRs.PropertyNames.Color))
                TracksEngine.PrefetchValue(EngineTrack, GetGameplayColorSampleTime(time));
        }

        public void UpdateAnimation() => DoUpdate();

        private void DoUpdate()
        {
            var time = Atsc.CurrentJsonTime;
            if (CachedChildren.Count == 0)
            {
                enabled = false;
                if (Animator != null) Animator.enabled = false;
                return;
            }
            var changed = false;
            for (var i = 0; i < properties.Count; ++i)
            {
                var prop = properties[i].Value;
                if (time >= prop.StartTime)
                    changed |= prop.UpdateProperty(time);
                else if (prop.ResetEvaluatedValue())
                {
                    changed = true;
                    // Rewinding before one property's first event must restore it even when other properties still animate.
                    foreach (var child in CachedChildren)
                        child.RestoreRemovedTrackProperty(properties[i].Key);
                }
            }

            if (changed)
                UpdateVersion++;
        }

        public void AddChild(ObjectAnimator oa)
        {
            Children.Add(oa);
            if (oa.enabled)
            {
                CachedChildren.Add(oa);
                if (!oa.PullsTrackValues)
                {
                    pushedChildren.Add(oa);
                }
            }
            RefreshChildActivation();
        }

        public void RemoveChild(ObjectAnimator oa)
        {
            Children.Remove(oa);
            CachedChildren.Remove(oa);
            pushedChildren.Remove(oa);
            RefreshChildActivation();
        }

        public void RefreshPathAnimations()
        {
            // Reattachment updates Children, so retain only the affected track's current children for this edit.
            foreach (var child in Children.ToArray())
                child.RefreshPathAnimation();
        }

        public void PushToChild(ObjectAnimator child)
        {
            foreach (var push in childPushers.Values)
                push(child, false);
        }

        // Enhancements bind before the loader resets the playhead, so resampling the clock here could use the previous map's time.
        internal void PushEvaluatedValuesToChild(ObjectAnimator child)
        {
            foreach (var push in childPushers.Values)
            {
                push(child, true);
            }
        }

        public void OnChildrenChanged()
        {
            CachedChildren.Clear();
            pushedChildren.Clear();
            foreach (var child in Children)
            {
                if (child.enabled)
                {
                    CachedChildren.Add(child);
                    if (!child.PullsTrackValues)
                    {
                        pushedChildren.Add(child);
                    }
                }
            }

            RefreshChildActivation();
        }

        private void RefreshChildActivation()
        {
            enabled = CachedChildren.Count > 0;
            if (Animator == null || Animator.enabled == enabled)
                return;

            Animator.enabled = enabled;
            // A track proxy stays in its parents' child lists while inactive. Only an activation change
            // affects those parents, and their child order must remain the authored order.
            foreach (var parent in Parents)
                parent.OnChildrenChanged();
        }

        // Push values before ObjectAnimator applies them. Playback already pushes each frame.
        public void PushOnStoppedTimeChanged()
        {
            if (!isActiveAndEnabled || Atsc.IsPlaying)
                return;
            DoUpdate();
        }

        // Named tracks survive map loads; clear their animation and parenting state before reuse.
        public void ResetForMapLoad()
        {
            // Reset in local space so a parent's old pose cannot leak into a child's reset.
            Track.SelfTransform.localPosition = Vector3.zero;
            Track.SelfTransform.localRotation = Quaternion.identity;
            Track.SelfTransform.localScale = Vector3.one;
            Track.ObjectParentTransform.localPosition = Vector3.zero;
            Track.ObjectParentTransform.localRotation = Quaternion.identity;
            Track.ObjectParentTransform.localScale = Vector3.one;

            AnimatedProperties.Clear();
            timeProperty = null;
            legacyTimeProperty = null;
            properties.Clear();
            SyncUpdateLoopRegistration();
            notePoseContributors?.Clear();
            childPushers.Clear();
            UpdateVersion = 0;
            transformAnchorSampleTime = float.NaN;
            previousFrameQueryTime = float.NaN;
            Parents.Clear();
            Children.Clear();
            CachedChildren.Clear();
            pushedChildren.Clear();
            ParentWorldPositionStays = false;
            enabled = false;
            if (Animator != null)
            {
                Animator.ResetData();
                Animator.enabled = false;
            }
            Animator = null;
        }

        public void DestroyTrackBoundEnvironmentObjects()
        {
            foreach (var child in Children.ToArray())
            {
                child.DestroyTrackBoundEnvironmentTarget();
            }
        }

        private void AddProperty(string key, PropertyNames name)
        {
            switch (key)
            {
                case AnimationPropertyKeys.LegacyDissolveKey:
                case AnimationPropertyKeys.DissolveKey:
                    AddProperty<float>(key, name, (ObjectAnimator animator, float f) => animator.Opacity.Add(f), 1);
                    break;
                case AnimationPropertyKeys.LegacyDissolveArrowKey:
                case AnimationPropertyKeys.DissolveArrowKey:
                    AddProperty<float>(key, name, (ObjectAnimator animator, float f) => animator.OpacityArrow.Add(f), 1);
                    break;
                case AnimationPropertyKeys.LegacyLocalRotationKey:
                case AnimationPropertyKeys.LocalRotationKey:
                    AddProperty<Quaternion>(key, name, (ObjectAnimator animator, Quaternion v) => animator.LocalRotation.Add(v), Quaternion.identity, NotePoseChannel.LocalRotation);
                    break;
                case AnimationPropertyKeys.RotationKey:
                    AddProperty<Quaternion>(key, name, (ObjectAnimator animator, Quaternion v) => { if (animator.TargetType == ObjectAnimator.TargetTypes.Transform) animator.WorldRotation.Add(v); }, Quaternion.identity);
                    break;
                case AnimationPropertyKeys.LegacyRotationKey:
                case AnimationPropertyKeys.OffsetWorldRotationKey:
                    AddProperty<Quaternion>(key, name, (ObjectAnimator animator, Quaternion v) => animator.WorldRotation.Add(v), Quaternion.identity, NotePoseChannel.WorldRotation);
                    break;
                case AnimationPropertyKeys.LegacyPositionKey:
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) => animator.OffsetPosition.Add(v * BeatmapConstant.LaneSize), Vector3.zero, NotePoseChannel.Offset);
                    break;
                case AnimationPropertyKeys.OffsetPositionKey:
                    // Convert gameplay offsets from lane units to world units.
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) => { if (animator.TargetType == ObjectAnimator.TargetTypes.GameplayObject) animator.OffsetPosition.Add(v * BeatmapConstant.LaneSize); }, Vector3.zero, NotePoseChannel.Offset);
                    break;
                case AnimationPropertyKeys.LegacyLocalPositionKey:
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) =>
                        {
                            if (animator.TargetType == ObjectAnimator.TargetTypes.Transform)
                                animator.LocalPosition.Add(v * BeatmapConstant.LaneSize);
                        },
                        Vector3.zero);
                    break;
                case AnimationPropertyKeys.LocalPositionKey:
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) =>
                        {
                            if (animator.TargetType == ObjectAnimator.TargetTypes.Transform)
                                animator.LocalPosition.Add(v);
                        },
                        Vector3.zero);
                    break;
                case AnimationPropertyKeys.PositionKey:
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) =>
                    {
                        if (animator.TargetType == ObjectAnimator.TargetTypes.Transform)
                        {
                            animator.WorldPosition.Add(v);
                        }
                    }, Vector3.zero);
                    break;
                case AnimationPropertyKeys.LegacyScaleKey:
                case AnimationPropertyKeys.ScaleKey:
                    AddProperty<Vector3>(key, name, (ObjectAnimator animator, Vector3 v) => animator.Scale.Add(v), Vector3.one);
                    break;
                case AnimationPropertyKeys.LegacyColorKey:
                case AnimationPropertyKeys.ColorKey:
                    AddProperty<Color>(key, name, (ObjectAnimator animator, Color v) => { if (animator.TargetType != ObjectAnimator.TargetTypes.Transform) animator.Colors.Add(v); }, Color.white, NotePoseChannel.Color);
                    break;
                case AnimationPropertyKeys.LegacyTimeKey:
                case AnimationPropertyKeys.TimeKey:
                    AddProperty<float>(key, name, null, -1);
                    break;
                case AnimationPropertyKeys.LegacyInteractableKey:
                case AnimationPropertyKeys.InteractableKey:
                    AddProperty<float>(key, name, (ObjectAnimator animator, float f) => animator.Interactable.Add(f), 1);
                    break;
            }
        }

        private void AddProperty<T>(string key, PropertyNames name, Action<ObjectAnimator, T> _setter, T _default, NotePoseChannel poseChannel = NotePoseChannel.None) where T : struct
        {
            var animateProperty = new TrackValueProperty<T>(EngineTrack, name, _default) { PoseChannel = poseChannel };
            AnimatedProperties[key] = animateProperty;

            // Gameplay objects resolve time in authored track order; the track only evaluates its value.
            if (_setter == null)
            {
                return;
            }

            var isScale = key is AnimationPropertyKeys.ScaleKey or AnimationPropertyKeys.LegacyScaleKey;
            var isColor = ObjectPathAnimationRegistry.IsColor(key);
            animateProperty.Setter = value =>
            {
                if (pushedChildren.Count == 0)
                    return;

                var delayNoteScale = isScale && UIMode.PreviewMode;
                var delayObjectColor = isColor && UIMode.PreviewMode;
                var noteValue = value;
                var colorValue = value;
                var colorSampled = false;
                var hasColorValue = true;
                if (delayNoteScale)
                {
                    // Notes read track scale before Heck's end-of-frame write. Camera and parent transforms
                    // have separate update ordering and must retain their existing sampling clocks.
                    var time = Atsc.CurrentJsonTime;
                    noteValue = animateProperty.GetLerpedValue(time, GetPreviousFrameSampleTime(time));
                }
                for (var i = 0; i < pushedChildren.Count; ++i)
                {
                    var child = pushedChildren[i];
                    if (delayObjectColor && child.TargetType == ObjectAnimator.TargetTypes.GameplayObject)
                    {
                        if (!colorSampled)
                        {
                            // Chroma reads gameplay colors before Heck dispatches this frame's AnimateTrack events.
                            var sampleTime = GetGameplayColorSampleTime(Atsc.CurrentJsonTime);
                            hasColorValue = animateProperty.TryGetValueAt(sampleTime, out colorValue);
                            colorSampled = true;
                        }
                        if (hasColorValue)
                            _setter(child, colorValue);
                    }
                    else
                        _setter(child, delayNoteScale && child.IsNote ? noteValue : value);
                }
            };

            childPushers[key] = (child, useEvaluatedValue) =>
            {
                if (useEvaluatedValue)
                {
                    if (animateProperty.TryGetEvaluatedValue(out var value))
                    {
                        _setter(child, value);
                    }
                    return;
                }
                var time = Atsc.CurrentJsonTime;
                if (isColor && UIMode.PreviewMode && child.TargetType == ObjectAnimator.TargetTypes.GameplayObject)
                    time = GetGameplayColorSampleTime(time);
                var sampleTime = isScale && child.IsNote ? GetPreviousFrameSampleTime(time) : time;
                if (animateProperty.TryGetValueAt(time, sampleTime, out var sample))
                    _setter(child, sample);
            };
        }
    }
}
