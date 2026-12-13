using System.Collections.Generic;
using UnityEngine;

using Beatmap.Animations.Tracks;
using Beatmap.Base.Customs;
using Beatmap.Enums;
using TracksRs;
using TracksRs.Unity;

namespace Beatmap.Animations
{
    // A named track. tracks-rs evaluates its AnimateTrack events; TracksSystem hands the values here each
    // frame, and this pushes them into its children (objects, environment, child tracks, the camera).
    public class TrackAnimator : MonoBehaviour
    {
        public AudioTimeSyncController Atsc;
        public Track Track;
        public ObjectAnimator Animator;
        public string Name;

        internal AnimationEventCompiler.TrackState State { get; private set; }
        internal TrackKey Key => State.Key;

        public int UpdateVersion { get; private set; }

        public List<TrackAnimator> Parents = new List<TrackAnimator>();
        public List<ObjectAnimator> Children = new List<ObjectAnimator>();
        public readonly List<ObjectAnimator> CachedChildren = new();

        // Enhancements attach after parenting events load, so keep worldPositionStays for new children.
        public bool ParentWorldPositionStays;

        private TrackValues values;
        private TrackValues pushed;
        private bool hasPushed;
        private readonly List<(PropertyNames Name, bool Legacy)> emptied = new();

        private static TracksRuntimeHost Host => TracksRuntimeHost.Current;

        internal void Bind(AnimationEventCompiler.TrackState state)
        {
            State = state;
            if (TracksSystem.Active != null) TracksSystem.Active.Register(this);
        }

        // The current values of this track, as of the last evaluation.
        internal ref readonly TrackValues Values => ref values;

        public void AddEvent(BaseCustomEvent ev, bool refresh = true)
        {
            Host.Events.Add(ev, Name);
            if (refresh)
                RefreshProperties();
        }

        public void CompleteEventLoad() => RefreshProperties();

        public void RemoveEvent(BaseCustomEvent ev)
        {
            emptied.Clear();
            Host.Events.Remove(ev, Name, emptied);
            foreach (var (name, legacy) in emptied)
            {
                var key = AnimationPropertyMap.RestoreKey(name, legacy);
                if (key == null) continue;
                foreach (var child in CachedChildren)
                    child.RestoreRemovedTrackProperty(key);
            }

            RefreshProperties(true);
        }

        // Path events changed: rebind the objects on this track to the new path state.
        public void RefreshPathAnimations()
        {
            if (TracksSystem.Active != null) TracksSystem.Active.EvaluateTracks();
            // Reattachment updates Children, so retain only the affected track's current children for this edit.
            foreach (var child in Children.ToArray())
                child.RefreshPathAnimation();
        }

        private void RefreshProperties(bool refreshTargets = false)
        {
            // Structural edits invalidate held target poses even when the remaining sampled values are unchanged.
            UpdateVersion++;
            if (TracksSystem.Active != null) TracksSystem.Active.EvaluateTracks();
            ReceiveValues(false);
            if (refreshTargets)
                foreach (var child in CachedChildren)
                    child.RefreshTrackAnimation();
        }

        // Called by TracksSystem after each evaluation, and on stopped seeks.
        internal void ReceiveValues(bool stoppedSeek)
        {
            var system = TracksSystem.Active;
            if (State == null || system == null || !system.HasValues(State.Index)) return;
            values = system.GetValues(State.Index);

            if (CachedChildren.Count == 0)
            {
                enabled = false;
                if (Animator != null) Animator.enabled = false;
                return;
            }

            if (stoppedSeek && (!isActiveAndEnabled || Atsc.IsPlaying))
                return;

            var timeEnded = hasPushed && pushed.Time.HasValue && !values.Time.HasValue;
            foreach (var child in CachedChildren)
            {
                Push(child);
                // The lifetime override stops with its last event; objects go back to the song clock.
                if (timeEnded) child.SetLifeTime(-1);
            }

            if (!hasPushed || !SameValues(pushed, values))
                UpdateVersion++;
            pushed = values;
            hasPushed = true;
        }

        public void AddChild(ObjectAnimator oa)
        {
            Children.Add(oa);
            if (oa.enabled)
                CachedChildren.Add(oa);
            RefreshChildActivation();
        }

        public void RemoveChild(ObjectAnimator oa)
        {
            Children.Remove(oa);
            CachedChildren.Remove(oa);
            RefreshChildActivation();
        }

        public void PushToChild(ObjectAnimator child) => Push(child);

