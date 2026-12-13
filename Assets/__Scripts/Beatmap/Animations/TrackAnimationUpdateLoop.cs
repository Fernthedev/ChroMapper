using Unity.Profiling;
using UnityEngine;

namespace Beatmap.Animations
{
    // Tracks push after object paths and before ObjectAnimationUpdateLoop applies the combined pose.
    [DefaultExecutionOrder(6)]
    internal sealed class TrackAnimationUpdateLoop : MonoBehaviour
    {
        internal readonly AnimationUpdateRegistry<TrackAnimator> Targets = new(
            static target => target.AnimationUpdateIndex,
            static (target, index) => target.AnimationUpdateIndex = index);

        private static readonly ProfilerMarker updateMarker = new("TrackAnimation.Update");

        private void Update()
        {
            using var _ = updateMarker.Auto();
            Targets.Run(static target => target.PrefetchFrameSamples());
            TracksEngine.FlushSamples();
            Targets.Run(static target => target.UpdateAnimation());
        }
    }
}
