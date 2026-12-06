using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The Steam-ID character profile record. It is a mod-owned type, so its
    /// coverage is checked in both directions: every declared field must still
    /// exist on the record, and every record member must be declared or
    /// explicitly ignored. A new member therefore fails the build and, at
    /// runtime, refuses the profile boundary instead of being written with no
    /// owner.
    /// </summary>
    public static partial class StateFieldManifest
    {
        private const string ProfileCaptureFile =
            "Multiplayer/Players/JoinerProfileManager.NativeBootstrapCapture.cs";

        private static PayloadDefinition[] CreateCharacterProfilePayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = CharacterProfilePayloadId,
                    PrimaryFile = ProfileRecordFile,
                    CaptureSiteToken = "CaptureFromPlayerState(",
                    CodecSiteToken = "TryReadProfile(",
                    InstallSiteToken = "ApplyToSavePlayer(",
                    MemberTypeName = "JoinerProfileManager.JoinerProfile",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.CharacterRecord,
                        StateFieldLane.LocalDerived
                    },
                    ItemContext = ItemOwnershipContext.Unspecified,
                    BuildRules = BuildCharacterProfileRules
                }
            };
        }

        private static StateFieldRule[] BuildCharacterProfileRules()
        {
            return Rules(
                // Steam-ID character state restored onto the admitted character.
                ProfileCharacter("inventorySize"),
                ProfileCharacter("inventoryItems", "SerializeItems("),
                ProfileCharacter("toolbeltItems", "SerializeItems("),
                ProfileCharacter("toolbarState"),
                ProfileCharacter("money"),
                ProfileCharacter("health"),
                ProfileCharacter("energy"),
                ProfileCharacter("tiredness"),
                ProfileCharacter("tired"),
                ProfileCharacter("progress"),
                ProfileCharacter("durability"),
                ProfileCharacter("maximumHealth"),
                ProfileCharacter("maximumEnergy"),
                ProfileCharacter("maximumSanity"),
                ProfileCharacter("sanity"),
                ProfileCharacter("redTechnologyPoints"),
                ProfileCharacter("greenTechnologyPoints"),
                ProfileCharacter("blueTechnologyPoints"),
                ProfileCharacter("violetTechnologyPoints"),
                ProfileCharacter("refugeeGratitudePoints"),
                ProfileCharacter("personalGrantReceipts"),
                ProfileCharacterWithInstall(
                    "overheadItemJson",
                    "SerializeCapturedItem(overhead, Current)",
                    "TryApplyOverheadItem("),
                ProfileFlag("overheadItemId", "overheadItemId ="),
                ProfileCharacter("positionX"),
                ProfileCharacter("positionY"),
                ProfileCharacter("positionZ"),
                ProfileCharacter("identificationColor"),

                // Effects are captured and installed as one audited set.
                ProfileCharacterWithInstall(
                    "buffsCapturedAtGameTime",
                    "SerializeBuffs(",
                    "ApplyPersonalBuffs("),
                ProfileCharacterWithInstall(
                    "buffJsons",
                    "SerializeBuffs(",
                    "ApplyPersonalBuffs("),
                ProfileCharacterWithInstall(
                    "mixedStatResiduals",
                    "TryCaptureOwnerResiduals(",
                    "TryReplaceMixedContributions("),
                // Format 19: the custody ids this character was credited for. No producer yet (WP-6 stage 2 (iii)).
                ProfileCharacter("payerCreditMarker"),

                // The split containers: the character's aggregate parameters and
                // the appearance record. Their children are classified by their
                // own policies. The parameter lane lives in its own production
                // file so its capture, clear and apply are executable off-host.
                ProfileSplit(
                    "characterParameters",
                    "internal static bool Capture(",
                    PersonalCharacterParametersFile),
                ProfileSplit("cosmeticsState", "CharacterCosmeticsState"),

                // Presence flags: they say whether a value above was captured,
                // and are recomputed rather than installed.
                ProfileFlag("hasMoney"),
                ProfileFlag("hasHealthState"),
                ProfileFlag("hasEnergyState"),
                ProfileFlag("hasProgressDurabilityState"),
                ProfileFlag("hasMaximumStats"),
                ProfileFlag("hasSanityState"),
                ProfileFlag("hasTechnologyPointBalances"),
                ProfileFlag("hasRefugeeGratitude"),
                ProfileFlag("hasBuffState"),
                ProfileFlag("hasPosition", "hasPosition = true;"),
                ProfileFlag(
                    "hasPreparedItemCandidates",
                    "hasPreparedItemCandidates = true;",
                    ProfileRecordFile),

                // Record bookkeeping and prepared install candidates.
                ProfileSource("gameVersion", "CaptureFromPlayerState("),
                ProfileFlag("sourceFormatVersion"),
                ProfileSource("boundSaveHash", "BindToRevision(", ProfileRecordFile),
                ProfileSource("parentSaveHash", "BindToRevision(", ProfileRecordFile),
                ProfileSource("revisionKind", "BindToRevision(", ProfileRecordFile),
                Rule(
                    "sourceCapsuleCustody",
                    StateOwnershipKind.Character,
                    StateFieldLane.CharacterRecord,
                    serialized: true,
                    StateFieldDisposition.ReadOnlySource,
                    StateFieldAnchor.RecordMember,
                    string.Empty,
                    "TryAttachSourceCapsuleCustody(",
                    "TryDecodeLocalProfileEnvelope(",
                    string.Empty,
                    "Multiplayer/Players/JoinerProfileManager.CapsuleAdapter.cs",
                    "Multiplayer/Players/JoinerProfileManager.CapsuleAdapter.cs",
                    string.Empty),

                // The campaign revision this record was captured against. It is
                // durable provenance read back on this process to decide whether an
                // offline character carries forward; it is never installed onto a
                // character, so it has a capture site and no install site.
                ProfileSource(
                    "characterLineage",
                    "TryBindToCampaignHead(",
                    ProfileRecordFile),
                ProfileSource("characterSteamId", "CaptureFromPlayerState("),
                // Temporary pre-quest source pins are retained only until the
                // immutable bootstrap body is accepted. They are neither part
                // of the durable record nor installable character state.
                ProfileFlag(
                    "nativeFreshSourceEvidence",
                    "new NativeBootstrapFreshSourceEvidence(",
                    "Multiplayer/Players/JoinerProfileManager.NativeBootstrapCapture.cs"),

                ProfileFlag(
                    "preparedInventoryItems",
                    "TryPrepareItemCandidates(",
                    ProfileRecordFile),
                ProfileFlag(
                    "preparedToolbeltItems",
                    "TryPrepareItemCandidates(",
                    ProfileRecordFile),
                ProfileFlag(
                    "preparedOverheadItem",
                    "TryPrepareItemCandidates(",
                    ProfileRecordFile));
        }

        private static StateFieldRule ProfileCharacter(string fieldName)
        {
            return ProfileCharacterWithInstall(fieldName, string.Empty, string.Empty);
        }

        private static StateFieldRule ProfileCharacter(
            string fieldName,
            string captureToken)
        {
            return ProfileCharacterWithInstall(
                fieldName,
                captureToken,
                string.Empty);
        }

        private static StateFieldRule ProfileCharacterWithInstall(
            string fieldName,
            string captureToken,
            string installToken)
        {
            return Rule(
                fieldName,
                StateOwnershipKind.Character,
                StateFieldLane.CharacterRecord,
                serialized: true,
                StateFieldDisposition.InstallAdmittedOwner,
                StateFieldAnchor.RecordMember,
                string.Empty,
                captureToken,
                string.Empty,
                installToken,
                ProfileCaptureFile,
                ProfileRecordFile,
                ProfileRecordFile);
        }

        private static StateFieldRule ProfileSplit(
            string fieldName,
            string captureToken)
        {
            return ProfileSplit(fieldName, captureToken, ProfileCaptureFile);
        }

        private static StateFieldRule ProfileSplit(
            string fieldName,
            string captureToken,
            string captureFile)
        {
            return Rule(
                fieldName,
                StateOwnershipKind.ContextualSplit,
                StateFieldLane.CharacterRecord,
                serialized: true,
                StateFieldDisposition.RecurseIntoChildren,
                StateFieldAnchor.RecordMember,
                string.Empty,
                captureToken,
                string.Empty,
                string.Empty,
                captureFile,
                ProfileRecordFile,
                ProfileRecordFile);
        }

        private static StateFieldRule ProfileFlag(string fieldName)
        {
            return ProfileFlag(fieldName, string.Empty);
        }

        /// <summary>
        /// Record provenance that this process reads back as a verification
        /// source. It is never installed onto a character, so it declares a
        /// capture site and no install site.
        /// </summary>
        private static StateFieldRule ProfileSource(
            string fieldName,
            string captureToken,
            string captureFile = null)
        {
            return Rule(
                fieldName,
                StateOwnershipKind.Character,
                StateFieldLane.CharacterRecord,
                serialized: true,
                StateFieldDisposition.ReadOnlySource,
                StateFieldAnchor.RecordMember,
                string.Empty,
                captureToken,
                string.Empty,
                string.Empty,
                captureFile ?? ProfileCaptureFile,
                ProfileRecordFile,
                ProfileRecordFile);
        }

        private static StateFieldRule ProfileFlag(
            string fieldName,
            string captureToken,
            string captureFile = null)
        {
            return Rule(
                fieldName,
                StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived,
                serialized: false,
                StateFieldDisposition.RecomputeLocally,
                StateFieldAnchor.RecordMember,
                string.Empty,
                captureToken,
                string.Empty,
                string.Empty,
                captureFile ?? ProfileCaptureFile,
                ProfileRecordFile,
                ProfileRecordFile);
        }
    }
}
