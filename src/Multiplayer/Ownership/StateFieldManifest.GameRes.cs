using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The mixed player GameRes bag. Its six serialized members are reflected by
    /// exact name, so a renamed or added member is a capture failure rather than
    /// a silent misread. The two vectors are split containers: their keys are
    /// classified one by one through the GameRes key policy, and the four
    /// dedicated scalars are the same keys in their dedicated fields.
    /// </summary>
    public static partial class StateFieldManifest
    {
        private const string ProfileRuntimeStateFile =
            "Multiplayer/Players/JoinerProfileManager.ReceivedEntryRuntimeState.cs";
        private const string ProfileRecordFile =
            "Multiplayer/Players/JoinerProfileManager.ReceivedCharacterProfile.cs";

        // The character-parameter lane of the profile record. It is a separate
        // production unit so its capture, clear and apply run without the Unity
        // host and can be executed directly against a downloaded host clone.
        private const string PersonalCharacterParametersFile =
            "Multiplayer/Players/PersonalCharacterParameters.cs";

        private const string GameResReferenceFile =
            "Graveyard Keeper Decompiled/Assembly-CSharp/GameRes.cs";

        private static PayloadDefinition[] CreatePlayerGameResPayload()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerGameResPayloadId,
                    PrimaryFile = ProfileRuntimeStateFile,
                    CaptureSiteToken = "SerializedPrivateFieldFlags",
                    MemberTypeName = "GameRes",
                    RequiresMemberCoverage = false,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.SharedCampaign,
                        StateFieldLane.CharacterRecord
                    },
                    ItemContext = ItemOwnershipContext.Unspecified,
                    BuildRules = BuildPlayerGameResRules
                }
            };
        }

        private static StateFieldRule[] BuildPlayerGameResRules()
        {
            return Rules(
                // The key and value vectors are the bag's split representation.
                GameResSplit("_res_type", "GameResTypesField"),
                GameResSplit("_res_v", "GameResValuesField"),

                // The four dedicated scalars are ordinary GameRes keys carried
                // outside the vectors. Their owner comes from the key policy, so
                // the bag cannot claim a different owner for hp, progress, money
                // or durability. Each one is installed through its dedicated
                // profile field, not through the parameter lane: an explicit key
                // is never part of the captured parameter set.
                GameResScalar(
                    "_hp", "hp", "GameResHealthField", "data.hp = health;"),
                GameResScalar(
                    "_progress",
                    "progress",
                    "GameResProgressField",
                    "data.progress = progress;"),
                GameResScalar(
                    "_money",
                    "money",
                    "GameResMoneyField",
                    "data.money = money;"),
                GameResScalar(
                    "_durability",
                    "durability",
                    "GameResDurabilityField",
                    "data.durability = durability;"));
        }

        private static StateFieldRule GameResSplit(
            string fieldName,
            string captureToken)
        {
            return Rule(
                fieldName,
                StateOwnershipKind.ContextualSplit,
                StateFieldLane.SharedCampaign,
                serialized: true,
                StateFieldDisposition.RecurseIntoChildren,
                StateFieldAnchor.None,
                string.Empty,
                captureToken,
                GameResVectorCodecToken(fieldName),
                string.Empty,
                ProfileRuntimeStateFile,
                GameResReferenceFile,
                ProfileRecordFile);
        }

        private static string GameResVectorCodecToken(string fieldName)
        {
            return string.Equals(fieldName, "_res_type", StringComparison.Ordinal)
                ? "private List<string> _res_type"
                : "private List<float> _res_v";
        }

        private static StateFieldRule GameResScalar(
            string fieldName,
            string anchorName,
            string captureToken,
            string installToken)
        {
            StateOwnershipKind ownership = ScalarOwnership(anchorName);
            return Rule(
                fieldName,
                ownership,
                StateFieldManifest.LaneFor(ownership),
                serialized: true,
                ownership == StateOwnershipKind.Campaign
                    ? StateFieldDisposition.InstallAuthoritative
                    : StateFieldDisposition.InstallAdmittedOwner,
                StateFieldAnchor.PlayerGameResKey,
                anchorName,
                captureToken,
                "private float " + fieldName,
                installToken,
                ProfileRuntimeStateFile,
                GameResReferenceFile,
                ProfileRecordFile);
        }

        /// <summary>
        /// The owner of a dedicated GameRes scalar is whatever the key policy
        /// says; the manifest never guesses. An unclassified scalar keeps the
        /// character lane so the structural audit rejects it instead of
        /// admitting a campaign install.
        /// </summary>
        private static StateOwnershipKind ScalarOwnership(string key)
        {
            StateOwnershipRule rule;
            if (StateOwnershipPolicy.TryClassifyPlayerGameResParameter(
                    key,
                    out rule) &&
                (rule.Ownership == StateOwnershipKind.Campaign ||
                 rule.Ownership == StateOwnershipKind.Character))
            {
                return rule.Ownership;
            }

            return StateOwnershipKind.Unclassified;
        }
    }
}
