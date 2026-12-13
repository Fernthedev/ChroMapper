using System;
using System.Collections.Generic;
using TracksRs;
using UnityEngine;

namespace Beatmap.Animations
{
    internal enum NotePoseChannel : byte
    {
        None,
        Offset,
        DefinitePosition,
        WorldRotation,
        LocalRotation,
        Color
    }

    public interface IAnimateProperty
    {
        public float StartTime { get; }
        public bool IsEmpty();
        public bool UpdateProperty(float time);
        public bool ResetEvaluatedValue();
        public float GetTransformAnchorTime(float time);
        public bool TryGetInstantTransformWriteTime(float time, out float writeTime);
    }

    // One animated property of a track or object, read from the tracks-rs engine (see TracksEngine), and the
    // setter that applies its value. Subclasses decide where the value comes from and which clock `time` is on.
    public abstract class AnimateProperty<T> : IAnimateProperty
        where T : struct
    {
        public Action<T> Setter;
        public T Default;
        internal NotePoseChannel PoseChannel;

        private bool hasEvaluatedValue;
        private T evaluatedValue;

        public abstract float StartTime { get; }

        public virtual bool IsEmpty() => false;

        // Value at `time`. False when no animation is active then (before the first event, or after a null request).
        public abstract bool TryGetValueAt(float time, out T value);

        // Selects the event at `time` but samples it at `sampleTime`, for samples that lag the event clock.
        internal virtual bool TryGetValueAt(float time, float sampleTime, out T value) =>
            TryGetValueAt(sampleTime, out value);

        // Path properties: the event active at `time`, sampled at `pathTime` (same clock as `time`).
        internal virtual bool TryGetPathValue(float time, float pathTime, out T value) =>
            TryGetValueAt(time, pathTime, out value);

        public T GetPathValue(float time, float pathTime) =>
            TryGetPathValue(time, pathTime, out var value) ? value : Default;

        // The value UpdateProperty applies: batched where the engine has a batch for it.
        protected virtual bool TryGetFrameValue(float time, out T value) => TryGetValueAt(time, out value);

        public bool HasValueAt(float time) => TryGetValueAt(time, out _);

        public T GetLerpedValue(float time) => TryGetValueAt(time, out var value) ? value : Default;

        internal T GetLerpedValue(float time, float sampleTime) =>
            TryGetValueAt(time, sampleTime, out var value) ? value : Default;

        public virtual float GetTransformAnchorTime(float time) => time;

        public virtual bool TryGetInstantTransformWriteTime(float time, out float writeTime)
        {
            writeTime = 0f;
            return false;
        }

        public bool UpdateProperty(float time)
        {
            if (!TryGetFrameValue(time, out var value))
                return ResetEvaluatedValue();

            var changed = !hasEvaluatedValue || !EqualityComparer<T>.Default.Equals(evaluatedValue, value);
            Setter?.Invoke(value);
            evaluatedValue = value;
            hasEvaluatedValue = true;
            return changed;
        }

        internal bool TryGetEvaluatedValue(out T value)
        {
            value = evaluatedValue;
            return hasEvaluatedValue;
        }

        public bool ResetEvaluatedValue()
        {
            var changed = hasEvaluatedValue;
            hasEvaluatedValue = false;
            return changed;
        }

        internal static float GetPreviousTime(float time)
        {
            if (time == 0f)
            {
                return -float.Epsilon;
            }

            var bits = BitConverter.SingleToInt32Bits(time);
            return BitConverter.Int32BitsToSingle(time > 0f ? bits - 1 : bits + 1);
        }
    }

    // A property whose per-frame sample can join the engine's path batch.
    internal interface IBatchedPathProperty
    {
        float StartTime { get; }
        void RequestFrame(float time, float pathTime);
    }

