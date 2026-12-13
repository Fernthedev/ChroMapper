using Beatmap.Animations;
using NUnit.Framework;
using TracksRs;
using UnityEngine;

namespace Tests.Editor
{
    public class SuperluminalTunnelTimelineTest
    {
        private static readonly Vector3 HiddenPosition = new(0, -69420, 0);
        private static readonly Vector3 VisiblePosition = new(204.31633f, 217.5754395f, 1529.1003418f);
        private const string Hidden = "[0,-69420,0]";
        private const string Visible = "[204.31633,217.5754395,1529.1003418]";

        [TestCase(0f)]
        [TestCase(63f)]
        public void ConstantAnimateTrackReplacesPreviousPointAtExactStart(float duration)
        {
            using var fixture = new EngineTimelineFixture();
            fixture.AnimateTrack(AnimationPropertyKeys.PositionKey, Hidden, 0f);
            fixture.AnimateTrack(AnimationPropertyKeys.PositionKey, Visible, 196f, duration);
            var property = fixture.Value(PropertyNames.Position, Vector3.zero);
            foreach (var beat in new[] { 195.999f, 196f, 196.015f, 259f, 195.999f, 196f })
            {
                var expected = beat < 196f
                    ? HiddenPosition
                    : VisiblePosition;
                Assert.That(
                    Vector3.Distance(property.GetLerpedValue(beat), expected),
                    Is.LessThan(0.001f),
                    $"Constant AnimateTrack duration {duration} must replace the previous point at beat {beat}.");
            }
        }

        [Test]
        public void AssignPathAnimationRetainsItsExplicitTransition()
        {
            using var fixture = new EngineTimelineFixture();
            fixture.AssignPath(AnimationPropertyKeys.DefinitePositionKey, Hidden, 0f);
            fixture.AssignPath(AnimationPropertyKeys.DefinitePositionKey, Visible, 196f, 2f);
            var property = fixture.Path(PropertyNames.DefinitePosition, 0f, 1f, Vector3.zero);
            foreach (var beat in new[] { 195.999f, 196f, 197f, 198f, 199f, 196f, 197f })
            {
                var expected = Vector3.Lerp(HiddenPosition, VisiblePosition, (beat - 196f) / 2f);
                Assert.That(
                    Vector3.Distance(property.GetLerpedValue(beat), expected),
                    Is.LessThan(0.01f),
                    $"AssignPathAnimation must preserve its two-beat transition at beat {beat}.");
            }
        }
    }
}
