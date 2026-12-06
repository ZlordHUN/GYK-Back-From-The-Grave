using System;
using TechSnapshotCodec = GraveyardKeeperCoop.Multiplayer.TechSnapshotCodec;
using TechSync = GraveyardKeeperCoop.Multiplayer.TechSync;
using WorkerRegistryCodec = GraveyardKeeperCoop.Multiplayer.WorkerRegistryCodec;
using WorkerSync = GraveyardKeeperCoop.Multiplayer.WorkerSync;
using System.Collections.Generic;
using System.Diagnostics;
using GraveyardKeeperCoop.LocalCoop;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Manages Steam P2P (peer-to-peer) messaging for custom game events.
    /// Uses binary protocol for efficient message encoding.
    /// </summary>
    public partial class SteamP2PManager
    {
        private sealed class LiveWgoTransformReceiveProof
        {
            internal SteamP2PManager Manager;
            internal ActorOperationSessionBinding Session;
            internal ActorOperationSessionBinding WorldSession;
            internal WorldEntryLoadAttempt EntryAttempt;
            internal WorldEntryLoadAttempt WorldAttempt;
            internal IWorldGenerationNativeRootProof Roots;
            internal SteamLobbyManager Lobby;
            internal ReliableTransport Transport;
            internal CSteamID Sender;
            internal ulong Generation;
            internal ulong SenderNonce;
            internal object PeerLifetime;
        }

        private struct DeferredNpcVisualPacket
        {
            public CSteamID Sender;
            public byte[] Data;
        }

        private const int MaxUnreliablePacketBytes = 1100;
        private const int MaxPacketsProcessedPerFrame = 64;
        // A packet flood must not monopolize the Unity main thread. Reliable frames
        // remain queued/retransmitted, while obsolete unreliable state can be superseded.
        private const int MaxPacketProcessingMilliseconds = 4;
        private const int MaxDeferredNpcVisualPackets = 512;
        private const int MaxDeferredNpcVisualsPerFrame = 8;
        private const int MaxDeferredNpcVisualProcessingMilliseconds = 4;
        private const int MaxLobbyLaneMessageBytes = 256 * 1024;
        private const int MaxLobbyKickReasonCharacters = 256;
        // Throttle key for save-lane rejections. It is not an assigned opcode value,
        // and a binary packet carrying it is refused before any handler, so the lane
        // never shares an entry with a faulting packet.
        private const byte SaveLaneThrottleKey = (byte)'S';
        private const float PreLobbyAdmissionSeconds = 120f;
        private const float SendFailureWarningIntervalSeconds = 2f;
        private const float OversizedUnreliableWarningIntervalSeconds = 2f;
        private const float ReceiveTelemetryIntervalSeconds = 5f;
        internal const uint DialogueMenuLifetimeMagic = 0x314D4C44U;
        internal const ulong MaximumDialogueMenuGeneration =
            0x7FFFFFFFFFFFFFFFUL;

        private static SteamP2PManager _instance;
        internal static SteamP2PManager ExistingInstance => _instance;
        public static SteamP2PManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new SteamP2PManager();
                }
                return _instance;
            }
        }

        // Steam callbacks
        private Callback<P2PSessionRequest_t> p2pSessionRequestCallback;
        private Callback<P2PSessionConnectFail_t> p2pSessionConnectFailCallback;

        public ReliableTransport Reliable { get; private set; }

        private readonly Dictionary<ulong, float> lastPacketRealtimeFrom = new Dictionary<ulong, float>();
        private readonly HashSet<ulong> sessionPeers = new HashSet<ulong>();
        // Exactly-once session release per lobby membership: a visible leave and a
        // silent liveness loss both route through OnPeerLeftLobby.
        private readonly Multiplayer.PeerReleaseLedger peerReleases =
            new Multiplayer.PeerReleaseLedger();
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private byte[] receiveBuffer = new byte[2048];
        private bool ownsRunInBackground;
        private bool previousRunInBackground;
        private CSteamID actorOperationSessionLobbyID = CSteamID.Nil;

        // Events for game state
        public event Action<CSteamID, WorldEntryLoadAttempt> OnGameStartReceived;
        public event Action<CSteamID, StateReceiverReady> OnStateReceiverReadyReceived;
        public event Action<CSteamID, WorldEntryLoadAttempt> OnPlayerReadyToPlay;
        public event Action<CSteamID, WorldEntryLoadAttempt, WorldEntryBarrierPhase> OnWorldEntryBarrier;

        // Events for player sync
        internal event Action<CSteamID, PlayerMovementMessage> OnRemotePlayerMovement;
        public event Action<CSteamID, byte[]> OnPlayerParityReceived;
        public event Action<CSteamID, byte[]> OnPlayerVisualSyncReceived;

        // Events for game sync
        internal event Action<CSteamID, TimeSyncMessage> OnTimeSyncReceived;
        public event Action<CSteamID, long, uint, ulong> OnWGODestroyReceived;
        public event Action<CSteamID, byte[]> OnWeatherSyncReceived;
        public event Action<CSteamID, byte[]> OnInventorySyncReceived;
        public event Action<CSteamID, byte[]> OnWGOStateSyncReceived;

        public event Action<CSteamID, byte[]> OnCraftSyncReceived;

        public event Action<CSteamID, byte[]> OnTechSyncReceived;

        public event Action<CSteamID, byte[]> OnQuestSyncReceived;

        public event Action<CSteamID, byte[]> OnZoneNavSyncReceived;

        public event Action<CSteamID, byte[]> OnCombatSyncReceived;

        public event Action<CSteamID, byte[]> OnPlayerParamSyncReceived;

        public event Action<CSteamID, byte[]> OnSpawnSyncReceived;

        public event Action<CSteamID, byte[]> OnDungeonSyncReceived;
        public event Action<CSteamID, byte[]> OnDungeonEntryReceived;

        public event Action<CSteamID, byte[]> OnWorkerSyncReceived;

        public event Action<CSteamID, byte[]> OnFishingSyncReceived;
        public event Action<CSteamID, byte[]> OnFishingPresentationReceived;

        public event Action<CSteamID, byte[]> OnDLCSyncReceived;
        public event Action<CSteamID, byte[], WorldGenerationEnvelope> OnWGOTransformSyncReceived;
        public event Action<CSteamID, byte[]> OnInteractionRequestReceived;
        public event Action<CSteamID, byte[]> OnInteractionZeroHpReceived;
        public event Action<CSteamID, byte[]> OnNpcVisualSyncReceived;
        public event Action<CSteamID, byte[]> OnWorkIndicatorSyncReceived;

        // Events for dialogue
        public event Action<CSteamID, Op, MsgReader> OnDialogueMessage;

        // Events for chat
        public event Action<CSteamID, string> OnChatMessageReceived;

        // Events for cosmetics
        public event Action<CSteamID, byte[]> OnCosmeticsReceived;
        public event Action<CSteamID> OnCosmeticsRequested;

        // Events for cutscene/FlowScript sync
        // Args: sender, script, origin, facing, zone, the sender's run number, whether the start was sent to a late joiner.
        public event Action<CSteamID, string, Vector3, byte, string, uint, bool> OnCutsceneSyncReceived;
        // Args: sender, script, origin, zone, the run number of the start this finish belongs to.
        public event Action<CSteamID, string, Vector3, string, uint> OnCutsceneCompleteReceived;
        public event Action<CSteamID, CutsceneCameraState> OnCutsceneCameraReceived;

        /// <summary>
        /// Fired when the remote player asks us to walk our local player to a position next to them.
        /// Args: senderID, target world position (where the digger is), facing direction (Direction enum byte).
        /// </summary>
        public event Action<CSteamID, Vector3, byte> OnCutsceneWalkToReceived;

        /// <summary>
        /// Fired when the remote player interacted with an NPC (donkey, Gerry, etc.) so we can
        /// replay the same interaction locally and keep both save states in sync.
        /// Args: senderID, NPC custom_tag (may be ""), NPC obj_id, NPC world position,
        /// origin zone id, whether scope metadata was present, interaction owner.
        /// </summary>
        public event Action<CSteamID, string, string, Vector3, string, bool, CSteamID> OnNpcInteractionReceived;
        public event Action<CSteamID, string, string> OnNpcInteractionCompleteReceived;

        /// <summary>
        /// Fired on the HOST when a client asks for the save slot list.
        /// Args: requesting client's steamID.
        /// </summary>
        public event Action<CSteamID> OnHostSaveListRequested;

        /// <summary>
        /// Fired on the CLIENT when the host sends their save slot list.
        /// Args: host steamID, list of save entries, and active filename.
        /// The active filename is null when the host has made no selection and
        /// empty only when the host explicitly selected New Game.
        /// </summary>
        public event Action<CSteamID, System.Collections.Generic.List<HostSaveEntryWire>, string> OnHostSaveListReceived;

        /// <summary>
        /// Fired on the CLIENT when the host picks a different save slot.
        /// Args: host steamID, selected filename_no_extension (or "" for New Game).
        /// </summary>
        public event Action<CSteamID, string> OnHostSaveSelectedReceived;

        // Intro skip sync
        public event Action<CSteamID> OnSkipIntroReceived;
        public event Action<CSteamID, IntroSkipPhase, CSteamID, uint, float> OnIntroSkipStateReceived;

        // Lobby control
        public event Action<CSteamID, string> OnLobbyKickReceived;

        // Ping measurement
        public event Action<CSteamID, int> OnPingResult; // steamID, ping in ms
        private readonly System.Collections.Generic.Dictionary<ulong, float> _pendingPings = new System.Collections.Generic.Dictionary<ulong, float>();
        // The one pre-lobby lookup of a host's lobby (Steam Rich Presence join).
        private readonly LobbyLookupCorrelator lobbyLookup = new LobbyLookupCorrelator();
        private readonly Dictionary<ulong, float> preLobbyAdmissionUntil = new Dictionary<ulong, float>();
        private readonly HashSet<ulong> loggedUnvalidatedPeerPackets =
            new HashSet<ulong>();
        private readonly ReceiveFaultThrottle receiveFaults =
            new ReceiveFaultThrottle(
                ReceiveFaultThrottle.DefaultMaxEntries,
                ReceiveFaultThrottle.DefaultIntervalSeconds);
        // Per-sender, per-opcode token buckets for the metered opcodes of
        // OperationRatePolicy, in one table for lobby members and one for senders
        // outside the lobby, so outsiders can never take room from a member.
        // Forgotten with a released peer, reported and cleared at both session
        // boundaries.
        private readonly OperationRateTables operationRates = new OperationRateTables();
        private readonly Queue<DeferredNpcVisualPacket> deferredNpcVisualPackets =
            new Queue<DeferredNpcVisualPacket>();
        private readonly Dictionary<ulong, float> nextSendFailureWarningAt = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, int> suppressedSendFailureWarnings = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, float> nextOversizedUnreliableWarningAt = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, int> suppressedOversizedUnreliableWarnings = new Dictionary<ulong, int>();
        private int reliableDroppedPackets;
        private float nextReliableQueueFullWarningAt;
        private int suppressedReliableQueueFullWarnings;

        private float packetStatsWindowStart;
        private int sentPacketsInWindow;
        private int receivedPacketsInWindow;
        private int sentBytesInWindow;
        private int receivedBytesInWindow;
        private int packetsSentPerSecond;
        private int packetsReceivedPerSecond;
        private int bytesSentPerSecond;
        private int bytesReceivedPerSecond;
        private long totalPacketsSent;
        private long totalPacketsReceived;
        private long totalBytesSent;
        private long totalBytesReceived;
        private string lastNetworkError = string.Empty;
        private float lastNetworkErrorAt;

        // Low-overhead receive telemetry. The raw Steam queue contains RNET frames,
        // while application messages may be delivered after channel reassembly, so
        // track both layers. This is reported only when the per-frame receive budget
        // leaves packets queued.
        private readonly int[] receivedAppOps = new int[256];
        private readonly long[] receivedAppOpTicks = new long[256];
        private readonly long[] receivedAppOpBytes = new long[256];
        private float receiveTelemetryWindowStart;
        private int receiveWirePackets;
        private long receiveWireBytes;
        private int receiveRnetDataFrames;
        private int receiveRnetAckFrames;
        private int receiveBudgetLimitedFrames;
        private int maxPacketsProcessedInFrame;
        private int timeSyncsQueued;
        private int timeSyncsApplied;
        private int timeSyncsCoalesced;
        private float maxTimeSyncManagedAgeMilliseconds;
        private int npcVisualsDeferred;
        private int npcVisualsApplied;
        private int npcVisualsDropped;
        private int maxDeferredNpcVisualDepth;

        public int ReliableQueueLength => queuedReliablePacketCount;
        public int ReliableDroppedPackets => reliableDroppedPackets;
        public int PacketsSentPerSecond { get { UpdatePacketStatsWindow(); return packetsSentPerSecond; } }
        public int PacketsReceivedPerSecond { get { UpdatePacketStatsWindow(); return packetsReceivedPerSecond; } }
        public int BytesSentPerSecond { get { UpdatePacketStatsWindow(); return bytesSentPerSecond; } }
        public int BytesReceivedPerSecond { get { UpdatePacketStatsWindow(); return bytesReceivedPerSecond; } }
        public long TotalPacketsSent => totalPacketsSent;
        public long TotalPacketsReceived => totalPacketsReceived;
        public long TotalBytesSent => totalBytesSent;
        public long TotalBytesReceived => totalBytesReceived;
        public string LastNetworkError => lastNetworkError;
        public float LastNetworkErrorAt => lastNetworkErrorAt;

        private SteamP2PManager()
        {
            DungeonEntryRelay.Install(DungeonEntrySync.Instance);
            CoopMod.Logger.LogInfo("[P2P] ========== SteamP2PManager() CONSTRUCTOR ==========");
            CoopMod.Logger.LogInfo($"[P2P] SteamManager.Initialized = {SteamManager.Initialized}");

            if (!SteamManager.Initialized)
            {
                CoopMod.Logger.LogError("[P2P] Steam is not initialized! Cannot set up P2P manager.");
                return;
            }

            p2pSessionRequestCallback = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            p2pSessionConnectFailCallback = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);
            Reliable = new ReliableTransport(this);
            // Every world envelope names this player's incarnation by the
            // transport's current nonce.
            WorldEnvelopeNonceSource = () => Reliable?.LocalNonce ?? 0UL;
            CoopMod.Logger.LogInfo("[P2P] ✓ SteamP2PManager initialized with binary protocol");
            CoopMod.Logger.LogInfo("[OperationRates] " + OperationRatePolicy.DescribeCoverage());
            // Every native save decode announces a loading hold to the members
            // this player probes natively, before the decode can block it.
            Multiplayer.Persistence.NativeSaveDecodePermit.BeforeNativeDecode = DeclareLoadingHoldIfCreated;
        }

        /// <summary>
        /// Call this every frame to process incoming P2P messages
        /// </summary>
        public void Update()
        {
            if (deferredInviteNotification != null && SteamLobbyManager.IsInviteUiReady())
            {
                Action show = deferredInviteNotification;
                deferredInviteNotification = null;
                try { show(); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError($"[P2P] Could not show the held invite: {ex.Message}");
                }
            }
            if (inviteHeldForJoinScreen != null)
                PresentInviteHeldForJoinScreen();

            Multiplayer.ManualSaveIndicatorSync.Update();

            if (!SteamManager.Initialized)
                return;

            TickRunningGameJoins();
            ExpireLobbyLookup();
            ReleaseDueFaultPackets();

            DrainReliableQueue();
            long transportStartedAt = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            long transportPartAt = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            Reliable?.Tick();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("P2P.Transport.Reliable", transportPartAt);
            transportPartAt = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            RetryZoneNavEventOutbox();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("P2P.Transport.ZoneNavOutbox", transportPartAt);
            transportPartAt = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            TickHostCommandClient();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("P2P.Transport.HostCommands", transportPartAt);
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("P2P.Transport", transportStartedAt);
            UpdatePacketStatsWindow();
            UpdateNetworkTraffic();

            uint msgSize;
            int processed = 0;
            long receiveStartedAt = Stopwatch.GetTimestamp();
            while (processed < MaxPacketsProcessedPerFrame &&
                   (processed == 0 ||
                    ElapsedMilliseconds(receiveStartedAt) < MaxPacketProcessingMilliseconds) &&
                   SteamNetworking.IsP2PPacketAvailable(out msgSize, 0))
            {
                if (msgSize > int.MaxValue)
                {
                    SetLastNetworkError($"Incoming P2P packet is too large ({msgSize} bytes)");
                    CoopMod.Logger.LogError($"[P2P] Incoming packet is too large: {msgSize} bytes");
                    break;
                }

                EnsureReceiveBuffer((int)msgSize);
                CSteamID senderID;
                uint bytesRead;

                if (SteamNetworking.ReadP2PPacket(
                    receiveBuffer,
                    (uint)receiveBuffer.Length,
                    out bytesRead,
                    out senderID,
                    0))
                {
                    RecordPacketReceived((int)bytesRead);
                    RecordWireReceived(senderID, receiveBuffer, (int)bytesRead, 0);
                    RecordIncomingWirePacket(receiveBuffer, (int)bytesRead);
                    lastPacketRealtimeFrom[senderID.m_SteamID] = Time.realtimeSinceStartup;
                    HandleIncomingPacketContained(senderID, receiveBuffer, (int)bytesRead);
                }
                else
                {
                    SetLastNetworkError("Failed to read P2P packet");
                    CoopMod.Logger.LogError("[P2P] Failed to read P2P packet!");
                }
                processed++;
            }
            if (processed > maxPacketsProcessedInFrame)
                maxPacketsProcessedInFrame = processed;

            bool processingLimitReached =
                processed >= MaxPacketsProcessedPerFrame ||
                (processed > 0 &&
                 ElapsedMilliseconds(receiveStartedAt) >= MaxPacketProcessingMilliseconds);
            if (processingLimitReached &&
                SteamNetworking.IsP2PPacketAvailable(out uint pendingPacketSize, 0))
            {
                receiveBudgetLimitedFrames++;
            }

            try
            {
                PumpCheckpointTransferRuntime();
                SaveTransferManager.PumpCheckpointTransferCleanup();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CheckpointTransfer] Main-thread pump failed safely: " + ex.Message);
            }

            try
            {
                PumpNativeBootstrapEnrollment();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[NativeBootstrapEnrollment] Main-thread pump failed safely: " + ex.Message);
            }

            try
            {
                PumpMultiplayerSave();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[MultiplayerSave] Main-thread pump failed safely: " + ex.Message);
            }

            // Time is authoritative control state, whereas routine NPC visual packets
            // are lossy snapshots. Apply the newest clock before spending this frame's
            // visual budget so a visual flood cannot freeze the client's clock/lighting.
            long rawReceiveTicks = Stopwatch.GetTimestamp() - receiveStartedAt;
            long deferredReceiveStartedAt = Stopwatch.GetTimestamp();
            FlushPendingTimeSync();
            DrainDeferredNpcVisualPackets();
            long deferredReceiveTicks =
                Stopwatch.GetTimestamp() - deferredReceiveStartedAt;
            if (GraveyardKeeperCoop.Utils.FrameProfiler.Enabled)
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "P2P.Receive.Raw",
                    rawReceiveTicks);
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "P2P.Receive.Deferred",
                    deferredReceiveTicks);
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "P2P.Receive",
                    rawReceiveTicks + deferredReceiveTicks);
            }
            // A committed channel's keepalive makes silence measurable, so liveness is
            // judged after the receive drain has recorded this frame's evidence.
            TickPeerLiveness();
            TickClientLogRelay();
            MaybeReportReceiveTelemetry();
        }

        partial void FlushReliableAfterGameStart()
        {
            try { Reliable?.Tick(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[P2P] Immediate game-start flush failed: " + ex.Message);
            }
        }

        private static long ElapsedMilliseconds(long startedAt)
        {
            return (Stopwatch.GetTimestamp() - startedAt) * 1000L / Stopwatch.Frequency;
        }

        private void EnsureReceiveBuffer(int requiredBytes)
        {
            if (receiveBuffer.Length >= requiredBytes)
                return;

            int size = receiveBuffer.Length;
            while (size < requiredBytes && size <= int.MaxValue / 2)
                size *= 2;
            if (size < requiredBytes)
                size = requiredBytes;
            receiveBuffer = new byte[size];
        }

        #region Send Methods

        public bool SendCompatibilityHello(CSteamID hostID)
        {
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            if (hostID == CSteamID.Nil || lobbyManager == null ||
                lobbyManager.IsHost || !IsCurrentLobbyMember(hostID) ||
                !IsExactCurrentLobbyOwner(hostID))
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.Hello))
            {
                writer.Write(PluginInfo.PLUGIN_VERSION ?? string.Empty);
                writer.Write(CoopProtocol.Revision);
                // The host validates the installed game build alongside the
                // product and protocol, so a build mismatch is rejected before
                // any save transfer or gameplay traffic.
                writer.Write(SteamLobbyManager.LocalGameBuildToken);
                // The host validates the shared session configuration with it, so
                // a peer whose settings would diverge is rejected before any save
                // transfer or gameplay traffic.
                writer.Write(SteamLobbyManager.LocalAuthorityConfigToken);
                // Admission precedes RNET capability. This exact-owner Hello is
                // the deliberate native-direct exception to SendBinary's closed
                // application gate so the host can validate this client first.
                return SendBinaryImmediate(
                    hostID,
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable,
                    0);
            }
        }

        private bool IsCurrentLobbyOutboundPacketAllowed(
            CSteamID recipientID,
            byte[] data,
            bool currentLobbyMember)
        {
            bool isLobbyKick = data != null && data.Length > 0 &&
                               data[0] == (byte)Op.LobbyKick;
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            bool localIsExactOwner = lobbyManager?.IsHost == true &&
                                     IsExactCurrentLobbyOwner(
                                         SteamUser.GetSteamID());
            if (isLobbyKick && !localIsExactOwner)
                return false;
            if (!currentLobbyMember)
                return true;
            if (lobbyManager != null &&
                lobbyManager.IsPeerCompatibilityValidated(recipientID))
            {
                return true;
            }

            // A host must be able to tell an incompatible current member to
            // leave without first granting it application admission.
            return isLobbyKick && localIsExactOwner;
        }

        private bool SendReliableWithBackpressure(CSteamID recipientID,
            byte[] data, int channel) =>
            SendReliableWithBackpressure(recipientID, data, channel, null);

        private bool SendReliableWithBackpressure(CSteamID recipientID,
            byte[] data, int channel, Func<bool> isStillCurrent)
            => SendReliableWithBackpressure(recipientID, data, channel,
                isStillCurrent, null);

        private bool SendReliableWithBackpressure(CSteamID recipientID,
            byte[] data, int channel, Func<bool> isStillCurrent,
            Func<bool> isAdmissionCurrent)
        {
            if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;
            ResetReliableRateWindowIfNeeded();
            bool currentLobbyMember = IsCurrentLobbyMember(recipientID);
            if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;
            if (!currentLobbyMember)
            {
                if (reliableSentThisWindow >= MaxReliableSendsPerSecond)
                    return false;
                bool direct = SendBinaryImmediate(recipientID, data,
                    EP2PSend.k_EP2PSendReliable, channel,
                    isStillCurrent: isStillCurrent,
                    isAdmissionCurrent: isAdmissionCurrent);
                if (direct) reliableSentThisWindow++;
                return direct;
            }

            if (data != null && data.Length >
                    WorldApplicationTransportLimits.MaxNativeReliablePacketBytes)
            {
                if (!IsPreparedWorldApplicationPayloadCurrent(data) ||
                    !IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                    return false;
                return EnqueueReliable(recipientID, data, channel,
                    isStillCurrent, isAdmissionCurrent);
            }

            if (queuedReliablePacketCount == 0 &&
                reliableSentThisWindow < MaxReliableSendsPerSecond)
            {
                if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                    return false;
                bool sent = SendBinaryImmediate(recipientID, data,
                    EP2PSend.k_EP2PSendReliable, channel,
                    isStillCurrent: isStillCurrent,
                    isAdmissionCurrent: isAdmissionCurrent);
                if (sent)
                {
                    reliableSentThisWindow++;
                    return true;
                }
                return IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent) &&
                    EnqueueReliable(recipientID, data, channel, isStillCurrent,
                        isAdmissionCurrent);
            }

            return IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent) &&
                EnqueueReliable(recipientID, data, channel, isStillCurrent,
                    isAdmissionCurrent);
        }

        private void RecordSendFailure(CSteamID recipientID, byte[] data, EP2PSend sendType, int channel)
        {
            int byteCount = data?.Length ?? 0;
            ulong key = GetSendWarningKey(recipientID, data, channel);
            float now = Time.realtimeSinceStartup;

            if (!nextSendFailureWarningAt.TryGetValue(key, out float nextWarningAt) || now >= nextWarningAt)
            {
                int suppressed = 0;
                suppressedSendFailureWarnings.TryGetValue(key, out suppressed);
                suppressedSendFailureWarnings[key] = 0;
                nextSendFailureWarningAt[key] = now + SendFailureWarningIntervalSeconds;

                string suffix = suppressed > 0 ? $", suppressed={suppressed}" : string.Empty;
                string packetName = DescribePacket(data);
                SetLastNetworkError($"Failed to send {packetName} ({byteCount} bytes, {sendType}, ch={channel}) to {recipientID}{suffix}");
                CoopMod.Logger.LogError($"[P2P] Failed to send {packetName} ({byteCount} bytes, {sendType}, ch={channel}) to {recipientID}{suffix}");
                return;
            }

            int count = 0;
            suppressedSendFailureWarnings.TryGetValue(key, out count);
            suppressedSendFailureWarnings[key] = count + 1;
        }

        private void RecordOversizedUnreliableFallback(CSteamID recipientID, byte[] data, EP2PSend sendType, int channel)
        {
            ulong key = GetSendWarningKey(recipientID, data, channel);
            float now = Time.realtimeSinceStartup;

            if (!nextOversizedUnreliableWarningAt.TryGetValue(key, out float nextWarningAt) || now >= nextWarningAt)
            {
                int suppressed = 0;
                suppressedOversizedUnreliableWarnings.TryGetValue(key, out suppressed);
                suppressedOversizedUnreliableWarnings[key] = 0;
                nextOversizedUnreliableWarningAt[key] = now + OversizedUnreliableWarningIntervalSeconds;

                string suffix = suppressed > 0 ? $", suppressed={suppressed}" : string.Empty;
                CoopMod.Logger.LogWarning(
                    $"[P2P] {DescribePacket(data)} is {data.Length} bytes, too large for {sendType} " +
                    $"(limit {MaxUnreliablePacketBytes}); sending reliable instead to {recipientID}, ch={channel}{suffix}");
                return;
            }

            int count = 0;
            suppressedOversizedUnreliableWarnings.TryGetValue(key, out count);
            suppressedOversizedUnreliableWarnings[key] = count + 1;
        }

        private static bool IsReliableSend(EP2PSend sendType)
        {
            return sendType == EP2PSend.k_EP2PSendReliable ||
                   sendType == EP2PSend.k_EP2PSendReliableWithBuffering;
        }

        private static bool IsUnreliableSend(EP2PSend sendType)
        {
            return sendType == EP2PSend.k_EP2PSendUnreliable;
        }

        private static ulong GetSendWarningKey(CSteamID recipientID, byte[] data, int channel)
        {
            ulong op = data != null && data.Length > 0 ? data[0] : 0UL;
            return recipientID.m_SteamID ^ ((ulong)(uint)channel << 48) ^ (op << 56);
        }

        private static string DescribePacket(byte[] data)
        {
            if (data != null && data.Length > 0 && Enum.IsDefined(typeof(Op), data[0]))
                return ((Op)data[0]).ToString();

            return "packet";
        }

        private void RecordPacketSent(int bytes)
        {
            UpdatePacketStatsWindow();
            sentPacketsInWindow++;
            sentBytesInWindow += Mathf.Max(0, bytes);
            totalPacketsSent++;
            totalBytesSent += Mathf.Max(0, bytes);
        }

        private void RecordPacketReceived(int bytes)
        {
            UpdatePacketStatsWindow();
            receivedPacketsInWindow++;
            receivedBytesInWindow += Mathf.Max(0, bytes);
            totalPacketsReceived++;
            totalBytesReceived += Mathf.Max(0, bytes);
        }

        private void UpdatePacketStatsWindow()
        {
            float now = Time.realtimeSinceStartup;
            if (packetStatsWindowStart <= 0f)
            {
                packetStatsWindowStart = now;
                return;
            }

            if (now - packetStatsWindowStart < 1f)
                return;

            packetsSentPerSecond = sentPacketsInWindow;
            packetsReceivedPerSecond = receivedPacketsInWindow;
            bytesSentPerSecond = sentBytesInWindow;
            bytesReceivedPerSecond = receivedBytesInWindow;

            sentPacketsInWindow = 0;
            receivedPacketsInWindow = 0;
            sentBytesInWindow = 0;
            receivedBytesInWindow = 0;
            packetStatsWindowStart = now;
        }

        private void SetLastNetworkError(string message)
        {
            lastNetworkError = message ?? string.Empty;
            lastNetworkErrorAt = Time.realtimeSinceStartup;
            NetworkDiagnostics.RecordError("P2P", lastNetworkError);
        }

        /// <summary>
        /// Legacy: Send a string P2P message (for backwards compatibility)
        /// </summary>
        public bool SendP2PMessage(CSteamID recipientID, string message, EP2PSend sendType = EP2PSend.k_EP2PSendReliable, int channel = 0)
        {
            byte[] data = Encoding.UTF8.GetBytes(message);
            return SendBinary(recipientID, data, sendType, channel);
        }

        internal bool SendRawDatagram(CSteamID recipientID, byte[] data,
            int trafficKind = -1, bool repeated = false, int faultOpcode = NetworkFaultPlan.NoOpcode)
        {
            if (peerReleases.IsReleased(recipientID.m_SteamID)) return false;
            if (IsCurrentLobbyMember(recipientID) &&
                !SteamLobbyManager.Instance.IsPeerCompatibilityValidated(
                    recipientID))
            {
                return false;
            }
            return SendBinaryImmediate(recipientID, data, EP2PSend.k_EP2PSendUnreliable, 0,
                trafficKind, repeated, faultOpcode);
        }

        internal bool SendNativeReliableFromTransport(CSteamID recipientID, byte[] data, int lane)
            => SendNativeReliableFromTransport(recipientID, data, lane,
                null, null);

        internal bool SendNativeReliableFromTransport(CSteamID recipientID,
            byte[] data, int lane, Func<bool> isStillCurrent,
            Func<bool> isAdmissionCurrent)
        {
            if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent) ||
                peerReleases.IsReleased(recipientID.m_SteamID)) return false;
            if (!SteamManager.Initialized || recipientID == CSteamID.Nil || data == null || data.Length == 0)
                return false;
            bool isMember = IsCurrentLobbyMember(recipientID);
            if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;
            if (isMember &&
                !SteamLobbyManager.Instance.IsPeerCompatibilityValidated(recipientID))
            {
                return false;
            }
            if (!IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;

            return SendReliableWithBackpressure(recipientID, data, lane,
                isStillCurrent, isAdmissionCurrent);
        }

        internal bool SendNativeReliableFromTransport(CSteamID recipientID,
            byte[] data, int lane, out bool permanentlyStale)
            => SendNativeReliableFromTransport(recipientID, data, lane,
                null, null, out permanentlyStale);

        internal bool SendNativeReliableFromTransport(CSteamID recipientID,
            byte[] data, int lane, Func<bool> isStillCurrent,
            Func<bool> isAdmissionCurrent, out bool permanentlyStale)
        {
            permanentlyStale = IsPermanentlyStaleWorldGenerationPacket(data);
            if (permanentlyStale) return false;
            bool accepted = SendNativeReliableFromTransport(recipientID,
                data, lane, isStillCurrent, isAdmissionCurrent);
            permanentlyStale = IsPermanentlyStaleWorldGenerationPacket(data);
            return accepted && !permanentlyStale;
        }

        internal void DispatchReassembledMessage(CSteamID senderID, byte[] data, int lane)
        {
            if (data == null || data.Length == 0 || peerReleases.IsReleased(senderID.m_SteamID))
                return;

            if (lane == 0)
            {
                if (!SteamLobbyManager.Instance.IsPeerCompatibilityValidated(senderID))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped RNET application message from " +
                        $"unvalidated lobby member {senderID}");
                    return;
                }
                if (!TryDeferNpcVisualPacket(senderID, data, data.Length))
                    DispatchApplicationMessage(senderID, data, data.Length);
                return;
            }

            if (lane != Multiplayer.LobbyChatSync.CHAT_CHANNEL ||
                data.Length > MaxLobbyLaneMessageBytes ||
                !IsCurrentLobbyMember(senderID) ||
                !SteamLobbyManager.Instance.IsPeerCompatibilityValidated(senderID))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped invalid RNET lobby-lane message from {senderID} (lane={lane}, bytes={data.Length})");
                return;
            }

            DispatchLobbyLaneMessage(senderID, data, data.Length);
        }

        internal void DispatchNativeLobbyLaneMessage(CSteamID senderID, byte[] data, int length)
        {
            if (data == null || length <= 0 || length > data.Length || length > MaxLobbyLaneMessageBytes)
                return;
            if (peerReleases.IsReleased(senderID.m_SteamID))
                return;

            lastPacketRealtimeFrom[senderID.m_SteamID] = Time.realtimeSinceStartup;

            if (!IsCurrentLobbyMember(senderID) ||
                !SteamLobbyManager.Instance.IsPeerCompatibilityValidated(senderID))
            {
                if (ingressDropLog.ShouldLog(data[0], senderID.m_SteamID, Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning($"[P2P] Dropped native lobby-lane message from non-member {senderID}");
                return;
            }

            if (Reliable != null && !Reliable.AcceptNativeInbound(senderID))
                return;

            DispatchLobbyLaneMessage(senderID, data, length);
        }

        internal float GetLastPacketRealtimeFrom(CSteamID peer)
        {
            return lastPacketRealtimeFrom.TryGetValue(peer.m_SteamID, out float timestamp)
                ? timestamp
                : 0f;
        }

        internal bool IsCurrentLobbyMember(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return false;

            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            CSteamID lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil || lobbyManager?.IsInLobby != true)
                return false;

            return SteamFrameCache.IsLobbyMember(lobbyID, peer);
        }

        internal bool IsPeerReleased(CSteamID peer) =>
            peerReleases.IsReleased(peer.m_SteamID);

        internal static bool IsExactCurrentLobbyOwner(CSteamID peer)
        {
            if (peer == CSteamID.Nil || !SteamManager.Initialized)
                return false;

            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            CSteamID lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil || lobbyManager?.IsInLobby != true)
                return false;

            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyID);
            return owner != CSteamID.Nil && owner == peer;
        }

        internal CSteamID[] GetCurrentAdmittedRemotePeers()
        {
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            CSteamID lobbyID = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (!SteamManager.Initialized || lobbyID == CSteamID.Nil ||
                lobbyManager?.IsInLobby != true)
            {
                return new CSteamID[0];
            }

            CSteamID local = SteamUser.GetSteamID();
            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            var peers = new List<CSteamID>(Math.Max(0, memberCount - 1));
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID peer =
                    SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (peer == CSteamID.Nil || peer == local ||
                    peerReleases.IsReleased(peer.m_SteamID) ||
                    !lobbyManager.IsPeerCompatibilityValidated(peer))
                {
                    continue;
                }

                peers.Add(peer);
            }

            return peers.ToArray();
        }

        public bool BeginLobbySession(CSteamID lobbyID)
        {
            CSteamID localActor = SteamUser.GetSteamID();
            CSteamID lobbyOwner = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (!ActorOperationSession.TryGetCurrent(
                    lobbyID.m_SteamID,
                    localActor.m_SteamID,
                    lobbyOwner.m_SteamID,
                    out ActorOperationSessionBinding loadSession,
                    out ActorOperationSessionFailure actorSessionFailure))
            {
                CoopMod.Logger.LogError(
                    "[ActorSession] Refused P2P lobby startup: " +
                    ActorOperationSession.GetDiagnosticCode(
                        actorSessionFailure));
                return false;
            }
            if (!BeginWorldEntrySession(loadSession))
                return false;
            actorOperationSessionLobbyID = lobbyID;

            // If a stale transport scope survived an abnormal transition, settle
            // any local escrow against its still-current admission before the
            // resolver rotates that admission for the new lobby.
            Multiplayer.PlayerTradeManager trade =
                Multiplayer.PlayerTradeManager.Instance;
            if (trade != null && !trade.Shutdown())
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Refused lobby character-scope rotation " +
                    "because local trade escrow could not be settled");
                return false;
            }
            // Optimistic chest moves retain the current character admission too.
            // Settle them before rotating it, while rollback can still validate.
            Multiplayer.InventorySync.Instance?.DisableSync();
            if (!SteamIdCharacterResolver.TryBeginLocalSession(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure handleFailure))
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Could not begin the lobby character " +
                    $"scope: {handleFailure}");
                return false;
            }
            try
            {
                EnableBackgroundNetworkServicing();
                ClearReliableQueues();
                ReleaseAllPeerSessionRecords(
                    Multiplayer.PeerRecordReleaseReason.EpochChanged);
                // That sweep is meant for an earlier session's records, but it
                // also closes this client's host-command heads store and sender,
                // which lobby admission opened for this session just before.
                // Open them again for this session; without them every request
                // this player makes to the host (workstations, tech, trades) is
                // refused here as "the host command path is not open".
                if (loadSession.Role == ActorOperationSessionRole.Client)
                    BeginClientHostCommandPath(loadSession);
                ClearPriorityReceiveState();
                lastPacketRealtimeFrom.Clear();
                peerLiveness.Clear();
                nativeRouteHealth.Clear();
                ClearPresentationShadow("before this session");
                lastPeerLivenessTickAt = float.NaN;
                lobbyLookup.Cancel();
                preLobbyAdmissionUntil.Clear();
                loggedUnvalidatedPeerPackets.Clear();
                receiveFaults.Clear();
                ReportOperationRates("before this session");
                operationRates.Clear();
                _pendingPings.Clear();
                peerReleases.Clear();
                ClearSendWarningThrottles();
                Multiplayer.LobbyReadySystem.ResetReadyStates();
                ResetNetworkTraffic();
                AuthorityConfigSnapshot.TryReadFaultSettings(out NetworkFaultSettings faults, out _);
                BeginFaultInjection(faults, localActor.m_SteamID);
                Reliable?.BeginLobby(lobbyID);
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Lobby character scope setup failed: " +
                    ex.Message);
                ClearLobbySession();
                return false;
            }
        }

        /// <summary>
        /// Client: opens the host-command heads store and then the sender for
        /// this lobby session's binding, in the same order lobby admission
        /// opens them. Each Begin replaces an older or released one.
        /// </summary>
        private static void BeginClientHostCommandPath(ActorOperationSessionBinding session)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client)
                return;
            bool heads = Multiplayer.Operations.HostCommandHeadsStore.Begin(
                session.HostSteamId,
                session.LocalActorSteamId,
                session.Epoch,
                message => CoopMod.Logger.LogInfo(message));
            bool sender = heads && Multiplayer.Operations.HostCommandClientSender.Begin(
                message => CoopMod.Logger.LogInfo(message));
            CoopMod.Logger.LogInfo(sender
                ? "[HostCommandClient] Opened the path to the host for this session"
                : "[HostCommandClient] Could not open the path to the host for this session");
        }

        public void OnPeerEnteredLobby(CSteamID peer)
        {
            if (peer != CSteamID.Nil && peer != SteamUser.GetSteamID())
            {
                preLobbyAdmissionUntil.Remove(peer.m_SteamID);
                peerReleases.Arm(peer.m_SteamID);
                Traffic.RegisterPeer(peer.m_SteamID);
                Reliable?.OnPeerEntered(peer);
            }
        }

        /// <summary>
        /// Releases everything this peer owned in the session. Called when the lobby
        /// reports the peer leaving and when the liveness path declares it lost; the
        /// release ledger makes the pair exactly-once, so a peer that goes silent and
        /// later leaves visibly is not cleaned up twice.
        ///
        /// The peer-owned records released here belong to the admission the departure
        /// ends, which is the one current when this call starts. That is read before
        /// the revoke below, and the records of a newer admission of the same Steam ID
        /// are kept.
        /// </summary>
        public void OnPeerLeftLobby(CSteamID peer)
        {
            Multiplayer.PeerSessionKey admission = CaptureCurrentAdmission(peer);
            admittedLobbyPeers.Remove(peer.m_SteamID);
            // Every step below runs in its own try block, in this order: one step
            // that throws is logged and the steps after it still run, so a failing
            // feature hook cannot skip the revoke, the hub release or the P2P close.
            try { OnRunningJoinPeerLeft(peer); }
            catch (Exception ex) { LogLeaveStepFailure("RunningJoin", ex); }
            if (!peerReleases.TryBeginRelease(peer.m_SteamID,
                    CaptureReleaseMembershipProof()))
            {
                if (peerReleases.CapacityExhausted)
                {
                    CoopMod.Logger.LogError("[P2P] Cannot safely retain released-peer quarantine; ending lobby");
                    SteamLobbyManager.Instance?.LeaveLobby("peer_release_capacity_exhausted");
                }
                else
                {
                    CloseReopenedReleasedSession(peer);
                }
                return;
            }

            // This is the one release of the peer (PeerReleaseLedger). Departure custody
            // freezes what the host holds for the ending admission first: the steps below
            // drop the host's copy of the member's items and revoke the admission, and
            // the frozen custody is what keeps those items owed to the member.
            try { Multiplayer.DepartureCustodyRuntime.Freeze(admission); }
            catch (Exception ex) { LogLeaveStepFailure("DepartureCustody", ex); }
            // A start or an end the peer began and did not commit is withdrawn here
            // (decision Q5).
            try { Multiplayer.Operations.HostCommandComposition.AbortReleasedPeerQuests(peer.m_SteamID); }
            catch (Exception ex) { LogLeaveStepFailure("AbortReleasedPeerQuests", ex); }
            try { Multiplayer.SyncBehaviour.ForgetPeerSequences(peer.m_SteamID); }
            catch (Exception ex) { LogLeaveStepFailure("ForgetPeerSequences", ex); }
            try { RemoveZoneNavEventOutboxPeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("RemoveZoneNavEventOutboxPeer", ex); }
            try { RevokeWorldEntryAttemptForPeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("RevokeWorldEntryAttemptForPeer", ex); }
            // Revoke actor-bound continuations before feature cleanup can invoke
            // a delayed callback for the departed peer. This also has to run before
            // the hub release below: the hub's Steam-ID half runs only while the
            // peer holds no admission, which on a normal leave is true only
            // because of this revoke. A revoke that throws leaves the peer admitted,
            // and the hub then skips that half (the fail-closed answer, with a warning).
            try { SteamIdCharacterResolver.Revoke(peer); }
            catch (Exception ex) { LogLeaveStepFailure("RevokeActor", ex); }
            try { Multiplayer.ManualSaveIndicatorSync.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("ManualSaveIndicatorSync", ex); }
            try { OnMultiplayerSavePeerLeft(peer); }
            catch (Exception ex) { LogLeaveStepFailure("MultiplayerSave", ex); }
            try { Multiplayer.SaveTransferManager.OnPeerUnavailable(peer, "The host left during save transfer"); }
            catch (Exception ex) { LogLeaveStepFailure("SaveTransfer", ex); }
            try { Multiplayer.SpawnSync.Instance?.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("SpawnSync", ex); }
            try { Multiplayer.CraftSync.Instance?.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("CraftSync", ex); }
            try { Multiplayer.InventorySync.Instance?.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("InventorySync", ex); }
            try { Multiplayer.FishingPresentationSync.Instance?.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("FishingPresentationSync", ex); }
            try { Multiplayer.PlayerParitySync.Instance?.OnPeerLeftLobby(peer); }
            catch (Exception ex) { LogLeaveStepFailure("PlayerParitySync", ex); }
            try { Reliable?.RemovePeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("ReliableRemovePeer", ex); }
            try { operationRates.ForgetSender(peer.m_SteamID); }
            catch (Exception ex) { LogLeaveStepFailure("OperationRates", ex); }
            try { lastPacketRealtimeFrom.Remove(peer.m_SteamID); }
            catch (Exception ex) { LogLeaveStepFailure("LastPacketTime", ex); }
            try { ForgetPeerLiveness(peer); }
            catch (Exception ex) { LogLeaveStepFailure("PeerLiveness", ex); }
            // Already catches and logs its own faults.
            ReleasePeerSessionRecords(peer, admission);
            try { ForgetPresentationShadowPeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("ShadowForget", ex); }
            try { ReleasePeerBookkeeping(peer); }
            catch (Exception ex) { LogLeaveStepFailure("PeerBookkeeping", ex); }
            try { RemoveQueuedReliablePacketsFor(peer); }
            catch (Exception ex) { LogLeaveStepFailure("QueuedReliablePackets", ex); }
            try { DiscardFaultPackets(peer); }
            catch (Exception ex) { LogLeaveStepFailure("FaultPackets", ex); }
            try { RemoveDeferredNpcVisualPacketsFor(peer); }
            catch (Exception ex) { LogLeaveStepFailure("DeferredNpcVisualPackets", ex); }
            try { RemoveTimeSyncPeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("TimeSync", ex); }
            try { RemovePlayerMovementPeer(peer); }
            catch (Exception ex) { LogLeaveStepFailure("PlayerMovement", ex); }
            try
            {
                if (SteamManager.Initialized && peer != CSteamID.Nil)
                    SteamNetworking.CloseP2PSessionWithUser(peer);
            }
            catch (Exception ex) { LogLeaveStepFailure("CloseP2PSession", ex); }
            sessionPeers.Remove(peer.m_SteamID);
            admittedLobbyPeers.Remove(peer.m_SteamID);
            loggedUnvalidatedPeerPackets.Remove(peer.m_SteamID);
            Traffic.RemovePeer(peer.m_SteamID);
        }

        /// <summary>
        /// One step of a departure failed. The departure goes on with the next step;
        /// the log names the step and the exception type.
        /// </summary>
        private static void LogLeaveStepFailure(string step, Exception ex)
        {
            CoopMod.Logger.LogWarning(
                "[P2P] Leave step " + step + " failed: " + ex.GetType().Name);
        }

        /// <summary>
        /// A peer released earlier is not released again, but the host's kick may
        /// have reached it since (the one frame a released member may still be
        /// sent), and that send re-opened its Steam session and session
        /// membership. Close them again when the lobby reports it gone. A kick the
        /// developer fault plan still holds is dropped either way, so it is not
        /// sent to the departed user later.
        /// </summary>
        private void CloseReopenedReleasedSession(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;
            DiscardFaultPackets(peer);
            RemoveQueuedReliablePacketsFor(peer);
            if (!sessionPeers.Remove(peer.m_SteamID))
                return;
            if (SteamManager.Initialized)
                SteamNetworking.CloseP2PSessionWithUser(peer);
        }

        /// <summary>
        /// Releases every peer-owned store registered with the shared hub for
        /// one departed peer, bound to the admission the departure ends. The
        /// feature-specific releases above stay in place; this is the fan-out
        /// that reaches a store whose owner forgot its own departure call. A
        /// failing cleanup is logged and never stops the release path.
        ///
        /// The hub runs two halves. The admission the departure ended releases
        /// its own records and any older record of the same Steam ID, and a newer
        /// admission's records stay. Then each store is asked to release the peer
        /// by Steam ID, which is the only call that reaches a store that keeps
        /// no admission, so an ordinary leave and a silent loss both run it. The
        /// Steam-ID half is blind to the incarnation, so the hub asks whether the
        /// peer holds an admission before every store and stops at the first
        /// admission it finds. When it stopped for that reason, a warning says so
        /// and the records it did not reach are left for the stale sweeps to judge.
        /// </summary>
        private static void ReleasePeerSessionRecords(
            CSteamID peer, Multiplayer.PeerSessionKey admission)
        {
            if (peer == CSteamID.Nil)
                return;
            try
            {
                bool admittedAgain = false;
                Multiplayer.PeerSessionReleaseHub.Shared.ReleaseDepartedPeer(
                    peer.m_SteamID,
                    admission,
                    Multiplayer.PeerRecordReleaseReason.PeerLeft,
                    () =>
                    {
                        if (HasCurrentAdmission(peer))
                        {
                            admittedAgain = true;
                            return false;
                        }

                        return true;
                    });
                if (admittedAgain)
                {
                    CoopMod.Logger.LogWarning(
                        "[P2P] Peer record release by Steam ID skipped: the peer is " +
                        "admitted again");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[P2P] Peer record release failed: " + ex);
            }
        }

        /// <summary>
        /// The key of the admission the peer holds now, or the default key when it
        /// holds none. A key is copied identity; the caller still validates.
        /// </summary>
        private static Multiplayer.PeerSessionKey CaptureCurrentAdmission(CSteamID peer)
        {
            Multiplayer.PeerSessionKey key = default(Multiplayer.PeerSessionKey);
            if (peer == CSteamID.Nil ||
                !SteamIdCharacterResolver.TryResolve(peer, out SteamIdCharacterHandle handle, out _) ||
                handle == null ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle,
                    out CharacterActorContext context, out _) || context == null)
            {
                return key;
            }

            Multiplayer.PeerSessionKey.TryCreate(
                peer.m_SteamID,
                context.SessionGeneration,
                context.AdmissionGeneration,
                out key);
            return key;
        }

        private static bool HasCurrentAdmission(CSteamID peer)
        {
            return SteamIdCharacterResolver.TryResolve(
                peer,
                out SteamIdCharacterHandle _,
                out CharacterHandleFailure _);
        }

        /// <summary>
        /// Releases everything every registered store still holds at a session
        /// boundary. The stores that detect a world-identity change release
        /// themselves; this covers the ones that do not.
        /// </summary>
        private static void ReleaseAllPeerSessionRecords(
            Multiplayer.PeerRecordReleaseReason reason)
        {
            try
            {
                Multiplayer.PeerSessionReleaseHub.Shared.ReleaseAll(reason);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[P2P] Peer record release failed: " + ex);
            }
        }

        private Func<ulong, bool> CaptureReleaseMembershipProof()
        {
            if (peerReleases.Count < Multiplayer.PeerReleaseLedger.MaxTrackedPeers)
                return null;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyID = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (!SteamManager.Initialized || lobby?.IsInLobby != true || lobbyID == CSteamID.Nil)
                return null;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            if (count < 1 || count > 4)
                return null;
            var members = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (member == CSteamID.Nil || !members.Add(member.m_SteamID))
                    return null;
            }
            // An unavailable/inconsistent Steam roster is not proof that a
            // quarantined peer left. Preserve its tombstone and fail closed.
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (!members.Contains(SteamUser.GetSteamID().m_SteamID) ||
                owner == CSteamID.Nil || !members.Contains(owner.m_SteamID) ||
                lobby.IsInLobby != true || lobby.CurrentLobbyID != lobbyID ||
                SteamMatchmaking.GetNumLobbyMembers(lobbyID) != count)
                return null;
            return id => members.Contains(id);
        }

        /// <summary>
        /// Releases the peer-keyed bookkeeping that outlives a packet: an unanswered
        /// ping would otherwise stay pending for the rest of the session. The
        /// send-failure and oversized-fallback warning throttles are deliberately not
        /// released here — they are diagnostics keyed by peer and packet kind, hold no
        /// peer-owned resource, and forgetting them on leave would only let a
        /// churning peer log more.
        /// </summary>
        private void ReleasePeerBookkeeping(CSteamID peer)
        {
            RetireCheckpointTransfersForPeer(peer);
            _pendingPings.Remove(peer.m_SteamID);
        }

        public void ClearLobbySession()
        {
            if (!ReferenceEquals(Instance, this))
                return;

            ActorOperationSessionBinding teardownSession = worldEntrySession;
            WorldEntryLoadAttempt teardownAttempt = activeWorldEntryAttempt;
            if (NativeCampaignBootstrapCoordinator.TryHandleSessionTeardown(
                    this, teardownSession, teardownAttempt,
                    "The active transport session ended during native new-game bootstrap"))
                return;
            if (NativeBootstrapEntrantRoute.TryHandleSessionTeardown(
                    this, teardownSession, teardownAttempt,
                    "the connection to the lobby ended"))
                return;
            if (ReceivedSavePreHandoffOwner.TryHandleSessionTeardown(
                    this, teardownSession, teardownAttempt,
                    "the connection to the lobby ended"))
                return;

            admittedLobbyPeers.Clear();
            receiveFaults.Clear();
            ReportOperationRates("at session end");
            operationRates.Clear();
            ClearZoneNavEventOutbox();
            ClearWorldEntrySession();
            // Trade escrow still belongs to the currently bound local character.
            // Return it before invalidating the admission; after EndSession there
            // is deliberately no fallback capable of selecting a player object.
            Multiplayer.PlayerTradeManager activeTrade =
                Multiplayer.PlayerTradeManager.Instance;
            if (activeTrade != null && !activeTrade.Shutdown())
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Lobby teardown retained quarantined " +
                    "trade escrow because the local character could not be " +
                    "revalidated");
            }

            // Pending chest moves must roll back against their captured actor
            // before EndSession deliberately makes that continuation invalid.
            Multiplayer.InventorySync.Instance?.DisableSync();

            // Invalidate every actor binding before tearing down other feature state.
            SteamIdCharacterResolver.EndSession();
            Multiplayer.DebugChatCommands.ResetKillIntentSession();
            CSteamID actorSessionLobby = actorOperationSessionLobbyID;
            if (actorSessionLobby == CSteamID.Nil)
            {
                actorSessionLobby =
                    SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            }
            if (actorSessionLobby != CSteamID.Nil &&
                !ActorOperationSession.TryClear(
                    actorSessionLobby.m_SteamID,
                    out ActorOperationSessionFailure actorSessionFailure))
            {
                CoopMod.Logger.LogError(
                    "[ActorSession] Lobby teardown could not clear binding: " +
                    ActorOperationSession.GetDiagnosticCode(
                        actorSessionFailure));
            }
            actorOperationSessionLobbyID = CSteamID.Nil;
            Patches.SaveSystemPatches.ClearActiveOnlineCampaign();
            Multiplayer.ManualSaveIndicatorSync.Reset();

            if (SteamManager.Initialized)
            {
                foreach (ulong peerID in sessionPeers)
                    SteamNetworking.CloseP2PSessionWithUser(new CSteamID(peerID));
            }
            sessionPeers.Clear();

            Multiplayer.SaveTransferManager.Reset();
            Reliable?.Clear();
            lastPacketRealtimeFrom.Clear();
            peerLiveness.Clear();
            nativeRouteHealth.Clear();
            ClearPresentationShadow("at session end");
            lastPeerLivenessTickAt = float.NaN;
            peerReleases.Clear();
            _pendingPings.Clear();
            ClearReliableQueues();
            // The host command path belongs to the lobby session it was begun in.
            Multiplayer.Operations.HostCommandComposition.End();
            Multiplayer.SceneWriteLive.Release();
            ReleaseAllPeerSessionRecords(
                Multiplayer.PeerRecordReleaseReason.LobbyExit);
            ClearPriorityReceiveState();
            lobbyLookup.Cancel();
            preLobbyAdmissionUntil.Clear();
            loggedUnvalidatedPeerPackets.Clear();
            ClearSendWarningThrottles();
            Multiplayer.LobbyReadySystem.ResetReadyStates();
            EndFaultInjection();
            RestoreBackgroundNetworkServicing();
            ResetNetworkTraffic();
        }

        /// <summary>
        /// The send-warning throttles are keyed by peer and packet kind and are kept
        /// across a peer's departure on purpose, so a flapping peer cannot flood the
        /// log; each session starts and ends without them.
        /// </summary>
        private void ClearSendWarningThrottles()
        {
            nextSendFailureWarningAt.Clear();
            suppressedSendFailureWarnings.Clear();
            nextOversizedUnreliableWarningAt.Clear();
            suppressedOversizedUnreliableWarnings.Clear();
            ingressDropLog.Clear();
        }

        private void EnableBackgroundNetworkServicing()
        {
            if (ownsRunInBackground)
                return;

            previousRunInBackground = Application.runInBackground;
            ownsRunInBackground = true;
            Application.runInBackground = true;
            CoopMod.Logger.LogInfo(
                $"[P2P] Background execution enabled for lobby network servicing " +
                $"(previous={previousRunInBackground})");
        }

        private void RestoreBackgroundNetworkServicing()
        {
            if (!ownsRunInBackground)
                return;

            Application.runInBackground = previousRunInBackground;
            ownsRunInBackground = false;
        }

        #endregion

        #region Message Handling

        private bool TryDeferNpcVisualPacket(
            CSteamID senderID,
            byte[] data,
            int length)
        {
            if (!WorldGenerationReceiveFrame.TryGetDispatchPayload(
                    data, length, IsCurrentWorldEnvelope,
                    out byte[] dispatchPayload, out _) ||
                !BinaryProtocolExtensions.IsBinaryMessage(
                    dispatchPayload, dispatchPayload.Length) ||
                (Op)dispatchPayload[0] != Op.NpcVisualSync ||
                length > MaxUnreliablePacketBytes ||
                IsCriticalNpcVisualPacket(dispatchPayload, dispatchPayload.Length))
            {
                return false;
            }

            // NpcVisualSync is deliberately sent as native unreliable snapshots.
            // Copy it out of Steam's reusable receive buffer and dispatch it after
            // control messages. Under sustained overload, dropping the oldest lossy
            // snapshot is safer than allowing it to block clocks, sleep, or dialogue;
            // NpcVisualSync periodically sends a full state refresh.
            if (deferredNpcVisualPackets.Count >= MaxDeferredNpcVisualPackets)
            {
                deferredNpcVisualPackets.Dequeue();
                npcVisualsDropped++;
            }

            var copy = new byte[length];
            Buffer.BlockCopy(data, 0, copy, 0, length);
            deferredNpcVisualPackets.Enqueue(new DeferredNpcVisualPacket
            {
                Sender = senderID,
                Data = copy
            });
            npcVisualsDeferred++;
            if (deferredNpcVisualPackets.Count > maxDeferredNpcVisualDepth)
                maxDeferredNpcVisualDepth = deferredNpcVisualPackets.Count;
            return true;
        }

        private static bool IsCriticalNpcVisualPacket(byte[] data, int length)
        {
            // NpcVisualSync is [op][payload length][payload][optional critical flag].
            // The tail is optional so packets from older compatible peers remain
            // readable and retain their historical lossy-snapshot semantics.
            if (data == null || length < 6 || length > data.Length)
                return false;

            int payloadLength =
                data[1] |
                (data[2] << 8) |
                (data[3] << 16) |
                (data[4] << 24);
            if (payloadLength < 0 || payloadLength > length - 5)
                return false;

            int criticalFlagOffset = 5 + payloadLength;
            return criticalFlagOffset < length &&
                   data[criticalFlagOffset] != 0;
        }

        private void DrainDeferredNpcVisualPackets()
        {
            int processed = 0;
            long startedAt = Stopwatch.GetTimestamp();
            while (deferredNpcVisualPackets.Count > 0 &&
                   processed < MaxDeferredNpcVisualsPerFrame &&
                   (processed == 0 ||
                    ElapsedMilliseconds(startedAt) <
                        MaxDeferredNpcVisualProcessingMilliseconds))
            {
                DeferredNpcVisualPacket packet =
                    deferredNpcVisualPackets.Dequeue();
                if (packet.Data != null && packet.Data.Length > 0 &&
                    IsCurrentLobbyMember(packet.Sender))
                {
                    // The packet boundary for a deferred snapshot: the funnel's
                    // admission stage runs outside the funnel's own catch.
                    try
                    {
                        DispatchApplicationMessage(
                            packet.Sender,
                            packet.Data,
                            packet.Data.Length);
                        npcVisualsApplied++;
                    }
                    catch (Exception ex)
                    {
                        DropFaultedPacket(packet.Sender, packet.Data, packet.Data.Length, "deferred NPC visual", ex);
                    }
                }
                processed++;
            }
        }

        private void RemoveDeferredNpcVisualPacketsFor(CSteamID peer)
        {
            int count = deferredNpcVisualPackets.Count;
            for (int i = 0; i < count; i++)
            {
                DeferredNpcVisualPacket packet =
                    deferredNpcVisualPackets.Dequeue();
                if (packet.Sender != peer)
                    deferredNpcVisualPackets.Enqueue(packet);
            }
        }

        private void ClearPriorityReceiveState()
        {
            deferredNpcVisualPackets.Clear();
            ClearTimeSyncReceiveState();
            ClearPlayerMovementReceiveState();
            timeSyncsQueued = 0;
            timeSyncsApplied = 0;
            timeSyncsCoalesced = 0;
            maxTimeSyncManagedAgeMilliseconds = 0f;
            npcVisualsDeferred = 0;
            npcVisualsApplied = 0;
            npcVisualsDropped = 0;
            maxDeferredNpcVisualDepth = 0;
        }


        /// <summary>
        /// Whether a world envelope can come from its sender's current
        /// incarnation, by the nonce the envelope names (the transport's rule,
        /// <see cref="ReliableTransport.MayComeFromCurrentIncarnation"/>); a
        /// refusal is logged through the bounded fault throttle.
        /// </summary>
        private bool IsWorldEnvelopeFromCurrentIncarnation(CSteamID sender, WorldGenerationEnvelope envelope)
        {
            ReliableTransport transport = Reliable;
            if (transport == null ||
                transport.MayComeFromCurrentIncarnation(sender, envelope.SenderNonce))
                return true;
            if (receiveFaults.ShouldLog(
                    (byte)Op.WorldGenerationEnvelope, sender.m_SteamID, Time.realtimeSinceStartup))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped a world message from an earlier session of {sender} " +
                    $"(op {DescribeReceiveOp((byte)envelope.InnerOp)})");
            }
            return false;
        }

        private void DispatchApplicationMessage(CSteamID senderID, byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length)
                return;
            // This gate covers native legacy save frames too, not just binary
            // opcodes. A released-but-still-listed peer cannot resume its session.
            if (peerReleases.IsReleased(senderID.m_SteamID))
                return;

            // Decode only a bounded dispatch view. Deferred queues retain the
            // original wrapper bytes, so this is repeated at final execution and
            // cannot turn an old queued message into current-generation work.
            if (!WorldGenerationReceiveFrame.TryGetDispatchPayload(
                    data, length, IsCurrentWorldEnvelope,
                    out byte[] dispatchData, out WorldGenerationEnvelope envelope))
                return;
            // The envelope names its sender's incarnation. A payload of the
            // sender's earlier membership, delivered after it came back, is
            // refused here, before the gate and the rate charge.
            if (envelope != null && !IsWorldEnvelopeFromCurrentIncarnation(senderID, envelope))
                return;
            int dispatchLength = dispatchData.Length;
            if (dispatchLength < 1)
                return;
            Op dispatchOp = BinaryProtocolExtensions.IsBinaryMessage(
                    dispatchData, dispatchLength)
                ? (Op)dispatchData[0] : (Op)0;

            // The admission gate decides before the dispatch counter and before any
            // handler parses the payload: a member cannot make the other role
            // process an opcode it does not own, an opcode that carries state with
            // no declared owner is refused, an unknown opcode never reaches a
            // subsystem, and a straggler that belongs to no session, or to one this
            // peer has already left, is refused. A refused packet was never
            // dispatched, so it is not counted as application dispatch either. A
            // legacy save frame skips the role stage, so its role is not read.
            bool legacySaveFrame = OpcodeDirectionPolicy.IsLegacySaveFrame(dispatchData, dispatchLength);
            ApplicationAdmissionContext admission = CaptureApplicationAdmission(senderID, !legacySaveFrame);
            ApplicationAdmissionVerdict verdict = ApplicationAdmissionGate.Evaluate(
                dispatchData[0],
                BinaryProtocolExtensions.IsBinaryMessage(dispatchData, dispatchLength),
                legacySaveFrame,
                admission);
            if (verdict != ApplicationAdmissionVerdict.Admit)
            {
                LogApplicationRefusal(senderID, dispatchOp, verdict, admission);
                return;
            }

            // A metered opcode is charged to its sender only after the gate admitted
            // the frame, so a refused frame is never charged and never creates a
            // bucket, and before the envelope recheck and the dispatch counter, so a
            // frame over an enforced budget is neither counted nor parsed. Binary
            // frames only: a text frame has no opcode. The gate's membership answer
            // picks the members' or the outsiders' table.
            if (BinaryProtocolExtensions.IsBinaryMessage(dispatchData, dispatchLength) &&
                !AdmitOperationRate(senderID, dispatchOp, admission.SenderIsCurrentMember))
                return;

            // Direction/session checks can query mutable lobby and transport
            // state. Close the envelope gate after those queries immediately
            // before the real handler.
            if (envelope != null && !IsCurrentWorldEnvelope(envelope))
                return;

            RecordApplicationDispatch(senderID, dispatchData, dispatchLength, 0);
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                // Check if this is a binary protocol message
                if (BinaryProtocolExtensions.IsBinaryMessage(dispatchData, dispatchLength))
                {
                    HandleBinaryMessage(senderID, dispatchData, dispatchLength, envelope);
                }
                else
                {
                    // Legacy string message (for backwards compatibility during transition)
                    string message = Encoding.UTF8.GetString(dispatchData, 0, dispatchLength);
                    HandleLegacyStringMessage(senderID, message);
                }
            }
            catch (Exception ex)
            {
                // One malformed packet must not abort the rest of this frame's
                // receive drain or any unrelated subsystem update that follows it.
                if (receiveFaults.ShouldLog(
                        dispatchData[0], senderID.m_SteamID, Time.realtimeSinceStartup))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped faulting application packet op=0x{dispatchData[0]:X2} " +
                        $"from {senderID}: {ex.Message}");
                }
            }
            finally
            {
                RecordIncomingApplicationMessage(
                    dispatchData[0],
                    dispatchLength,
                    Stopwatch.GetTimestamp() - startedAt);
            }
        }

        /// <summary>
        /// The facts the admission gate judges a frame by, read once. The sender's
        /// role is read only when <paramref name="readRole"/> asks for it, and then
        /// only for a current member: it is the exact current lobby owner, never an
        /// advertised or cached hint, and a sender outside the lobby has no role to
        /// compare. A frame the gate judges without its role stage (a legacy save
        /// frame, or the lobby lane's session-only check) therefore makes no Steam
        /// lookup here; its context names no member and no owner, which only the
        /// skipped stage would read. The session facts are this peer's own
        /// transport session: live, and bound to the lobby this peer is actually in.
        /// </summary>
        private ApplicationAdmissionContext CaptureApplicationAdmission(CSteamID senderID, bool readRole)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            bool localInLobby = lobby != null && lobby.IsInLobby;
            bool senderIsMember = readRole && localInLobby && IsCurrentLobbyMember(senderID);
            ReliableTransport transport = Reliable;
            CSteamID sessionLobby = CSteamID.Nil;
            bool sessionLive = transport != null && transport.TryGetLocalSession(out sessionLobby, out _);
            return new ApplicationAdmissionContext(
                localInLobby: localInLobby,
                senderIsCurrentMember: senderIsMember,
                localIsHost: lobby != null && lobby.IsHost,
                senderIsExactOwner: senderIsMember && IsExactCurrentLobbyOwner(senderID),
                senderReleased: peerReleases.IsReleased(senderID.m_SteamID),
                transportSessionLive: sessionLive,
                transportLobbyIsCurrent: sessionLive && sessionLobby == (lobby?.CurrentLobbyID ?? CSteamID.Nil));
        }

        /// <summary>
        /// Charges one admitted binary frame to its sender's budget for its opcode,
        /// in the members' table or the outsiders' table by the membership the
        /// gate read. False for an enforced overrun or an enforced refusal for
        /// room; an observed one is let through. Either is reported through the
        /// bounded receive-fault throttle, so the line is a sample; the counters
        /// reported at each session boundary are the reliable signal.
        /// </summary>
        private bool AdmitOperationRate(CSteamID senderID, Op op, bool senderIsMember)
        {
            float now = Time.realtimeSinceStartup;
            bool admitted = operationRates.TryAdmit(senderID.m_SteamID, senderIsMember, op, now,
                out OperationRateBudget budget, out OperationRateDecision decision);
            string outcome = OperationRatePolicy.DescribeOutcome(op, budget, decision);
            if (outcome != null && receiveFaults.ShouldLog((byte)op, senderID.m_SteamID, now))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Operation rate from {(senderIsMember ? "member" : "non-member")} " +
                    $"{senderID}: {outcome}");
            }
            return admitted;
        }

        /// <summary>
        /// Logs both operation-rate tables' fill and counters as a warning when a
        /// drop, an observed overrun or a refusal for room was counted since they
        /// were last cleared, so a live run can read what the limiter did, and
        /// what each metered opcode cost as one information line when anything
        /// was charged, so a live run can measure the budgets' headroom.
        /// </summary>
        private void ReportOperationRates(string boundary)
        {
            if (operationRates.HasEvents)
            {
                CoopMod.Logger.LogWarning(
                    "[OperationRates] Counters " + boundary + ": " + operationRates.DescribeCounters());
            }
            if (operationRates.HasDemand)
            {
                CoopMod.Logger.LogInfo(
                    "[OperationRates] Demand " + boundary + ": " + operationRates.DescribeDemand());
            }
        }

        /// <summary>
        /// Logs a frame the admission gate refused, through the same bounded
        /// per-sender/opcode throttle as a faulting payload, so a hostile stream
        /// cannot flood the log.
        /// </summary>
        private void LogApplicationRefusal(CSteamID senderID, Op op, ApplicationAdmissionVerdict verdict,
            ApplicationAdmissionContext admission)
        {
            if (!receiveFaults.ShouldLog((byte)op, senderID.m_SteamID, Time.realtimeSinceStartup))
                return;

            switch (verdict)
            {
                case ApplicationAdmissionVerdict.DropDirection:
                    OpcodeDirectionPolicy.TryGetDirection(op, out OpDirection direction);
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped op direction violation from {senderID}: " +
                        OpcodeDirectionPolicy.DescribeViolation(
                            op, direction, admission.LocalIsHost, admission.SenderIsExactOwner));
                    return;
                case ApplicationAdmissionVerdict.DropUnclassifiedOwnership:
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped unclassified op from {senderID}: {op} has " +
                        "no declared ownership or authority");
                    return;
                case ApplicationAdmissionVerdict.DropUnreachableOwnership:
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped unadmitted op from {senderID}: {op} " +
                        "cannot exercise its declared ownership under its declared direction");
                    return;
                case ApplicationAdmissionVerdict.DropUndispatched:
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped application packet from {senderID}: " +
                        SessionAdmissionPolicy.DescribeUndispatched((byte)op));
                    return;
                case ApplicationAdmissionVerdict.DropReleasedPeer:
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped application packet from {senderID}: its session was " +
                        "released and it must rejoin");
                    return;
                case ApplicationAdmissionVerdict.DropNoLiveSession:
                case ApplicationAdmissionVerdict.DropStaleLobby:
                    SessionAdmissionPolicy.TryGetRequirement(op, out SessionRequirement requirement);
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped session-bound application packet from {senderID}: " +
                        SessionAdmissionPolicy.DescribeViolation(
                            op,
                            requirement,
                            admission.TransportSessionLive,
                            admission.TransportSessionLive && admission.TransportLobbyIsCurrent));
                    return;
                default:
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped application packet from {senderID}: " +
                        ApplicationAdmissionGate.Describe(verdict));
                    return;
            }
        }

        /// <summary>
        /// The incarnation that owns a peer's application traffic, for the sequence
        /// cursors, plus whether this peer's transport reports that origin as gone
        /// from the current session. A bound nonce names the incarnation. Missing
        /// transport state alone is not permission to reset a cursor per packet:
        /// relayed origins may have no direct channel. Actual peer release explicitly
        /// forgets its cursors; an absent or unproven nonce keeps Steam-ID dedup.
        /// </summary>
        public ulong GetRemoteSessionIncarnation(ulong peerSteamId, out bool sessionBoundary)
        {
            ReliableTransport transport = Reliable;
            if (transport == null)
            {
                sessionBoundary = false;
                return 0UL;
            }

            sessionBoundary = transport.GetRemoteSessionKnowledge(peerSteamId, out ulong nonce) ==
                RemoteSessionKnowledge.Absent;
            return nonce;
        }

        /// <summary>
        /// Captures the exact received envelope as a live-transform scope. The
        /// receive funnel deliberately admits a bound predecessor or advertised
        /// successor before this point; transform floors may change only for the
        /// exact nonce that is both bound and currently advertised. Lobby/native
        /// queries and the world-root proof run before the final identity fence.
        /// </summary>
        internal LiveWgoTransformScope TryCaptureLiveWgoTransformScope(
            CSteamID sender, WorldGenerationEnvelope envelope)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            ActorOperationSessionBinding actorSession = null;
            bool actorSessionCaptured = session != null &&
                ActorOperationSession.TryGetLocalBinding(
                    session.LobbyId, session.LocalActorSteamId, out actorSession);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            bool steamInitialized = SteamManager.Initialized;
            WorldEntryLoadAttempt entryAttempt = activeWorldEntryAttempt;
            ActorOperationSessionBinding worldSession = activeWorldGenerationSession;
            WorldEntryLoadAttempt worldAttempt = activeWorldGenerationAttempt;
            IWorldGenerationNativeRootProof roots = activeWorldGenerationRoots;
            ulong generation = activeWorldGenerationId;
            ReliableTransport transport = Reliable;
            if (session == null || !actorSessionCaptured || !ReferenceEquals(actorSession, session) ||
                !steamInitialized || entryAttempt == null || !ReferenceEquals(entryAttempt, worldAttempt) ||
                !ReferenceEquals(worldSession, session) || roots == null || generation == 0UL ||
                envelope == null || envelope.SenderNonce == 0UL ||
                envelope.WorldGenerationId != generation || !envelope.MatchesSession(session) ||
                sender == CSteamID.Nil || sender.m_SteamID != session.HostSteamId ||
                transport == null || !ReferenceEquals(Reliable, transport) ||
                !IsCurrentLobbyMember(sender) ||
                lobby?.HasCachedPeerCompatibility(sender.m_SteamID) != true ||
                !HasCompletedLobbyPeerAdmission(sender) ||
                !IsExactCurrentLobbyOwner(sender) || peerReleases.IsReleased(sender.m_SteamID) ||
                !transport.IsCurrentRemoteNonce(sender, envelope.SenderNonce))
                return null;

            object peerLifetime = transport.CaptureRemoteNonceLifetime(sender, envelope.SenderNonce);
            if (peerLifetime == null) return null;
            var proof = new LiveWgoTransformReceiveProof
            {
                Manager = this,
                Session = session,
                WorldSession = worldSession,
                EntryAttempt = entryAttempt,
                WorldAttempt = worldAttempt,
                Roots = roots,
                Lobby = lobby,
                Transport = transport,
                Sender = sender,
                Generation = generation,
                SenderNonce = envelope.SenderNonce,
                PeerLifetime = peerLifetime
            };
            var scope = new LiveWgoTransformScope(
                session, generation, sender.m_SteamID, envelope.SenderNonce,
                peerLifetime, proof);
            return IsLiveWgoTransformScopeCurrent(scope) ? scope : null;
        }

        /// <summary>
        /// Revalidates the captured transform lifetime after callback-capable
        /// member, owner, nonce-advertisement and native-root queries. The final
        /// checks are passive identities, so a query that replaced the peer or
        /// world cannot authorize a later target mutation.
        /// </summary>
        internal bool IsLiveWgoTransformScopeCurrent(LiveWgoTransformScope scope)
        {
            LiveWgoTransformReceiveProof proof = scope?.ValidationToken as LiveWgoTransformReceiveProof;
            if (proof == null || !scope.IsValid || !ReferenceEquals(proof.Manager, this) ||
                !SteamManager.Initialized || !ReferenceEquals(Instance, this) ||
                !ReferenceEquals(Reliable, proof.Transport) ||
                !ReferenceEquals(worldEntrySession, proof.Session) ||
                !ReferenceEquals(activeWorldGenerationSession, proof.WorldSession) ||
                !ReferenceEquals(proof.WorldSession, proof.Session) ||
                !ReferenceEquals(activeWorldEntryAttempt, proof.EntryAttempt) ||
                !ReferenceEquals(proof.EntryAttempt, proof.WorldAttempt) ||
                !ReferenceEquals(activeWorldGenerationAttempt, proof.WorldAttempt) ||
                activeWorldGenerationId != proof.Generation ||
                scope.WorldGenerationId != proof.Generation ||
                !ReferenceEquals(scope.WorldNamespace, proof.Session) ||
                scope.SenderSteamId != proof.Sender.m_SteamID ||
                proof.Sender.m_SteamID != proof.Session.HostSteamId ||
                scope.SenderNonce != proof.SenderNonce ||
                !ReferenceEquals(scope.PeerLifetime, proof.PeerLifetime))
                return false;

            CSteamID localActor = SteamUser.GetSteamID();
            bool localActorCurrent = localActor != CSteamID.Nil &&
                localActor.m_SteamID == proof.Session.LocalActorSteamId;
            SteamLobbyManager lobby = proof.Lobby;
            bool member = IsCurrentLobbyMember(proof.Sender);
            bool compatible = lobby != null &&
                lobby.HasCachedPeerCompatibility(proof.Sender.m_SteamID) &&
                HasCompletedLobbyPeerAdmission(proof.Sender);
            bool owner = IsExactCurrentLobbyOwner(proof.Sender);
            bool nonceCurrent = proof.Transport.IsCurrentRemoteNonce(
                proof.Sender, proof.SenderNonce);
            bool rootsCurrent = proof.Roots != null && proof.Roots.IsCurrent();
            ActorOperationSessionBinding actorSession = null;
            bool actorSessionCurrent = ActorOperationSession.TryGetLocalBinding(
                proof.Session.LobbyId, proof.Session.LocalActorSteamId, out actorSession) &&
                ReferenceEquals(actorSession, proof.Session);

            // Everything below is callback-free: this is the terminal fence
            // after all Steam and native queries above.
            return actorSessionCurrent && localActorCurrent && member && compatible && owner && nonceCurrent && rootsCurrent &&
                SteamManager.Initialized && !peerReleases.IsReleased(proof.Sender.m_SteamID) &&
                ReferenceEquals(Instance, this) && ReferenceEquals(Reliable, proof.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
                lobby.CurrentLobbyID.m_SteamID == proof.Session.LobbyId &&
                lobby.HasCachedPeerCompatibility(proof.Sender.m_SteamID) &&
                HasCompletedLobbyPeerAdmission(proof.Sender) &&
                ReferenceEquals(worldEntrySession, proof.Session) &&
                ReferenceEquals(activeWorldGenerationSession, proof.WorldSession) &&
                ReferenceEquals(activeWorldEntryAttempt, proof.EntryAttempt) &&
                ReferenceEquals(activeWorldGenerationAttempt, proof.WorldAttempt) &&
                activeWorldGenerationId == proof.Generation &&
                ReferenceEquals(activeWorldGenerationRoots, proof.Roots) &&
                proof.Transport.IsRemoteNonceLifetimeCurrent(
                    proof.Sender, proof.SenderNonce, proof.PeerLifetime);
        }

        /// <summary>
        /// Terminal per-target proof after WGO/transform queries. Full lobby
        /// authority is refreshed once per receive or LateUpdate batch; this
        /// guard retains only the exact active world, native-root and peer
        /// lifetime checks around each Unity mutation.
        /// </summary>
        internal bool IsLiveWgoTransformScopeTerminalCurrent(LiveWgoTransformScope scope)
        {
            LiveWgoTransformReceiveProof proof = scope?.ValidationToken as LiveWgoTransformReceiveProof;
            if (!IsLiveWgoTransformProofIdentityCurrent(scope, proof) ||
                peerReleases.IsReleased(proof.Sender.m_SteamID) ||
                !proof.Lobby.HasCachedPeerCompatibility(proof.Sender.m_SteamID) ||
                !HasCompletedLobbyPeerAdmission(proof.Sender) ||
                !proof.Transport.IsRemoteNonceLifetimeCurrent(
                    proof.Sender, proof.SenderNonce, proof.PeerLifetime))
                return false;

            bool rootsCurrent = proof.Roots != null && proof.Roots.IsCurrent();
            // No Steam queries follow the native proof. These references and the
            // retained token are callback-free terminal checks.
            return rootsCurrent &&
                IsLiveWgoTransformProofIdentityCurrent(scope, proof) &&
                !peerReleases.IsReleased(proof.Sender.m_SteamID) &&
                proof.Lobby.HasCachedPeerCompatibility(proof.Sender.m_SteamID) &&
                HasCompletedLobbyPeerAdmission(proof.Sender) &&
                proof.Transport.IsRemoteNonceLifetimeCurrent(
                    proof.Sender, proof.SenderNonce, proof.PeerLifetime);
        }

        /// <summary>
        /// Identifies a retired captured scope without treating a temporarily
        /// unavailable advertisement or lobby-owner query as permission to
        /// erase its target. Native-root loss, session/world replacement, peer
        /// release or a changed retained peer lifetime are actual retirement.
        /// </summary>
        internal bool IsLiveWgoTransformScopeRetired(LiveWgoTransformScope scope)
        {
            LiveWgoTransformReceiveProof proof = scope?.ValidationToken as LiveWgoTransformReceiveProof;
            if (proof == null) return true;
            ActorOperationSessionBinding actorSession = null;
            bool actorSessionCurrent = ActorOperationSession.TryGetLocalBinding(
                proof.Session.LobbyId, proof.Session.LocalActorSteamId, out actorSession) &&
                ReferenceEquals(actorSession, proof.Session);
            if (peerReleases.IsReleased(proof.Sender.m_SteamID) ||
                !actorSessionCurrent ||
                !ReferenceEquals(Instance, this) || !ReferenceEquals(Reliable, proof.Transport) ||
                !ReferenceEquals(worldEntrySession, proof.Session) ||
                !ReferenceEquals(activeWorldGenerationSession, proof.WorldSession) ||
                !ReferenceEquals(proof.WorldSession, proof.Session) ||
                !ReferenceEquals(activeWorldEntryAttempt, proof.EntryAttempt) ||
                !ReferenceEquals(proof.EntryAttempt, proof.WorldAttempt) ||
                !ReferenceEquals(activeWorldGenerationAttempt, proof.WorldAttempt) ||
                activeWorldGenerationId != proof.Generation ||
                !ReferenceEquals(activeWorldGenerationRoots, proof.Roots) ||
                !ReferenceEquals(scope.WorldNamespace, proof.Session) ||
                scope.WorldGenerationId != proof.Generation ||
                scope.SenderSteamId != proof.Sender.m_SteamID ||
                scope.SenderNonce != proof.SenderNonce ||
                !ReferenceEquals(scope.PeerLifetime, proof.PeerLifetime) ||
                !proof.Transport.IsRemoteNonceLifetimeCurrent(
                    proof.Sender, proof.SenderNonce, proof.PeerLifetime))
                return true;

            bool rootsCurrent = proof.Roots != null && proof.Roots.IsCurrent();
            // Close the root query with passive identity checks. A replacement
            // during the query is itself retirement of the captured scope.
            return !rootsCurrent || !ReferenceEquals(Instance, this) ||
                !ReferenceEquals(Reliable, proof.Transport) ||
                !ReferenceEquals(worldEntrySession, proof.Session) ||
                !ReferenceEquals(activeWorldGenerationSession, proof.WorldSession) ||
                !ReferenceEquals(activeWorldEntryAttempt, proof.EntryAttempt) ||
                !ReferenceEquals(activeWorldGenerationAttempt, proof.WorldAttempt) ||
                activeWorldGenerationId != proof.Generation ||
                !ReferenceEquals(activeWorldGenerationRoots, proof.Roots) ||
                !proof.Transport.IsRemoteNonceLifetimeCurrent(
                    proof.Sender, proof.SenderNonce, proof.PeerLifetime);
        }

        private bool IsLiveWgoTransformProofIdentityCurrent(
            LiveWgoTransformScope scope, LiveWgoTransformReceiveProof proof)
        {
            ActorOperationSessionBinding actorSession = null;
            bool actorSessionCurrent = proof != null && proof.Session != null &&
                ActorOperationSession.TryGetLocalBinding(
                    proof.Session.LobbyId, proof.Session.LocalActorSteamId, out actorSession) &&
                ReferenceEquals(actorSession, proof.Session);
            return actorSessionCurrent && proof.Lobby != null && scope != null && scope.IsValid &&
                ReferenceEquals(proof.Manager, this) && ReferenceEquals(Instance, this) &&
                SteamManager.Initialized &&
                ReferenceEquals(SteamLobbyManager.Instance, proof.Lobby) && proof.Lobby.IsInLobby &&
                proof.Lobby.CurrentLobbyID.m_SteamID == proof.Session.LobbyId &&
                ReferenceEquals(Reliable, proof.Transport) &&
                ReferenceEquals(worldEntrySession, proof.Session) &&
                ReferenceEquals(activeWorldGenerationSession, proof.WorldSession) &&
                ReferenceEquals(proof.WorldSession, proof.Session) &&
                ReferenceEquals(activeWorldEntryAttempt, proof.EntryAttempt) &&
                ReferenceEquals(proof.EntryAttempt, proof.WorldAttempt) &&
                ReferenceEquals(activeWorldGenerationAttempt, proof.WorldAttempt) &&
                activeWorldGenerationId == proof.Generation &&
                ReferenceEquals(activeWorldGenerationRoots, proof.Roots) &&
                scope.WorldGenerationId == proof.Generation &&
                ReferenceEquals(scope.WorldNamespace, proof.Session) &&
                scope.SenderSteamId == proof.Sender.m_SteamID &&
                proof.Sender.m_SteamID == proof.Session.HostSteamId &&
                scope.SenderNonce == proof.SenderNonce &&
                ReferenceEquals(scope.PeerLifetime, proof.PeerLifetime);
        }

        /// <summary>
        /// The admission gate's session stage alone, for the lobby lane. A bootstrap
        /// packet (admission handshake, pre-lobby control, keepalive or kick) is
        /// admitted while no session exists, because it is what creates, repairs or
        /// ends one. Every other packet needs this peer's transport session to be
        /// live and bound to the lobby it is actually in, so a straggler from a
        /// session that has ended cannot be applied to a world it was never part of.
        /// The sender's role is not read, so this per-packet check makes no Steam
        /// lookup.
        /// </summary>
        private bool IsApplicationSessionAdmitted(CSteamID senderID, byte opcode)
        {
            ApplicationAdmissionContext admission = CaptureApplicationAdmission(senderID, false);
            ApplicationAdmissionVerdict verdict = ApplicationAdmissionGate.EvaluateSession(opcode, admission);
            if (verdict == ApplicationAdmissionVerdict.Admit)
                return true;
            LogApplicationRefusal(senderID, (Op)opcode, verdict, admission);
            return false;
        }

        private void RecordIncomingWirePacket(byte[] data, int length)
        {
            receiveWirePackets++;
            receiveWireBytes += Mathf.Max(0, length);
            if (data == null || length <= 0)
                return;

            if (data[0] == 0xFE)
                receiveRnetDataFrames++;
            else if (data[0] == 0xFF)
                receiveRnetAckFrames++;
        }

        private void RecordIncomingApplicationMessage(byte op, int length, long elapsedTicks)
        {
            receivedAppOps[op]++;
            receivedAppOpBytes[op] += Mathf.Max(0, length);
            receivedAppOpTicks[op] += elapsedTicks;
            if (GraveyardKeeperCoop.Utils.FrameProfiler.Enabled)
                GraveyardKeeperCoop.Utils.FrameProfiler.RecordFrameOnly(
                    ReceiveOpFrameName(op), elapsedTicks);
        }

        // "Recv.<message>" per op, built once, for the profiler's slow-frame line.
        private static readonly string[] receiveOpFrameNames = new string[256];

        private static string ReceiveOpFrameName(byte op)
        {
            return receiveOpFrameNames[op] ??
                (receiveOpFrameNames[op] = "Recv." + DescribeReceiveOp(op));
        }

        private void MaybeReportReceiveTelemetry()
        {
            float now = Time.realtimeSinceStartup;
            if (receiveTelemetryWindowStart <= 0f)
            {
                receiveTelemetryWindowStart = now;
                return;
            }
            if (now - receiveTelemetryWindowStart < ReceiveTelemetryIntervalSeconds)
                return;

            if (receiveBudgetLimitedFrames > 0 ||
                timeSyncsCoalesced > 0 ||
                npcVisualsDropped > 0)
            {
                var details = new StringBuilder();
                var selected = new bool[256];
                for (int rank = 0; rank < 5; rank++)
                {
                    int best = -1;
                    long bestTicks = -1L;
                    for (int op = 0; op < 256; op++)
                    {
                        if (!selected[op] &&
                            receivedAppOps[op] > 0 &&
                            receivedAppOpTicks[op] > bestTicks)
                        {
                            best = op;
                            bestTicks = receivedAppOpTicks[op];
                        }
                    }

                    if (best < 0 || receivedAppOps[best] == 0)
                        break;

                    selected[best] = true;
                    if (details.Length > 0)
                        details.Append(", ");
                    details
                        .Append(DescribeReceiveOp((byte)best))
                        .Append('=')
                        .Append(receivedAppOps[best])
                        .Append('/')
                        .Append((receivedAppOpTicks[best] * 1000.0 / Stopwatch.Frequency).ToString("F1"))
                        .Append("ms/")
                        .Append(receivedAppOpBytes[best])
                        .Append('B');
                }

                CoopMod.Logger.LogWarning(
                    $"[P2P] Receive backlog: budget_frames={receiveBudgetLimitedFrames}, " +
                    $"max_batch={maxPacketsProcessedInFrame}, wire={receiveWirePackets}/{receiveWireBytes}B, " +
                    $"rnet_data={receiveRnetDataFrames}, rnet_ack={receiveRnetAckFrames}, " +
                    $"time_priority={timeSyncsQueued}/{timeSyncsApplied}/" +
                    $"{timeSyncsCoalesced}, time_managed_age_max=" +
                    $"{maxTimeSyncManagedAgeMilliseconds:F1}ms, " +
                    $"deferred_npc_visual={npcVisualsDeferred}/{npcVisualsApplied}/" +
                    $"{npcVisualsDropped}, deferred_depth_max=" +
                    $"{maxDeferredNpcVisualDepth}, " +
                    $"top_app=[{details}]");
            }

            Array.Clear(receivedAppOps, 0, receivedAppOps.Length);
            Array.Clear(receivedAppOpTicks, 0, receivedAppOpTicks.Length);
            Array.Clear(receivedAppOpBytes, 0, receivedAppOpBytes.Length);
            receiveWirePackets = 0;
            receiveWireBytes = 0L;
            receiveRnetDataFrames = 0;
            receiveRnetAckFrames = 0;
            receiveBudgetLimitedFrames = 0;
            maxPacketsProcessedInFrame = 0;
            timeSyncsQueued = 0;
            timeSyncsApplied = 0;
            timeSyncsCoalesced = 0;
            maxTimeSyncManagedAgeMilliseconds = 0f;
            npcVisualsDeferred = 0;
            npcVisualsApplied = 0;
            npcVisualsDropped = 0;
            maxDeferredNpcVisualDepth = deferredNpcVisualPackets.Count;
            receiveTelemetryWindowStart = now;
        }

        private static string DescribeReceiveOp(byte value)
        {
            return Enum.IsDefined(typeof(Op), value)
                ? ((Op)value).ToString()
                : $"0x{value:X2}";
        }

        private bool IsKnownNativeUnreliablePacket(byte[] data, int length)
        {
            if (!WorldGenerationReceiveFrame.TryGetDispatchPayload(
                    data, length, IsCurrentWorldEnvelope,
                    out byte[] dispatchData, out WorldGenerationEnvelope envelope) ||
                !BinaryProtocolExtensions.IsBinaryMessage(
                    dispatchData, dispatchData.Length) ||
                (envelope != null && length > MaxUnreliablePacketBytes))
                return false;

            // Steam does not expose the original send mode on receive. The shared,
            // tested policy admits lossy state streams even after RNET negotiation;
            // reliable-only gameplay commands still cannot bypass that channel.
            Op op = (Op)dispatchData[0];
            bool isBuildingPreview = op == Op.SpawnSync &&
                Multiplayer.SpawnSync.IsBuildingPreviewWirePacket(
                    dispatchData, dispatchData.Length);
            return NativePacketPolicy.IsUnreliable(
                dispatchData, dispatchData.Length, isBuildingPreview);
        }

        /// <summary>
        /// Judges a frame from a player outside the lobby by the pre-lobby policy,
        /// asking for each sender fact only when the frame needs it, so a flood of
        /// other frames costs no friend-list scan.
        /// </summary>
        private PreLobbyVerdict JudgePreLobbyPacket(CSteamID senderID, byte[] data, int length)
        {
            bool lookupPending = PreLobbyAdmissionPolicy.NeedsPendingLookup(data, length) &&
                lobbyLookup.IsPendingFrom(senderID.m_SteamID, Time.realtimeSinceStartup);
            bool senderAllowed = PreLobbyAdmissionPolicy.NeedsAllowedSender(data, length) &&
                IsPreLobbyPeerAllowed(senderID);
            return PreLobbyAdmissionPolicy.Judge(data, length, lookupPending, senderAllowed);
        }

        private bool IsPreLobbyPeerAllowed(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return false;
            if (lobbyLookup.IsPendingFrom(peer.m_SteamID, Time.realtimeSinceStartup) ||
                IsImmediateFriend(peer))
                return true;

            if (!preLobbyAdmissionUntil.TryGetValue(peer.m_SteamID, out float expiresAt))
                return false;
            if (Time.realtimeSinceStartup <= expiresAt)
                return true;

            preLobbyAdmissionUntil.Remove(peer.m_SteamID);
            return false;
        }

        private static bool IsImmediateFriend(CSteamID peer)
        {
            int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < friendCount; i++)
            {
                if (SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate) == peer)
                    return true;
            }
            return false;
        }

        private void AllowPreLobbyPeer(CSteamID peer)
        {
            if (peer != CSteamID.Nil)
                preLobbyAdmissionUntil[peer.m_SteamID] = Time.realtimeSinceStartup + PreLobbyAdmissionSeconds;
        }

        private void DispatchLobbyLaneMessage(CSteamID senderID, byte[] data, int length)
        {
            // Lobby ready/chat messages use their own lane, outside the binary
            // funnel, but still belong to the same live transport session.
            if (!IsApplicationSessionAdmitted(senderID, (byte)Op.ChatMessage))
                return;
            if (BinaryProtocolExtensions.IsBinaryMessage(data, length))
            {
                DispatchApplicationMessage(senderID, data, length);
                return;
            }
            RecordApplicationDispatch(senderID, data, length, Multiplayer.LobbyChatSync.CHAT_CHANNEL);
            try
            {
                string message = StrictUtf8.GetString(data, 0, length);
                string senderName = SteamFriends.GetFriendPersonaName(senderID);
                CoopMod.Logger.LogInfo($"[P2P] Lobby lane from {senderName} ({length} bytes)");

                if (!Multiplayer.LobbyReadySystem.HandleReadyMessage(senderID, message))
                    Multiplayer.LobbyChatSync.HandleChatMessage(senderID, message);
            }
            catch (DecoderFallbackException)
            {
                if (receiveFaults.ShouldLog(0, senderID.m_SteamID, Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning($"[P2P] Dropped invalid UTF-8 lobby-lane message from {senderID}");
            }
            catch (Exception ex)
            {
                if (receiveFaults.ShouldLog(
                        0, senderID.m_SteamID, Time.realtimeSinceStartup))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped faulting lobby-lane message from {senderID}: " +
                        ex.Message);
                }
            }
        }

        /// <summary>
        /// Handle binary protocol message
        /// </summary>
        private void HandleBinaryMessage(
            CSteamID senderID, byte[] data, int length, WorldGenerationEnvelope envelope)
        {
            var reader = new MsgReader(data, length);

            switch (reader.Op)
            {
                case Op.Heartbeat:
                    break;

                case Op.Ping:
                    HandlePing(senderID, ref reader);
                    break;

                case Op.Pong:
                    HandlePong(senderID, ref reader);
                    break;

                case Op.Invite:
                    HandleInviteMessage(senderID, ref reader);
                    break;

                case Op.GameStart:
                    HandleGameStartMessage(senderID, ref reader);
                    break;

                case Op.RunningGameJoinRequest:
                    HandleRunningGameJoinRequest(senderID, ref reader);
                    break;

                case Op.RunningGameJoinResponse:
                    HandleRunningGameJoinResponse(senderID, ref reader);
                    break;

                case Op.RunningGameJoinCancel:
                    HandleRunningGameJoinCancel(senderID, ref reader);
                    break;

                case Op.WorldParticipantRoster:
                    HandleWorldParticipantRoster(senderID, ref reader);
                    break;

                case Op.GameLoaded:
                    HandleStateReceiverReadyMessage(senderID, ref reader);
                    break;

                case Op.StateBaseline:
                    HandleStateBaselineMessage(senderID, ref reader);
                    break;

                case Op.CampaignBodyCapacityIntent:
                    HandleCampaignBodyCapacityIntent(senderID, ref reader);
                    break;

                case Op.StoryItemRecord:
                    HandleStoryQuestItem(senderID, ref reader);
                    break;

                case Op.PlayerIdentificationColor:
                    Multiplayer.PlayerIdentificationColorSync.Instance?.HandleMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.ReadyToPlay:
                    HandleWorldEntryReady(senderID, ref reader);
                    break;

                case Op.WorldEntryBarrier:
                    HandleWorldEntryBarrierMessage(senderID, ref reader);
                    break;

                case Op.JoinerProfileCommit:
                    Multiplayer.JoinerProfileManager.Instance?.HandleHostSaveCommit(
                        senderID,
                        ref reader);
                    break;

                case Op.PlayerPosition:
                    HandlePositionMessage(senderID, ref reader);
                    break;

                case Op.PlayerState:
                    HandlePlayerStateMessage(senderID, ref reader);
                    break;

                case Op.PlayerAnimation:
                    HandlePlayerAnimationMessage(senderID, ref reader);
                    break;

                case Op.PlayerParity:
                    HandlePlayerParityMessage(senderID, ref reader);
                    break;

                case Op.PlayerVisualSync:
                    HandlePlayerVisualSyncMessage(senderID, ref reader);
                    break;

                case Op.TimeSync:
                    HandleTimeSyncMessage(senderID, ref reader);
                    break;

                case Op.WGODestroy:
                    HandleWGODestroyMessage(senderID, ref reader);
                    break;

                case Op.WeatherSync:
                    HandleWeatherSyncMessage(senderID, ref reader);
                    break;

                case Op.InventorySync:
                    HandleInventorySyncMessage(senderID, ref reader);
                    break;

                case Op.WGOStateSync:
                    HandleWGOStateSyncMessage(senderID, ref reader);
                    break;

                case Op.CraftSync:
                    HandleCraftSyncMessage(senderID, ref reader);
                    break;

                case Op.TechSync:
                    HandleTechSyncMessage(senderID, ref reader);
                    break;

                case Op.QuestSync:
                    HandleQuestSyncMessage(senderID, ref reader);
                    break;

                case Op.ZoneNavSync:
                    HandleZoneNavSyncMessage(senderID, ref reader);
                    break;

                case Op.CombatSync:
                    HandleCombatSyncMessage(senderID, ref reader);
                    break;

                case Op.PlayerParamSync:
                    HandlePlayerParamSyncMessage(senderID, ref reader);
                    break;

                case Op.SpawnSync:
                    HandleSpawnSyncMessage(senderID, ref reader);
                    break;

                case Op.DungeonSync:
                    HandleDungeonSyncMessage(senderID, ref reader);
                    break;

                case Op.DungeonEntry:
                    HandleDungeonEntryMessage(senderID, ref reader);
                    break;
                case Op.SceneTeleport:
                    HandleSceneTeleportMessage(senderID, ref reader);
                    break;
                case Op.SceneFacing:
                    HandleSceneFacingMessage(senderID, ref reader);
                    break;
                case Op.AchievementRelay:
                    HandleAchievementRelayMessage(senderID, ref reader);
                    break;
                case Op.GuestPresentation:
                    HandleGuestPresentationMessage(senderID, ref reader);
                    break;

                case Op.WorkerSync:
                    HandleWorkerSyncMessage(senderID, ref reader);
                    break;

                case Op.FishingSync:
                    HandleFishingSyncMessage(senderID, ref reader);
                    break;
                case Op.FishingPresentation:
                    HandleSyncPayload(senderID, ref reader, OnFishingPresentationReceived);
                    break;

                case Op.DLCSync:
                    HandleDLCSyncMessage(senderID, ref reader);
                    break;

                case Op.WGOTransformSync:
                    HandleWGOTransformSyncMessage(senderID, ref reader, envelope);
                    break;

                case Op.InteractionRequest:
                    HandleInteractionRequestMessage(senderID, ref reader);
                    break;

                case Op.InteractionZeroHp:
                    HandleInteractionZeroHpMessage(senderID, ref reader);
                    break;

                case Op.NpcVisualSync:
                    HandleNpcVisualSyncMessage(senderID, ref reader);
                    break;

                case Op.WorkIndicatorSync:
                    HandleWorkIndicatorSyncMessage(senderID, ref reader);
                    break;

                case Op.SkipIntro:
                    HandleSkipIntroMessage(senderID, ref reader);
                    break;

                case Op.IntroSkipState:
                    HandleIntroSkipStateMessage(senderID, ref reader);
                    break;

                case Op.DialogueStart:
                case Op.DialogueAdvance:
                case Op.DialogueEnd:
                case Op.DialogueChoice:
                case Op.DialogueBubble:
                case Op.DialogueOptions:
                case Op.DialogueHover:
                    OnDialogueMessage?.Invoke(senderID, reader.Op, reader);
                    break;

                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                    Multiplayer.SaveTransferManager.HandleBinaryMessage(senderID, reader.Op, data, length);
                    break;

                case Op.CheckpointTransfer:
                    HandleCheckpointTransferMessage(senderID, data, length);
                    break;

                case Op.HostCommandRequest:
                    HandleHostCommandRequestFrame(senderID, data, length);
                    break;

                case Op.HostCommandResult:
                    HandleHostCommandResultFrame(senderID, data, length);
                    break;

                case Op.MultiplayerSave:
                    HandleMultiplayerSaveMessage(senderID, data, length, envelope);
                    break;

                case Op.NativeBootstrapEnrollment:
                    HandleNativeBootstrapEnrollmentMessage(senderID, data, length);
                    break;

                case Op.PeerHealthProbe:
                    HandlePeerHealthProbe(senderID, data, length);
                    break;

                case Op.SleepSync:
                    Multiplayer.GameTimeSync.Instance?.HandleSleepSyncMessage(senderID, ref reader);
                    break;

                case Op.PlayerTrade:
                    Multiplayer.PlayerTradeManager.Instance?.HandleNetworkMessage(senderID, ref reader);
                    break;

                case Op.ManualSaveActivity:
                    Multiplayer.ManualSaveIndicatorSync.HandleRemote(senderID, ref reader);
                    break;

                case Op.DebugGiveRequest:
                    Multiplayer.DebugChatCommands.HandleGiveRequestMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugGiveGrant:
                    Multiplayer.DebugChatCommands.HandleGiveGrantMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugGiveResult:
                    Multiplayer.DebugChatCommands.HandleGiveResultMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugKillRequest:
                    Multiplayer.DebugChatCommands.HandleKillRequestMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugKillGrant:
                    Multiplayer.DebugChatCommands.HandleKillGrantMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugKillResult:
                    Multiplayer.DebugChatCommands.HandleKillResultMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.DebugKillOutcome:
                    Multiplayer.DebugChatCommands.HandleKillOutcomeMessage(
                        senderID,
                        ref reader);
                    break;

                case Op.ChatMessage:
                    HandleChatMessage(senderID, ref reader);
                    break;

                case Op.ClientLogRelay:
                    HandleClientLogRelay(senderID, ref reader);
                    break;

                case Op.PlayerCosmetics:
                    HandleCosmeticsMessage(senderID, ref reader);
                    break;

                case Op.CosmeticsRequest:
                    if (!InlineFrameCodecs.TryReadEmpty(ref reader))
                    {
                        LogMalformedInlineFrame(senderID, reader.Op);
                        break;
                    }
                    OnCosmeticsRequested?.Invoke(senderID);
                    break;

                case Op.LobbyRequest:
                    HandleLobbyRequest(senderID, ref reader);
                    break;

                case Op.LobbyInfo:
                    HandleLobbyInfo(senderID, ref reader);
                    break;

                case Op.CutsceneSync:
                    HandleCutsceneSyncMessage(senderID, ref reader);
                    break;

                case Op.CutsceneWalkTo:
                    HandleCutsceneWalkToMessage(senderID, ref reader);
                    break;

                case Op.NpcInteraction:
                    HandleNpcInteractionMessage(senderID, ref reader);
                    break;

                case Op.NpcInteractionComplete:
                    HandleNpcInteractionCompleteMessage(senderID, ref reader);
                    break;

                case Op.CutsceneComplete:
                    HandleCutsceneCompleteMessage(senderID, ref reader);
                    break;

                case Op.CutsceneCamera:
                    HandleCutsceneCameraMessage(senderID, ref reader);
                    break;

                case Op.PresentationCommand:
                    HandlePresentationCommandMessage(senderID, data, length, envelope);
                    break;

                case Op.HostSaveListRequest:
                    if (!InlineFrameCodecs.TryReadEmpty(ref reader))
                    {
                        LogMalformedInlineFrame(senderID, reader.Op);
                        break;
                    }
                    CoopMod.Logger.LogInfo($"[P2P] Received HostSaveListRequest from {SteamFriends.GetFriendPersonaName(senderID)}");
                    OnHostSaveListRequested?.Invoke(senderID);
                    break;

                case Op.HostSaveList:
                    HandleHostSaveListMessage(senderID, ref reader);
                    break;

                case Op.HostSaveSelected:
                    HandleHostSaveSelectedMessage(senderID, ref reader);
                    break;

                case Op.LobbyKick:
                    HandleLobbyKickMessage(senderID, ref reader);
                    break;

                default:
                    CoopMod.Logger.LogWarning($"[P2P] Unknown binary opcode: {reader.Op}");
                    break;
            }
        }

        /// <summary>
        /// Handle legacy string messages (backwards compatibility during transition).
        /// Save-lane payloads are authorized by <see cref="Multiplayer.SaveTransferManager"/>;
        /// anything else on this lane is still a migration warning. A save-lane
        /// rejection is reported through the same bounded per-sender throttle as a
        /// faulting payload, so a hostile stream cannot flood the log.
        /// </summary>
        private void HandleLegacyStringMessage(CSteamID senderID, string message)
        {
            Multiplayer.SaveStringLaneOutcome outcome =
                Multiplayer.SaveTransferManager.HandleMessage(
                    senderID,
                    message,
                    out string rejection);

            if (outcome == Multiplayer.SaveStringLaneOutcome.NotSaveTransfer)
            {
                if (receiveFaults.ShouldLog(SaveLaneThrottleKey, senderID.m_SteamID, Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning("[P2P] Dropped unknown legacy save frame from " + senderID);
                return;
            }

            if (outcome != Multiplayer.SaveStringLaneOutcome.Handled &&
                receiveFaults.ShouldLog(
                    SaveLaneThrottleKey,
                    senderID.m_SteamID,
                    Time.realtimeSinceStartup))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped save-lane message from {senderID}: {rejection}");
            }
        }

        #endregion

        #region Invite Messages

        /// <summary>
        /// Send a lobby invite notification to a friend
        /// </summary>
        public bool SendInviteNotification(CSteamID friendID, CSteamID lobbyID)
        {
            if (!SteamManager.Initialized) return false;
            if (friendID == CSteamID.Nil || lobbyID == CSteamID.Nil) return false;

            string inviterName = SteamFriends.GetPersonaName();
            AllowPreLobbyPeer(friendID);

            using (var w = new MsgWriter(Op.Invite))
            {
                w.Write(lobbyID.m_SteamID);
                w.Write(inviterName);
                w.Write(ModConfig.GetDLCRequirementsString());
                w.Write(PluginInfo.PLUGIN_VERSION ?? string.Empty);
                w.Write(CoopProtocol.Revision);
                w.Write(SteamLobbyManager.LocalGameBuildToken);
                w.Write(SteamLobbyManager.LocalAuthorityConfigToken);
                CoopMod.Logger.LogInfo($"[P2P] Sending invite to {SteamFriends.GetFriendPersonaName(friendID)} for lobby {lobbyID}");
                return SendBinary(friendID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleInviteMessage(CSteamID senderID, ref MsgReader reader)
        {
            try
            {
                ulong lobbyIDValue = reader.ReadUInt64();
                string inviterName = reader.ReadString();
                string dlcRequirements = reader.Remaining > 0 ? reader.ReadString() : "";
                string modVersion = reader.Remaining > 0 ? reader.ReadString() : "";
                string protocolRevision = reader.Remaining > 0 ? reader.ReadString() : "";
                string gameBuild = reader.Remaining > 0 ? reader.ReadString() : "";
                string authorityConfig = reader.Remaining > 0 ? reader.ReadString() : "";
                CSteamID lobbyID = new CSteamID(lobbyIDValue);

                CoopMod.Logger.LogInfo($"[P2P] Received invite from '{inviterName}' for lobby {lobbyID}");
                // An invite to the lobby this player is already in would open the
                // join screen over it; there is nothing to join.
                var currentLobby = SteamLobbyManager.Instance;
                if (currentLobby != null && currentLobby.IsInLobby && currentLobby.CurrentLobbyID == lobbyID)
                {
                    CoopMod.Logger.LogInfo($"[P2P] Ignored invite from '{inviterName}': already in that lobby");
                    return;
                }
                if (!SteamLobbyManager.TryValidateHostCompatibility(
                        modVersion,
                        protocolRevision,
                        gameBuild,
                        authorityConfig,
                        out string compatibilityRejectMessage))
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Invite rejected by compatibility check: " +
                        compatibilityRejectMessage.Replace('\n', ' '));
                    ShowIncompatibleInviteNotification(
                        inviterName,
                        modVersion,
                        protocolRevision,
                        gameBuild,
                        authorityConfig);
                    return;
                }
                ShowInviteNotification(senderID, lobbyID, inviterName, dlcRequirements);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[P2P] Error parsing invite: {ex.Message}");
            }
        }

        // The newest invite received while the game was still loading, shown by Update once
        // SteamLobbyManager.IsInviteUiReady holds (public fork pull request 25, by IXANOR).
        private Action deferredInviteNotification;

        /// <summary>
        /// Holds an invite while the join screen cannot be built yet (the game is still on its
        /// preloader or a loading screen). Only the newest one is kept.
        /// </summary>
        private bool DeferInviteUntilUiReady(string inviterName, Action show)
        {
            if (SteamLobbyManager.IsInviteUiReady())
                return false;
            CoopMod.Logger.LogInfo($"[P2P] Holding the invite from '{inviterName}' until the menu is ready");
            deferredInviteNotification = show;
            return true;
        }

        // Public fork issue 23 (user decision 12-06): the newest invite received while this
        // player was in a lobby or joining one. Gerry shows it when the Join Game screen next
        // opens with no lobby in the way.
        private Action inviteHeldForJoinScreen;
        private CSteamID inviteHeldForJoinScreenLobby = CSteamID.Nil;

        /// <summary>
        /// Holds an invite while this player is in a lobby (its screen or a running co-op game)
        /// or joining one: the join screen opened over it broke both screens, and accepting could
        /// only fail. The player is told in chat; only the newest invite is kept.
        /// </summary>
        private bool HoldInviteForJoinScreen(string inviterName, CSteamID lobbyID, Action show)
        {
            if (!SteamLobbyManager.MustInviteWaitForJoinScreen())
                return false;
            CoopMod.Logger.LogInfo(
                $"[P2P] Holding the invite from '{inviterName}' until the Join Game screen opens: " +
                "this player is in a lobby");
            inviteHeldForJoinScreen = show;
            inviteHeldForJoinScreenLobby = lobbyID;
            SteamLobbyManager.ShowInviteHeldNotice(inviterName);
            return true;
        }

        private void PresentInviteHeldForJoinScreen()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID heldLobby = inviteHeldForJoinScreenLobby;
            if (heldLobby != CSteamID.Nil && lobby != null &&
                (lobby.IsInLobby && lobby.CurrentLobbyID == heldLobby ||
                 lobby.HasPendingInviteFor(heldLobby)))
            {
                // Already in the inviter's lobby, or Steam's own copy of this invite is
                // waiting to be shown: this copy has nothing left to do.
                CoopMod.Logger.LogInfo("[P2P] Dropped the held invite: it is answered or shown another way");
                inviteHeldForJoinScreen = null;
                inviteHeldForJoinScreenLobby = CSteamID.Nil;
                return;
            }
            if (!SteamLobbyManager.IsJoinScreenReadyForHeldInvite())
                return;

            Action show = inviteHeldForJoinScreen;
            inviteHeldForJoinScreen = null;
            inviteHeldForJoinScreenLobby = CSteamID.Nil;
            CoopMod.Logger.LogInfo("[P2P] Showing the held invite on the Join Game screen");
            try { show(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[P2P] Could not show the held invite: {ex.Message}");
            }
        }

        /// <summary>
        /// Show the invite notification via JoinGameGUI
        /// </summary>
        private void ShowInviteNotification(CSteamID senderID, CSteamID lobbyID, string inviterName, string dlcRequirements)
        {
            if (DeferInviteUntilUiReady(inviterName,
                    () => ShowInviteNotification(senderID, lobbyID, inviterName, dlcRequirements)))
                return;
            if (HoldInviteForJoinScreen(inviterName, lobbyID,
                    () => ShowInviteNotification(senderID, lobbyID, inviterName, dlcRequirements)))
                return;

            if (UI.JoinGameGUI.Instance == null)
            {
                UI.JoinGameGUI.Create();
            }

            if (UI.JoinGameGUI.Instance != null && UI.JoinGameGUI.Instance.is_shown)
            {
                UI.JoinGameGUI.Instance.ShowInvitation(
                    inviterName,
                    () => AcceptInviteIfDLCCompatible(lobbyID, dlcRequirements),
                    () => CoopMod.Logger.LogInfo($"[P2P] Declined invite from {inviterName}")
                );
            }
            else if (UI.JoinGameGUI.Instance != null)
            {
                UI.JoinGameGUI.Instance.Open();
                var runner = UnityEngine.Object.FindObjectOfType<MonoBehaviour>();
                if (runner != null)
                {
                    runner.StartCoroutine(ShowInvitationAfterDelay(inviterName, lobbyID, dlcRequirements));
                }
            }
        }

        private void ShowIncompatibleInviteNotification(
            string inviterName,
            string hostVersion,
            string hostProtocolRevision,
            string hostGameBuild,
            string hostAuthorityConfig)
        {
            if (DeferInviteUntilUiReady(inviterName,
                    () => ShowIncompatibleInviteNotification(inviterName, hostVersion,
                        hostProtocolRevision, hostGameBuild, hostAuthorityConfig)))
                return;
            if (HoldInviteForJoinScreen(inviterName, CSteamID.Nil,
                    () => ShowIncompatibleInviteNotification(inviterName, hostVersion,
                        hostProtocolRevision, hostGameBuild, hostAuthorityConfig)))
                return;

            string message = SteamLobbyManager.BuildInviteCompatibilityNotice(
                inviterName,
                hostVersion,
                hostProtocolRevision,
                hostGameBuild,
                hostAuthorityConfig);

            if (UI.JoinGameGUI.Instance == null)
                UI.JoinGameGUI.Create();

            if (UI.JoinGameGUI.Instance != null && UI.JoinGameGUI.Instance.is_shown)
            {
                UI.JoinGameGUI.Instance.ShowIncompatibleInvitation(
                    inviterName,
                    message);
                return;
            }

            if (UI.JoinGameGUI.Instance != null)
            {
                UI.JoinGameGUI.Instance.Open();
                var runner = UnityEngine.Object.FindObjectOfType<MonoBehaviour>();
                if (runner != null)
                {
                    runner.StartCoroutine(
                        ShowIncompatibleInvitationAfterDelay(inviterName, message));
                    return;
                }
            }

            GUIElements.me?.dialog?.OpenOK(message);
        }

        private System.Collections.IEnumerator ShowIncompatibleInvitationAfterDelay(
            string inviterName,
            string message)
        {
            yield return new WaitForSeconds(0.3f);
            if (UI.JoinGameGUI.Instance != null && UI.JoinGameGUI.Instance.is_shown)
            {
                UI.JoinGameGUI.Instance.ShowIncompatibleInvitation(
                    inviterName,
                    message);
            }
        }

        private System.Collections.IEnumerator ShowInvitationAfterDelay(string inviterName, CSteamID lobbyID, string dlcRequirements)
        {
            yield return new WaitForSeconds(0.3f);
            if (UI.JoinGameGUI.Instance != null && UI.JoinGameGUI.Instance.is_shown)
            {
                UI.JoinGameGUI.Instance.ShowInvitation(
                    inviterName,
                    () => AcceptInviteIfDLCCompatible(lobbyID, dlcRequirements),
                    () => { }
                );
            }
        }

        private void AcceptInviteIfDLCCompatible(CSteamID lobbyID, string dlcRequirements)
        {
            if (!SteamLobbyManager.TryValidateDLCRequirements(dlcRequirements, out string rejectMessage))
            {
                CoopMod.Logger.LogWarning($"[P2P] Invite rejected by DLC requirements: {rejectMessage}");
                if (GUIElements.me != null && GUIElements.me.dialog != null)
                {
                    GUIElements.me.dialog.OpenOK(rejectMessage);
                }
                return;
            }

            // Owner decision 71: refuse the accept before the join request; the dialog path matches the DLC refusal above.
            if (!LocalCoopOnlineMixPolicy.Allows(SteamLobbyManager.Instance.CurrentLocalCoopMixState(), LocalCoopOnlineEntry.AcceptOnlineInvite))
            {
                CoopMod.Logger.LogWarning("[P2P] Refusing invite: local split-screen co-op is on or a Player 2 exists.");
                if (GUIElements.me != null && GUIElements.me.dialog != null)
                {
                    GUIElements.me.dialog.OpenOK(LocalCoopOnlineMixPolicy.RefusalMessage);
                }
                return;
            }

            SteamLobbyManager.Instance.JoinLobby(lobbyID);
        }

        #endregion

        #region Lobby Request (Steam Rich Presence Join)

        private const string LobbyLookupTimeoutMessage =
            "The host did not answer the join request. Make sure they are still hosting, " +
            "then try joining again.";
        private const string LobbyLookupSendFailedMessage =
            "The join request could not be sent to the host. Please try joining again.";
        private const string LobbyLookupUncorrelatedMessage =
            "The host's answer could not be matched to this join request. Both players " +
            "should install the same mod release, then try joining again.";

        /// <summary>
        /// Request lobby info from host (used when joining via Steam Rich Presence).
        /// The request carries a fresh request ID, and only the host's reply that
        /// echoes exactly that ID within the lookup's deadline can start a join. A
        /// new request, even to the same host, retires the previous one.
        /// </summary>
        public void RequestLobbyFromHost(CSteamID hostID)
        {
            if (!SteamManager.Initialized || hostID == CSteamID.Nil) return;
            lobbyLookup.Cancel();

            ulong requestId = CreateNonzeroRandomId();
            byte[] request = LobbyLookupCodec.WriteRequest(requestId);
            if (request == null ||
                !lobbyLookup.Begin(hostID.m_SteamID, requestId, Time.realtimeSinceStartup))
                return;
            AllowPreLobbyPeer(hostID);

            CoopMod.Logger.LogInfo($"[P2P] Requesting lobby info from host {hostID}");
            if (!SendBinary(hostID, request, EP2PSend.k_EP2PSendReliable))
            {
                lobbyLookup.Cancel(requestId);
                CoopMod.Logger.LogWarning($"[P2P] The lobby request to host {hostID} could not be sent");
                GUIElements.me?.dialog?.OpenOK(LobbyLookupSendFailedMessage);
            }
        }

        /// <summary>
        /// The lookup's deadline passed without a matching reply: end it once and
        /// tell the player, instead of leaving the join silently pending.
        /// </summary>
        private void ExpireLobbyLookup()
        {
            if (!lobbyLookup.TryExpire(Time.realtimeSinceStartup, out ulong host)) return;
            CoopMod.Logger.LogWarning($"[P2P] Host {host} did not answer the lobby lookup in time");
            GUIElements.me?.dialog?.OpenOK(LobbyLookupTimeoutMessage);
        }

        /// <summary>
        /// Host responds to lobby request by sending their current lobby ID and
        /// echoing the request's ID. An older client's empty request is answered
        /// with ID zero, so that client can still read the host's versions. Only
        /// the host of the lobby answers: a client of the same lobby keeps the
        /// default Friends visibility (only CreateLobby sets it), so the private
        /// session check below could never refuse there, and its answer would hand
        /// the host's lobby ID to the client's own Steam friends.
        /// </summary>
        private void HandleLobbyRequest(CSteamID senderID, ref MsgReader reader)
        {
            if (!LobbyLookupCodec.TryReadRequest(ref reader, out ulong requestId))
            {
                CoopMod.Logger.LogWarning($"[P2P] Ignoring malformed lobby request from {senderID}");
                return;
            }
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            if (lobbyManager == null || !lobbyManager.IsHost)
            {
                if (receiveFaults.ShouldLog((byte)Op.LobbyRequest, senderID.m_SteamID,
                        Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Ignoring lobby request from {senderID}: this peer is not hosting a lobby");
                return;
            }
            CoopMod.Logger.LogInfo($"[P2P] Received lobby request from {SteamFriends.GetFriendPersonaName(senderID)}");

            var lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil)
            {
                CoopMod.Logger.LogWarning("[P2P] Cannot respond to lobby request - not hosting a lobby");
                return;
            }

            if (SteamLobbyManager.Instance?.AllowsRichPresenceJoin == false)
            {
                CoopMod.Logger.LogWarning("[P2P] Ignoring lobby request because current session is private");
                return;
            }

            byte[] info = LobbyLookupCodec.WriteInfo(lobbyID.m_SteamID,
                SteamFriends.GetPersonaName(), ModConfig.GetDLCRequirementsString(),
                PluginInfo.PLUGIN_VERSION ?? string.Empty, CoopProtocol.Revision,
                SteamLobbyManager.LocalGameBuildToken, SteamLobbyManager.LocalAuthorityConfigToken,
                requestId);
            CoopMod.Logger.LogInfo($"[P2P] Sending lobby info {lobbyID} to {senderID}");
            SendBinary(senderID, info, EP2PSend.k_EP2PSendReliable);
        }

        /// <summary>
        /// Client receives lobby info from host and can now join, but only for
        /// exactly its current lookup: the expected host and the request ID it
        /// sent, within the deadline. What a reply does is decided by
        /// <see cref="LobbyLookupCorrelator.Decide"/>: a reply to a cancelled or
        /// superseded lookup is ignored, and an older host's reply, which carries
        /// no request ID, can only explain why that host cannot be joined.
        /// </summary>
        // The host of a pending lookup can repeat a reply until the lookup ends
        // (at most 30 seconds); only a malformed or stale reply leaves it
        // pending. The lobby owner can also send LobbyInfo to a member at any
        // time: unless a lookup of the owner is pending it is unsolicited and
        // ignored unchecked, and a malformed one is logged like any other. Those lines go through
        // the bounded receive-fault throttle, and only a reply that can join,
        // or explain why not, has its DLC requirements and versions checked.
        private void HandleLobbyInfo(CSteamID senderID, ref MsgReader reader)
        {
            if (!LobbyLookupCodec.TryReadInfo(ref reader, out ulong lobbyIDValue,
                    out string hostName, out string dlcRequirements, out string modVersion,
                    out string protocolRevision, out string gameBuild,
                    out string authorityConfig, out bool hasRequestId, out ulong requestId))
            {
                if (receiveFaults.ShouldLog((byte)Op.LobbyInfo, senderID.m_SteamID,
                        Time.realtimeSinceStartup))
                    CoopMod.Logger.LogWarning($"[P2P] Ignoring malformed lobby info from {senderID}");
                return;
            }

            LobbyLookupCorrelator.Reply reply = lobbyLookup.Match(senderID.m_SteamID,
                hasRequestId, requestId, Time.realtimeSinceStartup);
            try
            {
                bool dlcAccepted = true;
                bool compatible = true;
                string rejectMessage = null;
                string compatibilityRejectMessage = null;
                if (LobbyLookupCorrelator.NeedsContentChecks(reply))
                {
                    dlcAccepted = SteamLobbyManager.TryValidateDLCRequirements(
                        dlcRequirements, out rejectMessage);
                    compatible = SteamLobbyManager.TryValidateHostCompatibility(
                        modVersion, protocolRevision, gameBuild, authorityConfig,
                        out compatibilityRejectMessage);
                }
                CSteamID lobbyID = new CSteamID(lobbyIDValue);
                switch (LobbyLookupCorrelator.Decide(reply, dlcAccepted, compatible))
                {
                    case LobbyLookupCorrelator.ReplyAction.Join:
                    {
                        CoopMod.Logger.LogInfo($"[P2P] Received lobby info from '{hostName}': lobby {lobbyID}");
                        var lobbyMgr = SteamLobbyManager.Instance;
                        if (lobbyMgr != null && (lobbyMgr.IsInLobby || lobbyMgr.IsJoining))
                        {
                            CoopMod.Logger.LogWarning($"[P2P] Ignoring duplicate lobby info - already {(lobbyMgr.IsInLobby ? "in lobby" : "joining")}");
                            return;
                        }
                        lobbyMgr?.JoinLobby(lobbyID);
                        return;
                    }
                    case LobbyLookupCorrelator.ReplyAction.RejectDlc:
                        CoopMod.Logger.LogWarning($"[P2P] Lobby info rejected by DLC requirements: {rejectMessage}");
                        GUIElements.me?.dialog?.OpenOK(rejectMessage);
                        return;
                    case LobbyLookupCorrelator.ReplyAction.RejectCompatibility:
                        CoopMod.Logger.LogWarning(
                            $"[P2P] Lobby info rejected by compatibility check: " +
                            compatibilityRejectMessage.Replace('\n', ' '));
                        GUIElements.me?.dialog?.OpenOK(compatibilityRejectMessage);
                        return;
                    case LobbyLookupCorrelator.ReplyAction.RejectUncorrelated:
                        CoopMod.Logger.LogWarning($"[P2P] Ignoring lobby info from {senderID} without a request ID");
                        GUIElements.me?.dialog?.OpenOK(LobbyLookupUncorrelatedMessage);
                        return;
                    case LobbyLookupCorrelator.ReplyAction.TimedOut:
                        CoopMod.Logger.LogWarning($"[P2P] Lobby info from {senderID} arrived after the lookup's deadline");
                        GUIElements.me?.dialog?.OpenOK(LobbyLookupTimeoutMessage);
                        return;
                    default:
                        if (reply == LobbyLookupCorrelator.Reply.Stale &&
                            receiveFaults.ShouldLog((byte)Op.LobbyInfo, senderID.m_SteamID,
                                Time.realtimeSinceStartup))
                            CoopMod.Logger.LogInfo($"[P2P] Ignoring lobby info from {senderID} for an earlier request");
                        return;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[P2P] Error handling lobby info: {ex.Message}");
            }
        }

        #endregion

        #region Ping/Pong

        /// <summary>
        /// Send a ping to a specific Steam user to measure round-trip latency.
        /// Result arrives asynchronously via OnPingResult event.
        /// </summary>
        public void SendPing(CSteamID target)
        {
            // A released peer is not pinged: recording the ping would re-create the
            // entry the release dropped, and the guarded send refuses it anyway.
            if (!SteamManager.Initialized || IsPeerReleased(target)) return;

            float sendTime = Time.realtimeSinceStartup;
            _pendingPings[target.m_SteamID] = sendTime;

            using (var w = new MsgWriter(Op.Ping))
            {
                w.Write(sendTime);
                SendBinary(target, w.ToArray(), EP2PSend.k_EP2PSendUnreliable);
            }
        }

        /// <summary>
        /// Received a Ping — echo it back as Pong with the same timestamp
        /// </summary>
        private void HandlePing(CSteamID senderID, ref MsgReader reader)
        {
            try
            {
                float senderTimestamp = reader.ReadFloat();
                using (var w = new MsgWriter(Op.Pong))
                {
                    w.Write(senderTimestamp);
                    SendBinary(senderID, w.ToArray(), EP2PSend.k_EP2PSendUnreliable);
                }
            }
            catch { }
        }

        /// <summary>
        /// Received a Pong — calculate RTT and fire event
        /// </summary>
        private void HandlePong(CSteamID senderID, ref MsgReader reader)
        {
            try
            {
                float originalTimestamp = reader.ReadFloat();
                float now = Time.realtimeSinceStartup;

                // Verify this matches a pending ping
                if (_pendingPings.ContainsKey(senderID.m_SteamID))
                {
                    float rtt = (now - originalTimestamp) * 1000f; // Convert to ms
                    int pingMs = Mathf.RoundToInt(rtt);
                    if (pingMs < 0) pingMs = 0;
                    // Keep the measured round trip. The UI treats a multi-second
                    // reply as a stalled host, not as a 9999 ms latency.

                    _pendingPings.Remove(senderID.m_SteamID);
                    CoopMod.Logger.LogDebug($"[P2P] Ping to {SteamFriends.GetFriendPersonaName(senderID)}: {pingMs}ms");
                    OnPingResult?.Invoke(senderID, pingMs);
                }
            }
            catch { }
        }

        #endregion

        #region Game State Messages




        #endregion

        #region Animation State Messages

        /// <summary>
        /// Send a full local player parity snapshot to the lobby host.
        /// Clients use this so the host can apply their stat/buff/action state and
        /// rebroadcast the resulting host-canonical state.
        /// </summary>
        public bool SendPlayerParityToHost(byte[] payload)
        {
            using (var w = new MsgWriter(Op.PlayerParity, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Send a host campaign checkpoint to one admitted peer. Revision
        /// recovery uses this instead of broadcasting a full snapshot to every
        /// lobby member when only one peer is stale.
        /// </summary>
        public bool SendPlayerParityToPeer(CSteamID peer, byte[] payload)
        {
            using (var w = new MsgWriter(Op.PlayerParity, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendBinary(
                    peer,
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Generic helpers to reduce broadcast/handle/send-to-host duplication.
        /// </summary>
        private void BroadcastSyncPayload(Op op, byte[] payload, CSteamID? except = null)
        {
            using (var w = new MsgWriter(op, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable, except);
            }
        }

        private bool BroadcastSyncPayload(Op op, byte[] payload,
            Func<bool> isStillCurrent, CSteamID? except = null)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(op, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable,
                    except, isStillCurrent);
            }
        }

        public bool BroadcastDLCSync(byte[] payload, Func<bool> isStillCurrent) =>
            BroadcastSyncPayload(Op.DLCSync, payload, isStillCurrent);

        public bool BroadcastFishingSync(byte[] payload, Func<bool> isStillCurrent) =>
            BroadcastSyncPayload(Op.FishingSync, payload, isStillCurrent);

        private void SendSyncPayloadToHost(Op op, byte[] payload)
        {
            using (var w = new MsgWriter(op, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleSyncPayload(CSteamID senderID, ref MsgReader reader, Action<CSteamID, byte[]> handler)
        {
            if (!InlineFrameCodecs.TryReadSyncPayload(ref reader, out byte[] payload))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            handler?.Invoke(senderID, payload);
        }

        // A frame no sender writes (short, with bytes left over or with a
        // non-finite value) is dropped before its handler, through the same
        // bounded per-sender/opcode throttle as a faulting payload.
        private void LogMalformedInlineFrame(CSteamID senderID, Op op)
        {
            if (receiveFaults.ShouldLog((byte)op, senderID.m_SteamID, Time.realtimeSinceStartup))
                CoopMod.Logger.LogWarning($"[P2P] Dropped malformed {op} frame from {senderID}");
        }

        /// <summary>
        /// Broadcast a full local player parity snapshot to all lobby members.
        /// </summary>
        public bool BroadcastPlayerParity(byte[] payload, CSteamID? except = null)
        {
            using (var w = new MsgWriter(Op.PlayerParity, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinary(
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable,
                    except);
            }
        }

        private void HandlePlayerParityMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnPlayerParityReceived);

        public void BroadcastPlayerVisualSync(byte[] payload, CSteamID? except = null)
        {
            using (var w = new MsgWriter(Op.PlayerVisualSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendUnreliable, except);
            }
        }

        internal bool BroadcastPlayerVisualSync(byte[] payload, Func<bool> isStillCurrent,
            CSteamID? except = null)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.PlayerVisualSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendUnreliable,
                    except, isStillCurrent);
            }
        }

        private void HandlePlayerVisualSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnPlayerVisualSyncReceived);

        #endregion


        #region WGO Destruction Messages

        /// <summary>
        /// Send WGO destruction to host (client) or broadcast (host)
        /// </summary>
        public void SendWGODestroy(long uniqueId, uint incarnation, bool toHost)
        {
            using (var w = new MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes))
            {
                w.WriteRaw(InlineFrameCodecs.WgoDestroyFields(uniqueId, incarnation, SteamUser.GetSteamID().m_SteamID));

                if (toHost)
                {
                    SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
                }
                else
                {
                    BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
                }
            }
        }

        /// <summary>
        /// Broadcast WGO destruction to all except specified player
        /// </summary>
        public void BroadcastWGODestroy(long uniqueId, uint incarnation, ulong actorSteamId, CSteamID? except = null)
        {
            using (var w = new MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes))
            {
                w.WriteRaw(InlineFrameCodecs.WgoDestroyFields(uniqueId, incarnation, actorSteamId));
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable, except);
            }
        }

        private void HandleWGODestroyMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadWgoDestroy(ref reader, out long uniqueId,
                    out uint incarnation, out ulong actorSteamId))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            OnWGODestroyReceived?.Invoke(senderID, uniqueId, incarnation, actorSteamId);
        }

        // Queue-aware variants retain the legacy wire shape, but expose send
        // refusal and recheck the caller's frozen world/session between peers.
        internal bool TrySendWGODestroy(long uniqueId, uint incarnation, ulong actorSteamId,
            CSteamID recipient, Func<bool> isCurrent)
        {
            if (uniqueId <= 0 || incarnation == 0U || actorSteamId == 0UL ||
                isCurrent == null || !isCurrent()) return false;
            using (var writer = new MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes))
            {
                writer.WriteRaw(InlineFrameCodecs.WgoDestroyFields(uniqueId, incarnation, actorSteamId));
                return isCurrent() && SendBinary(recipient, writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable, 0, isCurrent);
            }
        }

        internal bool TryBroadcastWGODestroy(long uniqueId, uint incarnation, ulong actorSteamId,
            CSteamID? except, Func<bool> isCurrent)
        {
            if (uniqueId <= 0 || incarnation == 0U || actorSteamId == 0UL ||
                isCurrent == null || !isCurrent()) return false;
            var lobby = SteamLobbyManager.Instance;
            if (!SteamManager.Initialized || lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID == CSteamID.Nil)
                return false;
            CSteamID[] peers = GetCurrentAdmittedRemotePeers();
            if (!isCurrent() || !ReferenceEquals(SteamLobbyManager.Instance, lobby)) return false;
            using (var writer = new MsgWriter(Op.WGODestroy, InlineFrameCodecs.WgoDestroyFrameBytes))
            {
                writer.WriteRaw(InlineFrameCodecs.WgoDestroyFields(uniqueId, incarnation, actorSteamId));
                byte[] payload = writer.ToArray();
                bool accepted = true;
                for (int i = 0; i < peers.Length; i++)
                {
                    if (!isCurrent()) return false;
                    if (peers[i] != except && !SendBinary(peers[i], payload,
                            EP2PSend.k_EP2PSendReliable, 0, isCurrent))
                        accepted = false;
                }
                return isCurrent() && accepted;
            }
        }

        #endregion

        #region Inventory Sync Messages

        /// <summary>
        /// Send local inventory/drop changes to the lobby host.
        /// </summary>
        public void SendInventorySyncToHost(byte[] payload)
            => SendSyncPayloadToHost(Op.InventorySync, payload);

        /// <summary>
        /// Send a targeted inventory-operation decision back to its requesting peer.
        /// </summary>
        public void SendInventorySyncToPeer(CSteamID peer, byte[] payload)
        {
            using (var w = new MsgWriter(
                       Op.InventorySync,
                       (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                SendBinary(
                    peer,
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Broadcast host-canonical inventory/drop state to all lobby members.
        /// </summary>
        public void BroadcastInventorySync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.InventorySync, payload, except);

        private void HandleInventorySyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnInventorySyncReceived);

        #endregion

        #region WGO State Sync Messages

        /// <summary>
        /// Broadcast host-canonical WGO lifecycle/state changes to all lobby members.
        /// </summary>
        public void BroadcastWGOStateSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.WGOStateSync, payload, except);

        private void HandleWGOStateSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnWGOStateSyncReceived);

        #endregion

        #region Craft Sync Messages

        // Craft-specific bounded framing lives in SteamP2PManager.Craft.cs.

        #endregion

        #region Tech Sync Messages

        public void SendTechSyncToHost(byte[] payload)
            => SendSyncPayloadToHost(Op.TechSync, payload);

        public bool BroadcastTechSync(byte[] payload, CSteamID? except = null)
        {
            if (payload == null || payload.Length < TechSnapshotCodec.MinimumPayloadBytes ||
                payload.Length > TechSnapshotCodec.MaxPayloadBytes || payload[0] != TechSnapshotCodec.Version)
                return false;
            using (var writer = new MsgWriter(Op.TechSync, payload.Length + 5))
            {
                writer.WriteBytes(payload);
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable, except);
            }
        }

        public void BroadcastTechSyncUnlock(byte[] payload)
            => BroadcastSyncPayload(Op.TechSync, payload, null);

        private void HandleTechSyncMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.TechSync || reader.Remaining < sizeof(int)) return;
            int length = reader.ReadInt32();
            if (length <= 0 || length > TechSnapshotCodec.MaxPayloadBytes || length != reader.Remaining) return;
            byte first = reader.ReadByte();
            if (first == TechSnapshotCodec.Version)
            {
                if (length < TechSnapshotCodec.MinimumPayloadBytes ||
                    TechSync.Instance?.CanReceiveSnapshotFrom(senderID) != true) return;
            }
            else
            {
                // Existing craft/tech/tutorial/presentation event strings are
                // bounded separately; neither legacy nor unknown binary frames
                // may enter this compatibility lane.
                if ((first != (byte)'c' && first != (byte)'t' && first != (byte)'p') ||
                    length > TechSync.MaxLegacyEventBytes ||
                    TechSync.Instance?.CanReceiveLegacyEventFrom(senderID) != true) return;
            }
            byte[] payload = new byte[length];
            payload[0] = first;
            byte[] tail = reader.ReadRawBytes(length - 1);
            Buffer.BlockCopy(tail, 0, payload, 1, tail.Length);
            OnTechSyncReceived?.Invoke(senderID, payload);
        }

        #endregion

        #region Quest Sync Messages

        // Session-enveloped quest snapshots and direct peer events are handled
        // by SteamP2PManager.QuestSnapshots.cs, including strict admission and
        // callback-final guarded reliable queue ownership.

        #endregion

        #region Zone Nav Sync Messages

        // Strict session-enveloped full snapshots and direct-origin events are
        // handled by SteamP2PManager.ZoneNavSnapshots.cs.

        #endregion

        #region Combat Sync Messages

        public void SendCombatSyncToHost(byte[] payload)
            => SendSyncPayloadToHost(Op.CombatSync, payload);

        public bool SendCombatSyncToHost(byte[] payload, Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.CombatSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable,
                    isStillCurrent);
            }
        }

        /// <summary>
        /// Send one combat frame to a single peer. The host drop-claim flow
        /// uses this to answer the claimant with the arbitration result
        /// instead of announcing that decision to the whole lobby.
        /// </summary>
        public bool SendCombatSyncToPeer(CSteamID peer, byte[] payload)
        {
            using (var w = new MsgWriter(Op.CombatSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendBinary(
                    peer,
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        public bool SendCombatSyncToPeer(CSteamID peer, byte[] payload,
            Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.CombatSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendBinary(peer, w.ToArray(),
                    EP2PSend.k_EP2PSendReliable, 0, isStillCurrent);
            }
        }

        public void BroadcastCombatSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.CombatSync, payload, except);

        public bool BroadcastCombatSync(byte[] payload, Func<bool> isStillCurrent,
            CSteamID? except = null) =>
            BroadcastSyncPayload(Op.CombatSync, payload, isStillCurrent, except);

        private void HandleCombatSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnCombatSyncReceived);

        #endregion

        #region Work Indicator Sync Messages

        public void BroadcastWorkIndicatorSync(
            byte[] payload,
            CSteamID? except = null,
            bool reliable = false)
        {
            using (var w = new MsgWriter(
                Op.WorkIndicatorSync,
                (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                BroadcastBinary(
                    w.ToArray(),
                    reliable
                        ? EP2PSend.k_EP2PSendReliable
                        : EP2PSend.k_EP2PSendUnreliable,
                    except);
            }
        }

        internal bool BroadcastWorkIndicatorSync(byte[] payload, bool reliable,
            Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.WorkIndicatorSync,
                (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinary(w.ToArray(),
                    reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable,
                    null, isStillCurrent);
            }
        }

        private void HandleWorkIndicatorSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnWorkIndicatorSyncReceived);

        #endregion

        #region Player Param Sync Messages

        public void SendPlayerParamSyncToHost(byte[] payload)
            => SendSyncPayloadToHost(Op.PlayerParamSync, payload);

        public void BroadcastPlayerParamSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.PlayerParamSync, payload, except);

        private void HandlePlayerParamSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnPlayerParamSyncReceived);

        #endregion

        #region Spawn Sync Messages

        public void SendSpawnSyncToHost(byte[] payload)
            => SendSyncPayloadToHost(Op.SpawnSync, payload);

        public bool SendSpawnSyncToHost(byte[] payload, Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.SpawnSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable,
                    isStillCurrent);
            }
        }

        /// <summary>Send one targeted SpawnSync reply to the peer that owns an intent.</summary>
        public bool SendSpawnSyncToPeer(CSteamID peer, byte[] payload, Func<bool> isStillCurrent)
        {
            if (peer == CSteamID.Nil || isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.SpawnSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendBinary(peer, w.ToArray(), EP2PSend.k_EP2PSendReliable, 0, isStillCurrent);
            }
        }

        public void BroadcastSpawnSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.SpawnSync, payload, except);

        public bool BroadcastSpawnSync(byte[] payload, Func<bool> isStillCurrent,
            CSteamID? except = null) =>
            BroadcastSyncPayload(Op.SpawnSync, payload, isStillCurrent, except);

        /// <summary>
        /// Build-cursor projections are transient and supersede older poses, so they use
        /// Steam unreliable packets instead of occupying the reliable gameplay stream.
        /// </summary>
        public void SendSpawnPreviewToHost(byte[] payload)
        {
            CSteamID lobbyID =
                SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil)
                return;
            CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (!Multiplayer.SpawnSync.PeerSupportsBuildingPreview(hostID))
                return;

            using (var w = new MsgWriter(Op.SpawnSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                SendBinary(
                    hostID,
                    w.ToArray(),
                    EP2PSend.k_EP2PSendUnreliable);
            }
        }

        public void BroadcastSpawnPreview(
            byte[] payload,
            CSteamID? except = null)
        {
            using (var w = new MsgWriter(Op.SpawnSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                byte[] message = w.ToArray();
                CSteamID lobbyID =
                    SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
                if (lobbyID == CSteamID.Nil)
                    return;

                CSteamID localID = SteamUser.GetSteamID();
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
                for (int i = 0; i < memberCount; i++)
                {
                    CSteamID memberID =
                        SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                    if (memberID == localID || memberID == except ||
                        !Multiplayer.SpawnSync.PeerSupportsBuildingPreview(memberID))
                    {
                        continue;
                    }

                    SendBinary(
                        memberID,
                        message,
                        EP2PSend.k_EP2PSendUnreliable);
                }
            }
        }

        private void HandleSpawnSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnSpawnSyncReceived);

        #endregion

        #region Dungeon Sync Messages

        public bool BroadcastDungeonSync(byte[] payload, CSteamID? except = null)
        {
            if (payload == null || payload.Length < DungeonSnapshotCodec.HeaderBytes ||
                payload.Length > DungeonSnapshotCodec.MaxPayloadBytes)
                return false;
            using (var writer = new MsgWriter(Op.DungeonSync, payload.Length + 5))
            {
                writer.WriteBytes(payload);
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable, except);
            }
        }

        private void HandleDungeonSyncMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.DungeonSync || DungeonSync.Instance?.CanReceiveFrom(senderID) != true ||
                reader.Remaining < sizeof(int))
                return;
            int length = reader.ReadInt32();
            if (length < DungeonSnapshotCodec.HeaderBytes || length > DungeonSnapshotCodec.MaxPayloadBytes ||
                length != reader.Remaining)
                return;
            OnDungeonSyncReceived?.Invoke(senderID, reader.ReadRawBytes(length));
        }

        #endregion

        #region Dungeon Entry Messages

        // Body: one DungeonEntryCodec frame. Its meaning is checked by DungeonEntrySync.
        public bool SendDungeonEntryToHost(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > DungeonEntryCodec.MaxWireBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.DungeonEntry, body.Length + 8))
            {
                writer.WriteBytes(body);
                return SendToHost(writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        public bool SendDungeonEntryToPeer(CSteamID peer, byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > DungeonEntryCodec.MaxWireBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.DungeonEntry, body.Length + 8))
            {
                writer.WriteBytes(body);
                return SendBinary(peer, writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        public bool BroadcastDungeonEntry(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > DungeonEntryCodec.MaxWireBodyBytes)
                return false;
            using (var writer = new MsgWriter(Op.DungeonEntry, body.Length + 8))
            {
                writer.WriteBytes(body);
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleDungeonEntryMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.DungeonEntry || reader.Remaining <= 0 ||
                reader.Remaining > DungeonEntryCodec.MaxWireBodyBytes)
                return;
            OnDungeonEntryReceived?.Invoke(senderID, reader.ReadRawBytes(reader.Remaining));
        }

        #endregion

        #region Worker Sync Messages

        public bool BroadcastWorkerSync(byte[] payload, CSteamID? except = null)
        {
            if (payload == null || payload.Length < WorkerRegistryCodec.HeaderBytes ||
                payload.Length > WorkerRegistryCodec.MaxPayloadBytes)
                return false;
            using (var writer = new MsgWriter(Op.WorkerSync, payload.Length + 5))
            {
                writer.WriteBytes(payload);
                return TryBroadcastBinary(writer.ToArray(), EP2PSend.k_EP2PSendReliable, except);
            }
        }

        private void HandleWorkerSyncMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.WorkerSync || WorkerSync.Instance?.CanReceiveFrom(senderID) != true ||
                reader.Remaining < sizeof(int))
                return;
            int length = reader.ReadInt32();
            if (length < WorkerRegistryCodec.HeaderBytes || length > WorkerRegistryCodec.MaxPayloadBytes ||
                length != reader.Remaining)
                return;
            OnWorkerSyncReceived?.Invoke(senderID, reader.ReadRawBytes(length));
        }

        #endregion

        #region Fishing Sync Messages

        public void BroadcastFishingSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.FishingSync, payload, except);

        // A member's report of a species it just discovered goes to the session
        // host only; the callback-final proof refuses a report whose lease ended.
        public bool SendFishingSyncToHost(byte[] payload, Func<bool> isStillCurrent)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.FishingSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable,
                    isStillCurrent);
            }
        }

        private void HandleFishingSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnFishingSyncReceived);

        public void BroadcastFishingPresentation(byte[] payload, bool reliable)
        {
            if (!Multiplayer.FishingPresentationCodec.EnsureWireFieldCoverage() || payload == null) return;
            using (var writer = new MsgWriter(Op.FishingPresentation, (payload?.Length ?? 0) + 8))
            {
                writer.WriteBytes(payload);
                BroadcastBinary(writer.ToArray(), reliable
                    ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable);
            }
        }

        #endregion

        #region DLC Sync Messages

        public void BroadcastDLCSync(byte[] payload, CSteamID? except = null)
            => BroadcastSyncPayload(Op.DLCSync, payload, except);

        private void HandleDLCSyncMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnDLCSyncReceived);

        public void BroadcastWGOTransformSync(byte[] payload, CSteamID? except = null)
        {
            using (var w = new MsgWriter(Op.WGOTransformSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendUnreliable, except);
            }
        }

        internal bool BroadcastWGOTransformSync(byte[] payload, Func<bool> isStillCurrent,
            CSteamID? except = null)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.WGOTransformSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return TryBroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendUnreliable,
                    except, isStillCurrent);
            }
        }

        private void HandleWGOTransformSyncMessage(CSteamID senderID, ref MsgReader reader,
            WorldGenerationEnvelope envelope)
        {
            if (!InlineFrameCodecs.TryReadSyncPayload(ref reader, out byte[] payload))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }

            // The envelope is part of the transform scope. Passing only its
            // payload would force the receiver to guess which admitted
            // predecessor/successor nonce produced these bytes.
            OnWGOTransformSyncReceived?.Invoke(senderID, payload, envelope);
        }

        public bool SendInteractionRequestToHost(byte[] payload)
        {
            using (var w = new MsgWriter(Op.InteractionRequest, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleInteractionRequestMessage(CSteamID senderID, ref MsgReader reader)
            => HandleSyncPayload(senderID, ref reader, OnInteractionRequestReceived);

        public bool SendInteractionZeroHpToHost(byte[] payload)
        {
            using (var w = new MsgWriter(Op.InteractionZeroHp, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                return SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        // The payload is read under the terminal codec's own largest body (91 bytes),
        // so a longer declared length is refused before it is allocated (S13i).
        private void HandleInteractionZeroHpMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadBoundedSyncPayload(ref reader, InteractionTerminalCodec.MaximumPayloadBytes, out byte[] payload))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            OnInteractionZeroHpReceived?.Invoke(senderID, payload);
        }

        public void BroadcastNpcVisualSync(
            byte[] payload,
            CSteamID? except = null,
            bool reliable = false)
        {
            using (var w = new MsgWriter(Op.NpcVisualSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                // Reliable state repairs (for example Bishop placement) must never
                // enter the bounded lossy visual queue on either native or RNET
                // receive paths. Older readers safely ignore this optional tail.
                w.Write(reliable);
                BroadcastBinary(
                    w.ToArray(),
                    reliable
                        ? EP2PSend.k_EP2PSendReliable
                        : EP2PSend.k_EP2PSendUnreliable,
                    except);
            }
        }

        internal bool BroadcastNpcVisualSync(byte[] payload, Func<bool> isStillCurrent,
            CSteamID? except = null, bool reliable = false)
        {
            if (isStillCurrent == null || !isStillCurrent()) return false;
            using (var w = new MsgWriter(Op.NpcVisualSync, (payload?.Length ?? 0) + 8))
            {
                w.WriteBytes(payload ?? new byte[0]);
                w.Write(reliable);
                return TryBroadcastBinary(w.ToArray(),
                    reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable,
                    except, isStillCurrent);
            }
        }

        private void HandleNpcVisualSyncMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadNpcVisualPayload(ref reader, out byte[] payload))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            OnNpcVisualSyncReceived?.Invoke(senderID, payload);
        }

        /// <summary>The host's re-broadcast of an accepted skip: every machine skips on it.</summary>
        public void SendSkipIntro()
        {
            using (var w = new MsgWriter(Op.SkipIntro))
            {
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo("[P2P] Sent SkipIntro");
        }

        /// <summary>A participant's completed hold, sent to the host alone to be judged. Same empty frame.</summary>
        public void SendSkipIntroToHost()
        {
            using (var w = new MsgWriter(Op.SkipIntro))
            {
                SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo("[P2P] Sent SkipIntro to the host");
        }

        private void HandleSkipIntroMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadEmpty(ref reader))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo($"[P2P] Received SkipIntro from {SteamFriends.GetFriendPersonaName(senderID)}");
            OnSkipIntroReceived?.Invoke(senderID);
        }

        public void SendIntroSkipRequest(uint attemptID, bool cancel)
        {
            SendIntroSkipState(
                cancel ? IntroSkipPhase.Cancel : IntroSkipPhase.Request,
                SteamUser.GetSteamID(),
                attemptID,
                0f,
                toHost: true,
                EP2PSend.k_EP2PSendReliable);
        }

        public void BroadcastIntroSkipAuthority(IntroSkipPhase phase, CSteamID ownerID, uint attemptID)
        {
            if (phase != IntroSkipPhase.Grant && phase != IntroSkipPhase.Release)
                return;

            // Only the lobby's host may grant or release the intro skip. Every
            // caller is a host path, so a refusal here means a caller lost track
            // of the lobby; the receivers would refuse the frame anyway.
            SteamLobbyManager introLobby = SteamLobbyManager.Instance;
            if (introLobby == null || !introLobby.IsInLobby || !introLobby.IsHost)
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Refused to send IntroSkipState {phase}: the local player is not the lobby host");
                return;
            }

            SendIntroSkipState(
                phase,
                ownerID,
                attemptID,
                0f,
                toHost: false,
                EP2PSend.k_EP2PSendReliable);
        }

        public void BroadcastIntroSkipProgress(uint attemptID, float progress)
        {
            SendIntroSkipState(
                IntroSkipPhase.Progress,
                SteamUser.GetSteamID(),
                attemptID,
                Mathf.Clamp01(progress),
                toHost: false,
                EP2PSend.k_EP2PSendUnreliable);
        }

        private void SendIntroSkipState(
            IntroSkipPhase phase,
            CSteamID ownerID,
            uint attemptID,
            float progress,
            bool toHost,
            EP2PSend sendType)
        {
            using (var w = new MsgWriter(Op.IntroSkipState, 20))
            {
                w.Write((byte)phase);
                w.Write(ownerID.m_SteamID);
                w.Write(attemptID);
                w.Write(progress);

                if (toHost)
                    SendToHost(w.ToArray(), sendType);
                else
                    BroadcastBinary(w.ToArray(), sendType);
            }
        }

        private void HandleIntroSkipStateMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadIntroSkipState(ref reader, out byte rawPhase, out ulong ownerSteamId,
                    out uint attemptID, out float progress))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }

            var phase = (IntroSkipPhase)rawPhase;
            var ownerID = new CSteamID(ownerSteamId);

            if (phase > IntroSkipPhase.Release || ownerID == CSteamID.Nil || attemptID == 0 ||
                float.IsNaN(progress) || float.IsInfinity(progress))
            {
                CoopMod.Logger.LogWarning($"[P2P] Ignoring invalid IntroSkipState from {senderID}");
                return;
            }

            OnIntroSkipStateReceived?.Invoke(senderID, phase, ownerID, attemptID, Mathf.Clamp01(progress));
        }

        #endregion

        #region Dialogue Messages

        /// <summary>
        /// Send dialogue start notification
        /// </summary>
        public void SendDialogueStart(string npcId)
        {
            using (var w = new MsgWriter(Op.DialogueStart))
            {
                w.Write(npcId ?? "");
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Send dialogue advance notification
        /// </summary>
        public void SendDialogueAdvance()
        {
            using (var w = new MsgWriter(Op.DialogueAdvance))
            {
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// The dialogue owner's advance to one player, naming the player whose
        /// click it was (the speaker of the next player line).
        /// </summary>
        public bool SendDialogueAdvanceTo(CSteamID recipientID, ulong lineSpeakerSteamId)
        {
            using (var w = new MsgWriter(Op.DialogueAdvance))
            {
                w.Write(lineSpeakerSteamId);
                return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Send dialogue end notification
        /// </summary>
        public void SendDialogueEnd()
        {
            using (var w = new MsgWriter(Op.DialogueEnd))
            {
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Send dialogue choice notification
        /// </summary>
        public void SendDialogueChoice(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            if (menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                menuGeneration > MaximumDialogueMenuGeneration)
            {
                CoopMod.Logger.LogWarning(
                    "[P2P] Refused DialogueChoice without a valid menu " +
                    "generation");
                return;
            }

            using (var w = new MsgWriter(Op.DialogueChoice))
            {
                w.Write(DialogueMenuLifetimeMagic);
                w.Write(menuOwnerSteamId);
                w.Write(menuGeneration);
                w.Write(choiceIndex);
                w.Write(choiceText ?? "");
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        public void SendDialogueOptions(
            ulong menuGeneration,
            List<AnswerVisualData> answers,
            bool showToLeft)
        {
            if (menuGeneration == 0UL ||
                menuGeneration > MaximumDialogueMenuGeneration ||
                answers == null || answers.Count == 0)
            {
                if (menuGeneration == 0UL ||
                    menuGeneration > MaximumDialogueMenuGeneration)
                {
                    CoopMod.Logger.LogWarning(
                        "[P2P] Refused DialogueOptions without a valid menu " +
                        "generation");
                }
                return;
            }

            using (var w = new MsgWriter(Op.DialogueOptions, 1024))
            {
                w.Write(DialogueMenuLifetimeMagic);
                w.Write(menuGeneration);
                w.Write(showToLeft);
                int count = Math.Min(answers.Count, 64);
                w.Write((byte)count);
                for (int i = 0; i < count; i++)
                    WriteAnswerVisualData(w, answers[i], 0);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        public void SendDialogueHover(int choiceIndex)
        {
            using (var w = new MsgWriter(Op.DialogueHover))
            {
                w.Write(choiceIndex);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private static void WriteAnswerVisualData(
            MsgWriter writer,
            AnswerVisualData answer,
            int depth)
        {
            answer = answer ?? new AnswerVisualData();
            bool multiple = answer is MultipleAnswerVisualData && depth == 0;
            writer.Write(multiple);
            writer.Write(answer.id ?? "");
            writer.Write(answer.icon_price ?? "");
            writer.Write(answer.icon_lock ?? "");
            writer.Write(answer.icon_reward ?? "");
            writer.Write(answer.can_be_picked);
            writer.Write(answer.inside_price_is_red);
            writer.Write(answer.price_txt ?? "");
            writer.Write(answer.icon_price_quality ?? "");
            writer.Write(answer.icon_reward_quality ?? "");
            writer.Write(answer.icon_lock_quality ?? "");
            writer.Write(answer.n_price);
            writer.Write(answer.n_reward);
            writer.Write(answer.n_lock);

            int childCount = multiple && answer.answer_visual_datas != null
                ? Math.Min(answer.answer_visual_datas.Count, 32)
                : 0;
            writer.Write((byte)childCount);
            for (int i = 0; i < childCount; i++)
                WriteAnswerVisualData(writer, answer.answer_visual_datas[i], depth + 1);
        }

        /// <summary>
        /// Send speech bubble text
        /// </summary>
        public void SendDialogueBubble(string speakerId, string text)
        {
            using (var w = new MsgWriter(Op.DialogueBubble))
            {
                w.Write(speakerId ?? "");
                w.Write(text ?? "");
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// The speaker closed their own contextual line: every copy of it closes
        /// too. Same frame as the line, with a trailing closed flag.
        /// </summary>
        public void SendDialogueBubbleClosed(string speakerId, string text)
        {
            using (var w = new MsgWriter(Op.DialogueBubble))
            {
                w.Write(speakerId ?? "");
                w.Write(text ?? "");
                w.Write((byte)1);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Legacy dialogue message support (for DialogueSync compatibility)
        /// </summary>
        public bool SendDialogueMessage(CSteamID recipientID, string message)
        {
            if (message.StartsWith("DLG_START:"))
            {
                string npcId = message.Substring("DLG_START:".Length);
                using (var w = new MsgWriter(Op.DialogueStart))
                {
                    w.Write(npcId);
                    return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                }
            }
            else if (message == "DLG_ADVANCE")
            {
                using (var w = new MsgWriter(Op.DialogueAdvance))
                {
                    return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                }
            }
            else if (message == "DLG_END")
            {
                using (var w = new MsgWriter(Op.DialogueEnd))
                {
                    return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                }
            }
            else if (message.StartsWith("DLG_CHOICE:"))
            {
                string data = message.Substring("DLG_CHOICE:".Length);
                string[] parts = data.Split(new[] { '|' }, 4);
                if (parts.Length == 4 &&
                    ulong.TryParse(parts[0], out ulong menuOwnerSteamId) &&
                    menuOwnerSteamId != 0UL &&
                    ulong.TryParse(parts[1], out ulong menuGeneration) &&
                    menuGeneration != 0UL &&
                    menuGeneration <= MaximumDialogueMenuGeneration &&
                    int.TryParse(parts[2], out int index))
                {
                    using (var w = new MsgWriter(Op.DialogueChoice))
                    {
                        w.Write(DialogueMenuLifetimeMagic);
                        w.Write(menuOwnerSteamId);
                        w.Write(menuGeneration);
                        w.Write(index);
                        w.Write(parts[3]);
                        return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                    }
                }
            }
            else if (message.StartsWith("DLG_BUBBLE:"))
            {
                string data = message.Substring("DLG_BUBBLE:".Length);
                string[] parts = data.Split('|');
                if (parts.Length >= 2)
                {
                    using (var w = new MsgWriter(Op.DialogueBubble))
                    {
                        w.Write(parts[0]);
                        w.Write(parts[1]);
                        return SendBinary(recipientID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                    }
                }
            }

            CoopMod.Logger.LogWarning($"[P2P] Unknown dialogue message format: {message}");
            return false;
        }

        #endregion

        #region Chat Messages

        /// <summary>
        /// Send chat message to all lobby members
        /// </summary>
        public void SendChatMessage(string message)
        {
            using (var w = new MsgWriter(Op.ChatMessage))
            {
                w.Write(message ?? "");
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        private void HandleChatMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadChatMessage(ref reader, out string message))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            OnChatMessageReceived?.Invoke(senderID, message);
        }

        #endregion

        #region Cosmetics Messages

        /// <summary>
        /// Request cosmetics data from a player
        /// </summary>
        public void RequestCosmetics(CSteamID targetID)
        {
            using (var w = new MsgWriter(Op.CosmeticsRequest))
            {
                SendBinary(targetID, w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
        }

        #endregion

        #region Cutscene/FlowScript Sync Messages

        /// <summary>
        /// Broadcast a FlowScript trigger to all lobby members.
        /// Used to sync cutscenes (e.g., Gerry's appearance after grave digging).
        /// The run number names this one run of the script: the matching finish carries the same
        /// number, so a late finish of an earlier run cannot end a later run of the same script.
        /// A zero run number is never sent.
        /// </summary>
        public void SendCutsceneSync(string scriptName, Vector3 originWorldPos, byte facing, string originZoneId,
            uint runId, bool lateJoin)
        {
            if (runId == 0U)
            {
                CoopMod.Logger.LogWarning($"[P2P] Not sending CutsceneSync for '{scriptName}': it has no run number");
                return;
            }

            using (var w = new MsgWriter(Op.CutsceneSync))
            {
                w.Write(scriptName ?? "");
                w.Write(originWorldPos);
                w.Write(facing);
                w.Write(originZoneId ?? "");
                w.Write(runId);
                w.Write(lateJoin ? InlineFrameCodecs.CutsceneStartLateJoinFlag : (byte)0);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo($"[P2P] Sent CutsceneSync: {scriptName}, run={runId}, origin={originWorldPos}, facing={facing}, zone='{originZoneId}', lateJoin={lateJoin}");
        }

        private void HandleCutsceneSyncMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadCutsceneSync(ref reader, out string scriptName,
                    out Vector3 originWorldPos, out byte facing, out string originZoneId,
                    out uint runId, out bool lateJoin))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }

            CoopMod.Logger.LogInfo($"[P2P] Received CutsceneSync from {SteamFriends.GetFriendPersonaName(senderID)}: {scriptName}, run={runId}, origin={originWorldPos}, facing={facing}, zone='{originZoneId}', lateJoin={lateJoin}");
            OnCutsceneSyncReceived?.Invoke(senderID, scriptName, originWorldPos, facing, originZoneId, runId, lateJoin);
        }

        /// <summary>
        /// Tell the remote player to walk their local character over to our position and face a direction.
        /// Used so the absent player visibly arrives at the cutscene instead of being teleported.
        /// </summary>
        public void SendCutsceneWalkTo(Vector3 diggerWorldPos, byte facing)
        {
            using (var w = new MsgWriter(Op.CutsceneWalkTo))
            {
                w.Write(diggerWorldPos);
                w.Write(facing);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo($"[P2P] Sent CutsceneWalkTo: pos={diggerWorldPos}, facing={facing}");
        }

        private void HandleCutsceneWalkToMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadCutsceneWalkTo(ref reader, out Vector3 diggerPos, out byte facing))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo($"[P2P] Received CutsceneWalkTo from {SteamFriends.GetFriendPersonaName(senderID)}: pos={diggerPos}, facing={facing}");
            OnCutsceneWalkToReceived?.Invoke(senderID, diggerPos, facing);
        }

        public void SendCutsceneCamera(CutsceneCameraState state)
        {
            if (state == null)
                return;

            using (var w = new MsgWriter(Op.CutsceneCamera))
            {
                w.Write(state.FlyBack);
                w.Write(state.TargetUniqueId);
                w.Write(state.TargetCustomTag ?? "");
                w.Write(state.TargetObjId ?? "");
                w.Write(state.TargetName ?? "");
                w.Write(state.TargetRelativePath ?? "");
                w.Write(state.TargetPosition);
                w.Write(state.Duration);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }

            string action = state.FlyBack
                ? "back"
                : $"to '{state.TargetObjId}'/'{state.TargetName}' (uid={state.TargetUniqueId})";
            CoopMod.Logger.LogInfo($"[P2P] Sent CutsceneCamera {action}, duration={state.Duration:F2}");
        }

        private void HandleCutsceneCameraMessage(
            CSteamID senderID,
            ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadCutsceneCamera(ref reader, out CutsceneCameraState state))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }

            string action = state.FlyBack
                ? "back"
                : $"to '{state.TargetObjId}'/'{state.TargetName}' (uid={state.TargetUniqueId})";
            CoopMod.Logger.LogInfo(
                $"[P2P] Received CutsceneCamera from " +
                $"{SteamFriends.GetFriendPersonaName(senderID)}: {action}, " +
                $"duration={state.Duration:F2}");
            OnCutsceneCameraReceived?.Invoke(senderID, state);
        }

        /// <summary>
        /// Broadcast that one run of a FlowScript finished. The run number is the one this machine
        /// sent with that run's CutsceneSync; a zero run number is never sent.
        /// </summary>
        public void SendCutsceneComplete(string scriptName, Vector3 originWorldPos, string originZoneId, uint runId)
        {
            if (runId == 0U)
            {
                CoopMod.Logger.LogWarning($"[P2P] Not sending CutsceneComplete for '{scriptName}': it has no run number");
                return;
            }

            using (var w = new MsgWriter(Op.CutsceneComplete))
            {
                w.Write(scriptName ?? "");
                w.Write(originWorldPos);
                w.Write(originZoneId ?? "");
                w.Write(runId);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo($"[P2P] Sent CutsceneComplete: {scriptName}, run={runId}, origin={originWorldPos}, zone='{originZoneId}'");
        }

        private void HandleCutsceneCompleteMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadCutsceneComplete(ref reader, out string scriptName,
                    out Vector3 originWorldPos, out string originZoneId, out uint runId))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo($"[P2P] Received CutsceneComplete from {SteamFriends.GetFriendPersonaName(senderID)}: {scriptName}, run={runId}, origin={originWorldPos}, zone='{originZoneId}'");
            OnCutsceneCompleteReceived?.Invoke(senderID, scriptName, originWorldPos, originZoneId, runId);
        }

        /// <summary>
        /// Broadcast an NPC interaction so the remote machine replays it (keeps dialogue/walk-off/
        /// corpse-drop state in sync).
        /// </summary>
        public void SendNpcInteraction(
            string customTag,
            string objId,
            Vector3 npcWorldPos,
            string originZoneId = "",
            CSteamID? interactionOwner = null)
        {
            CSteamID owner = interactionOwner ?? SteamUser.GetSteamID();
            using (var w = new MsgWriter(Op.NpcInteraction))
            {
                w.Write(customTag ?? "");
                w.Write(objId ?? "");
                w.Write(npcWorldPos);
                w.Write(originZoneId ?? "");
                w.Write(owner.m_SteamID);
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo($"[P2P] Sent NpcInteraction: tag='{customTag}', obj_id='{objId}', pos={npcWorldPos}, zone='{originZoneId}', owner={owner}");
        }

        /// <summary>
        /// Send a client NPC-interaction request only to the lobby host. Spectators
        /// receive the host's approval broadcast, not an unvalidated request.
        /// </summary>
        public bool SendNpcInteractionToHost(
            string customTag,
            string objId,
            Vector3 npcWorldPos,
            string originZoneId = "")
        {
            CSteamID owner = SteamUser.GetSteamID();
            using (var w = new MsgWriter(Op.NpcInteraction))
            {
                w.Write(customTag ?? "");
                w.Write(objId ?? "");
                w.Write(npcWorldPos);
                w.Write(originZoneId ?? "");
                w.Write(owner.m_SteamID);
                bool sent = SendToHost(
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent NpcInteraction request to host: tag='{customTag}', " +
                    $"obj_id='{objId}', pos={npcWorldPos}, zone='{originZoneId}', sent={sent}");
                return sent;
            }
        }

        private void HandleNpcInteractionMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadNpcInteraction(ref reader, out string tag, out string objId,
                    out Vector3 pos, out string originZoneId, out bool hasOwner, out ulong ownerSteamId))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CSteamID interactionOwner = hasOwner ? new CSteamID(ownerSteamId) : senderID;
            bool hasScope = pos != Vector3.zero || !string.IsNullOrEmpty(originZoneId);
            CoopMod.Logger.LogInfo($"[P2P] Received NpcInteraction from {SteamFriends.GetFriendPersonaName(senderID)}: tag='{tag}', obj_id='{objId}', pos={pos}, zone='{originZoneId}', hasScope={hasScope}, owner={interactionOwner}");
            OnNpcInteractionReceived?.Invoke(
                senderID,
                tag,
                objId,
                pos,
                originZoneId,
                hasScope,
                interactionOwner);
        }

        public void SendNpcInteractionComplete(string customTag, string objId)
        {
            using (var w = new MsgWriter(Op.NpcInteractionComplete))
            {
                w.Write(customTag ?? "");
                w.Write(objId ?? "");
                BroadcastBinary(
                    w.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo(
                $"[P2P] Sent NpcInteractionComplete: tag='{customTag}', obj_id='{objId}'");
        }

        private void HandleNpcInteractionCompleteMessage(
            CSteamID senderID,
            ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadNpcInteractionComplete(ref reader, out string tag, out string objId))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo(
                $"[P2P] Received NpcInteractionComplete from " +
                $"{SteamFriends.GetFriendPersonaName(senderID)}: " +
                $"tag='{tag}', obj_id='{objId}'");
            OnNpcInteractionCompleteReceived?.Invoke(senderID, tag, objId);
        }

        /// <summary>
        /// Client -> host: please send me your save slot list (used to mirror host's saves in lobby UI).
        /// </summary>
        public bool SendHostSaveListRequest()
        {
            using (var w = new MsgWriter(Op.HostSaveListRequest))
            {
                bool ok = SendToHost(w.ToArray(), EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo($"[P2P] Sent HostSaveListRequest (ok={ok})");
                return ok;
            }
        }

        /// <summary>
        /// Host -> client: send the save slot list plus the currently-selected filename.
        /// </summary>
        public bool SendHostSaveList(CSteamID target, System.Collections.Generic.List<HostSaveEntryWire> entries, string selectedFilename)
        {
            if (entries == null) entries = new System.Collections.Generic.List<HostSaveEntryWire>();
            using (var w = new MsgWriter(Op.HostSaveList, 512))
            {
                bool hasSelection = selectedFilename != null;
                w.Write(hasSelection);
                if (hasSelection)
                {
                    w.Write(selectedFilename);
                }
                w.Write((ushort)entries.Count);
                foreach (var e in entries)
                {
                    w.Write(e.Filename ?? "");
                    w.Write(e.RealTime ?? "");
                    w.Write(e.Stats ?? "");
                    w.Write(e.GameTime);
                    w.Write(e.Version);
                }
                bool ok = SendBinary(target, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent HostSaveList to {SteamFriends.GetFriendPersonaName(target)}: " +
                    $"{entries.Count} entries, selected='{selectedFilename ?? "<none>"}' (ok={ok})");
                return ok;
            }
        }

        private void HandleHostSaveListMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadHostSaveList(ref reader,
                    out System.Collections.Generic.List<HostSaveEntryWire> list, out string selected))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo(
                $"[P2P] Received HostSaveList from {SteamFriends.GetFriendPersonaName(senderID)}: " +
                $"{list.Count} entries, selected='{selected ?? "<none>"}'");
            OnHostSaveListReceived?.Invoke(senderID, list, selected);
        }

        /// <summary>
        /// Host -> all clients: broadcast the filename of the currently-selected save slot ("" = New Game).
        /// </summary>
        public void BroadcastHostSaveSelected(string selectedFilename)
        {
            using (var w = new MsgWriter(Op.HostSaveSelected))
            {
                w.Write(selectedFilename ?? "");
                BroadcastBinary(w.ToArray(), EP2PSend.k_EP2PSendReliable);
            }
            CoopMod.Logger.LogInfo($"[P2P] Broadcast HostSaveSelected: '{selectedFilename}'");
        }

        private void HandleHostSaveSelectedMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!InlineFrameCodecs.TryReadHostSaveSelected(ref reader, out string selected))
            {
                LogMalformedInlineFrame(senderID, reader.Op);
                return;
            }
            CoopMod.Logger.LogInfo($"[P2P] Received HostSaveSelected from {SteamFriends.GetFriendPersonaName(senderID)}: '{selected}'");
            OnHostSaveSelectedReceived?.Invoke(senderID, selected);
        }

        /// <summary>
        /// Host -> client: ask the target client to leave the lobby. Steam lobbies do not expose a
        /// direct force-kick API, so clients running this mod honor this control packet.
        /// </summary>
        public bool SendLobbyKick(CSteamID target, string reason)
        {
            if (target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                SteamLobbyManager.Instance?.IsHost != true ||
                !IsExactCurrentLobbyOwner(SteamUser.GetSteamID()))
            {
                return false;
            }

            string boundedReason = reason ?? string.Empty;
            if (boundedReason.Length > MaxLobbyKickReasonCharacters)
            {
                CoopMod.Logger.LogWarning(
                    "[P2P] Refused to send an oversized LobbyKick reason");
                return false;
            }

            using (var w = new MsgWriter(Op.LobbyKick, 96))
            {
                w.Write(boundedReason);
                bool ok = SendBinary(target, w.ToArray(), EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo($"[P2P] Sent LobbyKick to {SteamFriends.GetFriendPersonaName(target)} ({target}), ok={ok}");
                return ok;
            }
        }

        private void HandleLobbyKickMessage(CSteamID senderID, ref MsgReader reader)
        {
            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            if (lobbyManager == null || lobbyManager.IsHost ||
                !IsExactCurrentLobbyOwner(senderID))
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped LobbyKick from non-owner {senderID}");
                return;
            }

            string reason;
            try
            {
                reason = reader.ReadString();
                if (reason.Length > MaxLobbyKickReasonCharacters ||
                    reader.Remaining != 0)
                {
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Dropped malformed LobbyKick from {senderID}");
                    return;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[P2P] Dropped malformed LobbyKick from {senderID}: " +
                    ex.GetType().Name);
                return;
            }

            CoopMod.Logger.LogInfo($"[P2P] Received LobbyKick from {SteamFriends.GetFriendPersonaName(senderID)}: {reason}");
            OnLobbyKickReceived?.Invoke(senderID, reason);
        }

        /// <summary>
        /// Client -> host: request an item grant for a current session player.
        /// The host authenticates the sender and revalidates cheats, target, item,
        /// and amount before applying or forwarding the request.
        /// </summary>
        public bool SendDebugGiveRequest(
            CSteamID target,
            string itemId,
            int amount)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                string.IsNullOrWhiteSpace(itemId) || itemId.Length > 128 ||
                amount < 1 || amount > 999)
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugGiveRequest, 160))
            {
                writer.Write(target.m_SteamID);
                writer.Write(amount);
                writer.Write(itemId);
                bool sent = SendToHost(
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent DebugGiveRequest to host: target={target}, " +
                    $"item='{itemId}', amount={amount}, sent={sent}");
                return sent;
            }
        }

        /// <summary>
        /// Host -> target client: tell the peer that owns the target player to add
        /// the item to its local MainGame player inventory.
        /// </summary>
        public bool SendDebugGiveGrant(
            CSteamID target,
            string itemId,
            int amount)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                string.IsNullOrWhiteSpace(itemId) || itemId.Length > 128 ||
                amount < 1 || amount > 999)
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugGiveGrant, 152))
            {
                writer.Write(amount);
                writer.Write(itemId);
                bool sent = SendBinary(
                    target,
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent DebugGiveGrant to {target}: item='{itemId}', " +
                    $"amount={amount}, sent={sent}");
                return sent;
            }
        }

        /// <summary>
        /// Host -> requesting client: surface whether the host accepted or rejected
        /// the request. Delivery means the grant was queued reliably; the target
        /// still decides whether its local inventory can accept the item.
        /// </summary>
        public bool SendDebugGiveResult(
            CSteamID target,
            bool accepted,
            string message)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                string.IsNullOrWhiteSpace(message) || message.Length > 512)
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugGiveResult, 256))
            {
                writer.Write(accepted);
                writer.Write(message ?? string.Empty);
                return SendBinary(
                    target,
                    writer.ToArray(),
                    EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// The session epoch a kill intent is bound to: the epoch of the current
        /// actor-operation binding for this lobby, held by the lobby owner and
        /// installed by every member from the owner's lobby metadata. False when
        /// no bound session exists, so the caller refuses rather than guesses.
        /// </summary>
        public bool TryGetKillSessionEpoch(out ulong epoch)
        {
            epoch = 0UL;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID == CSteamID.Nil)
                return false;

            if (!ActorOperationSession.TryGetCurrent(
                    lobby.CurrentLobbyID.m_SteamID,
                    SteamUser.GetSteamID().m_SteamID,
                    lobby.GetLobbyOwner().m_SteamID,
                    out ActorOperationSessionBinding binding,
                    out ActorOperationSessionFailure _) ||
                binding == null || binding.Epoch == 0UL)
            {
                return false;
            }

            epoch = binding.Epoch;
            return true;
        }

        /// <summary>
        /// Client -> host: ask the host to authorize a kill of a current session
        /// player. The host revalidates the sender, the epoch, the cheats setting
        /// and the target before it applies or forwards the request.
        /// </summary>
        public bool SendDebugKillRequest(CSteamID target, ulong epoch, ulong intentId)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                !KillCommandPolicy.TryValidateIntent(epoch, SteamUser.GetSteamID().m_SteamID, intentId, out _))
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugKillRequest, KillCommandPolicy.MaxKillRequestPacketBytes))
            {
                writer.Write(KillCommandPolicy.IntentFrameVersion);
                writer.Write(epoch);
                writer.Write(intentId);
                writer.Write(target.m_SteamID);
                byte[] payload = writer.ToArray();
                if (payload.Length != KillCommandPolicy.MaxKillRequestPacketBytes)
                    return false;
                bool sent = SendToHost(payload, EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent DebugKillRequest to host: target={target}, " +
                    $"intent={intentId:X16}, sent={sent}");
                return sent;
            }
        }

        /// <summary>
        /// Host -> target client: tell the peer that owns the target player to run
        /// the native zero-HP death on its own character. The epoch and intent ID
        /// bind the grant to one decision; the requester is only a label.
        /// </summary>
        public bool SendDebugKillGrant(CSteamID target, CSteamID requester, ulong epoch, ulong intentId)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                requester == CSteamID.Nil || !IsCurrentLobbyMember(requester) ||
                !KillCommandPolicy.TryValidateIntent(epoch, requester.m_SteamID, intentId, out _))
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugKillGrant, KillCommandPolicy.MaxKillGrantPacketBytes))
            {
                writer.Write(KillCommandPolicy.IntentFrameVersion);
                writer.Write(epoch);
                writer.Write(requester.m_SteamID);
                writer.Write(intentId);
                byte[] payload = writer.ToArray();
                if (payload.Length != KillCommandPolicy.MaxKillGrantPacketBytes)
                    return false;
                bool sent = SendBinary(target, payload, EP2PSend.k_EP2PSendReliable);
                CoopMod.Logger.LogInfo(
                    $"[P2P] Sent DebugKillGrant to {target}: requester={requester}, " +
                    $"intent={intentId:X16}, sent={sent}");
                return sent;
            }
        }

        /// <summary>
        /// Host -> issuer: the stage of one intent the host decided or the target
        /// reported. Delivery means the notice was queued reliably.
        /// </summary>
        public bool SendDebugKillResult(
            CSteamID target,
            ulong epoch,
            ulong intentId,
            KillIntentStage stage,
            string message)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost ||
                target == CSteamID.Nil || target == SteamUser.GetSteamID() ||
                !IsCurrentLobbyMember(target) ||
                !KillCommandPolicy.IsHostResultStage(stage) ||
                !KillCommandPolicy.TryValidateIntent(epoch, target.m_SteamID, intentId, out _) ||
                !KillCommandPolicy.TryValidateKillResultMessage(message, out _))
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugKillResult, 256))
            {
                writer.Write(KillCommandPolicy.IntentFrameVersion);
                writer.Write(epoch);
                writer.Write(intentId);
                writer.Write((byte)stage);
                writer.Write(message);
                byte[] payload = writer.ToArray();
                if (payload.Length > KillCommandPolicy.MaxKillResultPacketBytes)
                    return false;
                return SendBinary(target, payload, EP2PSend.k_EP2PSendReliable);
            }
        }

        /// <summary>
        /// Target -> host: the stage the target reached for a grant it received,
        /// executed or refused. The host forwards it to the issuer only when the
        /// intent is one it approved and the sender is that intent's target.
        /// </summary>
        public bool SendDebugKillOutcome(
            ulong epoch,
            CSteamID requester,
            ulong intentId,
            KillIntentStage stage,
            string message)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                requester == CSteamID.Nil ||
                !KillCommandPolicy.IsTargetOutcomeStage(stage) ||
                !KillCommandPolicy.TryValidateIntent(epoch, requester.m_SteamID, intentId, out _) ||
                !KillCommandPolicy.TryValidateKillResultMessage(message, out _))
            {
                return false;
            }

            using (var writer = new MsgWriter(Op.DebugKillOutcome, 256))
            {
                writer.Write(KillCommandPolicy.IntentFrameVersion);
                writer.Write(epoch);
                writer.Write(requester.m_SteamID);
                writer.Write(intentId);
                writer.Write((byte)stage);
                writer.Write(message);
                byte[] payload = writer.ToArray();
                if (payload.Length > KillCommandPolicy.MaxKillOutcomePacketBytes)
                    return false;
                return SendToHost(payload, EP2PSend.k_EP2PSendReliable);
            }
        }

        #endregion

        #region P2P Session Management

        private void OnP2PSessionRequest(P2PSessionRequest_t callback)
        {
            CSteamID remoteID = callback.m_steamIDRemote;
            if (peerReleases.IsReleased(remoteID.m_SteamID))
                return;
            string remoteName = SteamFriends.GetFriendPersonaName(remoteID);

            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            bool currentLobbyMember = IsCurrentLobbyMember(remoteID);
            bool sessionRequestAllowed;
            if (currentLobbyMember)
            {
                bool compatibilityValidated =
                    lobbyManager.IsPeerCompatibilityValidated(remoteID);
                bool localIsExactHost = lobbyManager.IsHost &&
                    IsExactCurrentLobbyOwner(SteamUser.GetSteamID());
                bool remoteIsExactOwner = !lobbyManager.IsHost &&
                    IsExactCurrentLobbyOwner(remoteID);
                sessionRequestAllowed = compatibilityValidated ||
                    localIsExactHost || remoteIsExactOwner;
            }
            else
            {
                sessionRequestAllowed = IsPreLobbyPeerAllowed(remoteID);
            }

            if (!sessionRequestAllowed)
            {
                CoopMod.Logger.LogWarning($"[P2P] Rejected unauthorized P2P session request from {remoteName} ({remoteID})");
                return;
            }

            bool accepted = SteamNetworking.AcceptP2PSessionWithUser(remoteID);
            if (accepted)
                sessionPeers.Add(remoteID.m_SteamID);
            CoopMod.Logger.LogInfo(
                $"[P2P] Raw Steam session request from {remoteName}: " +
                $"{(accepted ? "accepted" : "failed")}; application " +
                "admission remains compatibility-gated");
        }

        public void CloseP2PSession(CSteamID userID)
        {
            if (!SteamManager.Initialized) return;
            SteamNetworking.CloseP2PSessionWithUser(userID);
            sessionPeers.Remove(userID.m_SteamID);
            CoopMod.Logger.LogInfo($"[P2P] Closed P2P session with {SteamFriends.GetFriendPersonaName(userID)}");
        }

        public bool HasActiveConnection(CSteamID userID)
        {
            if (!SteamManager.Initialized) return false;
            P2PSessionState_t sessionState;
            return SteamNetworking.GetP2PSessionState(userID, out sessionState);
        }

        #endregion
    }
}
