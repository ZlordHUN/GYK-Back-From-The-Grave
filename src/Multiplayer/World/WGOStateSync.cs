using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Separates the newest currently applied WGO incarnation from a retained
    /// removal tombstone for native save-identity continuity checks.
    /// </summary>
    internal struct NativeWgoIncarnationEvidence
    {
        internal bool HasLiveIncarnation;
        internal uint LiveIncarnation;
        internal bool HasRemovedIncarnation;
        internal uint RemovedIncarnation;
        // The exact object the registry held under the id when this machine recorded LiveIncarnation from
        // a host frame, for a generation above the base. Null for a generation it only holds.
        internal WorldGameObject InstalledReplica;
    }

    /// <summary>
    /// Synchronizes live WorldGameObject lifecycle and state after the initial host save transfer.
    /// Uses the game's own SerializableWGO format so object mutations stay aligned with save data:
    /// spawn/despawn/replace, transform, tags, params/item payload, craft/movement state, variation,
    /// skin, interaction events, worker links, porter data, chunk state, and zone/GD point context.
    /// </summary>
    public class WGOStateSync : MonoBehaviour
    {
        private const byte PayloadVersion = 3;
        private const byte EnvelopeSnapshot = 0;
        private const byte EnvelopeBegin = 1;
        private const byte EnvelopeChunk = 2;
        private const byte EnvelopeEnd = 3;
        private const byte EnvelopeVersion = 1;
        private const float SyncIntervalSeconds = 15f;
        private const float InitialSnapshotDelaySeconds = 20f;
        private const float EchoSuppressSeconds = 0.5f;
        private const int CaptureObjectsPerFrame = 32;
        private const double CaptureBudgetMilliseconds = 0.75;
        private const int ApplyObjectsPerFrame = 12;
        private const double ApplyBudgetMilliseconds = 0.75;
        private const int ChunkPayloadBytes = 32 * 1024;
        private const int MaxSnapshotBytes = 32 * 1024 * 1024;
        private const int MaxWgoEntries = 12000;
        // The host keeps this many removal records, and a snapshot lists at most as many. The
        // bound equals the capacity, so a full snapshot always fits the list it carries.
        private const int MaxRemovalLedgerEntries = 4096;
        private const int MaxRemovedKeys = MaxRemovalLedgerEntries;

        // Snapshots that arrive behind a budgeted apply wait here instead of
        // being dropped. The host has no WGO resend path, so the bound trades a
        // visible divergence latch for memory a slow apply could otherwise pin.
        private const int MaxQueuedSnapshots = 4;
        private const int MaxQueuedSnapshotBytes = 8 * 1024 * 1024;

        private static WGOStateSync _instance;
        public static WGOStateSync Instance => _instance;

        // Phase B: objects this game destroyed or saw destroyed, by unique id,
        // with the time. A snapshot the host captured before a destroy can
        // arrive after it, and its entry would create the object again: a ghost
        // the players could harvest a second time. Such an entry is skipped for
        // a while. The time restarts when this game's destroy notice is sent,
        // and the record is cleared with the sync and on a new world, whose
        // unique ids can repeat. A destroy in that new world is kept even if
        // its first snapshot has not captured the new world context yet.
        private const float RecentDestroyWindowSeconds = 60f;
        private const int MaxRecentDestroys = 4096;
        private readonly Dictionary<long, float> recentlyDestroyed = new Dictionary<long, float>();
        private readonly Queue<long> recentDestroyOrder = new Queue<long>();
        // Local destroys still waiting to be sent from the destroy spill. Each keeps the guard.
        private readonly HashSet<long> destroyGuardHolds = new HashSet<long>();
        // Host: removals by wire key ("u:<unique id>"), each at the snapshot sequence that first
        // carries it. A delta lists the removals recorded since the last broadcast. The ledger is
        // one world's: it is cleared with the recent-destroy record and with the sequence session.
        private readonly TombstoneLedger<string> removalLedger = new TombstoneLedger<string>(MaxRemovalLedgerEntries);
        // Receiver: the newest snapshot sequence that created or removed each key in the current
        // world. A removal applies only when its revision is newer. Released with the world, the
        // session and the host's origin.
        private readonly Dictionary<string, uint> removalStamps = new Dictionary<string, uint>(StringComparer.Ordinal);
        // Host: a refused publication keeps its keys for each refused peer until a publication is accepted for
        // that peer. Bounded per peer, and released with the peer and the world.
        private readonly WgoPeerRetryQueue peerRetryQueue = new WgoPeerRetryQueue(WgoPeerRetryPolicy.MaxKeysPerPeer);
        // Host: the newest publication's exact envelope, kept while it is still the newest revision. A queued
        // retry resends these bytes and does not serialize again.
        private readonly WgoRetainedPublication retainedPublication = new WgoRetainedPublication();
        // Host: when the campaign-global baseline was last reconciled, and whether a departure asked for one.
        private float lastReconcileAt;
        private bool reconcileRequested;
        // Per-object incarnation, by unique id. The host assigns a new one whenever an object is
        // created or replaced, from a counter that only rises within the sync session, and every
        // machine keeps the newest it has applied. Removed generations are kept separately on each
        // peer as bounded tombstones; the host also publishes them with removals. Both are cleared
        // with the world and the session. A removal or destroy naming an older incarnation than
        // the one a machine holds never deletes that newer object.
        private readonly Dictionary<long, uint> incarnationByUid = new Dictionary<long, uint>();
        // The newest removed incarnation remembered on this peer. On the host this follows the durable removal
        // ledger's order; receivers also retain bounded removal evidence so native baseline identity can distinguish
        // an ended saved object from a currently applied generation.
        private readonly Dictionary<string, uint> removedIncarnations = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly LinkedList<string> removedIncarnationOrder = new LinkedList<string>();
        private readonly Dictionary<string, LinkedListNode<string>> removedIncarnationNodes =
            new Dictionary<string, LinkedListNode<string>>(StringComparer.Ordinal);
        // The exact object this machine installed for a creation generation a host frame carried (HostCreatedReplicas).
        // Cleared with the incarnations above.
        private readonly HostCreatedReplicas hostCreatedReplicas = new HostCreatedReplicas();
        // One warning per world and session for retained removals the table cannot name.
        private bool unnamedIncarnationWarned;
        // A no-publication campaign restore ran against this lifecycle owner. Preserve its durable removal and
        // incarnation watermark through the first later EnableSync, which otherwise performs a broad session reset.
        private bool preserveCampaignRemovalsOnNextEnable;
        // Every object the save loaded, and every object never created or replaced in this session, has the base
        // incarnation on every machine without being listed. The host's table holds only created and replaced
        // objects; the counter starts above the base and rises within the session.
        internal const uint BaseIncarnation = 1U;
        private uint lastIncarnation = BaseIncarnation;
        public static bool IsProcessingRemote { get; private set; }

        private sealed class ReceiveState
        {
            public ulong OriginSteamId;
            public object OriginLifetime;
            public ulong TransferId;
            public WgoSnapshotContext Context;
            public int TotalBytes;
            public int ChunkSize;
            public int TotalChunks;
            public int ReceivedChunks;
            public byte[][] Chunks;
            public DateTime Started;
        }

        private sealed class WgoSnapshotContext
        {
            public WGOStateSync Sync;
            public object SyncCycle;
            public object SubscriptionCycle;
            public SteamP2PManager Transport;
            public OnlineCoopManager Online;
            public SteamLobbyManager Lobby;
            public ActorOperationSessionBinding Session;
            public ActorOperationSessionRole Role;
            public ulong WorldGenerationId;
            public MainGame Game;
            public GameSave Save;
            public object Map;
            public object Logics;
            public Transform WorldRoot;
            public List<WorldGameObject> WorldMapObjects;
            public WGORegistry Registry;
            public bool RequireGameStarted;
            public bool RequireSyncEnabled;
            public bool Invalidated;

            public bool IsCurrent()
            {
                if (Invalidated) return false;
                try
                {
                    if (!IsPassiveStateMatch() || !IsPassiveStateMatch())
                    {
                        Invalidated = true;
                        return false;
                    }
                    return true;
                }
                catch (Exception)
                {
                    Invalidated = true;
                    return false;
                }
            }

            private bool IsPassiveStateMatch()
            {
                if (Sync == null || !ReferenceEquals(WGOStateSync.Instance, Sync) ||
                    (RequireSyncEnabled && !Sync.isSyncEnabled) || !Sync.isActiveAndEnabled ||
                    !ReferenceEquals(Sync.syncLifecycleCycle, SyncCycle) || SyncCycle == null ||
                    !ReferenceEquals(Sync.receiverSubscriptionCycle, SubscriptionCycle) || SubscriptionCycle == null ||
                    !ReferenceEquals(Sync.receiverSubscriptionTransport, Transport) ||
                    Sync.receiverSubscriptionHandler == null ||
                    Transport == null || !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) || Online == null ||
                    !Online.IsOnlineCoopEnabled || Online.IsHost != (Role == ActorOperationSessionRole.Host) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) || Lobby == null ||
                    !SteamManager.Initialized || !Lobby.IsInLobby || Session == null ||
                    Lobby.CurrentLobbyID.m_SteamID != Session.LobbyId ||
                    !ReferenceEquals(MainGame.me, Game) || Game == null ||
                    !ReferenceEquals(Game.save, Save) || Save == null ||
                    !ReferenceEquals(Save.map, Map) || !ReferenceEquals(Save.game_logics, Logics) ||
                    !ReferenceEquals(Game.world_root, WorldRoot) || WorldRoot == null ||
                    !ReferenceEquals(WorldMap.objs, WorldMapObjects) || WorldMapObjects == null ||
                    !ReferenceEquals(WGORegistry.Instance, Registry))
                    return false;

                if (RequireGameStarted && !MainGame.game_started) return false;

                if (Session.LobbyId == 0UL || Session.HostSteamId == 0UL ||
                    Session.LocalActorSteamId == 0UL || Session.Epoch == 0UL || Session.Role != Role)
                    return false;
                if (Role == ActorOperationSessionRole.Host &&
                    Session.LocalActorSteamId != Session.HostSteamId)
                    return false;
                if (Role == ActorOperationSessionRole.Client &&
                    Session.LocalActorSteamId == Session.HostSteamId)
                    return false;
                if (WorldGenerationId == 0UL ||
                    !Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId))
                    return false;
                return Transport.IsStateReceiverSessionBound(Session);
            }

            // Owner/account reads can reenter session setup. Use this only before
            // callback-capable admissions; native writes and post-callback fences
            // use IsCurrent(), which is passive and reference based.
            public bool Authorize()
            {
                if (!IsCurrent()) return false;
                try
                {
                    if (!Transport.TryGetStateReceiverSession(out var current) ||
                        !SameSession(Session, current))
                    {
                        Invalidated = true;
                        return false;
                    }
                    return IsCurrent();
                }
                catch (Exception)
                {
                    Invalidated = true;
                    return false;
                }
            }

            public bool Matches(WgoSnapshotContext other) => !Invalidated && other != null && !other.Invalidated &&
                ReferenceEquals(Sync, other.Sync) && ReferenceEquals(SyncCycle, other.SyncCycle) &&
                ReferenceEquals(SubscriptionCycle, other.SubscriptionCycle) &&
                ReferenceEquals(Transport, other.Transport) && ReferenceEquals(Online, other.Online) &&
                ReferenceEquals(Lobby, other.Lobby) && SameSession(Session, other.Session) &&
                Role == other.Role && WorldGenerationId == other.WorldGenerationId &&
                ReferenceEquals(Game, other.Game) &&
                ReferenceEquals(Save, other.Save) && ReferenceEquals(Map, other.Map) &&
                ReferenceEquals(Logics, other.Logics) && ReferenceEquals(WorldRoot, other.WorldRoot) &&
                ReferenceEquals(WorldMapObjects, other.WorldMapObjects) &&
                ReferenceEquals(Registry, other.Registry);
        }

        // Recent destroy records have to follow the world before the first
        // snapshot context for that world exists. This captures only passive
        // object identities; it never asks Steam or the lobby owner for proof.
        private sealed class RecentDestroyWorldIdentity
        {
            public WGOStateSync Sync;
            public object SyncCycle;
            public object SubscriptionCycle;
            public SteamP2PManager Transport;
            public OnlineCoopManager Online;
            public SteamLobbyManager Lobby;
            public ActorOperationSessionBinding Session;
            public ActorOperationSessionRole? Role;
            public ulong WorldGenerationId;
            public MainGame Game;
            public GameSave Save;
            public object Map;
            public object Logics;
            public Transform WorldRoot;
            public List<WorldGameObject> WorldMapObjects;
            public WGORegistry Registry;
            public bool SessionBoundaryObserved;

            public bool Matches(RecentDestroyWorldIdentity other)
            {
                if (other == null || !ReferenceEquals(Sync, other.Sync) ||
                    !ReferenceEquals(SyncCycle, other.SyncCycle) ||
                    !ReferenceEquals(SubscriptionCycle, other.SubscriptionCycle) ||
                    !ReferenceEquals(Transport, other.Transport) || !ReferenceEquals(Online, other.Online) ||
                    !ReferenceEquals(Lobby, other.Lobby) ||
                    (Session != null && other.Session != null && !SameSession(Session, other.Session)) ||
                    (Role.HasValue && other.Role.HasValue && Role.Value != other.Role.Value) ||
                    (WorldGenerationId != 0UL && other.WorldGenerationId != 0UL &&
                     WorldGenerationId != other.WorldGenerationId) ||
                    !ReferenceEquals(Game, other.Game) || !ReferenceEquals(Save, other.Save) ||
                    !ReferenceEquals(Map, other.Map) || !ReferenceEquals(Logics, other.Logics) ||
                    !ReferenceEquals(WorldRoot, other.WorldRoot) ||
                    !ReferenceEquals(WorldMapObjects, other.WorldMapObjects) ||
                    !ReferenceEquals(Registry, other.Registry))
                    return false;
                return true;
            }

            public bool Matches(WgoSnapshotContext context) => context != null &&
                ReferenceEquals(Sync, context.Sync) && ReferenceEquals(SyncCycle, context.SyncCycle) &&
                ReferenceEquals(SubscriptionCycle, context.SubscriptionCycle) &&
                ReferenceEquals(Transport, context.Transport) && ReferenceEquals(Online, context.Online) &&
                ReferenceEquals(Lobby, context.Lobby) &&
                (Session == null || SameSession(Session, context.Session)) &&
                (!Role.HasValue || Role.Value == context.Role) &&
                (WorldGenerationId == 0UL ||
                 WorldGenerationId == context.WorldGenerationId) &&
                ReferenceEquals(Game, context.Game) &&
                ReferenceEquals(Save, context.Save) && ReferenceEquals(Map, context.Map) &&
                ReferenceEquals(Logics, context.Logics) && ReferenceEquals(WorldRoot, context.WorldRoot) &&
                ReferenceEquals(WorldMapObjects, context.WorldMapObjects) &&
                ReferenceEquals(Registry, context.Registry);

            public static RecentDestroyWorldIdentity FromContext(WgoSnapshotContext context) =>
                new RecentDestroyWorldIdentity
                {
                    Sync = context.Sync,
                    SyncCycle = context.SyncCycle,
                    SubscriptionCycle = context.SubscriptionCycle,
                    Transport = context.Transport,
                    Online = context.Online,
                    Lobby = context.Lobby,
                    Session = context.Session,
                    Role = context.Role,
                    WorldGenerationId = context.WorldGenerationId,
                    Game = context.Game,
                    Save = context.Save,
                    Map = context.Map,
                    Logics = context.Logics,
                    WorldRoot = context.WorldRoot,
                    WorldMapObjects = context.WorldMapObjects,
                    Registry = context.Registry
                };
        }

        private sealed class CaptureState
        {
            public WgoSnapshotContext Context;
            public bool Processing;
            public bool Aborted;
            public bool FullSnapshot;
            public bool Force;
            public bool Broadcast;
            public List<WorldGameObject> WorldObjects;
            public long RegistryRevision;
            public int Index;
            public List<WgoStateEntry> Entries = new List<WgoStateEntry>();
            public Dictionary<string, ulong> CurrentFingerprints = new Dictionary<string, ulong>();
            public DateTime Started;
        }

        private sealed class ApplyState
        {
            public WgoSnapshotContext Context;
            public object OriginLifetime;
            public object Token = new object();
            public WgoStateSnapshot Snapshot;
            // For a full snapshot a joining client reports on: the SHA-256 of its exact bytes.
            public byte[] Digest;
            public bool SequenceReserved;
            public int EntryIndex;
            public int RemovalIndex;
            public HashSet<string> RemoteKeys = new HashSet<string>();
            // Entries this machine could not install; they are not certified.
            public HashSet<string> SkippedKeys;
            public DateTime Started;
            // Diagnostics (profiling on): time spent installing entries, and the slow ones.
            public double DiagnosticEntryMs;
            public int DiagnosticSlowCount;
            public List<string> DiagnosticSlowEntries;
        }

        private sealed class QueuedSnapshot
        {
            public WgoStateSnapshot Snapshot;
            public WgoSnapshotContext Context;
            public object OriginLifetime;
            public int ByteCost;
            public byte[] Digest;
        }

        // The receive cursor of each origin, kept by the shared sequencer in monotonic mode. Its
        // applied revision is the last sequence reserved for the origin. The queued snapshots stay
        // in pendingSnapshots, because the sequencer cannot drop part of a held set, keep applying
        // after an overflow, or supersede a lower entry (see TryReserveSnapshotSequence).
        private readonly Dictionary<ulong, EpochDeltaSequencer<WgoStateSnapshot>> sequencerByOrigin =
            new Dictionary<ulong, EpochDeltaSequencer<WgoStateSnapshot>>();
        // A released origin's sequence restarts in the same session tuple.
        // Snapshot, apply and transfer work pin this reference so old work cannot
        // cross the release boundary even when the Steam ID rejoins immediately.
        private readonly Dictionary<ulong, object> originLifetimes = new Dictionary<ulong, object>();
        private readonly Dictionary<string, ulong> authoritativeFingerprints = new Dictionary<string, ulong>();
        private readonly Dictionary<string, ReceiveState> pendingReceives = new Dictionary<string, ReceiveState>();
        private readonly HashSet<string> completedTransferIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> completedTransferOrder = new Queue<string>();

        // Incomplete chunked transfers are bounded and expire so a peer that
        // restarts or abandons a transfer cannot reserve memory indefinitely.
        private readonly IncompleteReceiveTracker pendingTransferTracker =
            new IncompleteReceiveTracker(IncompleteReceiveLimits.Default);
        private readonly ReceiveFaultThrottle transferFaults =
            new ReceiveFaultThrottle(
                ReceiveFaultThrottle.DefaultMaxEntries,
                ReceiveFaultThrottle.DefaultIntervalSeconds);
        private readonly List<IncompleteReceiveEntry> expiredTransfers =
            new List<IncompleteReceiveEntry>(
                IncompleteReceiveLimits.Default.MaxConcurrent);

        private bool isSyncEnabled;
        private object receiverSubscriptionCycle;
        private SteamP2PManager receiverSubscriptionTransport;
        private Action<CSteamID, byte[]> receiverSubscriptionHandler;
        private object syncLifecycleCycle;
        private object captureAdmissionCycle;
        private ActorOperationSessionBinding retainedSequenceSession;
        private ulong retainedSequenceGeneration;
        private WgoSnapshotContext retainedWorldContext;
        private RecentDestroyWorldIdentity recentDestroyWorldIdentity;
        private static object activeRemoteApplyToken;

        /// <summary>Subscription readiness only; does not certify an applied baseline.</summary>
        public bool IsStateReceiverReady => isSyncEnabled && isActiveAndEnabled &&
            receiverSubscriptionTransport != null &&
            receiverSubscriptionHandler != null && receiverSubscriptionCycle != null &&
            ReferenceEquals(receiverSubscriptionTransport, SteamP2PManager.Instance);
        private bool hasAuthoritativeBaseline;
        private bool isApplyingRemote;
        private float lastSendTime = -SyncIntervalSeconds;
        private float suppressSendUntil;
        private float initialSnapshotAllowedTime;
        private uint nextSequence;
        // The sequence of the last full broadcast this host actually sent (0 when none in this session).
        private uint lastFullBroadcastSequence;
        private ulong nextTransferId;
        private ulong lastSentCompleteFingerprint;
        private bool hasLastSentCompleteFingerprint;
        private CaptureState activeCapture;
        private ApplyState activeApply;

        // Decoded, authenticated snapshots waiting behind the active apply, in
        // ascending sequence. Every entry comes from the one origin this session
        // admits (its host), so the sequence alone orders the queue. Nothing here
        // has reserved its receive sequence or touched native state yet.
        private readonly List<QueuedSnapshot> pendingSnapshots =
            new List<QueuedSnapshot>(MaxQueuedSnapshots);
        private int pendingSnapshotBytes;
        private bool startingPendingSnapshot;
        private bool needsAuthoritativeFull;
        private uint needsAuthoritativeFullAfterSequence;
        // A member asks the host for a full snapshot at most this often while its flag is set.
        private const float AuthoritativeRequestIntervalSeconds = 3f;
        private float nextAuthoritativeRequestAt;

        /// <summary>
        /// Local divergence flag. Snapshots queued behind a budgeted apply were
        /// dropped at the queue bound and no newer full snapshot has finished
        /// since, so world objects here may be older than the host's. The lane is
        /// host-to-client and has no request path: this reports the gap, it does
        /// not ask for or certify a repair. A full snapshot clears the flag only
        /// when it belongs to the current origin membership, so work from before
        /// a peer release cannot repair a later incarnation's gap.
        /// </summary>
        public bool NeedsAuthoritativeFullSnapshot => needsAuthoritativeFull;

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
            SyncBehaviour.PeerSequencesForgotten -= OnPeerSequencesForgotten;
            SyncBehaviour.PeerSequencesForgotten += OnPeerSequencesForgotten;
            CoopMod.Logger.LogInfo("[WGOStateSync] Initialized");
        }

        private void OnDestroy()
        {
            SyncBehaviour.PeerSequencesForgotten -= OnPeerSequencesForgotten;
        }

        // This component is not a SyncBehaviour, so the peer release reaches its
        // per-origin fence through the shared release notification. A released
        // origin restarts its counter at zero; keeping its old mark would drop
        // every snapshot of its next membership in the same session tuple.
        // Transfer receipts and the outgoing counter belong to the session, not
        // to the departed origin, and are left alone.
        private void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || !ReferenceEquals(_instance, this)) return;
            sequencerByOrigin.Remove(peerSteamId);
            originLifetimes.Remove(peerSteamId);
            // The host's counter restarts with its origin, so its removal stamps are a different domain.
            if (retainedSequenceSession != null && peerSteamId == retainedSequenceSession.HostSteamId)
                removalStamps.Clear();
            peerRetryQueue.Release(peerSteamId);
            reconcileRequested = true;
            ForgetPendingReceivesFrom(peerSteamId);
            ForgetPendingSnapshotsFrom(peerSteamId);
        }

        private void OnEnable()
        {
            object cycle = new object();
            SteamP2PManager previousTransport = receiverSubscriptionTransport;
            Action<CSteamID, byte[]> previousHandler = receiverSubscriptionHandler;
            receiverSubscriptionCycle = cycle;
            receiverSubscriptionTransport = null;
            receiverSubscriptionHandler = null;
            if (!ReferenceEquals(previousTransport, null) && previousHandler != null)
                previousTransport.OnWGOStateSyncReceived -= previousHandler;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport != null)
            {
                Action<CSteamID, byte[]> handler = (sender, payload) =>
                    OnWGOStateSyncReceivedFromSubscription(sender, payload, transport, cycle);
                transport.OnWGOStateSyncReceived += handler;
                if (ReferenceEquals(receiverSubscriptionCycle, cycle) && isActiveAndEnabled &&
                    ReferenceEquals(SteamP2PManager.Instance, transport))
                {
                    receiverSubscriptionTransport = transport;
                    receiverSubscriptionHandler = handler;
                }
                else
                {
                    transport.OnWGOStateSyncReceived -= handler;
                }
            }
        }

        private void OnDisable()
        {
            SteamP2PManager previousTransport = receiverSubscriptionTransport;
            Action<CSteamID, byte[]> previousHandler = receiverSubscriptionHandler;
            receiverSubscriptionCycle = null;
            receiverSubscriptionTransport = null;
            receiverSubscriptionHandler = null;
            try
            {
                if (!ReferenceEquals(previousTransport, null) && previousHandler != null)
                    previousTransport.OnWGOStateSyncReceived -= previousHandler;
            }
            finally
            {
                if (receiverSubscriptionHandler == null)
                {
                    receiverSubscriptionCycle = null;
                    receiverSubscriptionTransport = null;
                }
            }
        }

        public void EnableSync()
        {
            syncLifecycleCycle = new object();
            bool preserveCampaignRemovals = preserveCampaignRemovalsOnNextEnable;
            preserveCampaignRemovalsOnNextEnable = false;
            if (!SessionAuthorityConfig.EnableLiveWgoStateSync)
            {
                isSyncEnabled = false;
                hasAuthoritativeBaseline = false;
                pendingReceives.Clear();
                pendingTransferTracker.Clear();
                ClearPendingSnapshots();
                authoritativeFingerprints.Clear();
                ClearRecentDestroys(preserveCampaignRemovals);
                retainedWorldContext = null;
                activeCapture = null;
                activeApply = null;
                CoopMod.Logger.LogInfo("[WGOStateSync] Live full-world WGO sync disabled by the session's host-authoritative performance setting");
                return;
            }

            isSyncEnabled = true;
            hasAuthoritativeBaseline = false;
            isApplyingRemote = false;
            lastSendTime = Time.realtimeSinceStartup - SyncIntervalSeconds + InitialSnapshotDelaySeconds;
            suppressSendUntil = 0f;
            initialSnapshotAllowedTime = Time.realtimeSinceStartup + InitialSnapshotDelaySeconds;
            lastReconcileAt = Time.realtimeSinceStartup;
            reconcileRequested = false;
            lastSentCompleteFingerprint = 0UL;
            hasLastSentCompleteFingerprint = false;
            activeCapture = null;
            activeApply = null;
            authoritativeFingerprints.Clear();
            pendingReceives.Clear();
            pendingTransferTracker.Clear();
            ClearPendingSnapshots();
            ClearRecentDestroys(preserveCampaignRemovals);
            // The first world after enabling is not a replacement: a destroy
            // recorded before its first snapshot is kept.
            retainedWorldContext = null;

            CoopMod.Logger.LogInfo($"[WGOStateSync] Sync enabled; first budgeted full snapshot delayed {InitialSnapshotDelaySeconds:F0}s");
        }

        public void DisableSync()
        {
            isSyncEnabled = false;
            syncLifecycleCycle = new object();
            isApplyingRemote = false;
            activeCapture = null;
            activeApply = null;
            pendingReceives.Clear();
            pendingTransferTracker.Clear();
            ClearPendingSnapshots();
            authoritativeFingerprints.Clear();
            ClearRecentDestroys();
            retainedWorldContext = null;
            CoopMod.Logger.LogInfo("[WGOStateSync] Sync disabled");
        }

        /// <summary>
        /// Records that the object with this unique id was destroyed here,
        /// locally or by a remote destroy. Called from WorldGameObject.DestroyMe.
        /// Reconcile the bounded record against passive world identity first;
        /// do not query Steam ownership from this destruction callback.
        /// </summary>
        internal void NoteDestroyed(long uniqueId)
        {
            ReconcileRecentDestroyWorldIdentity();
            if (uniqueId <= 0L) return;
            if (!recentlyDestroyed.ContainsKey(uniqueId))
            {
                while (recentDestroyOrder.Count >= MaxRecentDestroys)
                    recentlyDestroyed.Remove(recentDestroyOrder.Dequeue());
                recentDestroyOrder.Enqueue(uniqueId);
            }
            recentlyDestroyed[uniqueId] = Time.realtimeSinceStartup;
            RecordRemoval(uniqueId);
        }

        // A local destroy waiting in the destroy spill keeps its guard for the whole wait. The
        // guard otherwise lapses sixty seconds after its last note, and a wait can be longer. The
        // hold ends when the notice is sent, and the send's note starts the sixty seconds.
        internal void HoldDestroyGuard(long uniqueId)
        {
            if (uniqueId > 0L) destroyGuardHolds.Add(uniqueId);
        }

        internal void ReleaseDestroyGuard(long uniqueId) => destroyGuardHolds.Remove(uniqueId);

        internal void ClearDestroyGuardHolds() => destroyGuardHolds.Clear();

        // Called when a local destroy is lost because the burst queue and its spill are both full.
        // The lost uid is already in the deletion history (NoteDestroyed). A member latches the
        // divergence flag at the newest sequence it has applied, so the existing request path asks
        // the host for a full snapshot newer than that, and the flag clears when one applies. The
        // host has no one to ask, so it answers with its own forced full capture. Returns true only
        // while a member's request is pending.
        internal bool RequestResyncAfterDestroyOverflow()
        {
            if (TryCaptureContext(ActorOperationSessionRole.Client, CSteamID.Nil, out var context))
            {
                uint afterSequence = 0U;
                if (sequencerByOrigin.TryGetValue(context.Session.HostSteamId, out var sequencer) &&
                    sequencer.HasAppliedRevision)
                    afterSequence = (uint)Math.Min(sequencer.AppliedRevision, uint.MaxValue);
                if (!needsAuthoritativeFull || afterSequence > needsAuthoritativeFullAfterSequence)
                    needsAuthoritativeFullAfterSequence = afterSequence;
                needsAuthoritativeFull = true;
                return true;
            }

            SendLocalSnapshot(force: true);
            return false;
        }

        // Campaign records (slice d-save1a). The host's removal ledger is copied into the checkpoint, and a
        // loaded set is restored into an empty ledger. Binding the world/session may reset session-scoped state
        // before a malformed or refused restore is noticed.
        internal List<KeyValuePair<string, ulong>> CopyDurableRemovals()
        {
            var copy = new List<KeyValuePair<string, ulong>>();
            removalLedger.CopyRetained(copy);
            return copy;
        }

        // Establish the exact host lifecycle/session owner before a records restore, but leave live replication
        // disabled. In a solo host's first running-join callback EnableSync has not run yet, so the ordinary
        // lifecycle token would otherwise be absent and OnSyncEnabled would later reset any early restore.
        internal bool TryPrepareCampaignRecordsRestore()
        {
            if (!isActiveAndEnabled) return false;
            if (syncLifecycleCycle == null) syncLifecycleCycle = new object();
            if (!TryCaptureCampaignRecordsContext(out WgoSnapshotContext context) ||
                context == null || !context.IsCurrent()) return false;
            preserveCampaignRemovalsOnNextEnable = true;
            return true;
        }

        // Binds the authenticated host session to the loaded world before campaign records derive their removal
        // revision. This is also called during the typed world-entry barrier, before gameplay resumes.
        internal bool TryBindHostWorldForCampaignRecords(out ulong nextRemovalRevision)
        {
            nextRemovalRevision = 0UL;
            if (MainGame.game_started && HasPeersInLiveWorld()) return false;
            if (!TryCaptureCampaignRecordsContext(out WgoSnapshotContext context) ||
                context == null || !context.IsCurrent() || nextSequence == uint.MaxValue)
                return false;
            nextRemovalRevision = (ulong)nextSequence + 1UL;
            return nextRemovalRevision <= uint.MaxValue;
        }

        // Restores saved removals into the empty ledger at one revision: the next sequence this bound session will
        // publish. A single revision keeps an old, mature ledger from permanently sitting ahead of its live cursor.
        // Every restored object was loaded by this save and has the base incarnation. Host only.
        internal bool TryRestoreDurableRemovals(IReadOnlyList<KeyValuePair<string, ulong>> ascendingRevision,
            bool truncated, ulong truncatedBefore)
        {
            if (ascendingRevision == null || ascendingRevision.Count > MaxRemovalLedgerEntries ||
                !IsHostIncarnationAuthority() || MainGame.game_started && HasPeersInLiveWorld() ||
                !truncated && truncatedBefore != 0UL || truncatedBefore > uint.MaxValue) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            bool first = true;
            ulong previous = 0UL;
            for (int i = 0; i < ascendingRevision.Count; i++)
            {
                KeyValuePair<string, ulong> row = ascendingRevision[i];
                if (!TryParseRemovalKey(row.Key, out _) || row.Value > uint.MaxValue ||
                    !seen.Add(row.Key) || !first && row.Value < previous)
                    return false;
                previous = row.Value;
                first = false;
            }

            // A new session resets its sequence and removal ledger in EnsureSequenceSession. Bind first, then choose
            // the same next revision for every saved row. The original values retain only the saved eviction order.
            if (!TryCaptureCampaignRecordsContext(out WgoSnapshotContext context) ||
                context == null || !context.IsCurrent() || nextSequence == uint.MaxValue)
                return false;
            ulong revision = (ulong)nextSequence + 1UL;
            if (revision > uint.MaxValue) return false;
            var restored = new List<KeyValuePair<string, ulong>>(ascendingRevision.Count);
            for (int i = 0; i < ascendingRevision.Count; i++)
                restored.Add(new KeyValuePair<string, ulong>(ascendingRevision[i].Key, revision));

            if (!removalLedger.TryRestore(restored, truncated, truncated ? revision : 0UL)) return false;
            for (int i = 0; i < ascendingRevision.Count; i++)
                NoteRemovedIncarnation(ascendingRevision[i].Key, BaseIncarnation, false);
            return true;
        }

        private static bool HasAdmittedRemotePeers()
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            return transport != null && transport.CopyCompletedLobbyPeerAdmissions().Length > 0;
        }

        private static bool HasPeersInLiveWorld()
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            return transport != null && session?.Role == ActorOperationSessionRole.Host &&
                transport.HasPeersEnteredCurrentWorld(session);
        }

        internal bool DurableRemovalsTruncated => removalLedger.HasTruncated;

        internal ulong DurableRemovalsTruncatedBefore => removalLedger.TruncatedBeforeRevision;

        // The revision the next removal or saved removal of this bound session takes.
        internal ulong RemovalRevisionBase => (ulong)nextSequence + 1UL;

        // The revision is the sequence of the next snapshot to be sent. That snapshot, or the first
        // one after it, carries the removal.
        private void RecordRemoval(long uniqueId)
        {
            if (nextSequence == uint.MaxValue) return;
            string key = "u:" + uniqueId.ToString(CultureInfo.InvariantCulture);
            ulong revision = (ulong)nextSequence + 1UL;
            uint removed = 0U;
            // Keep the ended generation separate from current/applied entries
            // on every peer. The host additionally carries this value with
            // its durable removal publication.
            if (!incarnationByUid.TryGetValue(uniqueId, out removed) &&
                !removedIncarnations.TryGetValue(key, out removed))
                removed = BaseIncarnation;
            if (removed == 0U) return;
            incarnationByUid.Remove(uniqueId);
            // The ledger keeps one record per key, at its newest revision, and moves a key written at a newer revision to
            // its newest end. Read what it held before it is written, so the incarnation table follows the same rule.
            bool held = removalLedger.TryGetRevision(key, out ulong heldRevision);
            removalLedger.Record(key, revision);
            NoteRemovedIncarnation(key, removed, held && revision > heldRevision);
        }

        // Keeps the incarnation of a retained removal in step with the ledger's record of the same key: a key the
        // ledger moved to its newest end moves here too, a new key evicts the oldest one when the table is full, as the
        // ledger does, and a key already held keeps its place and takes the newest incarnation.
        private void NoteRemovedIncarnation(string key, uint incarnation, bool ledgerMovedKey)
        {
            if (removedIncarnationNodes.TryGetValue(key, out LinkedListNode<string> node))
            {
                if (ledgerMovedKey)
                {
                    removedIncarnationOrder.Remove(node);
                    removedIncarnationOrder.AddLast(node);
                }
                removedIncarnations[key] = incarnation;
                return;
            }

            if (removedIncarnationNodes.Count >= MaxRemovalLedgerEntries)
            {
                LinkedListNode<string> oldest = removedIncarnationOrder.First;
                removedIncarnationOrder.RemoveFirst();
                removedIncarnationNodes.Remove(oldest.Value);
                removedIncarnations.Remove(oldest.Value);
            }
            removedIncarnationNodes[key] = removedIncarnationOrder.AddLast(key);
            removedIncarnations[key] = incarnation;
        }

        private static bool IsHostIncarnationAuthority() =>
            OnlineCoopManager.Instance != null && OnlineCoopManager.Instance.IsHost;

        // The incarnation of an object as this machine knows it: the one it holds, else the base. Zero is
        // returned only for a non-positive id, which no object has.
        internal uint IncarnationFor(long uniqueId)
        {
            if (uniqueId <= 0L) return 0U;
            return incarnationByUid.TryGetValue(uniqueId, out uint held) ? held : BaseIncarnation;
        }

        // A creation: the object gets an incarnation no earlier one of this session carries. Host only.
        internal uint CreateIncarnation(long uniqueId)
        {
            if (uniqueId <= 0L || lastIncarnation == uint.MaxValue) return 0U;
            lastIncarnation++;
            incarnationByUid[uniqueId] = lastIncarnation;
            return lastIncarnation;
        }

        // Decision 95: the shared-world test a removal is checked against, the same rule the sync lanes use.
        internal static bool IsAdmittedWorldObject(WorldGameObject wgo) =>
            wgo != null && ShouldSyncWgo(wgo, MainGame.me?.world_root);

        // The incarnation a machine holds for an object: the one it learned, else the base. False only for a
        // non-positive id.
        internal bool TryGetIncarnation(long uniqueId, out uint incarnation)
        {
            incarnation = 0U;
            if (uniqueId <= 0L) return false;
            if (incarnationByUid.TryGetValue(uniqueId, out incarnation)) return incarnation != 0U;
            string key = "u:" + uniqueId.ToString(CultureInfo.InvariantCulture);
            if (removedIncarnations.TryGetValue(key, out incarnation)) return incarnation != 0U;
            incarnation = BaseIncarnation;
            return true;
        }

        // Baseline identity must tell an applied live generation from a
        // retained removal. TryGetIncarnation intentionally merges these for
        // stale-frame checks; callers that bind native save identities need
        // the distinction so a tombstone cannot certify a live replacement.
        internal NativeWgoIncarnationEvidence ReadNativeIdentityIncarnationEvidence(long uniqueId)
        {
            if (uniqueId <= 0L) return default;
            string key = "u:" + uniqueId.ToString(CultureInfo.InvariantCulture);
            bool hasLive = incarnationByUid.TryGetValue(uniqueId, out uint live) && live != 0U;
            bool hasRemoved = removedIncarnations.TryGetValue(key, out uint removed) && removed != 0U;
            return new NativeWgoIncarnationEvidence
            {
                HasLiveIncarnation = hasLive,
                LiveIncarnation = hasLive ? live : 0U,
                HasRemovedIncarnation = hasRemoved,
                RemovedIncarnation = hasRemoved ? removed : 0U,
                // Only a generation installed here names its replica. One merely held reports none.
                InstalledReplica = hasLive ? hostCreatedReplicas.InstalledFor(uniqueId, live) : null
            };
        }

        // A received host removal is retained as negative identity evidence,
        // not written back into the current-generation table.
        private void NoteRemoteRemovedIncarnation(long uniqueId, uint incarnation)
        {
            if (uniqueId <= 0L || incarnation == 0U) return;
            if (incarnationByUid.TryGetValue(uniqueId, out uint held) && held > incarnation) return;
            incarnationByUid.Remove(uniqueId);
            string key = "u:" + uniqueId.ToString(CultureInfo.InvariantCulture);
            NoteRemovedIncarnation(key, incarnation, false);
        }

        // A receiver's record of the newest incarnation it applied for an object. A lower one is stale.
        // A generation above the base is also bound to the exact object the registry holds under the id
        // at that moment. An install names it right after it registered the object. A destroy names the
        // object it removes at once: that binding is harmless, because no live object can resolve to a
        // destroyed one, and any newer note replaces the binding.
        internal void NoteIncarnation(long uniqueId, uint incarnation)
        {
            if (uniqueId <= 0L || incarnation == 0U) return;
            if (incarnationByUid.TryGetValue(uniqueId, out uint held) && held > incarnation) return;
            incarnationByUid[uniqueId] = incarnation;
            if (WGORegistry.Instance != null &&
                WGORegistry.Instance.TryGetRegistered(uniqueId, out WorldGameObject installed))
                hostCreatedReplicas.Note(uniqueId, incarnation, installed);
        }

        private bool WasDestroyedSince(long uniqueId, float since) =>
            uniqueId > 0L && recentlyDestroyed.TryGetValue(uniqueId, out float at) && at >= since;

        private bool WasRecentlyDestroyed(long uniqueId) =>
            destroyGuardHolds.Contains(uniqueId) ||
            WasDestroyedSince(uniqueId, Time.realtimeSinceStartup - RecentDestroyWindowSeconds);

        private void ClearRecentDestroys(bool preserveCampaignRemovals = false)
        {
            recentlyDestroyed.Clear();
            recentDestroyOrder.Clear();
            recentDestroyWorldIdentity = null;
            destroyGuardHolds.Clear();
            removalStamps.Clear();
            peerRetryQueue.Clear();
            retainedPublication.Invalidate();
            if (!preserveCampaignRemovals)
            {
                removalLedger.Clear();
                ClearIncarnations();
            }
        }

        // Incarnations belong to one world. The counter restarts only with the session.
        private void ClearIncarnations()
        {
            incarnationByUid.Clear();
            removedIncarnations.Clear();
            removedIncarnationOrder.Clear();
            removedIncarnationNodes.Clear();
            hostCreatedReplicas.Clear();
            unnamedIncarnationWarned = false;
        }

        private void ReconcileRecentDestroyWorldIdentity()
        {
            RecentDestroyWorldIdentity current = CaptureRecentDestroyWorldIdentity();
            if (current == null) return;

            RecentDestroyWorldIdentity previous = recentDestroyWorldIdentity;
            if (previous == null && retainedWorldContext != null)
                previous = RecentDestroyWorldIdentity.FromContext(retainedWorldContext);
            if (current.SessionBoundaryObserved || previous != null && !previous.Matches(current))
                ClearRecentDestroys();
            recentDestroyWorldIdentity = current;
        }

        private RecentDestroyWorldIdentity CaptureRecentDestroyWorldIdentity()
        {
            var game = MainGame.me;
            var save = game?.save;
            object map = save?.map;
            object logics = save?.game_logics;
            Transform worldRoot = game?.world_root;
            var worldMapObjects = WorldMap.objs;
            if (game == null || save == null || map == null || logics == null || worldRoot == null ||
                worldMapObjects == null)
                return null;

            var transport = SteamP2PManager.Instance;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            RecentDestroyWorldIdentity previous = recentDestroyWorldIdentity;
            ulong worldGenerationId = transport == null
                ? 0UL
                : transport.ActiveWorldGenerationId;
            if (worldGenerationId == 0UL && previous != null)
                worldGenerationId = previous.WorldGenerationId;
            if (worldGenerationId == 0UL && retainedWorldContext != null)
                worldGenerationId = retainedWorldContext.WorldGenerationId;
            ActorOperationSessionBinding session = previous != null
                ? previous.Session
                : retainedWorldContext?.Session;
            SteamP2PManager sessionTransport = previous != null
                ? previous.Transport
                : retainedWorldContext?.Transport;
            bool sessionBoundaryObserved = session != null &&
                (sessionTransport == null || !ReferenceEquals(sessionTransport, transport) ||
                 !sessionTransport.IsStateReceiverSessionBound(session));
            if (sessionBoundaryObserved) session = null;

            ActorOperationSessionRole? role = online != null
                ? online.IsHost ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client
                : previous?.Role ?? (retainedWorldContext == null
                    ? (ActorOperationSessionRole?)null
                    : retainedWorldContext.Role);
            return new RecentDestroyWorldIdentity
            {
                Sync = this,
                SyncCycle = syncLifecycleCycle,
                SubscriptionCycle = receiverSubscriptionCycle,
                Transport = transport,
                Online = online,
                Lobby = lobby,
                Session = session,
                Role = role,
                WorldGenerationId = worldGenerationId,
                Game = game,
                Save = save,
                Map = map,
                Logics = logics,
                WorldRoot = worldRoot,
                WorldMapObjects = worldMapObjects,
                Registry = WGORegistry.Instance,
                SessionBoundaryObserved = sessionBoundaryObserved
            };
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!isSyncEnabled || activeRemoteApplyToken != null)
                    return;
    
                if (TryCaptureContext(ActorOperationSessionRole.Client, CSteamID.Nil, out var receiveContext))
                    ExpireStaleTransfers(receiveContext);
    
                // Fallback for an apply that ended outside ProcessActiveApply's own
                // release. A context change between two frames is caught by that
                // method's check ahead of its try/finally, which discards the apply
                // and returns without handing over, so the waiting snapshot starts
                // here on the next Update, or on the next arrival.
                if (activeApply == null && pendingSnapshots.Count > 0)
                    StartNextPendingSnapshot();
    
                if (receiveContext != null)
                    RequestAuthoritativeFullSnapshot(receiveContext);
    
                if (activeApply != null)
                {
                    ProcessActiveApply();
                    return;
                }
    
                if (isApplyingRemote)
                    return;
    
                if (SyncBehaviour.GlobalRemoteApplyActive)
                    return;
    
                if (activeRemoteApplyToken != null)
                    return;
    
                if (activeCapture != null)
                {
                    ProcessActiveCapture();
                    return;
                }
    
                if (!TryCaptureContext(ActorOperationSessionRole.Host, CSteamID.Nil, out var captureContext))
                    return;
    
                float now = Time.realtimeSinceStartup;
                if (!hasAuthoritativeBaseline && now < initialSnapshotAllowedTime)
                    return;
    
                if (now - lastSendTime < SyncIntervalSeconds || now < suppressSendUntil)
                    return;
    
                if (TryResendRetainedPublication(captureContext))
                    return;
    
                if (WgoPeerRetryPolicy.IsBaselineCadenceDue(HasAdmittedRemotePeers(captureContext), now,
                        lastReconcileAt, reconcileRequested))
                {
                    lastReconcileAt = now;
                    reconcileRequested = false;
                    StartLocalCapture(captureContext, fullSnapshot: true, force: true);
                    return;
                }
    
                StartLocalCapture(captureContext, fullSnapshot: !hasAuthoritativeBaseline, force: false);
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.WGOStateSync", __hotSection); }
        }

        // A member whose flag is set asks the host for a full snapshot, at most once per interval.
        // It does not ask while a full snapshot newer than the one it waits past is queued or being
        // applied: that snapshot is already on its way. The flag clears when a full snapshot applies.
        private void RequestAuthoritativeFullSnapshot(WgoSnapshotContext context)
        {
            if (!needsAuthoritativeFull || context == null || context.Role != ActorOperationSessionRole.Client)
                return;
            if (IsNewerFullInFlight(needsAuthoritativeFullAfterSequence)) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextAuthoritativeRequestAt) return;
            nextAuthoritativeRequestAt = now + AuthoritativeRequestIntervalSeconds;
            uint afterSequence = needsAuthoritativeFullAfterSequence == 0U ? 1U : needsAuthoritativeFullAfterSequence;
            OnlineCoopManager.Instance?.TrySendWorldObjectResync(context.WorldGenerationId, afterSequence);
        }

        private bool IsNewerFullInFlight(uint afterSequence)
        {
            if (activeApply != null && activeApply.Snapshot != null && activeApply.Snapshot.IsFull &&
                activeApply.Snapshot.Sequence > afterSequence)
                return true;
            for (int index = 0; index < pendingSnapshots.Count; index++)
            {
                WgoStateSnapshot queued = pendingSnapshots[index].Snapshot;
                if (queued != null && queued.IsFull && queued.Sequence > afterSequence) return true;
            }
            return false;
        }

        // The host's world generation for a resync answer, read from the current host context.
        internal bool TryGetWorldObjectResyncGeneration(out ulong worldGenerationId)
        {
            worldGenerationId = 0UL;
            if (!TryCaptureContext(ActorOperationSessionRole.Host, CSteamID.Nil, out var context)) return false;
            worldGenerationId = context.WorldGenerationId;
            return worldGenerationId != 0UL;
        }

        // Answers a member's resync request with a broadcast full snapshot, which moves the broadcast
        // baseline for every member. It is refused when the request names a sequence this host has not
        // reserved, when a newer full snapshot was already sent or is being built (it is on its way),
        // or when such a capture is in progress. An active delta capture is replaced by the merge rule.
        internal bool AnswerWorldObjectResync(ulong member, ulong afterSequence)
        {
            if (member == 0UL || afterSequence == 0UL || afterSequence > uint.MaxValue ||
                !isSyncEnabled || activeRemoteApplyToken != null)
                return false;
            if (afterSequence > nextSequence || lastFullBroadcastSequence > afterSequence) return false;
            if (activeCapture != null && activeCapture.FullSnapshot) return false;
            if (!TryCaptureContext(ActorOperationSessionRole.Host, CSteamID.Nil, out var context) ||
                !context.Authorize())
                return false;
            StartLocalCapture(context, fullSnapshot: true, force: true);
            return activeCapture != null && activeCapture.FullSnapshot;
        }

        public void SendLocalSnapshot(bool force)
        {
            if (activeRemoteApplyToken != null) return;
            if (!TryCaptureContext(ActorOperationSessionRole.Host, CSteamID.Nil, out var context))
                return;

            bool fullSnapshot = force || !hasAuthoritativeBaseline;

            if (fullSnapshot && !hasAuthoritativeBaseline && Time.realtimeSinceStartup < initialSnapshotAllowedTime)
                return;

            StartLocalCapture(context, fullSnapshot, force);
        }

        private void StartLocalCapture(WgoSnapshotContext context, bool fullSnapshot, bool force)
        {
            if (activeRemoteApplyToken != null || context == null || !context.Authorize()) return;
            if (activeCapture != null)
            {
                if (!activeCapture.Context.Matches(context) || !activeCapture.Context.IsCurrent())
                    activeCapture = null;
            }
            if (activeCapture != null)
            {
                if (fullSnapshot && !activeCapture.FullSnapshot)
                {
                    activeCapture = null;
                }
                else
                {
                    activeCapture.Force |= force;
                    return;
                }
            }

            object admissionCycle = new object();
            captureAdmissionCycle = admissionCycle;

            List<WorldGameObject> sourceWorldObjects = context.Registry != null
                ? context.Registry.SnapshotAll()
                : context.Game.GetListOfWorldObjects();
            long registryRevision = context.Registry?.Revision ?? 0L;
            if (!ReferenceEquals(captureAdmissionCycle, admissionCycle) || activeCapture != null ||
                !context.IsCurrent() || sourceWorldObjects == null ||
                (context.Registry != null && !context.Registry.IsCurrentRevision(registryRevision)))
                return;
            var copiedWorldObjects = new List<WorldGameObject>(sourceWorldObjects);
            if (!context.Authorize() ||
                !ReferenceEquals(captureAdmissionCycle, admissionCycle) || activeCapture != null ||
                (context.Registry != null && !context.Registry.IsCurrentRevision(registryRevision)))
                return;
            var capture = new CaptureState
            {
                Context = context,
                FullSnapshot = fullSnapshot,
                Force = force,
                Broadcast = true,
                WorldObjects = copiedWorldObjects,
                RegistryRevision = registryRevision,
                Started = DateTime.UtcNow
            };
            activeCapture = capture;

            CoopMod.Logger.LogDebug($"[WGOStateSync] Started budgeted {(fullSnapshot ? "full" : "delta")} capture over {capture.WorldObjects.Count} WGOs");
        }

        private void ProcessActiveCapture()
        {
            CaptureState capture = activeCapture;
            if (capture == null || !IsAuthorizedCapture(capture))
            {
                DiscardCapture(capture);
                return;
            }
            if (capture.Processing) return;
            capture.Processing = true;
            try
            {
                ProcessActiveCaptureCore(capture);
            }
            finally
            {
                capture.Processing = false;
            }
        }

        private void ProcessActiveCaptureCore(CaptureState capture)
        {
            if (capture == null || !IsCurrentCapture(capture))
            {
                DiscardCapture(capture);
                return;
            }

            long startTicks = Stopwatch.GetTimestamp();
            int processed = 0;

            while (capture.Index < capture.WorldObjects.Count)
            {
                if (!IsAuthorizedCapture(capture))
                {
                    DiscardCapture(capture);
                    return;
                }
                WorldGameObject wgo = capture.WorldObjects[capture.Index++];
                processed++;

                if (TryCaptureEntry(capture, wgo, out WgoStateEntry entry))
                {
                    if (!IsCurrentCapture(capture))
                    {
                        DiscardCapture(capture);
                        return;
                    }
                    capture.Entries.Add(entry);
                    capture.CurrentFingerprints[entry.Key] = entry.Fingerprint;
                }

                if (capture.Aborted || !IsCurrentCapture(capture))
                {
                    DiscardCapture(capture);
                    return;
                }

                if (processed >= CaptureObjectsPerFrame ||
                    ElapsedMilliseconds(startTicks) >= CaptureBudgetMilliseconds)
                {
                    return;
                }
            }

            if (!ReferenceEquals(activeCapture, capture)) return;
            CompleteLocalCapture(capture);
        }

        private void CompleteLocalCapture(CaptureState capture)
        {
            if (!IsAuthorizedCapture(capture)) return;

            // A refused peer is owed the keys of the publications it did not get. They ride with this publication.
            // A removal among them, or a peer that overflowed, makes this publication full.
            peerRetryQueue.PruneTo(AdmittedRemotePeerIds(capture.Context));
            var owed = new HashSet<string>(StringComparer.Ordinal);
            peerRetryQueue.CopyKeys(owed);
            if (peerRetryQueue.FullRequired || ContainsRemovalKey(owed)) capture.FullSnapshot = true;

            List<WgoRemovedKey> removed = ListRemovalsSince(capture);
            if (removed == null)
            {
                ReleaseCapture(capture);
                return;
            }
            WgoStateSnapshot snapshot = BuildSnapshotFromEntries(capture, removed, owed);

            if (!snapshot.HasChanges)
            {
                lastSendTime = Time.realtimeSinceStartup;
                hasLastSentCompleteFingerprint = true;
                lastSentCompleteFingerprint = snapshot.CompleteFingerprint;
                // Nothing is left to send, so each owed key names state that no longer exists.
                peerRetryQueue.Clear();
                ReleaseCapture(capture);
                return;
            }

            if (!capture.Force &&
                hasLastSentCompleteFingerprint &&
                snapshot.CompleteFingerprint == lastSentCompleteFingerprint &&
                snapshot.RemovedKeys.Count == 0 &&
                owed.Count == 0)
            {
                lastSendTime = Time.realtimeSinceStartup;
                ReleaseCapture(capture);
                return;
            }

            if (nextSequence == uint.MaxValue)
            {
                if (IsCurrentCapture(capture))
                    CoopMod.Logger.LogWarning("[WGOStateSync] Snapshot sequence exhausted for this actor session");
                ReleaseCapture(capture);
                return;
            }
            snapshot.Sequence = nextSequence + 1U;
            snapshot.LobbyId = capture.Context.Session.LobbyId;
            snapshot.HostSteamId = capture.Context.Session.HostSteamId;
            snapshot.SessionEpoch = capture.Context.Session.Epoch;

            byte[] snapshotBytes;
            try
            {
                snapshotBytes = SerializeSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                if (capture.Context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to serialize snapshot: {ex.Message}");
                ReleaseCapture(capture);
                return;
            }

            if (!IsAuthorizedCapture(capture)) return;

            if (snapshotBytes.Length > MaxSnapshotBytes)
            {
                CoopMod.Logger.LogWarning($"[WGOStateSync] Snapshot too large ({snapshotBytes.Length} bytes); not sending");
                ReleaseCapture(capture);
                return;
            }

            if (!IsCurrentCapture(capture)) return;
            // Reserve before the first callback-capable transport call. If a
            // chunked send is interrupted, never reuse its sequence identity.
            nextSequence = snapshot.Sequence;
            var delivery = new WgoPublicationDelivery(AdmittedRemotePeerIds(capture.Context));
            bool sent = SendSnapshotBytes(snapshotBytes, capture, delivery);
            RecordPublicationOutcome(snapshot, capture.Context.Session, delivery, sent);
            if (!sent)
            {
                ReleaseCapture(capture);
                return;
            }
            if (!IsCurrentCapture(capture)) return;

            lastSentCompleteFingerprint = snapshot.CompleteFingerprint;
            hasLastSentCompleteFingerprint = true;
            lastSendTime = Time.realtimeSinceStartup;

            ApplySnapshotToAuthoritativeBaseline(snapshot);
            DescribeSentSnapshot(snapshot);
            if (snapshot.IsFull)
            {
                lastFullBroadcastSequence = snapshot.Sequence;
                NameFullSnapshotToCoordinator(snapshot.Sequence, snapshotBytes);
            }

            double elapsedMs = (DateTime.UtcNow - capture.Started).TotalMilliseconds;
            CoopMod.Logger.LogDebug($"[WGOStateSync] Sent {(snapshot.IsFull ? "full" : "delta")} snapshot entries={snapshot.Entries.Count} removed={snapshot.RemovedKeys.Count} bytes={snapshotBytes.Length} capture_ms={elapsedMs:F0}");
            ReleaseCapture(capture);
        }

        // The host broadcast a full snapshot: name its sequence and the SHA-256 of its exact bytes
        // to the baseline coordinator, which records them as the world-object refresh's offer
        // for every joining receiver still waiting on it. The digest is computed only when some
        // receiver is waiting. Contained: it never changes what is sent or when.
        private static void NameFullSnapshotToCoordinator(uint sequence, byte[] snapshotBytes)
        {
            try
            {
                var online = OnlineCoopManager.Instance;
                if (online == null || !online.WantsWorldObjectOffers) return;
                using (SHA256 sha = SHA256.Create())
                    online.NoteWorldObjectFullSnapshotSent(sequence, sha.ComputeHash(snapshotBytes));
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning($"[WGOStateSync] Could not name the sent snapshot to the coordinator: {ex.Message}"); }
                catch (Exception) { /* Naming it cannot cause a retry. */ }
            }
        }

        // The SHA-256 of a received full snapshot's exact bytes, but only for a client that has
        // announced itself and so will report what became of the snapshot. Null otherwise.
        private static byte[] DigestForReceipt(byte[] snapshotBytes)
        {
            try
            {
                var online = OnlineCoopManager.Instance;
                if (online == null || !online.WantsRefreshReceipts) return null;
                using (SHA256 sha = SHA256.Create())
                    return sha.ComputeHash(snapshotBytes);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // A full snapshot this client was sent was applied (every entry installed or skipped as
        // recently destroyed) or was not (overtaken, or dropped by the bounded queue). Only a
        // full snapshot with a digest is reported: deltas are never the host's offer.
        private static void ReportSnapshotResult(WgoStateSnapshot snapshot, byte[] digest, bool applied)
        {
            if (snapshot == null || !snapshot.IsFull || digest == null || snapshot.Sequence == 0U) return;
            try
            {
                OnlineCoopManager.Instance?.NoteWorldObjectSnapshotResult(snapshot.Sequence, digest, applied);
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning($"[WGOStateSync] Could not report the snapshot's result: {ex.Message}"); }
                catch (Exception) { /* Reporting cannot cause a retry. */ }
            }
        }

        private object GetOriginLifetime(ulong originSteamId)
        {
            if (originSteamId == 0UL) return null;
            if (!originLifetimes.TryGetValue(originSteamId, out object lifetime))
            {
                lifetime = new object();
                originLifetimes.Add(originSteamId, lifetime);
            }
            return lifetime;
        }

        private bool IsOriginLifetimeCurrent(ulong originSteamId, object lifetime) =>
            originSteamId != 0UL && lifetime != null &&
            originLifetimes.TryGetValue(originSteamId, out object current) &&
            ReferenceEquals(current, lifetime);

        private void StartApplySnapshot(WgoStateSnapshot snapshot, WgoSnapshotContext context,
            object originLifetime, byte[] digest = null)
        {
            if (snapshot == null || context == null || activeApply != null ||
                !IsOriginLifetimeCurrent(snapshot.OriginSteamId, originLifetime) || !context.Authorize() ||
                !IsOriginLifetimeCurrent(snapshot.OriginSteamId, originLifetime))
                return;
            activeApply = new ApplyState
            {
                Context = context,
                OriginLifetime = originLifetime,
                Snapshot = snapshot,
                Digest = digest,
                Started = DateTime.UtcNow
            };

            ApplyState admitted = activeApply;
            CoopMod.Logger.LogDebug($"[WGOStateSync] Started budgeted apply full={snapshot.IsFull} entries={snapshot.Entries.Count} removed={snapshot.RemovedKeys.Count}");
            if (!ReferenceEquals(activeApply, admitted) || !IsCurrentApply(admitted))
                DiscardApply(admitted);
        }

        private void ProcessActiveApply()
        {
            ApplyState apply = activeApply;
            if (apply == null || !EnsureApplyWireCoverage() || !IsAuthorizedApply(apply))
            {
                DiscardApply(apply);
                return;
            }

            // Unity callbacks can recursively invoke Update. Keep the same apply
            // suspended until this stack exits, and never let its finally clear a
            // replacement apply installed by reentrant disable/enable.
            if (activeRemoteApplyToken != null) return;

            long startTicks = Stopwatch.GetTimestamp();
            int processed = 0;
            isApplyingRemote = true;
            IsProcessingRemote = true;
            activeRemoteApplyToken = apply.Token;

            try
            {
                if (!IsAuthorizedApply(apply)) return;
                if (!apply.SequenceReserved)
                {
                    if (!TryReserveSnapshotSequence(apply.Snapshot))
                    {
                        DiscardApply(apply);
                        return;
                    }
                    apply.SequenceReserved = true;
                }

                while (processed < ApplyObjectsPerFrame &&
                       ElapsedMilliseconds(startTicks) < ApplyBudgetMilliseconds)
                {
                    if (!IsAuthorizedApply(apply))
                    {
                        DiscardApply(apply);
                        return;
                    }
                    if (apply.EntryIndex < apply.Snapshot.Entries.Count)
                    {
                        WgoStateEntry entry = apply.Snapshot.Entries[apply.EntryIndex++];
                        apply.RemoteKeys.Add(entry.Key);
                        NoteEntryRevision(entry.Key, apply.Snapshot.Sequence);
                        bool entryApplied;
                        string entryRefusal = null;
                        long entryStarted = Stopwatch.GetTimestamp();
                        try
                        {
                            entryApplied = ApplyEntry(entry, apply);
                        }
                        catch (InvalidDataException refusal)
                        {
                            // The boundary refuses one object's data before
                            // any native write; only that object is skipped.
                            entryApplied = false;
                            entryRefusal = refusal.Message;
                        }
                        NoteEntryApplyTime(apply, entry, entryStarted);
                        if (!entryApplied)
                        {
                            if (!IsCurrentApply(apply))
                            {
                                DiscardApply(apply);
                                return;
                            }
                            // One object that cannot take its state (it moved,
                            // was replaced, or is not synced here) no longer
                            // abandons every object after it; the next full
                            // snapshot offers it again.
                            NoteSkippedApplyEntry(entry, entryRefusal);
                            (apply.SkippedKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.Key);
                            processed++;
                            continue;
                        }
                        if (!IsAuthorizedApply(apply))
                        {
                            DiscardApply(apply);
                            return;
                        }
                        processed++;
                        continue;
                    }

                    if (apply.RemovalIndex < apply.Snapshot.RemovedKeys.Count)
                    {
                        if (!IsCurrentApply(apply)) return;
                        ApplyRemovedKey(apply, apply.Snapshot.RemovedKeys[apply.RemovalIndex++]);
                        if (!IsCurrentApply(apply))
                        {
                            DiscardApply(apply);
                            return;
                        }
                        processed++;
                        continue;
                    }

                    FinishActiveApply(apply);
                    return;
                }
            }
            catch (Exception ex)
            {
                // Do not certify or reforward a snapshot whose native install
                // stopped. Earlier objects are not transactionally rolled back.
                if (ReferenceEquals(activeApply, apply))
                {
                    activeApply = null;
                    MarkLastSentFingerprintUnknown();
                    if (apply.Context.IsCurrent())
                        CoopMod.Logger.LogWarning($"[WGOStateSync] Refused WGO apply: {ex.Message}");
                }
            }
            finally
            {
                if (ReferenceEquals(activeRemoteApplyToken, apply.Token))
                {
                    activeRemoteApplyToken = null;
                    IsProcessingRemote = false;
                    isApplyingRemote = false;
                }

                // A finished, fenced or failed apply releases the receiver for the
                // snapshots that queued behind it. This runs only after the token
                // above is released, so the next start is never part of the ended
                // apply, and never over a replacement a callback installed.
                if (activeApply == null && activeRemoteApplyToken == null)
                    StartNextPendingSnapshot();
            }
        }

        // QB5: only a host-origin snapshot may remove. The receive door already requires it; this
        // is the apply's own check, so a removal from another origin cannot reach the world.
        private static bool IsHostRemovalSource(ApplyState apply) =>
            apply != null && apply.Context != null && apply.Context.Session != null &&
            apply.Snapshot != null && apply.Snapshot.HostSteamId != 0UL &&
            apply.Snapshot.OriginSteamId == apply.Context.Session.HostSteamId &&
            apply.Snapshot.HostSteamId == apply.Context.Session.HostSteamId;

        // Applies one removal from the host's list. It is applied only when its revision is newer
        // than what this receiver holds for the key, so a stale removal cannot undo a later creation
        // and an explicit destroy that already removed the object changes nothing more.
        private void ApplyRemovedKey(ApplyState apply, WgoRemovedKey removal)
        {
            WgoSnapshotContext context = apply.Context;
            if (!IsHostRemovalSource(apply) || removal.Revision == 0U) return;
            if (!SameSession(retainedSequenceSession, context.Session) ||
                retainedSequenceGeneration != context.WorldGenerationId) return;
            bool holdsStamp = removalStamps.TryGetValue(removal.Key, out uint held);
            if (WgoRemovalStampPolicy.IsStaleRevision(holdsStamp, held, removal.Revision)) return;
            removalStamps[removal.Key] = removal.Revision;
            if (!TryParseRemovalKey(removal.Key, out long uniqueId)) return;
            // A removal that names an older incarnation than this machine holds ends an object that was
            // already replaced; the newer object stays.
            bool holdsIncarnation = TryGetIncarnation(uniqueId, out uint heldIncarnation);
            if (WgoRemovalStampPolicy.IsStaleIncarnation(holdsIncarnation, heldIncarnation, removal.Incarnation)) return;
            NoteRemoteRemovedIncarnation(uniqueId, removal.Incarnation);
            WGORegistry registry = WGORegistry.Instance;
            if (registry == null || !registry.TryGet(uniqueId, out WorldGameObject target) || target == null)
                return;
            if (!IsCurrentApply(apply) || target.is_player || target == MainGame.me?.player) return;
            CombatSync.PushRemoteDestroyApplication();
            try
            {
                target.DestroyMe();
            }
            finally
            {
                CombatSync.PopRemoteDestroyApplication();
            }
        }

        private void NoteEntryRevision(string key, uint sequence)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!removalStamps.TryGetValue(key, out uint held) || sequence > held)
                removalStamps[key] = sequence;
        }

        private void FinishActiveApply(ApplyState apply)
        {
            if (!IsCurrentApply(apply) || !apply.SequenceReserved) return;
            activeApply = null;
            ApplySnapshotToAuthoritativeBaseline(apply.Snapshot, apply.SkippedKeys);
            // Only a full snapshot from the still-current origin membership and
            // newer than everything dropped repairs the gap.
            if (needsAuthoritativeFull && apply.Snapshot.IsFull &&
                apply.Snapshot.Sequence > needsAuthoritativeFullAfterSequence)
            {
                needsAuthoritativeFull = false;
                needsAuthoritativeFullAfterSequence = 0U;
            }
            suppressSendUntil = Time.realtimeSinceStartup + EchoSuppressSeconds;
            MarkLastSentFingerprintUnknown();
            ReportSnapshotResult(apply.Snapshot, apply.Digest, applied: true);

            double elapsedMs = (DateTime.UtcNow - apply.Started).TotalMilliseconds;
            CoopMod.Logger.LogDebug($"[WGOStateSync] Finished budgeted apply full={apply.Snapshot.IsFull} entries={apply.Snapshot.Entries.Count} removed={apply.Snapshot.RemovedKeys.Count} apply_ms={elapsedMs:F0}");
            DescribeFinishedApply(apply);
            // Logging can reenter lifecycle/session code; no old-context action
            // follows it. The completed snapshot is already certified above.
        }

        // ---- Diagnostics (profiling on; live 12-04 ping spike). The host names
        // the objects each update re-sends and the first field that changed in
        // each since the last update that carried it; the receiver times each
        // object's install. Every ~15 s about ten walking objects were re-sent
        // and re-installed (the game logged "Deserializing moving object: GoTo").
        private const int SentDiagnosticKeyLimit = 128;
        private const int SentDiagnosticEntryLimit = 12;
        private const int SlowEntryDiagnosticLimit = 8;
        private const double SlowEntryApplyMilliseconds = 2.0;
        private readonly Dictionary<string, string> sentDiagnosticJson =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private void DescribeSentSnapshot(WgoStateSnapshot snapshot)
        {
            try
            {
                if (!GraveyardKeeperCoop.Utils.FrameProfiler.Enabled || snapshot?.Entries == null)
                    return;
                if (snapshot.IsFull)
                {
                    // A full update moves the comparison point of every object
                    // already followed, and names nothing.
                    for (int i = 0; i < snapshot.Entries.Count; i++)
                    {
                        WgoStateEntry full = snapshot.Entries[i];
                        if (full?.Key != null && sentDiagnosticJson.ContainsKey(full.Key))
                            sentDiagnosticJson[full.Key] = full.WgoJson ?? string.Empty;
                    }
                    return;
                }
                if (snapshot.Entries.Count == 0) return;

                var line = new StringBuilder(512);
                line.Append("[WGOStateSync] Update seq=").Append(snapshot.Sequence)
                    .Append(" re-sent ").Append(snapshot.Entries.Count).Append(" object(s):");
                for (int i = 0; i < snapshot.Entries.Count; i++)
                {
                    WgoStateEntry entry = snapshot.Entries[i];
                    if (entry?.Key == null) continue;
                    string json = entry.WgoJson ?? string.Empty;
                    if (i < SentDiagnosticEntryLimit)
                    {
                        line.Append(' ').Append(entry.ObjId).Append("(uid=").Append(entry.UniqueId).Append(") ");
                        line.Append(sentDiagnosticJson.TryGetValue(entry.Key, out string previous)
                            ? DescribeJsonChange(previous, json)
                            : "first");
                        line.Append(';');
                    }
                    if (sentDiagnosticJson.ContainsKey(entry.Key) ||
                        sentDiagnosticJson.Count < SentDiagnosticKeyLimit)
                        sentDiagnosticJson[entry.Key] = json;
                }
                if (snapshot.Entries.Count > SentDiagnosticEntryLimit)
                    line.Append(" ...");
                CoopMod.Logger.LogInfo(line.ToString());
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"[WGOStateSync] Update diagnostics failed: {ex.Message}");
            }
        }

        private static string DescribeJsonChange(string previous, string current)
        {
            int shorter = Math.Min(previous.Length, current.Length);
            int at = 0;
            while (at < shorter && previous[at] == current[at]) at++;
            if (at == shorter && previous.Length == current.Length)
                return "unchanged";
            string field = "?";
            if (current.Length > 0)
            {
                int keyEnd = current.LastIndexOf("\":", Math.Min(at, current.Length - 1), StringComparison.Ordinal);
                if (keyEnd > 0)
                {
                    int keyStart = current.LastIndexOf('"', keyEnd - 1);
                    if (keyStart >= 0)
                        field = current.Substring(keyStart + 1, keyEnd - keyStart - 1);
                }
            }
            return "field '" + field + "' at " + at.ToString(CultureInfo.InvariantCulture) +
                " was '" + Excerpt(previous, at) + "' now '" + Excerpt(current, at) + "'";
        }

        private static string Excerpt(string text, int at)
        {
            int start = Math.Max(0, Math.Min(at, text.Length) - 12);
            int length = Math.Min(48, text.Length - start);
            return length <= 0 ? string.Empty : text.Substring(start, length);
        }

        private static void NoteEntryApplyTime(ApplyState apply, WgoStateEntry entry, long started)
        {
            if (!GraveyardKeeperCoop.Utils.FrameProfiler.Enabled || apply == null || entry == null)
                return;
            double ms = ElapsedMilliseconds(started);
            apply.DiagnosticEntryMs += ms;
            if (ms < SlowEntryApplyMilliseconds) return;
            apply.DiagnosticSlowCount++;
            if ((apply.DiagnosticSlowEntries ??= new List<string>()).Count < SlowEntryDiagnosticLimit)
                apply.DiagnosticSlowEntries.Add(entry.ObjId + "(uid=" +
                    entry.UniqueId.ToString(CultureInfo.InvariantCulture) + ") " +
                    ms.ToString("F1", CultureInfo.InvariantCulture) + "ms");
        }

        private static void DescribeFinishedApply(ApplyState apply)
        {
            try
            {
                if (!GraveyardKeeperCoop.Utils.FrameProfiler.Enabled || apply?.Snapshot?.Entries == null ||
                    apply.Snapshot.Entries.Count == 0)
                    return;
                CoopMod.Logger.LogInfo(
                    $"[WGOStateSync] Installed update seq={apply.Snapshot.Sequence} full={apply.Snapshot.IsFull} " +
                    $"objects={apply.Snapshot.Entries.Count} install_ms={apply.DiagnosticEntryMs:F1} " +
                    $"slow(>={SlowEntryApplyMilliseconds:F0}ms)={apply.DiagnosticSlowCount}" +
                    (apply.DiagnosticSlowEntries == null ? string.Empty
                        : ": " + string.Join(", ", apply.DiagnosticSlowEntries.ToArray())));
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"[WGOStateSync] Install diagnostics failed: {ex.Message}");
            }
        }

        private void OnWGOStateSyncReceived(CSteamID senderID, byte[] payload)
        {
            OnWGOStateSyncReceivedFromSubscription(senderID, payload,
                receiverSubscriptionTransport, receiverSubscriptionCycle);
        }

        private void OnWGOStateSyncReceivedFromSubscription(CSteamID senderID, byte[] payload,
            SteamP2PManager sourceTransport, object sourceSubscriptionCycle)
        {
            object originLifetime = GetOriginLifetime(senderID.m_SteamID);
            if (sourceTransport == null || sourceSubscriptionCycle == null ||
                !ReferenceEquals(sourceTransport, receiverSubscriptionTransport) ||
                !ReferenceEquals(sourceTransport, SteamP2PManager.Instance) ||
                !ReferenceEquals(sourceSubscriptionCycle, receiverSubscriptionCycle) ||
                senderID == CSteamID.Nil ||
                payload == null || payload.Length == 0 ||
                !TryCaptureContext(ActorOperationSessionRole.Client, senderID, out var context))
                return;
            if (!IsOriginLifetimeCurrent(senderID.m_SteamID, originLifetime)) return;

            try
            {
                HandleEnvelope(senderID, payload, context, originLifetime);
            }
            catch (Exception ex)
            {
                if (context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to handle envelope: {ex.Message}");
            }
        }

        private void HandleEnvelope(CSteamID senderID, byte[] payload, WgoSnapshotContext context,
            object originLifetime)
        {
            if (!EnsureEnvelopeHeaderCoverage() || !context.IsCurrent() ||
                !IsOriginLifetimeCurrent(senderID.m_SteamID, originLifetime)) return;
            using (var stream = new MemoryStream(payload, writable: false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                var header = new WgoEnvelopeHeader
                {
                    Version = reader.ReadByte(),
                    LobbyId = reader.ReadUInt64(),
                    HostSteamId = reader.ReadUInt64(),
                    SessionEpoch = reader.ReadUInt64(),
                    Kind = reader.ReadByte()
                };
                if (header.Version != EnvelopeVersion ||
                    header.LobbyId != context.Session.LobbyId ||
                    header.HostSteamId != context.Session.HostSteamId ||
                    header.SessionEpoch != context.Session.Epoch ||
                    !context.IsCurrent())
                    return;
                switch (header.Kind)
                {
                    case EnvelopeSnapshot:
                    {
                        if (!EnsureSnapshotEnvelopeCoverage() || !context.IsCurrent()) return;
                        var body = new WgoSnapshotEnvelopeBody
                        {
                            SnapshotLength = reader.ReadInt32()
                        };
                        if (body.SnapshotLength < 0 || body.SnapshotLength > MaxSnapshotBytes)
                            throw new InvalidDataException($"Invalid byte payload length: {body.SnapshotLength}");
                        body.SnapshotBytes = BoundedBinaryReads.ReadBytes(reader, body.SnapshotLength);
                        if (body.SnapshotBytes.Length != body.SnapshotLength)
                            throw new EndOfStreamException("Unexpected end of byte payload");
                        if (stream.Position != stream.Length || !context.IsCurrent()) return;
                        HandleSnapshotBytes(senderID, body.SnapshotBytes, context, originLifetime);
                        break;
                    }
                    case EnvelopeBegin:
                    {
                        if (!EnsureBeginEnvelopeCoverage() || !context.IsCurrent()) return;
                        var body = new WgoBeginEnvelopeBody
                        {
                            OriginSteamId = reader.ReadUInt64(),
                            TransferId = reader.ReadUInt64(),
                            TotalBytes = reader.ReadInt32(),
                            ChunkSize = reader.ReadInt32(),
                            TotalChunks = reader.ReadInt32()
                        };
                        if (stream.Position != stream.Length || !context.IsCurrent()) return;
                        HandleTransferBegin(senderID, context, body.OriginSteamId, body.TransferId,
                            body.TotalBytes, body.ChunkSize, body.TotalChunks, originLifetime);
                        break;
                    }
                    case EnvelopeChunk:
                    {
                        if (!EnsureChunkEnvelopeCoverage() || !context.IsCurrent()) return;
                        var body = new WgoChunkEnvelopeBody
                        {
                            TransferId = reader.ReadUInt64(),
                            ChunkIndex = reader.ReadInt32(),
                            PayloadLength = reader.ReadInt32()
                        };
                        if (body.PayloadLength < 0 || body.PayloadLength > ChunkPayloadBytes) return;
                        string key = BuildTransferKey(senderID, body.TransferId);
                        if (!pendingReceives.TryGetValue(key, out ReceiveState receive) ||
                            !receive.Context.Matches(context) ||
                            !ReferenceEquals(receive.OriginLifetime, originLifetime) ||
                            !IsOriginLifetimeCurrent(senderID.m_SteamID, originLifetime) ||
                            !WgoTransferShapePolicy.IsValidChunk(receive.TotalBytes,
                                receive.ChunkSize, receive.TotalChunks, body.ChunkIndex, body.PayloadLength))
                            return;
                        body.PayloadBytes = BoundedBinaryReads.ReadBytes(reader, body.PayloadLength);
                        if (body.PayloadBytes.Length != body.PayloadLength || stream.Position != stream.Length ||
                            !context.IsCurrent() || !pendingReceives.TryGetValue(key, out var current) ||
                            !ReferenceEquals(current, receive))
                            return;
                        HandleTransferChunk(senderID, context, body.TransferId, body.ChunkIndex,
                            body.PayloadBytes, receive, originLifetime);
                        break;
                    }
                    case EnvelopeEnd:
                    {
                        if (!EnsureEndEnvelopeCoverage() || !context.IsCurrent()) return;
                        var body = new WgoEndEnvelopeBody { TransferId = reader.ReadUInt64() };
                        if (stream.Position != stream.Length || !context.IsCurrent()) return;
                        HandleTransferEnd(senderID, context, body.TransferId, originLifetime);
                        break;
                    }
                    default:
                        if (stream.Position == stream.Length && context.IsCurrent())
                            CoopMod.Logger.LogWarning($"[WGOStateSync] Unknown envelope kind {header.Kind}");
                        break;
                }
            }
        }

        private void HandleSnapshotBytes(CSteamID senderID, byte[] snapshotBytes, WgoSnapshotContext context,
            object originLifetime)
        {
            if (snapshotBytes == null || snapshotBytes.Length == 0 ||
                snapshotBytes.Length > MaxSnapshotBytes || !context.Authorize() ||
                !IsOriginLifetimeCurrent(senderID.m_SteamID, originLifetime) || activeCapture != null)
                return;

            // The sender is compared with the session's host before any byte is parsed (S13g);
            // the origin check after the parse stays as the second line.
            if (senderID.m_SteamID != context.Session.HostSteamId) return;

            WgoStateSnapshot snapshot;
            try
            {
                snapshot = DeserializeSnapshot(snapshotBytes);
            }
            catch (Exception ex)
            {
                if (context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to parse snapshot: {ex.Message}");
                return;
            }

            if (!context.IsCurrent() || !IsOriginLifetimeCurrent(snapshot.OriginSteamId, originLifetime) ||
                snapshot.LobbyId != context.Session.LobbyId ||
                snapshot.HostSteamId != context.Session.HostSteamId ||
                snapshot.SessionEpoch != context.Session.Epoch ||
                snapshot.OriginSteamId != context.Session.HostSteamId ||
                senderID.m_SteamID != context.Session.HostSteamId)
                return;

            EnsureSequenceSession(context.Session, context.WorldGenerationId);
            byte[] fullDigest = snapshot.IsFull ? DigestForReceipt(snapshotBytes) : null;
            if (IsStaleSnapshotSequence(snapshot))
            {
                // Overtaken before it was applied: a joining client says so for a full snapshot.
                ReportSnapshotResult(snapshot, fullDigest, applied: false);
                return;
            }

            try
            {
                if (!context.IsCurrent() || !IsOriginLifetimeCurrent(snapshot.OriginSteamId, originLifetime) ||
                    activeCapture != null)
                    return;

                // The transfer that carried this snapshot is already recorded
                // complete and the host will not send it again, so a busy receiver
                // keeps it instead of dropping it. Anything already waiting, or
                // being started, goes first: a newer snapshot must not overtake it.
                if (activeApply != null || pendingSnapshots.Count > 0 || startingPendingSnapshot)
                {
                    EnqueuePendingSnapshot(snapshot, context, snapshotBytes.Length, originLifetime, fullDigest);
                    if (activeApply == null)
                        StartNextPendingSnapshot();
                    return;
                }
                StartApplySnapshot(snapshot, context, originLifetime, fullDigest);
            }
            catch (Exception ex)
            {
                if (context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to apply snapshot: {ex.Message}");
            }
        }

        /// <summary>
        /// Keeps one authenticated, non-stale snapshot behind the active apply in
        /// ascending sequence. Enqueueing reserves no receive sequence and does no
        /// native work; both stay in the budgeted apply. A full snapshot replaces
        /// the older entries it covers. At the bound the whole queue is dropped
        /// and the divergence latch is set, because a queue that silently kept
        /// only some snapshots would look complete.
        /// </summary>
        private void EnqueuePendingSnapshot(WgoStateSnapshot snapshot, WgoSnapshotContext context, int byteCost,
            object originLifetime, byte[] digest = null)
        {
            for (int i = 0; i < pendingSnapshots.Count; i++)
            {
                WgoStateSnapshot queued = pendingSnapshots[i].Snapshot;
                if (queued.Sequence == snapshot.Sequence ||
                    (queued.IsFull && queued.Sequence > snapshot.Sequence))
                    return;
            }

            if (snapshot.IsFull)
            {
                for (int i = pendingSnapshots.Count - 1; i >= 0; i--)
                {
                    if (pendingSnapshots[i].Snapshot.Sequence < snapshot.Sequence)
                        RemovePendingSnapshotAt(i);
                }
            }

            if (pendingSnapshots.Count >= MaxQueuedSnapshots ||
                byteCost > MaxQueuedSnapshotBytes - pendingSnapshotBytes)
            {
                uint highestDropped = snapshot.Sequence;
                for (int i = 0; i < pendingSnapshots.Count; i++)
                {
                    if (pendingSnapshots[i].Snapshot.Sequence > highestDropped)
                        highestDropped = pendingSnapshots[i].Snapshot.Sequence;
                }
                int dropped = pendingSnapshots.Count + 1;
                long droppedBytes = (long)pendingSnapshotBytes + byteCost;

                // Full snapshots among those dropped are reported as not applied, so the host
                // can send a fresh one; deltas are not offered and say nothing.
                var droppedFull = new List<QueuedSnapshot>(pendingSnapshots);

                // Release everything and latch before the callback-capable log.
                ClearPendingSnapshots();
                for (int i = 0; i < droppedFull.Count; i++)
                    ReportSnapshotResult(droppedFull[i].Snapshot, droppedFull[i].Digest, applied: false);
                ReportSnapshotResult(snapshot, digest, applied: false);
                if (!needsAuthoritativeFull || highestDropped > needsAuthoritativeFullAfterSequence)
                    needsAuthoritativeFullAfterSequence = highestDropped;
                needsAuthoritativeFull = true;
                if (context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Dropped {dropped} queued WGO snapshots ({droppedBytes} bytes) behind a budgeted apply; limit is {MaxQueuedSnapshots} snapshots / {MaxQueuedSnapshotBytes} bytes. World objects may be stale until a full snapshot newer than sequence {highestDropped} applies");
                return;
            }

            int insertAt = 0;
            while (insertAt < pendingSnapshots.Count &&
                   pendingSnapshots[insertAt].Snapshot.Sequence < snapshot.Sequence)
                insertAt++;
            pendingSnapshots.Insert(insertAt, new QueuedSnapshot
            {
                Snapshot = snapshot,
                Context = context,
                OriginLifetime = originLifetime,
                ByteCost = byteCost,
                Digest = digest
            });
            pendingSnapshotBytes += byteCost;
        }

        /// <summary>
        /// Starts the lowest queued snapshot that still belongs to the current
        /// context and is still ahead of the receive fence; entries the finished
        /// apply overtook, or whose world or session is gone, are released without
        /// native work. The guard keeps a callback raised by the start from
        /// starting a second snapshot or overtaking the one being started.
        /// </summary>
        private void StartNextPendingSnapshot()
        {
            if (startingPendingSnapshot) return;
            startingPendingSnapshot = true;
            try
            {
                while (activeApply == null && pendingSnapshots.Count > 0)
                {
                    QueuedSnapshot next = pendingSnapshots[0];
                    RemovePendingSnapshotAt(0);
                    if (next.Context == null || !next.Context.IsCurrent() ||
                        !IsOriginLifetimeCurrent(next.Snapshot.OriginSteamId, next.OriginLifetime))
                        continue;
                    if (IsStaleSnapshotSequence(next.Snapshot))
                    {
                        // Overtaken while it waited: not applied, and a joining client says so.
                        ReportSnapshotResult(next.Snapshot, next.Digest, applied: false);
                        continue;
                    }
                    try
                    {
                        StartApplySnapshot(next.Snapshot, next.Context, next.OriginLifetime, next.Digest);
                    }
                    catch (Exception ex)
                    {
                        if (next.Context.IsCurrent())
                            CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to start queued snapshot: {ex.Message}");
                    }
                }
            }
            finally
            {
                startingPendingSnapshot = false;
            }
        }

        private void RemovePendingSnapshotAt(int index)
        {
            pendingSnapshotBytes -= pendingSnapshots[index].ByteCost;
            pendingSnapshots.RemoveAt(index);
        }

        private void ClearPendingSnapshots()
        {
            pendingSnapshots.Clear();
            pendingSnapshotBytes = 0;
        }

        // A released origin restarts its counter at zero. Its queued snapshots
        // and incomplete transfers would reserve old membership state; an active
        // apply is fenced by its origin-lifetime reference and cannot clear a
        // latch for the next membership.
        private void ForgetPendingSnapshotsFrom(ulong originSteamId)
        {
            for (int i = pendingSnapshots.Count - 1; i >= 0; i--)
            {
                if (pendingSnapshots[i].Snapshot.OriginSteamId == originSteamId)
                    RemovePendingSnapshotAt(i);
            }
            if (retainedSequenceSession != null && retainedSequenceSession.HostSteamId == originSteamId)
                needsAuthoritativeFullAfterSequence = 0U;
        }

        private void ForgetPendingReceivesFrom(ulong originSteamId)
        {
            if (originSteamId == 0UL || pendingReceives.Count == 0) return;
            var stale = new List<string>();
            foreach (KeyValuePair<string, ReceiveState> pair in pendingReceives)
                if (pair.Value != null && pair.Value.OriginSteamId == originSteamId)
                    stale.Add(pair.Key);
            for (int i = 0; i < stale.Count; i++)
            {
                if (!pendingReceives.TryGetValue(stale[i], out ReceiveState state) || state == null) continue;
                pendingTransferTracker.Complete(originSteamId, state.TransferId);
                pendingReceives.Remove(stale[i]);
            }
        }

        private void HandleTransferBegin(CSteamID senderID, WgoSnapshotContext context,
            ulong originSteamId, ulong transferId, int totalBytes, int chunkSize, int totalChunks,
            object originLifetime)
        {
            if (!context.Authorize() || originSteamId != context.Session.HostSteamId ||
                senderID.m_SteamID != context.Session.HostSteamId || transferId == 0UL ||
                !IsOriginLifetimeCurrent(originSteamId, originLifetime))
                return;

            string key = BuildTransferKey(senderID, transferId);
            if (pendingReceives.ContainsKey(key) ||
                IsCompletedTransfer(context.Session, context.WorldGenerationId,
                    senderID.m_SteamID, transferId))
            {
                LogTransferFault(senderID, $"ignored repeated transfer begin {transferId}");
                return;
            }

            if (!WgoTransferShapePolicy.IsValid(
                    totalBytes, chunkSize, totalChunks, MaxSnapshotBytes, ChunkPayloadBytes))
            {
                LogTransferFault(senderID,
                    $"invalid transfer shape bytes={totalBytes} chunk={chunkSize} chunks={totalChunks}");
                return;
            }

            IncompleteReceiveAdmission admission = pendingTransferTracker.TryBegin(
                senderID.m_SteamID,
                transferId,
                totalBytes,
                Time.realtimeSinceStartup,
                out IncompleteReceiveEntry replaced);
            if (admission == IncompleteReceiveAdmission.RefusedInvalidKey ||
                admission == IncompleteReceiveAdmission.RefusedPerTransfer ||
                admission == IncompleteReceiveAdmission.RefusedConcurrent ||
                admission == IncompleteReceiveAdmission.RefusedPeerConcurrent ||
                admission == IncompleteReceiveAdmission.RefusedReservedBytes)
            {
                LogTransferFault(
                    senderID,
                    $"refused transfer begin ({admission}) bytes={totalBytes} chunks={totalChunks}");
                return;
            }

            if (admission == IncompleteReceiveAdmission.Replaced)
            {
                pendingReceives.Remove(BuildTransferKey(
                    new CSteamID(replaced.OwnerSteamId), replaced.TransferId));
            }

            pendingReceives[key] = new ReceiveState
            {
                Context = context,
                OriginSteamId = originSteamId,
                OriginLifetime = originLifetime,
                TransferId = transferId,
                TotalBytes = totalBytes,
                ChunkSize = chunkSize,
                TotalChunks = totalChunks,
                ReceivedChunks = 0,
                Chunks = new byte[totalChunks][],
                Started = DateTime.UtcNow
            };
            if (admission == IncompleteReceiveAdmission.Replaced)
                LogTransferFault(senderID,
                    $"replaced incomplete transfer {replaced.TransferId} ({replaced.TotalBytes} bytes)");
        }

        private void HandleTransferChunk(CSteamID senderID, WgoSnapshotContext context,
            ulong transferId, int chunkIndex, byte[] data, ReceiveState state, object originLifetime)
        {
            string key = BuildTransferKey(senderID, transferId);

            if (!context.Authorize() || !pendingReceives.TryGetValue(key, out ReceiveState current) ||
                !ReferenceEquals(current, state) || !state.Context.Matches(context) ||
                !ReferenceEquals(state.OriginLifetime, originLifetime) ||
                !IsOriginLifetimeCurrent(state.OriginSteamId, originLifetime))
                return;

            if (state.Chunks[chunkIndex] == null)
            {
                state.Chunks[chunkIndex] = data;
                state.ReceivedChunks++;
                pendingTransferTracker.TryProgress(
                    senderID.m_SteamID, transferId, Time.realtimeSinceStartup);
            }
        }

        private void HandleTransferEnd(CSteamID senderID, WgoSnapshotContext context, ulong transferId,
            object originLifetime)
        {
            string key = BuildTransferKey(senderID, transferId);

            if (!context.Authorize() || !pendingReceives.TryGetValue(key, out ReceiveState state) ||
                !state.Context.Matches(context) || !ReferenceEquals(state.OriginLifetime, originLifetime) ||
                !IsOriginLifetimeCurrent(state.OriginSteamId, originLifetime))
                return;

            pendingReceives.Remove(key);
            pendingTransferTracker.Complete(senderID.m_SteamID, transferId);
            RememberCompletedTransfer(context.Session, context.WorldGenerationId,
                senderID.m_SteamID, transferId);

            if (state.ReceivedChunks != state.TotalChunks)
            {
                CoopMod.Logger.LogWarning($"[WGOStateSync] Incomplete transfer {transferId}: {state.ReceivedChunks}/{state.TotalChunks}");
                return;
            }

            byte[] snapshotBytes = new byte[state.TotalBytes];
            int offset = 0;
            for (int i = 0; i < state.TotalChunks; i++)
            {
                byte[] chunk = state.Chunks[i];
                if (chunk == null || offset + chunk.Length > snapshotBytes.Length)
                    return;

                Buffer.BlockCopy(chunk, 0, snapshotBytes, offset, chunk.Length);
                offset += chunk.Length;
            }

            double elapsedMs = (DateTime.UtcNow - state.Started).TotalMilliseconds;
            if (!context.IsCurrent()) return;
            CoopMod.Logger.LogDebug($"[WGOStateSync] Reassembled transfer {transferId} ({state.TotalBytes} bytes) in {elapsedMs:F0}ms");
            if (context.IsCurrent() && IsOriginLifetimeCurrent(state.OriginSteamId, originLifetime))
                HandleSnapshotBytes(senderID, snapshotBytes, context, originLifetime);
        }

        /// <summary>
        /// Releases incomplete transfers that stopped making progress or exceeded
        /// the absolute age bound. The chunk arrays become collectable here; a
        /// restarted transfer must announce itself again.
        /// </summary>
        private void ExpireStaleTransfers(WgoSnapshotContext context)
        {
            if (context == null || !context.IsCurrent()) return;
            expiredTransfers.Clear();
            if (pendingTransferTracker.ExpireStale(
                    Time.realtimeSinceStartup, expiredTransfers) == 0)
            {
                return;
            }

            // The shared scratch list can be cleared by a nested Update from a
            // diagnostic logger. Detach results and remove every payload before
            // the first callback-capable log call.
            IncompleteReceiveEntry[] expired = expiredTransfers.ToArray();
            for (int i = 0; i < expired.Length; i++)
            {
                IncompleteReceiveEntry entry = expired[i];
                var owner = new CSteamID(entry.OwnerSteamId);
                pendingReceives.Remove(BuildTransferKey(owner, entry.TransferId));
            }
            for (int i = 0; i < expired.Length; i++)
            {
                if (!context.IsCurrent()) return;
                IncompleteReceiveEntry entry = expired[i];
                var owner = new CSteamID(entry.OwnerSteamId);
                LogTransferFault(
                    owner,
                    $"expired incomplete transfer {entry.TransferId} ({entry.TotalBytes} bytes)");
                if (!context.IsCurrent()) return;
            }
        }

        private void LogTransferFault(CSteamID senderID, string message)
        {
            if (transferFaults.ShouldLog(
                    (byte)Op.WGOStateSync,
                    senderID.m_SteamID,
                    Time.realtimeSinceStartup))
            {
                CoopMod.Logger.LogWarning(
                    $"[WGOStateSync] Dropped transfer state from {senderID}: {message}");
            }
        }

        // Sends one publication. Each envelope is broadcast with a per-peer record, so a refused peer's keys can be
        // kept for it. A publication is sent whole, or it is not counted as delivered to anyone.
        private bool SendSnapshotBytes(byte[] snapshotBytes, CaptureState capture, WgoPublicationDelivery delivery)
        {
            if (!IsCurrentCapture(capture)) return false;
            if (snapshotBytes.Length <= ChunkPayloadBytes)
            {
                byte[] envelope = BuildSnapshotEnvelope(snapshotBytes, capture.Context.Session);
                return SendEnvelope(envelope, capture, delivery);
            }

            ulong transferId = BuildTransferId(capture.Context.Session.LocalActorSteamId);
            int totalChunks = (snapshotBytes.Length + ChunkPayloadBytes - 1) / ChunkPayloadBytes;

            if (!SendEnvelope(BuildBeginEnvelope(capture.Context.Session,
                    capture.Context.Session.LocalActorSteamId, transferId,
                    snapshotBytes.Length, totalChunks), capture, delivery)) return false;

            int offset = 0;
            for (int i = 0; i < totalChunks; i++)
            {
                int count = Math.Min(ChunkPayloadBytes, snapshotBytes.Length - offset);
                if (!SendEnvelope(BuildChunkEnvelope(capture.Context.Session, transferId,
                        i, snapshotBytes, offset, count), capture, delivery)) return false;
                offset += count;
            }

            return SendEnvelope(BuildEndEnvelope(capture.Context.Session, transferId), capture, delivery);
        }

        private bool SendEnvelope(byte[] envelope, CaptureState capture, WgoPublicationDelivery delivery)
        {
            if (!IsCurrentCapture(capture) || capture.Context.Transport == null) return false;
            var attempted = new List<CSteamID>();
            var refused = new List<CSteamID>();
            capture.Context.Transport.BroadcastWGOStateSyncReport(envelope, attempted, refused);
            NoteEnvelopeDelivery(delivery, envelope, attempted, refused);
            return IsCurrentCapture(capture);
        }

        // A peer is refused for an envelope when the transport refused it, or when the broadcast never reached it.
        private static void NoteEnvelopeDelivery(WgoPublicationDelivery delivery, byte[] envelope,
            List<CSteamID> attempted, List<CSteamID> refused)
        {
            delivery.Envelopes++;
            delivery.SingleEnvelope = delivery.Envelopes == 1 ? envelope : null;
            var reached = new HashSet<ulong>();
            for (int i = 0; i < attempted.Count; i++) reached.Add(attempted[i].m_SteamID);
            for (int i = 0; i < refused.Count; i++) delivery.Refused.Add(refused[i].m_SteamID);
            for (int i = 0; i < delivery.Admitted.Count; i++)
                if (!reached.Contains(delivery.Admitted[i])) delivery.Refused.Add(delivery.Admitted[i]);
        }

        // Retries the newest publication to the peers that refused it, with the exact bytes it was sent with. Nothing
        // is serialized again. It runs only while that publication is still the newest revision and every owed peer
        // is owed exactly that one publication; otherwise its keys join the next publication instead.
        private bool TryResendRetainedPublication(WgoSnapshotContext context)
        {
            if (context == null || context.Transport == null || !peerRetryQueue.HasWork || peerRetryQueue.FullRequired)
                return false;
            var owed = new List<ulong>();
            peerRetryQueue.CopyPeersFirstRefusedAt(nextSequence, owed);
            if (owed.Count == 0 || !context.Authorize()) return false;
            if (!retainedPublication.TryReuse(nextSequence, SessionKey(context.Session), out byte[] exactEnvelope))
                return false;
            for (int i = 0; i < owed.Count; i++)
            {
                if (context.Transport.SendWGOStateSyncToPeer(new CSteamID(owed[i]), exactEnvelope))
                    peerRetryQueue.NoteAccepted(owed[i]);
            }
            return true;
        }

        private static string SessionKey(ActorOperationSessionBinding session) =>
            session == null ? null : session.LobbyId + ":" + session.HostSteamId + ":" + session.Epoch;

        private static List<ulong> AdmittedRemotePeerIds(WgoSnapshotContext context)
        {
            var ids = new List<ulong>();
            CSteamID[] peers = context?.Transport?.GetCurrentAdmittedRemotePeers();
            if (peers != null)
                for (int i = 0; i < peers.Length; i++) ids.Add(peers[i].m_SteamID);
            return ids;
        }

        private static bool HasAdmittedRemotePeers(WgoSnapshotContext context) => AdmittedRemotePeerIds(context).Count > 0;

        private static List<string> PublicationKeys(WgoStateSnapshot snapshot)
        {
            var keys = new List<string>(snapshot.Entries.Count + snapshot.RemovedKeys.Count);
            for (int i = 0; i < snapshot.Entries.Count; i++) keys.Add(snapshot.Entries[i].Key);
            for (int i = 0; i < snapshot.RemovedKeys.Count; i++) keys.Add(snapshot.RemovedKeys[i].Key);
            return keys;
        }

        // A removal among the owed keys needs the full list, which carries every retained removal.
        private bool ContainsRemovalKey(HashSet<string> keys)
        {
            foreach (string key in keys)
                if (removedIncarnations.ContainsKey(key)) return true;
            return false;
        }

        // Records the outcome of one publication for every peer that was admitted when it was sent. A peer that
        // did not get the whole publication owes its keys. A publication that did not go out whole owes them to all.
        private void RecordPublicationOutcome(WgoStateSnapshot snapshot, ActorOperationSessionBinding session,
            WgoPublicationDelivery delivery, bool sent)
        {
            List<string> keys = PublicationKeys(snapshot);
            for (int i = 0; i < delivery.Admitted.Count; i++)
            {
                ulong peer = delivery.Admitted[i];
                if (!sent || delivery.Refused.Contains(peer))
                    peerRetryQueue.NoteRefused(peer, snapshot.Sequence, keys, snapshot.IsFull);
                else
                    peerRetryQueue.NoteAccepted(peer);
            }
            if (snapshot.IsFull) peerRetryQueue.ClearFullRequired();

            // Only a publication that went out whole, in one envelope, stays reusable. Any newer one replaces it.
            if (sent && delivery.SingleEnvelope != null)
                retainedPublication.Retain(snapshot.Sequence, SessionKey(session), delivery.SingleEnvelope);
            else
                retainedPublication.Invalidate();
        }

        private sealed class WgoPublicationDelivery
        {
            public readonly List<ulong> Admitted;
            public readonly HashSet<ulong> Refused = new HashSet<ulong>();
            public int Envelopes;
            public byte[] SingleEnvelope;

            public WgoPublicationDelivery(List<ulong> admitted)
            {
                Admitted = admitted;
            }
        }

        private WgoStateSnapshot BuildSnapshotFromEntries(CaptureState capture,
            List<WgoRemovedKey> removed, HashSet<string> owed)
        {
            capture.Entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            var snapshot = new WgoStateSnapshot
            {
                Version = PayloadVersion,
                OriginSteamId = capture.Context.Session.LocalActorSteamId,
                IsFull = capture.FullSnapshot,
                Entries = new List<WgoStateEntry>(),
                RemovedKeys = removed,
                CompleteFingerprints = capture.CurrentFingerprints,
                CompleteFingerprint = ComputeCompleteFingerprint(capture.Entries)
            };

            for (int i = 0; i < capture.Entries.Count; i++)
            {
                WgoStateEntry entry = capture.Entries[i];
                if (capture.FullSnapshot || owed.Contains(entry.Key) ||
                    !authoritativeFingerprints.TryGetValue(entry.Key, out ulong baselineFingerprint) ||
                    baselineFingerprint != entry.Fingerprint)
                {
                    snapshot.Entries.Add(entry);
                }
            }

            // Deletes are not inferred from absence: the game's active WGO list changes during
            // cutscenes, zone transitions and chunk activity. Removals come from the ledger.

            snapshot.HasChanges = capture.FullSnapshot || snapshot.Entries.Count > 0 || snapshot.RemovedKeys.Count > 0;
            return snapshot;
        }

        // A full snapshot lists every removal the ledger retains for this world generation, so a member
        // that joined late, or dropped a delta that carried a removal, learns it from the full. A delta
        // lists the removals recorded since the last broadcast. When that range is not complete (the
        // ledger dropped a record in it, or its list would pass the bound), the delta goes out full and
        // carries what is retained. Null means no list could be built and nothing is sent.
        //
        // A removal is never listed for an object the host holds: a saved removal can name an id the loaded world
        // still has, and its re-stamped revision is newer than the snapshot that carries the object. The ledger
        // keeps the record, so the removal is listed once the object is destroyed. A retained removal the
        // incarnation table cannot name is listed at the base incarnation with one warning; it does not stop the
        // publication. The caller has just proved the capture current, so the registry lookup does not rebuild.
        private List<WgoRemovedKey> ListRemovalsSince(CaptureState capture)
        {
            var pending = new List<KeyValuePair<string, ulong>>();
            bool since = !capture.FullSnapshot && nextSequence != uint.MaxValue &&
                removalLedger.TryCopySince(nextSequence, pending) && pending.Count <= MaxRemovedKeys;
            if (!since)
            {
                capture.FullSnapshot = true;
                removalLedger.CopyRetained(pending);
            }
            if (pending.Count > MaxRemovedKeys) return null;

            var listed = new List<WgoRemovedKey>(pending.Count);
            HashSet<long> heldWithoutRegistry = null;
            int unnamed = 0;
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].Value > uint.MaxValue) return null;
                if (TryParseRemovalKey(pending[i].Key, out long uniqueId))
                {
                    WGORegistry registry = capture.Context.Registry;
                    if (registry != null)
                    {
                        if (registry.TryGet(uniqueId, out _)) continue;
                    }
                    else
                    {
                        if (heldWithoutRegistry == null) heldWithoutRegistry = UniqueIdsOf(capture.WorldObjects);
                        if (heldWithoutRegistry.Contains(uniqueId)) continue;
                    }
                }
                if (!removedIncarnations.TryGetValue(pending[i].Key, out uint incarnation) || incarnation == 0U)
                {
                    incarnation = BaseIncarnation;
                    unnamed++;
                }
                listed.Add(new WgoRemovedKey
                {
                    Key = pending[i].Key,
                    Revision = (uint)pending[i].Value,
                    Incarnation = incarnation
                });
            }
            if (unnamed > 0 && !unnamedIncarnationWarned)
            {
                unnamedIncarnationWarned = true;
                CoopMod.Logger.LogWarning($"[WGOStateSync] {unnamed} retained removal(s) without an incarnation are listed at the base incarnation");
            }
            return listed;
        }

        private static HashSet<long> UniqueIdsOf(List<WorldGameObject> objects)
        {
            var ids = new HashSet<long>();
            if (objects != null)
                for (int i = 0; i < objects.Count; i++)
                    if (objects[i] != null && objects[i].unique_id > 0L) ids.Add(objects[i].unique_id);
            return ids;
        }

        private bool TryCaptureEntry(CaptureState capture, WorldGameObject wgo, out WgoStateEntry entry)
        {
            entry = null;
            if (!EnsureCaptureWireCoverage() || !IsCurrentCapture(capture) ||
                !ShouldSyncWgo(wgo, capture.Context.WorldRoot))
                return false;

            long uniqueId = wgo.unique_id;
            Item data = wgo.data;
            string objId = wgo.obj_id;
            string customTag = wgo.custom_tag ?? string.Empty;
            if (!CaptureSourceStillCurrent(capture, wgo, uniqueId, data, objId, customTag))
            {
                capture.Aborted = true;
                return false;
            }

            try
            {
                if (!NativeSerializableWgoBoundary.TryCapture(wgo, out SerializableWGO serialized,
                        out string json, out string error, out string cleanedParameters))
                {
                    // One object the wire format refuses (its native data holds a
                    // duplicate, empty or reserved parameter key) stays out of the
                    // publication; every other object still syncs. Deletes are never
                    // inferred from absence. Aborting here stopped every world-object
                    // update for as long as that object was loaded.
                    if (capture.Context.IsCurrent() && NoteRefusedCapture(uniqueId))
                        CoopMod.Logger.LogWarning(
                            $"[WGOStateSync] Left WGO '{objId}' (uid={uniqueId}, tag='{customTag}') out of state sync: {error}");
                    return false;
                }
                if (!CaptureSourceStillCurrent(capture, wgo, uniqueId, data, objId, customTag) ||
                    serialized.unique_id != uniqueId ||
                    !string.Equals(serialized.obj_id, objId, StringComparison.Ordinal) ||
                    !string.Equals(serialized.custom_tag ?? string.Empty, customTag, StringComparison.Ordinal))
                {
                    capture.Aborted = true;
                    return false;
                }
                string key = BuildWgoKey(serialized.unique_id, serialized.obj_id, serialized.custom_tag, serialized.position);
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(json))
                    return false;
                if (!string.IsNullOrEmpty(cleanedParameters))
                    NoteCleanedCapture(objId, uniqueId, cleanedParameters);

                uint incarnation = IncarnationFor(serialized.unique_id);
                if (incarnation == 0U)
                {
                    capture.Aborted = true;
                    return false;
                }
                entry = new WgoStateEntry
                {
                    Key = key,
                    UniqueId = serialized.unique_id,
                    ObjId = serialized.obj_id ?? string.Empty,
                    CustomTag = serialized.custom_tag ?? string.Empty,
                    Position = serialized.position,
                    WgoJson = json,
                    Fingerprint = ComputeFingerprint(json),
                    Incarnation = incarnation
                };
                return true;
            }
            catch (Exception ex)
            {
                capture.Aborted = true;
                if (capture.Context.IsCurrent())
                    CoopMod.Logger.LogWarning($"[WGOStateSync] Failed to serialize WGO {wgo?.obj_id}: {ex.Message}");
                return false;
            }
        }

        private readonly HashSet<long> refusedCaptureIds = new HashSet<long>();

        // True the first time an object is refused, so each one is named once.
        // The game's own data for some world objects (stones, trees, fences)
        // repeats or reserves parameter keys; the sent copy leaves out those
        // unread entries. The first few distinct objects are logged.
        private readonly HashSet<long> loggedCleanedCaptureIds = new HashSet<long>();

        private void NoteCleanedCapture(string objId, long uniqueId, string cleaned)
        {
            if (loggedCleanedCaptureIds.Count >= 5 || !loggedCleanedCaptureIds.Add(uniqueId)) return;
            CoopMod.Logger.LogInfo(
                $"[WGOStateSync] Sent WGO '{objId}' (uid={uniqueId}) without parameter entries the game never reads: {cleaned}.");
        }

        // Objects a received snapshot could not install; the first few
        // distinct ones are named so a live log shows which.
        private readonly HashSet<long> loggedSkippedApplyIds = new HashSet<long>();

        private void NoteSkippedApplyEntry(WgoStateEntry entry, string refusal)
        {
            if (entry == null || loggedSkippedApplyIds.Count >= 8 ||
                !loggedSkippedApplyIds.Add(entry.UniqueId)) return;
            CoopMod.Logger.LogWarning(
                $"[WGOStateSync] Skipped WGO '{entry.ObjId}' (uid={entry.UniqueId}) in a received snapshot: " +
                (string.IsNullOrEmpty(refusal) ? "it could not take the sent state here" : refusal) +
                "; the rest of the snapshot still applies.");
        }

        private bool NoteRefusedCapture(long uniqueId)
        {
            if (refusedCaptureIds.Count >= 256)
                refusedCaptureIds.Clear();
            return refusedCaptureIds.Add(uniqueId);
        }

        private bool CaptureSourceStillCurrent(CaptureState capture, WorldGameObject wgo,
            long uniqueId, Item data, string objId, string customTag)
        {
            if (!IsCurrentCapture(capture) || wgo == null || wgo.is_removed ||
                wgo.unique_id != uniqueId || !ReferenceEquals(wgo.data, data) ||
                !string.Equals(wgo.obj_id, objId, StringComparison.Ordinal) ||
                !string.Equals(wgo.custom_tag ?? string.Empty, customTag, StringComparison.Ordinal))
                return false;
            if (!ShouldSyncWgo(wgo, capture.Context.WorldRoot)) return false;
            if (!capture.Context.IsCurrent() || wgo.unique_id != uniqueId ||
                !ReferenceEquals(wgo.data, data) ||
                !string.Equals(wgo.obj_id, objId, StringComparison.Ordinal) ||
                !string.Equals(wgo.custom_tag ?? string.Empty, customTag, StringComparison.Ordinal))
                return false;
            bool registered;
            if (capture.Context.Registry != null)
                registered = capture.Context.Registry.IsCurrentRegistration(wgo, uniqueId);
            else
                registered = capture.Context.WorldMapObjects.Contains(wgo);
            return registered && capture.Context.IsCurrent() && wgo.unique_id == uniqueId &&
                ReferenceEquals(wgo.data, data) &&
                string.Equals(wgo.obj_id, objId, StringComparison.Ordinal) &&
                string.Equals(wgo.custom_tag ?? string.Empty, customTag, StringComparison.Ordinal) &&
                capture.Context.IsCurrent();
        }

        private static bool ShouldSyncWgo(WorldGameObject wgo, Transform worldRoot)
        {
            if (wgo == null || wgo.is_removed)
                return false;

            if (wgo.is_player || wgo.GetComponent<PlayerComponent>() != null)
                return false;

            // Build previews are registered as world objects before their final position is
            // committed. SpawnSync sends the authoritative object from DoPlace instead.
            if (wgo.GetComponent<FloatingWorldGameObject>() != null ||
                wgo.GetComponent<RemoteBuildingPreviewMarker>() != null)
                return false;

            if (wgo.obj_def != null && wgo.obj_def.IsNPC())
                return false;

            if (wgo.name == "Player" || wgo.name.Contains("RemotePlayer"))
                return false;

            if (string.IsNullOrEmpty(wgo.obj_id) || wgo.obj_id == "0")
                return false;

            if (!IsWorldHierarchyAllowed(wgo, worldRoot)) return false;

            return true;
        }

        private static bool IsWorldHierarchyAllowed(WorldGameObject wgo, Transform worldRoot)
        {
            if (wgo == null || worldRoot == null) return false;
            Transform node = wgo.transform;
            if (ReferenceEquals(node, worldRoot)) return true;
            node = node.parent;
            while (node != null)
            {
                if (ReferenceEquals(node, worldRoot)) return true;
                if (node.GetComponent<PlayerComponent>() != null ||
                    node.GetComponent<RemoteBuildingPreviewMarker>() != null)
                    return false;

                WorldGameObject ancestor = node.GetComponent<WorldGameObject>();
                if (ancestor != null && (ancestor.is_player ||
                    (ancestor.obj_def != null && ancestor.obj_def.IsNPC()) ||
                    ancestor.name == "Player" || (ancestor.name ?? string.Empty).Contains("RemotePlayer")))
                    return false;
                node = node.parent;
            }
            return false;
        }

        private bool ApplyEntry(WgoStateEntry entry, ApplyState apply)
        {
            // An entry for an incarnation older than the one held is stale: it names an object that a
            // newer creation replaced, so it is skipped rather than recreating the old object.
            if (TryGetIncarnation(entry.UniqueId, out uint heldIncarnation) && entry.Incarnation < heldIncarnation)
                return true;
            if (!ApplyEntryObject(entry, apply)) return false;
            if (IsCurrentApply(apply))
                NoteIncarnation(entry.UniqueId, entry.Incarnation);
            return true;
        }

        private bool ApplyEntryObject(WgoStateEntry entry, ApplyState apply)
        {
            WgoSnapshotContext context = apply.Context;
            if (!IsAuthorizedApply(apply)) return false;
            if (!NativeSerializableWgoBoundary.TryDeserialize(entry.WgoJson, entry.UniqueId,
                    entry.ObjId, out SerializableWGO serialized, out string error))
                throw new InvalidDataException("WGO boundary refused: " + error);
            if (!IsCurrentApply(apply)) return false;
            if (string.IsNullOrEmpty(serialized.obj_id) || serialized.obj_id == "0")
                throw new InvalidDataException("WGO snapshot contains an invalid object id");

            if (!TryResolveWgo(entry, apply, out WorldGameObject existing))
                return false;
            if (!IsCurrentApply(apply)) return false;
            if (existing == null)
            {
                // A snapshot taken before this object was destroyed here must
                // not create it again; the entry is skipped, not failed.
                if (WasRecentlyDestroyed(entry.UniqueId))
                {
                    CoopMod.Logger.LogDebug($"[WGOStateSync] Skipped recently destroyed uid={entry.UniqueId} obj='{entry.ObjId}'");
                    return true;
                }
                if (!IsAuthorizedApply(apply)) return false;
                WorldGameObject created = WorldGameObject.InstantiateWGOPrefab();
                if (!IsCurrentApply(apply)) return false;
                if (created == null) return false;
                long prefabUid = created.unique_id;
                Item prefabData = created.data;
                string prefabObjId = created.obj_id;
                string prefabTag = created.custom_tag ?? string.Empty;
                Transform prefabTransform = created.transform;
                if (!IsSafeNewPrefabTarget(created, prefabUid, prefabData, prefabObjId,
                        prefabTag, prefabTransform, context, apply)) return false;
                if (!TryResolveWgo(entry, apply, out WorldGameObject appeared) ||
                    !IsCurrentApply(apply) || appeared != null || !IsAuthorizedApply(apply) ||
                    !IsSafeNewPrefabTarget(created, prefabUid, prefabData, prefabObjId,
                        prefabTag, prefabTransform, context, apply))
                    return false;

                serialized.item = serialized.item ?? new Item();
                Item expectedItem = serialized.item;
                if (!IsAuthorizedApply(apply) ||
                    !IsSafeNewPrefabTarget(created, prefabUid, prefabData, prefabObjId,
                        prefabTag, prefabTransform, context, apply)) return false;
                created.RestoreFromSerializedObject(serialized, true);
                if (!IsCurrentApply(apply) ||
                    !TargetStillCurrent(created, entry.UniqueId,
                        expectedItem, context, allowNotRegistered: false,
                        entry.ObjId, entry.CustomTag))
                    return false;
                return RestoreChunkRegistration(created, false, entry.UniqueId,
                    expectedItem, entry.ObjId, entry.CustomTag, context, apply);
            }

            long expectedUid = entry.UniqueId;
            long liveUid = existing.unique_id;
            Item currentData = existing.data;
            string liveObjId = existing.obj_id;
            string liveTag = existing.custom_tag ?? string.Empty;
            if (!TargetStillCurrent(existing, expectedUid, currentData, context, false,
                    liveObjId, liveTag, verifyExpectedData: true)) return false;
            if (liveUid != expectedUid) return false;
            if (!NativeItemStateBoundary.TryValidateForInstall(currentData,
                    ItemOwnershipContext.CampaignWorldState, out error))
                throw new InvalidDataException("WGO target boundary refused: " + error);
            if (!IsAuthorizedApply(apply) || !TargetStillCurrent(existing, expectedUid,
                    currentData, context, false, liveObjId, liveTag, verifyExpectedData: true)) return false;

            // InventorySync owns these fields. Native restore installs the
            // serialized Item reference, so a null decode is normalized before
            // native callbacks and the post-restore reference is fenced exactly.
            int inventorySize = currentData?.inventory_size ?? 0;
            List<Item> inventory = currentData?.inventory;
            List<Item> secondaryInventory = currentData?.secondary_inventory;
            bool redrawPreservedInventory = existing.is_autopsy_table || inventorySize > 0 ||
                (inventory != null && inventory.Count > 0) ||
                (secondaryInventory != null && secondaryInventory.Count > 0);
            bool wasActive = existing.gameObject.activeSelf;
            serialized.item = serialized.item ?? new Item();
            Item expectedData = serialized.item;
            if (!IsAuthorizedApply(apply) || !TargetStillCurrent(existing, expectedUid,
                    currentData, context, false, liveObjId, liveTag, verifyExpectedData: true)) return false;

            // The host's reconciling full snapshot repeats every object every
            // two minutes, and installing one rebuilds its model: about 14 ms an
            // object, so a member's game ran at half speed for most of a minute
            // after each one (live 12-06). An object that already reads here
            // exactly as sent is left as it is.
            if (NativeSerializableWgoBoundary.CapturesAs(existing, entry.WgoJson))
                return IsCurrentApply(apply) && TargetStillCurrent(existing, expectedUid,
                    currentData, context, false, liveObjId, liveTag, verifyExpectedData: true);

            existing.RestoreFromSerializedObject(serialized, false);
            if (!IsCurrentApply(apply) || !TargetStillCurrent(existing, expectedUid,
                    expectedData, context, allowNotRegistered: false,
                    entry.ObjId, entry.CustomTag)) return false;

            if (expectedData != null)
            {
                expectedData.inventory_size = inventorySize;
                if (!TargetStillCurrent(existing, expectedUid, expectedData, context, false,
                        entry.ObjId, entry.CustomTag)) return false;
                expectedData.inventory = inventory ?? new List<Item>();
                if (!TargetStillCurrent(existing, expectedUid, expectedData, context, false,
                        entry.ObjId, entry.CustomTag)) return false;
                expectedData.secondary_inventory = secondaryInventory ?? new List<Item>();
                if (!TargetStillCurrent(existing, expectedUid, expectedData, context, false,
                        entry.ObjId, entry.CustomTag)) return false;
            }

            if (redrawPreservedInventory)
            {
                try
                {
                    if (!IsCurrentApply(apply) || !TargetStillCurrent(existing, expectedUid,
                            expectedData, context, false, entry.ObjId, entry.CustomTag)) return false;
                    existing.Redraw(true);
                    if (!IsCurrentApply(apply) || !TargetStillCurrent(existing, expectedUid,
                            expectedData, context, false, entry.ObjId, entry.CustomTag)) return false;
                    SmartDrawer drawer = existing.GetComponentInChildren<SmartDrawer>(true);
                    if (!IsCurrentApply(apply) || !TargetStillCurrent(existing, expectedUid,
                            expectedData, context, false, entry.ObjId, entry.CustomTag)) return false;
                    if (drawer != null)
                    {
                        if (!IsCurrentSelectedDrawer(existing, drawer,
                                expectedUid, expectedData, entry.ObjId, entry.CustomTag, apply)) return false;
                        drawer.Redraw(true);
                        if (!IsCurrentSelectedDrawer(existing, drawer,
                                expectedUid, expectedData, entry.ObjId, entry.CustomTag, apply)) return false;
                    }
                }
                catch (Exception ex)
                {
                    if (!context.IsCurrent()) return false;
                    CoopMod.Logger.LogWarning(
                        $"[WGOStateSync] Failed to redraw preserved inventory for '{existing.obj_id}': {ex.Message}");
                    return false;
                }
            }

            return RestoreChunkRegistration(existing, wasActive, expectedUid,
                expectedData, entry.ObjId, entry.CustomTag, context, apply);
        }

        private bool TargetStillCurrent(WorldGameObject wgo, long expectedUid, Item expectedData,
            WgoSnapshotContext context, bool allowNotRegistered,
            string expectedObjId = null, string expectedCustomTag = null,
            bool verifyExpectedData = false)
        {
            if (!TargetIdentityCurrent(wgo, expectedUid, expectedData, context,
                    allowNotRegistered, expectedObjId, expectedCustomTag, verifyExpectedData)) return false;
            if (!ShouldSyncWgo(wgo, context.WorldRoot)) return false;
            bool isInCurrentWorld = allowNotRegistered || wgo.transform.IsChildOf(context.WorldRoot);
            if (!isInCurrentWorld || !TargetIdentityCurrent(wgo, expectedUid,
                    expectedData, context, allowNotRegistered, expectedObjId,
                    expectedCustomTag, verifyExpectedData)) return false;
            return ShouldSyncWgo(wgo, context.WorldRoot) &&
                TargetIdentityCurrent(wgo, expectedUid, expectedData, context,
                    allowNotRegistered, expectedObjId, expectedCustomTag, verifyExpectedData);
        }

        private bool TargetIdentityCurrent(WorldGameObject wgo, long expectedUid, Item expectedData,
            WgoSnapshotContext context, bool allowNotRegistered,
            string expectedObjId = null, string expectedCustomTag = null,
            bool verifyExpectedData = false)
        {
            if (ReferenceEquals(wgo, null)) return false;
            if (context == null || !context.IsCurrent() || wgo.is_removed ||
                wgo.unique_id != expectedUid ||
                ((verifyExpectedData || expectedData != null) &&
                    !ReferenceEquals(wgo.data, expectedData)) || wgo.is_player)
                return false;
            string name = wgo.name ?? string.Empty;
            if (name == "Player" || name.Contains("RemotePlayer") ||
                (expectedObjId != null && !string.Equals(wgo.obj_id, expectedObjId, StringComparison.Ordinal)) ||
                (expectedCustomTag != null && !string.Equals(wgo.custom_tag ?? string.Empty,
                    expectedCustomTag, StringComparison.Ordinal)))
                return false;
            if (!allowNotRegistered)
            {
                bool registered = context.Registry != null
                    ? context.Registry.IsCurrentRegistration(wgo, expectedUid)
                    : context.WorldMapObjects.Contains(wgo);
                if (!registered) return false;
            }
            string finalName = wgo.name ?? string.Empty;
            if (wgo.is_removed || wgo.unique_id != expectedUid ||
                ((verifyExpectedData || expectedData != null) &&
                    !ReferenceEquals(wgo.data, expectedData)) || wgo.is_player ||
                finalName == "Player" || finalName.Contains("RemotePlayer") ||
                (expectedObjId != null && !string.Equals(wgo.obj_id, expectedObjId, StringComparison.Ordinal)) ||
                (expectedCustomTag != null && !string.Equals(wgo.custom_tag ?? string.Empty,
                    expectedCustomTag, StringComparison.Ordinal)))
                return false;
            return context.IsCurrent();
        }

        private bool RestoreChunkRegistration(WorldGameObject wgo, bool makeVisibleNow,
            long expectedUid, Item expectedData, string expectedObjId, string expectedCustomTag,
            WgoSnapshotContext context, ApplyState apply)
        {
            if (!TargetStillCurrent(wgo, expectedUid, expectedData, context, false,
                    expectedObjId, expectedCustomTag)) return false;
            wgo.RefreshPositionCache();
            if (!IsCurrentApply(apply) || !TargetStillCurrent(wgo, expectedUid, expectedData, context, false,
                    expectedObjId, expectedCustomTag)) return false;
            ChunkedGameObject chunk = wgo.GetComponentInChildren<ChunkedGameObject>(true);
            if (!IsCurrentApply(apply) || !TargetStillCurrent(wgo, expectedUid, expectedData, context, false,
                    expectedObjId, expectedCustomTag)) return false;
            if (chunk == null) return true;
            if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                    expectedObjId, expectedCustomTag)) return false;

            chunk.destroyed = false;
            if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                    expectedObjId, expectedCustomTag)) return false;
            chunk.pending_to_remove = false;
            if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                    expectedObjId, expectedCustomTag)) return false;
            chunk.RecalculateChunk();
            if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                    expectedObjId, expectedCustomTag)) return false;
            ChunkManager.OnAddNewObject(chunk);
            if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                    expectedObjId, expectedCustomTag)) return false;

            if (makeVisibleNow)
            {
                chunk.obj_visible = true;
                if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                        expectedObjId, expectedCustomTag)) return false;
                chunk.UpdateVisibility();
                if (!IsCurrentChunk(apply, wgo, chunk, expectedUid, expectedData,
                        expectedObjId, expectedCustomTag)) return false;
            }
            return true;
        }

        private bool IsCurrentChunk(ApplyState apply, WorldGameObject wgo,
            ChunkedGameObject chunk, long expectedUid, Item expectedData,
            string expectedObjId, string expectedCustomTag)
        {
            if (!IsCurrentApply(apply) || ReferenceEquals(chunk, null) ||
                !TargetStillCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag)) return false;
            bool belongsToTarget = chunk.transform.IsChildOf(wgo.transform);
            if (!belongsToTarget || !IsCurrentApply(apply)) return false;
            ChunkedGameObject selected = wgo.GetComponentInChildren<ChunkedGameObject>(true);
            if (!ReferenceEquals(selected, chunk) || !IsCurrentApply(apply)) return false;
            if (!TargetStillCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag)) return false;
            ChunkedGameObject finalSelected = wgo.GetComponentInChildren<ChunkedGameObject>(true);
            return ReferenceEquals(finalSelected, chunk) && IsCurrentApply(apply) &&
                TargetIdentityCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag);
        }

        private bool IsCurrentSelectedDrawer(WorldGameObject wgo, SmartDrawer drawer,
            long expectedUid, Item expectedData, string expectedObjId, string expectedCustomTag,
            ApplyState apply)
        {
            if (!IsCurrentApply(apply) || ReferenceEquals(drawer, null) ||
                !TargetStillCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag)) return false;
            SmartDrawer selected = wgo.GetComponentInChildren<SmartDrawer>(true);
            if (!ReferenceEquals(selected, drawer) || !IsCurrentApply(apply)) return false;
            if (!TargetStillCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag)) return false;
            SmartDrawer finalSelected = wgo.GetComponentInChildren<SmartDrawer>(true);
            return ReferenceEquals(finalSelected, drawer) && IsCurrentApply(apply) &&
                TargetIdentityCurrent(wgo, expectedUid, expectedData, apply.Context,
                    false, expectedObjId, expectedCustomTag);
        }

        private bool IsSafeNewPrefabTarget(WorldGameObject created, long expectedUid,
            Item expectedData, string expectedObjId, string expectedTag, Transform expectedTransform,
            WgoSnapshotContext context, ApplyState apply)
        {
            if (!IsCurrentApply(apply) || ReferenceEquals(created, null) || created.is_removed ||
                created.is_player || created.GetComponent<PlayerComponent>() != null ||
                created.GetComponent<FloatingWorldGameObject>() != null ||
                created.GetComponent<RemoteBuildingPreviewMarker>() != null ||
                (created.obj_def != null && created.obj_def.IsNPC()))
                return false;

            string name = created.name ?? string.Empty;
            if (name == "Player" || name.Contains("RemotePlayer")) return false;
            Transform currentTransform = created.transform;
            Transform currentParent = currentTransform.parent;
            bool parentInWorld = currentParent == null || currentTransform.IsChildOf(context.WorldRoot);
            if (!IsCurrentApply(apply) || !parentInWorld) return false;
            if (!ReferenceEquals(currentTransform, expectedTransform))
                return false;
            if (context.Registry != null && context.Registry.IsRegisteredReference(created)) return false;
            if (context.WorldMapObjects.Contains(created)) return false;
            bool finalTransformMatches = ReferenceEquals(created.transform, expectedTransform);
            if (!finalTransformMatches) return false;
            return IsCurrentApply(apply) && !created.is_removed && !created.is_player &&
                created.unique_id == expectedUid && ReferenceEquals(created.data, expectedData) &&
                string.Equals(created.obj_id, expectedObjId, StringComparison.Ordinal) &&
                string.Equals(created.custom_tag ?? string.Empty, expectedTag, StringComparison.Ordinal) &&
                (context.Registry == null || !context.Registry.IsRegisteredReference(created)) &&
                !context.WorldMapObjects.Contains(created) && context.IsCurrent();
        }

        private bool TryResolveWgo(WgoStateEntry entry, ApplyState apply, out WorldGameObject target)
        {
            target = null;
            WgoSnapshotContext context = apply.Context;
            if (!IsCurrentApply(apply) || entry.UniqueId < 0L) return false;
            if (entry.UniqueId > 0L)
            {
                WorldGameObject indexed = null;
                if (context.Registry != null && context.Registry.TryGet(entry.UniqueId, out var candidate))
                    indexed = candidate;
                if (!IsCurrentApply(apply)) return false;
                if (indexed != null && indexed.unique_id != entry.UniqueId) return false;

                WorldGameObject mapped = WorldMap.GetWorldGameObjectByUniqueId(entry.UniqueId, false);
                if (!IsCurrentApply(apply)) return false;
                if (mapped != null && mapped.unique_id != entry.UniqueId) return false;
                if (indexed != null && mapped != null && !ReferenceEquals(indexed, mapped)) return false;
                target = indexed ?? mapped;
                return target == null || TargetStillCurrent(target, entry.UniqueId, null, context, false);
            }

            if (!string.IsNullOrEmpty(entry.CustomTag))
            {
                target = WorldMap.GetWorldGameObjectByCustomTag(entry.CustomTag, true);
                if (!IsCurrentApply(apply)) return false;
                if (target == null) return true;
                string selectedTag = target.custom_tag ?? string.Empty;
                return string.Equals(selectedTag, entry.CustomTag, StringComparison.Ordinal) &&
                    TargetStillCurrent(target, 0L, null, context, false,
                        expectedCustomTag: selectedTag);
            }

            target = ResolveNearest(entry.ObjId, entry.Position, apply);
            return IsCurrentApply(apply) && (target == null ||
                TargetStillCurrent(target, 0L, null, context, false,
                    entry.ObjId, string.Empty));
        }

        private WorldGameObject ResolveNearest(string objId, Vector3 position, ApplyState apply)
        {
            if (string.IsNullOrEmpty(objId) || !IsCurrentApply(apply))
                return null;

            WgoSnapshotContext context = apply.Context;
            WorldGameObject registryMatch = context.Registry?.ResolveNearest(objId, position, 160f);
            if (!IsCurrentApply(apply)) return null;
            if (registryMatch != null && registryMatch.unique_id == 0L &&
                ShouldSyncWgo(registryMatch, context.WorldRoot) && IsCurrentApply(apply) &&
                string.Equals(registryMatch.obj_id, objId, StringComparison.Ordinal))
                return registryMatch;

            List<WorldGameObject> sourceWorldObjects = context.Registry?.SnapshotAll() ??
                context.Game.GetListOfWorldObjects();
            if (!IsCurrentApply(apply) || sourceWorldObjects == null)
                return null;
            long registryRevision = context.Registry?.Revision ?? 0L;
            var worldObjects = new List<WorldGameObject>(sourceWorldObjects);
            if (!IsCurrentApply(apply) || context.Registry != null &&
                !context.Registry.IsCurrentRevision(registryRevision)) return null;

            WorldGameObject nearest = null;
            float nearestDistance = 160f * 160f;

            for (int i = 0; i < worldObjects.Count; i++)
            {
                if (!IsCurrentApply(apply)) return null;
                if (context.Registry != null && !context.Registry.IsCurrentRevision(registryRevision))
                    return null;
                WorldGameObject candidate = worldObjects[i];
                if (!ShouldSyncWgo(candidate, context.WorldRoot) || !IsCurrentApply(apply) ||
                    candidate.unique_id != 0L ||
                    !string.Equals(candidate.obj_id, objId, StringComparison.Ordinal))
                    continue;
                if (context.Registry != null &&
                    !context.Registry.IsCurrentRegistration(candidate, uniqueId: 0L))
                    return null;

                float distance = (candidate.transform.position - position).sqrMagnitude;
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = candidate;
                }
            }

            return IsCurrentApply(apply) && (context.Registry == null ||
                context.Registry.IsCurrentRevision(registryRevision)) ? nearest : null;
        }

        // An entry this machine skipped is not in sync: its fingerprint is not
        // recorded, and a full snapshot whose entries were all skipped does not
        // make a baseline. The host's next full snapshot offers it again.
        private void ApplySnapshotToAuthoritativeBaseline(WgoStateSnapshot snapshot,
            HashSet<string> skippedKeys = null)
        {
            if (snapshot.IsFull)
            {
                authoritativeFingerprints.Clear();
            }

            if (snapshot.CompleteFingerprints != null && snapshot.IsFull)
            {
                foreach (KeyValuePair<string, ulong> pair in snapshot.CompleteFingerprints)
                {
                    authoritativeFingerprints[pair.Key] = pair.Value;
                }
            }
            else
            {
                for (int i = 0; i < snapshot.Entries.Count; i++)
                {
                    WgoStateEntry entry = snapshot.Entries[i];
                    authoritativeFingerprints[entry.Key] = entry.Fingerprint;
                }

                for (int i = 0; i < snapshot.RemovedKeys.Count; i++)
                {
                    authoritativeFingerprints.Remove(snapshot.RemovedKeys[i].Key);
                }
            }

            bool skipped = skippedKeys != null && skippedKeys.Count > 0;
            if (skipped)
            {
                foreach (string key in skippedKeys)
                    authoritativeFingerprints.Remove(key);
            }

            if ((snapshot.IsFull && !skipped) || authoritativeFingerprints.Count > 0)
            {
                hasAuthoritativeBaseline = true;
            }
        }

        private void MarkLastSentFingerprintUnknown()
        {
            hasLastSentCompleteFingerprint = false;
            lastSentCompleteFingerprint = 0UL;
        }

        private static byte[] SerializeSnapshot(WgoStateSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Entries == null || snapshot.RemovedKeys == null ||
                !EnsureSnapshotPayloadCoverage())
                throw new InvalidDataException("WGO snapshot field manifest does not cover the wire record");
            snapshot.EntryCount = snapshot.Entries.Count;
            snapshot.RemovedCount = snapshot.RemovedKeys.Count;
            if (snapshot.EntryCount < 0 || snapshot.EntryCount > MaxWgoEntries ||
                snapshot.RemovedCount < 0 || snapshot.RemovedCount > MaxRemovedKeys)
                throw new InvalidDataException("WGO snapshot collection count exceeds its bound");
            ValidateRemovedKeys(snapshot.RemovedKeys);

            using (var stream = new MemoryStream(4096))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(snapshot.Version);
                writer.Write(snapshot.LobbyId);
                writer.Write(snapshot.HostSteamId);
                writer.Write(snapshot.SessionEpoch);
                writer.Write(snapshot.OriginSteamId);
                writer.Write(snapshot.Sequence);
                writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);

                writer.Write(snapshot.EntryCount);
                for (int i = 0; i < snapshot.Entries.Count; i++)
                {
                    WriteEntry(writer, snapshot.Entries[i]);
                }

                writer.Write(snapshot.RemovedCount);
                for (int i = 0; i < snapshot.RemovedKeys.Count; i++)
                {
                    writer.Write(snapshot.RemovedKeys[i].Key ?? string.Empty);
                    writer.Write(snapshot.RemovedKeys[i].Revision);
                    writer.Write(snapshot.RemovedKeys[i].Incarnation);
                }

                writer.Flush();
                return stream.ToArray();
            }
        }

        private static WgoStateSnapshot DeserializeSnapshot(byte[] payload)
        {
            if (!EnsureSnapshotPayloadCoverage())
                throw new InvalidDataException("WGO snapshot field manifest does not cover the wire record");
            using (var stream = new MemoryStream(payload, writable: false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                var snapshot = new WgoStateSnapshot
                {
                    Version = reader.ReadByte()
                };

                if (snapshot.Version != PayloadVersion)
                {
                    throw new InvalidDataException($"Unsupported WGO state payload version {snapshot.Version}");
                }

                snapshot.LobbyId = reader.ReadUInt64();
                snapshot.HostSteamId = reader.ReadUInt64();
                snapshot.SessionEpoch = reader.ReadUInt64();
                snapshot.OriginSteamId = reader.ReadUInt64();
                snapshot.Sequence = reader.ReadUInt32();
                byte isFull = reader.ReadByte();
                if (isFull > 1)
                    throw new InvalidDataException("Noncanonical WGO snapshot boolean");
                snapshot.IsFull = isFull == 1;

                if (snapshot.LobbyId == 0UL || snapshot.HostSteamId == 0UL ||
                    snapshot.SessionEpoch == 0UL || snapshot.OriginSteamId == 0UL ||
                    snapshot.Sequence == 0U)
                    throw new InvalidDataException("Invalid WGO session or sequence identity");

                snapshot.EntryCount = ReadSafeCount(reader, "WGO state entry count", MaxWgoEntries);
                snapshot.Entries = new List<WgoStateEntry>(snapshot.EntryCount);
                snapshot.CompleteFingerprints = new Dictionary<string, ulong>();
                for (int i = 0; i < snapshot.EntryCount; i++)
                {
                    WgoStateEntry entry = ReadEntry(reader);
                    if (snapshot.CompleteFingerprints.ContainsKey(entry.Key))
                        throw new InvalidDataException("Duplicate WGO snapshot identity");
                    snapshot.Entries.Add(entry);
                    snapshot.CompleteFingerprints[entry.Key] = entry.Fingerprint;
                }

                snapshot.RemovedCount = ReadSafeCount(reader, "WGO state removed count", MaxRemovedKeys);
                snapshot.RemovedKeys = new List<WgoRemovedKey>(snapshot.RemovedCount);
                for (int i = 0; i < snapshot.RemovedCount; i++)
                {
                    string key = BoundedBinaryReads.ReadString(reader);
                    uint revision = reader.ReadUInt32();
                    snapshot.RemovedKeys.Add(new WgoRemovedKey
                    {
                        Key = key,
                        Revision = revision,
                        Incarnation = reader.ReadUInt32()
                    });
                }
                ValidateRemovedKeys(snapshot.RemovedKeys);

                if (stream.Position != stream.Length)
                    throw new InvalidDataException("Trailing WGO snapshot fields");
                snapshot.HasChanges = snapshot.IsFull || snapshot.Entries.Count > 0 || snapshot.RemovedKeys.Count > 0;
                return snapshot;
            }
        }

        private static void WriteEntry(BinaryWriter writer, WgoStateEntry entry)
        {
            if (entry == null || !EnsureEntryWireCoverage())
                throw new InvalidDataException("WGO entry field manifest does not cover the wire record");
            writer.Write(entry.Key ?? string.Empty);
            writer.Write(entry.UniqueId);
            writer.Write(entry.ObjId ?? string.Empty);
            writer.Write(entry.CustomTag ?? string.Empty);
            writer.Write(entry.Position.x);
            writer.Write(entry.Position.y);
            writer.Write(entry.Position.z);
            writer.Write(entry.Fingerprint);
            writer.Write(entry.WgoJson ?? string.Empty);
            writer.Write(entry.Incarnation);
        }

        private static WgoStateEntry ReadEntry(BinaryReader reader)
        {
            if (!EnsureEntryWireCoverage())
                throw new InvalidDataException("WGO entry field manifest does not cover the wire record");
            var entry = new WgoStateEntry
            {
                Key = BoundedBinaryReads.ReadString(reader),
                UniqueId = reader.ReadInt64(),
                ObjId = BoundedBinaryReads.ReadString(reader),
                CustomTag = BoundedBinaryReads.ReadString(reader),
                Position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()),
                Fingerprint = reader.ReadUInt64(),
                WgoJson = BoundedBinaryReads.ReadString(reader),
                Incarnation = reader.ReadUInt32()
            };
            if (entry.Incarnation == 0U)
                throw new InvalidDataException("WGO snapshot entry has no incarnation");

            if (string.IsNullOrEmpty(entry.Key))
            {
                entry.Key = BuildWgoKey(entry.UniqueId, entry.ObjId, entry.CustomTag, entry.Position);
            }

            if (entry.UniqueId < 0L || string.IsNullOrEmpty(entry.ObjId) || entry.ObjId == "0")
                throw new InvalidDataException("Invalid WGO identity in snapshot entry");

            // Preflight the complete snapshot before the first object mutates.
            // Native decoding is deferred to its budgeted apply frame.
            if (!WgoStateSchema.EnsureCoverage(out string error) ||
                !WgoStateSchema.TryRead(entry.WgoJson, out var root, out error) ||
                (long)root["unique_id"] != entry.UniqueId ||
                !string.Equals((string)root["obj_id"], entry.ObjId, StringComparison.Ordinal) ||
                !string.Equals((string)root["custom_tag"] ?? string.Empty, entry.CustomTag, StringComparison.Ordinal) ||
                !MatchesSerializedCoordinate((float)root["position"]["x"], entry.Position.x) ||
                !MatchesSerializedCoordinate((float)root["position"]["y"], entry.Position.y) ||
                !MatchesSerializedCoordinate((float)root["position"]["z"], entry.Position.z) ||
                !string.Equals(entry.Key, BuildWgoKey(entry.UniqueId, entry.ObjId, entry.CustomTag, entry.Position), StringComparison.Ordinal) ||
                entry.Fingerprint != ComputeFingerprint(entry.WgoJson))
                throw new InvalidDataException("WGO snapshot boundary refused: " + error);

            return entry;
        }

        private static bool MatchesSerializedCoordinate(float json, float binary)
        {
            // Older Unity JSON writers may round their decimal float spelling;
            // the binary header must describe the same location, not necessarily
            // the identical last mantissa bit after that conversion.
            return !float.IsNaN(binary) && !float.IsInfinity(binary) &&
                Math.Abs((double)json - binary) <= Math.Max(0.0001d, Math.Abs((double)binary) * 0.000001d);
        }

        private static byte[] BuildSnapshotEnvelope(byte[] snapshotBytes, ActorOperationSessionBinding session)
        {
            if (snapshotBytes == null || !EnsureSnapshotEnvelopeCoverage())
                throw new InvalidDataException("WGO snapshot envelope manifest does not cover the wire record");
            var body = new WgoSnapshotEnvelopeBody
            {
                SnapshotLength = snapshotBytes.Length,
                SnapshotBytes = snapshotBytes
            };
            using (var stream = new MemoryStream(snapshotBytes.Length + 32))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                WriteEnvelopeSession(writer, session, EnvelopeSnapshot);
                writer.Write(body.SnapshotLength);
                writer.Write(body.SnapshotBytes);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static byte[] BuildBeginEnvelope(ActorOperationSessionBinding session, ulong originSteamId,
            ulong transferId, int totalBytes, int totalChunks)
        {
            if (!EnsureBeginEnvelopeCoverage())
                throw new InvalidDataException("WGO begin envelope manifest does not cover the wire record");
            var body = new WgoBeginEnvelopeBody
            {
                OriginSteamId = originSteamId,
                TransferId = transferId,
                TotalBytes = totalBytes,
                ChunkSize = ChunkPayloadBytes,
                TotalChunks = totalChunks
            };
            using (var stream = new MemoryStream(48))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                WriteEnvelopeSession(writer, session, EnvelopeBegin);
                writer.Write(body.OriginSteamId);
                writer.Write(body.TransferId);
                writer.Write(body.TotalBytes);
                writer.Write(body.ChunkSize);
                writer.Write(body.TotalChunks);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static byte[] BuildChunkEnvelope(ActorOperationSessionBinding session,
            ulong transferId, int chunkIndex, byte[] data, int offset, int count)
        {
            if (data == null || !EnsureChunkEnvelopeCoverage())
                throw new InvalidDataException("WGO chunk envelope manifest does not cover the wire record");
            var body = new WgoChunkEnvelopeBody
            {
                TransferId = transferId,
                ChunkIndex = chunkIndex,
                PayloadLength = count,
                PayloadBytes = data
            };
            using (var stream = new MemoryStream(count + 48))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                WriteEnvelopeSession(writer, session, EnvelopeChunk);
                writer.Write(body.TransferId);
                writer.Write(body.ChunkIndex);
                writer.Write(body.PayloadLength);
                writer.Write(body.PayloadBytes, offset, count);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static byte[] BuildEndEnvelope(ActorOperationSessionBinding session, ulong transferId)
        {
            if (!EnsureEndEnvelopeCoverage())
                throw new InvalidDataException("WGO end envelope manifest does not cover the wire record");
            var body = new WgoEndEnvelopeBody { TransferId = transferId };
            using (var stream = new MemoryStream(40))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                WriteEnvelopeSession(writer, session, EnvelopeEnd);
                writer.Write(body.TransferId);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static void WriteEnvelopeSession(BinaryWriter writer, ActorOperationSessionBinding session, byte kind)
        {
            if (!EnsureEnvelopeHeaderCoverage())
                throw new InvalidDataException("WGO envelope header manifest does not cover the wire record");
            var header = new WgoEnvelopeHeader
            {
                Version = EnvelopeVersion,
                LobbyId = session.LobbyId,
                HostSteamId = session.HostSteamId,
                SessionEpoch = session.Epoch,
                Kind = kind
            };
            writer.Write(header.Version);
            writer.Write(header.LobbyId);
            writer.Write(header.HostSteamId);
            writer.Write(header.SessionEpoch);
            writer.Write(header.Kind);
        }

        private static string BuildWgoKey(long uniqueId, string objId, string customTag, Vector3 position)
        {
            if (uniqueId > 0L)
                return "u:" + uniqueId;

            if (!string.IsNullOrEmpty(customTag))
                return "t:" + customTag;

            return string.Format(CultureInfo.InvariantCulture, "p:{0}:{1:F1}:{2:F1}", objId ?? string.Empty, position.x, position.y);
        }

        private static double ElapsedMilliseconds(long startTicks)
        {
            return (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
        }

        private static ulong ComputeCompleteFingerprint(List<WgoStateEntry> entries)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;

            for (int i = 0; i < entries.Count; i++)
            {
                WgoStateEntry entry = entries[i];
                MixString(ref hash, prime, entry.Key);
                MixUInt64(ref hash, prime, entry.Fingerprint);
            }

            return hash;
        }

        private static void MixString(ref ulong hash, ulong prime, string value)
        {
            if (value == null)
                return;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                hash ^= (byte)c;
                hash *= prime;
                hash ^= (byte)(c >> 8);
                hash *= prime;
            }
        }

        private static void MixUInt64(ref ulong hash, ulong prime, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                hash ^= (byte)(value >> (i * 8));
                hash *= prime;
            }
        }

        private static ulong ComputeFingerprint(string value)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            if (value == null)
                return hash;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                hash ^= (byte)c;
                hash *= prime;
                hash ^= (byte)(c >> 8);
                hash *= prime;
            }

            return hash;
        }

        private ulong BuildTransferId(ulong originSteamId)
        {
            nextTransferId++;
            ulong transferId = ((ulong)DateTime.UtcNow.Ticks ^ originSteamId ^ nextTransferId);
            return transferId == 0UL ? 1UL : transferId;
        }

        private static string BuildTransferKey(CSteamID senderID, ulong transferId)
        {
            return senderID.m_SteamID.ToString() + ":" + transferId.ToString();
        }

        // A removal is refused before any state changes when its key is not a positive unique id,
        // its revision is zero, a key repeats, or the list is over its bound.
        private static void ValidateRemovedKeys(List<WgoRemovedKey> removed)
        {
            if (removed == null || removed.Count > MaxRemovedKeys)
                throw new InvalidDataException("WGO snapshot removal list exceeds its bound");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < removed.Count; i++)
            {
                WgoRemovedKey pair = removed[i];
                if (pair == null || !TryParseRemovalKey(pair.Key, out _))
                    throw new InvalidDataException("WGO snapshot removal key is not a unique id");
                if (pair.Revision == 0U)
                    throw new InvalidDataException("WGO snapshot removal has no revision");
                if (pair.Incarnation == 0U)
                    throw new InvalidDataException("WGO snapshot removal has no incarnation");
                if (!seen.Add(pair.Key))
                    throw new InvalidDataException("Duplicate WGO snapshot removal");
            }
        }

        private static bool TryParseRemovalKey(string key, out long uniqueId)
        {
            uniqueId = 0L;
            return key != null && key.StartsWith("u:", StringComparison.Ordinal) &&
                long.TryParse(key.Substring(2), NumberStyles.None, CultureInfo.InvariantCulture, out uniqueId) &&
                uniqueId > 0L;
        }

        private static int ReadSafeCount(BinaryReader reader, string label, int max)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > max)
                throw new InvalidDataException($"Invalid {label}: {count}");

            return count;
        }

        private bool TryCaptureContext(ActorOperationSessionRole role, CSteamID sender,
            out WgoSnapshotContext context) =>
            TryCaptureContextForWorld(role, sender, out context, requireGameStarted: true);

        private bool TryCaptureContextForWorld(ActorOperationSessionRole role, CSteamID sender,
            out WgoSnapshotContext context, bool requireGameStarted) =>
            TryCaptureContextCore(role, sender, out context, requireGameStarted, requireSyncEnabled: true);

        private bool TryCaptureCampaignRecordsContext(out WgoSnapshotContext context) =>
            TryCaptureContextCore(ActorOperationSessionRole.Host, CSteamID.Nil,
                out context, requireGameStarted: false, requireSyncEnabled: false);

        private bool TryCaptureContextCore(ActorOperationSessionRole role, CSteamID sender,
            out WgoSnapshotContext context, bool requireGameStarted, bool requireSyncEnabled)
        {
            context = null;
            if (!EnsureWgoWireCoverage()) return false;
            object syncCycle = syncLifecycleCycle;
            object subscriptionCycle = receiverSubscriptionCycle;
            var transport = SteamP2PManager.Instance;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            var game = MainGame.me;
            var save = game?.save;
            object map = save?.map;
            object logics = save?.game_logics;
            Transform worldRoot = game?.world_root;
            var worldMapObjects = WorldMap.objs;
            var registry = WGORegistry.Instance;
            if ((requireSyncEnabled && !isSyncEnabled) || !isActiveAndEnabled || syncCycle == null ||
                subscriptionCycle == null || !ReferenceEquals(receiverSubscriptionTransport, transport) ||
                receiverSubscriptionHandler == null ||
                transport == null || online == null || !online.IsOnlineCoopEnabled ||
                online.IsHost != (role == ActorOperationSessionRole.Host) ||
                lobby == null || !lobby.IsInLobby || game == null || save == null ||
                save.map == null || save.game_logics == null || game.world_root == null ||
                requireGameStarted && !MainGame.game_started || worldMapObjects == null ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance))
                return false;

            var candidate = new WgoSnapshotContext
            {
                Sync = this,
                SyncCycle = syncCycle,
                SubscriptionCycle = subscriptionCycle,
                Transport = transport,
                Online = online,
                Lobby = lobby,
                Role = role,
                Game = game,
                Save = save,
                Map = map,
                Logics = logics,
                WorldRoot = worldRoot,
                WorldMapObjects = worldMapObjects,
                Registry = registry,
                RequireGameStarted = requireGameStarted,
                RequireSyncEnabled = requireSyncEnabled
            };

            // This authority query reads the current Steam owner/account and may
            // reenter lifecycle code. Every object above is frozen first, then
            // the passive bound-session proof checks that this candidate survived.
            if (!transport.TryGetStateReceiverSession(out var session)) return false;
            candidate.Session = session;
            candidate.WorldGenerationId = transport.ActiveWorldGenerationId;
            ulong localActorSteamId;
            try
            {
                localActorSteamId = SteamUser.GetSteamID().m_SteamID;
            }
            catch (Exception)
            {
                return false;
            }
            if (session == null || session.Role != role || session.LobbyId == 0UL ||
                session.HostSteamId == 0UL || session.LocalActorSteamId == 0UL || session.Epoch == 0UL ||
                candidate.WorldGenerationId == 0UL ||
                session.LocalActorSteamId != localActorSteamId ||
                (role == ActorOperationSessionRole.Host && session.LocalActorSteamId != session.HostSteamId) ||
                (sender != CSteamID.Nil && sender.m_SteamID != session.HostSteamId) ||
                !candidate.IsCurrent())
                return false;

            EnsureSequenceSession(session, candidate.WorldGenerationId);
            EnsureWorldContext(candidate);
            context = candidate;
            return true;
        }

        private static bool EnsureWgoWireCoverage()
        {
            return StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotPayloadId, typeof(WgoStateSnapshot)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEntryPayloadId, typeof(WgoStateEntry)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEnvelopeHeaderPayloadId, typeof(WgoEnvelopeHeader)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotEnvelopePayloadId, typeof(WgoSnapshotEnvelopeBody)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoBeginEnvelopePayloadId, typeof(WgoBeginEnvelopeBody)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoChunkEnvelopePayloadId, typeof(WgoChunkEnvelopeBody)) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEndEnvelopePayloadId, typeof(WgoEndEnvelopeBody));
        }

        private static bool EnsureCaptureWireCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotPayloadId, typeof(WgoStateSnapshot)) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEntryPayloadId, typeof(WgoStateEntry));

        private static bool EnsureApplyWireCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotPayloadId, typeof(WgoStateSnapshot)) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEntryPayloadId, typeof(WgoStateEntry));

        private static bool EnsureEnvelopeHeaderCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEnvelopeHeaderPayloadId, typeof(WgoEnvelopeHeader));

        private static bool EnsureSnapshotPayloadCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotPayloadId, typeof(WgoStateSnapshot)) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEntryPayloadId, typeof(WgoStateEntry));

        private static bool EnsureEntryWireCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEntryPayloadId, typeof(WgoStateEntry));

        private static bool EnsureSnapshotEnvelopeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoSnapshotEnvelopePayloadId, typeof(WgoSnapshotEnvelopeBody));

        private static bool EnsureBeginEnvelopeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoBeginEnvelopePayloadId, typeof(WgoBeginEnvelopeBody));

        private static bool EnsureChunkEnvelopeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoChunkEnvelopePayloadId, typeof(WgoChunkEnvelopeBody));

        private static bool EnsureEndEnvelopeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WgoEndEnvelopePayloadId, typeof(WgoEndEnvelopeBody));

        private bool IsCurrentCapture(CaptureState capture)
        {
            if (capture == null || !ReferenceEquals(activeCapture, capture) ||
                capture.Context == null || !capture.Context.IsCurrent()) return false;
            return capture.Context.Registry == null ||
                capture.Context.Registry.IsCurrentRevision(capture.RegistryRevision);
        }

        private bool IsCurrentApply(ApplyState apply) => apply != null &&
            ReferenceEquals(activeApply, apply) && apply.Context != null && apply.Context.IsCurrent() &&
            IsOriginLifetimeCurrent(apply.Snapshot.OriginSteamId, apply.OriginLifetime);

        private bool IsAuthorizedCapture(CaptureState capture) =>
            IsCurrentCapture(capture) && capture.Context.Authorize() && IsCurrentCapture(capture);

        private bool IsAuthorizedApply(ApplyState apply) =>
            IsCurrentApply(apply) && apply.Context.Authorize() && IsCurrentApply(apply);

        private void DiscardCapture(CaptureState capture)
        {
            if (capture != null && ReferenceEquals(activeCapture, capture))
                activeCapture = null;
        }

        private void ReleaseCapture(CaptureState capture)
        {
            if (capture != null && ReferenceEquals(activeCapture, capture))
                activeCapture = null;
        }

        private void DiscardApply(ApplyState apply)
        {
            if (apply != null && ReferenceEquals(activeApply, apply))
                activeApply = null;
        }

        private void EnsureSequenceSession(ActorOperationSessionBinding session,
            ulong worldGenerationId)
        {
            if (SameSession(retainedSequenceSession, session) &&
                retainedSequenceGeneration == worldGenerationId) return;
            retainedSequenceSession = session;
            retainedSequenceGeneration = worldGenerationId;
            sequencerByOrigin.Clear();
            completedTransferIds.Clear();
            completedTransferOrder.Clear();
            pendingReceives.Clear();
            pendingTransferTracker.Clear();
            // The counters restart with the session tuple, so neither a queued
            // snapshot nor the sequence the divergence latch waits for carries over.
            ClearPendingSnapshots();
            needsAuthoritativeFull = false;
            needsAuthoritativeFullAfterSequence = 0U;
            nextSequence = 0;
            lastFullBroadcastSequence = 0U;
            nextTransferId = 0UL;
            removalLedger.Clear();
            removalStamps.Clear();
            ClearIncarnations();
            lastIncarnation = BaseIncarnation;
        }

        private void EnsureWorldContext(WgoSnapshotContext context)
        {
            EnsureRecentDestroyWorldIdentity(context);
            if (retainedWorldContext != null && retainedWorldContext.Matches(context)) return;
            retainedWorldContext = context;
            authoritativeFingerprints.Clear();
            hasAuthoritativeBaseline = false;
            MarkLastSentFingerprintUnknown();
            pendingReceives.Clear();
            pendingTransferTracker.Clear();
            // Queued snapshots describe the replaced world. The divergence latch
            // stays: a re-captured context is not evidence of a newer full snapshot.
            ClearPendingSnapshots();
        }

        private void EnsureRecentDestroyWorldIdentity(WgoSnapshotContext context)
        {
            RecentDestroyWorldIdentity previous = recentDestroyWorldIdentity;
            if (previous == null && retainedWorldContext != null)
                previous = RecentDestroyWorldIdentity.FromContext(retainedWorldContext);
            if (previous != null && !previous.Matches(context))
                ClearRecentDestroys();
            recentDestroyWorldIdentity = RecentDestroyWorldIdentity.FromContext(context);
        }

        // A query, not a reservation: a sequence at or below the origin's applied cursor is stale.
        private bool IsStaleSnapshotSequence(WgoStateSnapshot snapshot)
        {
            if (snapshot == null) return true;
            EpochDeltaSequencer<WgoStateSnapshot> sequencer;
            return sequencerByOrigin.TryGetValue(snapshot.OriginSteamId, out sequencer) &&
                sequencer.HasAppliedRevision && snapshot.Sequence <= sequencer.AppliedRevision;
        }

        // Reserves the origin's sequence when an apply starts, and refuses a stale or duplicate
        // one. The sequencer admits the sequence only as a release, and the release is applied at
        // once, so the cursor moves to it in the same step. Everything the sequencer cannot
        // express stays here: the queue and its supersession, the overflow and its divergence
        // flag, and the flag's clearing rule (a full snapshot strictly newer than every drop).
        // The sequencer's own overflow is never used. Its drop-all state would stop releasing
        // later snapshots, while today those keep applying after an overflow.
        private bool TryReserveSnapshotSequence(WgoStateSnapshot snapshot)
        {
            if (snapshot == null) return false;
            EpochDeltaSequencer<WgoStateSnapshot> sequencer = OriginSequencer(snapshot.OriginSteamId);
            return sequencer != null &&
                sequencer.Admit(ScopeEpoch(), snapshot.Sequence, 0UL, 0, snapshot) == DeltaAdmission.ApplyNow &&
                sequencer.MarkApplied(snapshot.Sequence);
        }

        // The epoch of the receive scope: the session epoch and the world generation the
        // sequence stream was reset for. An unset session yields an invalid epoch, which refuses.
        private ReplicationEpoch ScopeEpoch()
        {
            if (retainedSequenceSession == null) return default(ReplicationEpoch);
            return new ReplicationEpoch(retainedSequenceSession.Epoch, retainedSequenceGeneration, 0UL);
        }

        // The origin's sequencer, created when its first snapshot reserves a sequence. The cursor
        // starts at revision zero, which the decoder never admits (it refuses sequence zero), so
        // the first reservation is the first real sequence. The sequencer is cleared with the
        // scope (EnsureSequenceSession) and when the origin is released.
        private EpochDeltaSequencer<WgoStateSnapshot> OriginSequencer(ulong originSteamId)
        {
            if (originSteamId == 0UL) return null;
            if (sequencerByOrigin.TryGetValue(originSteamId, out EpochDeltaSequencer<WgoStateSnapshot> existing))
                return existing;

            ReplicationEpoch epoch = ScopeEpoch();
            var created = new EpochDeltaSequencer<WgoStateSnapshot>(MaxQueuedSnapshots, MaxQueuedSnapshotBytes, false);
            if (!created.BeginBaseline(epoch, 0UL) || !created.CompleteBaseline(epoch, 0UL))
                return null;
            if (created.TryDequeueReplay(out _, out _) ||
                created.State != DeltaSequencerState.Live)
                return null;
            sequencerByOrigin[originSteamId] = created;
            return created;
        }

        private static bool SameSession(ActorOperationSessionBinding left, ActorOperationSessionBinding right) =>
            left != null && right != null && left.LobbyId == right.LobbyId &&
            left.HostSteamId == right.HostSteamId && left.LocalActorSteamId == right.LocalActorSteamId &&
            left.Epoch == right.Epoch && left.Role == right.Role;

        private static string CompletedTransferKey(ActorOperationSessionBinding session,
            ulong worldGenerationId, ulong senderSteamId, ulong transferId) =>
            session.LobbyId.ToString("X16", CultureInfo.InvariantCulture) + ":" +
            session.HostSteamId.ToString("X16", CultureInfo.InvariantCulture) + ":" +
            session.Epoch.ToString("X16", CultureInfo.InvariantCulture) + ":" +
            worldGenerationId.ToString("X16", CultureInfo.InvariantCulture) + ":" +
            senderSteamId.ToString("X16", CultureInfo.InvariantCulture) + ":" +
            transferId.ToString("X16", CultureInfo.InvariantCulture);

        private bool IsCompletedTransfer(ActorOperationSessionBinding session,
            ulong worldGenerationId, ulong senderSteamId, ulong transferId) =>
            completedTransferIds.Contains(CompletedTransferKey(session, worldGenerationId,
                senderSteamId, transferId));

        private void RememberCompletedTransfer(ActorOperationSessionBinding session,
            ulong worldGenerationId, ulong senderSteamId, ulong transferId)
        {
            string key = CompletedTransferKey(session, worldGenerationId,
                senderSteamId, transferId);
            if (!completedTransferIds.Add(key)) return;
            completedTransferOrder.Enqueue(key);
            while (completedTransferOrder.Count > 512)
                completedTransferIds.Remove(completedTransferOrder.Dequeue());
        }

        private sealed class WgoStateSnapshot
        {
            public byte Version;
            public ulong OriginSteamId;
            public uint Sequence;
            public bool IsFull;
            public bool HasChanges;
            public List<WgoStateEntry> Entries;
            public List<WgoRemovedKey> RemovedKeys;
            public Dictionary<string, ulong> CompleteFingerprints;
            public ulong CompleteFingerprint;
            public ulong LobbyId;
            public ulong HostSteamId;
            public ulong SessionEpoch;
            public int EntryCount;
            public int RemovedCount;
        }

        private sealed class WgoStateEntry
        {
            public string Key;
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public Vector3 Position;
            public string WgoJson;
            public ulong Fingerprint;
            public uint Incarnation;
        }

        private sealed class WgoRemovedKey
        {
            public string Key;
            public uint Revision;
            public uint Incarnation;
        }

        private sealed class WgoEnvelopeHeader
        {
            public byte Version;
            public ulong LobbyId;
            public ulong HostSteamId;
            public ulong SessionEpoch;
            public byte Kind;
        }

        private sealed class WgoSnapshotEnvelopeBody
        {
            public int SnapshotLength;
            public byte[] SnapshotBytes;
        }

        private sealed class WgoBeginEnvelopeBody
        {
            public ulong OriginSteamId;
            public ulong TransferId;
            public int TotalBytes;
            public int ChunkSize;
            public int TotalChunks;
        }

        private sealed class WgoChunkEnvelopeBody
        {
            public ulong TransferId;
            public int ChunkIndex;
            public int PayloadLength;
            public byte[] PayloadBytes;
        }

        private sealed class WgoEndEnvelopeBody
        {
            public ulong TransferId;
        }
    }
}
