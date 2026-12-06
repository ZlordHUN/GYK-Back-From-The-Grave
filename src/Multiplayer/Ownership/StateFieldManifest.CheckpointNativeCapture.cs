using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string CheckpointNativeCaptureFile =
            "Multiplayer/Persistence/CheckpointNativeCapture.cs";

        private static PayloadDefinition[] CreateCheckpointNativeCapturePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = CheckpointNativeInfoPayloadId,
                    PrimaryFile = CheckpointNativeCaptureFile,
                    CaptureSiteToken = "internal static bool TryCaptureHost(",
                    MemberTypeName = "SaveSlotData",
                    RequiresMemberCoverage = false,
                    RequiresScopedChildSplit = false,
                    RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                    ItemContext = ItemOwnershipContext.Unspecified,
                    BuildRules = BuildCheckpointNativeCaptureRules
                }
            };
        }

        private static StateFieldRule[] BuildCheckpointNativeCaptureRules()
        {
            return Rules(
                NativeSlotInfoRule("stats", true),
                NativeSlotInfoRule("real_time", true),
                NativeSlotInfoRule("game_time", true),
                NativeSlotInfoRule("version", true),
                NativeSlotInfoRule("filename_no_extension", false),
                NativeSlotInfoRule("linked_save", false));
        }

        private static StateFieldRule NativeSlotInfoRule(string name, bool serialized)
        {
            string fieldToken = serialized ? "slot.ToJSON()" : "slot." + name;
            return Rule(
                name,
                StateOwnershipKind.Campaign,
                StateFieldLane.SharedCampaign,
                serialized,
                StateFieldDisposition.ReadOnlySource,
                StateFieldAnchor.RecordMember,
                name,
                fieldToken,
                serialized ? "slot.ToJSON()" : string.Empty,
                string.Empty,
                CheckpointNativeCaptureFile,
                serialized ? CheckpointNativeCaptureFile : string.Empty,
                string.Empty);
        }
    }
}
