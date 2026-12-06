using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class DeferredNestedChestDepositIntent
        {
            public ChestMoveCapture Capture;
            public CharacterItemPath ItemPath;
            public LocalOperationAuthority Authority;
            public object ResetIncarnation;
        }

        private DeferredNestedChestDepositIntent deferredNestedChestDepositIntent;

        public const string PersonalUseCapabilityKey = "puse";
        public const string PersonalUseCapabilityValue = "2";

        private static bool PeerSupportsPersonalUseValidation(CSteamID peer)
        {
            CSteamID lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (peer == CSteamID.Nil || lobbyID == CSteamID.Nil)
                return false;
            string capability = SteamMatchmaking.GetLobbyMemberData(
                lobbyID, peer, PersonalUseCapabilityKey);
            return string.Equals(
                capability, PersonalUseCapabilityValue, StringComparison.Ordinal);
        }

        /// <summary>
        /// Defers an applicable online client use until the admitted host validates
        /// the exact local actor's checkpoint and item path. Offline/host and a
        /// currently authenticated peer without the capability retain vanilla use.
        /// </summary>
        internal bool TryDeferPersonalConsumableUse(
            WorldGameObject player,
            Item item,
            Vector3? effectBubblePosition,
            Item useFromBag)
        {
            if (TryConsumeApprovedPersonalUseToken(
                    player, item, effectBubblePosition, useFromBag))
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (!isSyncEnabled || !isActiveAndEnabled || online == null ||
                !online.IsOnlineCoopEnabled || player == null || item == null)
                return false;

            // Capture actor/session/root authority before classifying Item state
            // or asking the lobby for the capability value.
            if (!TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.InventorySnapshot,
                    out LocalOperationAuthority authority))
                return true;
            if (!IsLocalOperationAuthorityCurrent(authority))
                return true;
            if (authority.Session.Role == ActorOperationSessionRole.Host)
            {
                if (!IsLocalOperationAuthorityPassiveCurrent(authority))
                    return true;
                // Phase A SAVECUT: the host's own use has no requester to answer, so it is blocked, not queued, while the
                // item hold is on or a held request waits. Returning true makes the Harmony prefix skip the vanilla
                // UseItemFromInventory, so nothing is consumed and the item stays where it is.
                if (PersonalUseHostLocalBlocked())
                {
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + PersonalUsePausedReason);
                    return true;
                }
                return false;
            }
            if (authority.Session.Role != ActorOperationSessionRole.Client ||
                !ReferenceEquals(player, authority.LocalPlayer))
                return true;

            if (!TryBeginLocalOperationInvocation(
                    authority, new object(), out LocalOperationInvocation invocation))
                return true;
            try
            {
                bool Current() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    ReferenceEquals(player, authority.LocalPlayer) &&
                    ReferenceEquals(player?.data, authority.LocalPlayerData) &&
                    ReferenceEquals(authority.LocalPlayerData?.inventory,
                        authority.LocalPrimaryItems) &&
                    ReferenceEquals(authority.LocalPlayerData?.secondary_inventory,
                        authority.LocalSecondaryItems);
                if (!IsLocalOperationInvocationCurrent(invocation) || !Current())
                    return true;

                if (!TryCaptureCharacterItemPathGuarded(
                        authority.LocalPlayerData,
                        item,
                        Current,
                        out CharacterItemPath itemPath) ||
                    !Current())
                {
                    ReportPersonalItemPathFailure("personal-use capture");
                    return true;
                }

                CharacterItemPath useFromBagPath = null;
                if (useFromBag != null &&
                    (!TryCaptureCharacterItemPathGuarded(
                         authority.LocalPlayerData,
                         useFromBag,
                         Current,
                         out useFromBagPath) ||
                     !ContainsItemReferenceGuarded(
                         useFromBag, item, 0, Current) ||
                     !Current()))
                {
                    ReportPersonalItemPathFailure("personal-use bag capture");
                    return true;
                }

                // Even when the host has not negotiated personal-use authority,
                // vanilla must never consume a foreign cached Item or from-bag
                // tree. The optional path and containment check therefore occur
                // before capability-based vanilla fallthrough.
                if (item.IsEmpty())
                    return Current() ? false : true;
                if (!Current() || !IsLocalOperationInvocationCurrent(invocation))
                    return true;
                ItemDefinition definition = item.definition;
                if (!Current() || !IsLocalOperationInvocationCurrent(invocation))
                    return true;
                if (definition?.can_be_used != true)
                    return false;

                bool capability = PeerSupportsPersonalUseValidation(
                    new CSteamID(authority.Session.HostSteamId));
                if (!Current() || !IsLocalOperationInvocationCurrent(invocation) ||
                    !IsCharacterPathStillExact(
                        authority.LocalPlayerData, itemPath, item, Current) ||
                    (useFromBagPath != null &&
                     !IsCharacterPathStillExact(
                         authority.LocalPlayerData, useFromBagPath, useFromBag, Current)) ||
                    (useFromBag != null &&
                     !ContainsItemReferenceGuarded(useFromBag, item, 0, Current)))
                    return true;
                if (!capability)
                    return false;
                authority.Kind = LocalOperationAuthorityKind.PersonalUse;

                if (!InventoryOperationV3ReceiveFlow.TryRequirePersonalUseSchema(
                        InventoryOperationV3Codec.EnsureFieldCoverage(),
                        out bool suppressVanilla))
                {
                    if (InventoryOperationV3ReceiveFlow.ShouldReportSchemaRefusalOnce(
                            schemaAvailable: false,
                            ref personalInventorySchemaRefusalReported))
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Deferred personal item use because the v3 " +
                            "operation schema is unavailable");
                    return suppressVanilla;
                }
                InventoryOperationV3ReceiveFlow.ShouldReportSchemaRefusalOnce(
                    schemaAvailable: true,
                    ref personalInventorySchemaRefusalReported);
                if (!Current()) return true;

                if (!SteamIdCharacterResolver.TryCaptureActorContext(
                        authority.LocalHandle,
                        out CharacterActorContext actorContext,
                        out CharacterHandleFailure _ ) ||
                    !Current())
                    return true;

                if (pendingPersonalUse != null)
                    return true;
                if (nextPersonalUseOperationId == uint.MaxValue)
                {
                    if (!personalUseOperationIdExhaustionReported && Current())
                    {
                        personalUseOperationIdExhaustionReported = true;
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Personal item-use operation ID space is " +
                            "exhausted; further uses are fail-closed until session reset");
                    }
                    return true;
                }

                uint operationId = nextPersonalUseOperationId + 1U;
                if (!IsLocalOperationInvocationCurrent(invocation) ||
                    !Current() || pendingPersonalUse != null)
                    return true;
                var pending = new PendingPersonalUse
                {
                    OperationId = operationId,
                    HostSteamId = authority.Session.HostSteamId,
                    Actor = actorContext,
                    LocalAuthority = authority,
                    ItemId = item.id ?? string.Empty,
                    ItemPath = itemPath,
                    UseFromBagPath = useFromBagPath,
                    EffectBubblePosition = effectBubblePosition,
                    SentAt = Time.realtimeSinceStartup
                };
                nextPersonalUseOperationId = operationId;
                pendingPersonalUse = pending;
                MarkPersonalInventoryCheckpointDirty(
                    lease: null, localInvocation: invocation);
                if (!IsLocalOperationInvocationPassiveCurrent(invocation) ||
                    !ReferenceEquals(pendingPersonalUse, pending))
                    return true;

                TrySendPersonalInventoryCheckpoint(
                    lease: null, localInvocation: invocation);
                if (!IsLocalOperationInvocationPassiveCurrent(invocation) ||
                    !ReferenceEquals(pendingPersonalUse, pending))
                    return true;
                TrySendPendingPersonalUseRequest(
                    lease: null, localInvocation: invocation);
                return true;
            }
            catch (Exception ex)
            {
                if (IsLocalOperationInvocationPassiveCurrent(invocation))
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal item use remains deferred after " +
                        "local capture failed: " + ex.Message);
                return true;
            }
            finally
            {
                EndLocalOperationInvocation(invocation);
            }
        }

        private void RetryPersonalInventoryCheckpointIfNeeded()
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            LocalOperationAuthority authority = personalInventoryCheckpointAuthority;
            byte[] payload = personalInventoryCheckpointInFlightPayload;
            uint revision = personalInventoryCheckpointInFlightRevision;
            if (!isSyncEnabled || !isActiveAndEnabled ||
                online?.IsOnlineCoopEnabled != true || online.IsHost)
                return;

            if (revision == 0U)
            {
                float nowWithoutFlight = Time.realtimeSinceStartup;
                bool acquisitionRetryDue = false;
                foreach (LocalBagAcquisitionWitness witness in
                         localBagAcquisitionWitnesses.Values)
                    if (witness != null &&
                        witness.Reports < MaxUnconfirmedBagAcquisitionReports &&
                        nowWithoutFlight >= witness.NextReportAt)
                    {
                        acquisitionRetryDue = true;
                        break;
                    }
                if (acquisitionRetryDue)
                {
                    MarkPersonalInventoryCheckpointDirty();
                    TrySendPersonalInventoryCheckpoint();
                }
                return;
            }

            if (payload == null || authority == null ||
                authority.Session?.Role != ActorOperationSessionRole.Client)
                return;

            // Live 12-06: a joiner sent its first checkpoint while it was still
            // loading, the host refused it and its three quick resends before it
            // let the joiner in, and the joiner's personal item checks stayed
            // closed for the rest of the session. After the quick resends the
            // same checkpoint now goes again every PersonalCheckpointResendSeconds
            // until the host acknowledges it.
            float now = Time.realtimeSinceStartup;
            float waitSeconds = personalInventoryCheckpointRetryExhausted
                ? PersonalCheckpointResendSeconds
                : PersonalCheckpointAckTimeoutSeconds;
            if (now - personalInventoryCheckpointSentAt < waitSeconds)
                return;

            if (!IsLocalOperationAuthorityPassiveCurrent(authority))
                return;
            if (!TryBeginLocalOperationInvocation(
                    authority, payload, out LocalOperationInvocation invocation))
                return;

            try
            {
                bool TargetCurrent() =>
                    IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    ReferenceEquals(personalInventoryCheckpointAuthority, authority) &&
                    ReferenceEquals(personalInventoryCheckpointInFlightPayload, payload) &&
                    personalInventoryCheckpointInFlightRevision == revision;
                bool DispatchCurrent() =>
                    authority.Session?.Role == ActorOperationSessionRole.Client &&
                    IsLocalOperationAuthorityPassiveCurrent(authority) &&
                    ReferenceEquals(personalInventoryCheckpointAuthority, authority) &&
                    ReferenceEquals(personalInventoryCheckpointInFlightPayload, payload) &&
                    personalInventoryCheckpointInFlightRevision == revision;
                if (!IsLocalOperationInvocationCurrent(invocation) ||
                    !TargetCurrent())
                    return;

                if (!personalInventoryCheckpointRetryExhausted &&
                    personalInventoryCheckpointRetryCount >=
                    MaxPersonalCheckpointRetries)
                {
                    if (!TargetCurrent()) return;
                    personalInventoryCheckpointRetryExhausted = true;
                    personalInventoryCheckpointSentAt = now;
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Personal inventory checkpoint " +
                        $"revision={revision} remains unacknowledged after " +
                        $"{MaxPersonalCheckpointRetries} retries; automatic retries are " +
                        "exhausted and personal item validation remains fail-closed while " +
                        "this checkpoint is outstanding. A delayed matching ACK can still complete it; " +
                        $"the same checkpoint is sent again every {PersonalCheckpointResendSeconds:0} s until then.");
                    return;
                }

                bool queued = authority.Transport.TrySendInventorySyncToHostGuarded(
                    payload,
                    authority.Session,
                    TargetCurrent,
                    DispatchCurrent);
                if (!TargetCurrent()) return;
                if (queued)
                {
                    if (!personalInventoryCheckpointRetryExhausted)
                        personalInventoryCheckpointRetryCount++;
                    personalInventoryCheckpointSentAt = now;
                    if (TargetCurrent())
                        CoopMod.Logger.LogDebug(
                            "[InventorySync] Retried personal inventory checkpoint " +
                            $"revision={revision}, " +
                            $"attempt={personalInventoryCheckpointRetryCount}");
                }
                else
                {
                    // The guarded reliable API reports queue admission, not
                    // delivery. A refusal is known-unsent; keep the exact receipt
                    // and defer another active attempt until the normal timeout.
                    personalInventoryCheckpointSentAt = now;
                }
            }
            finally
            {
                EndLocalOperationInvocation(invocation);
            }
        }

        private void ExpirePersonalUseState()
        {
            PendingPersonalUse pending = pendingPersonalUse;
            LocalOperationAuthority authority = pending?.LocalAuthority;
            if (pending == null || authority == null ||
                authority.Session?.Role != ActorOperationSessionRole.Client ||
                !isSyncEnabled || !isActiveAndEnabled)
                return;
            float now = Time.realtimeSinceStartup;
            bool reportResponse = !pending.DecisionReceived &&
                !pending.ResponseTimeoutReported &&
                now - pending.SentAt >= PersonalUseTimeoutSeconds;
            bool reportReconciliation = pending.VanillaInvocationStarted &&
                !pending.ReconciliationTimeoutReported &&
                now - pending.VanillaInvocationStartedAt >= PersonalUseTimeoutSeconds;
            bool applyAccepted = pending.DecisionReceived && pending.Accepted &&
                !pending.VanillaInvocationStarted;
            if (!reportResponse && !reportReconciliation && !applyAccepted)
                return;
            if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                !ReferenceEquals(pendingPersonalUse, pending) ||
                !TryBeginLocalOperationInvocation(
                    authority, pending, out LocalOperationInvocation invocation))
                return;

            try
            {
                bool Current() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    ReferenceEquals(pendingPersonalUse, pending) &&
                    ReferenceEquals(pending.LocalAuthority, authority);
                if (!IsLocalOperationInvocationCurrent(invocation) || !Current())
                    return;

                if (reportResponse)
                {
                    pending.ResponseTimeoutReported = true;
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Personal item use {pending.OperationId} " +
                        "has not received a host decision; its exact identity is " +
                        "retained because the host may already have accepted it");
                    if (!Current()) return;
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                        "[System] Item use is still waiting for the host; it remains " +
                        "pending to prevent a duplicate charge.");
                    if (!Current()) return;
                }

                if (applyAccepted && Current())
                    TryApplyAcceptedPersonalUse(
                        pending, force: false, lease: null,
                        localInvocation: invocation);
                if (!Current()) return;

                if (reportReconciliation)
                {
                    pending.ReconciliationTimeoutReported = true;
                    string boundary = pending.VanillaCapabilityConsumed
                        ? "is still awaiting its exact post-use checkpoint ACK"
                        : "never consumed its exact vanilla capability";
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Personal item use {pending.OperationId} " +
                        boundary + "; the session-only operation remains fail-closed " +
                        "and will not be invoked again");
                }
            }
            finally
            {
                EndLocalOperationInvocation(invocation);
            }
        }

        internal bool TryBeginChestMove(
            ChestGUI gui,
            WorldGameObject chest,
            Item item,
            int count,
            bool toChest,
            bool afterCountGui,
            Item fromBag,
            MultiInventory playerInventory,
            MultiInventory chestInventory,
            out ChestMoveCapture capture)
        {
            capture = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool nestedItemMove = IsNestedChestMoveItem(item);
            bool onlineOperation = isSyncEnabled && isActiveAndEnabled &&
                !isApplyingRemote && online != null && online.IsOnlineCoopEnabled;
            if (!onlineOperation)
            {
                if (!nestedItemMove)
                    return true;

                LocalTypedNestedMoveAdmission admission =
                    TryCaptureLocalTypedNestedChestMoveProof(
                        chest, gui, playerInventory, chestInventory,
                        out LocalTypedNestedChestMoveProof proof);
                if (admission == LocalTypedNestedMoveAdmission.Vanilla)
                    return true;
                if (admission != LocalTypedNestedMoveAdmission.Admitted ||
                    !TryMoveNestedItemLocallyForTypedHost(
                        proof, gui, chest, item, count, toChest, fromBag,
                        playerInventory, chestInventory, afterCountGui))
                    return false;

                capture = new ChestMoveCapture
                {
                    OwnerSync = this,
                    Completed = true,
                    NestedItemMove = true,
                    Gui = gui,
                    Chest = chest,
                    SelectedItem = item
                };
                return false;
            }

            // A floor chest is never moved natively here: the take goes to the floor's holder, and the native move
            // stays off whether or not the take could be sent (decision 101, decision 108).
            string floorKey = DungeonFloorChestCopies.KeyOfChest(chest);
            if (floorKey != null)
            {
                if (nestedItemMove)
                    return false;
                TryBeginFloorChestTake(floorKey, gui, chest, item, count, toChest, fromBag,
                    playerInventory, chestInventory);
                return false;
            }

            // Ordinary online chest moves are addressed by the shared native
            // positive ID and its declared object type/tag. Reject before the
            // optimistic native move if the exact target cannot be pinned.
            if (chest == null || chest.unique_id <= 0L ||
                string.IsNullOrEmpty(chest.obj_id) ||
                !NativeWgoIdResolver.TryBindCurrentTarget(
                    chest, out NativeWgoIdResolver.Binding nativeChestBinding) ||
                !NativeWgoIdResolver.IsCurrentTarget(
                    nativeChestBinding, chest))
                return false;

            // Pin the native GUI and campaign targets before any Steam, WGO,
            // projection, Item serialization, or starter-claim callback.
            Item chestData = chest?.data;
            List<Item> chestPrimary = chestData?.inventory;
            List<Item> chestSecondary = chestData?.secondary_inventory;
            string chestObjId = chest?.obj_id ?? string.Empty;
            string chestCustomTag = chest?.custom_tag ?? string.Empty;
            long chestUniqueId = chest?.unique_id ?? 0L;
            MultiInventory exactPlayerGuiInventory = playerInventory;
            MultiInventory exactChestGuiInventory = chestInventory;
            List<Inventory> playerGuiList = exactPlayerGuiInventory?.all;
            List<Inventory> chestGuiList = exactChestGuiInventory?.all;
            Inventory[] playerGuiInventories = CopyInventoryList(playerGuiList);
            Inventory[] chestGuiInventories = CopyInventoryList(chestGuiList);
            Item[] playerGuiRoots = CopyInventoryRoots(playerGuiInventories);
            Item[] chestGuiRoots = CopyInventoryRoots(chestGuiInventories);
            List<Item>[] playerGuiPrimary = CopyPrimaryLists(playerGuiRoots);
            List<Item>[] playerGuiSecondary = CopySecondaryLists(playerGuiRoots);
            List<Item>[] chestGuiPrimary = CopyPrimaryLists(chestGuiRoots);
            List<Item>[] chestGuiSecondary = CopySecondaryLists(chestGuiRoots);
            InventoryPanelGUI sourcePanel = gui == null
                ? null
                : (toChest ? gui.player_panel : gui.chest_panel);
            Item selectedItem = sourcePanel?.selected_item;
            string selectedItemId = item?.id ?? string.Empty;

            if (!InventoryOperationV3Codec.EnsureFieldCoverage())
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Refused a chest move because the v3 " +
                    "operation schema is unavailable");
                return false;
            }

            if (!TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.ChestMove,
                    out LocalOperationAuthority authority))
                return false;

            // Phase A SAVECUT: the host decides about its own chest moves natively, with no frame to queue,
            // so it refuses them while the item hold is on or a held frame waits (see ChestMoveBlockedForHost).
            if (ChestMoveBlockedForHost(authority.Session?.Role == ActorOperationSessionRole.Host))
            {
                ReportChestMoveRefusedLocally(
                    authority,
                    ChestMovesPausedReason,
                    "Wait a moment");
                return false;
            }

            if (!TryCaptureChestResultTargetPin(
                    chest, accepted: false, resultHasEntry: false,
                    retainedNativeBinding: nativeChestBinding,
                    out ChestResultTargetPin chestTargetPin))
            {
                ReportChestMoveRefusedLocally(
                    authority,
                    "The chest move was refused because its exact native target " +
                    "could not be verified.",
                    "Can't move that now");
                return false;
            }

            // WP-8 (decision 28): a client binds its admitted campaign head when the move begins, as trade does. A bound
            // head that cannot be read refuses the move here, before anything moves. No typed campaign is admitted only
            // while none is bound at the later checks.
            CampaignOperationBinding admittedCampaign = null;
            if (authority.Session?.Role == ActorOperationSessionRole.Client)
            {
                CampaignOperationBindingStatus headStatus = CaptureChestCampaignHead(
                    authority.Session, out admittedCampaign);
                if (headStatus == CampaignOperationBindingStatus.Refused)
                {
                    ReportChestMoveRefusedLocally(
                        authority,
                        "The chest move was refused because the campaign head could not be verified.",
                        "Can't move that now");
                    return false;
                }
            }

            var candidate = new ChestMoveCapture
            {
                AdmittedCampaignBinding = admittedCampaign,
                OwnerSync = this,
                LocalAuthority = authority,
                CaptureResetIncarnation = chestMoveCaptureResetIncarnation,
                Gui = gui,
                Chest = chest,
                ChestTargetPin = chestTargetPin,
                ChestData = chestData,
                ChestPrimaryItems = chestPrimary,
                ChestSecondaryItems = chestSecondary,
                PlayerGuiInventory = exactPlayerGuiInventory,
                ChestGuiInventory = exactChestGuiInventory,
                PlayerGuiInventoryList = playerGuiList,
                ChestGuiInventoryList = chestGuiList,
                PlayerGuiInventories = playerGuiInventories,
                ChestGuiInventories = chestGuiInventories,
                PlayerGuiRoots = playerGuiRoots,
                ChestGuiRoots = chestGuiRoots,
                PlayerGuiPrimaryLists = playerGuiPrimary,
                PlayerGuiSecondaryLists = playerGuiSecondary,
                ChestGuiPrimaryLists = chestGuiPrimary,
                ChestGuiSecondaryLists = chestGuiSecondary,
                SourcePanel = sourcePanel,
                SelectedItem = selectedItem,
                FromBag = fromBag,
                ChestUniqueId = chestUniqueId,
                ChestObjId = chestObjId,
                ChestCustomTag = chestCustomTag,
                ItemId = selectedItemId,
                RequestedCount = count,
                RequestedToChest = toChest,
                AfterCountGui = afterCountGui,
                NestedItemMove = nestedItemMove
            };
            if (!TryBeginLocalOperationInvocation(
                    authority, candidate, out LocalOperationInvocation invocation))
                return false;
            candidate.LocalInvocation = invocation;
            bool keepInvocationForNativeCall = false;
            try
            {
                bool TargetCurrent() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    IsLocalHostChestRevisionAvailable(candidate) &&
                    IsChestMovePreNativeTargetCurrent(candidate, item, requireGui: true);

                if (chest == null || chestData == null || item == null || count <= 0 ||
                    !IsLocalOperationInvocationCurrent(invocation) || !TargetCurrent() ||
                    item.IsEmpty() || !TargetCurrent())
                    return false;

                // A nested selected Item can only be owned by one optimistic
                // chest move at a time. In particular, do not let a second
                // stock click move the same reference from another chest while
                // its first withdrawal is still awaiting a host verdict.
                if (HasPendingNestedChestMoveForItem(
                        item, authority, except: candidate))
                {
                    ReportChestMoveRefusedLocally(
                        authority,
                        "That item is still waiting for the host to confirm its last chest move.",
                        "Wait a moment");
                    return false;
                }

                bool syncable = ShouldSyncWgo(chest, TargetCurrent);
                if (!TargetCurrent() || !IsLocalOperationInvocationCurrent(invocation))
                    return false;
                if (!syncable)
                    return !nestedItemMove;

                // P1-02: only a registered native chest has the scoped nested
                // item-tree representation. Other containers, floor chests,
                // starter sources and personal targets keep the existing
                // fail-closed boundary.
                if (HasUnsupportedNestedSecondaryForCampaignWgo(
                        chest, TargetCurrent))
                {
                    if (!nestedItemMove &&
                        authority.Session?.Role != ActorOperationSessionRole.Client)
                        return true;
                    ReportChestMoveRefusedLocally(
                        authority,
                        "This container holds an item that cannot be synchronized, " +
                        "so items cannot be moved in or out of it right now.",
                        "Can't move that now");
                    return false;
                }

                chestRevisions.TryGetValue(chestUniqueId, out uint revision);
                candidate.ExpectedRevision = revision;
                bool needsRequestPayload = authority.Session.Role == ActorOperationSessionRole.Client;

                candidate.ChestPosition = ToOperationWireVector3(chest.transform.position);
                if (!TargetCurrent())
                    return false;
                candidate.ExpectedToken = needsRequestPayload
                    ? BuildChestRevisionToken(chest,
                        TargetCurrent)
                    : string.Empty;
                if (!TargetCurrent())
                    return false;

                // A request item is an operation input, never host-canonical
                // truth. Freeze and pure-validate its exact JSON for both local
                // roles before starter preparation or native movement; only a
                // client request later places those bytes on the wire.
                ItemOwnershipContext itemContext = toChest
                    ? ItemOwnershipContext.SteamIdCharacterState
                    : ItemOwnershipContext.CampaignWorldState;
                if (nestedItemMove)
                {
                    // A moved tree gets the dedicated campaign chest
                    // representation only after the selected item and both
                    // ends of the move are authenticated. Other Item lanes
                    // retain their strict JSON contracts.
                    if (!IsNativeCampaignChestItemTreeTarget(chest, TargetCurrent) ||
                        !TrySerializeNestedChestMoveItem(
                            item, TargetCurrent, out candidate.ItemJson) ||
                        !TargetCurrent() ||
                        !TryCreateNestedChestItemMovePlan(
                            toChest ? authority.LocalPlayerData : chestData,
                            toChest ? chestData : authority.LocalPlayerData,
                            item, fromBag, count, toChest, TargetCurrent,
                            out candidate.NestedMovePlan))
                        return false;
                    bool hasWithdrawalReceiptWitness = needsRequestPayload && toChest &&
                        TryCaptureNestedChestDepositWithdrawalReceiptWitness(
                            candidate, item, authority, TargetCurrent);
                    if (needsRequestPayload && toChest &&
                        !hasWithdrawalReceiptWitness &&
                        (personalInventoryCheckpointInFlightRevision != 0U ||
                         !IsNestedDepositCheckpointReady(authority)))
                    {
                        if (TryQueueNestedChestDepositUntilCheckpoint(
                                candidate, authority, invocation, TargetCurrent))
                        {
                            capture = new ChestMoveCapture
                            {
                                OwnerSync = this,
                                NestedItemMove = true,
                                NestedDepositDeferred = true,
                                SelectedItem = selectedItem,
                                LocalAuthority = authority
                            };
                            return false;
                        }
                        if (IsLocalOperationAuthorityPassiveCurrent(authority))
                            ReportChestMoveRefusedLocally(
                                authority,
                                "This nested deposit is waiting for a clean acknowledged personal inventory checkpoint. " +
                                "Try again when it is ready.",
                                "Wait a moment");
                        return false;
                    }
                    if (needsRequestPayload && toChest &&
                        !hasWithdrawalReceiptWitness &&
                        !TryCaptureNestedChestDepositCheckpointWitness(
                            candidate, item, authority, TargetCurrent))
                    {
                        if (TryQueueNestedChestDepositUntilCheckpoint(
                                candidate, authority, invocation, TargetCurrent))
                        {
                            capture = new ChestMoveCapture
                            {
                                OwnerSync = this,
                                NestedItemMove = true,
                                NestedDepositDeferred = true,
                                SelectedItem = selectedItem,
                                LocalAuthority = authority
                            };
                            return false;
                        }
                        return false;
                    }
                }
                else
                {
                    candidate.ItemJson = SerializeItem(item, itemContext, TargetCurrent);
                    if (!TargetCurrent() ||
                        !BoundedItemJson.TryValidate(
                            candidate.ItemJson, itemContext, out string _))
                        return false;
                    if (needsRequestPayload &&
                        !BoundedItemJson.TryValidate(
                            candidate.ItemJson,
                            ItemOwnershipContext.CampaignWorldState,
                            out string _))
                        return false;
                }

                bool starterClaim = QuestSideEffectSync.IsUnclaimedPersonalRewardSource(chest);
                if (!TargetCurrent())
                    return false;
                if (nestedItemMove && starterClaim)
                    return false;
                if (starterClaim && toChest)
                    return false;

                if (!starterClaim && !TryPrepareStarterContainer(
                        chest, candidate, item, TargetCurrent))
                    return false;
                if (!TargetCurrent()) return false;

                int beforeCount = chestData.GetTotalCount(selectedItemId, true);
                if (!TargetCurrent() || !IsLocalOperationInvocationCurrent(invocation))
                    return false;
                candidate.BeforeCount = beforeCount;

                if (starterClaim)
                {
                    // Each player takes the starter set for their own character
                    // in their own game (user decision 12-06): the claim leaves
                    // the trunk as it is, so nothing is sent to the host and no
                    // native withdrawal runs. The host's claims still use the
                    // canonical positive-UID revision lane; a member's trunk
                    // copy has no lane of its own.
                    bool hostClaim = !needsRequestPayload;
                    if (!IsLocalOperationInvocationCurrent(invocation) ||
                        !TargetCurrent() ||
                        hostClaim && !IsLocalStarterClaimRevisionCurrent(candidate))
                        return false;
                    bool ClaimContinuationCurrent() =>
                        IsLocalOperationInvocationPassiveCurrent(invocation) &&
                        IsChestMovePreNativeTargetCurrent(
                            candidate,
                            item,
                            requireGui: true,
                            requireSelectedOwnership: false) &&
                        (!hostClaim || IsLocalStarterClaimRevisionCurrent(candidate));
                    bool claimed = QuestSideEffectSync.TryClaimPersonalRewardSource(
                        chest,
                        item,
                        count,
                        out string reason,
                        out bool mutationStarted,
                        TargetCurrent,
                        operationLease: null,
                        localInvocation: invocation,
                        isCurrentAfterMutation: ClaimContinuationCurrent);
                    if (IsLocalOperationInvocationPassiveCurrent(invocation))
                    {
                        if (claimed)
                        {
                            // The trunk did not change, so redraw it here: the
                            // items this player took all of show grayed.
                            QueueOpenChestRedraw(chestUniqueId);
                        }
                        else if (!string.IsNullOrEmpty(reason))
                        {
                            CoopMod.Logger.LogWarning(
                                "[InventorySync] Starter collection was not accepted: " + reason);
                            bool tookAll = reason.StartsWith(
                                "this player already took", StringComparison.Ordinal);
                            if (tookAll || reason.StartsWith("only ", StringComparison.Ordinal))
                                ReportChestMoveRefusedLocally(
                                    authority,
                                    tookAll
                                        ? "You already took your share of that from this trunk."
                                        : "You can't take that many from this trunk: " + reason + ".",
                                    tookAll ? "Already took mine" : "Not that many");
                        }
                    }
                    else if (mutationStarted)
                    {
                        // The product helper stopped after its last passive
                        // fence; do not adopt or publish successor state.
                    }
                    return false;
                }

                if (!needsRequestPayload)
                {
                    if (!IsLocalOperationInvocationCurrent(invocation) || !TargetCurrent())
                        return false;
                    candidate.PlayerData = authority.LocalPlayerData;
                    candidate.PlayerPrimaryItems = authority.LocalPrimaryItems;
                    candidate.PlayerSecondaryItems = authority.LocalSecondaryItems;
                    candidate.PlayerSave = authority.Save;
                    candidate.PlayerEquippedArray = authority.EquippedItems;
                    candidate.PlayerItemsBefore = CapturePersonalItemStateGuarded(
                        authority.LocalPlayerData,
                        () => IsLocalOperationInvocationPassiveCurrent(invocation));
                    candidate.PlayerEquippedItemsBefore = CloneEquippedItems(
                        authority.EquippedItems,
                        () => IsLocalOperationInvocationPassiveCurrent(invocation));
                    if (!IsLocalOperationInvocationCurrent(invocation) ||
                        candidate.PlayerItemsBefore == null ||
                        candidate.PlayerEquippedItemsBefore == null)
                        return false;
                    keepInvocationForNativeCall = StartNativeChestMove(candidate);
                    if (keepInvocationForNativeCall)
                    {
                        if (candidate.NestedItemMove)
                        {
                            if (!TryApplyNestedChestItemMovePlan(
                                    candidate.NestedMovePlan, TargetCurrent))
                            {
                                AbortNestedChestMoveBeforeMutation(candidate);
                                keepInvocationForNativeCall = false;
                                return false;
                            }
                            candidate.NestedPersonalDeltaApplied = true;
                            FinishAppliedNestedChestMoveUi(
                                candidate, invocation, gui, item, toChest,
                                afterCountGui);
                            capture = candidate;
                            return false;
                        }
                        capture = candidate;
                        return true;
                    }
                    return false;
                }

                // An earlier move on this chest that still awaits the host's
                // verdict holds this one back, because a second request would
                // carry the same revision and token and be refused as stale. No
                // other chest is held back, and nothing holds a move back
                // forever (see TryFindChestMoveHoldingBack). A refusal is never
                // silent.
                if (TryFindChestMoveHoldingBack(
                        authority.Session, chestUniqueId,
                        out ChestMoveCapture holdingBack))
                {
                    CoopMod.Logger.LogInfo(
                        $"[InventorySync] Held back a move on chest {chestUniqueId}: " +
                        $"operation {holdingBack.OperationId} still awaits the host's verdict");
                    ReportChestMoveRefusedLocally(
                        authority,
                        "Your last move in this chest is still waiting for the host. " +
                        "Try again in a moment.",
                        "Wait a moment");
                    return false;
                }
                if (nextChestOperationId == uint.MaxValue)
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Chest operation ID space is exhausted; " +
                        "further client chest moves are fail-closed until session reset");
                    ReportChestMoveRefusedLocally(
                        authority,
                        "Chest moves are paused for the rest of this session. " +
                        "Rejoin the session to continue.",
                        "Can't move that now");
                    return false;
                }
                uint operationId = nextChestOperationId + 1U;
                candidate.OperationId = operationId;
                candidate.Actor = authority.LocalContinuation;
                candidate.PlayerData = authority.LocalPlayerData;
                candidate.PlayerPrimaryItems = authority.LocalPrimaryItems;
                candidate.PlayerSecondaryItems = authority.LocalSecondaryItems;
                candidate.PlayerSave = authority.Save;
                candidate.PlayerEquippedArray = authority.EquippedItems;
                candidate.PlayerItemsBefore = CapturePersonalItemStateGuarded(
                    authority.LocalPlayerData,
                    () => IsLocalOperationInvocationPassiveCurrent(invocation));
                candidate.PlayerEquippedItemsBefore = CloneEquippedItems(
                    authority.EquippedItems,
                    () => IsLocalOperationInvocationPassiveCurrent(invocation));
                if (!IsLocalOperationInvocationCurrent(invocation) ||
                    candidate.PlayerItemsBefore == null ||
                    candidate.PlayerEquippedItemsBefore == null ||
                    !TargetCurrent())
                    return false;

                // Preview exact immutable strings and the anticipated operation
                // scalars before starter preparation or native movement.
                if (!TryEncodeChestMoveRequest(
                        candidate, operationId, count, toChest, out byte[] preview))
                    return false;
                if (!IsLocalOperationInvocationCurrent(invocation) || preview == null ||
                    !TargetCurrent() ||
                    HasPendingNestedChestMoveForItem(
                        item, authority, except: candidate))
                    return false;

                if (!IsLocalOperationInvocationCurrent(invocation) || !TargetCurrent())
                    return false;
                nextChestOperationId = operationId;
                candidate.VerdictWaitStartedAt = Time.realtimeSinceStartup;
                pendingChestMoves[operationId] = candidate;
                keepInvocationForNativeCall = StartNativeChestMove(candidate);
                if (!keepInvocationForNativeCall && IsPendingChestMoveExact(candidate))
                    pendingChestMoves.Remove(operationId);
                if (keepInvocationForNativeCall)
                {
                    if (candidate.NestedItemMove)
                    {
                        if (!TryApplyNestedChestItemMovePlan(
                                candidate.NestedMovePlan, TargetCurrent))
                        {
                            AbortNestedChestMoveBeforeMutation(candidate);
                            keepInvocationForNativeCall = false;
                            return false;
                        }
                        candidate.NestedPersonalDeltaApplied = true;
                        FinishAppliedNestedChestMoveUi(
                            candidate, invocation, gui, item, toChest,
                            afterCountGui);
                        capture = candidate;
                        return false;
                    }
                    capture = candidate;
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                LocalOperationInvocation active = candidate.LocalInvocation;
                if (candidate.NestedPersonalDeltaApplied)
                {
                    capture = candidate;
                    CompleteChestMove(candidate, nativeFailure: true);
                    if (IsLocalOperationAuthorityPassiveCurrent(authority))
                        CoopMod.Logger.LogWarning(
                            "[InventorySync] Nested chest move was retained " +
                            "after a callback failed: " + ex.Message);
                    return false;
                }
                if (active != null &&
                    IsLocalOperationInvocationPassiveCurrent(active) &&
                    IsPendingChestMoveExact(candidate))
                    pendingChestMoves.Remove(candidate.OperationId);
                if (active != null)
                    EndLocalOperationInvocation(active);
                if (IsLocalOperationAuthorityPassiveCurrent(authority))
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Could not prepare the local chest operation: " +
                        ex.Message);
                capture = null;
                return false;
            }
            finally
            {
                if (!keepInvocationForNativeCall)
                    EndLocalOperationInvocation(invocation);
            }
        }

        private void FinishAppliedNestedChestMoveUi(
            ChestMoveCapture capture,
            LocalOperationInvocation invocation,
            ChestGUI gui,
            Item item,
            bool toChest,
            bool afterCountGui)
        {
            Exception uiFailure = null;
            bool Current() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                IsChestMovePostNativeTargetCurrent(capture);
            try
            {
                RefreshNestedChestMoveUi(
                    gui, item, toChest, afterCountGui, Current);
            }
            catch (Exception ex)
            {
                // Rendering is downstream of the already-applied transfer. A
                // UI exception may not erase its pending custody receipt.
                uiFailure = ex;
            }

            if (uiFailure != null &&
                IsLocalOperationAuthorityPassiveCurrent(capture?.LocalAuthority))
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Nested chest item moved, but its UI refresh " +
                    "failed: " + uiFailure.Message);

            if (Current())
            {
                CompleteChestMove(capture);
                return;
            }

            // A callback may have retired the invocation or changed a pinned
            // root after the move was applied. Use the ordinary completion
            // quarantine path so depth, pending custody, and invocation
            // cleanup stay in one place. In particular, do not capture a new
            // rollback image after a callback has already changed the actor.
            CompleteChestMove(capture, nativeFailure: true);
        }

        private bool TryCaptureNestedChestDepositCheckpointWitness(
            ChestMoveCapture capture,
            Item selectedItem,
            LocalOperationAuthority authority,
            Func<bool> isCurrent)
        {
            if (TryCaptureNestedChestDepositWithdrawalReceiptWitness(
                    capture, selectedItem, authority, isCurrent))
                return true;

            if (capture == null || selectedItem == null || authority?.Session == null ||
                authority.Session.Role != ActorOperationSessionRole.Client ||
                authority.LocalContinuation == null ||
                personalInventoryCheckpointInFlightRevision != 0U ||
                personalInventoryActor == null ||
                !SameCharacterContinuation(
                    personalInventoryActor, authority.LocalContinuation) ||
                lastAcknowledgedPersonalInventoryRevision == 0U ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            uint revision = lastAcknowledgedPersonalInventoryRevision;
            byte[] acknowledgedPayload = personalInventoryLastAcknowledgedPayload;
            if (acknowledgedPayload == null)
                return false;
            if (!TryCaptureCharacterItemPathGuarded(
                    authority.LocalPlayerData, selectedItem, isCurrent,
                    out CharacterItemPath path) ||
                !IsCharacterPathStillExact(
                    authority.LocalPlayerData, path, selectedItem, isCurrent) ||
                path?.Segments == null || path.Segments.Length < 1 ||
                path.Segments.Length > MaxPersonalItemPathDepth)
                return false;

            if (!TryGetCurrentNestedCheckpointOccurrence(
                    acknowledgedPayload, revision, authority.Session,
                    authority.LocalContinuation, authority.LocalPlayerData,
                    path, selectedItem, isCurrent,
                    out NestedPersonalCheckpointReferenceSnapshot referenceSnapshot,
                    out NestedPersonalCheckpointOccurrence occurrence) ||
                referenceSnapshot == null || occurrence == null ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            CharacterItemPathSegment root = path.Segments[0];
            List<Item> currentRootList = root.Secondary
                ? authority.LocalPlayerData?.secondary_inventory
                : authority.LocalPlayerData?.inventory;
            if (currentRootList == null || root.Index < 0 ||
                root.Index >= currentRootList.Count)
                return false;
            Item currentPathRoot = currentRootList[root.Index];
            Item[] acknowledgedRoots = root.Secondary
                ? personalInventoryLastAcknowledgedSecondaryRoots
                : personalInventoryLastAcknowledgedPrimaryRoots;
            if (currentPathRoot == null || acknowledgedRoots == null ||
                !ReferenceEquals(
                    personalInventoryLastAcknowledgedSession, authority.Session) ||
                !SameCharacterContinuation(
                    personalInventoryLastAcknowledgedActor,
                    authority.LocalContinuation) ||
                personalInventoryLastAcknowledgedRootsRevision != revision ||
                !TryFindUniqueReferenceIndex(
                    acknowledgedRoots, currentPathRoot,
                    out ushort acknowledgedRootIndex) ||
                acknowledgedRootIndex != occurrence.RootIndex ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    referenceSnapshot.PrimaryRoots,
                    personalInventoryLastAcknowledgedPrimaryRoots) ||
                !IsPersonalCheckpointRootReferenceListCurrent(
                    referenceSnapshot.SecondaryRoots,
                    personalInventoryLastAcknowledgedSecondaryRoots) ||
                referenceSnapshot.Revision != revision ||
                !ReferenceEquals(referenceSnapshot.Session, authority.Session) ||
                !SameCharacterContinuation(
                    referenceSnapshot.Actor, authority.LocalContinuation))
                return false;
            if (currentPathRoot == null ||
                !TrySerializeNestedChestMoveItem(
                    currentPathRoot, isCurrent, out string currentRootJson) ||
                !TryReadAcknowledgedPersonalPathRootAtIndex(
                    acknowledgedPayload, revision, root.Secondary,
                    occurrence.RootIndex, isCurrent, out Item acknowledgedPathRoot) ||
                acknowledgedPathRoot == null ||
                !TrySerializeNestedChestMoveItem(
                    acknowledgedPathRoot, isCurrent,
                    out string acknowledgedRootJson) ||
                !string.Equals(
                    currentRootJson, acknowledgedRootJson,
                    StringComparison.Ordinal))
                return false;
            if (
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(
                    root.Secondary
                        ? authority.LocalPlayerData?.secondary_inventory
                        : authority.LocalPlayerData?.inventory,
                    currentRootList))
                return false;
            if (occurrence.RootIndex >
                    InventoryOperationV3Codec.MaxNestedChestDepositPathIndex)
                return false;
            int edgeCount = path.Segments.Length - 1;
            var listKinds = new byte[edgeCount];
            var indices = new ushort[edgeCount];
            for (int i = 0; i < edgeCount; i++)
            {
                CharacterItemPathSegment edge = path.Segments[i + 1];
                if (edge.Index < 0 || edge.Index >
                        InventoryOperationV3Codec.MaxNestedChestDepositPathIndex)
                    return false;
                listKinds[i] = edge.Secondary ? (byte)1 : (byte)0;
                indices[i] = (ushort)edge.Index;
            }
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !SameCharacterContinuation(
                    personalInventoryActor, authority.LocalContinuation) ||
                lastAcknowledgedPersonalInventoryRevision != revision ||
                !IsNestedPersonalOccurrenceReferenceCurrent(
                    referenceSnapshot, occurrence))
                return false;

            capture.NestedPersonalSourceKind =
                InventoryOperationV3Codec.NestedChestDepositCheckpointSource;
            capture.NestedPersonalCheckpointRevision = revision;
            capture.NestedPersonalWithdrawalReceiptOperationId = 0U;
            capture.NestedPersonalRootSecondary = root.Secondary;
            capture.NestedPersonalRootIndex = occurrence.RootIndex;
            capture.NestedPersonalPathListKinds = listKinds;
            capture.NestedPersonalPathIndices = indices;
            return true;
        }

        private bool TryCaptureNestedChestDepositWithdrawalReceiptWitness(
            ChestMoveCapture capture,
            Item selectedItem,
            LocalOperationAuthority authority,
            Func<bool> isCurrent)
        {
            if (capture == null || selectedItem == null ||
                authority?.Session?.Role != ActorOperationSessionRole.Client ||
                authority.LocalContinuation == null ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            // Receipt serialization can reenter a checkpoint ACK, which retires
            // the acknowledged receipts. Iterate a detached bounded view and
            // recheck the live key/value before binding it to the request.
            var receiptCandidates =
                new List<KeyValuePair<uint, LocalNestedWithdrawalReceipt>>(
                    localNestedWithdrawalReceipts);
            for (int receiptIndex = 0;
                 receiptIndex < receiptCandidates.Count; receiptIndex++)
            {
                KeyValuePair<uint, LocalNestedWithdrawalReceipt> entry =
                    receiptCandidates[receiptIndex];
                LocalNestedWithdrawalReceipt receipt = entry.Value;
                if (receipt == null || receipt.OperationId == 0U ||
                    entry.Key != receipt.OperationId || receipt.Root == null ||
                    !ReferenceEquals(receipt.Session, authority.Session) ||
                    !SameCharacterContinuation(
                        receipt.Actor, authority.LocalContinuation) ||
                    !ContainsItemReferenceGuarded(
                        authority.LocalPlayerData, receipt.Root, 0, isCurrent) ||
                    !TryGetCurrentNestedWithdrawalReceiptOccurrence(
                        receipt, authority.Session, authority.LocalContinuation,
                        selectedItem, isCurrent,
                        out NestedPersonalCheckpointReferenceSnapshot receiptSnapshot,
                        out NestedPersonalCheckpointOccurrence receiptOccurrence) ||
                    receiptOccurrence.Items.Length > 1 &&
                    !ReferenceEquals(
                        capture.FromBag,
                        receiptOccurrence.Items[receiptOccurrence.Items.Length - 2]) ||
                    receiptOccurrence.Items.Length == 1 && capture.FromBag != null ||
                    !TrySerializeNestedChestMoveItem(
                        receipt.Root, isCurrent, out string currentRootJson) ||
                    !string.Equals(
                        currentRootJson, receipt.RootJson, StringComparison.Ordinal) ||
                    !TrySerializeNestedChestMoveItem(
                        selectedItem, isCurrent, out string selectedJson) ||
                    !string.Equals(
                        selectedJson, capture.ItemJson, StringComparison.Ordinal) ||
                    !IsCurrentOrUnscoped(isCurrent) ||
                    !IsNestedPersonalOccurrenceReferenceCurrent(
                        receiptSnapshot, receiptOccurrence) ||
                    !localNestedWithdrawalReceipts.TryGetValue(
                        entry.Key, out LocalNestedWithdrawalReceipt currentReceipt) ||
                    !ReferenceEquals(currentReceipt, receipt))
                    continue;

                byte[] listKinds = receiptOccurrence.PathListKinds;
                ushort[] indices = receiptOccurrence.PathIndices;
                if (listKinds == null || indices == null ||
                    indices.Length > InventoryOperationV3Codec.MaxNestedChestDepositPathDepth ||
                    !IsCurrentOrUnscoped(isCurrent) ||
                    !IsNestedPersonalOccurrenceReferenceCurrent(
                        receiptSnapshot, receiptOccurrence))
                    continue;

                capture.NestedPersonalSourceKind =
                    InventoryOperationV3Codec.NestedChestDepositWithdrawalReceiptSource;
                capture.NestedPersonalCheckpointRevision = 0U;
                capture.NestedPersonalWithdrawalReceiptOperationId = receipt.OperationId;
                capture.NestedPersonalRootSecondary = false;
                capture.NestedPersonalRootIndex = 0;
                capture.NestedPersonalPathListKinds = listKinds;
                capture.NestedPersonalPathIndices = indices;
                return true;
            }
            return false;
        }

        private bool IsNestedDepositCheckpointReady(
            LocalOperationAuthority authority)
        {
            return authority?.Session?.Role == ActorOperationSessionRole.Client &&
                authority.LocalContinuation != null &&
                personalInventoryActor != null &&
                SameCharacterContinuation(
                    personalInventoryActor, authority.LocalContinuation) &&
                lastAcknowledgedPersonalInventoryRevision != 0U &&
                personalInventoryLastAcknowledgedPayload != null;
        }

        private static bool TryFindUniqueReferenceIndex(
            Item[] roots,
            Item target,
            out ushort index)
        {
            index = 0;
            if (roots == null || target == null)
                return false;
            int found = -1;
            for (int i = 0; i < roots.Length; i++)
            {
                if (!ReferenceEquals(roots[i], target))
                    continue;
                if (found >= 0 || i >
                        InventoryOperationV3Codec.MaxNestedChestDepositPathIndex)
                    return false;
                found = i;
            }
            if (found < 0)
                return false;
            index = (ushort)found;
            return true;
        }

        private static bool TryReadAcknowledgedPersonalPathRootAtIndex(
            byte[] payload,
            uint expectedRevision,
            bool secondary,
            ushort rootIndex,
            Func<bool> isCurrent,
            out Item pathRoot)
        {
            pathRoot = null;
            if (payload == null || expectedRevision == 0U ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !InventoryOperationV3Codec.TryDecode(
                    payload, out byte subtype, out object record) ||
                subtype != InventoryOperationV3Codec.PersonalInventoryCheckpointSubtype ||
                !(record is InventoryOperationV3Codec.PersonalInventoryCheckpoint checkpoint) ||
                checkpoint.Revision != expectedRevision)
                return false;

            List<string> candidateJsons;
            if (secondary)
            {
                candidateJsons = checkpoint.SecondaryItemJsons;
                if (candidateJsons == null ||
                    candidateJsons.Count > MaxPersonalSecondaryItems)
                    return false;
            }
            else
            {
                if (!TryReadPersonalInventoryTreeEnvelope(
                        checkpoint.InventoryJson, out int _,
                        out List<string> primaryJsons, out string _))
                    return false;
                if (primaryJsons == null ||
                    primaryJsons.Count > MaxPersonalPrimaryItems)
                    return false;
                candidateJsons = primaryJsons;
            }

            if (rootIndex >= candidateJsons.Count ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            string candidateItemJson = candidateJsons[rootIndex] ?? string.Empty;
            if (!IsProfileItemTreeDocument(candidateItemJson))
                return false;
            int nodes = 0;
            int tokens = 0;
            int bytes = 0;
            if (!TryDeserializePersonalCheckpointItemGuarded(
                    candidateItemJson,
                    emptyCreatesDefaultItem: secondary,
                    ref nodes, ref tokens, ref bytes, isCurrent,
                    out Item item, out string _) || item == null ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            pathRoot = item;
            return true;
        }

        private bool TryQueueNestedChestDepositUntilCheckpoint(
            ChestMoveCapture capture,
            LocalOperationAuthority authority,
            LocalOperationInvocation invocation,
            Func<bool> isCurrent)
        {
            if (capture == null || invocation == null ||
                authority?.Session?.Role != ActorOperationSessionRole.Client ||
                capture.SelectedItem == null ||
                deferredNestedChestDepositIntent != null ||
                !TryCaptureCharacterItemPathGuarded(
                    authority.LocalPlayerData, capture.SelectedItem, isCurrent,
                    out CharacterItemPath path) ||
                !IsCharacterPathStillExact(
                    authority.LocalPlayerData, path, capture.SelectedItem, isCurrent) ||
                capture.SourcePanel == null ||
                !ReferenceEquals(capture.SourcePanel.selected_item, capture.SelectedItem) ||
                !IsChestCampaignHeadStillAdmitted(
                    capture.AdmittedCampaignBinding, authority.Session) ||
                !IsLocalOperationInvocationCurrent(invocation) || !isCurrent())
                return false;

            bool capability = PeerSupportsPersonalUseValidation(
                new CSteamID(authority.Session.HostSteamId));
            if (!IsLocalOperationInvocationCurrent(invocation) ||
                !isCurrent() || !capability)
                return false;

            var deferred = new DeferredNestedChestDepositIntent
            {
                Capture = capture,
                ItemPath = path,
                Authority = authority,
                ResetIncarnation = chestMoveCaptureResetIncarnation
            };
            deferredNestedChestDepositIntent = deferred;
            bool inFlightCheckpointAlreadyCoversClick = false;
            uint inFlightRevision = personalInventoryCheckpointInFlightRevision;
            byte[] inFlightPayload = personalInventoryCheckpointInFlightPayload;
            if (inFlightRevision != 0U && inFlightPayload != null &&
                TryGetCurrentNestedCheckpointOccurrence(
                    inFlightPayload, inFlightRevision, authority.Session,
                    authority.LocalContinuation, authority.LocalPlayerData,
                    path, capture.SelectedItem, isCurrent,
                    out NestedPersonalCheckpointReferenceSnapshot _,
                    out NestedPersonalCheckpointOccurrence _))
                inFlightCheckpointAlreadyCoversClick = true;
            if (!inFlightCheckpointAlreadyCoversClick)
                MarkPersonalInventoryCheckpointDirty(
                    localInvocation: invocation,
                    isCurrent: () => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                        ReferenceEquals(deferredNestedChestDepositIntent, deferred));
            if (!IsLocalOperationInvocationPassiveCurrent(invocation) ||
                !ReferenceEquals(deferredNestedChestDepositIntent, deferred) ||
                !ReferenceEquals(deferred.ResetIncarnation,
                    chestMoveCaptureResetIncarnation))
                return false;

            TrySendPersonalInventoryCheckpoint(
                localInvocation: invocation);
            return ReferenceEquals(deferredNestedChestDepositIntent, deferred) &&
                ReferenceEquals(deferred.ResetIncarnation,
                    chestMoveCaptureResetIncarnation) &&
                IsLocalOperationAuthorityPassiveCurrent(authority);
        }

        partial void TryResumeDeferredNestedChestDepositFromUpdate()
        {
            DeferredNestedChestDepositIntent deferred =
                deferredNestedChestDepositIntent;
            if (deferred == null ||
                !ReferenceEquals(deferred.ResetIncarnation,
                    chestMoveCaptureResetIncarnation) ||
                personalInventoryCheckpointDirty ||
                personalInventoryCheckpointInFlightRevision != 0U ||
                lastAcknowledgedPersonalInventoryRevision == 0U)
                return;

            ChestMoveCapture capture = deferred.Capture;
            LocalOperationAuthority oldAuthority = deferred.Authority;
            if (capture == null || oldAuthority?.Session == null ||
                oldAuthority.Session.Role != ActorOperationSessionRole.Client ||
                !IsLocalOperationAuthorityPassiveCurrent(oldAuthority) ||
                !IsChestCampaignHeadStillAdmitted(
                    capture.AdmittedCampaignBinding, oldAuthority.Session))
                goto Retire;

            if (!TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.ChestMove,
                    out LocalOperationAuthority currentAuthority) ||
                !ReferenceEquals(currentAuthority.Session, oldAuthority.Session) ||
                !SameCharacterContinuation(
                    currentAuthority.LocalContinuation, oldAuthority.LocalContinuation) ||
                !IsLocalOperationAuthorityPassiveCurrent(currentAuthority) ||
                !ReferenceEquals(currentAuthority.LocalPlayerData,
                    oldAuthority.LocalPlayerData))
                goto Retire;

            if (!IsCharacterPathStillExact(
                    oldAuthority.LocalPlayerData, deferred.ItemPath,
                    capture.SelectedItem, () =>
                        IsLocalOperationAuthorityPassiveCurrent(currentAuthority)))
            {
                bool originalUiStillCurrent =
                    IsLocalOperationAuthorityPassiveCurrent(currentAuthority) &&
                    IsChestMovePreNativeTargetCurrent(
                        capture, capture.SelectedItem,
                        requireGui: true, requireSelectedOwnership: false);
                if (ReferenceEquals(deferredNestedChestDepositIntent, deferred))
                    deferredNestedChestDepositIntent = null;
                if (originalUiStillCurrent)
                    ReportChestMoveRefusedLocally(
                        currentAuthority,
                        "That bag changed while the move was waiting. Try again.",
                        "Try again");
                return;
            }

            if (!ReferenceEquals(capture.SourcePanel?.selected_item,
                    capture.SelectedItem) ||
                !IsChestMovePreNativeTargetCurrent(
                    capture, capture.SelectedItem,
                    requireGui: true, requireSelectedOwnership: false) ||
                !ReferenceEquals(capture.Chest?.data, capture.ChestData) ||
                !ReferenceEquals(capture.ChestData?.inventory,
                    capture.ChestPrimaryItems) ||
                !ReferenceEquals(capture.ChestData?.secondary_inventory,
                    capture.ChestSecondaryItems))
                goto Retire;

            deferredNestedChestDepositIntent = null;
            bool vanillaAllowed = TryBeginChestMove(
                capture.Gui,
                capture.Chest,
                capture.SelectedItem,
                capture.RequestedCount,
                toChest: true,
                capture.AfterCountGui,
                capture.FromBag,
                capture.PlayerGuiInventory,
                capture.ChestGuiInventory,
                out ChestMoveCapture resumedCapture);
            if (resumedCapture == null || !resumedCapture.NestedPersonalDeltaApplied)
                CoopMod.Logger.LogWarning(
                    "[InventorySync] A queued nested deposit was not applied after its acknowledged checkpoint (vanilla=" +
                    vanillaAllowed + ", capture=" + (resumedCapture != null) + ").");
            return;

        Retire:
            if (ReferenceEquals(deferredNestedChestDepositIntent, deferred))
            {
                deferredNestedChestDepositIntent = null;
                CoopMod.Logger.LogInfo(
                    "[InventorySync] Retired a queued nested chest deposit because its exact actor, item path, chest, or campaign head changed before checkpoint acknowledgement.");
            }
        }

        partial void ResetDeferredNestedChestDepositIntent()
        {
            deferredNestedChestDepositIntent = null;
        }

        private bool TryPrepareStarterContainer(
            WorldGameObject chest,
            ChestMoveCapture capture,
            Item item,
            Func<bool> isCurrent)
        {
            if (!QuestSideEffectSync.TryPreparePersonalRewardContainerForMove(
                    chest, out string preparationReason))
                return false;
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsChestMovePreNativeTargetCurrent(capture, item, requireGui: true))
            {
                capture.RequestQuarantined = true;
                return false;
            }
            if (!string.IsNullOrEmpty(preparationReason))
                return false;
            return true;
        }

        private bool StartNativeChestMove(ChestMoveCapture capture)
        {
            if (capture == null || capture.LocalInvocation == null ||
                !IsLocalOperationInvocationPassiveCurrent(capture.LocalInvocation) ||
                !IsLocalHostChestRevisionAvailable(capture) ||
                !IsChestMovePreNativeTargetCurrent(
                    capture, capture.SelectedItem, requireGui: true))
                return false;

            capture.CaptureResetIncarnation = chestMoveCaptureResetIncarnation;
            if (capture.LocalAuthority.Session.Role == ActorOperationSessionRole.Client &&
                !IsPendingChestMoveExactOrUnregistered(capture))
                return false;
            // WP-8 (decision 28): the head is read again before any native movement. A changed or unreadable head
            // refuses here, with nothing moved and no request. This read is the last callback-capable step before it.
            if (!IsChestCampaignHeadStillAdmitted(capture))
            {
                ReportChestMoveRefusedLocally(
                    capture.LocalAuthority,
                    "The chest move was refused because the campaign changed before it began.",
                    "Can't move that now");
                return false;
            }
            // The campaign-head read above can run callbacks. Recheck the
            // exact Item/session hold immediately before entering native code.
            if (HasPendingNestedChestMoveForItem(
                    capture.SelectedItem, capture.LocalAuthority, capture))
                return false;
            chestMoveCaptureDepth++;
            capture.OwnerSync = this;
            capture.NativeCallStarted = true;
            return true;
        }

        private void AbortNestedChestMoveBeforeMutation(ChestMoveCapture capture)
        {
            if (capture == null || capture.Completed ||
                !ReferenceEquals(capture.OwnerSync, this))
                return;
            capture.Completed = true;
            capture.NativeCallStarted = false;
            if (ReferenceEquals(capture.CaptureResetIncarnation,
                    chestMoveCaptureResetIncarnation))
                chestMoveCaptureDepth = Math.Max(0, chestMoveCaptureDepth - 1);
            if (capture.LocalAuthority?.Session?.Role == ActorOperationSessionRole.Client &&
                IsPendingChestMoveExact(capture))
                pendingChestMoves.Remove(capture.OperationId);
            EndLocalOperationInvocation(capture.LocalInvocation);
        }

        private bool IsLocalHostChestRevisionAvailable(ChestMoveCapture capture)
        {
            if (capture?.LocalAuthority?.Session?.Role != ActorOperationSessionRole.Host ||
                capture.ChestUniqueId <= 0L)
                return true;
            return !chestRevisions.TryGetValue(capture.ChestUniqueId, out uint revision) ||
                revision != uint.MaxValue;
        }

        private bool IsLocalStarterClaimRevisionCurrent(ChestMoveCapture capture)
        {
            if (capture == null || capture.ChestUniqueId <= 0L ||
                capture.LocalAuthority?.Session?.Role != ActorOperationSessionRole.Host)
                return false;

            chestRevisions.TryGetValue(capture.ChestUniqueId, out uint currentRevision);
            uint expectedRevision = capture.ExpectedRevision;
            return currentRevision == expectedRevision ||
                (expectedRevision < uint.MaxValue &&
                 currentRevision == expectedRevision + 1U);
        }

        internal void CompleteChestMove(
            ChestMoveCapture capture,
            bool nativeFailure = false)
        {
            if (capture == null || capture.Completed ||
                !ReferenceEquals(capture.OwnerSync, this))
                return;
            capture.Completed = true;
            if (ReferenceEquals(capture.CaptureResetIncarnation,
                    chestMoveCaptureResetIncarnation))
                chestMoveCaptureDepth = Math.Max(0, chestMoveCaptureDepth - 1);

            LocalOperationInvocation invocation = capture.LocalInvocation;
            try
            {
                if (capture.LocalAuthority?.Session?.Role == ActorOperationSessionRole.Client &&
                    !IsPendingChestMoveExact(capture))
                    return;
                if (nativeFailure || invocation == null ||
                    !IsLocalOperationInvocationPassiveCurrent(invocation) ||
                    !IsChestMovePostNativeTargetCurrent(capture))
                {
                    QuarantineChestMove(capture,
                        "the captured operation or one of its exact roots changed during native movement");
                    return;
                }

                int afterCount = capture.ChestData.GetTotalCount(capture.ItemId, true);
                if (!IsLocalOperationInvocationPassiveCurrent(invocation) ||
                    !IsChestMovePostNativeTargetCurrent(capture))
                {
                    QuarantineChestMove(capture,
                        "a native inventory-count callback retired the captured operation");
                    return;
                }
                long delta = (long)afterCount - capture.BeforeCount;
                if (delta == 0L)
                {
                    if (capture.LocalAuthority.Session.Role == ActorOperationSessionRole.Client)
                    {
                        List<PersonalItemState> afterNoop = CapturePersonalItemStateGuarded(
                            capture.PlayerData,
                            () => IsLocalOperationInvocationPassiveCurrent(invocation));
                        if (afterNoop == null || !SamePersonalItemStates(
                                capture.PlayerItemsBefore, afterNoop) ||
                            !IsLocalOperationInvocationPassiveCurrent(invocation))
                        {
                            QuarantineChestMove(capture,
                                "the chest count was unchanged but the personal inventory changed");
                            return;
                        }
                        if (IsPendingChestMoveExact(capture))
                            pendingChestMoves.Remove(capture.OperationId);
                    }
                    return;
                }

                long magnitude = delta < 0L ? -delta : delta;
                if (magnitude <= 0L || magnitude > int.MaxValue ||
                    magnitude > capture.RequestedCount ||
                    (delta > 0L) != capture.RequestedToChest)
                {
                    QuarantineChestMove(capture,
                        "the native transfer direction or count was outside the captured request bounds");
                    return;
                }

                if (capture.LocalAuthority.Session.Role == ActorOperationSessionRole.Host)
                {
                    if (!IsLocalOperationInvocationCurrent(invocation) ||
                        !IsChestMovePostNativeTargetCurrent(capture))
                        return;
                    PublishAuthoritativeContainerStateCore(
                        capture.Chest,
                        "local chest move",
                        operationLease: null,
                        continuation: () =>
                            IsLocalOperationInvocationPassiveCurrent(invocation) &&
                            IsChestMovePostNativeTargetCurrent(capture),
                        localInvocation: invocation,
                        targetPin: capture.ChestTargetPin);
                    return;
                }

                List<PersonalItemState> personalAfter = CapturePersonalItemStateGuarded(
                    capture.PlayerData,
                    () => IsLocalOperationInvocationPassiveCurrent(invocation));
                string[] equippedAfter = CloneEquippedItems(
                    capture.PlayerSave?.equipped_items,
                    () => IsLocalOperationInvocationPassiveCurrent(invocation));
                if (personalAfter == null || equippedAfter == null ||
                    !IsLocalOperationInvocationPassiveCurrent(invocation) ||
                    !IsChestMovePostNativeTargetCurrent(capture))
                {
                    QuarantineChestMove(capture,
                        "the personal inventory could not be captured after native movement");
                    return;
                }
                int beforePersonalCount = GetCapturedPersonalItemCount(
                    capture.PlayerItemsBefore, capture.ItemId);
                int afterPersonalCount = GetCapturedPersonalItemCount(
                    personalAfter, capture.ItemId);
                long personalDelta = (long)afterPersonalCount - beforePersonalCount;
                if (personalDelta != -delta)
                {
                    QuarantineChestMove(capture,
                        "the measured personal and campaign item deltas do not balance");
                    return;
                }

                capture.RequestedToChest = delta > 0L;
                capture.RequestedCount = checked((int)magnitude);
                capture.PlayerItemsAfter = personalAfter;
                capture.PlayerEquippedItemsAfter = equippedAfter;
                if (!TryEncodeChestMoveRequest(
                        capture,
                        capture.OperationId,
                        capture.RequestedCount,
                        capture.RequestedToChest,
                        out byte[] payload) ||
                    payload == null ||
                    !IsLocalOperationInvocationCurrent(invocation) ||
                    !IsChestMovePostNativeTargetCurrent(capture))
                {
                    QuarantineChestMove(capture,
                        "the measured native result could not be encoded or revalidated");
                    return;
                }

                // WP-8 (decision 28): the head is read again after the native move and before the request. A changed or
                // unreadable head quarantines the move: nothing is sent, and the items stay in memory.
                if (!IsChestCampaignHeadStillAdmitted(capture))
                {
                    QuarantineChestMove(capture,
                        "the campaign head changed during native movement; nothing was sent");
                    return;
                }

                capture.RequestMayHaveBeenSent = true;
                bool queued = SendChestMoveRequest(capture, payload);
                if (!queued && IsLocalOperationInvocationPassiveCurrent(invocation) &&
                    IsPendingChestMoveExact(capture))
                    QuarantineChestMove(capture,
                        "the reliable queue refused an already-applied local chest move");
            }
            catch (Exception ex)
            {
                QuarantineChestMove(capture,
                    "native move completion was indeterminate: " + ex.Message);
            }
            finally
            {
                if (invocation != null)
                    EndLocalOperationInvocation(invocation);
            }
        }

        private bool SendChestMoveRequest(ChestMoveCapture capture, byte[] payload)
        {
            LocalOperationInvocation invocation = capture?.LocalInvocation;
            if (capture == null || payload == null || invocation == null ||
                !IsLocalOperationInvocationCurrent(invocation) ||
                !IsPendingChestMoveExact(capture))
                return false;

            SteamP2PManager transport = invocation.Authority.Transport;
            bool Current() => IsLocalOperationInvocationPassiveCurrent(invocation) &&
                IsChestMovePostNativeTargetCurrent(capture) &&
                IsPendingChestMoveExact(capture);
            byte[] expectedPayload = (byte[])payload.Clone();
            bool DispatchCurrent() => IsChestMoveRequestDispatchCurrent(
                capture, payload, expectedPayload);
            return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                transport.TrySendInventorySyncToHostGuarded(
                    payload, invocation.Authority.Session, Current,
                    DispatchCurrent);
        }

        private bool IsChestMoveRequestDispatchCurrent(
            ChestMoveCapture capture,
            byte[] payload,
            byte[] expectedPayload)
        {
            LocalOperationAuthority authority = capture?.LocalAuthority;
            if (capture == null || authority == null || payload == null ||
                expectedPayload == null || capture.OperationId == 0U ||
                !capture.RequestMayHaveBeenSent ||
                !ReferenceEquals(capture.OwnerSync, this) ||
                !ReferenceEquals(capture.CaptureResetIncarnation,
                    chestMoveCaptureResetIncarnation) ||
                !IsLocalOperationAuthorityPassiveCurrent(authority) ||
                authority.Session?.Role != ActorOperationSessionRole.Client ||
                !ReferenceEquals(capture.LocalInvocation?.Authority, authority) ||
                !ReferenceEquals(capture.Chest?.data, capture.ChestData) ||
                capture.ChestData == null ||
                !ReferenceEquals(capture.ChestData.inventory,
                    capture.ChestPrimaryItems) ||
                !ReferenceEquals(capture.ChestData.secondary_inventory,
                    capture.ChestSecondaryItems) ||
                !IsChestResultTargetPinCurrent(
                    capture.ChestTargetPin, resultHasEntry: false) ||
                capture.Chest?.unique_id != capture.ChestUniqueId ||
                !string.Equals(capture.Chest?.obj_id ?? string.Empty,
                    capture.ChestObjId ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(capture.Chest?.custom_tag ?? string.Empty,
                    capture.ChestCustomTag ?? string.Empty, StringComparison.Ordinal) ||
                !ReferenceEquals(capture.PlayerData, authority.LocalPlayerData) ||
                !ReferenceEquals(capture.PlayerPrimaryItems,
                    authority.LocalPrimaryItems) ||
                !ReferenceEquals(capture.PlayerSecondaryItems,
                    authority.LocalSecondaryItems) ||
                !ReferenceEquals(capture.PlayerSave, authority.Save) ||
                !ReferenceEquals(capture.PlayerSave?.equipped_items,
                    authority.EquippedItems) ||
                !IsPendingChestMoveExact(capture) ||
                payload.Length != expectedPayload.Length)
            {
                return false;
            }

            for (int index = 0; index < payload.Length; index++)
                if (payload[index] != expectedPayload[index])
                {
                    return false;
                }

            if (!InventoryOperationV3Codec.TryDecode(
                    payload, out byte subtype, out object record))
            {
                return false;
            }

            bool nested = capture.NestedItemMove && capture.RequestedToChest;
            bool FinalCurrent() =>
                IsLocalOperationAuthorityPassiveCurrent(authority) &&
                IsPendingChestMoveExact(capture);
            if (nested)
            {
                if (subtype != InventoryOperationV3Codec.NestedChestDepositRequestSubtype ||
                    !(record is InventoryOperationV3Codec.NestedChestDepositRequest request))
                {
                    return false;
                }
                bool exactNested = request.OperationId == capture.OperationId &&
                    request.ExpectedRevision == capture.ExpectedRevision &&
                    request.UniqueId == capture.ChestUniqueId &&
                    string.Equals(request.ObjId ?? string.Empty,
                        capture.ChestObjId ?? string.Empty, StringComparison.Ordinal) &&
                    string.Equals(request.CustomTag ?? string.Empty,
                        capture.ChestCustomTag ?? string.Empty, StringComparison.Ordinal) &&
                    string.Equals(request.ExpectedToken ?? string.Empty,
                        capture.ExpectedToken ?? string.Empty, StringComparison.Ordinal) &&
                    SamePosition(request.Position, capture.ChestPosition) &&
                    request.ToChest && request.Count > 0 &&
                    request.Count == capture.RequestedCount &&
                    string.Equals(request.ItemJson ?? string.Empty,
                        capture.ItemJson ?? string.Empty, StringComparison.Ordinal) &&
                    request.SourceKind == capture.NestedPersonalSourceKind &&
                    request.CheckpointRevision ==
                        capture.NestedPersonalCheckpointRevision &&
                    request.WithdrawalReceiptOperationId ==
                        capture.NestedPersonalWithdrawalReceiptOperationId &&
                    request.RootSecondary == capture.NestedPersonalRootSecondary &&
                    request.RootIndex == capture.NestedPersonalRootIndex &&
                    SameByteArray(request.PathListKinds,
                        capture.NestedPersonalPathListKinds) &&
                    SameUShortArray(request.PathIndices,
                        capture.NestedPersonalPathIndices);
                return exactNested && FinalCurrent();
            }

            if (subtype != InventoryOperationV3Codec.ChestMoveRequestSubtype ||
                !(record is InventoryOperationV3Codec.ChestMoveRequest flatRequest))
            {
                return false;
            }
            bool exact = flatRequest.OperationId == capture.OperationId &&
                flatRequest.ExpectedRevision == capture.ExpectedRevision &&
                flatRequest.UniqueId == capture.ChestUniqueId &&
                string.Equals(flatRequest.ObjId ?? string.Empty,
                    capture.ChestObjId ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(flatRequest.CustomTag ?? string.Empty,
                    capture.ChestCustomTag ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(flatRequest.ExpectedToken ?? string.Empty,
                    capture.ExpectedToken ?? string.Empty, StringComparison.Ordinal) &&
                SamePosition(flatRequest.Position, capture.ChestPosition) &&
                flatRequest.ToChest == capture.RequestedToChest &&
                flatRequest.Count > 0 && flatRequest.Count == capture.RequestedCount &&
                string.Equals(flatRequest.ItemJson ?? string.Empty,
                    capture.ItemJson ?? string.Empty, StringComparison.Ordinal);
            return exact && FinalCurrent();
        }

        private static bool SamePosition(
            InventorySnapshotV2Codec.Vector3Value left,
            InventorySnapshotV2Codec.Vector3Value right) =>
            left.X == right.X && left.Y == right.Y && left.Z == right.Z;

        private static bool SameByteArray(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index])
                    return false;
            return true;
        }

        private static bool SameUShortArray(ushort[] left, ushort[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index])
                    return false;
            return true;
        }

        private void QuarantineChestMove(ChestMoveCapture capture, string reason)
        {
            if (capture == null || !IsPendingChestMoveExact(capture))
                return;
            bool newlyQuarantined = !capture.RequestQuarantined;
            capture.RequestQuarantined = true;
            if (capture.LocalAuthority?.Session?.Role == ActorOperationSessionRole.Client &&
                IsLocalOperationAuthorityPassiveCurrent(capture.LocalAuthority))
            {
                CoopMod.Logger.LogError(
                    $"[InventorySync] Chest operation {capture.OperationId} remains quarantined: {reason}");
                // WP-8 (decision 28, as trade decision 10): the items of a quarantined client move exist only in
                // memory. The player is told once; while the entry stays registered the body hold
                // (HoldsSaveForChestMove) keeps this member's save body off until the session ends.
                if (newlyQuarantined)
                    ShowChestQuarantineNotice();
            }
        }

        private static void ShowChestQuarantineNotice()
        {
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] A chest move could not be confirmed. Its items are held in memory and are not returned. " +
                    "Saving is paused until this game session ends.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    "[InventorySync] The chest quarantine notice could not be shown: " + ex.Message);
            }
        }

        private float chestMoveRefusalFeedbackAt = -ChestMoveRefusalFeedbackSeconds;

        // Feedback for a chest move this client refuses locally: the game's own
        // floating bubble over the character plus one short chat line. A held
        // key repeats the refusal, so refusals within a few seconds share one
        // notice. The notice never decides anything and never throws.
        private void ReportChestMoveRefusedLocally(
            LocalOperationAuthority authority,
            string chatLine,
            string bubbleText)
        {
            float now = Time.realtimeSinceStartup;
            if (now - chestMoveRefusalFeedbackAt < ChestMoveRefusalFeedbackSeconds)
                return;
            chestMoveRefusalFeedbackAt = now;

            try
            {
                WorldGameObject player = authority?.LocalPlayer;
                if (player != null)
                    EffectBubblesManager.ShowImmediately(
                        player.bubble_pos,
                        bubbleText,
                        EffectBubblesManager.BubbleColor.Red,
                        true,
                        -1f,
                        false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    "[InventorySync] The chest refusal bubble could not be shown: " +
                    ex.Message);
            }

            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + chatLine);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug(
                    "[InventorySync] The chest refusal chat line could not be shown: " +
                    ex.Message);
            }
        }

        private bool IsPendingChestMoveExact(ChestMoveCapture capture) =>
            capture != null && capture.OperationId != 0U &&
            pendingChestMoves.TryGetValue(capture.OperationId, out ChestMoveCapture current) &&
            ReferenceEquals(current, capture);

        private bool IsPendingChestMoveExactOrUnregistered(ChestMoveCapture capture) =>
            capture != null && (capture.OperationId == 0U || IsPendingChestMoveExact(capture));

        private bool HasPendingNestedChestMoveForItem(
            Item item,
            LocalOperationAuthority authority,
            ChestMoveCapture except)
        {
            ActorOperationSessionBinding session = authority?.Session;
            CharacterHandleContinuation actor = authority?.LocalContinuation;
            if (item == null || session?.Role != ActorOperationSessionRole.Client ||
                actor == null || pendingChestMoves.Count == 0)
                return false;

            foreach (ChestMoveCapture pending in pendingChestMoves.Values)
            {
                if (pending == null || ReferenceEquals(pending, except) ||
                    !pending.NestedItemMove ||
                    !ReferenceEquals(
                        pending.CaptureResetIncarnation,
                        chestMoveCaptureResetIncarnation) ||
                    !ReferenceEquals(pending.LocalAuthority?.Session, session) ||
                    !SameChestMoveActor(
                        pending.LocalAuthority?.LocalContinuation, actor))
                    continue;
                if (ReferenceEquals(pending.SelectedItem, item) ||
                    ReferenceEquals(pending.NestedMovePlan?.Item, item))
                    return true;
            }
            return false;
        }

        private static bool SameChestMoveActor(
            CharacterHandleContinuation left,
            CharacterHandleContinuation right) =>
            left != null && right != null &&
            ReferenceEquals(left.Handle, right.Handle) &&
            left.RegistryId == right.RegistryId &&
            left.SteamId == right.SteamId &&
            left.SessionGeneration == right.SessionGeneration &&
            left.AdmissionGeneration == right.AdmissionGeneration;

        private bool IsChestMovePreNativeTargetCurrent(
            ChestMoveCapture capture,
            Item item,
            bool requireGui,
            bool requireSelectedOwnership = true)
        {
            if (capture == null || capture.LocalAuthority == null ||
                !IsLocalOperationAuthorityPassiveCurrent(capture.LocalAuthority) ||
                !ReferenceEquals(capture.CaptureResetIncarnation, chestMoveCaptureResetIncarnation) ||
                !ReferenceEquals(capture.Chest?.data, capture.ChestData) ||
                capture.ChestData == null ||
                !IsChestResultTargetPinCurrent(
                    capture.ChestTargetPin, resultHasEntry: false) ||
                !ReferenceEquals(capture.ChestData.inventory, capture.ChestPrimaryItems) ||
                !ReferenceEquals(capture.ChestData.secondary_inventory, capture.ChestSecondaryItems) ||
                capture.Chest.unique_id != capture.ChestUniqueId ||
                !string.Equals(capture.Chest.obj_id ?? string.Empty,
                    capture.ChestObjId, StringComparison.Ordinal) ||
                !string.Equals(capture.Chest.custom_tag ?? string.Empty,
                    capture.ChestCustomTag, StringComparison.Ordinal) ||
                !ReferenceEquals(capture.LocalAuthority.LocalPlayer?.data,
                    capture.LocalAuthority.LocalPlayerData) ||
                !ReferenceEquals(capture.LocalAuthority.LocalPlayerData?.inventory,
                    capture.LocalAuthority.LocalPrimaryItems) ||
                !ReferenceEquals(capture.LocalAuthority.LocalPlayerData?.secondary_inventory,
                    capture.LocalAuthority.LocalSecondaryItems) ||
                !ReferenceEquals(capture.LocalAuthority.Save?.equipped_items,
                    capture.LocalAuthority.EquippedItems) ||
                !ReferenceEquals(capture.PlayerGuiInventory?.all,
                    capture.PlayerGuiInventoryList) ||
                !ReferenceEquals(capture.ChestGuiInventory?.all,
                    capture.ChestGuiInventoryList))
                return false;

            bool GuiCurrent() => !requireGui ||
                (ChestGuiMoveItemOperationPatch.HasExactNativeBindings(
                    capture.Gui,
                    capture.Chest,
                    capture.PlayerGuiInventory,
                    capture.ChestGuiInventory) &&
                 ReferenceEquals(capture.Gui == null
                        ? null
                        : (capture.RequestedToChest
                            ? capture.Gui.player_panel : capture.Gui.chest_panel),
                    capture.SourcePanel) &&
                 ReferenceEquals(capture.SourcePanel?.selected_item,
                    capture.SelectedItem) &&
                 ReferenceEquals(capture.SelectedItem, item) &&
                 ReferenceEquals(item, capture.SelectedItem) &&
                 string.Equals(item?.id ?? string.Empty,
                    capture.ItemId, StringComparison.Ordinal));
            if (!GuiCurrent())
                return false;

            if (!InventoryListStillPinned(
                    capture.PlayerGuiInventoryList,
                    capture.PlayerGuiInventories,
                    capture.PlayerGuiRoots,
                    capture.PlayerGuiPrimaryLists,
                    capture.PlayerGuiSecondaryLists) ||
                !InventoryListStillPinned(
                    capture.ChestGuiInventoryList,
                    capture.ChestGuiInventories,
                    capture.ChestGuiRoots,
                    capture.ChestGuiPrimaryLists,
                    capture.ChestGuiSecondaryLists))
                return false;

            Func<bool> current = () => IsLocalOperationAuthorityPassiveCurrent(
                capture.LocalAuthority);
            if (!current() || capture.PlayerGuiRoots.Length == 0 ||
                capture.ChestGuiRoots.Length == 0 ||
                !ReferenceEquals(capture.PlayerGuiRoots[0],
                    capture.LocalAuthority.LocalPlayerData) ||
                !ReferenceEquals(capture.ChestGuiRoots[0], capture.ChestData))
                return false;

            Item sourceRoot = capture.RequestedToChest
                ? capture.PlayerGuiRoots[0] : capture.ChestGuiRoots[0];
            if (capture.FromBag != null)
            {
                bool bagOwned = ContainsItemReferenceGuarded(
                    sourceRoot, capture.FromBag, 0, current);
                bool selectedInBag = !requireSelectedOwnership ||
                    ContainsItemReferenceGuarded(
                        capture.FromBag, item, 0, current);
                if (!current() || !bagOwned || !selectedInBag)
                    return false;
            }
            else if (requireSelectedOwnership &&
                !ContainsItemReferenceGuarded(sourceRoot, item, 0, current))
            {
                return false;
            }
            // Inventory/path readers may call back into UI code. Re-read the
            // actual ChestGUI fields as the terminal pre-native admission check
            // after those callbacks; post-native redraw is intentionally not
            // required to preserve these wrappers.
            return current() && GuiCurrent();
        }

        private bool IsChestMovePostNativeTargetCurrent(ChestMoveCapture capture)
        {
            if (capture == null || capture.LocalAuthority == null ||
                !IsLocalOperationInvocationPassiveCurrent(capture.LocalInvocation) ||
                !ReferenceEquals(capture.CaptureResetIncarnation, chestMoveCaptureResetIncarnation) ||
                !ReferenceEquals(capture.Chest?.data, capture.ChestData) ||
                !ReferenceEquals(capture.ChestData?.inventory, capture.ChestPrimaryItems) ||
                !ReferenceEquals(capture.ChestData?.secondary_inventory, capture.ChestSecondaryItems) ||
                !IsChestResultTargetPinCurrent(
                    capture.ChestTargetPin, resultHasEntry: false) ||
                capture.Chest?.unique_id != capture.ChestUniqueId ||
                !string.Equals(capture.Chest?.obj_id ?? string.Empty,
                    capture.ChestObjId, StringComparison.Ordinal) ||
                !string.Equals(capture.Chest?.custom_tag ?? string.Empty,
                    capture.ChestCustomTag, StringComparison.Ordinal) ||
                !ReferenceEquals(capture.PlayerData,
                    capture.LocalAuthority.LocalPlayerData) ||
                !ReferenceEquals(capture.PlayerPrimaryItems,
                    capture.LocalAuthority.LocalPrimaryItems) ||
                !ReferenceEquals(capture.PlayerSecondaryItems,
                    capture.LocalAuthority.LocalSecondaryItems) ||
                !ReferenceEquals(capture.PlayerSave, capture.LocalAuthority.Save) ||
                !ReferenceEquals(capture.PlayerSave?.equipped_items,
                    capture.LocalAuthority.EquippedItems))
                return false;
            return IsPendingChestMoveExactOrUnregistered(capture);
        }

        private static bool ContainsGuiRoot(
            Item[] roots,
            Item target,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || roots == null || target == null)
                return false;
            for (int i = 0; i < roots.Length; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                if (ContainsItemReferenceGuarded(roots[i], target, 0, isCurrent))
                    return true;
            }
            return false;
        }

        private static bool IsCharacterPathStillExact(
            Item root,
            CharacterItemPath path,
            Item expected,
            Func<bool> isCurrent)
        {
            return expected != null && IsCurrentOrUnscoped(isCurrent) &&
                TryResolveCharacterItemPath(
                    root, path, isCurrent, out Item resolved) &&
                ReferenceEquals(resolved, expected) &&
                IsCurrentOrUnscoped(isCurrent);
        }

        private static bool InventoryListStillPinned(
            List<Inventory> currentList,
            Inventory[] inventories,
            Item[] roots,
            List<Item>[] primary,
            List<Item>[] secondary)
        {
            if (currentList == null || inventories == null || roots == null ||
                primary == null || secondary == null ||
                currentList.Count != inventories.Length)
                return false;
            for (int i = 0; i < inventories.Length; i++)
            {
                if (!ReferenceEquals(currentList[i], inventories[i]) ||
                    !ReferenceEquals(inventories[i]?.data, roots[i]) ||
                    !ReferenceEquals(roots[i]?.inventory, primary[i]) ||
                    !ReferenceEquals(roots[i]?.secondary_inventory, secondary[i]))
                    return false;
            }
            return true;
        }

        private static Inventory[] CopyInventoryList(List<Inventory> inventories)
        {
            if (inventories == null) return null;
            var result = new Inventory[inventories.Count];
            inventories.CopyTo(result);
            return result;
        }

        private static Item[] CopyInventoryRoots(Inventory[] inventories)
        {
            if (inventories == null) return null;
            var result = new Item[inventories.Length];
            for (int i = 0; i < result.Length; i++)
                result[i] = inventories[i]?.data;
            return result;
        }

        private static List<Item>[] CopyPrimaryLists(Item[] roots)
        {
            if (roots == null) return null;
            var result = new List<Item>[roots.Length];
            for (int i = 0; i < result.Length; i++) result[i] = roots[i]?.inventory;
            return result;
        }

        private static List<Item>[] CopySecondaryLists(Item[] roots)
        {
            if (roots == null) return null;
            var result = new List<Item>[roots.Length];
            for (int i = 0; i < result.Length; i++) result[i] = roots[i]?.secondary_inventory;
            return result;
        }

        private static List<PersonalItemState> CapturePersonalItemStateGuarded(
            Item playerData,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || playerData == null)
                return null;
            List<Item> primary = playerData.inventory;
            List<Item> secondary = playerData.secondary_inventory;
            var result = new List<PersonalItemState>();
            var visited = new HashSet<Item>(ReferenceComparer<Item>.Instance);
            if (!CapturePersonalItemsGuarded(primary, playerData, false, result, visited, isCurrent) ||
                !CapturePersonalItemsGuarded(secondary, playerData, true, result, visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(playerData.inventory, primary) ||
                !ReferenceEquals(playerData.secondary_inventory, secondary))
                return null;
            return result;
        }

        private static bool CapturePersonalItemsGuarded(
            List<Item> items,
            Item parent,
            bool inSecondary,
            List<PersonalItemState> result,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent)) return false;
            if (items == null) return true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item item = items[i];
                if (item == null || !visited.Add(item)) continue;
                string json;
                if (HasNestedSecondarySlotsOrInvalidTree(
                        item, rootSecondaryCarried: false))
                {
                    if (!TrySerializePersonalCheckpointItem(
                            item, isCurrent, out json, out string _))
                        return false;
                }
                else
                {
                    json = SerializeItem(
                        item, ItemOwnershipContext.SteamIdCharacterState, isCurrent);
                }
                if (!IsCurrentOrUnscoped(isCurrent) || !ReferenceEquals(items[i], item))
                    return false;
                result.Add(new PersonalItemState
                {
                    Reference = item,
                    ParentReference = parent,
                    ItemId = item.id ?? string.Empty,
                    Json = json ?? string.Empty,
                    Value = item.value,
                    EquippedAs = item.equipped_as,
                    InSecondaryInventory = inSecondary
                });
                List<Item> childPrimary = item.inventory;
                List<Item> childSecondary = item.secondary_inventory;
                if (!CapturePersonalItemsGuarded(
                        childPrimary, item, false, result, visited, isCurrent) ||
                    !IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(item.inventory, childPrimary) ||
                    !CapturePersonalItemsGuarded(
                        childSecondary, item, true, result, visited, isCurrent) ||
                    !IsCurrentOrUnscoped(isCurrent) ||
                    !ReferenceEquals(item.secondary_inventory, childSecondary))
                    return false;
            }
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static string[] CloneEquippedItems(
            string[] source,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent)) return null;
            string[] clone = source == null ? new string[0] : (string[])source.Clone();
            return IsCurrentOrUnscoped(isCurrent) ? clone : null;
        }

        private static bool SamePersonalItemStates(
            List<PersonalItemState> left,
            List<PersonalItemState> right)
        {
            if (left == null || right == null || left.Count != right.Count)
                return false;
            for (int i = 0; i < left.Count; i++)
            {
                PersonalItemState a = left[i];
                PersonalItemState b = right[i];
                if (!ReferenceEquals(a.Reference, b.Reference) ||
                    !ReferenceEquals(a.ParentReference, b.ParentReference) ||
                    !string.Equals(a.ItemId, b.ItemId, StringComparison.Ordinal) ||
                    !string.Equals(a.Json, b.Json, StringComparison.Ordinal) ||
                    a.Value != b.Value || a.EquippedAs != b.EquippedAs ||
                    a.InSecondaryInventory != b.InSecondaryInventory)
                    return false;
            }
            return true;
        }

        private static InventorySnapshotV2Codec.Vector3Value ToOperationWireVector3(
            UnityEngine.Vector3 value) => new InventorySnapshotV2Codec.Vector3Value
        {
            X = value.x,
            Y = value.y,
            Z = value.z
        };

        private bool TryCaptureCharacterItemPathGuarded(
            Item root,
            Item target,
            Func<bool> isCurrent,
            out CharacterItemPath path)
        {
            path = null;
            if (!IsCurrentOrUnscoped(isCurrent) || root == null || target == null)
                return false;
            var segments = new List<CharacterItemPathSegment>();
            var visited = new HashSet<Item>(ReferenceComparer<Item>.Instance);
            if (!FindCharacterItemPathGuarded(
                    root, target, 0, segments, visited, isCurrent) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;
            path = new CharacterItemPath { Segments = segments.ToArray() };
            return IsCurrentOrUnscoped(isCurrent);
        }

        private static bool FindCharacterItemPathGuarded(
            Item current,
            Item target,
            int depth,
            List<CharacterItemPathSegment> segments,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || current == null || target == null ||
                depth > MaxPersonalItemPathDepth || !visited.Add(current))
                return false;
            if (ReferenceEquals(current, target)) return true;
            if (depth == MaxPersonalItemPathDepth) return false;
            return FindCharacterItemPathInListGuarded(
                       current.inventory, target, depth, false,
                       segments, visited, isCurrent) ||
                   IsCurrentOrUnscoped(isCurrent) &&
                   FindCharacterItemPathInListGuarded(
                       current.secondary_inventory, target, depth, true,
                       segments, visited, isCurrent);
        }

        private static bool FindCharacterItemPathInListGuarded(
            List<Item> items,
            Item target,
            int depth,
            bool secondary,
            List<CharacterItemPathSegment> segments,
            HashSet<Item> visited,
            Func<bool> isCurrent)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || items == null) return false;
            for (int i = 0; i < items.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                segments.Add(new CharacterItemPathSegment { Secondary = secondary, Index = i });
                if (FindCharacterItemPathGuarded(
                        items[i], target, depth + 1, segments, visited, isCurrent))
                    return true;
                segments.RemoveAt(segments.Count - 1);
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
            }
            return false;
        }
    }
}
