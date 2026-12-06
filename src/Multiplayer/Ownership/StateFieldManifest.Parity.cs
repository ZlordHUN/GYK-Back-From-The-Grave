using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The player-parity wire payload: session framing, the split campaign
    /// projection, the sender's own character comparison values, live
    /// presentation for the sending actor, and locally derived values. Runtime
    /// tool, attack and control fields are retained as passive owner-bound facts;
    /// they do not arm the receiver's native gameplay machinery.
    /// </summary>
    public static partial class StateFieldManifest
    {
        private const string ParityPresentationInstallFile =
            "Multiplayer/Players/PlayerParitySync.RemotePresentation.cs";

        private static PayloadDefinition[] CreatePlayerParityPayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerParityPayloadId,
                    PrimaryFile = "Multiplayer/Players/PlayerParitySync.cs",
                    CaptureSiteToken = "CaptureSnapshot()",
                    MemberTypeName = "PlayerParitySync.PlayerParitySnapshot",
                    RequiresMemberCoverage = false,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.SharedCampaign,
                        StateFieldLane.CharacterRecord,
                        StateFieldLane.SenderSessionRuntime
                    },
                    ItemContext = ItemOwnershipContext.Unspecified,
                    BuildRules = BuildPlayerParityRules
                }
            };
        }

        private static StateFieldRule[] BuildPlayerParityRules()
        {
            return Rules(
                // Session framing. Consumed by the transport, never installed
                // into gameplay or persistence.
                Framing("Version"),
                Framing("OriginSteamId"),
                Framing("TransportSessionNonce"),
                Framing("Sequence"),
                // Pose stamp (payload version 6). Decoded, then passed to the arbiter
                // by the animator-global callers, which confirm it first (slice W5).
                Framing("PoseSequence"),
                Framing("OwnerKind"),
                Framing("ActionSequence"),
                Framing("GameTime"),
                Framing("CampaignRevision"),
                ParityRule(
                    "CampaignBodyCapacity",
                    StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign,
                    serialized: true,
                    StateFieldDisposition.InstallAuthoritative,
                    StateFieldAnchor.RecordMember,
                    "CampaignBodyCapacity",
                    "CampaignBodyCapacity = campaignBodyCapacity",
                    "TryApplyHostCampaignBodyCapacityProjection"),
                Framing("CampaignAcknowledgements"),

                // Shared campaign content. Both containers are split roots whose
                // children are classified key by key; the recursion site is the
                // key-level classifier.
                ParityCampaignSplit("PlayerParamsJson", serialized: true),
                ParityCampaignSplit("CampaignProjection", serialized: false),

                // The sender's own Steam-ID character values travel for
                // comparison only. They are never installed from this payload:
                // the character record is the install lane.
                ParityCharacter("MaxHp", "max_hp", "save.max_hp"),
                ParityCharacter("MaxEnergy", "max_energy", "save.max_energy"),
                ParityCharacter("MaxSanity", "max_sanity", "save.max_sanity"),
                ParityCharacter("BuffJsons", "buffs", "BuffJsons = new List<string>()"),

                // Live presentation of the sending actor, installable for the
                // current session only.
                ParitySession(
                    "AnimState",
                    "anim_state",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ItemType",
                    "item_type",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "GlobalState",
                    "global_state",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "Direction",
                    "direction",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySessionItem(
                    "OverheadItemJson",
                    "id",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ZoneId",
                    "remote_zone_id",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "SubZoneId",
                    "remote_sub_zone_id",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "IsInDungeon",
                    "remote_is_in_dungeon",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "DungeonLevel",
                    "remote_dungeon_level",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "DungeonPresetName",
                    "remote_dungeon_preset_name",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ControlEnabled",
                    "control_enabled",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolIsUsing",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolPlayingAnimation",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolDrivenByAnimEvent",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTargetStateChanged",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTriedToStop",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolWasUsing",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolActionDelay",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolActionElapsed",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolCurrentType",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTargetUniqueId",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTargetObjId",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTargetCustomTag",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "ToolTargetPosition",
                    "tool_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackPerforming",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackType",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackAnimBasedTiming",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackUsingItem",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackSuccessed",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),
                ParitySession(
                    "AttackStoppedElapsed",
                    "attack_context",
                    "RemotePlayerParityPresentationRouter.TryApply"),

                // A serialized presence hint that is re-derived from the
                // projected item, never trusted as a custody claim.
                RootDerivedParity(
                    "HasOverhead",
                    "has_overhead",
                    serialized: true,
                    "snapshot.HasOverhead = !string.IsNullOrEmpty(snapshot.OverheadItemJson)"),

                // Purely local computations.
                ParityDerived(
                    "CampaignFingerprint",
                    serialized: false,
                    "BuildCampaignValueFingerprint"),
                ParityDerived(
                    "StatsFingerprint",
                    serialized: false,
                    "BuildStatsFingerprint"),
                ParityDerived(
                    "ActionFingerprint",
                    serialized: false,
                    "BuildActionFingerprint"),
                ParityDerived(
                    "Fingerprint",
                    serialized: false,
                    "BuildFingerprints"));
        }

        /// <summary>
        /// A parity row: capture and codec sites default to the payload's
        /// primary file; receiver installation can name its exact handoff file.
        /// </summary>
        private static StateFieldRule ParityRule(
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            bool serialized,
            StateFieldDisposition disposition,
            StateFieldAnchor anchorKind,
            string anchorName,
            string captureToken,
            string installToken,
            string installFile = "")
        {
            return Rule(
                fieldName,
                ownership,
                lane,
                serialized,
                disposition,
                anchorKind,
                anchorName,
                captureToken,
                string.Empty,
                installToken,
                string.Empty,
                string.Empty,
                installFile);
        }

        private static StateFieldRule Framing(string fieldName)
        {
            return Row(
                fieldName,
                StateOwnershipKind.SessionRuntime,
                StateFieldLane.Envelope,
                serialized: true,
                StateFieldDisposition.ConsumeAsFraming,
                StateFieldAnchor.None,
                string.Empty);
        }

        private static StateFieldRule ParityCampaignSplit(
            string fieldName,
            bool serialized)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.ContextualSplit,
                StateFieldLane.SharedCampaign,
                serialized,
                StateFieldDisposition.RecurseIntoChildren,
                StateFieldAnchor.None,
                string.Empty,
                "ClassifyPlayerGameResParameter",
                string.Empty);
        }

        private static StateFieldRule ParityCharacter(
            string fieldName,
            string anchorName,
            string captureToken)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.Character,
                StateFieldLane.CharacterRecord,
                serialized: true,
                StateFieldDisposition.ReadOnlySource,
                StateFieldAnchor.PlayerRootField,
                anchorName,
                captureToken,
                string.Empty);
        }

        private static StateFieldRule ParitySession(
            string fieldName,
            string anchorName,
            string installToken)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.SessionRuntime,
                StateFieldLane.SenderSessionRuntime,
                serialized: true,
                StateFieldDisposition.InstallSenderSession,
                StateFieldAnchor.PlayerRootField,
                anchorName,
                string.Empty,
                installToken,
                ParityPresentationInstallFile);
        }

        private static StateFieldRule ParitySessionItem(
            string fieldName,
            string anchorName,
            string installToken)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.SessionRuntime,
                StateFieldLane.SenderSessionRuntime,
                serialized: true,
                StateFieldDisposition.InstallSenderSession,
                StateFieldAnchor.SessionItemProjection,
                anchorName,
                string.Empty,
                installToken,
                ParityPresentationInstallFile);
        }

        private static StateFieldRule RootDerivedParity(
            string fieldName,
            string anchorName,
            bool serialized,
            string captureToken)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived,
                serialized,
                StateFieldDisposition.RecomputeLocally,
                StateFieldAnchor.PlayerRootField,
                anchorName,
                captureToken,
                string.Empty);
        }

        private static StateFieldRule ParityDerived(
            string fieldName,
            bool serialized,
            string captureToken)
        {
            return ParityRule(
                fieldName,
                StateOwnershipKind.Derived,
                StateFieldLane.LocalDerived,
                serialized,
                StateFieldDisposition.RecomputeLocally,
                StateFieldAnchor.None,
                string.Empty,
                captureToken,
                string.Empty);
        }
    }
}
