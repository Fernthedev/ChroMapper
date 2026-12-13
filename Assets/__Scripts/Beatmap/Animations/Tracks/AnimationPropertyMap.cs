using TracksRs;

namespace Beatmap.Animations.Tracks
{
    // A track property as tracks-rs stores it, plus whether the map wrote it with its V2 name.
    // V2 names change how ChroMapper applies some values (lane units, which targets they move),
    // so tracks remember which spelling set each property.
    internal readonly struct AnimationProperty
    {
        internal PropertyNames Name { get; }
        internal TracksValueType Type { get; }
        internal bool Legacy { get; }

        internal AnimationProperty(PropertyNames name, TracksValueType type, bool legacy)
        {
            Name = name;
            Type = type;
            Legacy = legacy;
        }
    }

    internal static class AnimationPropertyMap
    {
        // One past the highest PropertyNames value, for per-property arrays.
        internal const int Count = (int)PropertyNames.UnknownPropertyName + 1;

        // V2 names follow tracks-rs: _position is Position and _rotation is Rotation.
        // AnimateTrack properties that ChroMapper applies to tracks.
        internal static bool TryGetTrackProperty(string key, out AnimationProperty property)
        {
            property = key switch
            {
                AnimationPropertyKeys.DissolveKey => Float(PropertyNames.Dissolve, false),
                AnimationPropertyKeys.LegacyDissolveKey => Float(PropertyNames.Dissolve, true),
                AnimationPropertyKeys.DissolveArrowKey => Float(PropertyNames.DissolveArrow, false),
                AnimationPropertyKeys.LegacyDissolveArrowKey => Float(PropertyNames.DissolveArrow, true),
                AnimationPropertyKeys.LocalRotationKey => Quat(PropertyNames.LocalRotation, false),
                AnimationPropertyKeys.LegacyLocalRotationKey => Quat(PropertyNames.LocalRotation, true),
                AnimationPropertyKeys.RotationKey => Quat(PropertyNames.Rotation, false),
                AnimationPropertyKeys.LegacyRotationKey => Quat(PropertyNames.Rotation, true),
                AnimationPropertyKeys.OffsetWorldRotationKey => Quat(PropertyNames.OffsetRotation, false),
                AnimationPropertyKeys.PositionKey => Vec3(PropertyNames.Position, false),
                AnimationPropertyKeys.LegacyPositionKey => Vec3(PropertyNames.Position, true),
                AnimationPropertyKeys.OffsetPositionKey => Vec3(PropertyNames.OffsetPosition, false),
                AnimationPropertyKeys.LocalPositionKey => Vec3(PropertyNames.LocalPosition, false),
                AnimationPropertyKeys.LegacyLocalPositionKey => Vec3(PropertyNames.LocalPosition, true),
                AnimationPropertyKeys.ScaleKey => Vec3(PropertyNames.Scale, false),
                AnimationPropertyKeys.LegacyScaleKey => Vec3(PropertyNames.Scale, true),
                AnimationPropertyKeys.ColorKey => Color(false),
                AnimationPropertyKeys.LegacyColorKey => Color(true),
                AnimationPropertyKeys.TimeKey => Float(PropertyNames.Time, false),
                AnimationPropertyKeys.LegacyTimeKey => Float(PropertyNames.Time, true),
                AnimationPropertyKeys.InteractableKey => Float(PropertyNames.Cuttable, false),
                AnimationPropertyKeys.LegacyInteractableKey => Float(PropertyNames.Cuttable, true),
                _ => None
            };
            return property.Type != TracksValueType.Unknown;
        }

        // AssignPathAnimation properties that ChroMapper applies to gameplay objects.
        internal static bool TryGetPathProperty(string key, out AnimationProperty property)
        {
            property = key switch
            {
                AnimationPropertyKeys.DissolveKey => Float(PropertyNames.Dissolve, false),
                AnimationPropertyKeys.LegacyDissolveKey => Float(PropertyNames.Dissolve, true),
                AnimationPropertyKeys.DissolveArrowKey => Float(PropertyNames.DissolveArrow, false),
                AnimationPropertyKeys.LegacyDissolveArrowKey => Float(PropertyNames.DissolveArrow, true),
                AnimationPropertyKeys.LocalRotationKey => Quat(PropertyNames.LocalRotation, false),
                AnimationPropertyKeys.LegacyLocalRotationKey => Quat(PropertyNames.LocalRotation, true),
                AnimationPropertyKeys.LegacyRotationKey => Quat(PropertyNames.Rotation, true),
                AnimationPropertyKeys.OffsetWorldRotationKey => Quat(PropertyNames.OffsetRotation, false),
                AnimationPropertyKeys.LegacyPositionKey => Vec3(PropertyNames.Position, true),
                AnimationPropertyKeys.OffsetPositionKey => Vec3(PropertyNames.OffsetPosition, false),
                AnimationPropertyKeys.DefinitePositionKey => Vec3(PropertyNames.DefinitePosition, false),
                AnimationPropertyKeys.LegacyDefinitePositionKey => Vec3(PropertyNames.DefinitePosition, true),
                AnimationPropertyKeys.ScaleKey => Vec3(PropertyNames.Scale, false),
                AnimationPropertyKeys.LegacyScaleKey => Vec3(PropertyNames.Scale, true),
                AnimationPropertyKeys.ColorKey => Color(false),
                AnimationPropertyKeys.LegacyColorKey => Color(true),
                AnimationPropertyKeys.InteractableKey => Float(PropertyNames.Cuttable, false),
                AnimationPropertyKeys.LegacyInteractableKey => Float(PropertyNames.Cuttable, true),
                _ => None
            };
            return property.Type != TracksValueType.Unknown;
        }

        // The key RestoreRemovedTrackProperty expects for a property that lost its last event.
        internal static string RestoreKey(PropertyNames name, bool legacy) => name switch
        {
            PropertyNames.Dissolve => legacy ? AnimationPropertyKeys.LegacyDissolveKey : AnimationPropertyKeys.DissolveKey,
            PropertyNames.Time => legacy ? AnimationPropertyKeys.LegacyTimeKey : AnimationPropertyKeys.TimeKey,
            PropertyNames.Scale => legacy ? AnimationPropertyKeys.LegacyScaleKey : AnimationPropertyKeys.ScaleKey,
            PropertyNames.Position => legacy ? AnimationPropertyKeys.LegacyPositionKey : AnimationPropertyKeys.PositionKey,
            PropertyNames.LocalPosition => legacy ? AnimationPropertyKeys.LegacyLocalPositionKey : AnimationPropertyKeys.LocalPositionKey,
            PropertyNames.Rotation => legacy ? AnimationPropertyKeys.LegacyRotationKey : AnimationPropertyKeys.RotationKey,
            PropertyNames.LocalRotation => legacy ? AnimationPropertyKeys.LegacyLocalRotationKey : AnimationPropertyKeys.LocalRotationKey,
            _ => null
        };

        private static readonly AnimationProperty None = new(PropertyNames.UnknownPropertyName, TracksValueType.Unknown, false);

        private static AnimationProperty Float(PropertyNames name, bool legacy) => new(name, TracksValueType.Float, legacy);
        private static AnimationProperty Vec3(PropertyNames name, bool legacy) => new(name, TracksValueType.Vector3, legacy);
        private static AnimationProperty Quat(PropertyNames name, bool legacy) => new(name, TracksValueType.Quaternion, legacy);
        private static AnimationProperty Color(bool legacy) => new(PropertyNames.Color, TracksValueType.Vector4, legacy);
    }
}
