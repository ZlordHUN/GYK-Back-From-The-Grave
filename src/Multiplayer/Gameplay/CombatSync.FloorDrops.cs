using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DungeonGenerator;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Floor drops (decisions 102 and 104; orchestrator note DX). A drop created on a dungeon floor is sent as combat
    // sub-type 27 to the host, which checks the creator and the reservation, records it in its floor registry and
    // relays it to that floor's other occupants only. The holder sends a verdict (23) and its drop create on the same
    // ordered channel, so the host has the verdict before a reserved drop reaches it. World drops keep sub-type 2.
    public partial class CombatSync
    {
        internal const byte SubFloorDropCreate = 27;
        // d-floor3: an occupant asks the host to replay the floor drops it lacks (the replays are sub-type 27 creates).
        internal const byte SubFloorDropReplayRequest = 29;

        internal enum FloorRegistryCollectResult : byte
        {
            NotFloorDrop = 0,
            Refused = 1,
            Collected = 2
        }

        // The host's registry of floor drops it is not on, and its record of relayed kills per floor slot.
        private readonly FloorDropRegistry floorDrops = new FloorDropRegistry();
        private readonly FloorKillRecord floorKills = new FloorKillRecord();
        // Every machine: the reserved member of each floor drop it knows (0 for a shared drop).
        private readonly Dictionary<string, ulong> floorDropReservations = new Dictionary<string, ulong>(StringComparer.Ordinal);
        // The logical floor owner survives the host leaving that floor and also identifies stale native bindings.
        private readonly Dictionary<string, int> floorDropLevels = new Dictionary<string, int>(StringComparer.Ordinal);
        // The holder: the killer and floor slot of each floor mob it has granted a death for, by the mob's unique id.
        private readonly Dictionary<long, FloorMobKiller> floorMobKillers = new Dictionary<long, FloorMobKiller>();
        // d-floor3, every machine: the floor drops this occupant has materialized, and the snapshot each was last listed in.
        private readonly FloorDropMirrorBook mirrorBook = new FloorDropMirrorBook();
        // d-floor3: the host's replay limit per member and floor, and the occupant's own request limit (one per second each).
        private readonly FloorDropReplayLimiter replayLimiter = new FloorDropReplayLimiter();
        private readonly FloorDropReplayLimiter replayRequestLimiter = new FloorDropReplayLimiter();
        // The host: the latest admitted snapshot per floor level. A registry claim's reach is measured against it.
        private readonly Dictionary<int, DungeonFloorLiveSnapshot> latestFloorSnapshots = new Dictionary<int, DungeonFloorLiveSnapshot>();

        private const int MaxFloorMobKillers = 512;

        private struct FloorMobKiller
        {
            internal ulong Killer;
            internal int SpawnerX;
            internal int SpawnerY;
            internal int Slot;
        }

        internal static ulong LocalSteamIdForFloor() => LocalSteamId();

        // Session reset: the floor state lives only as long as the shared hit state it is cleared with.
        internal void ResetFloorDropState()
        {
            floorDrops.Clear();
            floorKills.Clear();
            floorDropReservations.Clear();
            floorDropLevels.Clear();
            floorMobKillers.Clear();
            latestFloorSnapshots.Clear();
            mirrorBook.Clear();
            replayLimiter.Clear();
            replayRequestLimiter.Clear();
        }

        internal bool TryGetFloorDropReservation(string netId, out ulong reservedTo)
        {
            reservedTo = 0UL;
            return !string.IsNullOrEmpty(netId) && floorDropReservations.TryGetValue(netId, out reservedTo);
        }

        internal bool TryGetFloorDropLevel(string netId, out int level)
        {
            if (!string.IsNullOrEmpty(netId) && floorDropLevels.TryGetValue(netId, out level)) return true;
            if (!string.IsNullOrEmpty(netId) && floorDrops.TryGet(netId, out FloorDropEntry entry))
            {
                level = entry.Level;
                return true;
            }
            level = 0;
            return false;
        }

        internal bool IsFloorDropNetId(string netId) => TryGetFloorDropLevel(netId, out _);

        internal void NoteFloorDropLevel(string netId, int level)
        {
            if (!string.IsNullOrEmpty(netId) && level > 0)
                floorDropLevels[netId] = level;
        }

        internal bool IsFloorOwnedDrop(DropResGameObject drop)
        {
            if (drop == null) return false;
            bool underLoadedRoot = IsOnLoadedFloor(drop);
            string netId = GetKnownDropNetId(drop);
            return FloorDropWorldRoutePolicy.IsFloorOwned(underLoadedRoot, IsFloorDropNetId(netId));
        }

        private static bool IsCurrentAdmittedFloorOccupant(int level)
        {
            if (!DungeonFloorLiveSync.TryLoadedFloorLevel(out int loaded) || loaded != level ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(out _, out _) ||
                !TryGetSharedSessionEpoch(out ulong epoch)) return false;
            ulong actor = LocalSteamId();
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            return actor != 0UL && ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(actor, epoch)) &&
                ledger.IsOccupant(actor, level);
        }

        // The holder's own native kill (no judged verdict) names the holder (note DX). A judged death was recorded
        // already, with its attacker, so it keeps that killer. Never read from the shared-hit killer map that GrantOwnMobDeath fills.
        internal void NoteHolderFloorDeath(WorldGameObject mob)
        {
            if (mob == null || floorMobKillers.ContainsKey(mob.unique_id) || !DungeonMirrorSync.HoldsFloorMob(mob)) return;
            ulong killer = FloorMobKillRule.Killer(false, 0UL, LocalSteamId());
            if (killer == 0UL || (!floorMobKillers.ContainsKey(mob.unique_id) && floorMobKillers.Count >= MaxFloorMobKillers)) return;
            floorMobKillers[mob.unique_id] = new FloorMobKiller { Killer = killer, SpawnerX = 0, SpawnerY = 0, Slot = 0 };
        }

        // The holder names the killer of a floor mob it has just granted a death for (decision DX: the verdict's killer).
        internal void RecordFloorMobKiller(WorldGameObject mob, ulong killer, int spawnerX, int spawnerY, int slot)
        {
            if (mob == null || killer == 0UL) return;
            if (!floorMobKillers.ContainsKey(mob.unique_id) && floorMobKillers.Count >= MaxFloorMobKillers) return;
            floorMobKillers[mob.unique_id] = new FloorMobKiller { Killer = killer, SpawnerX = spawnerX, SpawnerY = spawnerY, Slot = slot };
        }

        // The host records each lethal verdict the holder relayed. A reserved drop must later name one of these killers.
        internal void RecordFloorVerdictKill(FloorHitVerdictFrame verdict)
        {
            if (!verdict.Died) return;
            floorKills.RecordKill(verdict.Level, verdict.SpawnerX, verdict.SpawnerY, verdict.Slot, verdict.Killer);
        }

        // True when this machine runs the floor the drop lies on: the drop is then a floor drop, never a world drop.
        private static bool IsOnLoadedFloor(DropResGameObject drop)
        {
            if (drop == null || !DungeonFloorLiveSync.TryLoadedFloorLevel(out _) ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor)) return false;
            return drop.transform.IsChildOf(floor.transform);
        }

        // Holder side: a floor drop this machine created is sent to the host, not broadcast. False when it cannot be described.
        private bool TryBuildFloorDropCreate(DropResGameObject drop, string netId, string itemJson, Vector3 pos,
            out FloorDropCreateFrame frame)
        {
            frame = null;
            if (!DungeonFloorLiveSync.TryLoadedFloorLevel(out int level)) return false;
            if (!DungeonRegistryState.TryCaptureFloorReference(MainGame.me.save, level, out DungeonFloorReference reference))
                return false;
            ulong reservedTo = 0UL;
            int spawnerX = 0, spawnerY = 0, slot = 0;
            if (NativeProducerAttribution.Enabled)
            {
                NativeProducerAttribution.TryGetCurrentDropSource(out string sourceId, out long sourceUniqueId);
                if (sourceUniqueId != 0L && floorMobKillers.TryGetValue(sourceUniqueId, out FloorMobKiller killer))
                {
                    reservedTo = killer.Killer;
                    spawnerX = killer.SpawnerX;
                    spawnerY = killer.SpawnerY;
                    slot = killer.Slot;
                }
            }
            frame = new FloorDropCreateFrame
            {
                Level = level,
                Reference = reference,
                ReservedTo = reservedTo,
                KillSpawnerX = spawnerX,
                KillSpawnerY = spawnerY,
                KillSlot = slot,
                ItemId = drop.res.id,
                Value = drop.res.value,
                X = pos.x,
                Y = pos.y,
                Z = pos.z,
                ZoneId = drop.zone_id ?? drop.res.drop_zone_id ?? string.Empty,
                NetId = netId,
                ItemJson = itemJson
            };
            return true;
        }

        // The host's registry takes each holder's snapshot, so a floor drop's place and reservation follow the floor.
        internal void ApplyFloorLiveDrops(DungeonFloorLiveSnapshot live, ulong holder)
        {
            if (!IsHost || live == null) return;
            var listed = new List<DungeonLiveDrop>(live.DropCount);
            for (int i = 0; i < live.DropCount; i++) listed.Add(live.GetDrop(i));
            floorDrops.ApplySnapshot(live.Level, holder, live.Sequence, listed);
            latestFloorSnapshots[live.Level] = live;
            foreach (DungeonLiveDrop drop in listed)
            {
                floorDropLevels[drop.Key] = live.Level;
                if (floorDrops.TryGet(drop.Key, out FloorDropEntry entry) && entry.Level == live.Level)
                {
                    // d-floor3: a known reservation stands. A snapshot's 0 never lowers it (FloorDropReservationRule.KeepKnown).
                    floorDropReservations.TryGetValue(drop.Key, out ulong known);
                    floorDropReservations[drop.Key] = FloorDropReservationRule.KeepKnown(known, drop.ReservedTo);
                }
            }
        }

        // P2D-S10, host only. A floor nobody occupies keeps no floor drop memory. Its native drops died with its unload (the
        // game marks them collected and sends no collect), so the registry, the level map, the reservations and the latest
        // snapshot of an empty floor would otherwise count against the registry's caps for the rest of the session, until a
        // new floor drop was refused and a member's drop could not be claimed. Occupancy is the host's own ledger (an approved
        // entry already counts), and the floor this machine has loaded is kept until its occupancy catches up. A claim or a
        // collect on a forgotten drop finds no registry entry and is refused. Floor-kill verifier rows share the same
        // empty-floor proof and loaded-floor protection so they cannot outlive the floor drops they authorize. Returns
        // how many rows were forgotten.
        internal int ForgetUnoccupiedFloorDrops(DungeonOccupancyLedger ledger)
        {
            if (!IsHost || ledger == null || !TryGetSharedSessionEpoch(out _)) return 0;
            if (floorDrops.Count == 0 && floorDropLevels.Count == 0 && floorDropReservations.Count == 0 &&
                latestFloorSnapshots.Count == 0 && floorKills.Count == 0) return 0;
            List<int> levels = FloorDropForgetRule.UnoccupiedLevels(
                FloorDropForgetRule.KnownLevels(floorDrops, floorDropLevels, latestFloorSnapshots, floorKills),
                level => ledger.Count(level) > 0, OnLoadedFloor);
            if (levels.Count == 0) return 0;
            FloorDropForgetResult forgotten = FloorDropForgetRule.Forget(levels, floorDrops, floorDropLevels,
                floorDropReservations, latestFloorSnapshots, floorKills);
            if (forgotten.Total > 0)
                CoopMod.Logger.LogInfo($"{LogPrefix} Forgot floor drops of unoccupied floor(s) {string.Join(",", levels)}: " +
                    $"{forgotten.Entries} registry, {forgotten.Levels} level, {forgotten.Reservations} reservation, " +
                    $"{forgotten.Snapshots} snapshot, {forgotten.KillRecords} floor-kill verifier.");
            return forgotten.Total;
        }

        // Host: a claim on a floor drop the host is not on (note DX). The drop comes from the registry, the claimant must
        // be an admitted occupant of its floor, and its reach is measured against the latest snapshot with the 960 bound.
        // The claim table decides the grant (a reservation refuses others). The request's own position is never read.
        internal bool TryGrantFloorRegistryClaim(CSteamID requester, ulong attempt, IList<string> ids, string itemId,
            int value, object requesterLifetime)
            => TryGrantFloorRegistryClaim(requester, attempt, ids, itemId, value, requesterLifetime, 0, int.MaxValue);

        // d-wgo7a: the same grant for a count (0 is the whole stack). The count is checked by the claim table against the
        // registry's value and the claimant's capacity; the reservation gate applies to a partial claim as to a whole one.
        internal bool TryGrantFloorRegistryClaim(CSteamID requester, ulong attempt, IList<string> ids, string itemId,
            int value, object requesterLifetime, int count, int capacity)
        {
            if (!IsHost || ids == null || ids.Count == 0 || attempt == 0UL || !TryGetSharedSessionEpoch(out ulong epoch))
                return false;
            bool usableHostFloorBinding = false;
            FloorDropEntry entry = null;
            for (int i = 0; i < ids.Count; i++)
            {
                bool bindingPresent = dropsByNetId.TryGetValue(ids[i], out DropResGameObject nativeDrop);
                bool bindingUsable = bindingPresent && IsUsableDrop(nativeDrop);
                bool knownFloorDrop = TryGetFloorDropLevel(ids[i], out int ownerLevel);
                bool currentFloorMatches = knownFloorDrop &&
                    DungeonFloorLiveSync.TryLoadedFloorLevel(out int loadedLevel) && loadedLevel == ownerLevel;
                bool belowCurrentFloor = bindingUsable && currentFloorMatches && IsOnLoadedFloor(nativeDrop);
                usableHostFloorBinding |= FloorDropWorldRoutePolicy.MayUseNativeHostFloorBinding(
                    bindingPresent, bindingUsable, knownFloorDrop, currentFloorMatches, belowCurrentFloor);
                if (entry == null && floorDrops.TryGet(ids[i], out FloorDropEntry found)) entry = found;
            }
            if (!FloorClaimRoute.UsesRegistry(usableHostFloorBinding, entry != null) ||
                entry.ItemId != itemId || entry.Value != value)
                return false;
            ulong who = requester.m_SteamID;
            if (!IsDropClaimRequesterLifetimeCurrent(who, requesterLifetime)) return false;
            // d-wgo7c: a reserved floor drop is the killer's, whole or partial (decision 104; FloorDropReservedGate.MayTake).
            for (int i = 0; i < ids.Count; i++)
            {
                if (floorDropReservations.TryGetValue(ids[i], out ulong reservedTo) && !FloorDropReservedGate.MayTake(reservedTo, who))
                    return false;
            }
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            if (!ledger.IsOccupant(who, entry.Level) || !ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(who, epoch)))
                return false;
            if (!latestFloorSnapshots.TryGetValue(entry.Level, out DungeonFloorLiveSnapshot snapshot)) return false;
            bool located = FloorClaimReach.TryFindOccupant(snapshot, who, out int ox, out int oy);
            if (!FloorClaimReach.Admits(located, ox, oy, true, entry.X, entry.Y))
            {
                LogDropClaimOutOfReach(who);
                return false;
            }
            DropClaimTable book = hostDropClaims;
            if (book == null) return false;
            DropClaimOutcome outcome = book.TryBegin(who, ids, itemId, value, entry.X, entry.Y, 0f, Time.realtimeSinceStartup, attempt,
                count, capacity);
            if (outcome != DropClaimOutcome.Granted && outcome != DropClaimOutcome.DuplicateOfOwnClaim) return false;
            SendDropClaimResult(requester, attempt, ids, true, requesterLifetime);
            return true;
        }

        // Host: a collect of a registry drop. The collector must hold the live grant for it, for the item and value
        // the registry names. A granted collect takes the drop out of the registry and tombstones its claim. The
        // collect frame itself reaches the floor's machines as it always has, and each removes its own copy by net id.
        // True when this collect was a registry drop's, whatever the outcome, so the world path does not also run.
        internal FloorRegistryCollectResult TryCompleteFloorRegistryCollect(CSteamID sender, string netId,
            string itemId, int value)
        {
            if (!IsHost || string.IsNullOrEmpty(netId) || !IsFloorDropNetId(netId))
                return FloorRegistryCollectResult.NotFloorDrop;
            if (!floorDrops.TryGet(netId, out FloorDropEntry entry))
                return FloorRegistryCollectResult.Refused;
            if (!TryGetSharedSessionEpoch(out ulong epoch) ||
                !DungeonOccupancyLedger.Shared.IsAdmitted(new DungeonOccupancyLedger.Actor(sender.m_SteamID, epoch)) ||
                !DungeonOccupancyLedger.Shared.IsOccupant(sender.m_SteamID, entry.Level))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused floor drop collect from a non-occupant (net_id='{netId}', level={entry.Level}).");
                return FloorRegistryCollectResult.Refused;
            }
            DropClaimTable book = hostDropClaims;
            var ids = new List<string> { netId };
            if (book == null || !book.TryGetLiveClaimIdentity(ids, out ulong grantedTo, out string claimItemId, out int claimValue) ||
                claimItemId != itemId || claimValue != value ||
                entry.ItemId != itemId || entry.Value != value ||
                !floorDrops.TryCollect(netId, sender.m_SteamID, grantedTo, itemId, value))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused a floor drop collect from {sender}: no matching live grant (net_id='{netId}', item='{itemId}')");
                return FloorRegistryCollectResult.Refused;
            }
            book.CancelAndTombstone(ids, Time.realtimeSinceStartup);
            floorDropReservations.Remove(netId);
            floorDropLevels.Remove(netId);
            return FloorRegistryCollectResult.Collected;
        }

        private bool TryApplyFloorDropCollectAtMember(CSteamID sender, string netId, string itemId, int value)
        {
            if (!IsFloorDropNetId(netId)) return false;
            if (!SteamP2PManager.IsExactCurrentLobbyOwner(sender) ||
                !TryGetFloorDropLevel(netId, out int level) || !IsCurrentAdmittedFloorOccupant(level)) return true;
            dropsByNetId.TryGetValue(netId, out DropResGameObject drop);
            if (IsUsableDrop(drop) &&
                (!string.Equals(drop.res.id, itemId, StringComparison.Ordinal) || drop.res.value != value)) return true;
            RemoveTrackedDrop(netId, drop);
            if (IsUsableDrop(drop)) FinalizeDropRemoval(drop, true);
            floorDropReservations.Remove(netId);
            floorDropLevels.Remove(netId);
            mirrorBook.ForgetMaterialized(level, netId);
            return true;
        }

        private void SendFloorDropCollectEvent(string netId, string itemId, int value, float x, float y, float z, int level)
        {
            if (!IsSyncEnabled || !IsOnline) return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                (IsHost ? session.LocalActorSteamId != LocalSteamId() : !IsCurrentAdmittedFloorOccupant(level))) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            byte[] body;
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubDropCollect);
                writer.Write(sequence);
                writer.Write(itemId ?? string.Empty);
                writer.Write(value);
                writer.Write(x);
                writer.Write(y);
                writer.Write(z);
                writer.Write(netId ?? string.Empty);
                writer.Flush();
                body = stream.ToArray();
            }
            if (IsHost)
            {
                foreach (ulong recipient in DungeonFloorLiveRelay.Recipients(
                    DungeonOccupancyLedger.Shared.OccupantsOf(level), LocalSteamId(),
                    session.HostSteamId))
                    transport.SendCombatSyncToPeer(new CSteamID(recipient), body,
                        () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
            else
            {
                transport.SendCombatSyncToHost(body,
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        // d-wgo7c: the floor a partial collect is relayed on: the loaded floor of a drop this machine holds, or the registry's
        // floor on the host. False for a drop that is on no floor, so the caller broadcasts it as a whole collect is.
        private bool TryFloorLevelOfPartial(string netId, DropResGameObject drop, out int level)
        {
            level = 0;
            if (drop != null && IsFloorOwnedDrop(drop) && TryGetFloorDropLevel(netId, out level)) return true;
            if (TryGetFloorDropLevel(netId, out level))
            {
                return true;
            }
            return false;
        }

        // d-wgo7c: a floor drop's partial collect reaches the host and the floor's occupants only, through the floor relay as
        // sub-type 27 does. The winner names the host and each occupant but itself. True when the drop is a floor drop.
        private bool TryRelayFloorPartialCollect(string netId, DropResGameObject drop, byte[] frame, object sequenceOperation)
        {
            if (!TryFloorLevelOfPartial(netId, drop, out int level)) return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) || session == null)
                return true;
            ulong local = LocalSteamId();
            if (!IsHost) transport.SendCombatSyncToHost(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
            foreach (ulong recipient in FloorPartialRelayRule.Recipients(DungeonOccupancyLedger.Shared.OccupantsOf(level), local,
                session.HostSteamId))
                transport.SendCombatSyncToPeer(new CSteamID(recipient), frame, () => IsSyncSequenceOperationCurrent(sequenceOperation));
            return true;
        }

        // d-wgo7c: the host's arbitration of a partial collect of a floor drop it keeps in its registry (decision 102). The
        // entry and the grant are checked first and then both are settled, so they never disagree.
        private void TryHostRegistryPartialCollect(ulong winner, ulong attempt, IList<string> ids, string itemId, int taken, int remaining)
        {
            DropClaimTable book = hostDropClaims;
            if (book == null || ids == null || ids.Count == 0 || !floorDrops.TryGet(ids[0], out FloorDropEntry entry) ||
                entry.ItemId != itemId || (long)taken + remaining != entry.Value) return;
            if (!book.IsPartialGrantOf(winner, attempt, ids, taken) ||
                !book.TryPartialRemainderOf(winner, attempt, ids, taken, out int grantRemainder) || grantRemainder != remaining) return;
            if (!floorDrops.TryPartialCollect(ids[0], winner, winner, itemId, taken, remaining)) return;
            book.ConsumePartialGrant(winner, attempt, ids, taken);
        }

        // The host's registry entry for a floor drop it is not on, or null.
        internal bool TryGetFloorDropEntry(string netId, out FloorDropEntry entry) => floorDrops.TryGet(netId, out entry);

        internal void SendFloorDropCreate(FloorDropCreateFrame frame)
        {
            if (!IsSyncEnabled || !IsOnline || frame == null) return;
            if (!FloorDropFrameCodec.TryEncode(frame, out byte[] body)) return;
            if (IsHost)
            {
                RouteFloorDropCreate(LocalSteamId(), frame);
                return;
            }
            SendSharedFrame(SubFloorDropCreate, body, toHost: true);
        }

        // Sub-type 27 from any peer. A member sends its own floor drops to the host. The host relays a floor drop
        // only from the floor's holder, and a member takes one only from the host.
        private void HandleFloorDropCreate(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorDropFrameCodec.TryDecode(body, out FloorDropCreateFrame frame)) return;
            if (IsHost)
                RouteFloorDropCreate(senderID.m_SteamID, frame);
            else
                AcceptRelayedFloorDrop(senderID, frame);
        }

        // The host's rule for a floor drop: the sender is the floor's holder, the reference is the host's own, the
        // reservation is supported (decision DX), and then the drop is registered and relayed to the other occupants.
        private void RouteFloorDropCreate(ulong sender, FloorDropCreateFrame frame)
        {
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch)) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong host = LocalSteamId();
            bool creatorIsHolder = ledger.TryGetHolder(frame.Level, host, out ulong holder) && holder == sender;
            bool occupantOwns = ledger.IsOccupant(sender, frame.Level) && ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(sender, epoch));
            bool referenceMatches = MainGame.me?.save != null &&
                DungeonRegistryState.TryCaptureFloorReference(MainGame.me.save, frame.Level, out DungeonFloorReference canonical) &&
                canonical.Equals(frame.Reference);
            if (!occupantOwns || !referenceMatches)
            {
                LogFloorDropRefusal(sender, frame, "not an occupant on that floor, or a different floor reference");
                return;
            }
            // A drop id names the one machine that may produce it. The world create refuses an id minted in another
            // account's name (DropCreateAdmission.Decide); the floor create does the same before anything is
            // registered, so a member cannot take another member's next id and have the host spawn it there.
            if (!DropCreateAdmission.NamesSender(frame.NetId, sender))
            {
                LogFloorDropRefusal(sender, frame, "the drop id names another producer");
                return;
            }
            bool named = frame.ReservedTo != 0UL &&
                floorKills.NamesKiller(frame.Level, frame.KillSpawnerX, frame.KillSpawnerY, frame.KillSlot, frame.ReservedTo);
            FloorDropReservationVerdict verdict = FloorDropReservationRule.Decide(creatorIsHolder, sender, frame.ReservedTo, named);
            if (!FloorDropReservationRule.IsAdmitted(verdict))
            {
                LogFloorDropRefusal(sender, frame, "reservation " + verdict);
                return;
            }
            var admitted = new FloorDropEntry(frame.NetId ?? string.Empty, frame.Level, frame.ItemId,
                frame.Value, (int)Math.Round(frame.X), (int)Math.Round(frame.Y), frame.ReservedTo) { Source = frame };
            if (string.IsNullOrEmpty(frame.NetId) || !floorDrops.Admit(admitted))
            {
                return;
            }
            floorDropLevels[frame.NetId] = frame.Level;
            // d-floor3 fix round: a drop over the item JSON budget stays known, but no late arrival can be sent its item.
            if (admitted.JsonWithheld)
                CoopMod.Logger.LogWarning($"{LogPrefix} Floor drop '{frame.NetId}' on level {frame.Level} kept without its item JSON: over the registry byte budget, so it is not replayed.");
            floorDropReservations[frame.NetId] = frame.ReservedTo;
            hostDropClaims?.ReserveDrop(frame.NetId, frame.ReservedTo);
            // The host's own copy, when the host stands on this floor and did not create the drop itself.
            if (sender != host && ledger.IsOccupant(host, frame.Level) && OnLoadedFloor(frame.Level))
                TryCreateFloorDropLocally(frame);
            if (!FloorDropFrameCodec.TryEncode(frame, out byte[] body)) return;
            foreach (ulong recipient in DungeonFloorLiveRelay.Recipients(ledger.OccupantsOf(frame.Level), sender, host))
                SendSharedFrameTo(new CSteamID(recipient), SubFloorDropCreate, body);
        }

        // A member's rule for a relayed floor drop: only from the host, only while this machine stands on that floor.
        private void AcceptRelayedFloorDrop(CSteamID sender, FloorDropCreateFrame frame)
        {
            if (!SteamP2PManager.IsExactCurrentLobbyOwner(sender)) return;
            if (!TryGetSharedSessionEpoch(out ulong epoch)) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong local = LocalSteamId();
            bool onFloor = ledger.IsOccupant(local, frame.Level) &&
                DungeonFloorLiveSync.TryLoadedFloorLevel(out int loaded) && loaded == frame.Level;
            if (!onFloor || string.IsNullOrEmpty(frame.NetId)) return;
            floorDropLevels[frame.NetId] = frame.Level;
            floorDropReservations.TryGetValue(frame.NetId, out ulong known);
            floorDropReservations[frame.NetId] = FloorDropReservationRule.KeepKnown(known, frame.ReservedTo);
            // d-floor3: a key is created once. A key this machine already holds, or already materialized, is not created again.
            bool held = dropsByNetId.TryGetValue(frame.NetId, out DropResGameObject existing) && IsUsableDrop(existing);
            if (FloorDropWorldRoutePolicy.MayReplay(held))
            {
                mirrorBook.ForgetMaterialized(frame.Level, frame.NetId);
                if (TryCreateFloorDropLocally(frame)) held = true;
            }
            if (held) mirrorBook.MarkMaterialized(frame.Level, frame.NetId);
            CoopMod.Logger.LogDebug($"{LogPrefix} Floor drop '{frame.ItemId}' on level {frame.Level} reserved to {frame.ReservedTo} (session {epoch}).");
        }

        // d-floor3. An occupant's admitted snapshot, from the holder. Counts follow it, a key a newer snapshot no longer lists
        // is removed here, and a listed key this machine lacks is asked for from the host, at most once per floor per second.
        // The holder never mirrors its own floor (holder == local), and a machine not on the floor changes nothing.
        internal void ReconcileFloorMirror(DungeonFloorLiveSnapshot live, ulong holder, ulong local)
        {
            if (IsHost || live == null || holder == 0UL || local == 0UL || holder == local) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            if (!ledger.IsOccupant(local, live.Level) || !DungeonFloorLiveSync.TryLoadedFloorLevel(out int loaded) || loaded != live.Level)
                return;
            var listed = new List<DungeonLiveDrop>(live.DropCount);
            for (int i = 0; i < live.DropCount; i++) listed.Add(live.GetDrop(i));
            FloorDropMirrorBook.Plan plan = mirrorBook.Apply(live.Level, holder, live.Sequence, listed, LocalFloorDropValue);
            if (plan.Refused)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Left a floor snapshot unreconciled: it lists one drop key twice (level {live.Level}).");
                return;
            }
            foreach (FloorDropMirrorBook.CountChange change in plan.Counts)
            {
                if (!dropsByNetId.TryGetValue(change.Key, out DropResGameObject drop) || !IsUsableDrop(drop)) continue;
                if (change.Count > 0 && change.Count < drop.res.value) ReducePartialDrop(drop, drop.res.value - change.Count);
            }
            foreach (DungeonLiveDrop listedDrop in listed)
            {
                bool bindingUsable = dropsByNetId.TryGetValue(listedDrop.Key, out DropResGameObject current) && IsUsableDrop(current);
                if (!bindingUsable) mirrorBook.ForgetMaterialized(live.Level, listedDrop.Key);
            }
            foreach (string key in plan.Removals)
            {
                if (dropsByNetId.TryGetValue(key, out DropResGameObject gone)) RemoveMirroredDrop(key, gone);
            }
            List<string> missing = mirrorBook.Missing(live.Level, listed,
                key => dropsByNetId.TryGetValue(key, out DropResGameObject current) && IsUsableDrop(current));
            if (missing.Count > 0 && replayRequestLimiter.TryAdmit(local, live.Level, Time.realtimeSinceStartup))
                SendFloorDropReplayRequest(live.Level, missing);
        }

        // d-floor3: a floor this machine has left takes its materialized keys with it (its drops are native and go with the floor).
        internal void ForgetFloorMirrorsNotOccupied(ulong local)
        {
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            mirrorBook.ForgetLevelsNotOccupied(level => ledger.IsOccupant(local, level));
        }

        private int? LocalFloorDropValue(string key)
        {
            if (!dropsByNetId.TryGetValue(key, out DropResGameObject drop) || !IsUsableDrop(drop)) return null;
            return drop.res.value;
        }

        // A mirrored drop the holder no longer lists is removed on this machine only: never broadcast, and its claim state goes with it.
        private void RemoveMirroredDrop(string netId, DropResGameObject drop)
        {
            bool wasApplying = IsApplyingRemoteDrop;
            IsApplyingRemoteDrop = true;
            try
            {
                RemoveTrackedDrop(netId, drop);
                FinalizeDropRemoval(drop, true);
            }
            finally
            {
                IsApplyingRemoteDrop = wasApplying;
            }
            floorDropReservations.Remove(netId);
            floorDropLevels.Remove(netId);
        }

        private void SendFloorDropReplayRequest(int level, IList<string> keys)
        {
            if (!IsSyncEnabled || !IsOnline || IsHost) return;
            if (!FloorDropReplayRequestCodec.TryEncode(level, keys, out byte[] body)) return;
            SendSharedFrame(SubFloorDropReplayRequest, body, toHost: true);
        }

        // d-floor3, host only. An admitted occupant of the floor (never the host, never a non-occupant) gets the named floor drops
        // it lacks, each as a sub-type 27 create with its admitted item JSON. Rate-limited per member and floor.
        private void HandleFloorDropReplayRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            bool bodyValid = FloorDropReplayRequestCodec.TryDecode(body, out int level, out List<string> keys);
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch)) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong sender = senderID.m_SteamID;
            FloorDropReplayRefusal refusal = FloorDropReplayRule.Decide(IsHost, bodyValid, sender, LocalSteamId(),
                bodyValid && ledger.IsOccupant(sender, level), ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(sender, epoch)));
            if (refusal != FloorDropReplayRefusal.None)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} Refused a floor drop replay request from {senderID}: {refusal}");
                return;
            }
            if (!replayLimiter.TryAdmit(sender, level, Time.realtimeSinceStartup)) return;
            foreach (FloorDropEntry entry in FloorDropReplayRule.Select(floorDrops, level, keys))
            {
                FloorDropCreateFrame source = entry.Source;
                var replay = new FloorDropCreateFrame
                {
                    Level = source.Level, Reference = source.Reference, ReservedTo = entry.ReservedTo,
                    KillSpawnerX = source.KillSpawnerX, KillSpawnerY = source.KillSpawnerY, KillSlot = source.KillSlot,
                    ItemId = source.ItemId, Value = source.Value, X = source.X, Y = source.Y, Z = source.Z,
                    ZoneId = source.ZoneId, NetId = source.NetId, ItemJson = source.ItemJson
                };
                if (FloorDropFrameCodec.TryEncode(replay, out byte[] createBody))
                    SendSharedFrameTo(senderID, SubFloorDropCreate, createBody);
            }
        }

        private static bool OnLoadedFloor(int level) =>
            DungeonFloorLiveSync.TryLoadedFloorLevel(out int loaded) && loaded == level &&
            DungeonFloorRootAccess.TryGetCurrentRoot(out _, out _);

        // Creates a relayed floor drop natively, under this machine's own floor root, with the same item checks a world
        // drop create passes. Nothing is broadcast: the drop is created while IsApplyingRemoteDrop is set.
        private bool TryCreateFloorDropLocally(FloorDropCreateFrame frame)
        {
            if (frame == null || frame.Value <= 0) return false;
            if (!DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                !IsCurrentAdmittedFloorOccupant(frame.Level) || !EnsureDropIdentityLifetimeCurrent()) return false;
            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            object lease = dropIdentityLease;
            if (lifetime == null || lease == null || !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope scope)) return false;
            DropResGameObject stale = null;
            if (lifetime.TryGetBindingIncludingDestroyed(frame.NetId, out DropResGameObject prior, out _))
            {
                if (IsUsableDrop(prior)) return true;
                stale = prior;
            }
            bool retired = removedDropNetIds.Contains(frame.NetId);
            bool hasDestroyedBinding = !ReferenceEquals(stale, null);
            if (hasDestroyedBinding && !FloorDropWorldRoutePolicy.MayReplaceDestroyedMirror(
                    authenticatedHostReplay: true, currentFloorOccupant: true,
                    exactDestroyedBinding: true, identityRetired: retired)) return false;
            if (!hasDestroyedBinding && (retired || lifetime.HasSeenNetId(frame.NetId))) return false;
            if (!TryDeserializeDropItem(frame.ItemJson, frame.ItemId, frame.Value, out Item item)) return false;
            if (!DropItemClaimPolicy.TryAdmitForWorld(item, out string landedId, out _)) return false;
            if (!DropItemClaimPolicy.TryMatch(frame.ItemJson, item, out _)) return false;
            if (!DropItemClaimPolicy.TryCaptureDropTopology(item, out DropItemClaimPolicy.DropTopologySnapshot admittedTopology, out _))
                return false;
            bool landsReplaced = !string.Equals(landedId, item.id, StringComparison.Ordinal);
            DropItemClaimPolicy.DropTopologySnapshot expectedLanding = landsReplaced
                ? DropItemClaimPolicy.ReplacementLanding(landedId, item.value) : admittedTopology;
            IsApplyingRemoteDrop = true;
            try
            {
                DropResGameObject created = DropResGameObject.Drop(new Vector3(frame.X, frame.Y, frame.Z), item,
                    floor.transform, Direction.None, 1f, -1, true, true);
                if (created == null || !DropItemClaimPolicy.IsCreatedDropVerified(expectedLanding, created.res, out _)) return false;
                created.zone_id = frame.ZoneId ?? string.Empty;
                // Registered through the drop identity lifetime, as a world create is. The lifetime owns the net id map
                // (dropsByNetId is swapped to it), so no direct insert. A registration refused after the native create
                // leaves that copy unregistered, the same as a refused world create.
                bool registered = !hasDestroyedBinding
                    ? TryRegisterDropOnLifetime(frame.NetId, created, lifetime, lease, scope)
                    : TryReplaceDestroyedDropOnLifetime(frame.NetId, stale, created, lifetime, lease, scope);
                if (registered) floorDropLevels[frame.NetId] = frame.Level;
                return registered;
            }
            finally
            {
                IsApplyingRemoteDrop = false;
            }
        }

        private void LogFloorDropRefusal(ulong sender, FloorDropCreateFrame frame, string reason)
        {
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused floor DropCreate from {sender}: {reason} (level {frame.Level}, item='{frame.ItemId}')");
        }
    }
}
