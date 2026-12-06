using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The serialized item tree in each of the three contexts it can be read
    /// in. The accepted JSON member set is exactly the manifest's serialized
    /// rows: a member the manifest does not admit for the context is refused
    /// before any Item is materialized, so the decoder can no longer accept a
    /// field that has no declared owner in that context.
    /// </summary>
    public static partial class StateFieldManifest
    {
        private const string ItemValidationFile =
            "Multiplayer/Ownership/ItemJsonStateValidation.cs";
        private const string ItemDecodeFile =
            "Multiplayer/Ownership/BoundedItemJson.cs";
        private const string NativeItemBoundaryFile =
            "Multiplayer/Ownership/NativeItemStateBoundary.cs";
        private const string CarryVisualFile =
            "Network/Session/OnlineCoopManager.CarryVisual.cs";

        /// <summary>
        /// The exact JSON member names the decoder admits for a nonsession item
        /// context. A name outside this set is refused before an Item exists.
        /// </summary>
        private static readonly string[] SerializedItemFieldKeys =
        {
            "id",
            "value",
            "linked_id",
            "chance_group",
            "common_chance",
            "self_chance",
            "min_value",
            "max_value",
            "multiquality_items",
            "equipped_as",
            "is_unique",
            "drop_zone_id",
            "sub_name",
            "_params",
            "worker_unique_id",
            "_serialize_depth",
            "_serialized_data"
        };

        /// <summary>
        /// Field names the decoder refuses because Unity never emits them from
        /// Item.ToJSON. They are declared so the coverage audit can prove the
        /// rejection set is exactly the policy's nonserialized set.
        /// </summary>
        private static readonly string[] RejectedItemFieldKeys =
        {
            "inventory",
            "secondary_inventory",
            "_definition",
            "_definition_set",
            "_definition_set_id",
            "_cached_drop_zone_id",
            "_cached_world_zone",
            "_cached_zone_dur_k"
        };

        private static PayloadDefinition[] CreateItemPayloads()
        {
            return new[]
            {
                CreateItemPayload(
                    ItemCampaignPayloadId,
                    ItemOwnershipContext.CampaignWorldState,
                    StateFieldLane.SharedCampaign,
                    StateOwnershipKind.Campaign,
                    StateFieldDisposition.InstallAuthoritative,
                    ItemDecodeFile,
                    "TryDeserialize("),
                CreateItemPayload(
                    ItemCharacterPayloadId,
                    ItemOwnershipContext.SteamIdCharacterState,
                    StateFieldLane.CharacterRecord,
                    StateOwnershipKind.Character,
                    StateFieldDisposition.InstallAdmittedOwner,
                    ProfileRecordFile,
                    "TryValidatePreparedItemSet("),
                CreateItemPayload(
                    ItemSessionPayloadId,
                    ItemOwnershipContext.SessionActorProjection,
                    StateFieldLane.SenderSessionRuntime,
                    StateOwnershipKind.SessionRuntime,
                    StateFieldDisposition.InstallSenderSession,
                    CarryVisualFile,
                    "TryCreateRemoteOverheadProjection(")
            };
        }

        private static PayloadDefinition CreateItemPayload(
            string payloadId,
            ItemOwnershipContext context,
            StateFieldLane lane,
            StateOwnershipKind ownership,
            StateFieldDisposition disposition,
            string installFile,
            string installToken)
        {
            return new PayloadDefinition
            {
                Id = payloadId,
                PrimaryFile = ItemValidationFile,
                CaptureSiteToken = "TryReadEnvelope(",
                InstallSiteToken = installToken,
                MemberTypeName = "Item",
                RequiresMemberCoverage = false,
                RequiresScopedChildSplit =
                    context != ItemOwnershipContext.SessionActorProjection,
                RequiredLanes = new[] { lane },
                ItemContext = context,
                BuildRules = () => BuildItemRules(
                    context,
                    lane,
                    ownership,
                    disposition,
                    installFile,
                    installToken)
            };
        }

        private static StateFieldRule[] BuildItemRules(
            ItemOwnershipContext context,
            StateFieldLane lane,
            StateOwnershipKind containerOwnership,
            StateFieldDisposition installDisposition,
            string installFile,
            string installToken)
        {
            var rules = new List<StateFieldRule>();
            if (context == ItemOwnershipContext.SessionActorProjection)
            {
                string[] projected =
                    StateOwnershipPolicy.GetSessionActorProjectionItemFieldKeys();
                for (int i = 0; i < projected.Length; i++)
                {
                    rules.Add(
                        ItemRule(
                            projected[i],
                            StateOwnershipKind.SessionRuntime,
                            StateFieldLane.SenderSessionRuntime,
                            StateFieldDisposition.InstallSenderSession,
                            StateFieldAnchor.SessionItemProjection,
                            projected[i],
                            installFile,
                            installToken));
                }
                return rules.ToArray();
            }

            string[] containerOwned =
                StateOwnershipPolicy.GetContainerOwnedItemFieldKeys();
            for (int i = 0; i < containerOwned.Length; i++)
            {
                string name = containerOwned[i];
                if (IsItemFieldRejected(name))
                {
                    // Never emitted by Item.ToJSON: the container's children
                    // travel inside _serialized_data instead, and the decoder
                    // refuses the member outright.
                    rules.Add(
                        ItemRule(
                            name,
                            containerOwnership,
                            lane,
                            StateFieldDisposition.RecurseIntoChildren,
                            StateFieldAnchor.ItemField,
                            name,
                            string.Empty,
                            string.Empty,
                            RejectedItemFieldCapture));
                    continue;
                }

                if (!IsItemFieldSerialized(name))
                    continue;

                rules.Add(
                    ItemRule(
                        name,
                        containerOwnership,
                        lane,
                        installDisposition,
                        StateFieldAnchor.ItemField,
                        name,
                        installFile,
                        installToken));
            }

            string[] contextual =
                StateOwnershipPolicy.GetContextualItemFieldKeys();
            for (int i = 0; i < contextual.Length; i++)
            {
                rules.Add(
                    ItemRule(
                        contextual[i],
                        StateOwnershipKind.ContextualSplit,
                        lane,
                        StateFieldDisposition.RecurseIntoChildren,
                        StateFieldAnchor.ItemField,
                        contextual[i],
                        string.Empty,
                        string.Empty));
            }

            string[] derived =
                StateOwnershipPolicy.GetDerivedItemFieldKeys();
            for (int i = 0; i < derived.Length; i++)
            {
                string name = derived[i];
                rules.Add(
                    ItemRule(
                        name,
                        StateOwnershipKind.Derived,
                        StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally,
                        StateFieldAnchor.ItemField,
                        name,
                        string.Empty,
                        string.Empty,
                        IsItemFieldSerialized(name)
                            ? string.Empty
                            : RejectedItemFieldCapture));
            }

            return rules.ToArray();
        }

        private const string RejectedItemFieldCapture =
            "item JSON contains a nonserialized field";

        private static StateFieldRule ItemRule(
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            StateFieldDisposition disposition,
            StateFieldAnchor anchorKind,
            string anchorName,
            string installFile,
            string installToken,
            string captureToken = null)
        {
            bool serialized = IsItemFieldSerialized(fieldName);
            return Rule(
                fieldName,
                ownership,
                lane,
                serialized,
                disposition,
                anchorKind,
                anchorName,
                captureToken ?? (serialized ? "TrySerialize(" : string.Empty),
                serialized ? "\"" + fieldName + "\"" : string.Empty,
                installToken,
                serialized ? NativeItemBoundaryFile : ItemValidationFile,
                ItemValidationFile,
                installFile);
        }

        private static bool IsItemFieldSerialized(string fieldName)
        {
            return Array.IndexOf(SerializedItemFieldKeys, fieldName) >= 0;
        }

        private static bool IsItemFieldRejected(string fieldName)
        {
            return Array.IndexOf(RejectedItemFieldKeys, fieldName) >= 0;
        }
    }
}