        public void OnChildrenChanged()
        {
            CachedChildren.Clear();
            foreach (var child in Children)
            {
                if (child.enabled)
                    CachedChildren.Add(child);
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
            if (TracksSystem.Active != null) TracksSystem.Active.EvaluateTracks();
            ReceiveValues(false);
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

            values = default;
            pushed = default;
            hasPushed = false;
            UpdateVersion = 0;
            Parents.Clear();
            Children.Clear();
            CachedChildren.Clear();
            ParentWorldPositionStays = false;
            enabled = false;
            if (Animator != null)
                Animator.enabled = false;
        }

        public void DestroyTrackBoundEnvironmentObjects()
        {
            foreach (var child in Children.ToArray())
            {
                child.DestroyTrackBoundEnvironmentTarget();
            }
        }

        // Whether this track has AnimateTrack events for a property, written with the given spelling.
        internal bool HasProperty(PropertyNames name, bool legacy) => State != null && State.HasValue(name, legacy);

        internal bool HasProperty(PropertyNames name) => State != null && State.HasValue(name);

        // An AnimateTrack value at any song-BPM beat. False before the property's first event, or after it was cleared.
        internal bool TryRead(PropertyNames name, float songBpmTime, out TracksValue value)
        {
            value = default;
            if (State == null || !State.HasValue(name)) return false;
            var result = Host.ValueAt(songBpmTime, State.Key, name);
            if (result is not { } found) return false;
            value = found;
            return true;
        }

        internal bool TryRead(PropertyNames name, bool legacy, float songBpmTime, out TracksValue value)
        {
            value = default;
            return HasProperty(name, legacy) && TryRead(name, songBpmTime, out value);
        }

        internal float GetTransformAnchorTime(PropertyNames name, float songBpmTime) =>
            State == null ? songBpmTime : AnimationEventCompiler.GetTransformAnchorTime(State, name, songBpmTime);

        private void Push(ObjectAnimator child)
        {
            if (State == null) return;
            ref readonly var v = ref values;
            var target = child.TargetType;
            var transformTarget = target == ObjectAnimator.TargetTypes.Transform;

            if (v.Dissolve is { } dissolve) child.Opacity.Add(dissolve);
            if (v.DissolveArrow is { } dissolveArrow) child.OpacityArrow.Add(dissolveArrow);
            if (v.LocalRotation is { } localRotation) child.LocalRotation.Add(localRotation.ToUnity());

            // V2 _rotation turns every target; V3 rotation only turns transforms.
            if (v.Rotation is { } rotation && (transformTarget || State.ValueLegacy[(int)PropertyNames.Rotation]))
                child.WorldRotation.Add(rotation.ToUnity());
            if (v.OffsetRotation is { } offsetRotation) child.WorldRotation.Add(offsetRotation.ToUnity());

            if (v.Position is { } position)
            {
                // V2 _position offsets every target in lane units; V3 position places transforms in world space.
                if (State.ValueLegacy[(int)PropertyNames.Position])
                    child.OffsetPosition.Add(position.ToUnity() * BeatmapConstant.LaneSize);
                else if (transformTarget)
                    child.WorldPosition.Add(position.ToUnity());
            }

            // Convert gameplay offsets from lane units to world units.
            if (v.OffsetPosition is { } offsetPosition && target == ObjectAnimator.TargetTypes.GameplayObject)
                child.OffsetPosition.Add(offsetPosition.ToUnity() * BeatmapConstant.LaneSize);

            if (v.LocalPosition is { } localPosition && transformTarget)
            {
                child.LocalPosition.Add(State.ValueLegacy[(int)PropertyNames.LocalPosition]
                    ? localPosition.ToUnity() * BeatmapConstant.LaneSize
                    : localPosition.ToUnity());
            }

            if (v.Scale is { } scale) child.Scale.Add(scale.ToUnity());
            if (v.Color is { } color && !transformTarget) child.Colors.Add(color.ToUnityColor());
            if (v.Time is { } time) child.SetLifeTime(time);
            if (v.Cuttable is { } cuttable) child.Interactable.Add(cuttable);
        }

        private static bool SameValues(in TrackValues a, in TrackValues b) =>
            a.Position == b.Position
            && a.OffsetPosition == b.OffsetPosition
            && a.Rotation == b.Rotation
            && a.OffsetRotation == b.OffsetRotation
            && a.Scale == b.Scale
            && a.LocalRotation == b.LocalRotation
            && a.LocalPosition == b.LocalPosition
            && a.Dissolve == b.Dissolve
            && a.DissolveArrow == b.DissolveArrow
            && a.Time == b.Time
            && a.Cuttable == b.Cuttable
            && a.Color == b.Color;
    }
}
