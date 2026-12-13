using System;
using TracksRs;
using TracksRs.Unity;
using UnityEngine;

namespace Beatmap.Animations
{
    // Fills the tracks-rs base values from the editor's camera, color scheme, song time and movement settings,
    // in one native call.
    internal sealed class BaseProviderFeeder : IDisposable
    {
        private const int HeadPosition = 0;
        private const int HeadLocalPosition = 1;
        private const int HeadRotation = 2;
        private const int HeadLocalRotation = 3;
        private const int HeadLocalScale = 4;
        private const int SongTime = 5;
        private const int SongLength = 6;
        private const int NoteJumpSpeed = 7;
        private const int NoteJumpOffset = 8;
        private const int JumpDistance = 9;
        private const int FirstColor = 10;

        private readonly BaseValueBatch batch = new(
            "baseHeadPosition",
            "baseHeadLocalPosition",
            "baseHeadRotation",
            "baseHeadLocalRotation",
            "baseHeadLocalScale",
            "baseSongTime",
            "baseSongLength",
            "baseNoteJumpMovementSpeed",
            "baseNoteJumpStartBeatOffset",
            "baseJumpDistance",
            // Colors, in the order of WriteColors.
            "baseNote0Color",
            "baseNote1Color",
            "baseObstaclesColor",
            "baseSaberAColor",
            "baseSaberBColor",
            "baseEnvironmentColor0",
            "baseEnvironmentColor1",
            "baseEnvironmentColorW",
            "baseEnvironmentColor0Boost",
            "baseEnvironmentColor1Boost",
            "baseEnvironmentColorWBoost");

        // The editor has no VR controllers or gameplay score. Hands stay at zero (tracks-rs's default) and these
        // keep their initial state while song time stays live.
        private readonly BaseValueBatch constants = new(
            "baseMultiplier",
            "baseEnergy",
            "baseCombo",
            "baseMultipliedScore",
            "baseImmediateMaxPossibleMultipliedScore",
            "baseModifiedScore",
            "baseImmediateMaxPossibleModifiedScore",
            "baseRelativeScore",
            "basePlayerHeight");

        private CameraManager cameraManager;
        private VariableNJSProvider njsProvider;
        private bool constantsWritten;

        internal BaseProviderFeeder(CameraManager cameraManager, VariableNJSProvider njsProvider)
        {
            Bind(cameraManager, njsProvider);
            constants[0] = 1f;
            constants[1] = 1f;
            for (var i = 2; i < constants.Count; i++)
                constants[i] = 0f;
        }

        internal void Bind(CameraManager cameraManager, VariableNJSProvider njsProvider)
        {
            this.cameraManager = cameraManager;
            this.njsProvider = njsProvider;
        }

        internal void Write(BaseProviderContext context)
        {
            if (!constantsWritten)
            {
                context.SetValues(constants);
                constantsWritten = true;
            }

            // Head values follow the selected editing or playback camera. Without one they keep their last value.
            var controller = cameraManager != null ? cameraManager.SelectedCameraController : null;
            var camera = controller != null ? controller.Camera : null;
            if (camera != null)
            {
                var head = camera.transform;
                batch[HeadPosition] = head.position.ToNumerics();
                batch[HeadLocalPosition] = head.localPosition.ToNumerics();
                batch[HeadRotation] = head.rotation.ToNumerics();
                batch[HeadLocalRotation] = head.localRotation.ToNumerics();
                batch[HeadLocalScale] = head.localScale.ToNumerics();
            }

            var atsc = AudioTimeSyncController.Instance;
            batch[SongTime] = atsc != null ? atsc.CurrentSeconds : 0f;

            var song = BeatSaberSongContainer.Instance;
            if (song != null)
            {
                if (song.LoadedSong != null)
                    batch[SongLength] = song.LoadedSong.length;

                var difficulty = song.MapDifficultyInfo;
                if (difficulty != null)
                {
                    batch[NoteJumpSpeed] = njsProvider != null ? njsProvider.NoteJumpSpeed : difficulty.NoteJumpSpeed;
                    batch[NoteJumpOffset] = difficulty.NoteStartBeatOffset;
                }
            }

            batch[JumpDistance] = njsProvider != null ? njsProvider.JumpDistance : 0f;
            WriteColors();
            context.SetValues(batch);
        }

        internal void Reset()
        {
            batch.Clear();
            constantsWritten = false;
        }

        private void WriteColors()
        {
            // Read the original scheme colors, before the editor mirrors note colors for left-handed mode.
            // Without a scheme every color base reads white. Saber colors follow the note colors.
            var scheme = PointDataParsers.ColorScheme;
            batch[FirstColor + 0] = ToValue(scheme != null ? scheme.LeftNoteColor : DefaultColors.White);
            batch[FirstColor + 1] = ToValue(scheme != null ? scheme.RightNoteColor : DefaultColors.White);
            batch[FirstColor + 2] = ToValue(scheme != null ? scheme.ObstacleColor : DefaultColors.White);
            batch[FirstColor + 3] = ToValue(scheme != null ? scheme.LeftNoteColor : DefaultColors.White);
            batch[FirstColor + 4] = ToValue(scheme != null ? scheme.RightNoteColor : DefaultColors.White);
            batch[FirstColor + 5] = ToValue(scheme != null ? scheme.EnvironmentLeftColor : DefaultColors.White);
            batch[FirstColor + 6] = ToValue(scheme != null ? scheme.EnvironmentRightColor : DefaultColors.White);
            batch[FirstColor + 7] = ToValue(scheme != null ? scheme.EnvironmentWhiteColor : DefaultColors.White);
            batch[FirstColor + 8] = ToValue(scheme != null ? scheme.EnvironmentLeftBoostColor : DefaultColors.White);
            batch[FirstColor + 9] = ToValue(scheme != null ? scheme.EnvironmentRightBoostColor : DefaultColors.White);
            batch[FirstColor + 10] = ToValue(scheme != null ? scheme.EnvironmentWhiteBoostColor : DefaultColors.White);
        }

        private static TracksValue ToValue(Color color) => color.ToNumerics();

        public void Dispose()
        {
            batch.Dispose();
            constants.Dispose();
        }
    }
}
