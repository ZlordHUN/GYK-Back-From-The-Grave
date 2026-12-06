using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Floor chest takes on the V3 lane (decision 101, decision 108, slice d-floor4 parts a and b). The rules are in
    // DungeonFloorChestProtocol.cs. This file maps the four frames and the requester's take onto those rules, with the
    // real ledger, transport and the local arbiter. A floor key is never resolved by unique id or by position.
    //
    // Withdrawals are pessimistic and apply only after the holder accepts. Deposits currently require the host to be
    // both requester and holder, so the personal debit and campaign chest credit settle together on the campaign owner
    // under the save-cut interlock. A guest holder has no durable host receipt yet; its deposit stays closed. Other
    // occupants update chest copies only through the holder's contents relay.
    public partial class InventorySync
    {
        private const byte FloorChestMoveRequest = 8;
        private const byte FloorChestMoveForward = 9;
        private const byte FloorChestMoveAnswer = 10;
        private const byte FloorChestContentsRelay = 11;

        private const string FloorChestNotRoutableReason = "this floor chest take cannot be routed from this machine";

        // The holder's record of decided operations and its revisions, and the requester's pending takes.
        private readonly DungeonFloorChestArbiter floorChestArbiter = new DungeonFloorChestArbiter();
        private DungeonFloorChestTakes floorChestTakes = new DungeonFloorChestTakes();
        private readonly DungeonFloorChestSnapshotOrder floorChestSnapshotOrder = new DungeonFloorChestSnapshotOrder();
        // The host's record of the takes it forwarded to a holder (see DungeonFloorChestForwards). Session-only.
        private readonly DungeonFloorChestForwards floorChestForwards = new DungeonFloorChestForwards();

        // The session reset: nothing decided or pending before it is kept (see DungeonFloorChestArbiter.ClearAll).
        internal void ResetFloorChestState()
        {
            DungeonFloorChestCopies.Personal?.RetireOutstanding();
            floorChestArbiter.ClearAll();
            floorChestTakes = new DungeonFloorChestTakes();
            floorChestSnapshotOrder.Clear();
            floorChestForwards.Clear();
        }

        // A peer left the lobby: pending takes of a departed requester are dropped, and this machine's arbiter state for a
        // floor it no longer holds is cleared. The host also answers the forwards a departed holder still owed, and drops
        // a departed requester's (see DungeonFloorChestProtocol.OnPeerLeft). With no usable session nothing can be
        // answered, so the departed peer's forwards are dropped with it.
        internal void FloorChestPeerLeft(ulong peer)
        {
            FloorChestParty party;
            if (TryCreateFloorChestParty(out party))
                DungeonFloorChestProtocol.OnPeerLeft(party, floorChestTakes, peer);
            else
            {
                floorChestArbiter.DropRequester(peer);
                floorChestForwards.ReleasePeer(peer);
            }
        }

        // The token the holder compares, as the native chest produces it (see the copy adapter).
        internal static string FloorChestRevisionToken(WorldGameObject chest) => BuildChestRevisionToken(chest);

        // The requester's take from a floor chest. Returns false when the take was refused or sent; the native move then
        // stays off. Returns true only when nothing was sent, so the native move may run.
        private bool TryBeginFloorChestTake(string floorKey, ChestGUI gui, WorldGameObject target, Item item,
            int count, bool toChest, Item fromBag, MultiInventory playerInventory, MultiInventory chestInventory)
        {
            if (item == null || item.IsEmpty() || count <= 0) return false;
            if (!TryCaptureLocalOperationAuthority(LocalOperationAuthorityKind.ChestMove,
                    out LocalOperationAuthority authority) || !IsLocalOperationAuthorityCurrent(authority))
                return false;

            Item chestData = target?.data;
            List<Item> chestPrimary = chestData?.inventory;
            List<Item> chestSecondary = chestData?.secondary_inventory;
            List<Inventory> playerGuiList = playerInventory?.all;
            List<Inventory> chestGuiList = chestInventory?.all;
            InventoryPanelGUI sourcePanel = gui == null ? null : (toChest ? gui.player_panel : gui.chest_panel);
            Item selectedItem = sourcePanel?.selected_item;
            Item sourceRoot = toChest ? authority.LocalPlayerData : chestData;
            bool PinnedCurrent()
            {
                if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                    !ReferenceEquals(authority.Game, MainGame.me) ||
                    !ReferenceEquals(authority.LocalPlayer?.data, authority.LocalPlayerData) ||
                    !ReferenceEquals(authority.LocalPlayerData?.inventory, authority.LocalPrimaryItems) ||
                    !ReferenceEquals(authority.LocalPlayerData?.secondary_inventory, authority.LocalSecondaryItems) ||
                    !ReferenceEquals(authority.Save?.equipped_items, authority.EquippedItems) ||
                    !ReferenceEquals(target?.data, chestData) ||
                    !ReferenceEquals(chestData?.inventory, chestPrimary) ||
                    !ReferenceEquals(chestData?.secondary_inventory, chestSecondary) ||
                    !ReferenceEquals(playerInventory?.all, playerGuiList) ||
                    !ReferenceEquals(chestInventory?.all, chestGuiList) ||
                    !ReferenceEquals((gui == null ? null : (toChest ? gui.player_panel : gui.chest_panel)), sourcePanel) ||
                    !ReferenceEquals(sourcePanel?.selected_item, selectedItem) || !ReferenceEquals(selectedItem, item) ||
                    !DungeonFloorChestRegistrar.IsCurrentChest(floorKey, target) ||
                    !ChestGuiMoveItemOperationPatch.HasExactNativeBindings(gui, target, playerInventory, chestInventory))
                    return false;
                return true;
            }

            bool Current()
            {
                if (!PinnedCurrent()) return false;
                bool sourceOwned = fromBag != null
                    ? ContainsItemReferenceGuarded(sourceRoot, fromBag, 0, PinnedCurrent) &&
                        ContainsItemReferenceGuarded(fromBag, item, 0, PinnedCurrent)
                    : ContainsItemReferenceGuarded(sourceRoot, item, 0, PinnedCurrent);
                return sourceOwned && PinnedCurrent();
            }

            if (!Current())
            {
                CoopMod.Logger.LogWarning("[InventorySync] Refused a floor chest move because its captured actor, source item, GUI, or exact native target is no longer current.");
                return false;
            }
            var personalScope = new DungeonFloorChestPersonalScope(
                authority.Session, authority.LocalPlayer, authority.LocalPlayerData, () =>
                    IsLocalOperationAuthorityPassiveCurrent(authority) &&
                    ReferenceEquals(authority.Game, MainGame.me) &&
                    ReferenceEquals(authority.LocalPlayer?.data, authority.LocalPlayerData));
            if (!TryCreateFloorChestParty(out FloorChestParty party, PinnedCurrent, authority.Session,
                    personalScope)) return false;
            if (toChest)
            {
                int level;
                if (!DungeonFloorChestKey.TryParseLevel(floorKey, out level) ||
                    !party.TryHolder(level, out ulong holder) || holder != party.Self || party.Self != party.Host)
                {
                    const string reason = "Floor chest deposits currently require the host to hold the floor; guest deposits need a durable host save receipt.";
                    CoopMod.Logger.LogWarning("[InventorySync] " + reason);
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + reason);
                    return false;
                }
                if (SaveCutItemHold.IsHolding || ChestMoveBlockedForHost(party.Self == party.Host))
                {
                    CoopMod.Logger.LogWarning("[InventorySync] " + ChestMovesPausedReason);
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + ChestMovesPausedReason);
                    return false;
                }
            }
            ItemOwnershipContext itemContext = toChest
                ? ItemOwnershipContext.SteamIdCharacterState
                : ItemOwnershipContext.CampaignWorldState;
            string itemJson = SerializeItem(item, itemContext, () => true);
            if (string.IsNullOrEmpty(itemJson)) return false;
            DungeonFloorChestTake take;
            if (!DungeonFloorChestProtocol.Send(party, floorChestTakes, floorKey, toChest, count, itemJson, out take))
            {
                string reason = toChest
                    ? "The same-machine floor chest deposit was refused or quarantined; see the preceding warning for its exact-item disposition."
                    : "A floor chest take was refused before it was sent.";
                CoopMod.Logger.LogWarning("[InventorySync] " + reason);
                if (toChest) GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + reason);
            }
            return false;
        }

        private bool TryCreateFloorChestParty(out FloorChestParty party, Func<bool> localCurrent = null,
            ActorOperationSessionBinding expectedSession = null,
            DungeonFloorChestPersonalScope personalScope = null)
        {
            party = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                session == null || session.LocalActorSteamId == 0UL || session.HostSteamId == 0UL ||
                (expectedSession != null && !ReferenceEquals(session, expectedSession)))
                return false;
            party = new FloorChestParty(this, transport, session, localCurrent, personalScope);
            return true;
        }

        private void RetryAcceptedFloorChestWithdrawals()
        {
            if (floorChestTakes == null || floorChestTakes.PendingAcceptedWithdrawals().Count == 0 ||
                !TryCreateFloorChestParty(out FloorChestParty party)) return;
            DungeonFloorChestProtocol.RetryAcceptedWithdrawals(party, floorChestTakes);
        }

        private bool IsLocalFloorChestPartyCurrent(SteamP2PManager transport,
            ActorOperationSessionBinding session, ulong self, ulong host)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return transport != null && session != null &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(InventorySync.Instance, this) && isSyncEnabled && isActiveAndEnabled &&
                online != null && online.IsOnlineCoopEnabled && online.IsHost == (self == host) &&
                session.LocalActorSteamId == self && session.HostSteamId == host &&
                transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) &&
                ReferenceEquals(current, session) && transport.IsStateReceiverSessionBound(session);
        }

        // Requester to host. The host decides it when it holds the floor, and forwards it to the holder otherwise.
        private void HandleFloorChestMoveRequest(
            CSteamID senderID,
            InventoryOperationV3Codec.FloorChestMoveRequest request,
            OperationV3Lease lease)
        {
            if (lease == null || !lease.LocalIsHost || request == null ||
                lease.Sender != senderID || lease.Subtype != FloorChestMoveRequest ||
                !IsOperationV3LeaseCurrent(lease))
                return;

            var take = new DungeonFloorChestTake
            {
                Requester = senderID.m_SteamID,
                OperationId = request.OperationId,
                FloorKey = request.FloorKey,
                ExpectedRevision = request.ExpectedRevision,
                Token = request.ExpectedToken,
                ToChest = request.ToChest,
                Count = request.Count,
                ItemJson = request.ItemJson
            };
            DungeonFloorChestProtocol.OnTakeAtHost(new FloorChestParty(this, lease), take, senderID.m_SteamID);
        }

        // Host to holder. The holder decides the take on its own copy and answers through the host.
        private void HandleFloorChestMoveForward(
            CSteamID senderID,
            InventoryOperationV3Codec.FloorChestMoveForward forward,
            OperationV3Lease lease)
        {
            if (lease == null || lease.LocalIsHost || forward == null ||
                lease.Sender != senderID || lease.Subtype != FloorChestMoveForward ||
                !IsOperationV3LeaseCurrent(lease))
                return;

            var take = new DungeonFloorChestTake
            {
                Requester = forward.RequesterSteamId,
                OperationId = forward.OperationId,
                FloorKey = forward.FloorKey,
                ExpectedRevision = forward.ExpectedRevision,
                HolderGeneration = forward.HolderGeneration,
                Token = forward.ExpectedToken,
                ToChest = forward.ToChest,
                Count = forward.Count,
                ItemJson = forward.ItemJson
            };
            DungeonFloorChestProtocol.OnForwardAtHolder(new FloorChestParty(this, lease), take, senderID.m_SteamID);
        }

        // Holder to host (the host returns it to the requester), or host to requester (the requester applies it).
        private void HandleFloorChestMoveAnswer(
            CSteamID senderID,
            InventoryOperationV3Codec.FloorChestMoveAnswer answer,
            OperationV3Lease lease)
        {
            if (lease == null || answer == null || lease.Sender != senderID ||
                lease.Subtype != FloorChestMoveAnswer || !IsOperationV3LeaseCurrent(lease))
                return;

            var view = new FloorChestParty(this, lease);
            var verdict = new DungeonFloorChestAnswer
            {
                Requester = answer.RequesterSteamId,
                OperationId = answer.OperationId,
                FloorKey = answer.FloorKey,
                Accepted = answer.Accepted,
                Revision = answer.Revision,
                HolderGeneration = answer.HolderGeneration,
                Reason = answer.Reason
            };
            if (lease.LocalIsHost)
                DungeonFloorChestProtocol.OnAnswerAtHost(view, verdict, senderID.m_SteamID);
            else
            {
                DungeonFloorChestProtocol.OnAnswerAtRequester(
                    view, floorChestTakes, verdict, senderID.m_SteamID);
                if (!verdict.Accepted)
                {
                    string reason = string.IsNullOrEmpty(verdict.Reason)
                        ? "the holder refused the request"
                        : verdict.Reason;
                    CoopMod.Logger.LogWarning("[InventorySync] Floor chest take was refused: " + reason);
                    // The reasons a player can do something about, or must be told: a refused deposit, and a take the
                    // host would not even forward because too many of this player's takes are still waiting.
                    if (string.Equals(reason, DungeonFloorChestArbiter.DepositReservationUnavailableReason,
                            StringComparison.Ordinal) ||
                        string.Equals(reason, DungeonFloorChestForwards.FullReason, StringComparison.Ordinal))
                        GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + reason + ".");
                }
            }
        }

        // Holder to host, then host to occupants. A relay the sender does not hold the floor for is dropped.
        private void HandleFloorChestContentsRelay(
            CSteamID senderID,
            InventoryOperationV3Codec.FloorChestContentsRelay relay,
            OperationV3Lease lease)
        {
            if (lease == null || relay == null || lease.Sender != senderID ||
                lease.Subtype != FloorChestContentsRelay || !IsOperationV3LeaseCurrent(lease))
                return;

            var view = new FloorChestParty(this, lease);
            var contents = new DungeonFloorChestRelay
            {
                FloorKey = relay.FloorKey,
                Revision = relay.Revision,
                HolderSteamId = relay.HolderSteamId,
                HolderGeneration = relay.HolderGeneration,
                SnapshotSequence = relay.SnapshotSequence,
                ItemJsons = relay.ItemJsons
            };
            if (lease.LocalIsHost)
                DungeonFloorChestProtocol.OnRelayAtHost(view, contents, senderID.m_SteamID);
            else
                DungeonFloorChestProtocol.OnRelayAtOccupant(view, contents, senderID.m_SteamID);
        }

        // One machine's view of the floor chest protocol: the ledger, the local arbiter, the transport and the copies.
        private sealed class FloorChestParty : IDungeonFloorChestParty
        {
            private readonly InventorySync owner;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly OperationV3Lease lease;
            private readonly Func<bool> localCurrent;
            private readonly DungeonFloorChestPersonalScope personalScope;
            private readonly ulong self;
            private readonly ulong leaderId;

            internal FloorChestParty(InventorySync owner, OperationV3Lease lease)
            {
                this.owner = owner;
                this.transport = lease.Transport;
                this.session = lease.Session;
                this.lease = lease;
                this.self = lease.Session.LocalActorSteamId;
                this.leaderId = lease.Session.HostSteamId;
            }

            internal FloorChestParty(InventorySync owner, SteamP2PManager transport,
                ActorOperationSessionBinding session, Func<bool> localCurrent = null,
                DungeonFloorChestPersonalScope personalScope = null)
            {
                this.owner = owner;
                this.transport = transport;
                this.session = session;
                this.localCurrent = localCurrent;
                this.personalScope = personalScope;
                this.self = session.LocalActorSteamId;
                this.leaderId = session.HostSteamId;
            }

            public ulong Self => self;
            public ulong Host => leaderId;
            public object Session => session;
            public bool IsCurrent => (lease != null
                ? owner.IsOperationV3LeaseCurrent(lease)
                : owner.IsLocalFloorChestPartyCurrent(transport, session, self, leaderId)) &&
                (localCurrent == null || localCurrent());
            public DungeonFloorChestPersonalScope PersonalScope => personalScope;
            public DungeonFloorChestArbiter Arbiter => owner.floorChestArbiter;
            public DungeonFloorChestForwards Forwards => owner.floorChestForwards;

            public bool TryHolder(int level, out ulong holder) =>
                DungeonOccupancyLedger.Shared.TryGetHolder(level, leaderId, out holder);

            public ulong HolderGeneration(int level) =>
                DungeonOccupancyLedger.Shared.HolderGenerationOf(level, leaderId);

            public bool IsOccupant(ulong steamId, int level) =>
                DungeonOccupancyLedger.Shared.IsOccupant(steamId, level);

            public IList<ulong> OccupantsOf(int level) => DungeonOccupancyLedger.Shared.OccupantsOf(level);

            public IList<ulong> AdmittedPeers() => DungeonOccupancyLedger.Shared.AdmittedSteamIds();

            public bool ItemValid(string itemJson, bool toChest) =>
                BoundedItemJson.TryValidate(itemJson,
                    toChest ? ItemOwnershipContext.SteamIdCharacterState : ItemOwnershipContext.CampaignWorldState,
                    out string _);

            public IDungeonFloorChestCopy CopyOf(string floorKey) => DungeonFloorChestCopies.Find(floorKey);

            public void SendTake(ulong to, DungeonFloorChestTake take)
            {
                if (!IsCurrent) return;
                if (to == self && self == leaderId)
                {
                    DungeonFloorChestProtocol.OnTakeAtHost(this, take, self);
                    return;
                }
                Send(to, InventoryOperationV3Codec.TryEncode(new InventoryOperationV3Codec.FloorChestMoveRequest
                {
                    OperationId = take.OperationId,
                    ExpectedRevision = take.ExpectedRevision,
                    FloorKey = take.FloorKey,
                    ExpectedToken = take.Token,
                    ToChest = take.ToChest,
                    Count = take.Count,
                    ItemJson = take.ItemJson
                }, out byte[] payload) ? payload : null);
            }

            public void SendForward(ulong to, DungeonFloorChestTake take)
            {
                if (!IsCurrent) return;
                Send(to, InventoryOperationV3Codec.TryEncode(new InventoryOperationV3Codec.FloorChestMoveForward
                {
                    RequesterSteamId = take.Requester,
                    OperationId = take.OperationId,
                    ExpectedRevision = take.ExpectedRevision,
                    HolderGeneration = take.HolderGeneration,
                    FloorKey = take.FloorKey,
                    ExpectedToken = take.Token,
                    ToChest = take.ToChest,
                    Count = take.Count,
                    ItemJson = take.ItemJson
                }, out byte[] payload) ? payload : null);
            }

            public void SendAnswer(ulong to, DungeonFloorChestAnswer answer)
            {
                if (!IsCurrent) return;
                if (to == self && self == leaderId && answer.Requester == self)
                {
                    DungeonFloorChestProtocol.OnAnswerAtRequester(this, owner.floorChestTakes,
                        answer, leaderId);
                    return;
                }
                Send(to, InventoryOperationV3Codec.TryEncode(new InventoryOperationV3Codec.FloorChestMoveAnswer
                {
                    RequesterSteamId = answer.Requester,
                    OperationId = answer.OperationId,
                    FloorKey = answer.FloorKey,
                    Accepted = answer.Accepted,
                    Revision = answer.Revision,
                    HolderGeneration = answer.HolderGeneration,
                    Reason = answer.Reason
                }, out byte[] payload) ? payload : null);
            }

            public void SendRelay(ulong to, DungeonFloorChestRelay relay)
            {
                if (!IsCurrent) return;
                if (to == self && self == leaderId)
                {
                    DungeonFloorChestProtocol.OnRelayAtOccupant(this, relay, leaderId);
                    return;
                }
                var record = new InventoryOperationV3Codec.FloorChestContentsRelay
                {
                    FloorKey = relay.FloorKey,
                    Revision = relay.Revision,
                    HolderSteamId = relay.HolderSteamId,
                    HolderGeneration = relay.HolderGeneration,
                    SnapshotSequence = relay.SnapshotSequence
                };
                record.ItemJsons.AddRange(relay.ItemJsons);
                Send(to, InventoryOperationV3Codec.TryEncode(record, out byte[] payload) ? payload : null);
            }

            public bool CanApplyOwnTake(DungeonFloorChestTake take) =>
                IsCurrent && (!take.ToChest ||
                    (!SaveCutItemHold.IsHolding && !owner.ChestMoveBlockedForHost(self == leaderId))) &&
                DungeonFloorChestCopies.Personal != null && DungeonFloorChestCopies.Personal.CanApply(take);

            public bool ApplyOwnTake(DungeonFloorChestTake take) =>
                IsCurrent && DungeonFloorChestCopies.Personal != null && DungeonFloorChestCopies.Personal.Apply(take);

            public bool RestoreOwnTake(DungeonFloorChestTake take, int count) =>
                IsCurrent && DungeonFloorChestCopies.Personal != null &&
                DungeonFloorChestCopies.Personal.Restore(take, count);

            public void CompleteOwnTake(DungeonFloorChestTake take)
            {
                if (IsCurrent && DungeonFloorChestCopies.Personal != null)
                    DungeonFloorChestCopies.Personal.Complete(take);
            }

            public int PlaceWithdrawn(DungeonFloorChestTake take) =>
                !IsCurrent || DungeonFloorChestCopies.Personal == null
                    ? 0 : DungeonFloorChestCopies.Personal.PlaceWithdrawn(take);

            public DungeonFloorChestDropOutcome DropOverflow(DungeonFloorChestTake take, int count)
            {
                return IsCurrent && DungeonFloorChestCopies.Personal != null
                    ? DungeonFloorChestCopies.Personal.DropOverflow(take, count)
                    : DungeonFloorChestDropOutcome.Refused;
            }

            public void NoteRevision(string floorKey, uint revision) =>
                owner.floorChestTakes.NoteRevision(floorKey, revision);

            public ulong LastSnapshotSequence(string floorKey) =>
                owner.floorChestTakes.LastSnapshotSequence(floorKey);

            public bool NoteSnapshotSequence(string floorKey, ulong sequence) =>
                owner.floorChestTakes.NoteSnapshotSequence(floorKey, sequence);

            public bool TryOrderRelay(DungeonFloorChestRelay relay, ulong holder,
                out DungeonFloorChestRelay ordered)
            {
                ordered = null;
                if (!IsCurrent || self != leaderId || relay == null || holder == 0UL ||
                    !DungeonFloorChestKey.TryParseLevel(relay.FloorKey, out int level) ||
                    !TryHolder(level, out ulong currentHolder) || currentHolder != holder ||
                    !IsOccupant(holder, level)) return false;
                ulong generation = HolderGeneration(level);
                return generation != 0UL && owner.floorChestSnapshotOrder.TryAssign(relay, holder, generation, out ordered);
            }

            public void ReportFailure(string reason) =>
                CoopMod.Logger.LogWarning("[InventorySync] " + (reason ?? "A floor chest operation needs recovery."));

            private void Send(ulong to, byte[] payload)
            {
                if (!IsCurrent || payload == null)
                {
                    if (payload == null)
                        CoopMod.Logger.LogWarning("[InventorySync] A floor chest frame could not be encoded and is not sent.");
                    return;
                }
                transport.SendInventorySyncToPeer(new CSteamID(to), payload);
            }
        }
    }
}
