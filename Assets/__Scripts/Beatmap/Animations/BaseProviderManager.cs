using TracksRs;
using UnityEngine;

namespace Beatmap.Animations
{
    // Owns the tracks-rs base values ("baseHeadPosition", "baseNote0Color", ...) that point definitions read.
    //
    // One context lives for the whole session: every parsed point definition refers to it, so it is never
    // replaced while definitions may still be sampled. It is disposed when Unity quits or reloads scripts.
    internal static class BaseProviderManager
    {
        private static BaseProviderContext context;
        private static BaseProviderFeeder feeder;
        private static CameraManager boundCameraManager;
        private static VariableNJSProvider variableNjsProvider;
        private static int lastTickFrame = -1;
        private static float lastSongSeconds = float.NaN;
        private static bool shutdownHooked;

        internal static bool HasLiveTrackPoseInputs { get; set; }

        // Raised before the context is disposed, so objects that sample it can release their native handles first.
        internal static event System.Action ShuttingDown;

        internal static BaseProviderContext Context
        {
            get
            {
                if (context != null)
                    return context;

                HookShutdown();
                context = new BaseProviderContext();
                feeder = new BaseProviderFeeder(boundCameraManager, variableNjsProvider);
                lastTickFrame = -1;
                return context;
            }
        }

        // Write the editor's base values before the first read in a frame, and advance smoothing (".s" suffixes)
        // once per frame. A seek while stopped changes song time within a frame, so rewrite the values then too.
        internal static void Tick()
        {
            var atsc = AudioTimeSyncController.Instance;
            var songSeconds = atsc != null ? atsc.CurrentSeconds : 0f;
            var newFrame = Time.frameCount != lastTickFrame;
            if (!newFrame && songSeconds == lastSongSeconds)
                return;

            var ctx = Context;
            feeder.Write(ctx);
            if (newFrame)
                ctx.Update(Time.deltaTime);

            lastTickFrame = Time.frameCount;
            lastSongSeconds = songSeconds;
        }

        // Bind scene references once so writing base values does not search for objects each frame.
        internal static void BindSceneReferences(CameraManager cameraManager, VariableNJSProvider njsProvider)
        {
            boundCameraManager = cameraManager;
            variableNjsProvider = njsProvider;
            feeder?.Bind(cameraManager, njsProvider);
        }

        internal static void ResetForMapLoad()
        {
            HasLiveTrackPoseInputs = false;
            feeder?.Reset();
            lastTickFrame = -1;
            lastSongSeconds = float.NaN;
        }

        private static void HookShutdown()
        {
            if (shutdownHooked)
                return;

            shutdownHooked = true;
            Application.quitting += Shutdown;
#if UNITY_EDITOR
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
#endif
        }

        // Release the context before Unity unloads the native plugin, so no finalizer calls into it afterwards.
        private static void Shutdown()
        {
            ShuttingDown?.Invoke();
            feeder?.Dispose();
            feeder = null;
            context?.Dispose();
            context = null;
            TracksRuntime.Shutdown();
        }
    }
}
