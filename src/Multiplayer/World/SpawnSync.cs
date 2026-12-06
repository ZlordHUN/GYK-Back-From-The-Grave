using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class SpawnSync : SyncBehaviour
    {
        public static SpawnSync Instance => GetInstance<SpawnSync>();
        public const string BuildingPreviewCapabilityKey = "bprev";
        public const string BuildingPreviewCapabilityValue = "1";
        internal static bool IsApplyingCanonicalWgoState { get; private set; }

        // Version 6 (EE): the building placement request carries the zone take after its object JSON.
        private const int MaxSerializedWgoBytes = 4 * 1024 * 1024;
        private const byte SubWgoSpawned = 0;
        private const byte SubWgoReplaced = 1;
        private const byte SubFlowPlacementRequest = 2;
        private const byte SubWgoReplaceRequest = 4;
        private const byte SubBuildingPlacementRequest = 5;
        private const byte SubCanonicalBuildingPlacement = 6;
        private const byte SubBuildingPreviewRequest = 7;
        private const byte SubCanonicalBuildingPreview = 8;
        private const byte SubBuildingPreviewEndRequest = 9;
        private const byte SubCanonicalBuildingPreviewEnd = 10;
        private const byte SubCutsceneActorSpawnRequest = 11;
        private const byte SubCanonicalCutsceneActorSpawn = 12;
        private const byte SubPuffFxRequest = 13;
        private const byte SubCanonicalPuffFx = 14;
        private const byte SubInteractionEventsRequest = 15;
        private const byte SubCanonicalInteractionEvents = 16;
        private const long TemporaryPlacementIdMin = 1000000000L;
        private const long TemporaryPlacementIdMax = 1499999999L;
        private const float PlacementRetrySeconds = 2f;
        private const float SceneSpawnSweepSeconds = 1f;
        private const int MaxPendingBuildingPlacements = 64;
        private const float HostSpawnSettleSeconds = 0.05f;
        private const float PreviewSendIntervalSeconds = 0.08f;
        private const float PreviewHeartbeatSeconds = 0.5f;
        private const float PreviewTimeoutSeconds = 3f;
        private const float PreviewGridEndGraceSeconds = 0.4f;
        private const int PreviewEndRepeatCount = 3;
        private const int MaxPreviewFootprintCells = 512;
        /// <summary>The object vanilla floats as the cursor of build-mode remove mode (BuildModeLogics.EnterRemoveMode).</summary>
        private const string RemoveModeCursorObjId = "_cursor";
        private const float PuffFxRelayDedupeSeconds = 0.5f;
        private const int MaxInteractionEvents = 64;
        private const int MaxInteractionEventLength = 256;
        private static uint nextBuildingPreviewSession =
            unchecked((uint)Environment.TickCount);

        private sealed class PendingBuildingPlacement
        {
            public long TemporaryUniqueId;
            public WorldGameObject Wgo;
            public string RequestObjId;
            public string RequestJson;
            public List<ZoneTakeEntry> ZoneTake = new List<ZoneTakeEntry>();
            public object SequenceOperation;
            public float NextRetryAt;
            public int Attempts;
            public bool DeferredMutation;

            // What the host was asked to create, read when the request was taken: what a copy of it has to match.
            public SpawnSyncCreation Creation;
        }

        private sealed class BuildingPreviewState
        {
            public uint Session;
            public uint LastSequence;
            public bool Ended;
            public string ObjId;
            public string ZoneId;
            public string CustomSubZoneId;
            public WorldGameObject Wgo;
            public float LastUpdateAt;
        }

        private sealed class PendingCutsceneActorSpawn
        {
            public WorldGameObject Wgo;
            public object SequenceOperation;
            public float SendAt;
        }

        private sealed class PendingHostWgoSpawn
        {
            public WorldGameObject Wgo;
            public object SequenceOperation;
            public float SendAt;
        }

        private struct BuildingPreviewPose
        {
            public string ObjId;
            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            public int Variation;
            public int Variation2;
            public bool CanBuild;
            public string ZoneId;
            public string CustomSubZoneId;
            public List<Vector2> FootprintCells;
        }

        private static readonly FieldInfo CurrentBuildZoneIdField =
            AccessTools.Field(typeof(BuildModeLogics), "_cur_build_zone_id");
        private static readonly FieldInfo FloatingFlowGridCellsField =
            AccessTools.Field(typeof(FloatingWorldGameObject), "_cells");

        private readonly Dictionary<long, PendingBuildingPlacement> pendingBuildingPlacements =
            new Dictionary<long, PendingBuildingPlacement>();
        // Guest, note DE: the scene spawns whose write is out and whose answer is not delivered yet, by temporary ID (guide P1-02).
        private readonly SpawnSyncSceneSpawnBook pendingSceneSpawns = new SpawnSyncSceneSpawnBook();
        private float nextSceneSpawnSweepAt;
        private long inFlightBuildingPlacementId;
        private readonly SpawnSyncPlacementAdmission buildingPlacementAdmission =
            new SpawnSyncPlacementAdmission();
        private readonly Dictionary<ulong, BuildingPreviewState> remoteBuildingPreviews =
            new Dictionary<ulong, BuildingPreviewState>();
        private readonly Dictionary<int, PendingCutsceneActorSpawn> pendingCutsceneActorSpawns =
            new Dictionary<int, PendingCutsceneActorSpawn>();
        private readonly Dictionary<int, PendingHostWgoSpawn> pendingHostWgoSpawns =
            new Dictionary<int, PendingHostWgoSpawn>();
        private readonly Dictionary<long, ulong> sceneSpawnOrigins =
            new Dictionary<long, ulong>();
        private readonly HashSet<int> sentCutsceneActorSpawns =
            new HashSet<int>();
        private readonly Dictionary<long, float> lastPuffFxRelayAt =
            new Dictionary<long, float>();
        private readonly Dictionary<long, float> lastBishopStockBroadcastAt =
            new Dictionary<long, float>();
        private long nextTemporaryPlacementId = TemporaryPlacementIdMax;
        private WorldGameObject localBuildingPreview;
        private uint localPreviewSession;
        private uint localPreviewSequence;
        private float nextPreviewSendAt;
        private float lastPreviewSentAt;
        private bool localPreviewDirty;
        private bool hasLastPreviewPose;
        private BuildingPreviewPose lastPreviewPose;
        private ulong presentedRemoteBuilder;
        private string presentedRemoteBuildZone = string.Empty;
        private float remoteBuildGridHideAt;
        private WorldZone presentedRemoteQualityZone;
        private readonly Dictionary<WorldGameObject, bool>
            remoteQualityHintOriginalStates =
                new Dictionary<WorldGameObject, bool>();

        protected override string LogPrefix => "[SpawnSync]";

        /// <summary>
        /// Steam's receive API does not report whether a packet was sent reliable or
        /// unreliable. Identify the transient preview envelopes precisely so RNET's
        /// mixed-lane guard admits them without admitting ordinary reliable SpawnSync.
        /// </summary>
        internal static bool IsBuildingPreviewWirePacket(byte[] data, int length)
        {
            const int envelopeHeaderBytes = 5; // Op byte + Int32 payload length.
            if (data == null || length < envelopeHeaderBytes + 2 ||
                length > data.Length || data[0] != (byte)Op.SpawnSync)
            {
                return false;
            }

            int payloadLength = BitConverter.ToInt32(data, 1);
            if (payloadLength != length - envelopeHeaderBytes ||
                data[envelopeHeaderBytes] != PayloadVersion)
            {
                return false;
            }

            byte subType = data[envelopeHeaderBytes + 1];
            return subType == SubBuildingPreviewRequest ||
                   subType == SubCanonicalBuildingPreview ||
                   subType == SubBuildingPreviewEndRequest ||
                   subType == SubCanonicalBuildingPreviewEnd;
        }

        protected override void SubscribeEvents()
        {
            // EG: the snapshot capture asks whether a zone container is held for a placement.
            InventorySync.BindZoneTakeHeldProbe(IsZoneTakeHeld);
            InventorySync.BindCraftContainerDeltaHooks();
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnSpawnSyncReceived -= OnSpawnSyncReceived;
                SteamP2PManager.Instance.OnSpawnSyncReceived += OnSpawnSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            InventorySync.BindZoneTakeHeldProbe(null);
            InventorySync.UnbindCraftContainerDeltaHooks();
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnSpawnSyncReceived -= OnSpawnSyncReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            ClearBuildingPreviews();
            pendingBuildingPlacements.Clear();
            pendingSceneSpawns.Clear();
            inFlightBuildingPlacementId = 0L;
            pendingBuildingIntent = null;
            ClearZoneTakeHolds();
            buildingIntents.Clear();
            buildingPayments.Clear();
            removals.Clear();
            dismantleSum.Clear();
            pendingRemovals.Clear();
            buildingPlacementAdmission.Reset();
            placementBook.Clear();
            ResetMemberEditObservers();
            pendingCutsceneActorSpawns.Clear();
            pendingHostWgoSpawns.Clear();
            sceneSpawnOrigins.Clear();
            sentCutsceneActorSpawns.Clear();
            lastPuffFxRelayAt.Clear();
            lastBishopStockBroadcastAt.Clear();
            nextTemporaryPlacementId = TemporaryPlacementIdMax;
            ResetNpcWalkState();
        }

        protected override void OnSyncDisabled()
        {
            ResetNpcWalkState();
            ClearBuildingPreviews();
            pendingBuildingPlacements.Clear();
            pendingSceneSpawns.Clear();
            inFlightBuildingPlacementId = 0L;
            pendingBuildingIntent = null;
            ClearZoneTakeHolds();
            buildingIntents.Clear();
            buildingPayments.Clear();
            removals.Clear();
            dismantleSum.Clear();
            pendingRemovals.Clear();
            buildingPlacementAdmission.Reset();
            placementBook.Clear();
            pendingCutsceneActorSpawns.Clear();
            pendingHostWgoSpawns.Clear();
            sceneSpawnOrigins.Clear();
            sentCutsceneActorSpawns.Clear();
            lastPuffFxRelayAt.Clear();
            lastBishopStockBroadcastAt.Clear();
            nextTemporaryPlacementId = TemporaryPlacementIdMax;
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!IsSyncEnabled || !IsOnline)
                    return;
                object updateOperation = CaptureSyncSequenceOperation();
                if (updateOperation == null) return;
    
                float now = Time.realtimeSinceStartup;
                // A member's waiting creation notices and join states of a zombie worker retry here (slice f-zombie-z4a).
                ZombieWorkerNoticeReceiver.RetryWaiting(now);
                FlushPendingHostWgoSpawns(now);
                if (!IsSyncSequenceOperationCurrent(updateOperation)) return;
                FlushPendingCutsceneActorSpawns(now);
                if (!IsSyncSequenceOperationCurrent(updateOperation)) return;
                TickLocalBuildingPreview(now);
                if (!IsSyncSequenceOperationCurrent(updateOperation)) return;
                RemoveTimedOutBuildingPreviews(now);
                if (!IsSyncSequenceOperationCurrent(updateOperation)) return;
                ExpireBuildingIntent(now);
                ExpireZoneTakeHolds(now);
                ForgetEndedSceneSpawns(now);
                TickScheduleWalks(now);
                if (remoteBuildGridHideAt > 0f &&
                    now >= remoteBuildGridHideAt)
                {
                    RefreshRemoteBuildGridPresentation();
                }
    
                if (IsHost || inFlightBuildingPlacementId == 0L ||
                    !pendingBuildingPlacements.TryGetValue(
                        inFlightBuildingPlacementId,
                        out PendingBuildingPlacement inFlight))
                    return;
                // A local WGO may disappear while its request is in flight. Keep the
                // same identity and resend its last serialized request until the host
                // answers; local removal cannot advance the ordered request stream.
                if (inFlight == null || now < inFlight.NextRetryAt) return;
                if (!IsSyncSequenceOperationCurrent(inFlight.SequenceOperation)) return;
                SendBuildingPlacementRequest(inFlight);
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.SpawnSync", __hotSection); }
        }

        /// <summary>
        /// Client previews must not retain a vanilla sequential ID. Every peer loads the
        /// same iterator from the host save, so independently created previews otherwise
        /// reuse IDs belonging to host objects or another builder. Temporary IDs never
        /// leave the requesting client as authoritative world IDs.
        /// </summary>
        internal void PrepareLocalBuildingPreview(WorldGameObject wgo)
        {
            if (!IsSyncEnabled || !IsOnline || wgo == null ||
                string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0" ||
                wgo.GetComponent<RemoteBuildingPreviewMarker>() != null)
            {
                return;
            }

            // Build-mode remove mode floats the "_cursor" object instead of a building. It is shown to the
            // other players like a placement preview, but it is never placed, so it needs no temporary ID.
            if (!IsHost && wgo.obj_id != RemoveModeCursorObjId &&
                !IsTemporaryPlacementId(wgo.unique_id))
            {
                long oldUniqueId = wgo.unique_id;
                long temporaryUniqueId = AllocateTemporaryPlacementId();
                if (temporaryUniqueId == 0L ||
                    !TryRemapWgoUniqueId(wgo, temporaryUniqueId))
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Could not reserve a temporary ID for building preview " +
                        $"uid={oldUniqueId}, obj_id={wgo.obj_id}");
                    return;
                }

                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Reserved client building preview ID: " +
                    $"old_uid={oldUniqueId}, temp_uid={temporaryUniqueId}, obj_id={wgo.obj_id}");
            }

            BeginLocalBuildingPreview(wgo);
        }

        private void BeginLocalBuildingPreview(WorldGameObject wgo)
        {
            if (localBuildingPreview == wgo)
            {
                localPreviewDirty = true;
                return;
            }

            if (localBuildingPreview != null)
                EndLocalBuildingPreview();

            localBuildingPreview = wgo;
            nextBuildingPreviewSession++;
            if (nextBuildingPreviewSession == 0)
                nextBuildingPreviewSession++;
            localPreviewSession = nextBuildingPreviewSession;
            localPreviewSequence = 0;
            nextPreviewSendAt = 0f;
            lastPreviewSentAt = 0f;
            localPreviewDirty = true;
            hasLastPreviewPose = false;
            InventorySync.InvalidateEligibleWgoCache();
            SendLocalBuildingPreview(Time.realtimeSinceStartup);
        }

        internal void NotifyBuildingPreviewChanged(
            WorldGameObject wgo,
            bool canBuild)
        {
            if (!IsSyncEnabled || !IsOnline || wgo == null ||
                wgo.GetComponent<RemoteBuildingPreviewMarker>() != null)
            {
                return;
            }

            if (localBuildingPreview != wgo)
                PrepareLocalBuildingPreview(wgo);
            if (localBuildingPreview != wgo)
                return;

            localPreviewDirty = true;
            float now = Time.realtimeSinceStartup;
            if (now >= nextPreviewSendAt)
                SendLocalBuildingPreview(now, canBuild);
        }

        internal void NotifyBuildingPreviewEnded(WorldGameObject wgo)
        {
            if (wgo == null || localBuildingPreview != wgo)
                return;

            EndLocalBuildingPreview();
        }

        internal void OnPeerLeftLobby(CSteamID peer)
        {
            // EG: a peer leaving ends every zone hold without restoring; the host's state converges the copies.
            ClearZoneTakeHolds();
            // A released member's unplaced building reservations go with it (decision 75).
            // A nil peer holds none, so releasing it changes nothing.
            buildingIntents.ReleaseSender(peer.m_SteamID);
            RecordReleasedBuildingReservations();

            // A departed runner's story walks end on every machine (slice d-npc2).
            ReleaseStoryWalksOfPeer(peer);

            // Decision 95: a departed member's applied removals are forgotten, so a member that joins again
            // can number its removal operations from the bottom without colliding with the host's record.
            // A nil peer has no record (the host never admits sender 0), so releasing it changes nothing.
            removals.ForgetSender(peer.m_SteamID);
            dismantleSum.ForgetSender(peer.m_SteamID);

            // The host forgets which canonical ids this member's temporary ids
            // were given: a member that joins again numbers them from the top.
            if (peer != CSteamID.Nil)
                placementBook.Forget(peer.m_SteamID);

            if (peer == CSteamID.Nil ||
                !remoteBuildingPreviews.TryGetValue(
                    peer.m_SteamID,
                    out BuildingPreviewState state))
            {
                return;
            }

            uint sequence = state.LastSequence + 1;
            if (sequence == 0)
                sequence = state.LastSequence;
            ApplyBuildingPreviewEnd(
                peer.m_SteamID,
                state.Session,
                sequence);

            if (IsHost)
            {
                BroadcastCanonicalBuildingPreviewEnd(
                    peer.m_SteamID,
                    state.Session,
                    sequence,
                    peer);
            }
            DestroyRemoteBuildingPreview(state);
            remoteBuildingPreviews.Remove(peer.m_SteamID);
        }

        private void TickLocalBuildingPreview(float now)
        {
            if (localBuildingPreview == null ||
                localBuildingPreview.is_removed ||
                FloatingWorldGameObject.cur_floating?.wobj != localBuildingPreview)
            {
                if (localBuildingPreview != null)
                    EndLocalBuildingPreview();
                return;
            }

            if (now < nextPreviewSendAt)
                return;

            BuildingPreviewPose current = CaptureBuildingPreviewPose(
                localBuildingPreview,
                FloatingWorldGameObject.can_be_built);
            bool changed = !hasLastPreviewPose ||
                           !PreviewPosesEqual(current, lastPreviewPose);
            if (localPreviewDirty || changed ||
                now - lastPreviewSentAt >= PreviewHeartbeatSeconds)
            {
                SendLocalBuildingPreview(now, current.CanBuild);
            }
        }

        private void SendLocalBuildingPreview(float now, bool? canBuild = null)
        {
            if (localBuildingPreview == null ||
                string.IsNullOrEmpty(localBuildingPreview.obj_id) ||
                localBuildingPreview.obj_id == "0")
            {
                return;
            }

            BuildingPreviewPose pose = CaptureBuildingPreviewPose(
                localBuildingPreview,
                canBuild ?? FloatingWorldGameObject.can_be_built);
            localPreviewSequence++;
            if (localPreviewSequence == 0)
                localPreviewSequence++;

            byte subType = IsHost
                ? SubCanonicalBuildingPreview
                : SubBuildingPreviewRequest;
            byte[] payload = SerializeBuildingPreview(
                subType,
                IsHost ? SteamUser.GetSteamID().m_SteamID : 0UL,
                localPreviewSession,
                localPreviewSequence,
                pose);

            if (IsHost)
                SteamP2PManager.Instance?.BroadcastSpawnPreview(payload);
            else
                SteamP2PManager.Instance?.SendSpawnPreviewToHost(payload);

            lastPreviewPose = pose;
            hasLastPreviewPose = true;
            localPreviewDirty = false;
            lastPreviewSentAt = now;
            nextPreviewSendAt = now + PreviewSendIntervalSeconds;
        }

        private void EndLocalBuildingPreview()
        {
            if (localBuildingPreview == null)
                return;

            localPreviewSequence++;
            if (localPreviewSequence == 0)
                localPreviewSequence++;

            byte subType = IsHost
                ? SubCanonicalBuildingPreviewEnd
                : SubBuildingPreviewEndRequest;
            byte[] payload = SerializeBuildingPreviewEnd(
                subType,
                IsHost ? SteamUser.GetSteamID().m_SteamID : 0UL,
                localPreviewSession,
                localPreviewSequence);

            if (IsSyncEnabled && IsOnline)
            {
                for (int i = 0; i < PreviewEndRepeatCount; i++)
                {
                    if (IsHost)
                        SteamP2PManager.Instance?.BroadcastSpawnPreview(payload);
                    else
                        SteamP2PManager.Instance?.SendSpawnPreviewToHost(payload);
                }
            }

            localBuildingPreview = null;
            localPreviewDirty = false;
            hasLastPreviewPose = false;
            nextPreviewSendAt = 0f;
            lastPreviewSentAt = 0f;
            InventorySync.InvalidateEligibleWgoCache();
        }

        /// <summary>Called after BuildModeLogics.DoPlace has committed the final grid position.</summary>
        internal void NotifyBuildingPlaced(WorldGameObject wgo)
        {
            NotifyBuildingPlaced(wgo, CaptureSyncSequenceOperation());
        }

        internal void NotifyBuildingPlaced(WorldGameObject wgo, object sequenceOperation)
        {
            if (!IsSyncEnabled || !IsOnline || IsApplyingCanonicalWgoState ||
                wgo == null || wgo.is_removed || wgo.is_player ||
                wgo.GetComponent<PlayerComponent>() != null ||
                wgo.GetComponent<RemoteBuildingPreviewMarker>() != null ||
                string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0" ||
                sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(wgo.unique_id, false), wgo) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
            {
                return;
            }

            if (MainGame.me?.world_root != null &&
                !wgo.transform.IsChildOf(MainGame.me.world_root))
            {
                return;
            }
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            if (IsHost)
            {
                SendWgoSpawned(wgo);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Broadcast committed host building placement: " +
                    $"uid={wgo.unique_id}, obj_id={wgo.obj_id}, pos={wgo.transform.position}");
                return;
            }

            // Preview identities are allocated before the player commits a
            // placement. A preview can be delayed or cancelled while another is
            // committed, so mint the request identity at the actual placement
            // boundary and rebind the committed WGO before it enters the ordered
            // request stream.
            foreach (PendingBuildingPlacement existing in pendingBuildingPlacements.Values)
                if (existing != null && ReferenceEquals(existing.Wgo, wgo)) return;
            long approvedOpId = ApprovedBuildingIntentOpId(wgo);
            long temporaryUniqueId = approvedOpId != 0L ? approvedOpId : AllocateTemporaryPlacementId();
            if (temporaryUniqueId == 0L || !TryRemapWgoUniqueId(wgo, temporaryUniqueId))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not reserve a request ID for committed building " +
                    $"uid={wgo.unique_id}, obj_id={wgo.obj_id}");
                return;
            }
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            if (pendingBuildingPlacements.Count >= MaxPendingBuildingPlacements)
            {
                // The Harmony prefix reserves one of these slots before DoPlace
                // can spend resources. Keep a defensive guard for non-native
                // callers; never evict or forget a committed local request.
                CoopMod.Logger.LogError(
                    $"{LogPrefix} Committed building placement exceeded the reserved pending bound " +
                    $"({MaxPendingBuildingPlacements}); retaining its request until a host answer.");
            }
            if (!TrySerializeWgo(wgo, out string initialJson)) return;

            var pending = new PendingBuildingPlacement
            {
                TemporaryUniqueId = temporaryUniqueId,
                Wgo = wgo,
                RequestObjId = wgo.obj_id ?? string.Empty,
                RequestJson = initialJson,
                SequenceOperation = sequenceOperation,
                NextRetryAt = 0f,
                // The creation as the request states it: the object ID sent, and where the object stands now.
                Creation = SpawnSyncCreation.Taken(
                    wgo,
                    temporaryUniqueId,
                    wgo.obj_id ?? string.Empty,
                    wgo.transform.position.x,
                    wgo.transform.position.y,
                    wgo.transform.position.z,
                    sequenceOperation)
            };
            pendingBuildingPlacements[temporaryUniqueId] = pending;
            if (approvedOpId != 0L) CommitApprovedBuildingIntent(temporaryUniqueId);
            SendNextBuildingPlacement();
        }

        /// <summary>
        /// A client reserves a bounded retry slot before the native place call can
        /// consume ingredients. The slot remains reserved through the postfix and
        /// is released by that call's finalizer.
        /// </summary>
        internal bool TryBeginBuildingPlacementAdmission(
            out bool reserved, out object sequenceOperation, out object admissionLifetime)
        {
            reserved = false;
            sequenceOperation = CaptureSyncSequenceOperation();
            admissionLifetime = buildingPlacementAdmission.Lifetime;
            if (!IsSyncEnabled || !IsOnline || IsHost) return true;
            if (sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation))
                return false;
            if (!buildingPlacementAdmission.TryReserve(
                    pendingBuildingPlacements.Count, MaxPendingBuildingPlacements,
                    out admissionLifetime))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Paused a building placement while {MaxPendingBuildingPlacements} " +
                    "committed requests await host answers.");
                try
                {
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                        "[System] Building placement is waiting for the host. Try again when earlier placements are confirmed.");
                }
                catch (Exception) { }
                return false;
            }
            reserved = true;
            if (!IsSyncSequenceOperationCurrent(sequenceOperation))
            {
                buildingPlacementAdmission.Release(admissionLifetime);
                reserved = false;
                return false;
            }
            return true;
        }

        internal bool IsBuildingPlacementSequenceCurrent(object sequenceOperation) =>
            sequenceOperation != null && IsSyncSequenceOperationCurrent(sequenceOperation);

        internal void ReleaseBuildingPlacementAdmission(object admissionLifetime)
        {
            buildingPlacementAdmission.Release(admissionLifetime);
        }

        private void SendNextBuildingPlacement()
        {
            if (IsHost || inFlightBuildingPlacementId != 0L || pendingBuildingPlacements.Count == 0)
                return;
            PendingBuildingPlacement oldest = null;
            foreach (PendingBuildingPlacement candidate in pendingBuildingPlacements.Values)
                if (candidate != null &&
                    (oldest == null || candidate.TemporaryUniqueId > oldest.TemporaryUniqueId))
                    oldest = candidate;
            if (oldest == null) return;
            inFlightBuildingPlacementId = oldest.TemporaryUniqueId;
            SendBuildingPlacementRequest(oldest);
        }

        private void SendBuildingPlacementRequest(PendingBuildingPlacement pending)
        {
            object sequenceOperation = pending?.SequenceOperation ?? CaptureSyncSequenceOperation();
            if (pending == null || ReferenceEquals(pending.Wgo, null) ||
                sequenceOperation == null)
            {
                return;
            }
            string json = pending.RequestJson;
            if (string.IsNullOrEmpty(json)) return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new MemoryStream(jsonBytes.Length + 48))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubBuildingPlacementRequest);
                writer.Write(sequence);
                writer.Write(pending.TemporaryUniqueId);
                writer.Write(pending.RequestObjId ?? string.Empty);
                writer.Write(jsonBytes.Length);
                writer.Write(jsonBytes);
                SpawnSyncZoneTakeRules.Write(writer, pending.ZoneTake);
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }

            pending.Attempts++;
            pending.NextRetryAt = Time.realtimeSinceStartup + PlacementRetrySeconds;
            string action = pending.Attempts == 1 ? "Requested" : "Retried";
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} {action} canonical building placement: " +
                $"temp_uid={pending.TemporaryUniqueId}, " +
                $"attempt={pending.Attempts}");
        }

        /// <summary>
        /// WorldMap.OnAddNewWGO runs inside WorldMap.SpawnWGO, before callers such as
        /// GS.Spawn assign the custom tag and finish initializing the object. Serialize
        /// on a later update so peers receive the completed identity and initial state.
        /// </summary>
        internal void QueueHostWgoSpawn(WorldGameObject wgo)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || !IsHost ||
                IsApplyingCanonicalWgoState || wgo == null || wgo.is_removed ||
                wgo.unique_id <= 0L || wgo.is_player ||
                wgo.GetComponent<PlayerComponent>() != null ||
                string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0" ||
                sequenceOperation == null ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
            {
                return;
            }

            pendingHostWgoSpawns[wgo.GetInstanceID()] =
                new PendingHostWgoSpawn
                {
                    Wgo = wgo,
                    SequenceOperation = sequenceOperation,
                    SendAt = Time.realtimeSinceStartup + HostSpawnSettleSeconds
                };
        }

        private void FlushPendingHostWgoSpawns(float now)
        {
            if (!IsHost || pendingHostWgoSpawns.Count == 0)
                return;

            var instanceIds = new List<int>(pendingHostWgoSpawns.Keys);
            for (int i = 0; i < instanceIds.Count; i++)
            {
                int instanceId = instanceIds[i];
                if (!pendingHostWgoSpawns.TryGetValue(
                        instanceId,
                        out PendingHostWgoSpawn pending) ||
                    pending == null || now < pending.SendAt)
                {
                    continue;
                }

                pendingHostWgoSpawns.Remove(instanceId);
                WorldGameObject wgo = pending.Wgo;
                if (wgo == null || wgo.is_removed || wgo.unique_id <= 0L ||
                    !IsSyncSequenceOperationCurrent(pending.SequenceOperation))
                    continue;

                SendWgoSpawned(wgo);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Broadcast settled host WGO spawn: " +
                    $"uid={wgo.unique_id}, obj_id={wgo.obj_id}, tag={wgo.custom_tag}");
            }
        }

        /// <summary>
        /// Host, note DE: the origin of a spawn that a guest's scene write created on this host. The object's settled broadcast
        /// (<see cref="SendWgoSpawned"/>) then leaves that origin out, since the origin takes the object from the scene answer.
        /// </summary>
        internal void NoteSceneSpawnOrigin(long uniqueId, ulong originSteamId)
        {
            if (!IsHost || uniqueId <= 0L || originSteamId == 0UL)
                return;
            sceneSpawnOrigins[uniqueId] = originSteamId;
        }

        private CSteamID? TakeSceneSpawnOrigin(long uniqueId)
        {
            if (!sceneSpawnOrigins.TryGetValue(uniqueId, out ulong origin))
                return null;
            sceneSpawnOrigins.Remove(uniqueId);
            return new CSteamID(origin);
        }

        /// <summary>
        /// Guest, note DE: gives the object the native spawn just created a temporary ID, before its scene write is sent, so the
        /// object is not held under a sequence ID another machine may use. Returns that ID, or 0 with the object unchanged.
        /// </summary>
        internal long ReserveSceneSpawnTemporaryId(WorldGameObject wgo)
        {
            if (!IsSyncEnabled || !IsOnline || IsHost || wgo == null || wgo.is_removed ||
                wgo.unique_id <= 0L || IsTemporaryPlacementId(wgo.unique_id))
                return 0L;
            long temporaryUniqueId = AllocateTemporaryPlacementId();
            if (temporaryUniqueId == 0L || !TryRemapWgoUniqueId(wgo, temporaryUniqueId))
                return 0L;
            return temporaryUniqueId;
        }

        /// <summary>
        /// Guest, note DE: the scene write was not taken, so nothing will answer it. Its record goes, and the object returns to
        /// the ID the native spawn gave it. Nothing changes when the object already holds another ID.
        /// </summary>
        internal void ReleaseSceneSpawnTemporaryId(WorldGameObject wgo, long temporaryUniqueId, long nativeUniqueId)
        {
            pendingSceneSpawns.Forget(temporaryUniqueId);
            if (wgo == null || wgo.is_removed || wgo.unique_id != temporaryUniqueId || nativeUniqueId <= 0L)
                return;
            TryRemapWgoUniqueId(wgo, nativeUniqueId);
        }

        /// <summary>
        /// Guest, note DE: a scene spawn's write is about to go out, so its creation is recorded first, under the temporary ID
        /// just reserved for it. The host's answer to that write names the canonical ID of what it created, and an answer that
        /// came back at once would find nothing to apply to. A write the lane does not take removes the record again
        /// (<see cref="ReleaseSceneSpawnTemporaryId"/>), and so does every answer, since an answer is delivered once per write.
        /// </summary>
        internal void NoteSceneSpawnWrite(WorldGameObject wgo, long temporaryUniqueId, string objId, Vector3 position)
        {
            if (!IsSyncEnabled || !IsOnline || IsHost || wgo == null || wgo.is_removed ||
                wgo.unique_id != temporaryUniqueId || string.IsNullOrEmpty(objId))
                return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation))
                return;
            if (!pendingSceneSpawns.Record(
                    SpawnSyncCreation.Taken(
                        wgo, temporaryUniqueId, objId, position.x, position.y, position.z, sequenceOperation),
                    out SpawnSyncCreation dropped) ||
                dropped == null)
                return;
            // The book is full, so the oldest creation gives up its answer: its object keeps its temporary ID.
            if (evictedSceneSpawns.Record())
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Dropped the oldest scene spawn record to make room, keeping " +
                    $"{SpawnSyncSceneSpawnBook.Capacity}: temp_uid={dropped.TemporaryUniqueId}, " +
                    $"obj_id '{LaneObserver.Name(dropped.ObjId)}'; that object keeps its temporary ID " +
                    $"(so far: {evictedSceneSpawns.Count})");
        }

        // A scene spawn whose object is destroyed or flagged for removal, or whose session ended, has no answer left that
        // could apply to it. About once a second such records are forgotten. Only sure signals count here: a registry that
        // is merely dirty, or an object that moved under another ID, must not look like a lost object and cost a creation
        // its answer.
        private bool SceneSpawnEnded(SpawnSyncCreation creation)
        {
            var wgo = creation.Wgo as WorldGameObject;
            return wgo == null || wgo.is_removed ||
                   !IsSyncSequenceOperationCurrent(creation.SequenceOperation);
        }

        private void ForgetEndedSceneSpawns(float now)
        {
            if (pendingSceneSpawns.Count == 0 || now < nextSceneSpawnSweepAt)
                return;
            nextSceneSpawnSweepAt = now + SceneSpawnSweepSeconds;
            pendingSceneSpawns.ForgetWhere(SceneSpawnEnded);
        }

        /// <summary>
        /// Guest, note DE: the applied spawn's answer gives the object its canonical ID, by the rule both handlers share
        /// (<see cref="SpawnSyncIdSwap"/>): the ID must be free, or the object under it must be a proven copy of this creation,
        /// which is then discarded while the guest's object keeps its state. Any other holder of the ID refuses the adoption, and the
        /// object stays under its temporary ID. An answer is delivered once per write, so it takes the creation's record here
        /// whatever it says, and it applies only to that record and its own object. A refused answer changes nothing else.
        /// </summary>
        internal void ApplySceneSpawnAnswer(WorldGameObject wgo, long temporaryUniqueId, string objId, byte code, long canonicalUniqueId)
        {
            // An answer is delivered once per write, so its record is taken here, whatever the answer says (note DE).
            if (!pendingSceneSpawns.Take(temporaryUniqueId, out SpawnSyncCreation creation) ||
                !ReferenceEquals(creation.Wgo, wgo))
                return;
            // An answer that names the ID the object already holds changes nothing.
            if (!SceneWriteWire.CarriesSpawnedId(code) || canonicalUniqueId <= 0L || IsTemporaryPlacementId(canonicalUniqueId) ||
                wgo == null || wgo.is_removed || wgo.unique_id != temporaryUniqueId || wgo.obj_id != objId)
                return;
            ApplyRemote(() =>
            {
                if (wgo.is_removed || wgo.unique_id != temporaryUniqueId)
                    return;
                // The object is gone from under its temporary ID, so nothing is left for an answer to apply to.
                if (!ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(temporaryUniqueId, false), wgo))
                    return;
                bool wasApplying = IsApplyingCanonicalWgoState;
                IsApplyingCanonicalWgoState = true;
                try
                {
                    SpawnSyncIdSwap.Outcome adoption = SpawnSyncIdSwap.TrySwap(
                        IdSwapWorld(WriteSceneSpawnAnswerLine),
                        creation,
                        canonicalUniqueId,
                        () => IsSyncSequenceOperationCurrent(creation.SequenceOperation)
                            ? null
                            : "the sync session changed");
                    if (!adoption.Adopted)
                        return;
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} Adopted canonical ID for scene spawn: temp_uid={temporaryUniqueId}, " +
                        $"canonical_uid={canonicalUniqueId}, obj_id={objId}");
                }
                finally
                {
                    IsApplyingCanonicalWgoState = wasApplying;
                }
            });
        }

        // The scene spawn answer is delivered once per write, so each of its lines is written once: there is nothing to count.
        private void WriteSceneSpawnAnswerLine(string kind, string line) =>
            CoopMod.Logger.LogWarning($"{LogPrefix} {line}");

        // The game as <see cref="SpawnSyncIdSwap"/> reads and changes it: the map names the object an ID is registered under,
        // the registry pins an exact registration, and every change of ID goes through the remap primitive. The caller says how
        // a refusal is written: the scene spawn answer writes each of its lines, the placement answer counts its lines by kind.
        private SpawnSyncIdSwapWorld IdSwapWorld(Action<string, string> warn)
        {
            WGORegistry registry = WGORegistry.Instance;
            return new SpawnSyncIdSwapWorld
            {
                Registered = uniqueId => WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false),
                IdOf = target => ((WorldGameObject)target).unique_id,
                IsGone = target => target == null || (WorldGameObject)target == null,
                ObjIdOf = target => ((WorldGameObject)target).obj_id,
                PositionOf = (object target, out float x, out float y, out float z) =>
                {
                    Vector3 position = ((WorldGameObject)target).transform.position;
                    x = position.x;
                    y = position.y;
                    z = position.z;
                },
                TryPin = (target, uniqueId) =>
                {
                    object pin;
                    return registry != null &&
                           registry.TryCaptureCurrentRegistrationIncarnation((WorldGameObject)target, uniqueId, out pin)
                        ? pin
                        : null;
                },
                PinHolds = (target, uniqueId, pin) =>
                    registry != null &&
                    registry.IsCurrentRegistrationIncarnation((WorldGameObject)target, uniqueId, pin),
                AllocateSpareId = AllocateTemporaryPlacementId,
                Remap = (target, uniqueId) => TryRemapWgoUniqueId((WorldGameObject)target, uniqueId),
                Destroy = target => RemoveWgoInstanceWithoutSync((WorldGameObject)target),
                Warn = warn
            };
        }

        /// <summary>
        /// A client-owned FlowScript can create a story NPC that does not exist on the
        /// host yet. Queue the request until the current Flow call stack has unwound so
        /// follow-up nodes have time to assign the actor's custom tag and initial state.
        /// </summary>
        internal void RequestCanonicalCutsceneActorSpawn(WorldGameObject wgo)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || IsHost ||
                IsApplyingCanonicalWgoState || wgo == null || wgo.is_removed ||
                wgo.is_player || wgo.GetComponent<PlayerComponent>() != null ||
                string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0" ||
                !IsNpcDefinition(wgo.obj_id) ||
                !(GraveyardKeeperCoop.Patches.CutsceneSyncPatches
                      .HasLocalNpcVisualAuthority() ||
                  GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches
                      .HasLocalNpcVisualAuthority()) || sequenceOperation == null ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
            {
                return;
            }

            int instanceId = wgo.GetInstanceID();
            if (sentCutsceneActorSpawns.Contains(instanceId))
                return;

            pendingCutsceneActorSpawns[instanceId] =
                new PendingCutsceneActorSpawn
                {
                    Wgo = wgo,
                    SequenceOperation = sequenceOperation,
                    SendAt = Time.realtimeSinceStartup + 0.05f
                };
        }

        /// <summary>
        /// Synchronize a WGO's queued one-shot interaction events. Story flows often
        /// spawn or move an NPC and then add the event in a following node, after the
        /// spawn snapshot was captured. Without this delta the host can save an actor
        /// that exists in the right place but has lost the interaction that advances it.
        /// </summary>
        internal void NotifyInteractionEventsChanged(WorldGameObject wgo)
        {
            if (!IsSyncEnabled || !IsOnline ||
                IsApplyingCanonicalWgoState ||
                SyncBehaviour.GlobalRemoteApplyActive ||
                wgo == null || wgo.is_removed || wgo.is_player ||
                wgo.GetComponent<PlayerComponent>() != null ||
                wgo.unique_id <= 0L ||
                string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0")
            {
                return;
            }

            if (!NativeWgoIdResolver.TryBindCurrentTarget(
                    wgo, out NativeWgoIdResolver.Binding targetIdentity))
                return;

            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null ||
                !IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, wgo)) return;

            ulong originSteamId = SteamUser.GetSteamID().m_SteamID;
            byte subType = IsHost
                ? SubCanonicalInteractionEvents
                : SubInteractionEventsRequest;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            if (!SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, wgo) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            byte[] payload = SerializeInteractionEvents(
                subType,
                sequence,
                originSteamId,
                wgo);

            if (IsHost)
                SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                    () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                        SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, wgo));
            else
                SteamP2PManager.Instance?.SendSpawnSyncToHost(payload,
                    () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                        SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, wgo));

            if (SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, wgo))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Sent interaction-event state: uid={wgo.unique_id}, " +
                    $"obj_id={wgo.obj_id}, events={wgo.custom_interaction_events?.Count ?? 0}");
        }

        /// <summary>
        /// A story node removed one queued event from a world object. Only the
        /// host announces it, as the full event list through the same lane as an
        /// add. A member's removal stays local, as before.
        /// </summary>
        internal void NotifyInteractionEventRemoved(WorldGameObject wgo, bool removed)
        {
            if (!StoryFlowSharedWrites.ShouldAnnounceRemoval(removed, IsHost)) return;
            NotifyInteractionEventsChanged(wgo);
        }

        private void FlushPendingCutsceneActorSpawns(float now)
        {
            if (IsHost || pendingCutsceneActorSpawns.Count == 0)
                return;

            var instanceIds = new List<int>(
                pendingCutsceneActorSpawns.Keys);
            for (int i = 0; i < instanceIds.Count; i++)
            {
                int instanceId = instanceIds[i];
                if (!pendingCutsceneActorSpawns.TryGetValue(
                        instanceId,
                        out PendingCutsceneActorSpawn pending) ||
                    pending == null || now < pending.SendAt)
                {
                    continue;
                }

                pendingCutsceneActorSpawns.Remove(instanceId);
                WorldGameObject wgo = pending.Wgo;
                object sequenceOperation = CaptureSyncSequenceOperation();
                if (wgo == null || wgo.is_removed ||
                    sequenceOperation == null ||
                    !IsSyncSequenceOperationCurrent(pending.SequenceOperation) ||
                    !TrySerializeWgo(wgo, out string json))
                {
                    continue;
                }
                if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) continue;

                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                using (var stream = new MemoryStream(jsonBytes.Length + 48))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(PayloadVersion);
                    writer.Write(SubCutsceneActorSpawnRequest);
                    writer.Write(sequence);
                    writer.Write(wgo.unique_id);
                    writer.Write(wgo.obj_id ?? string.Empty);
                    writer.Write(wgo.gameObject.activeSelf);
                    writer.Write(jsonBytes.Length);
                    writer.Write(jsonBytes);
                    writer.Flush();
                    SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                        () => IsSyncSequenceOperationCurrent(sequenceOperation));
                }

                sentCutsceneActorSpawns.Add(instanceId);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Requested canonical cutscene actor spawn: " +
                    $"uid={wgo.unique_id}, obj_id={wgo.obj_id}, " +
                    $"tag={wgo.custom_tag}, active={wgo.gameObject.activeSelf}");
            }
        }

        internal void SendWgoSpawned(WorldGameObject wgo)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (!IsHost) return;
            if (wgo == null) return;

            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;

            if (!TrySerializeWgo(wgo, out string json)) return;
            uint incarnation = WGOStateSync.Instance?.CreateIncarnation(wgo.unique_id) ?? 0U;
            if (incarnation == 0U) return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            using (var stream = new MemoryStream(jsonBytes.Length + 32))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubWgoSpawned);
                bw.Write(sequence);
                bw.Write(wgo.unique_id);
                bw.Write(incarnation);
                bw.Write(wgo.obj_id ?? "");
                bw.Write(jsonBytes.Length);
                bw.Write(jsonBytes);
                bw.Flush();
                // A guest's scene spawn takes its object from the scene answer, so its origin gets no second copy (note DE).
                CSteamID? except = TakeSceneSpawnOrigin(wgo.unique_id);
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation), except);
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Sent WgoSpawned: uid={wgo.unique_id}, " +
                $"obj_id={wgo.obj_id}, tag={wgo.custom_tag}");
        }

        /// <summary>
        /// Host, guide F3: sends each live tavern visitor object (the engine's visitors and the event visitors in the tavern zone)
        /// once to one joining peer, in the frame of <see cref="SendWgoSpawned"/>. The incarnation is the one this host already
        /// holds for the object (never a new one, which would make the other copies stale), so a visitor destroyed since keeps
        /// its removal and cannot come back. Nothing is sent to any other peer, and nothing moves or runs on the host.
        /// Returns the number of frames handed to the transport.
        /// </summary>
        internal int SendLiveTavernVisitorsTo(CSteamID peer, Func<bool> isStillCurrent)
        {
            if (!IsSyncEnabled || !IsOnline || !IsHost) return 0;
            if (peer == CSteamID.Nil || isStillCurrent == null || !isStillCurrent()) return 0;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return 0;

            PlayersTavernEngine engine = CurrentTavernEngine();
            if (engine == null) return 0;
            WorldZone zone = WorldZone.GetZoneByID(TavernVisitorArrivals.TavernZoneId, false);
            List<WorldGameObject> visitors = TavernVisitorArrivals.SelectLiveVisitors(
                engine, zone?.GetZoneWGOs(), out int omitted);
            if (omitted > 0)
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Tavern visitors over the entry limit were not sent to {peer}: omitted={omitted}");

            Func<bool> current = () => isStillCurrent() && IsHost && IsSyncSequenceOperationCurrent(sequenceOperation) &&
                                       ReferenceEquals(CurrentTavernEngine(), engine);
            int sent = 0;
            foreach (WorldGameObject visitor in visitors)
            {
                if (!current()) break;
                long uniqueId = visitor.unique_id;
                // Immediately before each frame: the object is still the registered live object of that id.
                if (!TavernVisitorArrivals.IsLive(visitor, uniqueId) ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false), visitor)) continue;
                if (!TrySerializeWgo(visitor, out string json)) continue;
                uint incarnation = WGOStateSync.Instance?.IncarnationFor(uniqueId) ?? 0U;
                if (incarnation == 0U) continue;
                // The capture is a native call: the object must still be the live registered one when the frame is written.
                if (!current() || !TavernVisitorArrivals.IsLive(visitor, uniqueId) ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false), visitor)) continue;
                if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) break;
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

                using (var stream = new MemoryStream(jsonBytes.Length + 32))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(PayloadVersion);
                    writer.Write(SubWgoSpawned);
                    writer.Write(sequence);
                    writer.Write(uniqueId);
                    writer.Write(incarnation);
                    writer.Write(visitor.obj_id ?? "");
                    writer.Write(jsonBytes.Length);
                    writer.Write(jsonBytes);
                    writer.Flush();
                    if (SteamP2PManager.Instance != null &&
                        SteamP2PManager.Instance.SendSpawnSyncToPeer(peer, stream.ToArray(), current))
                        sent++;
                }
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Sent live tavern visitors to {peer}: sent={sent}, candidates={visitors.Count}");
            return sent;
        }

        private static PlayersTavernEngine CurrentTavernEngine() =>
            MainGame.game_started ? MainGame.me?.save?.players_tavern_engine : null;

        internal void SendWgoReplaced(long oldUniqueId, WorldGameObject newWgo)
        {
            if (!IsSyncEnabled) return;
            if (!IsOnline) return;
            if (!IsHost) return;
            if (newWgo == null) return;

            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null) return;

            if (!TrySerializeWgo(newWgo, out string json)) return;
            uint incarnation = WGOStateSync.Instance?.CreateIncarnation(newWgo.unique_id) ?? 0U;
            if (incarnation == 0U) return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;
            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);

            using (var stream = new MemoryStream(jsonBytes.Length + 40))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(PayloadVersion);
                bw.Write(SubWgoReplaced);
                bw.Write(sequence);
                bw.Write(oldUniqueId);
                bw.Write(newWgo.unique_id);
                bw.Write(incarnation);
                bw.Write(newWgo.obj_id ?? "");
                bw.Write(jsonBytes.Length);
                bw.Write(jsonBytes);
                bw.Flush();
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }

            CoopMod.Logger.LogInfo($"{LogPrefix} Sent WgoReplaced: old_uid={oldUniqueId}, new_uid={newWgo.unique_id}, obj_id={newWgo.obj_id}");
        }

        internal void NotifyWgoReplaced(
            long oldUniqueId,
            string oldObjId,
            WorldGameObject newWgo)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled ||
                !IsOnline ||
                IsApplyingCanonicalWgoState ||
                newWgo == null ||
                newWgo.is_player ||
                newWgo.GetComponent<PlayerComponent>() != null ||
                string.IsNullOrEmpty(newWgo.obj_id) ||
                newWgo.obj_id == "0" ||
                string.Equals(oldObjId, newWgo.obj_id, StringComparison.Ordinal) ||
                sequenceOperation == null)
            {
                return;
            }

            if (MainGame.me?.world_root != null &&
                !newWgo.transform.IsChildOf(MainGame.me.world_root))
            {
                return;
            }
            if (!IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            if (IsHost)
            {
                SendWgoReplaced(oldUniqueId, newWgo);
                return;
            }

            if (pendingBuildingPlacements.TryGetValue(
                    oldUniqueId,
                    out PendingBuildingPlacement pending) ||
                pendingBuildingPlacements.TryGetValue(
                    newWgo.unique_id,
                    out pending))
            {
                pending.Wgo = newWgo;
                pending.DeferredMutation = true;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Deferred WGO replacement until placement is canonical: " +
                    $"temp_uid={pending.TemporaryUniqueId}, old_obj={oldObjId}, " +
                    $"new_obj={newWgo.obj_id}");
                return;
            }

            if (!TrySerializeWgo(newWgo, out string json))
                return;
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new MemoryStream(jsonBytes.Length + 40))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubWgoReplaceRequest);
                writer.Write(sequence);
                writer.Write(oldUniqueId);
                writer.Write(newWgo.unique_id);
                writer.Write(newWgo.obj_id ?? "");
                writer.Write(jsonBytes.Length);
                writer.Write(jsonBytes);
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Requested canonical WGO replacement: " +
                $"old_uid={oldUniqueId}, old_obj={oldObjId}, " +
                $"new_uid={newWgo.unique_id}, new_obj={newWgo.obj_id}");
        }

        /// <summary>
        /// Flow nodes can place an existing story WGO at a GD point without creating
        /// or replacing it. When that FlowScript was initiated by a client, ask the
        /// host to perform the same semantic placement so host NPC authority does not
        /// restore the object to its previous location.
        /// </summary>
        internal void RequestCanonicalFlowPlacement(
            WorldGameObject wgo,
            GDPoint gdPoint,
            bool routeCompleted = false)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || IsHost ||
                IsApplyingCanonicalFlowPlacement || wgo == null || gdPoint == null ||
                wgo.is_player || wgo.GetComponent<PlayerComponent>() != null ||
                sequenceOperation == null)
            {
                return;
            }

            string gdTag = gdPoint.gd_tag;
            if (string.IsNullOrEmpty(gdTag))
                return;
            if (!NativeWgoIdResolver.TryBindCurrentTarget(
                    wgo, out NativeWgoIdResolver.Binding targetIdentity)) return;
            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo) ||
                !TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            byte[] payload = SerializeFlowPlacement(
                SubFlowPlacementRequest,
                sequence,
                wgo,
                gdTag,
                FlowPlacementActivity.ActiveForPlacement(wgo),
                routeCompleted);
            SteamP2PManager.Instance?.SendSpawnSyncToHost(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo));

            if (NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Requested canonical Flow placement: uid={wgo.unique_id}, " +
                    $"obj_id={wgo.obj_id}, gd_point={gdTag}, " +
                    $"active={wgo.gameObject.activeSelf}, route_completed={routeCompleted}");
        }

        /// <summary>
        /// Bishop departures are host-owned schedules rather than client-owned
        /// cutscenes. Publish their final stock point through the same semantic
        /// placement lane so every client clears the completed route immediately.
        /// </summary>
        internal void BroadcastCanonicalBishopStockPlacement(
            WorldGameObject bishop,
            GDPoint stockPoint)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || !IsHost ||
                IsApplyingCanonicalFlowPlacement || bishop == null ||
                stockPoint == null || bishop.unique_id <= 0L ||
                !string.Equals(
                    bishop.obj_id,
                    "npc_bishop",
                    StringComparison.Ordinal) ||
                !string.Equals(
                    stockPoint.gd_tag,
                    "gd_stock_bishop",
                    StringComparison.Ordinal) || sequenceOperation == null)
            {
                return;
            }

            if (!NativeWgoIdResolver.TryBindCurrentTarget(
                    bishop, out NativeWgoIdResolver.Binding targetIdentity)) return;

            float now = Time.realtimeSinceStartup;
            if (lastBishopStockBroadcastAt.TryGetValue(
                    bishop.unique_id,
                    out float lastBroadcast) &&
                now - lastBroadcast < 1f)
            {
                return;
            }
            if (!NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop)) return;
            lastBishopStockBroadcastAt[bishop.unique_id] = now;

            ChunkedGameObject chunk =
                bishop.GetComponent<ChunkedGameObject>();
            if (!NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop)) return;
            if (chunk != null)
            {
                chunk.active_now_because_of_movement = false;
                if (!NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop)) return;
                chunk.RecalculateChunk();
                if (!NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop)) return;
            }

            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop) ||
                !TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            byte[] payload = SerializeFlowPlacement(
                SubCanonicalFlowPlacement,
                sequence,
                bishop,
                stockPoint.gd_tag,
                bishop.gameObject.activeSelf,
                routeCompleted: true);
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop));
            if (NativeWgoIdResolver.IsCurrentTarget(targetIdentity, bishop))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Host broadcast Bishop stock placement: " +
                    $"uid={bishop.unique_id}, gd_point={stockPoint.gd_tag}, " +
                    $"active={bishop.gameObject.activeSelf}");
        }

        /// <summary>
        /// Host: a Flow node of a scene this host runs moved an NPC straight to a GD point (Flow_SpawnNPCFromStock
        /// putting the bishop at his arrival point). Members run no copy of the host's scene, so they kept the NPC
        /// where it was and the scene's next walk started from there (the bishop walked from town on a member's
        /// screen). Sends the canonical placement a member's request gets, ahead of that walk on the same lane.
        /// </summary>
        internal void BroadcastHostFlowPlacement(WorldGameObject wgo, GDPoint gdPoint)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || !IsHost ||
                IsApplyingCanonicalFlowPlacement || wgo == null || gdPoint == null ||
                wgo.unique_id <= 0L || wgo.is_player ||
                wgo.GetComponent<PlayerComponent>() != null ||
                string.IsNullOrEmpty(gdPoint.gd_tag) || sequenceOperation == null ||
                (OnlineCoopManager.Instance?.RemotePlayerCount ?? 0) <= 0)
            {
                return;
            }

            // A copy of another player's scene places nothing for the others:
            // that scene's runner sends its own placements.
            if (GraveyardKeeperCoop.Patches.CutsceneSyncPatches.HasActiveMirroredLocalCutscene() ||
                GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches.HasActiveMirroredLocalInteraction())
            {
                return;
            }

            if (!NativeWgoIdResolver.TryBindCurrentTarget(
                    wgo, out NativeWgoIdResolver.Binding targetIdentity)) return;
            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo) ||
                !TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation)) return;

            bool active = FlowPlacementActivity.ActiveForPlacement(wgo);
            byte[] payload = SerializeFlowPlacement(
                SubCanonicalFlowPlacement,
                sequence,
                wgo,
                gdPoint.gd_tag,
                active,
                routeCompleted: false);
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo));
            if (NativeWgoIdResolver.IsCurrentTarget(targetIdentity, wgo))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Host broadcast Flow placement: uid={wgo.unique_id}, " +
                    $"obj_id={wgo.obj_id}, gd_point={gdPoint.gd_tag}, active={active}");
        }

        /// <summary>
        /// PuffFX detaches from its WGO before story nodes teleport that actor away. Capture
        /// its world-space bounds at the call site and relay the transient presentation so
        /// an observer does not lose the smoke when NPC authority moves the actor first.
        /// </summary>
        internal bool NotifyLocalPuffFx(
            WorldGameObject wgo,
            Bounds? suppliedBounds)
        {
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || !IsOnline || wgo == null || wgo.is_removed ||
                wgo.unique_id <= 0L || string.IsNullOrEmpty(wgo.obj_id) ||
                wgo.obj_id == "0" || sequenceOperation == null)
            {
                return true;
            }

            Bounds bounds;
            try
            {
                bounds = suppliedBounds ?? wgo.GetTotalBounds();
            }
            catch
            {
                bounds = new Bounds(wgo.transform.position, Vector3.one * 96f);
            }

            if (!IsValidPuffFxBounds(bounds))
                return true;

            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !TryReserveNextSequence(sequenceOperation, out uint sequence)) return true;

            ulong originSteamId = SteamUser.GetSteamID().m_SteamID;
            if (IsHost)
            {
                if (!TryMarkPuffFxRelay(wgo.unique_id))
                    return false;

                SteamP2PManager.Instance?.BroadcastSpawnSync(
                    SerializePuffFx(
                        SubCanonicalPuffFx,
                        sequence,
                        originSteamId,
                        wgo,
                        bounds),
                    () => IsSyncSequenceOperationCurrent(sequenceOperation));
                return true;
            }

            SteamP2PManager.Instance?.SendSpawnSyncToHost(
                SerializePuffFx(
                    SubPuffFxRequest,
                    sequence,
                    originSteamId,
                    wgo,
                    bounds),
                () => IsSyncSequenceOperationCurrent(sequenceOperation));
            // The host replays and canonicalizes the effect. Suppress this local copy so
            // mirrored cutscene flows cannot render a second puff before/after the relay.
            return false;
        }

        private void OnSpawnSyncReceived(CSteamID senderID, byte[] payload)
        {
            RunWithSyncSequenceOperation(() => OnSpawnSyncReceivedCore(senderID, payload));
        }

        private void OnSpawnSyncReceivedCore(CSteamID senderID, byte[] payload)
        {
            if (!IsSyncEnabled) return;
            if (payload == null || payload.Length == 0) return;
            if (!IsOnline) return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsRemotePlayer(senderID))
                return;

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

                    switch (subType)
                    {
                        // Only the host writes spawned and replaced notices, so
                        // a client takes them only from the lobby owner, like
                        // the canonical placements below.
                        case SubWgoSpawned:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleWgoSpawned(reader, senderID);
                            break;
                        case SubWgoReplaced:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleWgoReplaced(reader, senderID);
                            break;
                        case SubFlowPlacementRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleFlowPlacementRequest(reader, senderID);
                            break;
                        case SubCanonicalFlowPlacement:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalFlowPlacement(reader, senderID);
                            break;
                        case SubWgoReplaceRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleWgoReplaceRequest(reader, senderID);
                            break;
                        case SubBuildingPlacementRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleBuildingPlacementRequest(reader, senderID);
                            break;
                        case SubCanonicalBuildingPlacement:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalBuildingPlacement(reader, senderID);
                            break;
                        case SubBuildingPreviewRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleBuildingPreviewRequest(reader, senderID);
                            break;
                        case SubCanonicalBuildingPreview:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalBuildingPreview(reader);
                            break;
                        case SubBuildingPreviewEndRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleBuildingPreviewEndRequest(reader, senderID);
                            break;
                        case SubCanonicalBuildingPreviewEnd:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalBuildingPreviewEnd(reader);
                            break;
                        case SubCutsceneActorSpawnRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleCutsceneActorSpawnRequest(reader, senderID);
                            break;
                        case SubCanonicalCutsceneActorSpawn:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalCutsceneActorSpawn(reader, senderID);
                            break;
                        case SubPuffFxRequest:
                            if (!onlineCoop.IsHost) return;
                            HandlePuffFxRequest(reader, senderID);
                            break;
                        case SubCanonicalPuffFx:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalPuffFx(reader, senderID);
                            break;
                        case SubInteractionEventsRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleInteractionEventsRequest(reader, senderID);
                            break;
                        case SubCanonicalInteractionEvents:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleCanonicalInteractionEvents(reader, senderID);
                            break;
                        case SubBuildingIntentRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleBuildingIntentRequest(reader, senderID);
                            break;
                        case SubBuildingIntentDecision:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleBuildingIntentDecision(reader, senderID);
                            break;
                        case SubBuildingIntentDeclined:
                            if (!onlineCoop.IsHost) return;
                            HandleBuildingIntentDeclined(reader, senderID);
                            break;
                        case SubScheduleNpc:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleScheduleNpc(reader, senderID);
                            break;
                        case SubStoryNpcWalkStart:
                            if (!onlineCoop.IsHost) return;
                            HandleStoryWalkStart(reader, senderID);
                            break;
                        case SubStoryNpcWalkStop:
                            if (!onlineCoop.IsHost) return;
                            HandleStoryWalkStop(reader, senderID);
                            break;
                        case SubStoryNpcWalkRelayStart:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleStoryWalkRelayStart(reader, senderID);
                            break;
                        case SubStoryNpcWalkRelayStop:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleStoryWalkRelayStop(reader, senderID);
                            break;
                        case SubRemovalRequest:
                            if (!onlineCoop.IsHost) return;
                            HandleRemovalRequest(reader, senderID);
                            break;
                        case SubRemovalRefusal:
                            if (onlineCoop.IsHost || !IsExpectedHost(senderID)) return;
                            HandleRemovalRefusal(reader, senderID);
                            break;
                        case SubTimedRemovalStart:
                            if (!onlineCoop.IsHost) return;
                            HandleTimedRemovalRequest(reader, senderID, false);
                            break;
                        case SubTimedRemovalCancel:
                            if (!onlineCoop.IsHost) return;
                            HandleTimedRemovalRequest(reader, senderID, true);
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

        private void HandleBuildingPreviewRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadBuildingPreview(
                    reader,
                    false,
                    senderID.m_SteamID,
                    out ulong originSteamId,
                    out uint session,
                    out uint sequence,
                    out BuildingPreviewPose pose))
            {
                return;
            }

            if (!ApplyBuildingPreview(
                    originSteamId,
                    session,
                    sequence,
                    pose))
            {
                return;
            }
            byte[] canonical = SerializeBuildingPreview(
                SubCanonicalBuildingPreview,
                originSteamId,
                session,
                sequence,
                pose);
            SteamP2PManager.Instance?.BroadcastSpawnPreview(
                canonical,
                senderID);
        }

        private void HandleCanonicalBuildingPreview(BinaryReader reader)
        {
            if (!TryReadBuildingPreview(
                    reader,
                    true,
                    0UL,
                    out ulong originSteamId,
                    out uint session,
                    out uint sequence,
                    out BuildingPreviewPose pose) ||
                originSteamId == SteamUser.GetSteamID().m_SteamID)
            {
                return;
            }

            ApplyBuildingPreview(
                originSteamId,
                session,
                sequence,
                pose);
        }

        private void HandleBuildingPreviewEndRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadBuildingPreviewEnd(
                    reader,
                    false,
                    senderID.m_SteamID,
                    out ulong originSteamId,
                    out uint session,
                    out uint sequence))
            {
                return;
            }

            if (!ApplyBuildingPreviewEnd(originSteamId, session, sequence))
                return;
            BroadcastCanonicalBuildingPreviewEnd(
                originSteamId,
                session,
                sequence,
                senderID);
        }

        private void HandleCanonicalBuildingPreviewEnd(BinaryReader reader)
        {
            if (!TryReadBuildingPreviewEnd(
                    reader,
                    true,
                    0UL,
                    out ulong originSteamId,
                    out uint session,
                    out uint sequence) ||
                originSteamId == SteamUser.GetSteamID().m_SteamID)
            {
                return;
            }

            ApplyBuildingPreviewEnd(originSteamId, session, sequence);
        }

        private bool ApplyBuildingPreview(
            ulong originSteamId,
            uint session,
            uint sequence,
            BuildingPreviewPose pose)
        {
            if (originSteamId == 0UL ||
                originSteamId == SteamUser.GetSteamID().m_SteamID)
            {
                return false;
            }

            if (!remoteBuildingPreviews.TryGetValue(
                    originSteamId,
                    out BuildingPreviewState state))
            {
                state = new BuildingPreviewState();
                remoteBuildingPreviews[originSteamId] = state;
            }

            if (session < state.Session ||
                (session == state.Session && sequence <= state.LastSequence))
            {
                return false;
            }

            if (session != state.Session)
            {
                DestroyRemoteBuildingPreview(state);
                state.Session = session;
                state.LastSequence = 0;
                state.Ended = false;
                state.ObjId = null;
                state.ZoneId = null;
                state.CustomSubZoneId = null;
            }

            state.LastSequence = sequence;
            state.LastUpdateAt = Time.realtimeSinceStartup;
            state.Ended = false;
            state.ZoneId = pose.ZoneId;
            state.CustomSubZoneId = pose.CustomSubZoneId;

            bool createdPreview = false;
            if (state.Wgo == null ||
                !string.Equals(state.ObjId, pose.ObjId, StringComparison.Ordinal))
            {
                DestroyRemoteBuildingPreview(state);
                state.Wgo = CreateRemoteBuildingPreview(
                    originSteamId,
                    pose);
                state.ObjId = state.Wgo != null ? pose.ObjId : null;
                createdPreview = state.Wgo != null;
            }

            if (state.Wgo != null)
            {
                ApplyBuildingPreviewPose(state.Wgo, pose);
                if (createdPreview)
                {
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} Started remote build preview: " +
                        $"origin={originSteamId}, obj_id={pose.ObjId}, " +
                        $"footprint_cells={pose.FootprintCells?.Count ?? 0}");
                }
            }
            RefreshRemoteBuildGridPresentation();
            return true;
        }

        private bool ApplyBuildingPreviewEnd(
            ulong originSteamId,
            uint session,
            uint sequence)
        {
            if (originSteamId == 0UL)
                return false;

            if (!remoteBuildingPreviews.TryGetValue(
                    originSteamId,
                    out BuildingPreviewState state))
            {
                state = new BuildingPreviewState();
                remoteBuildingPreviews[originSteamId] = state;
            }

            if (session < state.Session ||
                (session == state.Session && sequence <= state.LastSequence))
            {
                return false;
            }

            DestroyRemoteBuildingPreview(state);
            state.Session = session;
            state.LastSequence = sequence;
            state.LastUpdateAt = Time.realtimeSinceStartup;
            state.Ended = true;
            state.ObjId = null;
            state.ZoneId = null;
            state.CustomSubZoneId = null;
            RefreshRemoteBuildGridPresentation();
            return true;
        }

        private WorldGameObject CreateRemoteBuildingPreview(
            ulong originSteamId,
            BuildingPreviewPose pose)
        {
            WorldGameObject preview = null;
            bool wasApplying = IsApplyingCanonicalWgoState;
            IsApplyingCanonicalWgoState = true;
            try
            {
                preview = WorldGameObject.InstantiateWGOPrefab();
                if (preview == null)
                    return null;

                preview.gameObject.AddComponent<RemoteBuildingPreviewMarker>();
                preview.unique_id = -2L;
                if (MainGame.me?.world_root != null)
                    preview.transform.SetParent(MainGame.me.world_root, false);
                preview.transform.position = pose.Position;
                preview.transform.rotation = pose.Rotation;
                preview.transform.localScale = pose.Scale;
                preview.variation = pose.Variation;
                preview.variation_2 = pose.Variation2;
                WorldMap.ActivateGameObject(preview.gameObject);
                preview.SetObject(pose.ObjId);

                // SetObject registers ordinary WGOs. A remote projection is only a
                // visual cursor and must never participate in saves or world lookup.
                WorldMap.OnDestroyWGO(preview);
                WGORegistry.Instance?.Unregister(preview);
                preview.unique_id = 0L;
                preview.gameObject.name =
                    "RemoteBuildPreview_" + originSteamId.ToString();
                DisableRemoteBuildingPreviewGameplay(preview);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not create remote building preview " +
                    $"obj_id={pose.ObjId}: {ex.Message}");
                if (preview != null)
                    UnityEngine.Object.Destroy(preview.gameObject);
                preview = null;
            }
            finally
            {
                IsApplyingCanonicalWgoState = wasApplying;
            }
            return preview;
        }

        private static void ApplyBuildingPreviewPose(
            WorldGameObject preview,
            BuildingPreviewPose pose)
        {
            if (preview == null)
                return;

            bool redraw = preview.variation != pose.Variation ||
                          preview.variation_2 != pose.Variation2;
            preview.transform.position = pose.Position;
            preview.transform.rotation = pose.Rotation;
            preview.transform.localScale = pose.Scale;
            preview.variation = pose.Variation;
            preview.variation_2 = pose.Variation2;

            if (redraw)
                ApplyBuildingPreviewVariation(preview);

            RemoteBuildingPreviewMarker marker =
                preview.GetComponent<RemoteBuildingPreviewMarker>();
            if (marker == null || marker.SetBuildable(pose.CanBuild))
            {
                Color color = pose.CanBuild
                    ? new Color(1f, 1f, 1f, 0.55f)
                    : new Color(1f, 0.25f, 0.25f, 0.55f);
                preview.SetBuildingColor(color);
            }

            bool visualHelpersChanged = marker != null &&
                marker.ApplyFootprint(
                    pose.FootprintCells,
                    pose.CanBuild);
            if (marker != null &&
                marker.ApplyDockMarkers(preview, redraw))
            {
                visualHelpersChanged = true;
            }

            if (visualHelpersChanged)
            {
                // New visual helpers can include behaviours. Disable them once
                // when their layout changes, not on every pose packet.
                DisableRemoteBuildingPreviewGameplay(preview);
            }
        }

        private static void ApplyBuildingPreviewVariation(
            WorldGameObject preview)
        {
            WorldObjectPart part = preview?.wop;
            if (part == null)
                return;

            if (part.variations != null)
            {
                for (int i = 0; i < part.variations.Count; i++)
                {
                    GameObject variation = part.variations[i];
                    if (variation != null)
                        variation.SetActive((preview.variation & (1 << i)) > 0);
                }
            }

            if (part.variations_2 == null)
                return;

            for (int i = 0; i < part.variations_2.Count; i++)
            {
                List<GameObject> variations = part.variations_2[i].list;
                if (variations == null)
                    continue;

                bool active = (preview.variation_2 & (1 << i)) > 0;
                for (int j = 0; j < variations.Count; j++)
                {
                    if (variations[j] != null)
                        variations[j].SetActive(active);
                }
            }
        }

        private static void DisableRemoteBuildingPreviewGameplay(
            WorldGameObject preview)
        {
            foreach (Collider2D collider in
                preview.GetComponentsInChildren<Collider2D>(true))
            {
                collider.enabled = false;
            }

            foreach (Rigidbody2D body in
                preview.GetComponentsInChildren<Rigidbody2D>(true))
            {
                body.velocity = Vector2.zero;
                body.angularVelocity = 0f;
                body.isKinematic = true;
            }

            foreach (MonoBehaviour behaviour in
                preview.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour is RoundAndSortComponent ||
                    behaviour is RemoteBuildingPreviewMarker)
                {
                    continue;
                }
                behaviour.enabled = false;
            }
        }

        private static void DestroyRemoteBuildingPreview(
            BuildingPreviewState state)
        {
            if (state?.Wgo == null)
                return;

            WorldGameObject preview = state.Wgo;
            state.Wgo = null;
            if (preview.unique_id != 0L)
            {
                WGORegistry.Instance?.Unregister(preview);
                WorldMap.OnDestroyWGO(preview);
            }
            UnityEngine.Object.Destroy(preview.gameObject);
        }

        private void RemoveTimedOutBuildingPreviews(float now)
        {
            foreach (BuildingPreviewState state in
                remoteBuildingPreviews.Values)
            {
                if (state.Wgo == null ||
                    now - state.LastUpdateAt <= PreviewTimeoutSeconds)
                {
                    continue;
                }

                DestroyRemoteBuildingPreview(state);
                state.Ended = true;
                state.ObjId = null;
                state.ZoneId = null;
                state.CustomSubZoneId = null;
            }
            RefreshRemoteBuildGridPresentation();
        }

        private void ClearBuildingPreviews()
        {
            HideRemoteBuildGridPresentation();
            foreach (BuildingPreviewState state in
                remoteBuildingPreviews.Values)
            {
                DestroyRemoteBuildingPreview(state);
            }
            remoteBuildingPreviews.Clear();
            localBuildingPreview = null;
            localPreviewSession = 0;
            localPreviewSequence = 0;
            nextPreviewSendAt = 0f;
            lastPreviewSentAt = 0f;
            localPreviewDirty = false;
            hasLastPreviewPose = false;
        }

        /// <summary>
        /// Draw the same build-cell overlay used by the remote builder at its world
        /// position. The observer's camera, controls, HUD, and BuildModeLogics mode
        /// remain untouched.
        /// </summary>
        private void RefreshRemoteBuildGridPresentation()
        {
            if (MainGame.me == null || BuildGrid.me == null ||
                IsLocalBuildPresentationActive())
            {
                return;
            }

            BuildingPreviewState selected = null;
            ulong selectedBuilder = 0UL;
            if (presentedRemoteBuilder != 0UL &&
                remoteBuildingPreviews.TryGetValue(
                    presentedRemoteBuilder,
                    out BuildingPreviewState current) &&
                IsPresentableRemoteBuildState(current))
            {
                selected = current;
                selectedBuilder = presentedRemoteBuilder;
            }
            else
            {
                foreach (KeyValuePair<ulong, BuildingPreviewState> pair in
                    remoteBuildingPreviews)
                {
                    if (!IsPresentableRemoteBuildState(pair.Value))
                        continue;
                    if (selected == null ||
                        pair.Value.LastUpdateAt > selected.LastUpdateAt)
                    {
                        selected = pair.Value;
                        selectedBuilder = pair.Key;
                    }
                }
            }

            if (selected == null)
            {
                if (presentedRemoteBuilder != 0UL &&
                    remoteBuildGridHideAt <= 0f)
                {
                    // Placing one blueprint briefly ends the old floating WGO
                    // before vanilla creates the next one. Keep the grid stable
                    // across that handoff.
                    remoteBuildGridHideAt =
                        Time.realtimeSinceStartup +
                        PreviewGridEndGraceSeconds;
                    return;
                }
                if (remoteBuildGridHideAt > Time.realtimeSinceStartup)
                    return;
                HideRemoteBuildGridPresentation();
                return;
            }

            remoteBuildGridHideAt = 0f;
            string zoneId = ResolvePreviewZoneId(
                selected.ZoneId,
                selected.Wgo != null
                    ? selected.Wgo.transform.position
                    : Vector3.zero);
            if (string.IsNullOrEmpty(zoneId))
                return;

            if (presentedRemoteBuilder == selectedBuilder &&
                string.Equals(
                    presentedRemoteBuildZone,
                    zoneId,
                    StringComparison.Ordinal) &&
                BuildGrid.me.gameObject.activeSelf)
            {
                return;
            }

            WorldZone zone = WorldZone.GetZoneByID(zoneId, true);
            if (zone == null || zone.center_tf == null ||
                CurrentBuildZoneIdField == null)
            {
                return;
            }

            ShowRemoteBuildQualities(zone);

            BuildModeLogics buildMode = MainGame.me.build_mode_logics;
            string localZoneId = buildMode.cur_build_zone_id;
            try
            {
                // BuildGrid.RefreshGrid reads this private field, but does not need
                // it after the texture has been drawn. Restore it immediately so
                // the observer never enters or inherits the remote build zone.
                CurrentBuildZoneIdField.SetValue(buildMode, zoneId);
                BuildGrid.me.MoveBuildGridTo(zone.center_tf.position);
                BuildGrid.ShowBuildGrid(
                    true,
                    true,
                    selected.CustomSubZoneId ?? string.Empty);
            }
            finally
            {
                CurrentBuildZoneIdField.SetValue(
                    buildMode,
                    localZoneId ?? string.Empty);
            }

            presentedRemoteBuilder = selectedBuilder;
            presentedRemoteBuildZone = zoneId;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Showing remote build grid for " +
                $"{selectedBuilder} in zone '{zoneId}' (camera unchanged)");
        }

        private void HideRemoteBuildGridPresentation()
        {
            RestoreRemoteBuildQualities();
            if (presentedRemoteBuilder == 0UL)
                return;

            if (MainGame.me != null &&
                !IsLocalBuildPresentationActive() &&
                BuildGrid.me != null)
                BuildGrid.ShowBuildGrid(false, true, string.Empty);

            presentedRemoteBuilder = 0UL;
            presentedRemoteBuildZone = string.Empty;
            remoteBuildGridHideAt = 0f;
        }

        private void ShowRemoteBuildQualities(WorldZone zone)
        {
            if (zone == null || presentedRemoteQualityZone == zone)
                return;

            RestoreRemoteBuildQualities();
            List<WorldGameObject> zoneObjects = zone.GetZoneWGOs();
            if (zoneObjects != null)
            {
                for (int i = 0; i < zoneObjects.Count; i++)
                {
                    WorldGameObject wgo = zoneObjects[i];
                    if (wgo == null ||
                        remoteQualityHintOriginalStates.ContainsKey(wgo))
                    {
                        continue;
                    }
                    remoteQualityHintOriginalStates[wgo] =
                        wgo.show_quality_hint;
                }
            }

            presentedRemoteQualityZone = zone;
            zone.RedrawQualities(true, true);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Showing {remoteQualityHintOriginalStates.Count} " +
                $"remote build quality hints in zone '{zone.id}'");
        }

        private void RestoreRemoteBuildQualities()
        {
            if (presentedRemoteQualityZone == null &&
                remoteQualityHintOriginalStates.Count == 0)
            {
                return;
            }

            int restored = 0;
            foreach (KeyValuePair<WorldGameObject, bool> pair in
                remoteQualityHintOriginalStates)
            {
                WorldGameObject wgo = pair.Key;
                if (wgo == null)
                    continue;
                wgo.SetQualityHint(pair.Value);
                restored++;
            }

            string zoneId = presentedRemoteQualityZone?.id ??
                            string.Empty;
            remoteQualityHintOriginalStates.Clear();
            presentedRemoteQualityZone = null;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Restored {restored} quality hints after " +
                $"remote build presentation in zone '{zoneId}'");
        }

        private bool IsLocalBuildPresentationActive()
        {
            return localBuildingPreview != null ||
                   MainGame.me?.game_mode == MainGame.GameMode.Building ||
                   MainGame.me?.build_mode_logics?.IsBuilding() == true;
        }

        private static bool IsPresentableRemoteBuildState(
            BuildingPreviewState state)
        {
            return state != null && !state.Ended && state.Wgo != null;
        }

        private static string ResolvePreviewZoneId(
            string advertisedZoneId,
            Vector3 position)
        {
            if (!string.IsNullOrEmpty(advertisedZoneId) &&
                advertisedZoneId.Length <= 256 &&
                WorldZone.GetZoneByID(advertisedZoneId, true) != null)
            {
                return advertisedZoneId;
            }

            return WorldZone.GetZoneOfPoint(position)?.id ?? string.Empty;
        }

        internal void NotifyLocalBuildModeEntered()
        {
            // Vanilla has already drawn the local grid. Relinquish observer
            // ownership without hiding or redrawing it.
            if (presentedRemoteQualityZone !=
                MainGame.me?.build_mode_logics?.cur_build_zone)
            {
                RestoreRemoteBuildQualities();
            }
            else
            {
                // The local BuildModeGUI has just enabled these same hints and
                // now owns their cleanup. Do not restore the pre-observer state
                // over vanilla's newly opened build presentation.
                remoteQualityHintOriginalStates.Clear();
                presentedRemoteQualityZone = null;
            }
            presentedRemoteBuilder = 0UL;
            presentedRemoteBuildZone = string.Empty;
            remoteBuildGridHideAt = 0f;
        }

        internal void NotifyLocalBuildModeExited()
        {
            RefreshRemoteBuildGridPresentation();
        }

        internal void NotifyLocalBuildZoneChanged(
            string zoneId,
            string customSubZoneId)
        {
            if (string.IsNullOrEmpty(zoneId))
            {
                RefreshRemoteBuildGridPresentation();
                return;
            }

            if (presentedRemoteBuilder == 0UL)
                return;

            RestoreRemoteBuildQualities();

            // The remote observer grid is already marked as shown globally.
            // Vanilla's non-forced ShowBuildGrid call would therefore skip the
            // local redraw when this player opens their own build desk.
            presentedRemoteBuilder = 0UL;
            presentedRemoteBuildZone = string.Empty;
            remoteBuildGridHideAt = 0f;
            if (BuildGrid.me != null)
            {
                BuildGrid.ShowBuildGrid(
                    true,
                    true,
                    customSubZoneId ?? string.Empty);
            }
        }

        internal static bool IsTransientBuildingPreview(WorldGameObject wgo)
        {
            if (wgo == null)
                return false;
            if (wgo.GetComponent<RemoteBuildingPreviewMarker>() != null)
                return true;
            if (wgo.unique_id >= TemporaryPlacementIdMin &&
                wgo.unique_id <= TemporaryPlacementIdMax)
            {
                return true;
            }

            return Instance?.localBuildingPreview == wgo;
        }

        private void HandleBuildingPlacementRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID))
                return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null) return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);

            long temporaryUniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            int jsonLen = reader.ReadInt32();
            if (!IsTemporaryPlacementId(temporaryUniqueId) ||
                string.IsNullOrEmpty(objId) || objId == "0" ||
                HasOversizeIdentifier(senderID, "building placement", objId) ||
                jsonLen <= 0 || jsonLen > MaxSerializedWgoBytes)
            {
                return;
            }

            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            // EE: the zone take follows the object JSON in every version-6 request.
            if (!SpawnSyncZoneTakeRules.TryRead(reader, out List<ZoneTakeEntry> zoneTake))
                return;
            if (jsonBytes.Length != jsonLen ||
                !TryDeserializeWgo(
                    jsonBytes,
                    temporaryUniqueId,
                    objId,
                    out SerializableWGO serialized) ||
                !IsValidBuildingPlacement(serialized))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Rejected invalid building placement from {senderID}: " +
                    $"temp_uid={temporaryUniqueId}, obj_id={objId}");
                return;
            }

            SpawnSyncPlacementLookup lookup = placementBook.Lookup(
                senderID.m_SteamID,
                temporaryUniqueId,
                out SpawnSyncPlacementBook.Record remembered);
            if (lookup == SpawnSyncPlacementLookup.Stale)
            {
                // The client only publishes a lower temporary ID after it has
                // received the preceding host answer. An unknown older retry is
                // therefore a delayed duplicate, never a new placement.
                return;
            }
            if (lookup == SpawnSyncPlacementLookup.Known)
            {
                if (remembered.State != SpawnSyncPlacementState.Accepted ||
                    !(remembered.CanonicalTarget is WorldGameObject accepted))
                {
                    SendTerminalBuildingPlacement(
                        senderID.m_SteamID, temporaryUniqueId, operation);
                    return;
                }
                if (!placementBook.IsExactAcceptedTarget(
                        senderID.m_SteamID, temporaryUniqueId, remembered.CanonicalId, accepted) ||
                    !IsCurrentCanonicalPlacementTarget(
                        accepted, remembered.CanonicalId, operation))
                {
                    SendTerminalBuildingPlacement(
                        senderID.m_SteamID, temporaryUniqueId, operation);
                    return;
                }
                // A retry proves only that the requester still awaits the result.
                // Serialize the current host object; never replay its old snapshot
                // over later host mutations or a replacement.
                ObserveMemberPlacement(senderID, accepted.obj_id, retry: true);
                BroadcastCanonicalBuildingPlacement(
                    senderID.m_SteamID, temporaryUniqueId, accepted, operation);
                return;
            }

            RecordReleasedBuildingReservations();
            if (!buildingIntents.TakeForPlacement(
                    senderID.m_SteamID, temporaryUniqueId, serialized.obj_id,
                    serialized.position.x, serialized.position.y, serialized.position.z,
                    Time.realtimeSinceStartup, IsCanonicalBuildingAlive))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Refused building placement without a matching reservation: " +
                    $"player={senderID}, temp_uid={temporaryUniqueId}, obj_id={objId}");
                // The refusal is recorded before the answer, so the host decides the refund from it.
                if (!RecordBuildingRefused(senderID.m_SteamID, temporaryUniqueId, PlacementCodeNoReservation)) return;
                SendTerminalBuildingPlacement(
                    senderID.m_SteamID, temporaryUniqueId, operation);
                return;
            }

            long canonicalUniqueId = AllocateCanonicalUniqueId();
            if (canonicalUniqueId == 0L)
            {
                CoopMod.Logger.LogError(
                    $"{LogPrefix} Could not allocate a canonical ID for client building " +
                    $"temp_uid={temporaryUniqueId}, obj_id={objId}");
                return;
            }
            if (!placementBook.Remember(
                    senderID.m_SteamID, temporaryUniqueId, canonicalUniqueId,
                    SpawnSyncPlacementState.Reserved, null, out bool evicted))
                return;
            if (evicted) NoteEvictedPlacement(senderID);

            serialized.unique_id = canonicalUniqueId;
            // EE: the builder's zone take is checked and removed on the host before the placement is
            // created, all or nothing. A refused take refuses the placement and removes nothing.
            if (!TryApplyPlacementZoneTake(senderID, temporaryUniqueId, zoneTake, serialized, out Action takeUndo))
            {
                placementBook.MarkRefused(senderID.m_SteamID, temporaryUniqueId);
                buildingIntents.Release(senderID.m_SteamID, temporaryUniqueId);
                if (!RecordBuildingRefused(senderID.m_SteamID, temporaryUniqueId, PlacementCodeZoneTakeRefused))
                    CoopMod.Logger.LogError($"{LogPrefix} A refused placement could not be recorded: temp_uid={temporaryUniqueId}");
                if (IsSyncSequenceOperationCurrent(operation))
                    SendTerminalBuildingPlacement(
                        senderID.m_SteamID, temporaryUniqueId, operation);
                return;
            }
            WorldGameObject target = null;
            try
            {
                if (IsSyncSequenceOperationCurrent(operation))
                    target = ApplyCanonicalBuildingState(null, serialized, admitted);
            }
            catch
            {
                takeUndo?.Invoke();
                placementBook.MarkRefused(senderID.m_SteamID, temporaryUniqueId);
                buildingIntents.Release(senderID.m_SteamID, temporaryUniqueId);
                if (!RecordBuildingRefused(senderID.m_SteamID, temporaryUniqueId, PlacementCodeNotCreated))
                    CoopMod.Logger.LogError($"{LogPrefix} A refused placement could not be recorded: temp_uid={temporaryUniqueId}");
                if (IsSyncSequenceOperationCurrent(operation))
                    SendTerminalBuildingPlacement(
                        senderID.m_SteamID, temporaryUniqueId, operation);
                throw;
            }

            if (target == null ||
                !IsCurrentCanonicalPlacementTarget(target, canonicalUniqueId, operation) ||
                !placementBook.MarkAccepted(senderID.m_SteamID, temporaryUniqueId, target))
            {
                takeUndo?.Invoke();
                placementBook.MarkRefused(senderID.m_SteamID, temporaryUniqueId);
                buildingIntents.Release(senderID.m_SteamID, temporaryUniqueId);
                if (!RecordBuildingRefused(senderID.m_SteamID, temporaryUniqueId, PlacementCodeNotCreated))
                    CoopMod.Logger.LogError($"{LogPrefix} A refused placement could not be recorded: temp_uid={temporaryUniqueId}");
                if (IsSyncSequenceOperationCurrent(operation))
                    SendTerminalBuildingPlacement(
                        senderID.m_SteamID, temporaryUniqueId, operation);
                return;
            }

            // The placed object is recorded before the canonical answer goes out.
            if (!RecordBuildingPlaced(senderID.m_SteamID, temporaryUniqueId, target.obj_id))
                CoopMod.Logger.LogError($"{LogPrefix} A placed building could not be recorded: temp_uid={temporaryUniqueId}, obj_id={target.obj_id}");
            buildingIntents.MarkPlaced(senderID.m_SteamID, temporaryUniqueId, target.unique_id);
            ObserveMemberPlacement(senderID, target.obj_id, retry: false);
            BroadcastCanonicalBuildingPlacement(
                senderID.m_SteamID, temporaryUniqueId, target, operation);

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Host canonicalized client building placement: " +
                $"player={senderID}, temp_uid={temporaryUniqueId}, " +
                $"canonical_uid={target.unique_id}, obj_id={target.obj_id}, " +
                $"pos={target.transform.position}, retry=false");
        }

        private void HandleCanonicalBuildingPlacement(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID))
                return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, CaptureSyncSequenceOperation());

            ulong originSteamId = reader.ReadUInt64();
            long temporaryUniqueId = reader.ReadInt64();
            long canonicalUniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            int jsonLen = reader.ReadInt32();
            bool terminal = canonicalUniqueId == 0L && string.IsNullOrEmpty(objId) && jsonLen == 0;
            if (originSteamId == 0UL || !IsTemporaryPlacementId(temporaryUniqueId) ||
                (terminal && reader.BaseStream.Position != reader.BaseStream.Length) ||
                (!terminal && (canonicalUniqueId <= 0L || IsTemporaryPlacementId(canonicalUniqueId) ||
                    string.IsNullOrEmpty(objId) || objId == "0" ||
                    HasOversizeIdentifier(senderID, "canonical building placement", objId) ||
                    jsonLen <= 0 || jsonLen > MaxSerializedWgoBytes)))
            {
                return;
            }

            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            if (originSteamId == localSteamId && terminal)
            {
                if (RefuseBuildingIntent(temporaryUniqueId)) return;
                CompleteTerminalBuildingPlacement(temporaryUniqueId);
                return;
            }
            if (terminal) return;

            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            if (jsonBytes.Length != jsonLen ||
                !TryDeserializeWgo(
                    jsonBytes,
                    canonicalUniqueId,
                    objId,
                    out SerializableWGO serialized))
            {
                return;
            }

            if (originSteamId == localSteamId)
            {
                // The cost and the zone holds settle inside, only after the admission is read once more (guide P1-02).
                ApplyOriginBuildingPlacement(
                    temporaryUniqueId,
                    canonicalUniqueId,
                    objId,
                    serialized,
                    CaptureSyncSequenceOperation(),
                    admitted,
                    () =>
                    {
                        AcknowledgePaidBuildingCost(temporaryUniqueId);
                        // EG: the host accepted the placement; the zone containers come off hold, nothing is restored.
                        zoneTakeHolds.Accept(temporaryUniqueId);
                    });
                return;
            }

            WorldGameObject existing =
                WorldMap.GetWorldGameObjectByUniqueId(canonicalUniqueId, false);
            object operation = CaptureSyncSequenceOperation();
            if (operation == null) return;
            WorldGameObject applied = ApplyCanonicalBuildingState(
                existing, serialized,
                () => IsSyncSequenceOperationCurrent(operation) ? admitted() : "the sync session changed");
            if (applied != null)
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied canonical remote building placement: " +
                    $"origin={originSteamId}, canonical_uid={canonicalUniqueId}, " +
                    $"obj_id={objId}, pos={applied.transform.position}");
            }
        }

        /// <summary>
        /// The builder's own answer. The cost and the zone holds settle (<paramref name="settle"/>) only after the admission is read
        /// once more (<see cref="SpawnSyncPlacementAnswer"/>), and before either branch below: the host created the building, so they
        /// stay settled whatever happens next. Whether the host's state can be installed here is read after the settle, and decides
        /// only whether that state is applied. The local object is gone: the host's state is restored under the canonical ID, over a
        /// proven copy of this creation or into a new object, and any other object there refuses before anything changes. The local
        /// object is there: it adopts the canonical ID by the rule both handlers share (<see cref="SpawnSyncIdSwap"/>), which refuses
        /// while another object holds the ID and changes nothing then. A refusal leaves the request pending, as every refusal does.
        /// </summary>
        private void ApplyOriginBuildingPlacement(
            long temporaryUniqueId,
            long canonicalUniqueId,
            string canonicalObjId,
            SerializableWGO serialized,
            object operation,
            Func<string> admitted,
            Action settle)
        {
            if (operation == null || !IsSyncSequenceOperationCurrent(operation) ||
                !pendingBuildingPlacements.TryGetValue(temporaryUniqueId, out PendingBuildingPlacement pending) ||
                pending == null || inFlightBuildingPlacementId != temporaryUniqueId ||
                !IsSyncSequenceOperationCurrent(pending.SequenceOperation)) return;
            WorldGameObject local = RegisteredPlacementObject(pending, temporaryUniqueId);
            bool deferredMutation = pending?.DeferredMutation == true;
            string currentObjId = local?.obj_id ?? string.Empty;

            // Every fact of the admission is read once more, in order, right before anything settles (guide P1-02). An answer
            // that no longer holds settles nothing and changes nothing. The settle follows, whatever comes next; only then is
            // it read whether the host's state can be installed here, and that decides only whether that state is applied.
            if (!SpawnSyncPlacementAnswer.SettleAfterAdmission(
                    () => SpawnSyncPlacementAnswer.Admission(
                        () => IsSyncSequenceOperationCurrent(operation),
                        () => inFlightBuildingPlacementId == temporaryUniqueId &&
                              pendingBuildingPlacements.TryGetValue(temporaryUniqueId, out PendingBuildingPlacement request) &&
                              ReferenceEquals(request, pending),
                        () => IsSyncSequenceOperationCurrent(pending.SequenceOperation),
                        () => ReferenceEquals(RegisteredPlacementObject(pending, temporaryUniqueId), local),
                        admitted),
                    settle,
                    () => AdmitWgoInstall(serialized, null) && AdmitWgoInstall(serialized, local),
                    out string refusal,
                    out bool installable))
            {
                WritePlacementAnswerRefusal(
                    "not settled: " + refusal,
                    $"A placement answer settled nothing: temp_uid={temporaryUniqueId}, " +
                    $"canonical_uid={canonicalUniqueId}: {refusal}");
                return;
            }

            // The host did create the building, so its cost is settled whether or not this machine can install that state.
            // An answer that cannot be applied here is not retired: it comes back with every retry, so its line is counted.
            if (!installable)
            {
                WritePlacementAnswerRefusal(
                    "not installable here",
                    $"A placement answer settled, but the host's state cannot be installed on this machine; nothing is " +
                    $"applied and the request stays pending: temp_uid={temporaryUniqueId}, " +
                    $"canonical_uid={canonicalUniqueId}");
                return;
            }

            if (local == null)
            {
                // The local object is gone, so the host's state for it is what this game keeps. It goes over the object under
                // the canonical ID only when that is a proven copy of this creation, or into a new object while the ID is free.
                // Any other object there is neither overwritten nor destroyed, and the request stays pending.
                WorldGameObject restored = null;
                SpawnSyncIdSwap.Outcome over = SpawnSyncIdSwap.TryRestoreOver(
                    IdSwapWorld(WritePlacementAnswerRefusal),
                    pending.Creation,
                    canonicalUniqueId,
                    () => PlacementAnswerIsCurrent(operation, pending, temporaryUniqueId, admitted),
                    holder =>
                    {
                        // The restore's revalidation is what it was. The rule has just checked the registration itself,
                        // and nothing that can call back into the game runs before the restore's first write. After
                        // that write the restore has taken its target out of the registry, so a pin on the target
                        // could no longer hold there.
                        restored = ApplyCanonicalBuildingState(
                            (WorldGameObject)holder, serialized,
                            () => PlacementAnswerIsCurrent(operation, pending, temporaryUniqueId, admitted));
                        return restored != null;
                    });
                if (over.Refusal != SpawnSyncIdSwap.Refusal.None || restored == null ||
                    !IsSyncSequenceOperationCurrent(operation) ||
                    !IsSyncSequenceOperationCurrent(pending.SequenceOperation)) return;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Local placement acknowledgement restored/refreshed " +
                    $"canonical_uid={canonicalUniqueId}, obj_id={canonicalObjId}");
                CompleteCanonicalBuildingPlacement(temporaryUniqueId, pending, operation);
                return;
            }

            SpawnSyncIdSwap.Outcome adoption = null;
            ApplyRemote(() =>
            {
                if (!IsSyncSequenceOperationCurrent(operation) ||
                    !pendingBuildingPlacements.TryGetValue(temporaryUniqueId, out PendingBuildingPlacement current) ||
                    !ReferenceEquals(current, pending) || !ReferenceEquals(pending.Wgo, local) ||
                    local.is_removed || !ReferenceEquals(
                        WorldMap.GetWorldGameObjectByUniqueId(temporaryUniqueId, false), local))
                    return;
                bool wasApplying = IsApplyingCanonicalWgoState;
                IsApplyingCanonicalWgoState = true;
                try
                {
                    // A periodic host snapshot can arrive after the host accepted the
                    // request but before this acknowledgement survives a channel resync.
                    // The rule discards the copy under the canonical ID once it is proven
                    // to be this creation's, and keeps the locally-interacted instance.
                    // Any other object there refuses the adoption and stays as it is.
                    adoption = SpawnSyncIdSwap.TrySwap(
                        IdSwapWorld(WritePlacementAnswerRefusal),
                        pending.Creation,
                        canonicalUniqueId,
                        () => !IsSyncSequenceOperationCurrent(operation)
                            ? "the sync session changed"
                            : local.is_removed || !ReferenceEquals(pending.Wgo, local)
                                ? "the placement changed"
                                : admitted());
                    if (adoption.Adopted && IsSyncSequenceOperationCurrent(operation) &&
                        ReferenceEquals(pending.Wgo, local) && !local.is_removed)
                    {
                        local.just_built = true;
                        FinalizeRemoteWgoRestore(local);
                    }
                }
                finally
                {
                    IsApplyingCanonicalWgoState = wasApplying;
                }
            });

            if (adoption == null || !adoption.Adopted || !IsSyncSequenceOperationCurrent(operation) ||
                !IsSyncSequenceOperationCurrent(pending.SequenceOperation) ||
                !ReferenceEquals(pending.Wgo, local)) return;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Accepted canonical ID for local building placement: " +
                $"temp_uid={temporaryUniqueId}, canonical_uid={canonicalUniqueId}, " +
                $"obj_id={local.obj_id}, pos={local.transform.position}");

            if (deferredMutation &&
                !string.Equals(currentObjId, canonicalObjId, StringComparison.Ordinal))
            {
                NotifyWgoReplaced(canonicalUniqueId, canonicalObjId, local);
            }
            if (IsSyncSequenceOperationCurrent(operation) &&
                IsSyncSequenceOperationCurrent(pending.SequenceOperation))
                CompleteCanonicalBuildingPlacement(temporaryUniqueId, pending, operation);
        }

        // What the origin handler's restore is admitted under, read again by that restore as it always was: the sessions of
        // the answer and of the request still hold, the request is still the same pending record, and the host's frame is
        // still admitted. It reads no registration: the restore asks it once more after taking its target out of the registry.
        private string PlacementAnswerIsCurrent(
            object operation, PendingBuildingPlacement pending, long temporaryUniqueId, Func<string> admitted)
        {
            if (!IsSyncSequenceOperationCurrent(operation) ||
                !IsSyncSequenceOperationCurrent(pending.SequenceOperation) ||
                !pendingBuildingPlacements.TryGetValue(temporaryUniqueId, out PendingBuildingPlacement current) ||
                !ReferenceEquals(current, pending))
                return "the pending placement changed";
            return admitted();
        }

        // The object a pending placement still has under its request ID: its own object, while that is the exact object registered
        // there. Read once to find the local object and again to check that nothing moved under the request.
        private static WorldGameObject RegisteredPlacementObject(PendingBuildingPlacement pending, long temporaryUniqueId)
        {
            WorldGameObject wgo = pending?.Wgo;
            return wgo != null && !wgo.is_removed && wgo.unique_id == temporaryUniqueId &&
                   ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(temporaryUniqueId, false), wgo)
                ? wgo
                : null;
        }

        private WorldGameObject ApplyCanonicalBuildingState(
            WorldGameObject target,
            SerializableWGO serialized,
            Func<string> revalidate)
        {
            if (revalidate() != null || !AdmitWgoInstall(serialized, target)) return null;
            WorldGameObject applied = null;
            ApplyRemote(() =>
            {
                if (revalidate() != null || !AdmitWgoInstall(serialized, target)) return;
                bool wasApplying = IsApplyingCanonicalWgoState;
                IsApplyingCanonicalWgoState = true;
                try
                {
                    WorldGameObject destination = target ??
                        WorldGameObject.InstantiateWGOPrefab();
                    if (destination == null)
                        return;

                    if (destination.unique_id > 0L)
                        WGORegistry.Instance?.Unregister(destination);

                    if (destination.unique_id > 0L &&
                        destination.unique_id != serialized.unique_id)
                    {
                        WorldMap.OnDestroyWGO(destination);
                    }

                    WorldGameObject registeredBefore =
                        WorldMap.GetWorldGameObjectByUniqueId(serialized.unique_id, false);
                    if (revalidate() != null ||
                        (target == null
                            ? registeredBefore != null && !ReferenceEquals(registeredBefore, destination)
                            : !ReferenceEquals(registeredBefore, target))) return;

                    Func<string> stillCurrent = () =>
                    {
                        string reason = revalidate();
                        if (reason != null) return reason;
                        WorldGameObject registered =
                            WorldMap.GetWorldGameObjectByUniqueId(serialized.unique_id, false);
                        bool mapChanged = target == null
                            ? registered != null && !ReferenceEquals(registered, destination)
                            : !ReferenceEquals(registered, target);
                        return mapChanged ? "the map target changed" : null;
                    };
                    bool restored = SpawnSyncRestoreCommit.RestoreThenRegister(
                        () => destination.RestoreFromSerializedObject(
                            serialized,
                            destination.transform.parent != MainGame.me?.world_root),
                        () =>
                        {
                            destination.just_built = true;
                            FinalizeRemoteWgoRestore(destination);
                        },
                        stillCurrent,
                        () => WGORegistry.Instance?.Register(destination),
                        () => RemoveWgoInstanceWithoutSync(destination),
                        reason => LogRefusedRestore(
                            "canonical building",
                            serialized.unique_id,
                            serialized.obj_id,
                            reason));
                    if (!restored) return;
                    applied = destination;
                }
                finally
                {
                    IsApplyingCanonicalWgoState = wasApplying;
                }
            });
            return applied;
        }

        private bool IsCurrentCanonicalPlacementTarget(
            WorldGameObject target, long canonicalId, object operation)
        {
            return operation != null && IsSyncSequenceOperationCurrent(operation) &&
                target != null && !target.is_removed && !target.is_player &&
                target.unique_id == canonicalId && !IsTemporaryPlacementId(canonicalId) &&
                !string.IsNullOrEmpty(target.obj_id) && target.obj_id != "0" &&
                (MainGame.me?.world_root == null || target.transform.IsChildOf(MainGame.me.world_root)) &&
                ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(canonicalId, false), target) &&
                IsSyncSequenceOperationCurrent(operation);
        }

        private void BroadcastCanonicalBuildingPlacement(
            ulong originSteamId,
            long temporaryUniqueId,
            WorldGameObject wgo,
            object operation)
        {
            if (!IsCurrentCanonicalPlacementTarget(wgo, wgo?.unique_id ?? 0L, operation))
            {
                SendTerminalBuildingPlacement(originSteamId, temporaryUniqueId, operation);
                return;
            }
            if (!TrySerializeWgo(wgo, out string json))
                return;
            if (!IsCurrentCanonicalPlacementTarget(wgo, wgo.unique_id, operation))
            {
                SendTerminalBuildingPlacement(originSteamId, temporaryUniqueId, operation);
                return;
            }

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            if (!TryDeserializeWgo(jsonBytes, wgo.unique_id, wgo.obj_id, out SerializableWGO serialized) ||
                !IsValidBuildingPlacement(serialized))
            {
                SendTerminalBuildingPlacement(originSteamId, temporaryUniqueId, operation);
                return;
            }
            if (!TryReserveNextSequence(operation, out uint sequence) ||
                !IsCurrentCanonicalPlacementTarget(wgo, serialized.unique_id, operation)) return;

            using (var stream = new MemoryStream(jsonBytes.Length + 64))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubCanonicalBuildingPlacement);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(temporaryUniqueId);
                writer.Write(wgo.unique_id);
                writer.Write(wgo.obj_id ?? string.Empty);
                writer.Write(jsonBytes.Length);
                writer.Write(jsonBytes);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsCurrentCanonicalPlacementTarget(wgo, serialized.unique_id, operation));
            }
        }

        // The existing canonical-placement tuple has a strict terminal form:
        // canonical uid 0, empty object id, and an empty body. It can clear only
        // the origin's exact in-flight identity after the authenticated host sent it.
        // EE: the host's check and removal of the builder's zone take. Empty takes always pass.
        private static bool TryApplyPlacementZoneTake(
            CSteamID sender, long temporaryUniqueId, List<ZoneTakeEntry> entries,
            SerializableWGO serialized, out Action undo)
        {
            undo = null;
            if (entries == null || entries.Count == 0) return true;
            InventorySync inventory = InventorySync.Instance;
            if (inventory == null) return false;
            string zoneId = ResolvePlacementZoneId(
                new Vector3(serialized.position.x, serialized.position.y, serialized.position.z));
            return inventory.TryApplySharedZoneTake(
                sender.m_SteamID, temporaryUniqueId, entries, zoneId, out undo);
        }

        private void SendTerminalBuildingPlacement(
            ulong originSteamId, long temporaryUniqueId, object operation)
        {
            if (originSteamId == 0UL || !IsTemporaryPlacementId(temporaryUniqueId) ||
                operation == null || !IsSyncSequenceOperationCurrent(operation) ||
                !TryReserveNextSequence(operation, out uint sequence)) return;
            using (var stream = new MemoryStream(40))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubCanonicalBuildingPlacement);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(temporaryUniqueId);
                writer.Write(0L);
                writer.Write(string.Empty);
                writer.Write(0);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
        }

        private void CompleteTerminalBuildingPlacement(long temporaryUniqueId)
        {
            object operation = CaptureSyncSequenceOperation();
            if (operation == null ||
                inFlightBuildingPlacementId != temporaryUniqueId ||
                !pendingBuildingPlacements.TryGetValue(
                    temporaryUniqueId, out PendingBuildingPlacement pending) ||
                pending == null || !IsSyncSequenceOperationCurrent(pending.SequenceOperation))
                return;

            // A terminal answer retires only the local temporary instance still
            // bound to this request. If it was already removed, do not recreate it.
            WorldGameObject local = pending.Wgo;
            pendingBuildingPlacements.Remove(temporaryUniqueId);
            inFlightBuildingPlacementId = 0L;
            RefundPaidBuildingCost(temporaryUniqueId);
            if (local != null && !local.is_removed && local.unique_id == temporaryUniqueId &&
                ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(temporaryUniqueId, false), local) &&
                IsSyncSequenceOperationCurrent(operation))
                RemoveWgoInstanceWithoutSync(local);
            if (IsSyncSequenceOperationCurrent(operation) &&
                IsSyncSequenceOperationCurrent(pending.SequenceOperation))
                SendNextBuildingPlacement();
        }

        private void CompleteCanonicalBuildingPlacement(
            long temporaryUniqueId, PendingBuildingPlacement pending, object operation)
        {
            if (pending == null || operation == null ||
                inFlightBuildingPlacementId != temporaryUniqueId ||
                !pendingBuildingPlacements.TryGetValue(temporaryUniqueId, out PendingBuildingPlacement current) ||
                !ReferenceEquals(current, pending) ||
                !IsSyncSequenceOperationCurrent(operation) ||
                !IsSyncSequenceOperationCurrent(pending.SequenceOperation)) return;
            pendingBuildingPlacements.Remove(temporaryUniqueId);
            inFlightBuildingPlacementId = 0L;
            SendNextBuildingPlacement();
        }

        private void HandleFlowPlacementRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!TryReadFlowPlacement(reader, senderID, out FlowPlacement placement))
                return;
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (!operationCurrent()) return;

            WorldGameObject target = ResolveFlowPlacementWgo(
                placement, out NativeWgoIdResolver.Binding targetIdentity);
            GDPoint gdPoint = WorldMap.GetGDPointByGDTag(placement.GdPointTag, true, true);
            if (target == null ||
                !string.Equals(target.obj_id, placement.ObjId, StringComparison.Ordinal) ||
                gdPoint == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Rejected Flow placement request: uid={placement.UniqueId}, " +
                    $"obj_id={placement.ObjId}, gd_point={placement.GdPointTag}, " +
                    $"resolved_wgo={target != null}, " +
                    $"identity_match={target != null && string.Equals(target.obj_id, placement.ObjId, StringComparison.Ordinal)}, " +
                    $"resolved_point={gdPoint != null}");
                return;
            }

            bool ownsRemoteCutscene =
                GraveyardKeeperCoop.Patches.CutsceneSyncPatches
                    .IsRemoteNpcVisualAuthority(senderID) ||
                GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches
                    .IsRemoteNpcVisualAuthority(senderID);
            Func<bool> authorityCurrent = () => ownsRemoteCutscene ==
                (GraveyardKeeperCoop.Patches.CutsceneSyncPatches
                     .IsRemoteNpcVisualAuthority(senderID) ||
                 GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches
                     .IsRemoteNpcVisualAuthority(senderID));
            Func<bool> flowOperationCurrent = () => operationCurrent() && authorityCurrent();
            if (!flowOperationCurrent()) return;
            if (placement.RouteCompleted && !ownsRemoteCutscene)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Rejected completed Flow route from {senderID}: " +
                    $"uid={target.unique_id}, obj_id={target.obj_id}, " +
                    $"gd_point={placement.GdPointTag}, authorized=false");
                return;
            }
            if (!placement.RouteCompleted && !ownsRemoteCutscene)
            {
                if (!IsCurrentFlowOperation(ref targetIdentity, target, flowOperationCurrent)) return;
                ObserveUnauthorizedFlowPlacement(senderID, target, placement.GdPointTag, placement.Active);
                if (!IsCurrentFlowOperation(ref targetIdentity, target, flowOperationCurrent)) return;
            }

            if (!ApplyFlowPlacement(
                target,
                ref targetIdentity,
                gdPoint,
                placement.Active,
                placement.RouteCompleted,
                flowOperationCurrent)) return;
            if (!IsCurrentFlowOperation(ref targetIdentity, target, flowOperationCurrent)) return;

            if (!TryReserveNextSequence(operation, out uint sequence) ||
                !IsCurrentFlowOperation(ref targetIdentity, target, flowOperationCurrent)) return;
            byte[] canonicalPayload = SerializeFlowPlacement(
                SubCanonicalFlowPlacement,
                sequence,
                target,
                placement.GdPointTag,
                placement.Active,
                placement.RouteCompleted);
            SteamP2PManager.Instance?.BroadcastSpawnSync(canonicalPayload,
                () => flowOperationCurrent() &&
                    NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target));
            if (flowOperationCurrent() && NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target))
                NpcVisualSync.Instance?.BroadcastAuthoritativeStateNow(target);

            if (flowOperationCurrent() && NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Host applied canonical Flow placement from {senderID}: " +
                    $"uid={target.unique_id}, obj_id={target.obj_id}, " +
                    $"gd_point={placement.GdPointTag}, active={placement.Active}, " +
                    $"route_completed={placement.RouteCompleted}");
        }

        /// <summary>
        /// Host: the scene lane's placement of a stock or scheduled NPC (Flow_RemoveNPCToStock, Flow_SpawnNPCFromStock; note d-cov5g1). The host
        /// makes the same canonical placement a member's Flow placement gets (ApplyFlowPlacement), then sends that placement to the members as the
        /// canonical Flow placement. The sequence is reserved before the change, so a change is never applied without its broadcast.
        /// </summary>
        internal bool ApplySceneStockPlacement(WorldGameObject target, GDPoint gdPoint, bool activate)
        {
            if (!IsHost || target == null || gdPoint == null || string.IsNullOrEmpty(gdPoint.gd_tag))
                return false;
            if (!NativeWgoIdResolver.TryBindCurrentTarget(target,
                    out NativeWgoIdResolver.Binding targetIdentity)) return false;
            object operation = CaptureSyncSequenceOperation();
            Func<bool> operationCurrent = () => operation != null && IsHost &&
                IsSyncSequenceOperationCurrent(operation);
            if (!operationCurrent()) return false;
            bool active = activate || target.gameObject.activeSelf;
            if (!TryReserveNextSequence(operation, out uint sequence))
                return false;
            if (!ApplyFlowPlacement(target, ref targetIdentity, gdPoint, active, false, operationCurrent))
                return false;
            if (!IsCurrentFlowOperation(ref targetIdentity, target, operationCurrent)) return false;
            byte[] canonicalPayload = SerializeFlowPlacement(
                SubCanonicalFlowPlacement,
                sequence,
                target,
                gdPoint.gd_tag,
                active,
                false);
            SteamP2PManager.Instance?.BroadcastSpawnSync(canonicalPayload,
                () => operationCurrent() &&
                    NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target));
            if (operationCurrent() && NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target))
                NpcVisualSync.Instance?.BroadcastAuthoritativeStateNow(target);

            if (operationCurrent() && NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Host applied scene-lane stock placement: uid={target.unique_id}, " +
                    $"obj_id={target.obj_id}, gd_point={gdPoint.gd_tag}, active={active}");
            return true;
        }

        private void HandleCanonicalFlowPlacement(BinaryReader reader, CSteamID senderID)
        {
            if (!TryReadFlowPlacement(reader, senderID, out FlowPlacement placement))
                return;
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (!operationCurrent()) return;

            WorldGameObject target = ResolveFlowPlacementWgo(
                placement, out NativeWgoIdResolver.Binding targetIdentity);
            GDPoint gdPoint = WorldMap.GetGDPointByGDTag(placement.GdPointTag, true, true);
            if (target == null ||
                !string.Equals(target.obj_id, placement.ObjId, StringComparison.Ordinal) ||
                gdPoint == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not apply canonical Flow placement: " +
                    $"uid={placement.UniqueId}, obj_id={placement.ObjId}, " +
                    $"gd_point={placement.GdPointTag}");
                return;
            }

            if (!ReleaseScheduleLeaseForPlacement(target, ref targetIdentity, operationCurrent) ||
                !operationCurrent() ||
                !ReleaseStoryWalkLeaseForPlacement(target, ref targetIdentity, operationCurrent) ||
                !operationCurrent()) return;
            if (!ApplyFlowPlacement(
                target,
                ref targetIdentity,
                gdPoint,
                placement.Active,
                placement.RouteCompleted,
                operationCurrent)) return;
            if (operationCurrent() && NativeWgoIdResolver.IsCurrentTarget(targetIdentity, target))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied canonical Flow placement: uid={target.unique_id}, " +
                    $"obj_id={target.obj_id}, gd_point={placement.GdPointTag}, " +
                    $"active={placement.Active}, route_completed={placement.RouteCompleted}");
        }

        private struct PuffFxState
        {
            public ulong OriginSteamId;
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public Bounds Bounds;
        }

        private void HandlePuffFxRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadPuffFx(reader, senderID, out PuffFxState state) ||
                state.OriginSteamId != senderID.m_SteamID)
            {
                return;
            }

            WorldGameObject target = ResolvePuffFxWgo(state);
            if (target == null ||
                !string.Equals(target.obj_id, state.ObjId, StringComparison.Ordinal) ||
                !TryMarkPuffFxRelay(target.unique_id))
            {
                return;
            }

            DrawPuffFxAtBounds(state.Bounds);
            Patches.CutsceneSyncPatches.NotifyCanonicalPuffFx(
                state.OriginSteamId,
                target.obj_id);
            if (!TryReserveNextSequence(out uint sequence)) return;
            SteamP2PManager.Instance?.BroadcastSpawnSync(
                SerializePuffFx(
                    SubCanonicalPuffFx,
                    sequence,
                    state.OriginSteamId,
                    target,
                    state.Bounds),
                () => IsActiveSyncSequenceOperationCurrent);
        }

        private void HandleCanonicalPuffFx(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadPuffFx(reader, senderID, out PuffFxState state))
                return;

            DrawPuffFxAtBounds(state.Bounds);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Replayed PuffFX for {state.ObjId} " +
                $"(uid={state.UniqueId}, origin={state.OriginSteamId}, " +
                $"pos={state.Bounds.center})");
            // Donkey's puff in an observed Gerry dig-up is his arrival: his bell rings now.
            Patches.CutsceneSyncPatches.NotifyCanonicalPuffFx(
                state.OriginSteamId,
                state.ObjId);
        }

        private bool TryReadPuffFx(
            BinaryReader reader,
            CSteamID senderID,
            out PuffFxState state)
        {
            state = default(PuffFxState);
            if (!CheckSequence(reader, senderID))
                return false;

            state.OriginSteamId = reader.ReadUInt64();
            state.UniqueId = reader.ReadInt64();
            state.ObjId = BoundedBinaryReads.ReadString(reader);
            state.CustomTag = BoundedBinaryReads.ReadString(reader);
            var center = new Vector3(
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle());
            var size = new Vector3(
                reader.ReadSingle(),
                reader.ReadSingle(),
                reader.ReadSingle());
            state.Bounds = new Bounds(center, size);

            return state.OriginSteamId != 0UL &&
                   state.UniqueId > 0L &&
                   !string.IsNullOrEmpty(state.ObjId) &&
                   state.ObjId != "0" &&
                   !HasOversizeIdentifier(
                       senderID, "puff effect", state.ObjId, state.CustomTag) &&
                   IsValidPuffFxBounds(state.Bounds);
        }

        private static byte[] SerializePuffFx(
            byte subType,
            uint sequence,
            ulong originSteamId,
            WorldGameObject wgo,
            Bounds bounds)
        {
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(wgo.unique_id);
                writer.Write(wgo.obj_id ?? string.Empty);
                writer.Write(wgo.custom_tag ?? string.Empty);
                writer.Write(bounds.center.x);
                writer.Write(bounds.center.y);
                writer.Write(bounds.center.z);
                writer.Write(bounds.size.x);
                writer.Write(bounds.size.y);
                writer.Write(bounds.size.z);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static WorldGameObject ResolvePuffFxWgo(PuffFxState state)
        {
            WorldGameObject target =
                WorldMap.GetWorldGameObjectByUniqueId(state.UniqueId, false);
            if (target != null)
                return target;

            if (!string.IsNullOrEmpty(state.CustomTag))
            {
                target = WorldMap.GetWorldGameObjectByCustomTag(
                    state.CustomTag,
                    true);
                if (target != null &&
                    string.Equals(target.obj_id, state.ObjId, StringComparison.Ordinal))
                {
                    return target;
                }
            }

            return null;
        }

        private bool TryMarkPuffFxRelay(long uniqueId)
        {
            float now = Time.realtimeSinceStartup;
            if (lastPuffFxRelayAt.TryGetValue(uniqueId, out float lastAt) &&
                now - lastAt < PuffFxRelayDedupeSeconds)
            {
                return false;
            }

            lastPuffFxRelayAt[uniqueId] = now;
            return true;
        }

        private static bool IsValidPuffFxBounds(Bounds bounds)
        {
            Vector3 center = bounds.center;
            Vector3 size = bounds.size;
            return IsFinitePuffValue(center.x) &&
                   IsFinitePuffValue(center.y) &&
                   IsFinitePuffValue(center.z) &&
                   IsFinitePuffValue(size.x) &&
                   IsFinitePuffValue(size.y) &&
                   IsFinitePuffValue(size.z) &&
                   size.x >= 0f && size.y >= 0f && size.z >= 0f &&
                   size.x <= 4096f && size.y <= 4096f && size.z <= 4096f;
        }

        private static bool IsFinitePuffValue(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void DrawPuffFxAtBounds(Bounds bounds)
        {
            if (MainGame.me?.world_root == null)
                return;

            try
            {
                PuffFX prefab = Resources.Load<PuffFX>("puff fx");
                if (prefab == null)
                    return;

                PuffFX puff = prefab.Copy(null, true, string.Empty);
                puff.transform.SetParent(MainGame.me.world_root, false);
                puff.transform.position = bounds.center;
                bool small =
                    (new Vector2(
                         Mathf.Round(bounds.size.x),
                         Mathf.Round(bounds.size.y)) / 96f).magnitude <= 1f;
                puff.small.gameObject.SetActive(small);
                puff.large.gameObject.SetActive(!small);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[SpawnSync] Could not replay PuffFX: {ex.Message}");
            }
        }

        private struct FlowPlacement
        {
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public string GdPointTag;
            public bool Active;
            public bool RouteCompleted;
        }

        private sealed class InteractionEventState
        {
            public ulong OriginSteamId;
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public Vector3 Position;
            public List<string> Events;
        }

        private void HandleInteractionEventsRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadInteractionEvents(reader, senderID, out InteractionEventState state) ||
                state.OriginSteamId != senderID.m_SteamID)
            {
                return;
            }

            WorldGameObject target = ResolveInteractionEventWgo(
                state, out NativeWgoIdResolver.Binding targetIdentity);
            if (target == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not resolve interaction-event target from {senderID}: " +
                    $"uid={state.UniqueId}, obj_id={state.ObjId}, tag={state.CustomTag}");
                return;
            }

            if (!SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target)) return;
            ObserveInteractionEventsRewrite(senderID, target, state.Events);
            if (!SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target) ||
                !ApplyInteractionEvents(target, ref targetIdentity, state.Events)) return;
            if (!TryReserveNextSequence(out uint sequence)) return;
            if (!SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target)) return;
            byte[] canonicalPayload = SerializeInteractionEvents(
                SubCanonicalInteractionEvents,
                sequence,
                state.OriginSteamId,
                target);
            SteamP2PManager.Instance?.BroadcastSpawnSync(
                canonicalPayload,
                () => IsActiveSyncSequenceOperationCurrent &&
                    SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target));

            if (SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Host canonicalized interaction-event state: " +
                    $"origin={state.OriginSteamId}, uid={target.unique_id}, " +
                    $"obj_id={target.obj_id}, events={state.Events.Count}");
        }

        private void HandleCanonicalInteractionEvents(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadInteractionEvents(reader, senderID, out InteractionEventState state))
                return;

            WorldGameObject target = ResolveInteractionEventWgo(
                state, out NativeWgoIdResolver.Binding targetIdentity);
            if (target == null)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not resolve canonical interaction-event target: " +
                    $"uid={state.UniqueId}, obj_id={state.ObjId}, tag={state.CustomTag}");
                return;
            }

            if (!ApplyInteractionEvents(target, ref targetIdentity, state.Events)) return;
            if (SpawnSyncNativeTargetPolicy.IsCurrent(targetIdentity, target))
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied canonical interaction-event state: " +
                    $"origin={state.OriginSteamId}, uid={target.unique_id}, " +
                    $"obj_id={target.obj_id}, events={state.Events.Count}");
        }

        private bool TryReadInteractionEvents(
            BinaryReader reader,
            CSteamID senderID,
            out InteractionEventState state)
        {
            state = null;
            if (!CheckSequence(reader, senderID))
                return false;

            var parsed = new InteractionEventState
            {
                OriginSteamId = reader.ReadUInt64(),
                UniqueId = reader.ReadInt64(),
                ObjId = BoundedBinaryReads.ReadString(reader),
                CustomTag = BoundedBinaryReads.ReadString(reader),
                Position = new Vector3(
                    reader.ReadSingle(),
                    reader.ReadSingle(),
                    reader.ReadSingle())
            };

            int count = reader.ReadInt32();
            if (parsed.OriginSteamId == 0UL || parsed.UniqueId <= 0L ||
                string.IsNullOrEmpty(parsed.ObjId) || parsed.ObjId == "0" ||
                HasOversizeIdentifier(
                    senderID, "interaction events", parsed.ObjId, parsed.CustomTag) ||
                count < 0 || count > MaxInteractionEvents ||
                !IsFinite(parsed.Position.x) ||
                !IsFinite(parsed.Position.y) ||
                !IsFinite(parsed.Position.z))
            {
                return false;
            }

            parsed.Events = new List<string>(count);
            for (int i = 0; i < count; i++)
            {
                string eventId = BoundedBinaryReads.ReadString(reader);
                if (string.IsNullOrEmpty(eventId) ||
                    eventId.Length > MaxInteractionEventLength)
                {
                    return false;
                }
                parsed.Events.Add(eventId);
            }

            state = parsed;
            return true;
        }

        private static byte[] SerializeInteractionEvents(
            byte subType,
            uint sequence,
            ulong originSteamId,
            WorldGameObject wgo)
        {
            var events = new List<string>();
            List<string> source = wgo.custom_interaction_events;
            if (source != null)
            {
                for (int i = 0;
                    i < source.Count && events.Count < MaxInteractionEvents;
                    i++)
                {
                    string eventId = source[i];
                    if (string.IsNullOrEmpty(eventId))
                        continue;

                    events.Add(eventId.Length > MaxInteractionEventLength
                        ? eventId.Substring(0, MaxInteractionEventLength)
                        : eventId);
                }
            }

            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(wgo.unique_id);
                writer.Write(wgo.obj_id ?? string.Empty);
                writer.Write(wgo.custom_tag ?? string.Empty);
                Vector3 position = wgo.transform.position;
                writer.Write(position.x);
                writer.Write(position.y);
                writer.Write(position.z);
                writer.Write(events.Count);
                for (int i = 0; i < events.Count; i++)
                    writer.Write(events[i]);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static WorldGameObject ResolveInteractionEventWgo(
            InteractionEventState state,
            out NativeWgoIdResolver.Binding binding)
        {
            return SpawnSyncNativeTargetPolicy.TryResolveInteractionOptionsTarget(
                    state.UniqueId,
                    state.ObjId,
                    state.CustomTag,
                    out WorldGameObject target,
                    out binding)
                ? target
                : null;
        }

        private static bool ApplyInteractionEvents(
            WorldGameObject target,
            ref NativeWgoIdResolver.Binding binding,
            List<string> events)
        {
            bool wasApplying = IsApplyingCanonicalWgoState;
            IsApplyingCanonicalWgoState = true;
            try
            {
                return SpawnSyncNativeTargetPolicy.ApplyInteractionOptions(
                    target, ref binding, events);
            }
            finally
            {
                IsApplyingCanonicalWgoState = wasApplying;
            }
        }

        private bool TryReadFlowPlacement(
            BinaryReader reader,
            CSteamID senderID,
            out FlowPlacement placement)
        {
            placement = default(FlowPlacement);
            if (!CheckSequence(reader, senderID))
                return false;

            placement.UniqueId = reader.ReadInt64();
            placement.ObjId = BoundedBinaryReads.ReadString(reader);
            placement.CustomTag = BoundedBinaryReads.ReadString(reader);
            placement.GdPointTag = BoundedBinaryReads.ReadString(reader);
            placement.Active = reader.ReadBoolean();
            placement.RouteCompleted = reader.ReadBoolean();

            return placement.UniqueId != 0L &&
                   !string.IsNullOrEmpty(placement.ObjId) &&
                   !string.IsNullOrEmpty(placement.GdPointTag) &&
                   !HasOversizeIdentifier(
                       senderID, "flow placement",
                       placement.ObjId, placement.CustomTag, placement.GdPointTag);
        }

        private static WorldGameObject ResolveFlowPlacementWgo(
            FlowPlacement placement,
            out NativeWgoIdResolver.Binding binding)
        {
            return SpawnSyncNativeTargetPolicy.TryResolveFlowPlacementTarget(
                    placement.UniqueId, placement.ObjId, placement.CustomTag,
                    out WorldGameObject target, out binding)
                ? target
                : null;
        }

        private static bool ApplyFlowPlacement(
            WorldGameObject target,
            ref NativeWgoIdResolver.Binding binding,
            GDPoint gdPoint,
            bool active,
            bool routeCompleted,
            Func<bool> operationCurrent = null)
        {
            bool wasApplying = IsApplyingCanonicalFlowPlacement;
            IsApplyingCanonicalFlowPlacement = true;
            try
            {
                return SpawnSyncNativeTargetPolicy.ApplyFlowPlacement(
                    target,
                    ref binding,
                    gdPoint,
                    active,
                    GraveyardKeeperCoop.Patches.BishopScheduleRepairPatches
                        .ObserveGdPointArrival,
                    GraveyardKeeperCoop.Patches.BishopScheduleRepairPatches
                        .ConfirmStockPlacement,
                    (wgo, position) => NpcVisualSync.Instance?.AcceptCanonicalPlacement(
                        wgo, position),
                    (wgo, position) => LiveWGOTransformSync.Instance?.AcceptCanonicalPlacement(
                        wgo, position),
                    operationCurrent);
            }
            finally
            {
                IsApplyingCanonicalFlowPlacement = wasApplying;
            }
        }

        private void HandleCutsceneActorSpawnRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID))
                return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, CaptureSyncSequenceOperation());

            long requestedUniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            bool active = reader.ReadBoolean();
            int jsonLen = reader.ReadInt32();
            if (requestedUniqueId <= 0L ||
                string.IsNullOrEmpty(objId) || objId == "0" ||
                HasOversizeIdentifier(senderID, "cutscene actor", objId) ||
                jsonLen <= 0 || jsonLen > MaxSerializedWgoBytes)
            {
                return;
            }

            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            bool ownsRemoteCutscene =
                GraveyardKeeperCoop.Patches.CutsceneSyncPatches
                    .IsRemoteNpcVisualAuthority(senderID) ||
                GraveyardKeeperCoop.Patches.NpcInteractionSyncPatches
                    .IsRemoteNpcVisualAuthority(senderID);
            if (jsonBytes.Length != jsonLen ||
                !ownsRemoteCutscene ||
                !TryDeserializeWgo(
                    jsonBytes,
                    requestedUniqueId,
                    objId,
                    out SerializableWGO serialized) ||
                !IsValidCutsceneActorSpawn(serialized))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Rejected cutscene actor spawn from {senderID}: " +
                    $"uid={requestedUniqueId}, obj_id={objId}, " +
                    $"authorized={ownsRemoteCutscene}");
                return;
            }

            WorldGameObject existing = ResolveExistingCutsceneActor(
                requestedUniqueId,
                serialized);
            long canonicalUniqueId = existing?.unique_id ??
                AllocateCanonicalUniqueId();
            if (canonicalUniqueId <= 0L)
            {
                CoopMod.Logger.LogError(
                    $"{LogPrefix} Could not allocate a canonical ID for " +
                    $"cutscene actor uid={requestedUniqueId}, obj_id={objId}");
                return;
            }

            serialized.unique_id = canonicalUniqueId;
            WorldGameObject actor = ApplyCanonicalCutsceneActorState(
                existing,
                serialized,
                active,
                admitted);
            if (actor == null)
                return;

            if (existing != null)
                ObserveNpcOverwrite(senderID, existing, serialized.obj_id);
            BroadcastCanonicalCutsceneActorSpawn(
                senderID.m_SteamID,
                requestedUniqueId,
                actor,
                active);

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Host canonicalized client cutscene actor: " +
                $"player={senderID}, requested_uid={requestedUniqueId}, " +
                $"canonical_uid={actor.unique_id}, obj_id={actor.obj_id}, " +
                $"tag={actor.custom_tag}, reused={existing != null}");
        }

        private void HandleCanonicalCutsceneActorSpawn(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID))
                return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, CaptureSyncSequenceOperation());

            ulong originSteamId = reader.ReadUInt64();
            long requestedUniqueId = reader.ReadInt64();
            long canonicalUniqueId = reader.ReadInt64();
            string objId = BoundedBinaryReads.ReadString(reader);
            bool active = reader.ReadBoolean();
            int jsonLen = reader.ReadInt32();
            if (originSteamId == 0UL || requestedUniqueId <= 0L ||
                canonicalUniqueId <= 0L ||
                string.IsNullOrEmpty(objId) || objId == "0" ||
                HasOversizeIdentifier(senderID, "canonical cutscene actor", objId) ||
                jsonLen <= 0 || jsonLen > MaxSerializedWgoBytes)
            {
                return;
            }

            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            if (jsonBytes.Length != jsonLen ||
                !TryDeserializeWgo(
                    jsonBytes,
                    canonicalUniqueId,
                    objId,
                    out SerializableWGO serialized) ||
                !IsValidCutsceneActorSpawn(serialized))
            {
                return;
            }

            if (originSteamId == SteamUser.GetSteamID().m_SteamID &&
                ApplyOriginCutsceneActorCanonicalId(
                    requestedUniqueId,
                    canonicalUniqueId,
                    serialized,
                    active))
            {
                return;
            }

            WorldGameObject existing =
                WorldMap.GetWorldGameObjectByUniqueId(
                    canonicalUniqueId,
                    false) ??
                ResolveExistingCutsceneActor(
                    requestedUniqueId,
                    serialized);
            WorldGameObject actor = ApplyCanonicalCutsceneActorState(
                existing,
                serialized,
                active,
                admitted);
            if (actor != null)
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied canonical cutscene actor: " +
                    $"origin={originSteamId}, canonical_uid={canonicalUniqueId}, " +
                    $"obj_id={objId}, tag={actor.custom_tag}");
            }
        }

        private bool ApplyOriginCutsceneActorCanonicalId(
            long requestedUniqueId,
            long canonicalUniqueId,
            SerializableWGO serialized,
            bool active)
        {
            if (!AdmitWgoInstall(serialized, null)) return false;
            WorldGameObject local =
                WorldMap.GetWorldGameObjectByUniqueId(
                    requestedUniqueId,
                    false) ??
                ResolveExistingCutsceneActor(
                    requestedUniqueId,
                    serialized);
            if (!AdmitWgoInstall(serialized, local) || local == null ||
                !string.Equals(
                    local.obj_id,
                    serialized.obj_id,
                    StringComparison.Ordinal))
            {
                return false;
            }

            bool wasApplying = IsApplyingCanonicalWgoState;
            IsApplyingCanonicalWgoState = true;
            try
            {
                if (local.unique_id != canonicalUniqueId)
                {
                    WorldGameObject collision =
                        WorldMap.GetWorldGameObjectByUniqueId(
                            canonicalUniqueId,
                            false);
                    if (collision != null && collision != local)
                    {
                        CoopMod.Logger.LogWarning(
                            $"{LogPrefix} Could not remap originating cutscene actor " +
                            $"{requestedUniqueId} -> {canonicalUniqueId}: canonical ID is occupied");
                        return false;
                    }

                    if (!TryRemapWgoUniqueId(local, canonicalUniqueId))
                        return false;
                }

                if (!string.IsNullOrEmpty(serialized.custom_tag))
                    NativeWgoIdResolver.AssignCustomTag(local, serialized.custom_tag);
                local.gameObject.SetActive(active);
                local.RefreshPositionCache();
                WGORegistry.Instance?.Register(local);
            }
            finally
            {
                IsApplyingCanonicalWgoState = wasApplying;
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Accepted canonical ID for local cutscene actor: " +
                $"requested_uid={requestedUniqueId}, canonical_uid={canonicalUniqueId}, " +
                $"obj_id={serialized.obj_id}, tag={local.custom_tag}");
            return true;
        }

        private WorldGameObject ApplyCanonicalCutsceneActorState(
            WorldGameObject target,
            SerializableWGO serialized,
            bool active,
            Func<string> revalidate)
        {
            if (revalidate() != null || !AdmitWgoInstall(serialized, target)) return null;
            WorldGameObject applied = null;
            ApplyRemote(() =>
            {
                if (revalidate() != null || !AdmitWgoInstall(serialized, target)) return;
                bool wasApplying = IsApplyingCanonicalWgoState;
                IsApplyingCanonicalWgoState = true;
                try
                {
                    WorldGameObject destination = target ??
                        WorldGameObject.InstantiateWGOPrefab();
                    if (destination == null)
                        return;

                    long previousUniqueId = destination.unique_id;
                    if (previousUniqueId > 0L &&
                        previousUniqueId != serialized.unique_id)
                    {
                        WGORegistry.Instance?.Unregister(destination);
                        WorldMap.OnDestroyWGO(destination);
                    }

                    bool restored = SpawnSyncRestoreCommit.RestoreThenRegister(
                        () => destination.RestoreFromSerializedObject(
                            serialized,
                            destination.transform.parent != MainGame.me?.world_root),
                        () =>
                        {
                            destination.gameObject.SetActive(active);
                            FinalizeRemoteWgoRestore(destination);
                        },
                        revalidate,
                        () => WGORegistry.Instance?.Register(destination),
                        () => RemoveWgoInstanceWithoutSync(destination),
                        reason => LogRefusedRestore(
                            "cutscene actor",
                            serialized.unique_id,
                            serialized.obj_id,
                            reason));
                    if (!restored) return;
                    applied = destination;
                }
                finally
                {
                    IsApplyingCanonicalWgoState = wasApplying;
                }
            });
            return applied;
        }

        private void BroadcastCanonicalCutsceneActorSpawn(
            ulong originSteamId,
            long requestedUniqueId,
            WorldGameObject actor,
            bool active)
        {
            if (!TrySerializeWgo(actor, out string json))
                return;
            if (!TryReserveNextSequence(out uint sequence)) return;

            byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new MemoryStream(jsonBytes.Length + 64))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubCanonicalCutsceneActorSpawn);
                writer.Write(sequence);
                writer.Write(originSteamId);
                writer.Write(requestedUniqueId);
                writer.Write(actor.unique_id);
                writer.Write(actor.obj_id ?? string.Empty);
                writer.Write(active);
                writer.Write(jsonBytes.Length);
                writer.Write(jsonBytes);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastSpawnSync(stream.ToArray(),
                    () => IsActiveSyncSequenceOperationCurrent);
            }
        }

        private static WorldGameObject ResolveExistingCutsceneActor(
            long requestedUniqueId,
            SerializableWGO serialized)
        {
            WorldGameObject exact =
                WorldMap.GetWorldGameObjectByUniqueId(
                    requestedUniqueId,
                    false);
            if (exact != null &&
                string.Equals(
                    exact.obj_id,
                    serialized.obj_id,
                    StringComparison.Ordinal))
            {
                return exact;
            }

            if (!string.IsNullOrEmpty(serialized.custom_tag))
            {
                WorldGameObject byTag =
                    WorldMap.GetWorldGameObjectByCustomTag(
                        serialized.custom_tag,
                        true);
                if (byTag != null &&
                    string.Equals(
                        byTag.obj_id,
                        serialized.obj_id,
                        StringComparison.Ordinal))
                {
                    return byTag;
                }
            }

            List<WorldGameObject> candidates =
                WorldMap.GetWorldGameObjectsByObjId(serialized.obj_id);
            if (candidates == null)
                return null;

            WorldGameObject nearest = null;
            float nearestSqr = 256f * 256f;
            for (int i = 0; i < candidates.Count; i++)
            {
                WorldGameObject candidate = candidates[i];
                if (candidate == null || candidate.is_removed ||
                    candidate.is_player)
                {
                    continue;
                }

                float distanceSqr =
                    (candidate.transform.position - serialized.position)
                    .sqrMagnitude;
                if (distanceSqr < nearestSqr)
                {
                    nearest = candidate;
                    nearestSqr = distanceSqr;
                }
            }
            return nearest;
        }

        private static bool IsValidCutsceneActorSpawn(
            SerializableWGO serialized)
        {
            return serialized.unique_id > 0L &&
                   !string.IsNullOrEmpty(serialized.obj_id) &&
                   serialized.obj_id != "0" &&
                   IsFinite(serialized.position.x) &&
                   IsFinite(serialized.position.y) &&
                   IsFinite(serialized.position.z) &&
                   IsNpcDefinition(serialized.obj_id);
        }

        private static bool IsNpcDefinition(string objId)
        {
            if (string.IsNullOrEmpty(objId))
                return false;

            ObjectDefinition definition =
                GameBalance.me?.GetDataOrNull<ObjectDefinition>(objId);
            if (definition == null)
                return false;

            try { return definition.IsNPC(); }
            catch { return false; }
        }

        private void HandleWgoSpawned(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;

            long uid = reader.ReadInt64();
            uint incarnation = reader.ReadUInt32();
            string objId = BoundedBinaryReads.ReadString(reader);
            int jsonLen = reader.ReadInt32();
            if (incarnation == 0U || IsStaleIncarnation(uid, incarnation)) return;
            if (HasOversizeIdentifier(senderID, "spawned object", objId)) return;
            if (jsonLen <= 0 || jsonLen > MaxSerializedWgoBytes) return;
            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            if (jsonBytes.Length != jsonLen) return;

            var existing = WorldMap.GetWorldGameObjectByUniqueId(uid, false);
            if (!TryDeserializeWgo(jsonBytes, uid, objId, out SerializableWGO serialized)) return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null) return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, operation);
            PlayersTavernEngine tavernAtReceive = CurrentTavernEngine();

            ApplyRemote(() =>
            {
                if (!AdmitWgoInstall(serialized, existing)) return;
                WorldGameObject target = existing ?? WorldGameObject.InstantiateWGOPrefab();
                if (target == null)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Could not create WGO: uid={uid}, obj_id={objId}");
                    return;
                }

                long previousUid = target.unique_id;
                if (previousUid != 0L)
                    WGORegistry.Instance?.Unregister(target);

                bool registered = SpawnSyncRestoreCommit.RestoreThenRegister(
                    () => target.RestoreFromSerializedObject(serialized, existing == null),
                    () => FinalizeRemoteWgoRestore(target),
                    admitted,
                    () => WGORegistry.Instance?.Register(target),
                    () => RemoveWgoInstanceWithoutSync(target),
                    reason => LogRefusedRestore("spawned", uid, objId, reason));
                if (!registered) return;
                WGOStateSync.Instance?.NoteIncarnation(uid, incarnation);
                NoteTavernVisitorArrival(target, tavernAtReceive, admitted);
                CoopMod.Logger.LogInfo(
                    existing != null
                        ? $"{LogPrefix} Applied spawned WGO state: uid={uid}, " +
                          $"obj_id={objId}, tag={target.custom_tag}"
                        : $"{LogPrefix} Created spawned WGO: uid={uid}, " +
                          $"obj_id={objId}, tag={target.custom_tag}");
            });
        }

        // Guide F3: an arrived object that the member's tavern engine names joins the engine's visitor list, when the list lacks it.
        // The engine is never initialized again and nothing about the object changes. The engine was captured when the frame
        // arrived, so a save replaced while the object restored changes nothing.
        private void NoteTavernVisitorArrival(WorldGameObject arrived, PlayersTavernEngine tavernAtReceive,
            Func<string> admitted)
        {
            if (arrived == null || tavernAtReceive == null || IsHost || !SessionAuthorityConfig.EnableDlcStories) return;
            TavernVisitorArrivals.Outcome outcome =
                TavernVisitorArrivals.TryAdd(tavernAtReceive, CurrentTavernEngine, arrived, admitted);
            if (outcome == TavernVisitorArrivals.Outcome.Appended || outcome == TavernVisitorArrivals.Outcome.Replaced)
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Added a tavern visitor to the engine list: uid={arrived.unique_id}, " +
                    $"obj_id={arrived.obj_id}, outcome={outcome}");
        }

        private void HandleWgoReplaced(BinaryReader reader, CSteamID senderID)
        {
            if (!TryReadWgoReplacement(
                    reader,
                    senderID,
                    true,
                    out WgoReplacement replacement))
                return;
            if (IsStaleIncarnation(replacement.NewUniqueId, replacement.Incarnation)) return;

            WorldGameObject applied = ApplyWgoReplacement(
                replacement,
                "canonical",
                CaptureSenderSessionGuard(senderID, true, CaptureSyncSequenceOperation()));
            if (applied != null)
                WGOStateSync.Instance?.NoteIncarnation(replacement.NewUniqueId, replacement.Incarnation);
        }

        // An incarnation older than the one this machine holds names an object a newer creation
        // replaced; the frame changes nothing.
        private static bool IsStaleIncarnation(long uniqueId, uint incarnation)
        {
            var sync = WGOStateSync.Instance;
            return sync != null && sync.TryGetIncarnation(uniqueId, out uint held) && incarnation < held;
        }

        private void HandleWgoReplaceRequest(
            BinaryReader reader,
            CSteamID senderID)
        {
            if (!TryReadWgoReplacement(
                    reader,
                    senderID,
                    false,
                    out WgoReplacement replacement))
                return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, CaptureSyncSequenceOperation());

            if (placementBook.TryGet(
                    senderID.m_SteamID,
                    replacement.OldUniqueId,
                    out long canonicalUniqueId))
            {
                replacement.OldUniqueId = canonicalUniqueId;
                replacement.NewUniqueId = canonicalUniqueId;
                SerializableWGO remapped = replacement.Serialized;
                remapped.unique_id = canonicalUniqueId;
                replacement.Serialized = remapped;
            }

            // A member's replacement is still applied on the host; the host
            // only notes one outside the member's reach (product decision of
            // 2026-10-28: observe first). The note is taken before applying,
            // which moves the object, and written only once it has applied.
            string replacementNote = MemberWorldEditObserver.CaptureReplacement(
                senderID,
                replacement.NewUniqueId,
                replacement.OldUniqueId);

            WorldGameObject target =
                ApplyWgoReplacement(replacement, "client request", admitted);
            if (target == null)
                return;

            MemberWorldEditObserver.Write(replacementNote);
            SendWgoReplaced(replacement.OldUniqueId, target);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Host canonicalized WGO replacement from {senderID}: " +
                $"old_uid={replacement.OldUniqueId}, " +
                $"new_uid={target.unique_id}, obj_id={target.obj_id}");
        }

        private sealed class WgoReplacement
        {
            public long OldUniqueId;
            public long NewUniqueId;
            public uint Incarnation;
            public string ObjId;
            public SerializableWGO Serialized;
        }

        private bool TryReadWgoReplacement(
            BinaryReader reader,
            CSteamID senderID,
            bool canonical,
            out WgoReplacement replacement)
        {
            replacement = null;
            if (!CheckSequence(reader, senderID))
                return false;

            long oldUid = reader.ReadInt64();
            long newUid = reader.ReadInt64();
            // Only the host's canonical replacement names the new object's incarnation; a member's
            // request does not, and the host assigns it when the replacement applies.
            uint incarnation = canonical ? reader.ReadUInt32() : 0U;
            if (canonical && incarnation == 0U) return false;
            string objId = BoundedBinaryReads.ReadString(reader);
            int jsonLen = reader.ReadInt32();
            if (oldUid == 0L ||
                newUid == 0L ||
                string.IsNullOrEmpty(objId) ||
                objId == "0" ||
                HasOversizeIdentifier(senderID, "replacement", objId) ||
                jsonLen <= 0 ||
                jsonLen > MaxSerializedWgoBytes)
            {
                return false;
            }

            byte[] jsonBytes = BoundedBinaryReads.ReadBytes(reader, jsonLen);
            if (jsonBytes.Length != jsonLen ||
                !TryDeserializeWgo(
                    jsonBytes,
                    newUid,
                    objId,
                    out SerializableWGO serialized))
            {
                return false;
            }

            replacement = new WgoReplacement
            {
                OldUniqueId = oldUid,
                NewUniqueId = newUid,
                Incarnation = incarnation,
                ObjId = objId,
                Serialized = serialized
            };
            return true;
        }

        private WorldGameObject ApplyWgoReplacement(
            WgoReplacement replacement,
            string source,
            Func<string> admitted)
        {
            if (replacement == null || admitted() != null ||
                !AdmitWgoInstall(replacement.Serialized, null)) return null;
            WorldGameObject applied = null;
            ApplyRemote(() =>
            {
                WorldGameObject oldTarget = WorldMap.GetWorldGameObjectByUniqueId(
                    replacement.OldUniqueId, false);
                WorldGameObject newTarget = WorldMap.GetWorldGameObjectByUniqueId(
                    replacement.NewUniqueId, false);
                if (!AdmitWgoInstall(replacement.Serialized, oldTarget) ||
                    !AdmitWgoInstall(replacement.Serialized, newTarget)) return;
                if (oldTarget != null && !string.Equals(oldTarget.obj_id, replacement.ObjId, StringComparison.Ordinal))
                    GraveyardKeeperCoop.Patches.RemoteWorkReplacementGuard.StopLocalWorkForReplacement(oldTarget);
                WorldGameObject target =
                    WorldMap.GetWorldGameObjectByUniqueId(
                        replacement.NewUniqueId,
                        false) ??
                    WorldMap.GetWorldGameObjectByUniqueId(
                        replacement.OldUniqueId,
                        false) ??
                    WorldGameObject.InstantiateWGOPrefab();
                if (target == null)
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Could not apply {source} replacement: " +
                        $"old_uid={replacement.OldUniqueId}, " +
                        $"new_uid={replacement.NewUniqueId}, " +
                        $"obj_id={replacement.ObjId}");
                    return;
                }

                // Stopping local work above can call out and replace the map's
                // target. Validate the final resolved object, not only the
                // instances seen before that callback.
                if (!AdmitWgoInstall(replacement.Serialized, target) || admitted() != null) return;

                // A felled tree falls here too, on a visual copy; the swap below is not delayed.
                GameObject fallCopy = RemoteFallPresentation.TryStart(target, replacement.ObjId);
                bool wasApplying = IsApplyingCanonicalWgoState;
                IsApplyingCanonicalWgoState = true;
                try
                {
                    if (replacement.OldUniqueId > 0L)
                        WGORegistry.Instance?.Unregister(
                            replacement.OldUniqueId);
                    else if (target.unique_id == replacement.OldUniqueId)
                        WGORegistry.Instance?.Unregister(target);
                    if (target.unique_id != 0L &&
                        target.unique_id != replacement.OldUniqueId)
                    {
                        WGORegistry.Instance?.Unregister(target);
                    }

                    bool registered = SpawnSyncRestoreCommit.RestoreThenRegister(
                        () => target.RestoreFromSerializedObject(
                            replacement.Serialized,
                            target.transform.parent !=
                            MainGame.me?.world_root),
                        () => FinalizeRemoteWgoRestore(target),
                        admitted,
                        () => WGORegistry.Instance?.Register(target),
                        () => RemoveWgoInstanceWithoutSync(target),
                        reason => LogRefusedRestore(
                            source + " replacement",
                            replacement.NewUniqueId,
                            replacement.ObjId,
                            reason));
                    if (!registered) return;
                    applied = target;
                }
                finally
                {
                    IsApplyingCanonicalWgoState = wasApplying;
                    if (applied == null)
                        RemoteFallPresentation.Discard(fallCopy);
                }

                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Applied {source} WGO replacement: " +
                    $"old_uid={replacement.OldUniqueId}, " +
                    $"new_uid={replacement.NewUniqueId}, " +
                    $"obj_id={replacement.ObjId}");
            });
            return applied;
        }

        private static BuildingPreviewPose CaptureBuildingPreviewPose(
            WorldGameObject wgo,
            bool canBuild)
        {
            return new BuildingPreviewPose
            {
                ObjId = wgo.obj_id ?? string.Empty,
                Position = wgo.transform.position,
                Rotation = wgo.transform.rotation,
                Scale = wgo.transform.localScale,
                Variation = wgo.variation,
                Variation2 = wgo.variation_2,
                CanBuild = canBuild,
                ZoneId =
                    MainGame.me?.build_mode_logics?.cur_build_zone_id ??
                    string.Empty,
                CustomSubZoneId =
                    BuildGrid.me != null
                        ? BuildGrid.GetCurrentSubZoneID()
                        : string.Empty,
                FootprintCells = CaptureLocalPreviewFootprint(wgo)
            };
        }

        private static List<Vector2> CaptureLocalPreviewFootprint(
            WorldGameObject wgo)
        {
            var result = new List<Vector2>();
            if (wgo == null)
                return result;

            // Vanilla stores the active floating footprint in a private static
            // list. The cells are parented to FloatingWorldGameObject rather
            // than reliably discoverable from every WorldGameObject clone, so
            // searching the WGO hierarchy produced empty preview envelopes.
            IList<FlowGridCell> cells = null;
            FloatingWorldGameObject floating =
                FloatingWorldGameObject.cur_floating;
            if (floating != null && floating.wobj == wgo &&
                FloatingFlowGridCellsField != null)
            {
                cells = FloatingFlowGridCellsField.GetValue(null)
                    as IList<FlowGridCell>;
            }

            if (cells == null)
            {
                cells = wgo.GetComponentsInChildren<FlowGridCell>(true);
            }

            for (int i = 0;
                 i < cells.Count &&
                 result.Count < MaxPreviewFootprintCells;
                 i++)
            {
                FlowGridCell cell = cells[i];
                if (cell == null ||
                    cell.cell_type != FlowGridCell.CellType.UnderObject)
                {
                    continue;
                }

                Vector3 local =
                    wgo.transform.InverseTransformPoint(
                        cell.transform.position);
                if (float.IsNaN(local.x) || float.IsInfinity(local.x) ||
                    float.IsNaN(local.y) || float.IsInfinity(local.y))
                {
                    continue;
                }
                result.Add(new Vector2(local.x, local.y));
            }

            result.Sort((left, right) =>
            {
                int x = left.x.CompareTo(right.x);
                return x != 0 ? x : left.y.CompareTo(right.y);
            });
            return result;
        }

        private static bool PreviewPosesEqual(
            BuildingPreviewPose left,
            BuildingPreviewPose right)
        {
            return string.Equals(left.ObjId, right.ObjId, StringComparison.Ordinal) &&
                   (left.Position - right.Position).sqrMagnitude < 0.0001f &&
                   Quaternion.Angle(left.Rotation, right.Rotation) < 0.01f &&
                   (left.Scale - right.Scale).sqrMagnitude < 0.0001f &&
                   left.Variation == right.Variation &&
                   left.Variation2 == right.Variation2 &&
                   left.CanBuild == right.CanBuild &&
                   string.Equals(
                       left.ZoneId,
                       right.ZoneId,
                       StringComparison.Ordinal) &&
                   string.Equals(
                       left.CustomSubZoneId,
                       right.CustomSubZoneId,
                       StringComparison.Ordinal) &&
                   PreviewFootprintsEqual(
                       left.FootprintCells,
                       right.FootprintCells);
        }

        private static bool PreviewFootprintsEqual(
            List<Vector2> left,
            List<Vector2> right)
        {
            int leftCount = left?.Count ?? 0;
            int rightCount = right?.Count ?? 0;
            if (leftCount != rightCount)
                return false;

            for (int i = 0; i < leftCount; i++)
            {
                if ((left[i] - right[i]).sqrMagnitude >= 0.000001f)
                    return false;
            }
            return true;
        }

        private static byte[] SerializeBuildingPreview(
            byte subType,
            ulong originSteamId,
            uint session,
            uint sequence,
            BuildingPreviewPose pose)
        {
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                if (subType == SubCanonicalBuildingPreview)
                    writer.Write(originSteamId);
                writer.Write(session);
                writer.Write(sequence);
                writer.Write(pose.ObjId ?? string.Empty);
                writer.Write(pose.Position.x);
                writer.Write(pose.Position.y);
                writer.Write(pose.Position.z);
                writer.Write(pose.Rotation.x);
                writer.Write(pose.Rotation.y);
                writer.Write(pose.Rotation.z);
                writer.Write(pose.Rotation.w);
                writer.Write(pose.Scale.x);
                writer.Write(pose.Scale.y);
                writer.Write(pose.Scale.z);
                writer.Write(pose.Variation);
                writer.Write(pose.Variation2);
                writer.Write(pose.CanBuild);
                writer.Write(pose.ZoneId ?? string.Empty);
                writer.Write(pose.CustomSubZoneId ?? string.Empty);
                int footprintCount = Math.Min(
                    pose.FootprintCells?.Count ?? 0,
                    MaxPreviewFootprintCells);
                writer.Write(footprintCount);
                for (int i = 0; i < footprintCount; i++)
                {
                    writer.Write(pose.FootprintCells[i].x);
                    writer.Write(pose.FootprintCells[i].y);
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static byte[] SerializeBuildingPreviewEnd(
            byte subType,
            ulong originSteamId,
            uint session,
            uint sequence)
        {
            using (var stream = new MemoryStream(32))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                if (subType == SubCanonicalBuildingPreviewEnd)
                    writer.Write(originSteamId);
                writer.Write(session);
                writer.Write(sequence);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static bool TryReadBuildingPreview(
            BinaryReader reader,
            bool hasOrigin,
            ulong fallbackOrigin,
            out ulong originSteamId,
            out uint session,
            out uint sequence,
            out BuildingPreviewPose pose)
        {
            originSteamId = hasOrigin ? reader.ReadUInt64() : fallbackOrigin;
            session = reader.ReadUInt32();
            sequence = reader.ReadUInt32();
            pose = new BuildingPreviewPose
            {
                ObjId = BoundedBinaryReads.ReadString(reader),
                Position = new Vector3(
                    reader.ReadSingle(),
                    reader.ReadSingle(),
                    reader.ReadSingle()),
                Rotation = new Quaternion(
                    reader.ReadSingle(),
                    reader.ReadSingle(),
                    reader.ReadSingle(),
                    reader.ReadSingle()),
                Scale = new Vector3(
                    reader.ReadSingle(),
                    reader.ReadSingle(),
                    reader.ReadSingle()),
                Variation = reader.ReadInt32(),
                Variation2 = reader.ReadInt32(),
                CanBuild = reader.ReadBoolean(),
                // Zone metadata was appended to the existing preview envelope,
                // so older preview-capable peers remain wire-compatible.
                ZoneId = reader.BaseStream.Position < reader.BaseStream.Length
                    ? BoundedBinaryReads.ReadString(reader)
                    : string.Empty,
                CustomSubZoneId =
                    reader.BaseStream.Position < reader.BaseStream.Length
                        ? BoundedBinaryReads.ReadString(reader)
                        : string.Empty,
                FootprintCells = new List<Vector2>()
            };

            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                int footprintCount = reader.ReadInt32();
                long remainingBytes =
                    reader.BaseStream.Length -
                    reader.BaseStream.Position;
                if (footprintCount < 0 ||
                    footprintCount > MaxPreviewFootprintCells ||
                    remainingBytes < footprintCount * 8L)
                {
                    return false;
                }

                for (int i = 0; i < footprintCount; i++)
                {
                    var cell = new Vector2(
                        reader.ReadSingle(),
                        reader.ReadSingle());
                    if (!IsFinite(cell))
                        return false;
                    pose.FootprintCells.Add(cell);
                }
            }

            if (originSteamId == 0UL || session == 0 || sequence == 0 ||
                string.IsNullOrEmpty(pose.ObjId) || pose.ObjId == "0" ||
                pose.ObjId.Length > 256 ||
                pose.ZoneId.Length > 256 ||
                pose.CustomSubZoneId.Length > 256 ||
                !IsFinite(pose.Position) || !IsFinite(pose.Rotation) ||
                !IsFinite(pose.Scale) ||
                QuaternionMagnitudeSquared(pose.Rotation) < 0.0001f ||
                Mathf.Abs(pose.Scale.x) > 100f ||
                Mathf.Abs(pose.Scale.y) > 100f ||
                Mathf.Abs(pose.Scale.z) > 100f)
            {
                return false;
            }

            ObjectDefinition definition =
                GameBalance.me?.GetDataOrNull<ObjectDefinition>(pose.ObjId);
            if (definition == null)
                return false;
            try { return !definition.IsNPC(); }
            catch { return false; }
        }

        private static bool TryReadBuildingPreviewEnd(
            BinaryReader reader,
            bool hasOrigin,
            ulong fallbackOrigin,
            out ulong originSteamId,
            out uint session,
            out uint sequence)
        {
            originSteamId = hasOrigin ? reader.ReadUInt64() : fallbackOrigin;
            session = reader.ReadUInt32();
            sequence = reader.ReadUInt32();
            return originSteamId != 0UL && session != 0 && sequence != 0;
        }

        private void BroadcastCanonicalBuildingPreviewEnd(
            ulong originSteamId,
            uint session,
            uint sequence,
            CSteamID? except = null)
        {
            byte[] payload = SerializeBuildingPreviewEnd(
                SubCanonicalBuildingPreviewEnd,
                originSteamId,
                session,
                sequence);
            for (int i = 0; i < PreviewEndRepeatCount; i++)
            {
                SteamP2PManager.Instance?.BroadcastSpawnPreview(
                    payload,
                    except);
            }
        }

        private static bool IsFinite(Vector3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        private static bool IsFinite(Quaternion value)
        {
            return IsFinite(value.x) && IsFinite(value.y) &&
                   IsFinite(value.z) && IsFinite(value.w);
        }

        private static float QuaternionMagnitudeSquared(Quaternion value)
        {
            return value.x * value.x + value.y * value.y +
                   value.z * value.z + value.w * value.w;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private long AllocateTemporaryPlacementId()
        {
            for (int i = 0; i < 100000; i++)
            {
                if (nextTemporaryPlacementId < TemporaryPlacementIdMin)
                    return 0L;

                long candidate = nextTemporaryPlacementId--;
                bool registryHasCandidate = WGORegistry.Instance != null &&
                    WGORegistry.Instance.TryGet(candidate, out WorldGameObject _);
                if (!registryHasCandidate &&
                    WorldMap.GetWorldGameObjectByUniqueId(candidate, false) == null)
                {
                    return candidate;
                }
            }
            return 0L;
        }

        private static void RemoveWgoInstanceWithoutSync(WorldGameObject wgo)
        {
            if (wgo == null)
                return;

            WGORegistry.Instance?.Unregister(wgo);
            WorldMap.OnDestroyWGO(wgo);
            UnityEngine.Object.Destroy(wgo.gameObject);
        }

        private static long AllocateCanonicalUniqueId()
        {
            for (int i = 0; i < 4096; i++)
            {
                long candidate = UniqueID.GetUniqueID();
                if (candidate > 0L && !IsTemporaryPlacementId(candidate) &&
                    WorldMap.GetWorldGameObjectByUniqueId(candidate, false) == null)
                {
                    return candidate;
                }
            }
            return 0L;
        }

        private static bool TryRemapWgoUniqueId(
            WorldGameObject wgo,
            long newUniqueId)
        {
            if (wgo == null || newUniqueId <= 0L)
                return false;
            if (wgo.unique_id == newUniqueId)
                return true;

            WorldGameObject collision =
                WorldMap.GetWorldGameObjectByUniqueId(newUniqueId, false);
            if (collision != null && collision != wgo)
                return false;

            long oldUniqueId = wgo.unique_id;
            try
            {
                if (oldUniqueId > 0L)
                {
                    WGORegistry.Instance?.Unregister(wgo);
                    WorldMap.OnDestroyWGO(wgo);
                }

                wgo.unique_id = newUniqueId;
                WorldMap.OnAddNewWGO(wgo);
                WGORegistry.Instance?.Register(wgo);
                if (WorldMap.GetWorldGameObjectByUniqueId(
                        newUniqueId,
                        false) != wgo)
                {
                    throw new InvalidOperationException(
                        "WorldMap did not register the remapped WGO");
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefixStatic} Failed to remap WGO ID " +
                    $"{oldUniqueId} -> {newUniqueId}: {ex.Message}");
                try
                {
                    if (wgo.unique_id == newUniqueId)
                    {
                        WGORegistry.Instance?.Unregister(wgo);
                        WorldMap.OnDestroyWGO(wgo);
                    }
                    wgo.unique_id = oldUniqueId;
                    WorldMap.OnAddNewWGO(wgo);
                    WGORegistry.Instance?.Register(wgo);
                }
                catch { }
                return false;
            }
        }

        private static bool IsValidBuildingPlacement(SerializableWGO serialized)
        {
            if (string.IsNullOrEmpty(serialized.obj_id) || serialized.obj_id == "0" ||
                float.IsNaN(serialized.position.x) || float.IsInfinity(serialized.position.x) ||
                float.IsNaN(serialized.position.y) || float.IsInfinity(serialized.position.y) ||
                float.IsNaN(serialized.position.z) || float.IsInfinity(serialized.position.z))
            {
                return false;
            }

            ObjectDefinition definition =
                GameBalance.me?.GetDataOrNull<ObjectDefinition>(serialized.obj_id);
            if (definition == null)
                return false;

            try { return !definition.IsNPC(); }
            catch { return false; }
        }

        private static bool IsTemporaryPlacementId(long uniqueId)
        {
            return uniqueId >= TemporaryPlacementIdMin &&
                   uniqueId <= TemporaryPlacementIdMax;
        }

        // The facts a receive handler was admitted under, captured at dispatch and checked again
        // after each native restore: the lobby, the local role, the sender (the lobby owner for a
        // host frame, a lobby member for a member's request) and the sync sequence lease.
        private static void LogRefusedRestore(string source, long uniqueId, string objId, string reason)
        {
            CoopMod.Logger.LogWarning(
                $"{LogPrefixStatic} Refused restored WGO from {source}: uid={uniqueId}, " +
                $"obj_id={objId}: {reason}; the restored object was destroyed");
        }

        internal static bool PeerSupportsBuildingPreview(CSteamID peer)
        {
            CSteamID lobbyID =
                SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (peer == CSteamID.Nil || lobbyID == CSteamID.Nil)
                return false;

            string capability = SteamMatchmaking.GetLobbyMemberData(
                lobbyID,
                peer,
                BuildingPreviewCapabilityKey);
            return string.Equals(
                capability,
                BuildingPreviewCapabilityValue,
                StringComparison.Ordinal);
        }

        private void FinalizeRemoteWgoRestore(WorldGameObject target)
        {
            if (target == null)
                return;

            target.RefreshPositionCache();
            // RestoreFromSerializedObject stops short of WorldGameObject.OnJustSpawned,
            // which is where vanilla registers the object with its WorldZone. Without
            // this, client-placed graves exist visually on the host but are absent from
            // the graveyard's WGO list, so neither total quality nor the skull hint can
            // include them.
            target.RecalculateZoneBelonging();
            ChunkedGameObject chunk =
                target.GetComponentInChildren<ChunkedGameObject>(true);
            if (chunk != null)
            {
                chunk.destroyed = false;
                chunk.pending_to_remove = false;
                chunk.RecalculateChunk();
                ChunkManager.OnAddNewObject(chunk);

                WorldGameObject player = MainGame.me?.player;
                if (player != null &&
                    (player.transform.position - target.transform.position)
                    .sqrMagnitude <= 2048f * 2048f)
                {
                    chunk.obj_visible = true;
                    chunk.UpdateVisibility();
                }
            }

            try
            {
                target.Redraw(true);
                target.GetComponentInChildren<SmartDrawer>(true)?.Redraw(true);

                // Replacing an object changes the quality source (for example,
                // grave_empty -> grave_corp -> grave_ground), but a graphics redraw
                // does not rebuild BubbleWidgetData. Match the observing player's
                // current quality visibility, including a remote build presentation.
                PlayerComponent localPlayer = MainGame.me?.player_char?.player;
                WorldZone objectZone = target.GetMyWorldZone();
                bool showQuality = target.show_quality_hint;
                if (objectZone != null)
                {
                    if (objectZone == presentedRemoteQualityZone)
                        showQuality = true;
                    else if (localPlayer?.current_zone == objectZone)
                        showQuality = localPlayer.show_wgo_qualities;
                }
                target.SetQualityHint(showQuality);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefixStatic} Failed to redraw restored WGO " +
                    $"uid={target.unique_id}, obj_id={target.obj_id}: {ex.Message}");
            }
        }

        private const string LogPrefixStatic = "[SpawnSync]";

        private static bool AdmitWgoInstall(SerializableWGO serialized, WorldGameObject target)
        {
            if (Ownership.NativeSerializableWgoBoundary.TryValidateForInstall(serialized, out string error) &&
                Ownership.NativeSerializableWgoBoundary.TryValidateTarget(target, out error)) return true;
            CoopMod.Logger.LogWarning($"{LogPrefixStatic} Refused WGO install: {error}");
            return false;
        }

        private bool TrySerializeWgo(WorldGameObject wgo, out string json)
        {
            json = null;
            try
            {
                if (!Ownership.NativeSerializableWgoBoundary.TryCapture(wgo, out _, out json, out string error))
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Refused WGO capture: {error}");
                    return false;
                }
                int byteCount = string.IsNullOrEmpty(json) ? 0 : Encoding.UTF8.GetByteCount(json);
                if (byteCount <= 0 || byteCount > MaxSerializedWgoBytes)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Serialized WGO too large/empty: uid={wgo.unique_id}, obj_id={wgo.obj_id}, bytes={byteCount}");
                    json = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Failed to serialize WGO uid={wgo?.unique_id}, obj_id={wgo?.obj_id}: {ex.Message}");
                return false;
            }
        }

        private bool TryDeserializeWgo(byte[] jsonBytes, long expectedUid, string expectedObjId, out SerializableWGO serialized)
        {
            serialized = default(SerializableWGO);
            try
            {
                string json = new UTF8Encoding(false, true).GetString(jsonBytes);
                if (!Ownership.NativeSerializableWgoBoundary.TryDeserialize(json, expectedUid,
                        expectedObjId, out serialized, out string error))
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Refused WGO JSON: {error}");
                    return false;
                }
                if (serialized.unique_id != expectedUid ||
                    string.IsNullOrEmpty(serialized.obj_id) ||
                    !string.Equals(serialized.obj_id, expectedObjId, StringComparison.Ordinal))
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Spawn state identity mismatch: packet uid={expectedUid}, obj_id={expectedObjId}, " +
                        $"state uid={serialized.unique_id}, obj_id={serialized.obj_id}");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Failed to deserialize WGO uid={expectedUid}, obj_id={expectedObjId}: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Identifies a visual-only projection of another player's build cursor.
    /// These objects are deliberately excluded from every authoritative WGO lane.
    /// </summary>
    internal sealed class RemoteBuildingPreviewMarker : MonoBehaviour
    {
        private readonly List<Vector2> footprintOffsets =
            new List<Vector2>();
        private readonly List<FlowGridCell> footprintCells =
            new List<FlowGridCell>();
        private GameObject footprintRoot;
        private GameObject dockMarkerRoot;
        private bool dockMarkersBuilt;
        private bool hasBuildableState;
        private bool lastBuildable;

        internal bool SetBuildable(bool canBuild)
        {
            if (hasBuildableState && lastBuildable == canBuild)
                return false;

            hasBuildableState = true;
            lastBuildable = canBuild;
            return true;
        }

        internal bool ApplyFootprint(
            List<Vector2> offsets,
            bool canBuild)
        {
            int count = offsets?.Count ?? 0;
            bool layoutChanged = footprintOffsets.Count != count;
            if (!layoutChanged)
            {
                for (int i = 0; i < count; i++)
                {
                    if ((footprintOffsets[i] - offsets[i]).sqrMagnitude >=
                        0.000001f)
                    {
                        layoutChanged = true;
                        break;
                    }
                }
            }

            if (layoutChanged)
            {
                ClearFootprint();
                if (count > 0)
                {
                    footprintRoot =
                        new GameObject("RemoteBuildFootprint");
                    footprintRoot.transform.SetParent(
                        transform,
                        false);
                    for (int i = 0; i < count; i++)
                    {
                        Vector2 offset = offsets[i];
                        FlowGridCell cell = FlowGridCell.Create(
                            footprintRoot.transform,
                            offset,
                            3,
                            FlowGridCell.CellType.UnderObject);
                        footprintOffsets.Add(offset);
                        footprintCells.Add(cell);
                    }
                }
            }

            for (int i = 0; i < footprintCells.Count; i++)
            {
                FlowGridCell cell = footprintCells[i];
                if (cell != null)
                    cell.SetRedColorState(!canBuild);
            }
            return layoutChanged;
        }

        internal bool ApplyDockMarkers(
            WorldGameObject preview,
            bool forceRebuild)
        {
            if (preview == null || MainGame.me?.dock_point_marker == null)
                return false;
            if (dockMarkersBuilt && !forceRebuild)
                return false;

            ClearDockMarkers();
            dockMarkersBuilt = true;
            DockPoint[] dockPoints =
                preview.GetComponentsInChildren<DockPoint>();
            if (dockPoints.Length == 0)
                return true;

            dockMarkerRoot = new GameObject("RemoteBuildDockMarkers");
            dockMarkerRoot.transform.SetParent(transform, false);
            for (int i = 0; i < dockPoints.Length; i++)
            {
                DockPoint dockPoint = dockPoints[i];
                if (dockPoint == null)
                    continue;

                GameObject prefab;
                try
                {
                    prefab = MainGame.me.dock_point_marker.GetMarker(
                        dockPoint.GetActionDir());
                }
                catch (ArgumentOutOfRangeException)
                {
                    continue;
                }

                if (prefab == null)
                    continue;

                GameObject dockMarker = Instantiate(prefab);
                dockMarker.transform.SetParent(
                    dockMarkerRoot.transform,
                    false);
                dockMarker.transform.position =
                    dockPoint.transform.position;
            }
            return true;
        }

        private void OnDestroy()
        {
            ClearFootprint();
            ClearDockMarkers();
        }

        private void ClearFootprint()
        {
            footprintOffsets.Clear();
            footprintCells.Clear();
            if (footprintRoot == null)
                return;

            footprintRoot.SetActive(false);
            Destroy(footprintRoot);
            footprintRoot = null;
        }

        private void ClearDockMarkers()
        {
            if (dockMarkerRoot == null)
                return;

            dockMarkerRoot.SetActive(false);
            Destroy(dockMarkerRoot);
            dockMarkerRoot = null;
        }
    }
}
