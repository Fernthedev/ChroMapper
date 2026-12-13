using System;
using System.Collections.Generic;
using NUnit.Framework;
using TracksRs;
using TracksRs.Unity;
using UnityEngine;
using NativeTrack = TracksRs.Track;
using TracksEasing = TracksRs.Easing;

namespace Tests.Editor
{
    // AnimatePropertyScrubTest constrains animation evaluation as a pure function of the requested beat, so seeking
    // backward, restarting at beat zero, and replaying a previously visited beat cannot inherit a later transform.
    // It drives a standalone tracks-rs timeline the same way TracksRuntimeHost does (one beat = one second at 60 BPM).
    public class AnimatePropertyScrubTest
    {
        private const float Bpm = 60f;
        private static readonly float[] SampleTimes = { 0f, 2f, 4f, 5f, 7.5f, 8f, 10f };

        private BaseProviderContext context;
        private TracksHolder holder;
        private TimelineCoroutineManager timeline;
        private TrackKey track;

        [SetUp]
        public void CreateTimeline()
        {
            context = new BaseProviderContext();
            holder = new TracksHolder();
            timeline = new TimelineCoroutineManager();
            // The holder takes ownership of the track.
            track = holder.AddTrack(new NativeTrack("scrub"));
        }

        [TearDown]
        public void DisposeTimeline()
        {
            timeline.Dispose();
            holder.Dispose();
            context.Dispose();
        }

        // ScrubbingBeforeFirstEventRestoresEveryPropertyDefault reproduces the stale-state leak for all values used by
        // track/object animation: applying a later beat must not leave position, rotation, scale, color, or float
        // state set once the timeline is applied before the first event.
        [Test]
        public void ScrubbingBeforeFirstEventRestoresEveryPropertyDefault()
        {
            AddEvent(PropertyNames.Position, TracksValueType.Vector3, 4f, 2f, "[[20,30,40,0],[50,60,70,1]]");
            AddEvent(PropertyNames.Rotation, TracksValueType.Quaternion, 4f, 2f, "[[20,30,40,0],[50,60,70,1]]");
            AddEvent(PropertyNames.Scale, TracksValueType.Vector3, 4f, 2f, "[[5,6,7,0],[8,9,10,1]]");
            AddEvent(PropertyNames.Color, TracksValueType.Vector4, 4f, 2f, "[[0.5,0.6,0.7,0.8,0],[0.9,1,0.8,0.7,1]]");
            AddEvent(PropertyNames.Dissolve, TracksValueType.Float, 4f, 2f, "[[0.75,0],[1,1]]");

            timeline.Apply(5f, context, holder);
            var animated = holder.GetTrack(track).GetValues();
            Assert.That(animated.Position.HasValue, Is.True, "The position fixture did not animate.");
            Assert.That(animated.Rotation.HasValue, Is.True, "The rotation fixture did not animate.");
            Assert.That(animated.Scale.HasValue, Is.True, "The scale fixture did not animate.");
            Assert.That(animated.Color.HasValue, Is.True, "The color fixture did not animate.");
            Assert.That(animated.Dissolve.HasValue, Is.True, "The float fixture did not animate.");

            // An unset value is what makes TrackAnimator restore the authored default.
            timeline.Apply(0f, context, holder);
            var restored = holder.GetTrack(track).GetValues();
            Assert.That(restored.Position.HasValue, Is.False, "Seeking before the first position event retained a later value.");
            Assert.That(restored.Rotation.HasValue, Is.False, "Seeking before the first rotation event retained a later value.");
            Assert.That(restored.Scale.HasValue, Is.False, "Seeking before the first scale event retained a later value.");
            Assert.That(restored.Color.HasValue, Is.False, "Seeking before the first color event retained a later value.");
            Assert.That(restored.Dissolve.HasValue, Is.False, "Seeking before the first float event retained a later value.");
        }

