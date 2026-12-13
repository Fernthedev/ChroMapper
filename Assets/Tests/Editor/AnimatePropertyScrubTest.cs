using System;
using System.Collections.Generic;
using Beatmap.Animations;
using NUnit.Framework;
using TracksRs;
using UnityEngine;

namespace Tests.Editor
{
    // AnimatePropertyScrubTest constrains animation evaluation as a pure function of the requested beat, so seeking
    // backward, restarting at beat zero, and replaying a previously visited beat cannot inherit a later transform.
    public class AnimatePropertyScrubTest
    {
        private static readonly float[] SampleTimes = { 0f, 2f, 4f, 5f, 7.5f, 8f, 10f };

        // ScrubbingBeforeFirstEventRestoresEveryPropertyDefault reproduces the stale-state leak for all values used by
        // track/object animation: after a later evaluation, the property must report no value before its first event,
        // so its consumers fall back to the default.
        [Test]
        public void ScrubbingBeforeFirstEventRestoresEveryPropertyDefault()
        {
            AssertReturnsDefaultBeforeFirstEvent(
                AnimationPropertyKeys.PositionKey,
                PropertyNames.Position,
                new Vector3(11f, 12f, 13f),
                "[[20,30,40,0],[50,60,70,1]]",
                (expected, actual) => Vector3.Distance(expected, actual) < 0.0001f,
                "position");
            AssertReturnsDefaultBeforeFirstEvent(
                AnimationPropertyKeys.RotationKey,
                PropertyNames.Rotation,
                Quaternion.Euler(11f, 12f, 13f),
                "[[20,30,40,0],[50,60,70,1]]",
                (expected, actual) => Quaternion.Angle(expected, actual) < 0.001f,
                "rotation");
            AssertReturnsDefaultBeforeFirstEvent(
                AnimationPropertyKeys.ScaleKey,
                PropertyNames.Scale,
                new Vector3(2f, 3f, 4f),
                "[[5,6,7,0],[8,9,10,1]]",
                (expected, actual) => Vector3.Distance(expected, actual) < 0.0001f,
                "scale");
            AssertReturnsDefaultBeforeFirstEvent(
                AnimationPropertyKeys.ColorKey,
                PropertyNames.Color,
                new Color(0.1f, 0.2f, 0.3f, 0.4f),
                "[[0.5,0.6,0.7,0.8,0],[0.9,1,0.8,0.7,1]]",
                (expected, actual) => Vector4.Distance(expected, actual) < 0.0001f,
                "color");
            AssertReturnsDefaultBeforeFirstEvent(
                AnimationPropertyKeys.DissolveKey,
                PropertyNames.Dissolve,
                0.25f,
                "[[0.75,0],[1,1]]",
                (expected, actual) => Mathf.Abs(expected - actual) < 0.0001f,
                "float");
        }

        // ScrubbingInArbitraryOrderMatchesForwardPlayback constrains every sampled beat to the value obtained by a
        // fresh monotonic pass, including repeated forward/backward seeks across two distinct AnimateTrack events.
        [Test]
        public void ScrubbingInArbitraryOrderMatchesForwardPlayback()
        {
            var expected = new Dictionary<float, Vector3>();
            using (var forwardFixture = new EngineTimelineFixture())
            {
                var forward = CreatePositionProperty(forwardFixture);
                foreach (var sampleTime in SampleTimes)
                    expected[sampleTime] = forward.GetLerpedValue(sampleTime);
            }

            using var fixture = new EngineTimelineFixture();
            var scrubbed = CreatePositionProperty(fixture);
            var scrubOrder = new[] { 10f, 0f, 7.5f, 2f, 8f, 4f, 5f, 10f, 0f, 5f };
            foreach (var sampleTime in scrubOrder)
            {
                var actual = scrubbed.GetLerpedValue(sampleTime);
                Assert.That(
                    Vector3.Distance(actual, expected[sampleTime]),
                    Is.LessThan(0.0001f),
                    $"Seeking to beat {sampleTime} depended on the previously evaluated beat.");
            }
        }

