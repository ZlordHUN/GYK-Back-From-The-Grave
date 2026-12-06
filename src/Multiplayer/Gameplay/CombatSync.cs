using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync : SyncBehaviour
    {
        public static CombatSync Instance => GetInstance<CombatSync>();

        // Version 2 (protocol revision 66): the death animation carries a
        // binding block and the object-death decision carries the host
        // revision. A version 1 peer refuses these frames, rather than
        // misreading them.
        private const byte PayloadVersion = 2;
        private const float DropDuplicateDistance = 3f;
        private const float DropFallbackMatchDistance = 12f;
        private const float BodyDropMatchDistance = 64f;
        private const float DropCreateBroadcastRememberSeconds = 8f;
        private const float DropCollectRememberSeconds = 1f;
        private const int MaxDropItemJsonLength = 262144;
        private const string SharedCemeteryShovelId = SharedGerryShovelGrantPolicy.ItemId;

        // Per-character native receipt for the shared Gerry shovel adapter. It
        // is the actor's entitlement, so dropping, selling or consuming the
        // shovel never recreates it; a legacy character that already holds the
        // item without this receipt adopts it instead of receiving a second one.
        private const string SharedCemeteryShovelReceiptId = SharedGerryShovelGrantPolicy.ReceiptId;

        private readonly WgoFieldUpdateQueue pendingHpUpdates =
            new WgoFieldUpdateQueue(WgoFieldUpdatePolicy.MaxPendingUpdates);
        private readonly WgoFieldUpdateQueue pendingDurabilityUpdates =
            new WgoFieldUpdateQueue(WgoFieldUpdatePolicy.MaxPendingUpdates);
        private readonly WgoFieldUpdateQueue pendingProgressUpdates =
            new WgoFieldUpdateQueue(WgoFieldUpdatePolicy.MaxPendingUpdates);
        private readonly List<WgoFieldUpdate> wgoFieldBatchBuffer =
            new List<WgoFieldUpdate>(WgoFieldUpdatePolicy.MaxUpdatesPerBatch);
        private readonly Dictionary<int, float> recentDropCreateBroadcasts = new Dictionary<int, float>();
        private readonly Dictionary<int, float> recentDropCollectBroadcasts = new Dictionary<int, float>();
        private readonly Dictionary<int, Vector3> lastDropPositions = new Dictionary<int, Vector3>();
        private Dictionary<string, DropResGameObject> dropsByNetId = new Dictionary<string, DropResGameObject>(StringComparer.Ordinal);
        private Dictionary<string, AuthenticatedHostDropCreateProof> authenticatedHostDropCreates =
            new Dictionary<string, AuthenticatedHostDropCreateProof>(StringComparer.Ordinal);
        private HashSet<string> removedDropNetIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<long> pendingDeathWgos = new HashSet<long>();
        private DropIdentityLifetimeState<DropResGameObject> dropIdentityLifetime;
        private object dropIdentityLease;
        private DropIdentitySessionState dropIdentitySessionState;
        private float lastHpFlushTime;
        private float lastDropPositionSyncTime;
        private static readonly SuppressionWindow dropCreateSuppression = new SuppressionWindow();
        private static readonly SuppressionWindow remoteDestroyApplication = new SuppressionWindow();

        private sealed class AuthenticatedHostDropCreateProof
        {
            internal CombatSync Combat;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal ReliableTransport Reliable;
            internal SteamLobbyManager Lobby;
            internal ActorOperationSessionBinding Session;
            internal object ReliablePeerLifetime;
            internal object SubscriptionCycle;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal DropsList DropList;
            internal List<DropResGameObject> DropObjects;
            internal DropResGameObject Target;
            internal object RegistrationToken;
        }

        private sealed class DropIdentitySessionState
        {
            internal readonly Dictionary<string, AuthenticatedHostDropCreateProof> HostCreates =
                new Dictionary<string, AuthenticatedHostDropCreateProof>(StringComparer.Ordinal);
            // Net ids of the creates this machine has announced to the host
            // and the host has not ruled on yet. It lives with the host proofs
            // so it follows the same session state.
            internal readonly HashSet<string> AnnouncedCreates = new HashSet<string>(StringComparer.Ordinal);
            internal readonly DropClaimRuntimeState Claims = new DropClaimRuntimeState();
        }

        public static bool IsApplyingRemoteDrop { get; private set; }
        internal static bool IsApplyingRemoteState { get; private set; }
        // A drop-creation notice must stay quiet while a remote drop is being
        // applied, while a local spawn is being registered as network-owned,
        // and while a remote-applied destroy runs vanilla's inventory drop
        // cascade: in that last case any drop that still appears is a local
        // replica of a drop the initiator already spawned and announced.
        public static bool IsDropCreateBroadcastSuppressed => dropCreateSuppression.IsActive || IsApplyingRemoteDrop || remoteDestroyApplication.IsActive;

        internal const byte SubWgoHpChange = 0;
        internal const byte SubWgoDeath = 1;
        internal const byte SubDropCreate = 2;
        internal const byte SubDropCollect = 3;
        internal const byte SubWgoDurabilityChange = 4;
        internal const byte SubWgoProgressChange = 5;
        internal const byte SubWgoHitReaction = 6;
        internal const byte SubWgoDeathAnimation = 7;
        internal const byte SubDropPosition = 8;
        internal const byte SubMobTarget = 9;

        protected override string LogPrefix => "[CombatSync]";

        // A receiver logs at most this many refused sub-types while sync is
        // on, so a peer sending them cannot turn the refusals into a log flood.
        private const int MaxRefusedSubTypeWarnings = 16;
        private int refusedSubTypeWarnings;
        // A member's health update refused for being above its target's
        // maximum is logged at most this many times while sync is on.
        private const int MaxRefusedHpWarnings = 16;
        private int refusedHpWarnings;

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCombatSyncReceived -= OnCombatSyncReceived;
                SteamP2PManager.Instance.OnCombatSyncReceived += OnCombatSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCombatSyncReceived -= OnCombatSyncReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            refusedSubTypeWarnings = 0;
            refusedHpWarnings = 0;
            ResetDropCollectAdmissionWarnings();
            ResetDropCreateAdmissionWarnings();
            ResetDropMovementWarnings();
            ResetDropProducerGateWarnings();
            ResetFloorDropState();
            FloorRegistryClaim = TryGrantFloorRegistryClaim;
            FloorPartialRelay = TryRelayFloorPartialCollect;
            FloorRegistryPartialCollect = TryHostRegistryPartialCollect;
            FloorHolderDeathNote = NoteHolderFloorDeath;
            TryAcquireDropIdentityLifetime();
            PickupHoldEnabled();
            ClearRemoteDeaths();
            combatReachLines.Clear();
            EndCombatReachCalibration();
            ResetCarryDropBindings();
            ResetMobTargets();
            acceptedAwardDrop = null;
            acceptedAwardPlayer = null;
            pendingHpUpdates.Clear();
            pendingDurabilityUpdates.Clear();
            pendingProgressUpdates.Clear();
            pendingDeathWgos.Clear();
            recentDropCreateBroadcasts.Clear();
            ClearAnnouncedDropCreates();
            recentDropCollectBroadcasts.Clear();
            lastDropPositions.Clear();
            IsApplyingRemoteDrop = false;
            IsApplyingRemoteState = false;
            dropCreateSuppression.Reset();
            remoteDestroyApplication.Reset();
            lastHpFlushTime = 0f;
            lastDropPositionSyncTime = 0f;
        }

        protected override void OnSyncDisabled()
        {
            refusedSubTypeWarnings = 0;
            refusedHpWarnings = 0;
            ResetDropCollectAdmissionWarnings();
            ResetDropCreateAdmissionWarnings();
            ResetDropMovementWarnings();
            ResetDropProducerGateWarnings();
            ReleaseDropIdentityLifetime();
            PickupHoldDisabled();
            ClearRemoteDeaths();
            combatReachLines.Clear();
            EndCombatReachCalibration();
            ResetCarryDropBindings();
            ResetMobTargets();
            acceptedAwardDrop = null;
            acceptedAwardPlayer = null;
            pendingHpUpdates.Clear();
            pendingDurabilityUpdates.Clear();
            pendingProgressUpdates.Clear();
            pendingDeathWgos.Clear();
            recentDropCreateBroadcasts.Clear();
            ClearAnnouncedDropCreates();
            recentDropCollectBroadcasts.Clear();
            lastDropPositions.Clear();
            IsApplyingRemoteDrop = false;
            IsApplyingRemoteState = false;
            dropCreateSuppression.Reset();
            remoteDestroyApplication.Reset();
            lastDropPositionSyncTime = 0f;
        }

        internal static void PushDropCreateSuppression()
        {
            dropCreateSuppression.Enter();
        }

        internal static void PopDropCreateSuppression()
        {
            dropCreateSuppression.Exit();
        }

        // Wraps the replica-side DestroyMe() call while applying a remote
        // destruction notice. Vanilla runs the object's inventory drop
        // cascade inside DestroyMe(), and the initiator already spawned and
        // broadcast each of those drops. Keeping this window open makes the
        // patch layer skip those cascade spawns outright and hold any
        // surviving one off the network, so the replicated DropCreate events
        // stay the only copy of the drop set.
        internal static void PushRemoteDestroyApplication()
        {
            remoteDestroyApplication.Enter();
        }

        internal static void PopRemoteDestroyApplication()
        {
            remoteDestroyApplication.Exit();
        }

        internal static bool IsApplyingRemoteDestroyApplication => remoteDestroyApplication.IsActive;

        internal void NotifyLocalDropCreated(DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || IsDropCreateBroadcastSuppressed) return;
            if (!IsOnline) return;
            if (drop == null || drop.res == null || string.IsNullOrEmpty(drop.res.id)) return;
            if (drop.res.is_tech_point) return;

            // Only a drop bound to the operation that produced it is announced.
            // An unattributed one is withheld before anything is reserved for
            // it: no id, no serialization, no frame (see MayAnnounceLocalDrop).
            if (!MayAnnounceLocalDrop(drop)) return;

            if (!NativeItemStateBoundary.TrySerialize(drop.res,
                    ItemOwnershipContext.CampaignWorldState, out string itemJson, out string error))
            {
                CoopMod.Logger.LogWarning("[CombatSync] Drop capture refused: " + error);
                return;
            }

            PruneDropCreateBroadcasts();

            int instanceId = drop.GetInstanceID();
            if (recentDropCreateBroadcasts.ContainsKey(instanceId))
                return;

            string netId = EnsureDropNetId(drop);
            if (!IsValidDropNetId(netId))
                return;
            FirstBurialCertificateDrop.MarkCreated(drop.res);
            recentDropCreateBroadcasts[instanceId] = Time.realtimeSinceStartup;
            Vector3 pos = GetDropPosition(drop);
            lastDropPositions[instanceId] = pos;
            // A drop on a floor this machine runs reaches that floor's occupants only, through the host (decision
            // DX). It is never broadcast, and a floor drop that cannot be described is withheld.
            if (IsOnLoadedFloor(drop))
            {
                if (TryBuildFloorDropCreate(drop, netId, itemJson, pos, out FloorDropCreateFrame floorFrame))
                {
                    floorDropLevels[netId] = floorFrame.Level;
                    // d-floor3: the holder records its own killer reservation (decision 102), so its snapshot carries it.
                    floorDropReservations[netId] = floorFrame.ReservedTo;
                    SendFloorDropCreate(floorFrame);
                }
                return;
            }
            if (IsFloorOwnedDrop(drop))
                return;
            // The host's own world drop (a traded item that did not fit the host as receiver) is judged by the same rule
            // as a member's, before it is announced: the host's book is the arbiter, so it reserves in place.
            if (IsHost)
                ReserveForTradeReceiver(LocalSteamId(), netId, drop.res.id, drop.res.value);
            SendDropCreateEvent(
                netId,
                drop.res.id,
                drop.res.value,
                pos.x,
                pos.y,
                pos.z,
                drop.zone_id ?? drop.res.drop_zone_id ?? string.Empty,
                itemJson,
                out bool handedToHost);
            // Only a create the transport took, for a name this machine
            // minted, is an announced create. The host announces to its
            // members and has no host to wait for.
            if (handedToHost && !IsHost &&
                DropNetIdOwnership.IsLocallyMinted(netId, dropIdentityLifetime.LocalActorSteamId))
                MarkAnnouncedDropCreate(netId);
        }

        // The announced-create mark: the net ids of the creates this machine
        // has handed to the transport for names it minted itself. The
        // inventory snapshot's stale-drop rule reads it
        // (InventorySync.SnapshotDropRetirement.cs): a host frame captured
        // before the host processed such a create does not name the drop, and
        // that must not retire it. Only the announce above sets the mark. A
        // name minted for a drop by a snapshot capture or by the movement
        // sweep never carries it.
        private HashSet<string> AnnouncedDropCreates => dropIdentitySessionState?.AnnouncedCreates;

        internal bool IsAnnouncedDropCreate(string netId)
        {
            HashSet<string> announced = AnnouncedDropCreates;
            return !string.IsNullOrEmpty(netId) && announced != null && announced.Contains(netId);
        }

        // Bounded by the live local drops: an id whose drop left the ground
        // without passing through RemoveTrackedDrop (a scene change destroys
        // them wholesale) is forgotten at the next announce.
        private void MarkAnnouncedDropCreate(string netId)
        {
            HashSet<string> announced = AnnouncedDropCreates;
            if (announced == null || !IsValidDropNetId(netId))
                return;
            if (announced.Count > 0)
            {
                var left = new List<string>();
                foreach (string id in announced)
                    if (!IsLiveAnnouncedDropCreate(id))
                        left.Add(id);
                for (int i = 0; i < left.Count; i++)
                    announced.Remove(left[i]);
            }
            announced.Add(netId);
        }

        private bool IsLiveAnnouncedDropCreate(string netId) =>
            dropsByNetId.TryGetValue(netId, out DropResGameObject drop) &&
            IsUsableDrop(drop) &&
            ContainsDropReference(DropsList.me?.drops, drop);

        private void ForgetAnnouncedDropCreate(string netId) =>
            AnnouncedDropCreates?.Remove(netId ?? string.Empty);

        private void ClearAnnouncedDropCreates() => AnnouncedDropCreates?.Clear();

        internal void NotifyLocalDropCollected(DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || drop == null || drop.res == null) return;
            if (!IsOnline) return;
            if (drop.res.is_tech_point) return;

            PruneDropCreateBroadcasts();
            PruneDropCollectBroadcasts();

            int instanceId = drop.GetInstanceID();
            if (recentDropCollectBroadcasts.ContainsKey(instanceId))
                return;

            if (!dropIdentityLifetime.TryGetDropNetId(instanceId, drop, out string netId) ||
                !IsValidDropNetId(netId))
                return;
            recentDropCollectBroadcasts[instanceId] = Time.realtimeSinceStartup;

            Vector3 pos = GetDropPosition(drop);
            string itemId = drop.res.id ?? string.Empty;
            StoryGrantCutsceneFence sharedGerryCollectionContext =
                drop.res.value > 0 &&
                string.Equals(itemId, SharedCemeteryShovelId, StringComparison.Ordinal)
                    ? StoryGrantLedger.CaptureSharedGerryShovelCollectionContext()
                    : null;
            int dropValue = drop.res.value;
            int floorLevel = 0;
            bool floorOwned = IsFloorOwnedDrop(drop);
            if (floorOwned && !TryGetFloorDropLevel(netId, out floorLevel) &&
                DungeonFloorLiveSync.TryLoadedFloorLevel(out floorLevel))
                floorDropLevels[netId] = floorLevel;
            bool currentFloorCollector = floorOwned && floorLevel > 0 && IsCurrentAdmittedFloorOccupant(floorLevel);
            if (currentFloorCollector)
            {
                if (IsHost)
                    TryCompleteFloorRegistryCollect(new CSteamID(LocalSteamId()), netId, itemId, dropValue);
                SendFloorDropCollectEvent(netId, itemId, dropValue, pos.x, pos.y, pos.z, floorLevel);
            }
            else if (!floorOwned)
            {
                SendDropCollectEvent(netId, itemId, dropValue, pos.x, pos.y, pos.z);
            }
            TryRecordSharedProgressionCollectorReceipt(itemId);
            RemoveTrackedDrop(netId, drop);
            if (floorOwned)
            {
                floorDropReservations.Remove(netId);
                floorDropLevels.Remove(netId);
                mirrorBook.ForgetMaterialized(floorLevel, netId);
            }
            FinalizeDropRemoval(drop, removeFromDropsList: false);
            if (sharedGerryCollectionContext != null)
                StoryGrantLedger.OnSharedGerryShovelCollected(
                    sharedGerryCollectionContext);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Sent and finalized DropCollect: net_id='{netId ?? string.Empty}', " +
                $"item='{itemId}', pos={pos}");
        }

        internal void QueueWgoHpChange(long wgoUniqueId, float newHp)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (wgoUniqueId <= 0) return;
            if (!WgoFieldUpdatePolicy.IsQueueableValue(newHp)) return;

            // Newest value per WGO wins; entries beyond the queue cap are
            // dropped here, never after a batch is built.
            pendingHpUpdates.TryEnqueue(wgoUniqueId, newHp);
        }

        internal void QueueWgoDurabilityChange(long wgoUniqueId, float newDurability)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (wgoUniqueId <= 0) return;
            if (!WgoFieldUpdatePolicy.IsQueueableValue(newDurability)) return;

            pendingDurabilityUpdates.TryEnqueue(wgoUniqueId, newDurability);
        }

        internal void QueueWgoProgressChange(long wgoUniqueId, float newProgress)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (wgoUniqueId <= 0) return;
            if (!WgoFieldUpdatePolicy.IsQueueableValue(newProgress)) return;

            pendingProgressUpdates.TryEnqueue(wgoUniqueId, newProgress);
        }

        internal void SendWgoDeathEvent(long wgoUniqueId, string wgoObjId)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(128))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubWgoDeath);
                bw.Write(sequence);
                bw.Write(wgoUniqueId);
                bw.Write(wgoObjId ?? "");
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Sent WgoDeath: uid={wgoUniqueId}, obj_id={wgoObjId}");
        }

        internal void SendDropCreateEvent(
            string netId,
            string itemId,
            int value,
            float x,
            float y,
            float z,
            string zoneId,
            string itemJson,
            out bool handedToTransport)
        {
            // True only when the transport took the frame. The announce reads
            // it to mark a create the host will actually see.
            handedToTransport = false;
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;

            if (string.IsNullOrEmpty(itemJson) ||
                itemJson.Length > MaxDropItemJsonLength)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused incomplete drop item state for " +
                    $"'{itemId}' ({itemJson?.Length ?? 0} chars)");
                return;
            }
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(512 + (itemJson?.Length ?? 0)))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubDropCreate);
                bw.Write(sequence);
                bw.Write(itemId ?? "");
                bw.Write(value);
                bw.Write(x);
                bw.Write(y);
                bw.Write(z);
                bw.Write(zoneId ?? "");
                bw.Write(netId ?? "");
                bw.Write(itemJson ?? "");
                bw.Flush();
                handedToTransport = SteamP2PManager.Instance != null &&
                    SteamP2PManager.Instance.BroadcastCombatSync(stream.ToArray(),
                        () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        internal void SendDropCollectEvent(string netId, string itemId, int value, float x, float y, float z)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(256))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubDropCollect);
                bw.Write(sequence);
                bw.Write(itemId ?? "");
                bw.Write(value);
                bw.Write(x);
                bw.Write(y);
                bw.Write(z);
                bw.Write(netId ?? "");
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        private void SendDropPositionEvent(string netId, string itemId, int value, Vector3 pos)
        {
            if (!IsSyncEnabled || !IsOnline || string.IsNullOrEmpty(itemId)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(256))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubDropPosition);
                bw.Write(sequence);
                bw.Write(itemId);
                bw.Write(value);
                bw.Write(pos.x);
                bw.Write(pos.y);
                bw.Write(pos.z);
                bw.Write(netId ?? "");
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        internal void SendWgoHitReactionEvent(long wgoUniqueId, float damageDirection)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (!WgoEffectAdmissionPolicy.TryNormalizeDamageDirection(damageDirection, out damageDirection)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(64))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubWgoHitReaction);
                bw.Write(sequence);
                bw.Write(wgoUniqueId);
                bw.Write(damageDirection);
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!IsSyncEnabled) return;
                object sequenceOperation = CaptureSyncSequenceOperation();
                if (sequenceOperation == null) return;
                float now = Time.realtimeSinceStartup;
                if (EnsureDropIdentityLifetimeCurrent())
                {
                    BroadcastMovedDrops();
                    if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                    TickDropClaims(now);
                    if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                }
                TickStorySpawnerRequests(now);
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                TickObjectDeaths(now);
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                RefreshMobTargets(now);
                TickSharedHitState(Time.realtimeSinceStartup);
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                TickSharedWork(Time.realtimeSinceStartup);
                if (IsHost) BroadcastActiveDismantles();
                if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
                if (pendingHpUpdates.Count == 0 && pendingDurabilityUpdates.Count == 0 && pendingProgressUpdates.Count == 0) return;
    
                if (now - lastHpFlushTime < 0.1f) return;
    
                lastHpFlushTime = now;
                FlushPendingHpUpdates(sequenceOperation);
                FlushPendingDurabilityUpdates(sequenceOperation);
                FlushPendingProgressUpdates(sequenceOperation);
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.CombatSync", __hotSection); }
        }

        private void FlushPendingHpUpdates(object sequenceOperation)
        {
            FlushWgoFieldUpdates(pendingHpUpdates, SubWgoHpChange, sequenceOperation);
        }

        private void FlushPendingDurabilityUpdates(object sequenceOperation)
        {
            FlushWgoFieldUpdates(pendingDurabilityUpdates, SubWgoDurabilityChange, sequenceOperation);
        }

        private void FlushPendingProgressUpdates(object sequenceOperation)
        {
            FlushWgoFieldUpdates(pendingProgressUpdates, SubWgoProgressChange, sequenceOperation);
        }

        // Sends at most one batch per field per flush tick. Entries are
        // peeked, not removed: they leave the queue only after the broadcast
        // returned, so an over-limit backlog and a missing transport both
        // keep their data for the next tick instead of being silently
        // discarded. The wire format is unchanged, so mixed-version lobbies
        // parse these batches exactly as before.
        private void FlushWgoFieldUpdates(WgoFieldUpdateQueue queue, byte subType,
            object sequenceOperation)
        {
            if (queue.Count == 0 || !IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            var transport = SteamP2PManager.Instance;
            if (transport == null) return;

            int count = queue.PeekBatch(
                WgoFieldUpdatePolicy.MaxUpdatesPerBatch, wgoFieldBatchBuffer);
            if (count == 0) return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(4 + count * 12 + 4))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(subType);
                bw.Write(sequence);
                bw.Write((ushort)count);

                for (int i = 0; i < count; i++)
                {
                    bw.Write(wgoFieldBatchBuffer[i].WgoUniqueId);
                    bw.Write(wgoFieldBatchBuffer[i].Value);
                }

                bw.Flush();
                transport.BroadcastCombatSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }

            if (IsSyncSequenceOperationCurrent(sequenceOperation))
                queue.CommitBatch(wgoFieldBatchBuffer);
        }

        private void OnCombatSyncReceived(CSteamID senderID, byte[] payload)
        {
            RunWithSyncSequenceOperation(() => OnCombatSyncReceivedCore(senderID, payload));
        }

        private void OnCombatSyncReceivedCore(CSteamID senderID, byte[] payload)
        {
            if (!IsSyncEnabled || !ReferenceEquals(CombatSync.Instance, this)) return;
            if (payload == null || payload.Length == 0) return;
            if (!IsOnline) return;

            try
            {
                using (var stream = new MemoryStream(payload))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    byte version = reader.ReadByte();
                    if (version != PayloadVersion)
                    {
                        CoopMod.Logger.LogWarning($"{LogPrefix} Unknown payload version {version}");
                        return;
                    }

                    byte subType = reader.ReadByte();

                    // Who may send each sub-type, and to whom, before its handler
                    // reads anything. Only the role rows depend on the sender, so
                    // the lobby owner is asked for only those.
                    CombatReceivePolicy.Route route = CombatReceivePolicy.RouteOf(subType);
                    bool senderIsHost = (route == CombatReceivePolicy.Route.HostToClient ||
                                         route == CombatReceivePolicy.Route.MemberToHost) &&
                        SteamP2PManager.IsExactCurrentLobbyOwner(senderID);
                    if (!CombatReceivePolicy.Admits(route, IsHost, senderIsHost))
                    {
                        if (refusedSubTypeWarnings < MaxRefusedSubTypeWarnings)
                        {
                            refusedSubTypeWarnings++;
                            CoopMod.Logger.LogWarning(
                                $"{LogPrefix} Refused sub-type {subType} ({route}) from {senderID}");
                        }
                        return;
                    }

                    switch (subType)
                    {
                        case SubWgoHpChange:
                            HandleWgoHpChange(reader, senderID);
                            break;
                        case SubWgoDeath:
                            HandleWgoDeath(reader, senderID);
                            break;
                        case SubDropCreate:
                            HandleDropCreate(reader, senderID);
                            break;
                        case SubDropCollect:
                            HandleDropCollect(reader, senderID);
                            break;
                        case SubWgoDurabilityChange:
                            HandleWgoDurabilityChange(reader, senderID);
                            break;
                        case SubWgoProgressChange:
                            HandleWgoProgressChange(reader, senderID);
                            break;
                        case SubWgoHitReaction:
                            HandleWgoHitReaction(reader, senderID);
                            break;
                        case SubWgoDeathAnimation:
                            HandleWgoDeathAnimation(reader, senderID);
                            break;
                        case SubDropPosition:
                            HandleDropPosition(reader, senderID);
                            break;
                        case SubMobTarget:
                            HandleMobTarget(reader, senderID);
                            break;
                        case SubHitIntent:
                            HandleSharedHitIntent(reader, senderID);
                            break;
                        case SubCanonicalHp:
                            HandleSharedCanonicalHp(reader, senderID);
                            break;
                        case SubSharedWorkDelta:
                            HandleSharedWorkDelta(reader, senderID);
                            break;
                        case SubSharedWorkHp:
                            HandleSharedWorkHp(reader, senderID);
                            break;
                        case SubDismantleDelta:
                            HandleDismantleDelta(reader, senderID);
                            break;
                        case SubDismantleState:
                            HandleDismantleState(reader, senderID);
                            break;
                        case SubFloorHitIntent:
                            HandleFloorHitIntent(reader, senderID);
                            break;
                        case SubFloorHitRelay:
                            HandleFloorHitRelay(reader, senderID);
                            break;
                        case SubFloorHitVerdict:
                            HandleFloorHitVerdict(reader, senderID);
                            break;
                        case SubFloorHitAnswer:
                            HandleFloorHitAnswer(reader, senderID);
                            break;
                        case SubFloorDropReplayRequest:
                            HandleFloorDropReplayRequest(reader, senderID);
                            break;
                        case SubFloorDropCreate:
                            HandleFloorDropCreate(reader, senderID);
                            break;
                        case SubFloorEnemyHitClaim:
                            HandleFloorEnemyHitClaim(reader, senderID);
                            break;
                        case SubFloorEnemyHitRelay:
                            HandleFloorEnemyHitRelay(reader, senderID);
                            break;
                        case SubStorySpawner:
                            HandleStorySpawner(reader, senderID);
                            break;
                        case SubDropClaimRequest:
                            HandleDropClaimRequest(reader, senderID);
                            break;
                        case SubDropClaimResult:
                            HandleDropClaimResult(reader, senderID);
                            break;
                        case SubDropClaimCancel:
                            HandleDropClaimCancel(reader, senderID);
                            break;
                        case SubDropClaimDecline:
                            HandleDropClaimDecline(reader, senderID);
                            break;
                        case SubDropOutcomeQuery:
                            HandleDropOutcomeQuery(reader, senderID);
                            break;
                        case SubDropPartialCollect:
                            HandleDropPartialCollect(reader, senderID);
                            break;
                        case SubDropOutcomeAnswer:
                            HandleDropOutcomeAnswer(reader, senderID);
                            break;
                        case SubObjectDeathRequest:
                            HandleObjectDeathRequest(reader, senderID);
                            break;
                        case SubObjectDeathDecision:
                            HandleObjectDeathDecision(reader, senderID);
                            break;
                        default:
                            CoopMod.Logger.LogWarning($"{LogPrefix} Unknown sub-type {subType}");
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Error processing message: {ex.Message}");
            }
        }

        private void HandleWgoHpChange(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            ApplyEchoSuppress();

            // A count outside the agreed range, or one the payload cannot
            // back with bytes, drops the whole batch instead of applying a
            // partial set and throwing mid-loop.
            if (!WgoFieldUpdatePolicy.TryReadBatchCount(reader, out int count)) return;
            // The host's health is canonical; a member's is capped at each
            // target's own maximum (product decision of 2026-10-28).
            bool senderIsHost = SteamP2PManager.IsExactCurrentLobbyOwner(senderID);

            ApplyRemoteState(() =>
            {
                for (int i = 0; i < count; i++)
                {
                    long uid = reader.ReadInt64();
                    float newHp = reader.ReadSingle();

                    if (!WgoFieldUpdatePolicy.TryNormalizeHp(newHp, out float appliedHp))
                        continue;

                    var wgo = FindWgoByUniqueId(uid);
                    // A late batch must never heal a dead WGO or overwrite a
                    // player character; skipping single entries keeps valid
                    // siblings in the same batch applicable.
                    if (!WgoFieldUpdatePolicy.AllowsFieldApplication(
                            wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                        continue;
                    // A shared mob's HP comes only from the host's canonical frame (sub-type 18).
                    if (IsSharedMobHpRefused(wgo))
                        continue;
                    // A shared ordinary object's absolute HP comes from the host only (decision 106).
                    if (!SharedWorkPeerRule.AcceptsAbsoluteHp(IsSharedWorkObject(wgo), senderIsHost))
                        continue;
                    if (!senderIsHost &&
                        !WgoFieldUpdatePolicy.AllowsHpWithinMax(appliedHp, GetWgoMaxHp(wgo)))
                    {
                        LogRefusedHpAboveMax(senderID, wgo, appliedHp);
                        continue;
                    }
                    ObserveWgoReach(CombatReachKind.HpChange, senderID, wgo);

                    var workIndicator = WorkIndicatorSync.Instance;
                    if (workIndicator != null)
                        appliedHp = workIndicator.ClampIncomingHp(wgo, appliedHp);
                    if (appliedHp <= 0f && !MayWriteRemoteZeroHp(wgo))
                        continue;
                    wgo.hp = appliedHp;
                    // A settled winner raising its object above zero (a
                    // replacement that keeps the object id) ends that state.
                    if (appliedHp > 0f)
                        objectDeaths?.OnPositiveHealth(senderID.m_SteamID, uid, wgo.obj_id,
                            Time.realtimeSinceStartup);
                }
            });
        }

        // The target's own maximum health, as its definition evaluates it for
        // this object; 0 when it cannot be evaluated.
        private static float GetWgoMaxHp(WorldGameObject wgo)
        {
            try
            {
                return wgo?.obj_def?.hp?.EvaluateFloat(wgo, null) ?? 0f;
            }
            catch
            {
                return 0f;
            }
        }

        private void LogRefusedHpAboveMax(CSteamID senderID, WorldGameObject wgo, float hp)
        {
            if (refusedHpWarnings >= MaxRefusedHpWarnings)
                return;
            refusedHpWarnings++;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused a health update above its target's maximum " +
                $"from {senderID}: {wgo?.obj_id} at {hp}");
        }

        private void HandleWgoDeath(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;

            long uid = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);

            ApplyRemoteState(() =>
            {
                var wgo = FindWgoByUniqueId(uid);
                if (WgoEffectAdmissionPolicy.AllowsEffectApplication(
                        wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                {
                    wgo.hp = 0f;
                    wgo.is_dead = true;
                    CoopMod.Logger.LogInfo($"{LogPrefix} Applied WgoDeath: uid={uid}, obj_id={objId}");
                }
            });
        }

        private AuthenticatedHostDropCreateProof TryCaptureAuthenticatedHostDropCreateProof(
            CSteamID senderID)
        {
            var online = OnlineCoopManager.Instance;
            var transport = SteamP2PManager.Instance;
            ReliableTransport reliable = transport?.Reliable;
            var lobby = SteamLobbyManager.Instance;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            object worldRoot = game?.world_root;
            DropsList dropList = DropsList.me;
            List<DropResGameObject> dropObjects = dropList?.drops;
            object subscriptionCycle = StateReceiverSubscriptionCycle;

            try
            {
                if (!IsSyncEnabled || online == null || !online.IsOnlineCoopEnabled || online.IsHost ||
                    transport == null || reliable == null || lobby == null || !lobby.IsInLobby ||
                    senderID == CSteamID.Nil || !SteamManager.Initialized ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                    session?.Role != ActorOperationSessionRole.Client ||
                    session.HostSteamId != senderID.m_SteamID ||
                    session.LocalActorSteamId == 0UL ||
                    SteamUser.GetSteamID().m_SteamID != session.LocalActorSteamId ||
                    lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                    !SteamP2PManager.IsExactCurrentLobbyOwner(senderID) ||
                    !transport.IsStateReceiverSessionBound(session) ||
                    game == null || save == null || worldRoot == null || dropList == null ||
                    dropObjects == null || subscriptionCycle == null ||
                    !ReferenceEquals(CombatSync.Instance, this) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.world_root, worldRoot) ||
                    !ReferenceEquals(DropsList.me, dropList) ||
                    !ReferenceEquals(dropList.drops, dropObjects) ||
                    !ReferenceEquals(StateReceiverSubscriptionCycle, subscriptionCycle))
                    return null;

                object reliablePeerLifetime = reliable.CaptureZoneNavQueueLifetime(senderID);
                if (reliablePeerLifetime == null ||
                    !ReferenceEquals(transport.Reliable, reliable) ||
                    !reliable.IsZoneNavQueueLifetimeCurrent(senderID, reliablePeerLifetime) ||
                    !transport.IsStateReceiverSessionBound(session) ||
                    !ReferenceEquals(CombatSync.Instance, this) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.world_root, worldRoot) ||
                    !ReferenceEquals(DropsList.me, dropList) ||
                    !ReferenceEquals(dropList.drops, dropObjects) ||
                    !ReferenceEquals(StateReceiverSubscriptionCycle, subscriptionCycle))
                    return null;

                return new AuthenticatedHostDropCreateProof
                {
                    Combat = this,
                    Online = online,
                    Transport = transport,
                    Reliable = reliable,
                    Lobby = lobby,
                    Session = session,
                    ReliablePeerLifetime = reliablePeerLifetime,
                    SubscriptionCycle = subscriptionCycle,
                    Game = game,
                    Save = save,
                    WorldRoot = worldRoot,
                    DropList = dropList,
                    DropObjects = dropObjects
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        private bool IsAuthenticatedHostDropCreateProofCurrent(
            AuthenticatedHostDropCreateProof proof,
            string netId,
            DropResGameObject target)
        {
            if (proof == null || !ReferenceEquals(proof.Combat, this) ||
                !ReferenceEquals(CombatSync.Instance, this) || !IsSyncEnabled ||
                !IsOnline || IsHost || proof.Session?.Role != ActorOperationSessionRole.Client ||
                proof.Session.HostSteamId == 0UL || !IsValidDropNetId(netId) ||
                !ReferenceEquals(proof.Target, target) || target == null ||
                proof.RegistrationToken == null ||
                !ReferenceEquals(OnlineCoopManager.Instance, proof.Online) ||
                proof.Online.IsHost || !proof.Online.IsOnlineCoopEnabled ||
                !ReferenceEquals(SteamP2PManager.Instance, proof.Transport) ||
                !ReferenceEquals(proof.Transport?.Reliable, proof.Reliable) ||
                proof.Reliable == null ||
                !proof.Reliable.IsZoneNavQueueLifetimeCurrent(
                    new CSteamID(proof.Session.HostSteamId), proof.ReliablePeerLifetime) ||
                !ReferenceEquals(SteamLobbyManager.Instance, proof.Lobby) ||
                !ReferenceEquals(StateReceiverSubscriptionCycle, proof.SubscriptionCycle) ||
                !ReferenceEquals(MainGame.me, proof.Game) ||
                !ReferenceEquals(proof.Game?.save, proof.Save) ||
                !ReferenceEquals(proof.Game?.world_root, proof.WorldRoot) ||
                !ReferenceEquals(DropsList.me, proof.DropList) ||
                !ReferenceEquals(proof.DropList?.drops, proof.DropObjects) ||
                !ContainsDropReference(proof.DropObjects, target) ||
                !IsSnapshotDropRegistrationCurrent(target, netId) ||
                !ReferenceEquals(
                    proof.RegistrationToken,
                    GetSnapshotDropRegistrationToken(target, netId)))
                return false;

            try
            {
                return proof.Transport.TryGetStateReceiverSession(out var current) &&
                    ReferenceEquals(current, proof.Session) &&
                    proof.Transport.IsStateReceiverSessionBound(proof.Session) &&
                    ReferenceEquals(proof.Transport.Reliable, proof.Reliable) &&
                    proof.Reliable.IsZoneNavQueueLifetimeCurrent(
                        new CSteamID(proof.Session.HostSteamId), proof.ReliablePeerLifetime) &&
                    SteamP2PManager.IsExactCurrentLobbyOwner(new CSteamID(proof.Session.HostSteamId)) &&
                    ReferenceEquals(CombatSync.Instance, this) &&
                    ReferenceEquals(OnlineCoopManager.Instance, proof.Online) &&
                    ReferenceEquals(SteamP2PManager.Instance, proof.Transport) &&
                    ReferenceEquals(MainGame.me, proof.Game) &&
                    ReferenceEquals(proof.Game?.save, proof.Save) &&
                    ReferenceEquals(proof.Game?.world_root, proof.WorldRoot) &&
                    ReferenceEquals(DropsList.me, proof.DropList) &&
                    ReferenceEquals(proof.DropList?.drops, proof.DropObjects) &&
                    ReferenceEquals(StateReceiverSubscriptionCycle, proof.SubscriptionCycle) &&
                    IsSnapshotDropRegistrationCurrent(target, netId) &&
                    ReferenceEquals(
                        proof.RegistrationToken,
                        GetSnapshotDropRegistrationToken(target, netId));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void RecordAuthenticatedHostDropCreate(
            AuthenticatedHostDropCreateProof scope,
            string netId,
            DropResGameObject target)
        {
            if (scope == null || !IsValidDropNetId(netId) || target == null ||
                !ReferenceEquals(DropsList.me, scope.DropList) ||
                !ReferenceEquals(scope.DropList?.drops, scope.DropObjects) ||
                !ContainsDropReference(scope.DropObjects, target) ||
                !TryGetSnapshotDropRegistration(
                    netId, out DropResGameObject current, out object registrationToken) ||
                !ReferenceEquals(current, target) || registrationToken == null)
                return;
            scope.Target = target;
            scope.RegistrationToken = registrationToken;
            if (IsAuthenticatedHostDropCreateProofCurrent(scope, netId, target))
                authenticatedHostDropCreates[netId] = scope;
        }

        internal bool HasSnapshotDropHostCreateCustody(
            string netId,
            DropResGameObject target,
            ActorOperationSessionBinding session,
            GameSave save,
            object worldRoot,
            DropsList dropList,
            List<DropResGameObject> dropObjects)
        {
            if (!authenticatedHostDropCreates.TryGetValue(
                    netId ?? string.Empty, out AuthenticatedHostDropCreateProof proof))
                return false;
            if (!ReferenceEquals(proof.Session, session) ||
                !ReferenceEquals(proof.Save, save) ||
                !ReferenceEquals(proof.WorldRoot, worldRoot) ||
                !ReferenceEquals(proof.DropList, dropList) ||
                !ReferenceEquals(proof.DropObjects, dropObjects) ||
                !ReferenceEquals(proof.Target, target) ||
                !IsAuthenticatedHostDropCreateProofCurrent(proof, netId, target))
            {
                authenticatedHostDropCreates.Remove(netId ?? string.Empty);
                return false;
            }
            return true;
        }

        private void HandleDropCollect(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;

            string itemId = BoundedBinaryReads.ReadString(reader);
            int value = reader.ReadInt32();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            float z = reader.ReadSingle();
            string netId = ReadOptionalString(reader);

            if (!WgoFieldUpdatePolicy.IsFiniteValue(x) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(y) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(z))
                return;

            if (MainGame.me?.world_root == null) return;

            bool hostArbiter = IsHost;
            DropIdentityLifetimeState<DropResGameObject> capturedLifetime = null;
            object capturedLease = null;
            DropIdentityLifetimeScope operationScope = null;
            object requesterLifetime = null;
            if (hostArbiter)
            {
                if (!IsSyncEnabled || !IsOnline || !ReferenceEquals(CombatSync.Instance, this) ||
                    !EnsureDropIdentityLifetimeCurrent()) return;
                capturedLifetime = dropIdentityLifetime;
                capturedLease = dropIdentityLease;
                if (capturedLifetime == null || capturedLease == null ||
                    !TryCaptureDropIdentityScope(out operationScope) ||
                    !capturedLifetime.IsCurrentScope(operationScope) ||
                    !IsDropIdentityOperationCurrent(capturedLifetime, capturedLease, operationScope) ||
                    !TryCaptureCurrentDropCollectPeer(senderID, operationScope, capturedLifetime,
                        capturedLease, out requesterLifetime))
                    return;
            }

            // The arbiter's claim book decides before anything is resolved: a
            // collect that lost the claim round, a forged one and a stale one
            // resolve, remove, tombstone and grant nothing, the shared Gerry
            // shovel included. The refusal is logged there.
            DropResGameObject exactHostTarget = null;
            DropCollectClaimState hostClaimState = DropCollectClaimState.Unclaimed;
            if (hostArbiter)
            {
                TryGetFloorDropLevel(netId, out int collectedFloorLevel);
                FloorRegistryCollectResult floorResult = TryCompleteFloorRegistryCollect(senderID, netId, itemId, value);
                if (floorResult != FloorRegistryCollectResult.NotFloorDrop)
                {
                    if (floorResult == FloorRegistryCollectResult.Collected)
                    {
                        if (collectedFloorLevel > 0)
                            SendFloorDropCollectEvent(netId, itemId, value, x, y, z, collectedFloorLevel);
                        dropsByNetId.TryGetValue(netId, out DropResGameObject floorCopy);
                        RemoveTrackedDrop(netId, floorCopy);
                        if (IsUsableDrop(floorCopy)) FinalizeDropRemoval(floorCopy, true);
                        floorDropReservations.Remove(netId);
                        floorDropLevels.Remove(netId);
                    }
                    return;
                }
            }
            else if (TryApplyFloorDropCollectAtMember(senderID, netId, itemId, value))
            {
                return;
            }
            DropCollectVerdict admission = hostArbiter
                ? AdmitRemoteDropCollect(senderID, netId, itemId, value, out exactHostTarget, out hostClaimState)
                : AdmitRemoteDropCollect(senderID, netId, itemId);
            if (!DropCollectAdmission.Applies(admission))
                return;
            Item exactHostItem = hostArbiter ? exactHostTarget?.res : null;
            string exactHostItemId = hostArbiter ? exactHostItem?.id : null;
            int exactHostItemValue = hostArbiter ? exactHostItem?.value ?? 0 : 0;
            if (hostArbiter && (!IsCapturedDropIdentityOperationCurrent(capturedLifetime, capturedLease, operationScope) ||
                exactHostTarget == null || !IsUsableDrop(exactHostTarget) ||
                !ReferenceEquals(exactHostTarget.res, exactHostItem) ||
                !string.Equals(exactHostItemId, itemId, StringComparison.Ordinal) ||
                exactHostItemValue != value ||
                !IsCurrentDropCollectPeerStillAuthorized(senderID, requesterLifetime, operationScope,
                    capturedLifetime, capturedLease)))
                return;

            // Capture the host's typed campaign context before native drop
            // removal can run story callbacks. The remote collector's identity
            // remains separately bound by the authenticated claim settlement.
            bool sharedGerryRemoteCollectionCandidate =
                hostArbiter && admission == DropCollectVerdict.Admit &&
                hostClaimState == DropCollectClaimState.HeldBySender &&
                requesterLifetime != null &&
                value > 0 &&
                string.Equals(itemId, SharedCemeteryShovelId, StringComparison.Ordinal);
            StoryGrantCutsceneFence sharedGerryCollectionContext =
                sharedGerryRemoteCollectionCandidate
                    ? StoryGrantLedger.CaptureSharedGerryShovelCollectionContext()
                    : null;
            if (sharedGerryRemoteCollectionCandidate &&
                (!IsCapturedDropIdentityOperationCurrent(capturedLifetime,
                    capturedLease, operationScope) ||
                 !IsCurrentDropCollectPeerStillAuthorized(senderID, requesterLifetime,
                    operationScope, capturedLifetime, capturedLease) ||
                 !ReferenceEquals(exactHostTarget.res, exactHostItem) ||
                 !string.Equals(exactHostItem.id, itemId, StringComparison.Ordinal) ||
                 exactHostItem.value != value))
                return;

            bool HostCollectSourceCurrent()
            {
                if (!hostArbiter || exactHostTarget == null || exactHostItem == null ||
                    !IsCurrentDropCollectPeerStillAuthorized(
                        senderID, requesterLifetime, operationScope,
                        capturedLifetime, capturedLease) ||
                    !IsCapturedDropIdentityOperationCurrent(
                        capturedLifetime, capturedLease, operationScope) ||
                    !ReferenceEquals(dropIdentityLifetime, capturedLifetime) ||
                    !ReferenceEquals(dropIdentityLease, capturedLease) ||
                    !ReferenceEquals(exactHostTarget.res, exactHostItem) ||
                    exactHostTarget.is_collected ||
                    !string.Equals(exactHostItem.id, exactHostItemId,
                        StringComparison.Ordinal) || exactHostItem.value != exactHostItemValue ||
                    !dropsByNetId.TryGetValue(
                        netId, out DropResGameObject currentDrop) ||
                    !ReferenceEquals(currentDrop, exactHostTarget))
                    return false;
                return capturedLifetime.TryGetBinding(
                        netId, out DropResGameObject boundDrop, out _) &&
                    ReferenceEquals(boundDrop, exactHostTarget);
            }

            // Preserve the exact winner, drop aliases and a detached native
            // bag copy before receipt callbacks or native removal can replace
            // the session or destroy the Unity drop object. A failed optional
            // capture never blocks an otherwise valid ordinary pickup.
            ConfirmedBagDropSettlementCapture bagSettlementCapture = null;
            if (hostArbiter && admission == DropCollectVerdict.Admit &&
                hostClaimState == DropCollectClaimState.HeldBySender &&
                requesterLifetime != null && exactHostItem?.is_bag == true &&
                exactHostItemValue == 1)
                TryCaptureConfirmedBagDropSettlement(
                    senderID, requesterLifetime, netId, exactHostTarget,
                    exactHostItem, exactHostItemId, exactHostItemValue,
                    operationScope, capturedLifetime, capturedLease,
                    out bagSettlementCapture);
            if (hostArbiter && !HostCollectSourceCurrent())
                return;

            // Phase D d-save1b2: the arbiter writes the collect's receipt before it removes the drop. A refused receipt
            // leaves the drop in place; nothing else has changed yet.
            if (hostArbiter && !TryRecordDropCollectReceipt(
                    exactHostTarget, senderID.m_SteamID,
                    HostCollectSourceCurrent)) return;
            // The receipt hook can synchronously replace the world/session.
            // Do not let RemoveTrackedDrop reacquire that successor and apply
            // the old collection to it.
            if (hostArbiter && !HostCollectSourceCurrent()) return;

            var pos = new Vector3(x, y, z);
            // On the arbiter the admission returned the exact tracked object it
            // judged; never re-resolve it by item/position after a callback.
            DropResGameObject closest = hostArbiter ? exactHostTarget : ResolveDrop(netId, itemId, value, pos);
            // A collect can precede its create or an older full inventory
            // snapshot. Retain exact identity even when no local object exists.
            string[] removedDropAliases = null;
            if (closest != null || IsValidDropNetId(netId))
            {
                if (hostArbiter)
                {
                    if (!RemoveTrackedDropPinned(
                            netId, closest, capturedLifetime, capturedLease,
                            operationScope, HostCollectSourceCurrent,
                            out removedDropAliases))
                        return;
                }
                else
                {
                    RemoveTrackedDrop(netId, closest);
                }
            }
            bool authenticatedRemoteCollectionSettled = false;
            if (closest != null)
            {
                FinalizeDropRemoval(closest, removeFromDropsList: true);
                bool bagAcquisitionSettled = hostArbiter &&
                    bagSettlementCapture != null &&
                    TryCommitConfirmedBagDropSettlement(
                        bagSettlementCapture, removedDropAliases);
                // Only a winning, authenticated claimant's completed native
                // pickup is evidence that this remote character acquired a
                // quest item. The story runtime evaluates this fence now and
                // retains its own actor/session/campaign receipt for later work.
                authenticatedRemoteCollectionSettled = bagAcquisitionSettled || hostArbiter &&
                    admission == DropCollectVerdict.Admit &&
                    hostClaimState == DropCollectClaimState.HeldBySender && requesterLifetime != null &&
                    IsRemoteDropCollectSettlementCurrent(senderID, requesterLifetime, netId,
                        exactHostTarget, exactHostItem, exactHostItemId, exactHostItemValue,
                        operationScope, capturedLifetime, capturedLease);
                if (authenticatedRemoteCollectionSettled)
                {
                    StoryQuestItemRuntime.TryObserveVerifiedRemoteAcquisition(
                        senderID.m_SteamID, exactHostItemId,
                        () => IsRemoteDropCollectSettlementCurrent(senderID, requesterLifetime, netId,
                            exactHostTarget, exactHostItem, exactHostItemId, exactHostItemValue,
                            operationScope, capturedLifetime, capturedLease));
                }
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied DropCollect: net_id='{netId}', item='{itemId}', pos={pos}");
            }
            else
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not resolve DropCollect: net_id='{netId}', item='{itemId}', pos={pos}");
            }

            if (authenticatedRemoteCollectionSettled &&
                sharedGerryCollectionContext != null)
                StoryGrantLedger.OnSharedGerryShovelCollected(
                    sharedGerryCollectionContext);

            EnsureSharedProgressionDrop(itemId, value, senderID);
        }

        private bool TryCaptureCurrentDropCollectPeer(CSteamID sender, DropIdentityLifetimeScope operationScope,
            DropIdentityLifetimeState<DropResGameObject> lifetime, object lease, out object requesterLifetime)
        {
            requesterLifetime = null;
            DropClaimRuntimeState claims = dropClaimRuntimeState;
            if (claims != null)
                claims.RequesterLifetimes.TryGetValue(sender.m_SteamID, out requesterLifetime);
            return IsCurrentAdmittedDropCollectPeer(sender, requesterLifetime, operationScope, lifetime, lease);
        }

        private bool IsCurrentDropCollectPeerStillAuthorized(CSteamID sender, object requesterLifetime,
            DropIdentityLifetimeScope operationScope, DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease) => IsCurrentAdmittedDropCollectPeer(
                sender, requesterLifetime, operationScope, lifetime, lease);

        private bool IsCurrentAdmittedDropCollectPeer(CSteamID sender, object requesterLifetime,
            DropIdentityLifetimeScope operationScope, DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease)
        {
            if (sender == CSteamID.Nil || operationScope == null || lifetime == null || lease == null ||
                !IsHost || !IsOnline || !IsSyncEnabled || !ReferenceEquals(CombatSync.Instance, this))
                return false;
            try
            {
                SteamP2PManager transport = operationScope.SessionTransport as SteamP2PManager;
                ActorOperationSessionBinding expectedSession =
                    operationScope.Session as ActorOperationSessionBinding;
                if (transport == null || expectedSession == null ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, expectedSession) ||
                    expectedSession.Role != ActorOperationSessionRole.Host ||
                    expectedSession.LocalActorSteamId != operationScope.LocalActorSteamId ||
                    expectedSession.HostSteamId != operationScope.LocalActorSteamId ||
                    sender.m_SteamID == expectedSession.HostSteamId ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, expectedSession))
                    return false;

                bool admitted = false;
                CSteamID[] peers = transport.GetCurrentAdmittedRemotePeers();
                for (int i = 0; i < peers.Length; i++)
                    if (peers[i] == sender) { admitted = true; break; }
                if (!admitted || !transport.IsCurrentLobbyMember(sender)) return false;
                if (requesterLifetime != null &&
                    !IsDropClaimRequesterLifetimeCurrent(sender.m_SteamID, requesterLifetime))
                    return false;

                // Finish with the captured operation after the membership and
                // session queries, which can run callbacks.
                return IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, expectedSession);
            }
            catch (Exception) { return false; }
        }

        private bool IsRemoteDropCollectSettlementCurrent(CSteamID sender, object requesterLifetime,
            string netId, DropResGameObject target, Item item, string itemId, int value,
            DropIdentityLifetimeScope operationScope, DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease)
        {
            if (!IsCurrentDropCollectPeerStillAuthorized(sender, requesterLifetime,
                    operationScope, lifetime, lease) ||
                !IsCapturedDropIdentityOperationCurrent(lifetime, lease, operationScope))
                return false;

            // No callback-capable work follows this proof: the target completed
            // its native removal under the exact session/world lifetime, and
            // this canonical id is now the tombstone for that successful pickup.
            return target != null && item != null && ReferenceEquals(target.res, item) &&
                string.Equals(item.id, itemId, StringComparison.Ordinal) && item.value == value &&
                target.is_collected && !dropsByNetId.TryGetValue(netId, out _) &&
                removedDropNetIds.Contains(netId);
        }

        // A big item (item_size above 1) is carried overhead by the native
        // interaction (BaseCharacterComponent.TryOtherInteractions), which sets
        // it collected without calling CollectDrop and so never asks for a
        // claim. Its collect frame is the one a claim cannot back.
        internal static bool IsCarryClassItem(string itemId)
        {
            if (string.IsNullOrEmpty(itemId))
                return false;
            try
            {
                return GameBalance.me?.GetDataOrNull<ItemDefinition>(itemId)?.is_big == true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The collector receives the shared progression tool through vanilla
        /// drop collection, not through the observer adapter. Record the same
        /// per-character receipt once the item is actually in the local
        /// inventory, so a later remote collect cannot grant a second copy after
        /// the collector drops or consumes the original.
        /// </summary>
        private static void TryRecordSharedProgressionCollectorReceipt(
            string itemId)
        {
            if (!string.Equals(itemId, SharedCemeteryShovelId,
                    StringComparison.Ordinal))
                return;
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out _, out WorldGameObject player, out _))
                return;
            Item personal = player?.data;
            if (personal == null ||
                personal.GetParam(SharedCemeteryShovelReceiptId, 0f) >= 0.5f ||
                !ContainsPersonalItem(personal, itemId))
                return;

            personal.SetParam(SharedCemeteryShovelReceiptId, 1f);
            PlayerParamSync.Instance?.MarkDirty();
        }

        /// <summary>
        /// Gerry's first shovel is emitted as an ordinary ground drop by vanilla.
        /// Ground-drop ownership is otherwise personal, but this particular tool is
        /// a shared-progression grant: every player must be able to perform the
        /// burial objective after any one player completes Gerry's dialogue.
        /// </summary>
        private static void EnsureSharedProgressionDrop(
            string itemId,
            int value,
            CSteamID collector)
        {
            if (!string.Equals(
                    itemId,
                    SharedCemeteryShovelId,
                    StringComparison.Ordinal) ||
                value <= 0)
            {
                return;
            }

            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle characterHandle,
                    out WorldGameObject player,
                    out CharacterHandleFailure handleFailure))
            {
                CoopMod.Logger.LogWarning(
                    "[CombatSync] Refused shared Gerry shovel adapter: local " +
                    $"character handle unavailable ({handleFailure})");
                return;
            }
            Item personal = player.data;
            if (personal == null)
                return;
            SharedProgressionRewardReceiptDecision decision =
                SharedProgressionRewardReceiptPolicy.Decide(
                    personal.GetParam(SharedCemeteryShovelReceiptId, 0f) >= 0.5f,
                    ContainsPersonalItem(personal, itemId));
            if (decision == SharedProgressionRewardReceiptDecision.AlreadyReceived)
                return;
            if (decision == SharedProgressionRewardReceiptDecision.AdoptExistingItem)
            {
                // A profile created before this receipt exists already carries
                // the adapter's reward. Adopt that allocation as this actor's
                // settled entitlement; never mint a second copy.
                personal.SetParam(SharedCemeteryShovelReceiptId, 1f);
                PlayerParamSync.Instance?.MarkDirty();
                CoopMod.Logger.LogInfo(
                    "[CombatSync] Adopted the existing shared Gerry shovel as " +
                    "the local actor's recorded entitlement");
                return;
            }

            var reward = new Item(itemId, 1);
            if (!player.AddToInventory(reward))
            {
                CoopMod.Logger.LogWarning(
                    "[CombatSync] Could not grant shared Gerry shovel after " +
                    $"{collector} collected it; local inventory rejected the item");
                return;
            }

            if (!JoinerProfileManager.IsOwnedByCharacter(
                    characterHandle,
                    reward))
            {
                // The item may already be installed, so a later attempt must be
                // allowed to adopt it rather than mint another copy.
                CoopMod.Logger.LogWarning(
                    "[CombatSync] Shared Gerry shovel adapter could not verify " +
                    "the recipient Steam-ID inventory after grant");
                return;
            }

            personal.SetParam(SharedCemeteryShovelReceiptId, 1f);
            PlayerParamSync.Instance?.MarkDirty();

            // Vanilla DropResGameObject.CollectDrop auto-equips a newly collected
            // tool when that equipment slot is empty. The shared grant bypasses
            // CollectDrop, so mirror that side effect for the non-collector too.
            player.TryEquipPickupedDrop(reward, true);
            DropCollectGUI.OnDropCollected(reward);
            JoinerProfileManager.NotifyPersonalInventoryChanged(
                "shared Gerry shovel");
            CoopMod.Logger.LogInfo(
                "[CombatSync] Granted shared Gerry shovel locally after " +
                $"{collector} collected the progression drop");
        }

        private static bool ContainsPersonalItem(
            Item root,
            string itemId)
        {
            if (root == null || string.IsNullOrEmpty(itemId))
                return false;
            return ContainsPersonalItem(root.inventory, itemId, 0) ||
                   ContainsPersonalItem(
                       root.secondary_inventory,
                       itemId,
                       0);
        }

        private static bool ContainsPersonalItem(
            List<Item> items,
            string itemId,
            int depth)
        {
            if (items == null || depth > 4)
                return false;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null)
                    continue;
                if (item.value > 0 &&
                    string.Equals(
                        item.id,
                        itemId,
                        StringComparison.Ordinal))
                {
                    return true;
                }
                if (ContainsPersonalItem(
                        item.inventory,
                        itemId,
                        depth + 1) ||
                    ContainsPersonalItem(
                        item.secondary_inventory,
                        itemId,
                        depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        private void HandleWgoDurabilityChange(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            // A durability change is accepted only from a current lobby member of this session.
            if (SteamP2PManager.Instance?.IsCurrentLobbyMember(senderID) != true) return;
            ApplyEchoSuppress();

            if (!WgoFieldUpdatePolicy.TryReadBatchCount(reader, out int count)) return;

            ApplyRemoteState(() =>
            {
                for (int i = 0; i < count; i++)
                {
                    long uid = reader.ReadInt64();
                    float newDurability = reader.ReadSingle();

                    if (!WgoFieldUpdatePolicy.TryNormalizeDurability(
                            newDurability, out float applied))
                        continue;

                    var wgo = FindWgoByUniqueId(uid);
                    if (!WgoFieldUpdatePolicy.AllowsFieldApplication(
                            wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                        continue;

                    if (wgo.data != null)
                    {
                        wgo.data.durability = applied;
                    }
                }
            });
        }

        private void HandleDropPosition(BinaryReader reader, CSteamID senderID)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !CheckSequence(reader, senderID)) return;

            string itemId = BoundedBinaryReads.ReadString(reader);
            int value = reader.ReadInt32();
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            float z = reader.ReadSingle();
            string netId = ReadOptionalString(reader);

            if (!WgoFieldUpdatePolicy.IsFiniteValue(x) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(y) ||
                !WgoFieldUpdatePolicy.IsFiniteValue(z))
                return;

            var pos = new Vector3(x, y, z);
            DropResGameObject drop = ResolveDrop(netId, itemId, value, pos);
            if (drop == null || drop.transform == null)
            {
                // Observer only: ResolveDrop drops a frame that names an id
                // this machine has no drop for, and the first few are logged
                // within a fixed budget. No outcome reads that log.
                LogRefusedDropMovement(senderID, netId, itemId, drop);
                return;
            }

            drop.transform.position = pos;
            RegisterDrop(netId, drop);
            lastDropPositions[drop.GetInstanceID()] = pos;
        }

        private void HandleWgoProgressChange(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            ApplyEchoSuppress();

            if (!WgoFieldUpdatePolicy.TryReadBatchCount(reader, out int count)) return;

            ApplyRemoteState(() =>
            {
                for (int i = 0; i < count; i++)
                {
                    long uid = reader.ReadInt64();
                    float newProgress = reader.ReadSingle();

                    if (!WgoFieldUpdatePolicy.TryNormalizeProgress(
                            newProgress, out float applied))
                        continue;

                    var wgo = FindWgoByUniqueId(uid);
                    if (!WgoFieldUpdatePolicy.AllowsFieldApplication(
                            wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                        continue;

                    var workIndicator = WorkIndicatorSync.Instance;
                    if (workIndicator != null)
                    {
                        applied = workIndicator.ClampIncomingProgress(
                            wgo,
                            applied);
                    }
                    // The shared clamp can return a target-relative value,
                    // so progress keeps its own final clamp to [0, 1].
                    wgo.progress = Mathf.Clamp01(applied);
                }
            });
        }

        private void HandleWgoHitReaction(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;

            long uid = reader.ReadInt64();
            float damageDirection = reader.ReadSingle();

            // A non-finite or out-of-domain direction must never reach the
            // animator; drop the whole reaction, not just the parameter.
            if (!WgoEffectAdmissionPolicy.TryNormalizeDamageDirection(
                    damageDirection, out float appliedDirection))
                return;

            ApplyRemoteState(() =>
            {
                var wgo = FindWgoByUniqueId(uid);
                // Vanilla never runs a hit reaction on a dead WGO, so a late
                // reaction must not override the dying presentation or
                // re-register HP bars for a corpse.
                if (!WgoEffectAdmissionPolicy.AllowsEffectApplication(
                        wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                    return;
                ObserveWgoReach(CombatReachKind.HitReaction, senderID, wgo);
                if (wgo.components == null)
                    return;

                // Vanilla's OnWasDamaged dereferences components.animator
                // unguarded; keep the precondition on our side of the call.
                if (wgo.components.character != null &&
                    wgo.components.character.enabled &&
                    wgo.components.animator != null)
                {
                    wgo.components.character.OnWasDamaged(appliedDirection);
                }
                if (wgo.components.hp != null && wgo.components.hp.enabled)
                {
                    EnemiesHPBarsManager.me?.AddIfNeeded(wgo);
                }
            });
        }

        private void HandleWgoDeathAnimation(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;

            // Revision 60: the frame is the sender's claim on one object
            // state. The sender is the claimant, so a frame can claim only for
            // the game that sent it.
            if (!CombatDeathFrameCodec.TryRead(reader, out long uid, out string objId,
                    out CombatDeathBinding binding))
                return;
            // Both sides of a tie read the lobby role from the same source,
            // the Steam lobby owner, so while both games see the same owner
            // they cannot both win or both lose.
            bool senderIsHost = SteamP2PManager.IsExactCurrentLobbyOwner(senderID);
            bool localIsHost = SteamP2PManager.IsExactCurrentLobbyOwner(new CSteamID(LocalSteamId()));

            ApplyRemoteState(() =>
            {
                var wgo = FindWgoByUniqueId(uid);
                // A frame for another object state belongs to a death this
                // object has already left (a replacement under the same unique
                // id) and must never zero it. A live claim of this game's own
                // on the same state is settled before the admission below,
                // which would refuse the frame for the dead flag this game's
                // own dying animation set: both claimants apply the same order.
                bool objectIdMatches = wgo != null &&
                    string.Equals(wgo.obj_id, objId, StringComparison.Ordinal);
                // Who may claim, which target, once: the claim check runs before
                // the tie order or any presentation, and a refused claim zeroes,
                // marks, records and suppresses nothing.
                // A shared mob's death comes only from the killer the host named.
                if (!MayAdmitSharedMobDeathClaim(wgo, senderID.m_SteamID))
                    return;
                if (!AdmitIncomingDeathClaim(
                        wgo, uid, objId, senderID.m_SteamID, IsAdmittedCombatPeer(senderID)))
                    return;
                ObserveWgoReach(CombatReachKind.DeathClaim, senderID, wgo);
                bool hasLiveLocalClaim = objectIdMatches && !wgo.is_player &&
                    HasLiveLocalDeathClaim(uid, objId);
                DeathClaimWinner tieWinner = hasLiveLocalClaim
                    ? DeathClaimPolicy.Winner(
                        LocalSteamId(), localIsHost, senderID.m_SteamID, senderIsHost)
                    : DeathClaimWinner.Neither;
                switch (DeathClaimPolicy.ResolveIncoming(
                    wgo != null, wgo?.is_player == true, objectIdMatches,
                    hasLiveLocalClaim, tieWinner))
                {
                    case DeathFrameOutcome.Admit:
                        break;
                    case DeathFrameOutcome.LocalClaimLoses:
                        LoseLocalDeathClaim(wgo);
                        // Only an admitted frame for a current live target may
                        // settle this game's object-death claim or the host's
                        // reservation. Rejected frames leave those records alone.
                        ObjectDeaths.OnDeathFrame(
                            senderID.m_SteamID, uid, objId, binding, Time.realtimeSinceStartup);
                        CoopMod.Logger.LogInfo(
                            $"{LogPrefix} Death of uid={uid} lost a tie to {senderID}");
                        return;
                    case DeathFrameOutcome.LocalClaimWins:
                        CoopMod.Logger.LogInfo(
                            $"{LogPrefix} Death of uid={uid} won a tie against {senderID}");
                        return;
                    default:
                        return;
                }

                // A dying mob may already carry the native dead flag while
                // its local death claim is still live. Resolve that tie first
                // so a losing claimant suppresses the activity's rewards.
                if (!WgoEffectAdmissionPolicy.AllowsEffectApplication(
                        wgo != null, wgo?.is_player == true, wgo?.is_dead == true))
                    return;

                // The target and authenticated claimant passed admission, and
                // this game's live claim did not beat the sender's claim.
                ObjectDeaths.OnDeathFrame(
                    senderID.m_SteamID, uid, objId, binding, Time.realtimeSinceStartup);
                // The admitted death settles the host's shared-work record for this object (decision 106).
                ReleaseSharedWorkForDeath(uid, objId);
                // The game marks an object dead only when it dies through its
                // dying animation. Any other object goes straight to its
                // zero-health activity, which the sender runs and the host's
                // replacement or destroy brings here: it takes health zero with
                // its zero-health latch cleared, so this game never runs that
                // activity a second time, and is not marked dead, so the
                // replacement, installed on the same object, is not left
                // frozen. Only if the latch cannot be cleared is it marked dead,
                // as before.
                bool isDefaultType = IsDefaultTypeObject(wgo);
                if (!WgoEffectAdmissionPolicy.UsesDyingPresentation(
                        isDefaultType, !isDefaultType && HasDyingTrigger(wgo)) &&
                    TryClearZeroHpLatch(wgo))
                {
                    wgo.hp = 0f;
                    return;
                }

                wgo.hp = 0f;
                wgo.is_dead = true;
                // The sender runs the object's zero-health activity. This game
                // plays the presentation, and its own dying animation runs the
                // activity at its end: the record suppresses that activity's
                // drops and awards, and the cleared latch keeps this game's
                // health component from starting it a second time.
                NoteRemoteDeath(wgo);
                TryClearZeroHpLatch(wgo);

                if (wgo.components != null)
                {
                    if (wgo.components.character != null && wgo.components.character.enabled)
                    {
                        var character = wgo.components.character;
                        if (character.attack != null && character.attack.performing_attack)
                        {
                            character.attack.InterruptAttack();
                        }
                        character.StopMovement();
                        character.SetAnimationState(CharAnimState.Dying, ItemDefinition.ItemType.None);
                        if (character.body != null)
                        {
                            character.body.bodyType = RigidbodyType2D.Static;
                        }
                    }

                    if (wgo.components.animator != null)
                    {
                        try { wgo.components.animator.SetTrigger("do_dying"); }
                        catch { }
                    }

                    if (wgo.components.combat != null &&
                        wgo.components.combat.combat_colliders != null)
                    {
                        foreach (var cc in wgo.components.combat.combat_colliders)
                        {
                            if (cc != null) cc.gameObject.SetActive(false);
                        }
                    }
                }

                CoopMod.Logger.LogInfo($"{LogPrefix} Applied WgoDeathAnimation: uid={uid}");
            });
        }

        // A peer this lobby currently admits: a member that is not this game, has
        // passed compatibility validation and has not been released, the lobby
        // owner included. A claim from anyone else has no claimant.
        private static bool IsAdmittedCombatPeer(CSteamID peer)
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null || peer == CSteamID.Nil)
                    return false;
                CSteamID[] admitted = transport.GetCurrentAdmittedRemotePeers();
                for (int i = 0; i < admitted.Length; i++)
                    if (admitted[i] == peer)
                        return true;
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Read the way WorldGameObject.DoPreZeroHPActivity reads them: a
        // Default-type definition, and a trigger parameter named "do_dying" on
        // the object's animator. A definition or animator the receiver cannot
        // read counts as Default type and as no trigger, so nothing is marked
        // dead on a guess.
        private static bool IsDefaultTypeObject(WorldGameObject wgo)
        {
            try
            {
                return wgo?.obj_def == null ||
                    wgo.obj_def.type == ObjectDefinition.ObjType.Default;
            }
            catch
            {
                return true;
            }
        }

        // HPActionComponent runs an object's zero-health activity once its
        // health is no longer positive while this latch is set, and re-arms it
        // whenever the health is positive again (a replacement starts at full
        // health). An object without the component has no such trigger.
        private static readonly System.Reflection.FieldInfo ZeroHpLatch =
            typeof(HPActionComponent).GetField(
                "_hp_was_positive",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Phase B: health a remote update brings to zero would let this game's
        // own HPActionComponent run the object's zero-health activity (its
        // rewards for this game's own player, its drops, its replacement and
        // its scripts), which the claimant already runs, and from revision 60
        // it would make this game claim a death it did not cause. The death
        // animation (sub-type 7), sent as the claimant's object reaches zero,
        // carries every zero-health transition and clears the latch, so a zero
        // from a field update is written only to an object without a health
        // component, which has no zero-health trigger. A zero that arrives
        // after the object was replaced (a co-worker's last swings) therefore
        // never leaves the replacement stuck at zero either.
        internal static bool MayWriteRemoteZeroHp(WorldGameObject wgo)
        {
            if (wgo == null)
                return false;
            try
            {
                return wgo.components?.hp == null;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryClearZeroHpLatch(WorldGameObject wgo)
        {
            try
            {
                HPActionComponent hp = wgo?.components?.hp;
                if (hp == null)
                    return true;
                if (ZeroHpLatch == null)
                    return false;
                ZeroHpLatch.SetValue(hp, false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasDyingTrigger(WorldGameObject wgo)
        {
            try
            {
                var animator = wgo?.components?.animator;
                if (animator == null)
                    return false;
                foreach (AnimatorControllerParameter parameter in animator.parameters)
                {
                    if (parameter.type == AnimatorControllerParameterType.Trigger &&
                        parameter.name == "do_dying")
                    {
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        internal static void ApplyRemoteState(Action action)
        {
            bool wasApplying = IsApplyingRemoteState;
            IsApplyingRemoteState = true;
            try
            {
                action();
            }
            finally
            {
                IsApplyingRemoteState = wasApplying;
            }
        }

        private static WorldGameObject FindWgoByUniqueId(long uniqueId)
        {
            if (WGORegistry.Instance != null && WGORegistry.Instance.TryGet(uniqueId, out var indexed))
                return indexed;

            if (WorldMap.objs == null) return null;
            for (int i = 0; i < WorldMap.objs.Count; i++)
            {
                var wgo = WorldMap.objs[i];
                if (wgo != null && wgo.unique_id == uniqueId)
                    return wgo;
            }
            return null;
        }

        private void PruneDropCreateBroadcasts()
        {
            if (recentDropCreateBroadcasts.Count == 0)
                return;

            float cutoff = Time.realtimeSinceStartup - DropCreateBroadcastRememberSeconds;
            var stale = new List<int>();
            foreach (var pair in recentDropCreateBroadcasts)
            {
                if (pair.Value < cutoff)
                    stale.Add(pair.Key);
            }

            for (int i = 0; i < stale.Count; i++)
                recentDropCreateBroadcasts.Remove(stale[i]);
        }

        private void PruneDropCollectBroadcasts()
        {
            if (recentDropCollectBroadcasts.Count == 0)
                return;

            float cutoff = Time.realtimeSinceStartup - DropCollectRememberSeconds;
            var stale = new List<int>();
            foreach (var pair in recentDropCollectBroadcasts)
            {
                if (pair.Value < cutoff)
                    stale.Add(pair.Key);
            }

            for (int i = 0; i < stale.Count; i++)
                recentDropCollectBroadcasts.Remove(stale[i]);
        }

        private string EnsureDropNetId(DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsUsableDrop(drop))
                return string.Empty;

            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            object lease = dropIdentityLease;
            int instanceId = drop.GetInstanceID();
            if (!IsCapturedDropIdentityLifetimeCurrent(lifetime, lease))
                return string.Empty;
            if (lifetime.TryGetDropNetId(instanceId, drop, out string existing) &&
                !string.IsNullOrEmpty(existing))
            {
                return TryRegisterDropOnLifetime(existing, drop, lifetime, lease) &&
                    lifetime.TryGetBinding(existing, out DropResGameObject current, out _) &&
                    ReferenceEquals(current, drop) ? existing : string.Empty;
            }

            ulong owner = lifetime.LocalActorSteamId;
            if (!lifetime.TryAllocateNext(owner, this, lease, out string netId))
                return string.Empty;
            return TryRegisterDropOnLifetime(netId, drop, lifetime, lease) &&
                lifetime.TryGetBinding(netId, out DropResGameObject registered, out _) &&
                ReferenceEquals(registered, drop) ? netId : string.Empty;
        }

        private void RemoveTrackedDrop(string netId, DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent())
                return;
            var aliases = new List<string>();
            if (drop != null)
            {
                int instanceId = drop.GetInstanceID();
                if (dropIdentityLifetime.TryForgetDropInstance(
                        instanceId, drop, this, dropIdentityLease, out string exactNetId) &&
                    string.IsNullOrEmpty(netId))
                    netId = exactNetId;
                lastDropPositions.Remove(instanceId);

                foreach (var pair in dropsByNetId)
                {
                    if (ReferenceEquals(pair.Value, drop))
                        aliases.Add(pair.Key);
                }
            }

            if (!string.IsNullOrEmpty(netId) && !aliases.Contains(netId))
                aliases.Add(netId);

            for (int i = 0; i < aliases.Count; i++)
            {
                if (dropIdentityLifetime.TryMarkRemoved(
                        aliases[i], this, dropIdentityLease))
                    authenticatedHostDropCreates.Remove(aliases[i]);
                ForgetAnnouncedDropCreate(aliases[i]);
            }

            // A canonical removal settles claim state in both directions: the
            // arbiter retires live grants and tombstones these ids, and any
            // local claimant request keyed on one of them is fulfilled or
            // moot (the winner's collect event may be what arrived here).
            PurgeDropClaimStateForIds(aliases);
        }

        private bool RemoveTrackedDropPinned(
            string netId,
            DropResGameObject drop,
            DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease,
            DropIdentityLifetimeScope operationScope,
            Func<bool> isCurrent,
            out string[] removedAliasDropIds)
        {
            removedAliasDropIds = null;
            if (lifetime == null || lease == null || operationScope == null ||
                drop == null || isCurrent == null ||
                !ReferenceEquals(dropIdentityLifetime, lifetime) ||
                !ReferenceEquals(dropIdentityLease, lease) ||
                !lifetime.IsCurrentLease(this, lease) ||
                !lifetime.IsCurrentScope(operationScope) || !isCurrent())
                return false;

            int instanceId = drop.GetInstanceID();
            var aliases = new List<string>();
            foreach (var pair in dropsByNetId)
            {
                if (!ReferenceEquals(pair.Value, drop))
                    continue;
                if (!lifetime.TryGetBinding(
                        pair.Key, out DropResGameObject boundDrop, out _) ||
                    !ReferenceEquals(boundDrop, drop))
                    return false;
                aliases.Add(pair.Key);
            }
            if (!string.IsNullOrEmpty(netId) && !aliases.Contains(netId))
            {
                if (!dropsByNetId.TryGetValue(
                        netId, out DropResGameObject tracked) ||
                    !ReferenceEquals(tracked, drop) ||
                    !lifetime.TryGetBinding(
                        netId, out DropResGameObject requestedBoundDrop, out _) ||
                    !ReferenceEquals(requestedBoundDrop, drop))
                    return false;
                aliases.Add(netId);
            }
            if (aliases.Count == 0 ||
                !lifetime.TryGetDropNetId(instanceId, drop, out string _) ||
                !isCurrent())
                return false;

            // The host route pins the original lease and does not call the
            // general removal helper, which may reacquire a replacement world
            // after a receipt callback.
            if (!lifetime.TryForgetDropInstance(
                    instanceId, drop, this, lease, out string _))
                return false;
            lastDropPositions.Remove(instanceId);
            for (int i = 0; i < aliases.Count; i++)
            {
                string alias = aliases[i];
                if (!lifetime.TryMarkRemoved(alias, this, lease))
                    return false;
                authenticatedHostDropCreates.Remove(alias);
            }
            PurgeDropClaimStateForIds(aliases);
            removedAliasDropIds = new string[aliases.Count];
            aliases.CopyTo(removedAliasDropIds, 0);
            return true;
        }

        private static void FinalizeDropRemoval(
            DropResGameObject drop,
            bool removeFromDropsList)
        {
            if (drop == null)
                return;

            drop.is_collected = true;
            if (drop.res != null) WorldMap.OnDropItemRemoved(drop.res);
            drop.DestroyLinkedHint();

            if (DropResGameObject.currently_higlighted_obj == drop)
            {
                DropResGameObject.currently_higlighted_obj = null;
            }

            if (removeFromDropsList)
            {
                DropsList.me?.drops?.Remove(drop);
                if (drop.gameObject != null)
                {
                    drop.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(drop.gameObject);
                }
            }
            else if (drop.gameObject != null)
            {
                // Local collection can occur from inside DropsList.UpdateMe.
                // Leave list removal to that loop to avoid mutating its collection
                // while it is indexing it, but hide the object immediately.
                drop.gameObject.SetActive(false);
            }
        }

        private static float GetDropMatchDistance(string itemId, float defaultDistance)
        {
            return string.Equals(itemId, "body", StringComparison.Ordinal)
                ? BodyDropMatchDistance
                : defaultDistance;
        }

        private static string ReadOptionalString(BinaryReader reader)
        {
            if (reader == null || reader.BaseStream == null || reader.BaseStream.Position >= reader.BaseStream.Length)
                return string.Empty;

            try
            {
                return BoundedBinaryReads.ReadString(reader);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool TryDeserializeDropItem(
            string itemJson,
            string expectedItemId,
            int expectedValue,
            out Item item)
        {
            item = null;
            if (string.IsNullOrEmpty(itemJson) ||
                itemJson.Length > MaxDropItemJsonLength)
            {
                LogDropItemStateRefusal(
                    "Rejected missing or oversized drop item state");
                return false;
            }

            if (!BoundedItemJson.TryDeserialize(
                    itemJson,
                    emptyCreatesDefaultItem: false,
                    ownershipContext:
                        ItemOwnershipContext.CampaignWorldState,
                    out item,
                    out string error))
            {
                LogDropItemStateRefusal(
                    "Rejected unsafe drop item state: " + error);
                return false;
            }

            if (item == null || item.IsEmpty() || item.definition == null ||
                !string.Equals(
                    item.id,
                    expectedItemId,
                    StringComparison.Ordinal) ||
                item.value != expectedValue)
            {
                LogDropItemStateRefusal(
                    "Rejected inconsistent drop item envelope");
                item = null;
                return false;
            }

            return true;
        }

        private static DropResGameObject FindMatchingDrop(string itemId, int value, Vector3 pos, float maxDistance)
        {
            if (string.IsNullOrEmpty(itemId))
                return null;

            DropResGameObject closest = null;
            float closestSqr = maxDistance * maxDistance;

            List<DropResGameObject> trackedDrops = DropsList.me?.drops;
            if (trackedDrops != null)
            {
                for (int i = 0; i < trackedDrops.Count; i++)
                    ConsiderDrop(trackedDrops[i], itemId, value, pos, ref closest, ref closestSqr);
            }

            if (MainGame.me?.world_root != null)
            {
                var sceneDrops = MainGame.me.world_root.GetComponentsInChildren<DropResGameObject>(true);
                for (int i = 0; i < sceneDrops.Length; i++)
                    ConsiderDrop(sceneDrops[i], itemId, value, pos, ref closest, ref closestSqr);
            }

            return closest;
        }

        private static void ConsiderDrop(
            DropResGameObject drop,
            string itemId,
            int value,
            Vector3 pos,
            ref DropResGameObject closest,
            ref float closestSqr)
        {
            if (drop == null || drop.is_collected || drop.res == null ||
                CombatSync.Instance?.IsFloorOwnedDrop(drop) == true)
                return;
            if (drop.res.id != itemId)
                return;
            if (value > 0 && drop.res.value != value)
                return;

            Vector3 dropPos = GetDropPosition(drop);
            float distSqr = (dropPos - pos).sqrMagnitude;
            if (distSqr < closestSqr)
            {
                closestSqr = distSqr;
                closest = drop;
            }
        }

        private static bool IsUsableDrop(DropResGameObject drop)
        {
            return drop != null && !drop.is_collected && drop.res != null;
        }

        private static Vector3 GetDropPosition(DropResGameObject drop)
        {
            if (drop == null)
                return Vector3.zero;

            try
            {
                return drop.pos;
            }
            catch
            {
                return drop.transform != null ? drop.transform.position : Vector3.zero;
            }
        }
    }
}