        // ScrubbingInArbitraryOrderMatchesForwardPlayback constrains every sampled beat to the value obtained by a
        // fresh monotonic pass, including repeated forward/backward seeks across two distinct AnimateTrack events.
        [Test]
        public void ScrubbingInArbitraryOrderMatchesForwardPlayback()
        {
            // Two non-contiguous events cover interpolation, post-event holds, and selection of the right prior event.
            AddEvent(PropertyNames.Position, TracksValueType.Vector3, 4f, 2f, "[[10,20,30,0],[20,30,40,1]]");
            AddEvent(PropertyNames.Position, TracksValueType.Vector3, 8f, 2f, "[[50,60,70,0],[80,90,100,1]]");

            var expected = new Dictionary<float, Vector3?>();
            foreach (var sampleTime in SampleTimes)
                expected[sampleTime] = AppliedPosition(sampleTime);

            var scrubOrder = new[] { 10f, 0f, 7.5f, 2f, 8f, 4f, 5f, 10f, 0f, 5f };
            foreach (var sampleTime in scrubOrder)
            {
                var actual = AppliedPosition(sampleTime);
                Assert.That(actual.HasValue, Is.EqualTo(expected[sampleTime].HasValue),
                    $"Seeking to beat {sampleTime} changed whether the property was set.");
                if (actual.HasValue)
                {
                    Assert.That(Vector3.Distance(actual.Value, expected[sampleTime].Value), Is.LessThan(0.0001f),
                        $"Seeking to beat {sampleTime} depended on the previously applied beat.");
                }
            }
        }

        // Regression source: "G1ll35 d3 R415", mapped by Salty (BeatSaver ID: 4b476).
        // The repeat events below are synthetic reductions of its color-strobe regression.
        // Heck's CoroutineEventManager stops the running coroutine when the next event on the same
        // property starts, so an expanded repeat must not evaluate past the next event's start;
        // removing that later event must let the earlier event's repeats resume. The Salty b176
        // repeat=6969 strobe previously swallowed the b177 restore and b189 fade on the color
        // property, leaving notes black for the rest of the map.
        [Test]
        public void RepeatsStopAtNextEventAndResumeWhenItIsRemoved()
        {
            AddEvent(PropertyNames.Dissolve, TracksValueType.Float, 0f, 1f, "[[5,0]]", 8);
            var later = AddEvent(PropertyNames.Dissolve, TracksValueType.Float, 4f, 0f, "[[9,0]]");

            Assert.That(FloatAt(3.5f), Is.EqualTo(5f), "The live repeat inside its own window must evaluate normally.");
            Assert.That(FloatAt(4.5f), Is.EqualTo(9f),
                "The later event must kill the earlier event's repeats starting at its own beat.");
            Assert.That(FloatAt(6.5f), Is.EqualTo(9f), "Repeats expanded past the later event must stay dead.");

            Assert.That(timeline.RemoveEvent(later), Is.True);
            Assert.That(FloatAt(6.5f), Is.EqualTo(5f), "Removing the later event must let the earlier event's repeats resume.");
        }

        // A same-beat event fires after the earlier one in file order, so Heck stops the earlier
        // coroutine and its repeats even though the start beats are equal.
        [Test]
        public void SameBeatLaterEventKillsEarlierRepeats()
        {
            AddEvent(PropertyNames.Dissolve, TracksValueType.Float, 0f, 1f, "[[5,0]]", 8);
            AddEvent(PropertyNames.Dissolve, TracksValueType.Float, 0f, 0f, "[[9,0]]");

            Assert.That(FloatAt(2.5f), Is.EqualTo(9f), "A same-beat event authored after a repeating event must kill its repeats.");
        }

        private EventId AddEvent(
            PropertyNames property,
            TracksValueType type,
            float start,
            float duration,
            string points,
            uint repeat = 0)
        {
            using var definition = BasePointDefinition.Parse(points, type, context);
            using var data = EventData.Create(duration, TracksEasing.EaseLinear, repeat, start,
                EventTarget.ByProperty(TracksEventKind.AnimateTrack, property), definition, track);
            return timeline.AddEvent(Bpm, data);
        }

        private Vector3? AppliedPosition(float beat)
        {
            timeline.Apply(beat, context, holder);
            var position = holder.GetTrack(track).GetValues().Position;
            return position.HasValue ? position.Value.ToUnity() : null;
        }

        private float FloatAt(float beat)
        {
            var value = timeline.ValueAt(beat, track,
                EventTarget.ByProperty(TracksEventKind.AnimateTrack, PropertyNames.Dissolve), context);
            if (value == null) throw new InvalidOperationException($"No dissolve event is active at beat {beat}.");
            return value.Value.AsFloat();
        }
    }
}
