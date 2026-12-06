using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static StateFieldRule[] Rules(params StateFieldRule[] rules)
        {
            return rules ?? new StateFieldRule[0];
        }

        /// <summary>A row that inherits the payload's capture site.</summary>
        private static StateFieldRule Row(
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            bool serialized,
            StateFieldDisposition disposition,
            StateFieldAnchor anchorKind,
            string anchorName)
        {
            return Rule(
                fieldName,
                ownership,
                lane,
                serialized,
                disposition,
                anchorKind,
                anchorName,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty);
        }

        private static StateFieldRule Rule(
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            bool serialized,
            StateFieldDisposition disposition,
            StateFieldAnchor anchorKind,
            string anchorName,
            string captureToken,
            string codecToken,
            string installToken,
            string captureFile,
            string codecFile,
            string installFile,
            string serializationCondition = "")
        {
            return new StateFieldRule(
                fieldName,
                ownership,
                lane,
                serialized,
                disposition,
                anchorKind,
                anchorName,
                captureToken,
                codecToken,
                installToken,
                captureFile,
                codecFile,
                installFile,
                serializationCondition);
        }
    }
}