    // An AnimateTrack property of a track. `time` is a JSON beat; the engine evaluates on song-BPM beats.
    internal sealed class TrackValueProperty<T> : AnimateProperty<T>
        where T : struct
    {
        internal readonly EngineTrack Track;
        internal readonly PropertyNames Name;

        internal TrackValueProperty(EngineTrack track, PropertyNames name, T @default)
        {
            Track = track;
            Name = name;
            Default = @default;
        }

        private List<TracksEngine.ValueSpan> Spans => Track.Spans[(int)Name];

        public override float StartTime => Spans is { Count: > 0 } spans ? spans[0].JsonStart : float.PositiveInfinity;

        public override bool IsEmpty() => !Track.HasValueEvents(Name);

        // The last sample, so children that sample the same time in a row share one evaluation.
        private float memoTime = float.NaN;
        private int memoVersion = -1;
        private int memoFrame = -1;
        private bool memoHasValue;
        private T memoValue;

        public override bool TryGetValueAt(float time, out T value)
        {
            var frame = Time.frameCount;
            if (memoTime == time && memoVersion == TracksEngine.Version && memoFrame == frame)
            {
                value = memoValue;
                return memoHasValue;
            }

            memoHasValue = TracksEngine.TryGetValue(Track, Name, time, out value);
            memoValue = value;
            memoTime = time;
            memoFrame = frame;
            memoVersion = TracksEngine.Version;
            return memoHasValue;
        }

        // TODO(tracks-rs): sample one event at another time. The timeline picks the event and its progress from one
        // song time, so a lagged sample uses whichever event is active at the lagged time.
        internal override bool TryGetValueAt(float time, float sampleTime, out T value) =>
            TryGetValueAt(sampleTime, out value);

        // A completed world-position animation stays in the parent's frame at its final write. Sampling the previous
        // representable beat keeps a parent cut at that endpoint after the write.
        public override float GetTransformAnchorTime(float time)
        {
            var spans = Spans;
            if (spans is not { Count: > 0 })
                return time;

            var songTime = TracksEngine.ToSongTime(time);
            var current = GetCurrent(spans, songTime);
            var span = spans[current];
            // Native single-point requests write once, regardless of duration. Identical repeats do not write again.
            if (span.Constant)
                return GetInstantWriteTime(spans, current);

            var occurrence = 0;
            if (span.Duration > 0f && songTime > span.Start)
                occurrence = Mathf.Clamp(Mathf.FloorToInt((songTime - span.Start) / span.Duration), 0, span.Repeat);

            var end = span.Start + ((occurrence + 1) * span.Duration);
            if (songTime < end)
                return time;

            if (span.Duration == 0f)
                return GetInstantWriteTime(spans, current);

            return GetPreviousTime(TracksEngine.ToJsonTime(end));
        }

        public override bool TryGetInstantTransformWriteTime(float time, out float writeTime)
        {
            writeTime = 0f;
            var spans = Spans;
            if (spans is not { Count: > 0 } || !HasValueAt(time))
                return false;

            var current = GetCurrent(spans, TracksEngine.ToSongTime(time));
            if (spans[current].Duration != 0f)
                return false;

            writeTime = GetInstantWriteTime(spans, current);
            return true;
        }

        private static int GetCurrent(List<TracksEngine.ValueSpan> spans, float songTime) =>
            Math.Max(0, TracksEngine.FindActiveSpan(spans, songTime));

        // Native SetPropertyValue skips an identical value, so a run of identical instant writes keeps the first.
        private static float GetInstantWriteTime(List<TracksEngine.ValueSpan> spans, int current)
        {
            while (current > 0 && spans[current].InstantKey != null
                && spans[current].InstantKey == spans[current - 1].InstantKey)
            {
                current--;
            }

            return spans[current].JsonStart;
        }
    }

    // A track's AssignPathAnimation property, as seen by one object. `time` is a song-BPM beat; the path's point time
    // is the object's progress through [timeBegin, timeEnd].
    internal sealed class TrackPathProperty<T> : AnimateProperty<T>, IBatchedPathProperty
        where T : struct
    {
        internal readonly EngineTrack Track;
        internal readonly PropertyNames Name;
        private readonly float timeBegin;
        private readonly float timeEnd;
        private int batchId = -1;
        private int batchSlot;
        private float batchTime;
        private float batchPathTime;

        internal TrackPathProperty(EngineTrack track, PropertyNames name, float timeBegin, float timeEnd, T @default)
        {
            Track = track;
            Name = name;
            this.timeBegin = timeBegin;
            this.timeEnd = timeEnd;
            Default = @default;
        }

        public override float StartTime => Track.PathStarts[(int)Name];

        public override bool IsEmpty() => !Track.HasPathEvents(Name);

        public override bool TryGetValueAt(float time, out T value) => TryGetValueAt(time, time, out value);

        internal override bool TryGetValueAt(float time, float sampleTime, out T value) =>
            TracksEngine.TryGetPath(Track, Name, time, ToPointTime(sampleTime), out value);

        // Queue a sample at a past or future song-BPM beat for the engine's next FlushSamples.
        internal void PrefetchSample(float time) => TracksEngine.PrefetchPath(Track, time, ToPointTime(time));

        // Queue this frame's sample in the engine's path batch. UpdateProperty then reads it.
        public void RequestFrame(float time, float pathTime)
        {
            batchId = TracksEngine.NextPathBatchId;
            batchSlot = TracksEngine.RequestPath(Track, ToPointTime(pathTime));
            batchTime = time;
            batchPathTime = pathTime;
        }

        internal override bool TryGetPathValue(float time, float pathTime, out T value)
        {
            if (batchPathTime == pathTime && TracksEngine.IsPathBatchCurrent(batchId, time) && batchTime == time)
                return TracksEngine.TryReadPath(batchId, batchSlot, Name, time, out value);

            return TryGetValueAt(time, pathTime, out value);
        }

        protected override bool TryGetFrameValue(float time, out T value) => TryGetPathValue(time, time, out value);

        private float ToPointTime(float time)
        {
            var span = timeEnd - timeBegin;
            if (span != 0f)
                return (time - timeBegin) / span;

            // Every point sits at timeBegin: before it the first point holds, from it the last.
            return time >= timeBegin ? float.MaxValue : float.MinValue;
        }
    }

    // An object's own `animation` property. It has no events: it always samples its points over the object's lifetime.
    internal sealed class ObjectPathProperty<T> : AnimateProperty<T>, IBatchedPathProperty
        where T : struct
    {
        private readonly PointDefinition<T> points;

        internal ObjectPathProperty(PointDefinition<T> points, T @default)
        {
            this.points = points;
            Default = @default;
        }

        public override float StartTime => points.StartTime;

        public override bool IsEmpty() => points.PointCount == 0;

        internal bool ReadsLivePose => points.ReadsLivePose;

        // Join the frame's path batch; TryGetValueAt at `pathTime` then reads the batched sample.
        public void RequestFrame(float time, float pathTime) => points.RequestFrame(pathTime);

        public override bool TryGetValueAt(float time, out T value)
        {
            value = points.Interpolate(time);
            return points.PointCount > 0;
        }

        internal override bool TryGetValueAt(float time, float sampleTime, out T value) =>
            TryGetValueAt(sampleTime, out value);
    }
}