        // Regression source: "G1ll35 d3 R415", mapped by Salty (BeatSaver ID: 4b476).
        // The repeat events below are synthetic reductions of its color-strobe regression.
        // Heck's CoroutineEventManager stops the running coroutine when the next event on the same
        // property starts, so a repeat must not evaluate past the next event's start;
        // removing that later event must let the earlier event's repeats resume. The Salty b176
        // repeat=6969 strobe previously swallowed the b177 restore and b189 fade on the color
        // property, leaving notes black for the rest of the map.
        [Test]
        public void RepeatsStopAtNextEventAndResumeWhenItIsRemoved()
        {
            using var fixture = new EngineTimelineFixture();
            fixture.AnimateTrack(AnimationPropertyKeys.DissolveKey, "[[5,0]]", 0f, 1f, 8);
            var later = fixture.AnimateTrack(AnimationPropertyKeys.DissolveKey, "[[9,0]]", 4f);
            var property = fixture.Value(PropertyNames.Dissolve, -1f);

            Assert.That(
                property.GetLerpedValue(3.5f),
                Is.EqualTo(5f),
                "The live repeat inside its own window must evaluate normally.");
            Assert.That(
                property.GetLerpedValue(4.5f),
                Is.EqualTo(9f),
                "The later event must kill the earlier event's repeats starting at its own beat.");
            Assert.That(
                property.GetLerpedValue(6.5f),
                Is.EqualTo(9f),
                "Repeats past the later event must stay dead.");

            fixture.Remove(later);
            Assert.That(
                property.GetLerpedValue(6.5f),
                Is.EqualTo(5f),
                "Removing the later event must let the earlier event's repeats resume.");
        }

        // A same-beat event fires after the earlier one in file order, so Heck stops the earlier
        // coroutine and its repeats even though the start beats are equal.
        [Test]
        public void SameBeatLaterEventKillsEarlierRepeats()
        {
            using var fixture = new EngineTimelineFixture();
            fixture.AnimateTrack(AnimationPropertyKeys.DissolveKey, "[[5,0]]", 0f, 1f, 8);
            fixture.AnimateTrack(AnimationPropertyKeys.DissolveKey, "[[9,0]]", 0f);
            var property = fixture.Value(PropertyNames.Dissolve, -1f);

            Assert.That(
                property.GetLerpedValue(2.5f),
                Is.EqualTo(9f),
                "A same-beat event authored after a repeating event must kill its repeats.");
        }

        [Test]
        public void NullOnlyTimelineNeverStartsOrWritesTransforms()
        {
            using var fixture = new EngineTimelineFixture();
            fixture.AnimateTrack(AnimationPropertyKeys.ColorKey, null, 4f);
            var property = fixture.Value(PropertyNames.Color, Color.white);

            foreach (var time in new[] { 0f, 4f, 10f })
            {
                Assert.That(property.HasValueAt(time), Is.False);
                Assert.DoesNotThrow(() =>
                {
                    if (time >= property.StartTime)
                        property.GetTransformAnchorTime(time);
                });
            }
        }

        // Use two non-contiguous events so the arbitrary-order test covers interpolation, post-event holds, and
        // selection of the correct prior event rather than only the before-first-event reset edge case.
        private static AnimateProperty<Vector3> CreatePositionProperty(EngineTimelineFixture fixture)
        {
            fixture.AnimateTrack(AnimationPropertyKeys.PositionKey, "[[10,20,30,0],[20,30,40,1]]", 4f, 2f);
            fixture.AnimateTrack(AnimationPropertyKeys.PositionKey, "[[50,60,70,0],[80,90,100,1]]", 8f, 2f);
            return fixture.Value(PropertyNames.Position, new Vector3(1f, 2f, 3f));
        }

        // Evaluating the later point first mirrors the reported scrub sequence; UpdateProperty exercises the same
        // setter path used by TrackAnimator before checking that beat zero has no animated value.
        private static void AssertReturnsDefaultBeforeFirstEvent<T>(
            string key,
            PropertyNames name,
            T defaultValue,
            string points,
            Func<T, T, bool> equals,
            string propertyName)
            where T : struct
        {
            using var fixture = new EngineTimelineFixture();
            var actual = defaultValue;
            fixture.AnimateTrack(key, points, 4f, 2f);
            var property = fixture.Value(name, defaultValue, value => actual = value);

            property.UpdateProperty(5f);
            Assert.That(equals(defaultValue, actual), Is.False, $"The {propertyName} fixture did not leave its default.");
            Assert.That(property.HasValueAt(0f), Is.False,
                $"Seeking before the first {propertyName} event retained a later animated value.");
            Assert.That(
                equals(defaultValue, property.GetLerpedValue(0f)),
                Is.True,
                $"Seeking before the first {propertyName} event retained a later animated value.");
        }
    }
}
