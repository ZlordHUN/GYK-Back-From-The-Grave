using UnityEngine;
using Steamworks;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.UI;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Manages online co-op session - spawning remote players, syncing positions, etc.
    /// Host: Spawns remote player for each client, sends position updates
    /// Client: Spawns remote player for host, receives position updates
    /// </summary>
    public partial class OnlineCoopManager : MonoBehaviour
    {
        private static OnlineCoopManager _instance;
        public static OnlineCoopManager Instance => _instance;
        
        // The local player (Player 1)
        private PlayerComponent localPlayer;
        // A typed native-startup host activation holds this exact operation
        // claim across callback-capable peer construction. A replacement call
        // cannot reuse the same manager until the owner either commits or
        // releases its claim.
        private object nativeStartupHostActivationClaim;
        // The exact remote record promoted by a native-startup activation is
        // retained until its receipt completes or is retired.
        private SecondaryRemotePeer nativeStartupHostActivationPeerRecord;
        
        // PlayerComponent.SpawnPlayer initializes a non-local character before
        // returning the component that can be registered in the peer tables.
        // Keep that narrow synchronous interval explicit so Harmony can identify
        // the character as a session actor while vanilla initialization runs.
        private int sessionActorSpawnDepth;

        // This is the single runtime record for every remote avatar. The old
        // primary fields below are compatibility projections into the selected
        // record; they do not keep an independent avatar or pose.
        private sealed class SecondaryRemotePeer
        {
            public PeerSessionKey Key;
            public CharacterActorContext ActorContext;
            public CSteamID LobbyID;
            public object LobbyInstance;
            public object TransportInstance;
            public object MainGameInstance;
            public object SaveIdentity;
            public object SaveSlotIdentity;
            public object WorldRootIdentity;
            public object LocalWorldPlayerIdentity;
            public object LocalPlayerComponentIdentity;
            public ulong WorldGenerationId;
            public CSteamID SteamID => new CSteamID(Key.SteamId);
            public PlayerComponent Player;
            public GhostDriver Ghost;
            public GameObject NameTag;
            public PlayerCosmeticsDriver CosmeticsDriver;
            public string DisplayName;
            public Vector3 TargetPosition;
            public Vector2 Velocity;
            public Vector2 Direction = Vector2.down;
            public Vector2 AppliedDirection = Vector2.down;
            public CharAnimState Animation = CharAnimState.Idle;
            public ItemDefinition.ItemType ItemType = ItemDefinition.ItemType.None;
            public bool HasPosition;
            public bool Moving;
            public bool AppliedMoving;
            public bool ToolAnimationActive;
            public bool ActionExplicitlyStopped;
            public float IdleTimer;
            public Vector3 LastReceivedVelocity;
            public bool PositionSeededFromSidecar;
            public bool TeleportLockActive;
            public float TeleportLockEndTime;
            public RemotePlayerRuntimeContext RuntimeContext;
            public bool HasRuntimeContext;
            public ulong RuntimeContextTransportNonce;
            public ulong RuntimeContextSequence;
            public ulong RuntimePresentationGeneration;
            public bool SpawnComplete;
        }

        /// <summary>
        /// Read-only legacy view for code that still distinguishes "secondary"
        /// peers. Every entry is sourced from the shared session-keyed table.
        /// </summary>
        private sealed class SecondaryRemotePeerMapView :
            IEnumerable<KeyValuePair<ulong, SecondaryRemotePeer>>
        {
            private readonly OnlineCoopManager owner;

            public SecondaryRemotePeerMapView(OnlineCoopManager owner)
            {
                this.owner = owner;
            }

            public int Count => Values.Count;

            public IReadOnlyList<SecondaryRemotePeer> Values =>
                owner.GetSecondaryRemotePeerSnapshot();

            public IReadOnlyList<ulong> Keys
            {
                get
                {
                    IReadOnlyList<SecondaryRemotePeer> peers = Values;
                    var keys = new List<ulong>(peers.Count);
                    for (int i = 0; i < peers.Count; i++)
                        keys.Add(peers[i].Key.SteamId);
                    return keys;
                }
            }

            public bool ContainsKey(ulong steamId) =>
                TryGetValue(steamId, out _);

            public bool TryGetValue(ulong steamId, out SecondaryRemotePeer peer)
            {
                if (owner.TryGetRemotePeerRecord(
                        steamId,
                        out PeerSessionKey key,
                        out peer) &&
                    key != owner.remotePeerRecords.SelectedKey)
                {
                    return true;
                }

                peer = null;
                return false;
            }

            public IEnumerator<KeyValuePair<ulong, SecondaryRemotePeer>>
                GetEnumerator()
            {
                IReadOnlyList<SecondaryRemotePeer> peers = Values;
                var entries = new List<KeyValuePair<ulong, SecondaryRemotePeer>>(
                    peers.Count);
                for (int i = 0; i < peers.Count; i++)
                {
                    SecondaryRemotePeer peer = peers[i];
                    entries.Add(new KeyValuePair<ulong, SecondaryRemotePeer>(
                        peer.Key.SteamId,
                        peer));
                }
                return entries.GetEnumerator();
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class RemotePeerCompatibilityScope : System.IDisposable
        {
            private readonly OnlineCoopManager owner;
            private readonly SecondaryRemotePeer previous;
            private bool disposed;

            public RemotePeerCompatibilityScope(
                OnlineCoopManager owner,
                SecondaryRemotePeer current)
            {
                this.owner = owner;
                previous = owner.remotePeerCompatibilityRecord;
                owner.remotePeerCompatibilityRecord = current;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                owner.remotePeerCompatibilityRecord = previous;
            }
        }

        private sealed class RedEyeIntroFormationState
        {
            public RedEyeIntroFormationStartAttempt StartAttempt;
            public PlayerComponent LocalSourcePlayer;
            public PlayerComponent LocalPresentationPlayer;
            public CustomFlowScript Script;
            public WorldGameObject RedEyeActor;
            public GameObject LocalNameTag;
            public Transform LocalBubbleAnchor;
            public Vector3 OriginalBubbleAnchorLocalPosition;
            public readonly Dictionary<ulong, Transform> DialogueAnchors =
                new Dictionary<ulong, Transform>();
            public readonly List<RedEyeRemoteNameTagLease> RemoteNameTagLeases =
                new List<RedEyeRemoteNameTagLease>();
            public readonly Dictionary<ulong, Vector3> SlotPositions =
                new Dictionary<ulong, Vector3>();
            public readonly List<KeyValuePair<Renderer, bool>> HiddenRenderers =
                new List<KeyValuePair<Renderer, bool>>();
            public float StartedAt;
            public float NextActorLookupAt;
            public string ScriptName;
            public string RosterSignature;
            public Vector3 LastLayoutAnchor;
            public bool LayoutLogged;
            public bool LayoutRefusalLogged;
            public RedEyeLineupRoster Lineup;
            public float NextLineupRefreshAt;
            public PartyFormationSlot[] FormationSlots;
            public bool PostIntroSlotsCommitted;
        }

        // The table is the sole owner of remote avatar state. Selection is only
        // a legacy view for APIs that still target one remote peer.
        private PeerAvatarRecordStore<SecondaryRemotePeer> remotePeerRecords;
        private PeerAvatarRecordCleanup<SecondaryRemotePeer> remotePeerRecordCleanup;
        private SecondaryRemotePeerMapView secondaryRemotePeers;
        private SecondaryRemotePeer remotePeerCompatibilityRecord;
        private readonly List<ulong> staleSecondaryPeerIds = new List<ulong>();
        private float nextSecondaryRosterRefreshAt;
        private const float SecondaryRosterRefreshSeconds = 1f;
        private const float SecondaryTeleportSnapDistance = 384f;
        private const float SecondaryIdleDelaySeconds = 0.15f;
        private const float RedEyeFormationTimeoutSeconds = 120f;
        private const float RedEyeFormationPixelSpacing = 72f;
        private const float RedEyeFormationNameTagOffset = 28f;
        private static readonly Vector3 RedEyePostIntroHouseFacing =
            Vector3.right;
        private RedEyeIntroFormationState redEyeIntroFormation;
        private readonly Dictionary<int, ulong> dialogueNameTagBubbleOwners =
            new Dictionary<int, ulong>();
        
        // Session-wide connection/lobby state remains on the manager. Avatar,
        // ghost, name-tag, movement and animation state live in each record.
        
        // Track whether online coop is active
        public bool IsOnlineCoopEnabled { get; private set; }
        
        // Track if we're the host or client
        public bool IsHost { get; private set; }
        
        // Legacy primary APIs project onto the selected exact record. The
        // scope pins synchronous spawn/configuration work if re-entrant native
        // initialization changes the selected peer.
        private SecondaryRemotePeer CompatibilityRemotePeerRecord =>
            remotePeerCompatibilityRecord ?? GetSelectedRemotePeerRecord();

        private PlayerComponent remotePlayer
        {
            get => CompatibilityRemotePeerRecord?.Player;
            set
            {
                SecondaryRemotePeer record = CompatibilityRemotePeerRecord;
                if (record != null && IsRemotePeerRecordCurrent(record))
                    record.Player = value;
            }
        }

        private GhostDriver ghostDriver
        {
            get => CompatibilityRemotePeerRecord?.Ghost;
            set
            {
                SecondaryRemotePeer record = CompatibilityRemotePeerRecord;
                if (record != null && IsRemotePeerRecordCurrent(record))
                    record.Ghost = value;
            }
        }

        private GameObject remotePlayerNameTag
        {
            get => CompatibilityRemotePeerRecord?.NameTag;
            set
            {
                SecondaryRemotePeer record = CompatibilityRemotePeerRecord;
                if (record != null && IsRemotePeerRecordCurrent(record))
                    record.NameTag = value;
            }
        }

        private string remotePlayerDisplayName
        {
            get => CompatibilityRemotePeerRecord?.DisplayName;
            set
            {
                SecondaryRemotePeer record = CompatibilityRemotePeerRecord;
                if (record != null && IsRemotePeerRecordCurrent(record))
                    record.DisplayName = value;
            }
        }

        private CSteamID remotePlayerSteamID
        {
            get
            {
                SecondaryRemotePeer record = CompatibilityRemotePeerRecord;
                return record != null && IsRemotePeerRecordCurrent(record)
                    ? record.SteamID
                    : CSteamID.Nil;
            }
            set
            {
                if (value == CSteamID.Nil)
                    remotePeerRecords?.ClearSelection();
                else
                    remotePeerRecords?.SelectBySteamId(value.m_SteamID);
            }
        }
        
        /// <summary>
        /// Get the remote player's WorldGameObject (for dialogue sync distance checks)
        /// </summary>
        public WorldGameObject GetRemotePlayer()
        {
            return remotePlayer?.wgo;
        }

        public WorldGameObject GetRemotePlayer(CSteamID steamID)
        {
            return GetRemotePlayerComponent(steamID)?.wgo;
        }

        /// <summary>
        /// Returns the stable head anchor for a player represented by the active
        /// Red Eye intro formation. Player prefab bubble points belong to animated
        /// frame objects and are not stable enough for a bubble that outlives one
        /// animation frame.
        /// </summary>
        public bool TryGetRedEyeIntroDialogueAnchor(
            CSteamID steamID,
            out Transform anchor)
        {
            anchor = null;
            RedEyeIntroFormationState state = redEyeIntroFormation;
            return state != null &&
                   steamID != CSteamID.Nil &&
                   state.DialogueAnchors.TryGetValue(
                       steamID.m_SteamID,
                       out anchor) &&
                   anchor != null;
        }

        public void SuppressPlayerNameTagForBubble(
            CSteamID steamID,
            int bubbleInstanceId)
        {
            if (steamID == CSteamID.Nil || bubbleInstanceId == 0)
                return;

            if (dialogueNameTagBubbleOwners.TryGetValue(
                    bubbleInstanceId,
                    out ulong previousOwner) &&
                previousOwner != steamID.m_SteamID)
            {
                dialogueNameTagBubbleOwners.Remove(bubbleInstanceId);
                ApplyDialogueNameTagVisibility(new CSteamID(previousOwner));
            }

            dialogueNameTagBubbleOwners[bubbleInstanceId] = steamID.m_SteamID;
            ApplyDialogueNameTagVisibility(steamID);
        }

        public void RestorePlayerNameTagForBubble(int bubbleInstanceId)
        {
            if (!dialogueNameTagBubbleOwners.TryGetValue(
                    bubbleInstanceId,
                    out ulong ownerSteamID))
            {
                return;
            }

            dialogueNameTagBubbleOwners.Remove(bubbleInstanceId);
            ApplyDialogueNameTagVisibility(new CSteamID(ownerSteamID));
        }

        private void ApplyDialogueNameTagVisibility(CSteamID steamID)
        {
            GameObject nameTag = GetPlayerNameTag(steamID);
            if (nameTag == null)
                return;

            bool suppressed = HasActivePlayerSpeechBubble(steamID);
            foreach (ulong ownerSteamID in dialogueNameTagBubbleOwners.Values)
            {
                if (ownerSteamID == steamID.m_SteamID)
                {
                    suppressed = true;
                    break;
                }
            }

            if (nameTag.activeSelf == suppressed)
                nameTag.SetActive(!suppressed);
        }

        private bool HasActivePlayerSpeechBubble(CSteamID steamID)
        {
            WorldGameObject player = steamID == SteamUser.GetSteamID()
                ? redEyeIntroFormation?.LocalSourcePlayer?.wgo
                : GetRemotePlayer(steamID);
            if (player == null || SpeechBubbleGUI.all == null)
                return false;

            return SpeechBubbleGUI.all.TryGetValue(
                       player.unique_id,
                       out SpeechBubbleGUI bubble) &&
                   bubble != null;
        }

        private GameObject GetPlayerNameTag(CSteamID steamID)
        {
            if (steamID == CSteamID.Nil)
                return null;
            if (steamID == SteamUser.GetSteamID())
                return redEyeIntroFormation?.LocalNameTag;
            return TryGetRemotePeerRecord(
                steamID.m_SteamID,
                out _,
                out SecondaryRemotePeer peer)
                ? peer.NameTag
                : null;
        }

        private void ClearDialogueNameTagSuppressions()
        {
            var owners = new HashSet<ulong>(dialogueNameTagBubbleOwners.Values);
            dialogueNameTagBubbleOwners.Clear();
            foreach (ulong ownerSteamID in owners)
                ApplyDialogueNameTagVisibility(new CSteamID(ownerSteamID));
            NameTagManager.RestoreDefaultRenderDepth();
        }

        public PlayerComponent GetRemotePlayerComponent(CSteamID steamID)
        {
            if (steamID == CSteamID.Nil)
                return null;
            return TryGetRemotePeerRecord(
                steamID.m_SteamID,
                out _,
                out SecondaryRemotePeer peer)
                ? peer.Player
                : null;
        }

        public void SetRemotePlayerNameTagTarget(
            CSteamID steamID,
            Transform target)
        {
            if (steamID == CSteamID.Nil ||
                steamID == SteamUser.GetSteamID())
            {
                return;
            }

            RetargetPlayerNameTag(steamID, target);
        }

        public void RestoreRemotePlayerNameTagTarget(
            CSteamID steamID,
            Transform expectedTarget)
        {
            GameObject nameTag = GetPlayerNameTag(steamID);
            PlayerNameTag component =
                nameTag != null ? nameTag.GetComponent<PlayerNameTag>() : null;
            if (component == null || expectedTarget == null ||
                component.Target != expectedTarget)
            {
                return;
            }

            PlayerComponent player = GetRemotePlayerComponent(steamID);
            SetRemotePlayerNameTagTarget(
                steamID,
                player?.wgo?.bubble_pos_tf);
        }

        public List<KeyValuePair<CSteamID, PlayerComponent>> GetRemotePlayersSnapshot()
        {
            var result = new List<KeyValuePair<CSteamID, PlayerComponent>>();
            if (remotePeerRecords == null)
                return result;
            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> snapshot =
                remotePeerRecords.SnapshotCurrentOrdered();
            foreach (PeerSessionRecordEntry<SecondaryRemotePeer> entry in snapshot)
            {
                SecondaryRemotePeer peer = entry.Record;
                if (peer?.Player != null)
                {
                    result.Add(new KeyValuePair<CSteamID, PlayerComponent>(
                        new CSteamID(entry.Key.SteamId),
                        peer.Player));
                }
            }
            return result;
        }

        private bool HasHeldRemotePresentationAvatar(
            RedEyeIntroFormationStartAttempt attempt)
        {
            PeerAvatarRecordStore<SecondaryRemotePeer> records =
                remotePeerRecords;
            if (records == null)
                return false;

            // SnapshotOrdered reads the held table without rerunning actor or
            // world admission. Cleanup must protect a remote avatar through a
            // handoff and must not open another native callback window.
            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> held =
                records.SnapshotOrdered();
            for (int i = 0; i < held.Count; i++)
            {
                if (IsRedEyePresentationAvatar(
                        held[i].Record?.Player, attempt))
                {
                    return true;
                }
            }

            return false;
        }

        public int RemotePlayerCount => remotePeerRecords == null
            ? 0
            : remotePeerRecords.SnapshotCurrentOrdered().Count;

        public CSteamID RemotePlayerSteamID => remotePlayerSteamID;

        public PlayerComponent LocalPlayerComponent => localPlayer;
        public PlayerComponent RemotePlayerComponent => remotePlayer;
        public GhostDriver RemoteGhostDriver => ghostDriver;

        public bool IsRemotePlayer(CSteamID steamID)
        {
            if (steamID == CSteamID.Nil || steamID == SteamUser.GetSteamID())
                return false;
            if (TryGetRemotePeerRecord(
                    steamID.m_SteamID,
                    out _,
                    out _))
                return true;

            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID == CSteamID.Nil)
                return false;

            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobby.CurrentLobbyID);
            for (int i = 0; i < memberCount; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i) == steamID)
                    return true;
            }
            return false;
        }

        public bool TryGetRemotePlayerSavePosition(out Vector3 position)
        {
            position = Vector3.zero;

            SecondaryRemotePeer record = GetSelectedRemotePeerRecord();
            if (record?.Player == null)
            {
                return false;
            }

            Vector3 remoteWorldPosition;
            if (record.HasPosition)
            {
                remoteWorldPosition = record.TargetPosition;
            }
            else
            {
                remoteWorldPosition = record.Player.transform.position;
            }

            position = WorldToSavePosition(remoteWorldPosition);
            return true;
        }

        public bool TryGetRemotePlayerSavePosition(
            CSteamID steamID,
            out Vector3 position)
        {
            if (TryGetRemotePeerRecord(
                    steamID.m_SteamID,
                    out _,
                    out SecondaryRemotePeer record) &&
                TryGetRemotePeerSavePosition(record, out position))
            {
                return true;
            }

            position = Vector3.zero;
            return false;
        }

        private Vector3 WorldToSavePosition(Vector3 worldPosition)
        {
            Transform saveParent = MainGame.me?.player?.transform?.parent ?? localPlayer?.transform?.parent;
            return saveParent != null
                ? saveParent.InverseTransformPoint(worldPosition)
                : worldPosition;
        }

        private static long BuildRemotePlayerUniqueId(CSteamID steamID)
        {
            long suffix = (long)(steamID.m_SteamID % 900000000UL);
            return -1000000000L - suffix;
        }

        private PlayerComponent SpawnSessionActor()
        {
            sessionActorSpawnDepth++;
            try
            {
                return PlayerComponent.SpawnPlayer(
                    is_local_player: false,
                    inventory: null);
            }
            finally
            {
                sessionActorSpawnDepth--;
            }
        }
        
        // Position sync settings (20Hz for smoother remote movement)
        private float positionSyncInterval = 1f / 20f; // 20 Hz update rate
        private float cutsceneSyncInterval = 1f / 30f; // 30 Hz during cutscenes (cap to avoid flooding)
        private const float FallbackRemoteSpawnOffset = 96f;
        private float lastPositionSyncTime;
        private float lastCutsceneSyncTime;
        private Vector3 lastSentPosition;
        private float lastSentPositionSampleTime;
        private bool hasSentPositionSample;
        private Vector3 targetRemotePosition
        {
            get => CompatibilityRemotePeerRecord?.TargetPosition ?? Vector3.zero;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.TargetPosition = value; }
        }

        private bool hasReceivedRemotePlayerPosition
        {
            get => CompatibilityRemotePeerRecord?.HasPosition == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.HasPosition = value; }
        }

        // The intro formation placed every player on the house carpet; the old
        // dark-zone follow positioning must not pull the remote avatar next to
        // the local player after that.
        private bool introHouseLayoutCommitted;
        private bool remotePositionSeededFromSidecar
        {
            get => CompatibilityRemotePeerRecord?.PositionSeededFromSidecar == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.PositionSeededFromSidecar = value; }
        }

        private Vector2 lastReceivedVelocity
        {
            get => CompatibilityRemotePeerRecord?.LastReceivedVelocity ?? Vector2.zero;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.LastReceivedVelocity = value; }
        }
        private const float RemoteTeleportSnapDistance = 384f;
        private float positionMoveSpeed = 500f; // Units per second for smooth movement (fallback only)
        
        // Lobby-based disconnect detection - check if remote player is still in the Steam lobby
        // This is more reliable than packet-based heartbeat since idle players don't send packets
        private float lastLobbyCheckTime;
        private const float LOBBY_CHECK_INTERVAL = 5f; // Check lobby membership every 5 seconds
        private float remotePlayerMissingSince; // When we first noticed remote player missing from lobby
        private const float LOBBY_DISCONNECT_TIMEOUT = 10f; // Seconds of being missing before treating as disconnected
        private bool remotePlayerMissingFromLobby; // Whether remote player is currently missing
        
        // Prevent auto-re-enable immediately after a timeout disconnect
        private float lastTimeoutDisconnectTime = -100f; // Start negative so cooldown doesn't block first enable
        private float stuckControlDisabledSince = -1f;
        private const float AUTO_ENABLE_COOLDOWN = 30f; // Seconds to wait before auto-re-enabling after timeout
        
        // Teleport lock - when we explicitly teleport the remote player, ignore incoming positions briefly
        private bool teleportLockActive
        {
            get => CompatibilityRemotePeerRecord?.TeleportLockActive == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.TeleportLockActive = value; }
        }

        private float teleportLockEndTime
        {
            get => CompatibilityRemotePeerRecord?.TeleportLockEndTime ?? 0f;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.TeleportLockEndTime = value; }
        }
        
        // Diagnostic logging for camera stuttering
        private float lastDiagnosticLogTime;
        private const float DIAGNOSTIC_LOG_INTERVAL = 2f; // Log every 2 seconds
        private int positionUpdatesThisInterval;
        private float maxPositionDeltaThisInterval;
        
        // Track pending connection info
        private string pendingSaveSlotName;
        private CSteamID pendingHostID;
        // The admitted host identity outlives its avatar projection long enough
        // to route a transport disconnect delivered after actor revocation.
        private PeerSessionKey sessionHostKey;

        // The chat overlay is session UI, not remote-player UI. A host can be in
        // a valid multiplayer session before anyone joins, so don't tie this to
        // SpawnRemotePlayer().
        private bool sessionChatOverlayShown;
        private float nextSessionChatOverlayAttemptTime;
        
        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            
            _instance = this;
            remotePeerRecordCleanup = new PeerAvatarRecordCleanup<SecondaryRemotePeer>(
                HasSuccessorRemotePeerRecord,
                (key, record) => record.Ghost?.Disable(),
                (key, record) => CosmeticsSync.Instance?.RemoveRemotePlayerDriver(
                    record.SteamID,
                    record.CosmeticsDriver),
                (key, record) => DestroyRemotePeerNameTagObject(record?.NameTag),
                (key, record) =>
                {
                    if (!string.IsNullOrEmpty(record.DisplayName))
                        ChatGUI.Instance?.RemoveRemotePlayer(record.SteamID);
                },
                (key, record) => MapGUIPatches.RemoveRemotePlayerIndicator(
                    key.SteamId.ToString()),
                (key, record) =>
                {
                    PlayerComponent player = record.Player;
                    if (player == null)
                        return;
                    try { ForgetRemoteOverheadProjection(player); }
                    finally { Destroy(player.gameObject); }
                },
                (key, record) =>
                {
                    record.Player = null;
                    record.Ghost = null;
                    record.CosmeticsDriver = null;
                    record.NameTag = null;
                    record.DisplayName = null;
                    record.HasPosition = false;
                    record.PositionSeededFromSidecar = false;
                    record.SpawnComplete = false;
                },
                (operation, error) => CoopMod.Logger.LogWarning(
                    $"[MultiPeer] Failed to release {operation}: {error.Message}"));
            remotePeerRecords = new PeerAvatarRecordStore<SecondaryRemotePeer>(
                3,
                record => record?.Key ?? default(PeerSessionKey),
                record => record?.ActorContext,
                IsRemotePeerRecordBoundaryCurrent,
                ReleaseRemotePeerRecord);
            secondaryRemotePeers = new SecondaryRemotePeerMapView(this);
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Initialized");
        }

        private SecondaryRemotePeer GetSelectedRemotePeerRecord()
        {
            if (remotePeerRecords == null ||
                !remotePeerRecords.SelectedKey.IsValid ||
                !remotePeerRecords.TryGetHeld(
                    remotePeerRecords.SelectedKey,
                    out SecondaryRemotePeer record) ||
                !IsRemotePeerRecordHeldAndActorCurrent(record))
            {
                return null;
            }

            return record;
        }

        private bool IsRemotePeerRecordHeldAndActorCurrent(
            SecondaryRemotePeer record)
        {
            return record != null && remotePeerRecords != null &&
                   remotePeerRecords.IsCurrent(record.Key, record);
        }

        private bool IsRemotePeerRecordCurrent(SecondaryRemotePeer record)
        {
            return record != null && remotePeerRecords != null &&
                   remotePeerRecords.IsCurrent(record.Key, record);
        }

        private IReadOnlyList<SecondaryRemotePeer>
            GetSecondaryRemotePeerSnapshot()
        {
            var result = new List<SecondaryRemotePeer>();
            if (remotePeerRecords == null)
                return result;

            PeerSessionKey selected = remotePeerRecords.SelectedKey;
            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> snapshot =
                remotePeerRecords.SnapshotCurrentOrdered();
            for (int i = 0; i < snapshot.Count; i++)
            {
                PeerSessionRecordEntry<SecondaryRemotePeer> entry = snapshot[i];
                if (entry.Key != selected)
                    result.Add(entry.Record);
            }
            return result;
        }

        private System.IDisposable UseRemotePeerCompatibilityRecord(
            SecondaryRemotePeer record)
        {
            return new RemotePeerCompatibilityScope(this, record);
        }

        private bool HasSuccessorRemotePeerRecord(
            PeerSessionKey key,
            SecondaryRemotePeer record)
        {
            if (remotePeerRecords == null)
                return false;

            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> held =
                remotePeerRecords.SnapshotOrdered();
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i].Key.SteamId == key.SteamId &&
                    !ReferenceEquals(held[i].Record, record))
                {
                    return true;
                }
            }

            return false;
        }

        private static void DestroyRemotePeerNameTagObject(GameObject nameTag)
        {
            if (nameTag == null)
                return;

            try
            {
                NameTagManager.DestroyNameTag(nameTag);
            }
            catch
            {
                // Even if identity-list cleanup fails, the separately rooted
                // name-tag object must not be orphaned after its record leaves.
                Destroy(nameTag);
                throw;
            }
        }

        private void ReleaseRemotePeerRecord(
            PeerSessionKey key,
            SecondaryRemotePeer record,
            PeerRecordReleaseReason reason)
        {
            if (record == null || record.Key != key)
                return;
            remotePeerRecordCleanup?.Cleanup(key, record);
            CoopMod.Logger.LogInfo(
                $"[MultiPeer] Released remote avatar {key.SteamId} " +
                $"({reason})");
        }
        
        private void OnEnable()
        {
            movementReceiverLifetime = new object();
            ResetMovementPublication();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -=
                OnSceneLoadedForPeerRecords;
            UnityEngine.SceneManagement.SceneManager.sceneLoaded +=
                OnSceneLoadedForPeerRecords;
            // Subscribe to P2P events
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnRemotePlayerMovement -= OnRemotePlayerMovementReceived;
                SteamP2PManager.Instance.OnRemotePlayerMovement += OnRemotePlayerMovementReceived;
                
                
                SteamP2PManager.Instance.OnStateReceiverReadyReceived -= OnStateReceiverReadyReceived;
                SteamP2PManager.Instance.OnStateReceiverReadyReceived += OnStateReceiverReadyReceived;
                SteamP2PManager.Instance.OnStateBaselineReceived -= OnStateBaselineReceived;
                SteamP2PManager.Instance.OnStateBaselineReceived += OnStateBaselineReceived;
                
                SteamP2PManager.Instance.OnGameStartReceived -= OnGameStartReceivedFromHost;
                SteamP2PManager.Instance.OnGameStartReceived += OnGameStartReceivedFromHost;

                SteamP2PManager.Instance.OnLobbyKickReceived -= OnLobbyKickReceived;
                SteamP2PManager.Instance.OnLobbyKickReceived += OnLobbyKickReceived;
            }
        }
        
        private void OnDisable()
        {
            movementReceiverLifetime = new object();
            ResetMovementPublication();
            ResetStateReceiverReadiness();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -=
                OnSceneLoadedForPeerRecords;
            // Unsubscribe from P2P events
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnRemotePlayerMovement -= OnRemotePlayerMovementReceived;
                SteamP2PManager.Instance.OnStateReceiverReadyReceived -= OnStateReceiverReadyReceived;
                SteamP2PManager.Instance.OnGameStartReceived -= OnGameStartReceivedFromHost;
                SteamP2PManager.Instance.OnStateBaselineReceived -= OnStateBaselineReceived;
                SteamP2PManager.Instance.OnLobbyKickReceived -= OnLobbyKickReceived;
            }
        }
        
        /// <summary>
        /// Called when a peer is gone: silently (a transport liveness timeout, or a
        /// Steam P2P session failure) or visibly (a lobby leave). Shows the
        /// disconnect dialog and returns to title when this peer lost the host;
        /// otherwise the one failed peer is cleaned up and the rest of the session
        /// continues. Safe to call more than once for the same peer.
        /// </summary>
        public void OnPeerDisconnected(CSteamID peer, string reason)
        {
            if (!IsOnlineCoopEnabled)
                return;
                
            CoopMod.Logger.LogWarning($"[OnlineCoopManager] Peer {peer} disconnected: {reason}");
            
            // Only a client losing the host ends this player's session.
            if (!IsHost &&
                PeerAvatarRecordStore<SecondaryRemotePeer>
                    .MatchesAuthenticatedHostDisconnect(
                        peer.m_SteamID,
                        sessionHostKey,
                        SteamIdCharacterResolver.SessionGeneration))
            {
                ShowDisconnectDialogAndReturnToTitle("Lost connection to host.");
                return;
            }

            // Host: remove only the failed peer; other clients remain in session.
            // Client: release the failed secondary peer's records and keep playing —
            // the host decides what the shared session does about it.
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Peer {peer} disconnected, cleaning up...");
            HandlePeerLeftLobby(
                peer,
                SteamFriends.GetFriendPersonaName(peer));
        }
        
        /// <summary>
        /// Called by SteamLobbyManager when the host leaves the Steam lobby while we're in-game.
        /// This provides a clean disconnect flow with a dialog and return to title.
        /// </summary>
        public void HandleHostDisconnectedFromLobby()
        {
            CoopMod.Logger.LogWarning("[OnlineCoopManager] Host disconnected (detected via Steam lobby callback)");
            ShowDisconnectDialogAndReturnToTitle("The host has left the game.");
        }

        private void OnLobbyKickReceived(CSteamID senderID, string reason)
        {
            if (!IsOnlineCoopEnabled || !MainGame.game_started || IsHost)
                return;

            var lobbyManager = SteamLobbyManager.Instance;
            if (lobbyManager == null || !lobbyManager.IsInLobby)
                return;

            CSteamID lobbyOwner = lobbyManager.GetLobbyOwner();
            if (lobbyOwner != CSteamID.Nil && senderID != lobbyOwner)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] Ignoring LobbyKick from non-host {senderID}; owner is {lobbyOwner}");
                return;
            }

            string message = string.IsNullOrEmpty(reason)
                ? "You were removed from the lobby by the host."
                : reason;

            CoopMod.Logger.LogWarning($"[OnlineCoopManager] Kicked by host {senderID}: {message}");
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage($"[System] {message}");
            lobbyManager.LeaveLobby();
            ShowDisconnectDialogAndReturnToTitle(message);
        }

        /// <summary>
        /// Fails this player's own load cleanly, the way a host kick does: the
        /// message in chat, the lobby left, the message in a dialog and the
        /// title screen after it. The player can rejoin. Used when the joining
        /// player's hold for its starting data spends its own bound.
        /// </summary>
        private void FailJoinerLoad(string message)
        {
            CoopMod.Logger.LogWarning($"[OnlineCoopManager] Joiner load failed: {message}");
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage($"[System] {message}");
            SteamLobbyManager.Instance?.LeaveLobby("joiner_load_failed");
            ShowDisconnectDialogAndReturnToTitle(message);
        }

        /// <summary>
        /// Host: the local half of removing a joiner whose load failed, after
        /// its LobbyKick was sent. These are the two steps the host's manual
        /// kick performs after its own send: a line in chat and the cleanup of
        /// the remote keeper.
        /// </summary>
        private void RemoveKickedJoiner(CSteamID target)
        {
            string name = SteamFriends.GetFriendPersonaName(target);
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                $"[System] Removing {name} from the lobby: the shared world data did not load.");
            if (IsHost && IsRemotePlayer(target))
                HandleRemotePlayerKicked(target, name);
        }

        public void HandleRemotePlayerKicked(CSteamID targetID, string playerName)
        {
            if (!IsHost || targetID == CSteamID.Nil || !IsRemotePlayer(targetID))
                return;

            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Cleaning up kicked remote player {playerName} ({targetID})");
            HandlePeerLeftLobbyInternal(targetID, playerName, forceRelease: true);
        }

        public void HandlePeerEnteredLobby(CSteamID peer)
        {
            HandlePeerEnteredLobbyInternal(peer);
        }

        private void HandlePeerEnteredLobbyInternal(CSteamID peer)
        {
            if (!IsOnlineCoopEnabled || peer == CSteamID.Nil ||
                peer == SteamUser.GetSteamID())
            {
                return;
            }

            SteamP2PManager transport = SteamP2PManager.Instance;
            bool participatesInWorld =
                transport?.CanPeerParticipateInActiveWorld(peer) == true;
            if (MainGame.game_started && !participatesInWorld)
                return;

            if (!TryResolveAdmittedCharacter(peer, "lobby entry"))
                return;

            if (IsHost && remotePeerRecords.SelectedKey.SteamId == 0UL)
                SetPrimaryRemotePeer(peer);
            else
                EnsureSecondaryRemotePeer(peer);
        }

        public void HandlePeerLeftLobby(CSteamID peer, string playerName)
        {
            HandlePeerLeftLobbyInternal(peer, playerName, forceRelease: false);
        }

        private void HandlePeerLeftLobbyInternal(
            CSteamID peer,
            string playerName,
            bool forceRelease)
        {
            if (!IsOnlineCoopEnabled || peer == CSteamID.Nil)
                return;

            if (remotePeerRecords == null)
                return;
            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> held =
                remotePeerRecords.SnapshotOrdered();
            PeerSessionRecordEntry<SecondaryRemotePeer> departed = default(
                PeerSessionRecordEntry<SecondaryRemotePeer>);
            bool found = false;
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i].Key.SteamId != peer.m_SteamID)
                    continue;
                departed = held[i];
                found = true;
                break;
            }
            if (!found)
                return;

            // Public leave notifications identify only the account, not the
            // admission that emitted them. If that account already has a live
            // successor record, the notification belongs to an older leave.
            // Explicit host kicks and transport/lobby release paths bypass this
            // guard because they have already established the departure.
            if (!forceRelease &&
                remotePeerRecords.IsCurrent(departed.Key, departed.Record))
            {
                CoopMod.Logger.LogInfo(
                    $"[MultiPeer] Ignored stale leave callback for current peer " +
                    $"{peer.m_SteamID}");
                return;
            }

            // Departure custody freezes what the host holds for the ending admission
            // before the trade manager cancels the member's open trade. The transport's
            // release makes the same call; whichever runs first freezes, the other finds
            // nothing, and only this admission is frozen, never a newer one.
            try { DepartureCustodyRuntime.Freeze(departed.Key); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[MultiPeer] Departure custody failed for " + peer.m_SteamID + ": " +
                    ex.GetType().Name);
            }

            PlayerTradeManager.Instance?.NotifyPeerLeft(peer);

            bool wasSelected = remotePeerRecords.SelectedKey == departed.Key;
            remotePeerRecords.Release(
                departed.Key,
                departed.Record,
                PeerRecordReleaseReason.PeerLeft);
            if (!wasSelected)
                return;

            if (!IsHost)
                return;

            CoopMod.Logger.LogInfo(
                $"[MultiPeer] Primary client {playerName} left; selecting a new legacy primary");

            CSteamID replacement = FindFirstRemoteLobbyMember();
            if (replacement != CSteamID.Nil)
                SetPrimaryRemotePeer(replacement);
            else
                remotePeerRecords?.SelectFirstCurrent();
        }
        
        /// <summary>
        /// Check if the remote player is still in the Steam lobby.
        /// This is used for disconnect detection instead of packet-based heartbeat,
        /// since idle players may not send any packets.
        /// </summary>
        private bool IsRemotePlayerInLobby()
        {
            var lobbyManager = SteamLobbyManager.Instance;
            if (lobbyManager == null || !lobbyManager.IsInLobby)
                return false;

            // A host may remain in an active lobby after the last client leaves.
            // No legacy primary is expected until another client joins.
            if (IsHost && remotePlayerSteamID == CSteamID.Nil)
                return true;
            
            int memberCount = lobbyManager.GetLobbyMemberCount();
            if (memberCount <= 1)
                return false;
            
            // Check if our specific remote player is still in the lobby
            var lobbyID = lobbyManager.CurrentLobbyID;
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (memberID == remotePlayerSteamID)
                    return true;
            }
            
            return false;
        }
        
        /// <summary>
        /// Show a disconnect dialog and return to title screen when user clicks OK
        /// </summary>
        private void ShowDisconnectDialogAndReturnToTitle(string message)
        {
            CloseOpenGameGuiForDisconnect();

            // Disable coop first
            DisableOnlineCoop();
            
            // Show dialog using game's built-in dialog system
            if (GUIElements.me != null && GUIElements.me.dialog != null)
            {
                GUIElements.me.dialog.OpenOK(message, new GJCommons.VoidDelegate(ReturnToTitle));
            }
            else
            {
                // Fallback: just return to title if dialog isn't available
                ReturnToTitle();
            }
        }

        private static void CloseOpenGameGuiForDisconnect()
        {
            try
            {
                GUIElements elements = GUIElements.me;
                GameGUI gameGui = elements?.game_gui;
                if (gameGui != null &&
                    (gameGui.is_shown || gameGui.gameObject.activeSelf))
                {
                    gameGui.Hide(false);
                    CoopMod.Logger.LogInfo(
                        "[OnlineCoopManager] Closed the open game GUI before disconnecting");
                    return;
                }

                // Defensive fallback for a tab left active without its GameGUI parent.
                MapGUI map = elements?.map;
                if (map != null && (map.is_shown || map.gameObject.activeSelf))
                {
                    map.Hide(false);
                    CoopMod.Logger.LogInfo(
                        "[OnlineCoopManager] Closed an orphaned map GUI before disconnecting");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[OnlineCoopManager] Could not close the game GUI during disconnect: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Return to the title screen
        /// </summary>
        private void ReturnToTitle()
        {
            // Use LoadingGUI to show loading screen while returning to title
            LoadingGUI.Show(delegate
            {
                if (GUIElements.me != null && GUIElements.me.ingame_menu != null)
                {
                    GUIElements.me.ingame_menu.ReturnToMainMenu();
                }
            });
        }
        
        /// <summary>
        /// Enable online co-op as a CLIENT (we wait for host's position, spawn remote player for host)
        /// </summary>
        public bool EnableAsClient(CSteamID hostSteamID)
        {
            if (nativeStartupHostActivationClaim != null)
                return false;
            if (!CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me?.save))
            {
                CoopMod.Logger.LogError("[OnlineCoopManager] Client enable refused: campaign save fields are unavailable or unclassified");
                return false;
            }
            if (IsOnlineCoopEnabled)
            {
                CoopMod.Logger.LogWarning("[OnlineCoopManager] Online co-op already enabled!");
                return true;
            }

            if (!TryInitializeCharacterHandles(hostSteamID, "client enable"))
                return false;
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _,
                    out WorldGameObject localWorldObject,
                    out CharacterHandleFailure localFailure))
            {
                CoopMod.Logger.LogError(
                    "[OnlineCoopManager] Cannot enable online co-op - local " +
                    $"character is unavailable ({localFailure})");
                return false;
            }
            PlayerComponent resolvedLocalPlayer =
                localWorldObject.GetComponent<PlayerComponent>();
            if (resolvedLocalPlayer == null)
            {
                CoopMod.Logger.LogError(
                    "[OnlineCoopManager] Cannot enable online co-op - local " +
                    "player component is unavailable");
                return false;
            }

            CoopMod.Logger.LogInfo("[OnlineCoopManager] Enabling online co-op as CLIENT...");
            IsHost = false;
            localPlayer = resolvedLocalPlayer;
            if (!TryEnsureRemotePeerRecord(
                    hostSteamID,
                    "client enable",
                    out SecondaryRemotePeer host))
            {
                localPlayer = null;
                return false;
            }
            sessionHostKey = host.Key;
            remotePeerRecords.Select(host.Key);
            remotePlayerMissingFromLobby = false;
            lastLobbyCheckTime = Time.realtimeSinceStartup;
            ResetPositionSyncState();
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Found local player: {localPlayer.gameObject.name}");

            SessionActorOverheadProjections.Clear();
            SpawnRemotePlayer();
            if (host.Player == null || !host.SpawnComplete)
            {
                localPlayer = null;
                remotePeerRecords.Release(
                    host.Key,
                    host,
                    PeerRecordReleaseReason.Cancelled);
                remotePeerRecords.ClearSelection();
                sessionHostKey = default(PeerSessionKey);
                return false;
            }
            IsOnlineCoopEnabled = true;
            EnableSecondaryRemotePeers();
            
            // Enable time synchronization (client receives time)
            GameTimeSync.Instance?.EnableSync();

            // Enable weather synchronization (client receives host weather timeline)
            WeatherSync.Instance?.EnableSync();

            // Enable full player stat/buff/action parity synchronization
            PlayerParitySync.Instance?.EnableSync();

            // Enable player sprite/child-transform visual delta synchronization
            PlayerVisualSync.Instance?.EnableSync();

            // Enable host-driven NPC visual synchronization
            NpcVisualSync.Instance?.EnableSync();

            // Enable live inventory/item/drop synchronization
            InventorySync.Instance?.EnableSync();
            
            // Enable WGO destruction synchronization
            WGODestructionSync.Instance?.EnableSync();

            // Enable optional full WGO lifecycle/state synchronization
            WGOStateSync.Instance?.EnableSync();

            // Enable lightweight live transform smoothing for physics-backed WGOs
            LiveWGOTransformSync.Instance?.EnableSync();

            // Enable host-authoritative interaction relay for high-risk WGOs
            HostAuthorityInteractionSync.Instance?.EnableSync();

            // Enable craft synchronization
            CraftSync.Instance?.EnableSync();

            // Enable remote player-owned work/craft progress indicators
            WorkIndicatorSync.Instance?.EnableSync();

            // Enable technology/perk/progression synchronization
            TechSync.Instance?.EnableSync();

            // Enable quest/NPC knowledge synchronization
            QuestSync.Instance?.EnableSync();

            // Enable zone/navigation synchronization
            ZoneNavSync.Instance?.EnableSync();

            // Enable combat/damage synchronization
            CombatSync.Instance?.EnableSync();

            // Enable player parameter synchronization

            // Enable spawn synchronization
            SpawnSync.Instance?.EnableSync();
            // Enable dungeon synchronization
            DungeonSync.Instance?.EnableSync();
            // Enable worker synchronization
            WorkerSync.Instance?.EnableSync();
            // Enable fishing synchronization
            FishingSync.Instance?.EnableSync();
            FishingPresentationSync.Instance?.EnableSync();
            // Enable DLC synchronization
            DLCSync.Instance?.EnableSync();

            // Enable host-authoritative player identification colours
            PlayerIdentificationColorSync.Instance?.EnableSync();

            // Enable cutscene/FlowScript synchronization
            CutsceneSyncPatches.Enable();

            // Enable the platform achievement relay (decision 114)
            GraveyardKeeperCoop.Patches.AchievementRelayPatches.Enable();

            // Enable NPC interaction synchronization (donkey intro, Gerry talk, etc.)
            NpcInteractionSyncPatches.Enable();
            
            // Listen for cutscene walk-to requests from the remote player
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCutsceneWalkToReceived -= OnCutsceneWalkToReceived;
                SteamP2PManager.Instance.OnCutsceneWalkToReceived += OnCutsceneWalkToReceived;
            }
            
            // Ensure camera follows only local player
            EnsureCameraFollowsLocalPlayer();

            // Receiver readiness is announced only after native initialization,
            // from a later update; player spawning is too early for baselines.
            
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Online co-op enabled as CLIENT");
            return true;
        }
        
        /// <summary>
        /// Disable online co-op and clean up
        /// </summary>
        public void DisableOnlineCoop()
        {
            // A solo host publishes only the host projection; its teardown must
            // not depend on an online session that was never enabled.
            ClearSoloHostProjectionOnTeardown();
            ResetStateReceiverReadiness();
            if (!IsOnlineCoopEnabled)
                return;
            
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Disabling online co-op...");

            ClearDialogueNameTagSuppressions();
            EndRedEyeIntroFormation("online co-op disabled");
            
            // Disable time synchronization
            GameTimeSync.Instance?.DisableSync();

            // Disable weather synchronization
            WeatherSync.Instance?.DisableSync();

            // Disable player stat/buff/action parity synchronization
            PlayerParitySync.Instance?.DisableSync();

            // Disable player visual delta synchronization
            PlayerVisualSync.Instance?.DisableSync();

            // Disable NPC visual synchronization
            NpcVisualSync.Instance?.DisableSync();

            // Disable live inventory/item/drop synchronization
            InventorySync.Instance?.DisableSync();
            
            // Disable WGO destruction synchronization
            WGODestructionSync.Instance?.DisableSync();

            // Disable full WGO lifecycle/state synchronization
            WGOStateSync.Instance?.DisableSync();

            // Disable lightweight live transform smoothing
            LiveWGOTransformSync.Instance?.DisableSync();

            // Disable host-authoritative interaction relay
            HostAuthorityInteractionSync.Instance?.DisableSync();

            // Disable craft synchronization
            CraftSync.Instance?.DisableSync();

            // Disable remote player-owned work/craft progress indicators
            WorkIndicatorSync.Instance?.DisableSync();

            // Disable technology/perk/progression synchronization
            TechSync.Instance?.DisableSync();

            // Disable quest/NPC knowledge synchronization
            QuestSync.Instance?.DisableSync();

            // Disable zone/navigation synchronization
            ZoneNavSync.Instance?.DisableSync();

            // Disable combat/damage synchronization
            CombatSync.Instance?.DisableSync();

            // Disable player parameter synchronization

            // Disable spawn synchronization
            SpawnSync.Instance?.DisableSync();
            // Disable dungeon synchronization
            DungeonSync.Instance?.DisableSync();
            // Disable worker synchronization
            WorkerSync.Instance?.DisableSync();
            // Disable fishing synchronization
            FishingSync.Instance?.DisableSync();
            FishingPresentationSync.Instance?.DisableSync();
            // Disable DLC synchronization
            DLCSync.Instance?.DisableSync();

            // Disable player identification colours before peers lose admission
            PlayerIdentificationColorSync.Instance?.DisableSync();

            // Disable cutscene/FlowScript synchronization
            CutsceneSyncPatches.Disable();

            // Disable the platform achievement relay (decision 114)
            GraveyardKeeperCoop.Patches.AchievementRelayPatches.Disable();

            // Disable NPC interaction synchronization
            NpcInteractionSyncPatches.Disable();

            // Resolve a known host trade decision before teardown when possible.
            // Unknown settlement retains escrow; teardown is not refund authority.
            PlayerTradeManager.Instance?.Shutdown();

            // Remove all non-primary experimental avatars before the shared
            // cosmetics/session cleanup clears their registrations.
            DisableSecondaryRemotePeers();
            
            // Unsubscribe walk-to handler and clear any in-flight walk
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnCutsceneWalkToReceived -= OnCutsceneWalkToReceived;
            }
            EndObservedCutsceneFollow("online co-op disabled");
            refusedCutsceneWalkSenders.Clear();

            // Disable cosmetics synchronization
            CosmeticsSync.Instance?.OnCoopEnded();

            // The overlay is session-scoped. Destroy it rather than merely
            // fading it so menu/lobby messages cannot reveal stale in-game UI.
            UI.ChatOverlay.Instance?.EndSession();
            sessionChatOverlayShown = false;
            nextSessionChatOverlayAttemptTime = 0f;
            UI.ChatBubbleManager.Cleanup();

            DestroyPrimaryRemoteAvatar(clearSteamID: true);
            SessionActorOverheadProjections.Clear();

            localPlayer = null;
            remotePlayerDisplayName = null;
            hasReceivedRemotePlayerPosition = false;
            remotePositionSeededFromSidecar = false;
            introHouseLayoutCommitted = false;
            loadedWorldRedEyeIntroCycle = null;
            ResetPositionSyncState();
            IsOnlineCoopEnabled = false;
            // The role ends with the session. A host role left over from the last session made the next host
            // start in this game run refuse its typed checkpoint load (it requires a host that is not yet online).
            IsHost = false;
            sessionHostKey = default(PeerSessionKey);

            CoopMod.Logger.LogInfo("[OnlineCoopManager] Online co-op disabled");
        }

        private static bool TryInitializeCharacterHandles(
            CSteamID remoteActor,
            string boundary)
        {
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure localFailure))
            {
                CoopMod.Logger.LogError(
                    $"[CharacterHandle] Refused {boundary}: local actor " +
                    $"resolution failed ({localFailure})");
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolve(
                    remoteActor,
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure remoteFailure))
            {
                CoopMod.Logger.LogError(
                    $"[CharacterHandle] Refused {boundary}: remote actor " +
                    $"was not admitted by the lobby boundary ({remoteFailure})");
                return false;
            }

            return true;
        }

        private static bool TryResolveAdmittedCharacter(
            CSteamID actor,
            string boundary)
        {
            if (SteamIdCharacterResolver.TryResolve(
                    actor,
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure failure))
            {
                return true;
            }

            CoopMod.Logger.LogWarning(
                $"[CharacterHandle] Refused {boundary} for " +
                $"{actor.m_SteamID}: {failure}");
            return false;
        }

        private void DestroyPrimaryRemoteAvatar(bool clearSteamID)
        {
            PeerSessionKey selected = remotePeerRecords?.SelectedKey ??
                default(PeerSessionKey);
            if (selected.IsValid &&
                remotePeerRecords.TryGetHeld(
                    selected,
                    out SecondaryRemotePeer selectedRecord))
                remotePeerRecords.Release(
                    selected,
                    selectedRecord,
                    PeerRecordReleaseReason.LobbyExit);
            if (clearSteamID)
                remotePeerRecords?.ClearSelection();
            ResetPositionSyncState();
        }

        private void SetPrimaryRemotePeer(CSteamID peer)
        {
            if (!TryEnsureRemotePeerRecord(
                    peer,
                    "primary selection",
                    out SecondaryRemotePeer record))
                return;

            if (!remotePeerRecords.Select(record.Key))
                return;

            remotePlayerMissingFromLobby = false;
            if (record.Player == null)
                SpawnRemotePlayer();
            CoopMod.Logger.LogInfo(
                $"[MultiPeer] Legacy primary remote is now {peer.m_SteamID}");
        }

        private bool RemoveRemotePeerRecord(
            PeerSessionKey key,
            PeerRecordReleaseReason reason)
        {
            return key.IsValid && remotePeerRecords != null &&
                   remotePeerRecords.Release(key, reason);
        }

        private bool IsRemotePeerRecordCurrentOrRelease(
            SecondaryRemotePeer record)
        {
            if (IsRemotePeerRecordCurrent(record))
                return true;

            if (record != null &&
                remotePeerRecords?.IsHeld(record.Key, record) == true)
            {
                remotePeerRecords.Release(
                    record.Key,
                    record,
                    PeerRecordReleaseReason.AdmissionChanged);
            }

            return false;
        }

        /// <summary>
        /// Called by client when they receive GAME_START from host
        /// </summary>
        private void OnGameStartReceivedFromHost(CSteamID hostID, Multiplayer.WorldEntryLoadAttempt attempt)
        {
            if (SteamP2PManager.Instance?.IsCurrentWorldEntryAttempt(attempt) != true)
                return;
            string saveSlotName = attempt.IsNewGame ? "NEW_GAME" : attempt.SaveSlotName;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyOwner = lobby?.GetLobbyOwner() ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true ||
                lobbyOwner == CSteamID.Nil ||
                hostID != lobbyOwner)
            {
                CoopMod.Logger.LogWarning(
                    $"[OnlineCoopManager] Ignored GAME_START from non-host " +
                    $"{hostID}; owner is {lobbyOwner}");
                return;
            }

            if (MainGame.game_started)
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineCoopManager] Ignored GAME_START after world entry; " +
                    "in-session loads are disabled until synchronized reload " +
                    "coordination is implemented");
                return;
            }

            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Received GAME_START from host: {saveSlotName}");
            
            // Store the info for when the host's game loads
            pendingHostID = hostID;
            pendingSaveSlotName = saveSlotName;
            
            // For now, we need the client to also start a game
            // In a full implementation, the client would receive the game state from the host
            // For this MVP, the client will start their own game and position sync will work
            
            // TODO: Implement proper state sync or spectator mode
            // For now, just log that we're waiting
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Client waiting for implementation of game joining...");
        }
        
        /// <summary>
        /// Spawn a network-controlled remote player
        /// </summary>
        private void SpawnRemotePlayer()
        {
            SecondaryRemotePeer record = GetSelectedRemotePeerRecord();
            if (record == null || !IsRemotePeerRecordCurrent(record))
            {
                CoopMod.Logger.LogWarning(
                    "[OnlineCoopManager] Refused remote spawn without a current peer record");
                return;
            }

            remotePeerRecords.RunOwnedCallback(
                record.Key,
                record,
                PeerRecordReleaseReason.Cancelled,
                captured =>
                {
                    SpawnRemotePlayerOwned(captured);
                    return captured.SpawnComplete;
                });
        }

        private void SpawnRemotePlayerOwned(SecondaryRemotePeer record)
        {
            if (record == null || !IsRemotePeerRecordCurrent(record))
                return;

            // Properties kept for the legacy primary setup path resolve to this
            // exact record for the duration of synchronous native initialization.
            using (UseRemotePeerCompatibilityRecord(record))
            {
            try
            {
                if (record.Player != null)
                    return;

                record.SpawnComplete = false;

                CoopMod.Logger.LogInfo("[OnlineCoopManager] Spawning remote player...");
                hasReceivedRemotePlayerPosition = false;
                remotePositionSeededFromSidecar = false;
                introHouseLayoutCommitted = false;
                
                // The native constructor can synchronously re-enter peer
                // teardown before returning. Keep its result local until the
                // exact admission is revalidated so a retired record cannot
                // orphan a newly spawned actor.
                if (!remotePeerRecords.RunOwnedProducer(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled,
                        SpawnSessionActor,
                        spawned =>
                        {
                            if (spawned != null)
                                Destroy(spawned.gameObject);
                        },
                        out PlayerComponent spawnedPlayer))
                {
                    return;
                }
                record.Player = spawnedPlayer;

                if (record.Player == null)
                {
                    CoopMod.Logger.LogError("[OnlineCoopManager] Failed to spawn remote player!");
                    remotePeerRecords.Release(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.CapacityRefused);
                    return;
                }
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                
                CoopMod.Logger.LogInfo($"[OnlineCoopManager] Remote player spawned: {remotePlayer.gameObject.name}");

                remotePlayer.gameObject.name =
                    $"RemotePlayer_{remotePlayerSteamID.m_SteamID}";
                if (remotePlayer.wgo != null)
                {
                    remotePlayer.wgo.unique_id =
                        BuildRemotePlayerUniqueId(remotePlayerSteamID);
                }
                
                // Disable local control - this player is network controlled
                // NOTE: We intentionally do NOT set player_controlled_by_script = true
                // because that affects how UpdateComponent works for the character.
                // Local coop also doesn't set this flag and works fine.
                if (remotePlayer.wgo?.components?.character != null)
                {
                    var character = remotePlayer.wgo.components.character;
                    character.can_be_locally_controlled = false;
                    character.control_enabled = false; // No local input
                    // Don't set player_controlled_by_script - let the character update normally
                    CoopMod.Logger.LogInfo("[OnlineCoopManager] Remote player set to network control mode (control_enabled=false)");
                }
                
                // Set speed to normal player speed
                if (remotePlayer.wgo != null)
                {
                    float normalSpeed = LazyConsts.PLAYER_SPEED;
                    remotePlayer.wgo.data.SetParam("speed", normalSpeed);
                }
                
                bool positionedFromSave = false;
                if (MultiplayerSavePositions.TryGetSavedPositionForSteam(remotePlayerSteamID, out Vector3 savedRemotePosition))
                {
                    remotePlayer.transform.localPosition = savedRemotePosition;
                    if (remotePlayer.wgo != null)
                    {
                        remotePlayer.wgo.transform.localPosition = savedRemotePosition;
                    }

                    targetRemotePosition = remotePlayer.transform.position;
                    positionedFromSave = true;
                    // A new game's own bootstrap save writes this sidecar too, so its
                    // presence does not prove an existing save. Only a loaded save
                    // may end the intro phase early (ShouldUseIntroFollowPositioning).
                    bool newGameWorld =
                        GameLoadSync.Instance?.CurrentWorldEntryAttempt?.IsNewGame == true;
                    remotePositionSeededFromSidecar = !newGameWorld;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Remote player positioned from multiplayer save sidecar: {savedRemotePosition}" +
                        (newGameWorld ? " (new game; intro positioning kept)" : string.Empty));
                }

                // Position near local player, but far enough that player colliders do not overlap.
                if (!positionedFromSave && localPlayer != null)
                {
                    Vector3 spawnPos = localPlayer.transform.position + new Vector3(FallbackRemoteSpawnOffset, 0f, 0f);
                    remotePlayer.transform.position = spawnPos;
                    if (remotePlayer.wgo != null)
                    {
                        remotePlayer.wgo.transform.position = spawnPos;
                    }

                    targetRemotePosition = spawnPos;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Remote player positioned at fallback offset {FallbackRemoteSpawnOffset:F0}: {spawnPos} (local player at {localPlayer.transform.position})");
                }
                
                // Initialize inventory
                if (remotePlayer.wgo != null)
                {
                    remotePlayer.wgo.data.SetInventorySize(20);
                    
                    if (localPlayer?.wgo != null)
                    {
                        remotePlayer.wgo.data.hp = localPlayer.wgo.data.hp;
                        remotePlayer.wgo.data.SetParam("energy", localPlayer.wgo.data.GetParam("energy", 100f));
                        remotePlayer.wgo.data.SetParam("sanity", localPlayer.wgo.data.GetParam("sanity", 100f));
                    }
                }
                
                // Initialize DropCollector for item pickup
                InitializeDropCollector();
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                
                // IMPORTANT: Remove remote player from camera targets
                // The camera should only follow the local player, not the network-controlled remote player
                try
                {
                    CameraTools.RemoveFromCameraTargets(remotePlayer.transform, 0f);
                    CoopMod.Logger.LogInfo("[OnlineCoopManager] Removed remote player from camera targets");
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[OnlineCoopManager] Could not remove from camera targets: {ex.Message}");
                }
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                
                // Set ChunkedGameObject to always_active to prevent chunk recalculation stuttering
                try
                {
                    var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
                    if (chunked != null)
                    {
                        chunked.always_active = true;
                        CoopMod.Logger.LogInfo("[OnlineCoopManager] Remote player ChunkedGameObject set to always_active");
                    }
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[OnlineCoopManager] Could not set ChunkedGameObject: {ex.Message}");
                }
                
                // CRITICAL: Disable AI pathfinding components that override our position updates
                // The AILerp component updates position every frame which fights with our network sync
                DisableAIPathfinding();
                
                // Add GhostDriver for smooth position interpolation
                if (!remotePeerRecords.RunOwnedProducer(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled,
                        () => remotePlayer.gameObject.AddComponent<GhostDriver>(),
                        orphan =>
                        {
                            if (orphan == null)
                                return;
                            try { orphan.Disable(); }
                            finally { Destroy(orphan); }
                        },
                        out GhostDriver spawnedGhost))
                {
                    return;
                }
                record.Ghost = spawnedGhost;
                if (spawnedGhost == null)
                {
                    remotePeerRecords.Release(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled);
                    return;
                }
                spawnedGhost.Enable();
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                CoopMod.Logger.LogInfo("[OnlineCoopManager] GhostDriver attached and enabled for smooth interpolation");
                
                // Add PlayerCosmeticsDriver for visual differentiation
                if (!remotePeerRecords.RunOwnedProducer(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled,
                        () => remotePlayer.gameObject.AddComponent<PlayerCosmeticsDriver>(),
                        orphan => { if (orphan != null) Destroy(orphan); },
                        out PlayerCosmeticsDriver cosmeticsDriver))
                {
                    return;
                }
                record.CosmeticsDriver = cosmeticsDriver;
                if (cosmeticsDriver == null)
                {
                    remotePeerRecords.Release(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled);
                    return;
                }
                cosmeticsDriver.Initialize();
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                // Apply default P2 cosmetics until we receive actual cosmetics
                cosmeticsDriver.SetCosmetics(PlayerCosmetics.Player2Default);
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                // Register with CosmeticsSync
                CosmeticsSync.Instance?.SetRemotePlayerDriver(
                    remotePlayerSteamID,
                    cosmeticsDriver);
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                CoopMod.Logger.LogInfo("[OnlineCoopManager] PlayerCosmeticsDriver attached for remote player");
                
                // Create name tag for remote player
                string remoteName = NameTagManager.GetSteamDisplayName(remotePlayerSteamID);
                if (!remotePeerRecords.RunOwnedProducer(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled,
                        () => NameTagManager.CreateNameTag(
                            remotePlayer.gameObject,
                            remoteName,
                            record.SteamID),
                        DestroyRemotePeerNameTagObject,
                        out GameObject nameTag))
                {
                    return;
                }
                record.NameTag = nameTag;
                record.DisplayName = remoteName;
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                CoopMod.Logger.LogInfo($"[OnlineCoopManager] Name tag created for remote player: {remoteName}");
                
                // Add remote player to the in-game chat player list
                if (ChatGUI.Instance != null)
                {
                    ChatGUI.Instance.AddRemotePlayer(remoteName, remotePlayerSteamID);
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Added remote player to chat player list: {remoteName}");
                }
                if (!IsRemotePeerRecordCurrentOrRelease(record))
                    return;
                
                // Copy sorting layer from local player to ensure remote player renders correctly
                // This is important for special scenes like the "in the dark" intro
                CopySortingLayerFromLocalPlayer();
                
                // Log detailed comparison of local vs remote player state
                LogPlayerComparison();
                
                // Notify cosmetics sync that coop has started
                CosmeticsSync.Instance?.OnCoopStarted();
                
                record.SpawnComplete = true;
                CoopMod.Logger.LogInfo("[OnlineCoopManager] Remote player setup complete!");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[OnlineCoopManager] Error spawning remote player: {ex.Message}\n{ex.StackTrace}");
                if (remotePeerRecords.IsHeld(record.Key, record))
                    remotePeerRecords.Release(
                        record.Key,
                        record,
                        PeerRecordReleaseReason.Cancelled);
            }
            }
        }
        
        private void InitializeDropCollector()
        {
            try
            {
                var dropCollector = new DropCollectorComponent();
                dropCollector.Init(remotePlayer.wgo);
                dropCollector.StartComponent();
                
                var dropCollectorField = typeof(PlayerComponent).GetField("_drop_collector",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    
                if (dropCollectorField != null)
                {
                    dropCollectorField.SetValue(remotePlayer, dropCollector);
                    CoopMod.Logger.LogInfo("[OnlineCoopManager] Remote player DropCollector initialized");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] Failed to init DropCollector: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Disable AI pathfinding components and physics on the remote player.
        /// The AILerp, Seeker, and Rigidbody2D components fight with our network position sync,
        /// constantly overwriting the position we set in LateUpdate.
        /// 
        /// ROOT CAUSE FOUND: The game uses RigidbodyInterpolation2D.Extrapolate on player characters.
        /// Unity's physics extrapolation predicts position between FixedUpdate frames.
        /// When we set transform.position in LateUpdate, the extrapolation moves it back on next frame.
        /// Solution: Disable Rigidbody2D simulation entirely for the remote player.
        /// </summary>
        private void DisableAIPathfinding()
        {
            if (remotePlayer == null) return;
            
            try
            {
                // Get the GameObject to search for components
                var go = remotePlayer.gameObject;
                
                // CRITICAL FIX: Disable Rigidbody2D simulation to stop physics extrapolation
                // from moving the player position between frames!
                // The game uses RigidbodyInterpolation2D.Extrapolate which predicts position
                // and fights with our transform.position assignments.
                var rigidbody2D = go.GetComponentInChildren<Rigidbody2D>(true);
                if (rigidbody2D != null)
                {
                    rigidbody2D.simulated = false; // Completely disable physics simulation
                    rigidbody2D.velocity = Vector2.zero;
                    rigidbody2D.angularVelocity = 0f;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Disabled Rigidbody2D simulation on remote player (found on {rigidbody2D.gameObject.name})");
                }
                else
                {
                    // Try the wgo path
                    if (remotePlayer.wgo?.components?.character?.body != null)
                    {
                        var body = remotePlayer.wgo.components.character.body;
                        body.simulated = false;
                        body.velocity = Vector2.zero;
                        body.angularVelocity = 0f;
                        CoopMod.Logger.LogInfo("[OnlineCoopManager] Disabled Rigidbody2D simulation via character.body");
                    }
                    else
                    {
                        CoopMod.Logger.LogWarning("[OnlineCoopManager] Rigidbody2D NOT FOUND on remote player!");
                    }
                }
                
                // NOTE: Local coop doesn't call StopMovement/StopImmediate and works fine.
                // We'll skip these calls to match local coop behavior.
                // The position will be controlled by our LateUpdate instead.
                
                // Disable AILerp - this is the component that moves the character along paths
                // Search in children too since it might not be on the root object
                var aiLerp = go.GetComponentInChildren<AILerp>(true);
                if (aiLerp != null)
                {
                    aiLerp.enabled = false;
                    aiLerp.canMove = false; // Also set canMove to false as extra safety
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Disabled AILerp on remote player (found on {aiLerp.gameObject.name})");
                }
                else
                {
                    CoopMod.Logger.LogWarning("[OnlineCoopManager] AILerp NOT FOUND on remote player!");
                }
                
                // Disable Seeker - this calculates paths for AILerp
                var seeker = go.GetComponentInChildren<Seeker>(true);
                if (seeker != null)
                {
                    seeker.enabled = false;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Disabled Seeker on remote player (found on {seeker.gameObject.name})");
                }
                
                // Also try to disable AIPath if it exists
                var aiPath = go.GetComponentInChildren<AIPath>(true);
                if (aiPath != null)
                {
                    aiPath.enabled = false;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] Disabled AIPath on remote player (found on {aiPath.gameObject.name})");
                }

                // LeaveTrailComponent.CustomUpdate also chooses and plays footstep sounds.
                // Those sounds are global rather than spatial, so a remote peer walking on
                // an indoor surface can otherwise replace the local player's outdoor steps.
                // RemoteFootsteps runs the update itself, with the sound held back, so
                // the remote player's footprints still show.
                if (remotePlayer.Trail != null)
                {
                    remotePlayer.Trail.UpdateTrails = false;
                    CoopMod.Logger.LogInfo("[OnlineCoopManager] Disabled trail and footstep simulation on remote player");
                }
                
                // CRITICAL FIX: DESTROY the shadow GameObjects on remote player
                // ObjectDynamicShadow creates dark circular shadows around characters.
                // The remote player shouldn't have its own shadows - they cause the
                // "dark fog" visual bug around the remote player in interiors.
                // We need to destroy them, not just disable, because the SpriteRenderers
                // on shadow children can still render even when the component is disabled.
                var dynamicShadow = go.GetComponentInChildren<ObjectDynamicShadow>(true);
                if (dynamicShadow != null)
                {
                    // Destroy the entire shadow GameObject and all its children
                    var shadowGO = dynamicShadow.gameObject;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] DESTROYING ObjectDynamicShadow GameObject: {shadowGO.name}");
                    UnityEngine.Object.Destroy(shadowGO);
                }
                
                // Also find and destroy any standalone shadow child GameObjects
                // (they might be on separate GameObjects from the parent shadow)
                var shadowChildren = go.GetComponentsInChildren<ObjectDynamicShadowChild>(true);
                foreach (var shadowChild in shadowChildren)
                {
                    if (shadowChild != null && shadowChild.gameObject != null)
                    {
                        CoopMod.Logger.LogInfo($"[OnlineCoopManager] DESTROYING ObjectDynamicShadowChild GameObject: {shadowChild.gameObject.name}");
                        UnityEngine.Object.Destroy(shadowChild.gameObject);
                    }
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] Error disabling AI pathfinding: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Copy the sorting layer configuration from local player to remote player.
        /// This ensures the remote player renders on the same layers as the local player,
        /// which is important for special scenes like the "in the dark" intro.
        /// </summary>
        private void CopySortingLayerFromLocalPlayer()
        {
            if (remotePlayer == null || localPlayer == null)
                return;
            
            try
            {
                // Get all sprite renderers from local player
                var localSprites = localPlayer.GetComponentsInChildren<SpriteRenderer>(true);
                var remoteSprites = remotePlayer.GetComponentsInChildren<SpriteRenderer>(true);
                
                if (localSprites.Length == 0 || remoteSprites.Length == 0)
                    return;
                
                // Find the main body sprite from local player (usually the one with non-default layer)
                string targetLayer = "Default";
                int targetOrder = 0;
                
                foreach (var sr in localSprites)
                {
                    // Skip shadow sprites
                    if (sr.gameObject.name.ToLower().Contains("shadow"))
                        continue;
                    
                    if (sr.sortingLayerName != "Default")
                    {
                        targetLayer = sr.sortingLayerName;
                        targetOrder = sr.sortingOrder;
                        break;
                    }
                }
                
                // Apply to remote player sprites
                foreach (var sr in remoteSprites)
                {
                    // Skip shadow sprites
                    if (sr.gameObject.name.ToLower().Contains("shadow"))
                        continue;
                    
                    if (sr.sortingLayerName != targetLayer)
                    {
                        sr.sortingLayerName = targetLayer;
                    }
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] Error copying sorting layer: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Log detailed comparison between local and remote player state to help diagnose visibility issues
        /// </summary>
        private void LogPlayerComparison()
        {
            if (localPlayer == null || remotePlayer == null) return;
            
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("===== PLAYER COMPARISON (Local vs Remote) =====");
                
                // GameObject state
                sb.AppendLine($"[GO] Local active: {localPlayer.gameObject.activeInHierarchy}, Remote active: {remotePlayer.gameObject.activeInHierarchy}");
                
                // Position
                sb.AppendLine($"[Pos] Local: {localPlayer.transform.position}, Remote: {remotePlayer.transform.position}");
                
                // WGO state
                if (localPlayer.wgo != null && remotePlayer.wgo != null)
                {
                    sb.AppendLine($"[WGO] Local is_player: {localPlayer.wgo.is_player}, Remote is_player: {remotePlayer.wgo.is_player}");
                }
                
                // Character state
                var localChar = localPlayer.wgo?.components?.character;
                var remoteChar = remotePlayer.wgo?.components?.character;
                if (localChar != null && remoteChar != null)
                {
                    sb.AppendLine($"[Char] Local control_enabled: {localChar.control_enabled}, Remote: {remoteChar.control_enabled}");
                    sb.AppendLine($"[Char] Local can_be_locally_controlled: {localChar.can_be_locally_controlled}, Remote: {remoteChar.can_be_locally_controlled}");
                    sb.AppendLine($"[Char] Local player_controlled_by_script: {localChar.player_controlled_by_script}, Remote: {remoteChar.player_controlled_by_script}");
                }
                
                // ChunkedGameObject state
                var localChunked = localPlayer.GetComponent<ChunkedGameObject>();
                var remoteChunked = remotePlayer.GetComponent<ChunkedGameObject>();
                if (localChunked != null && remoteChunked != null)
                {
                    sb.AppendLine($"[Chunk] Local always_active: {localChunked.always_active}, obj_visible: {localChunked.obj_visible}");
                    sb.AppendLine($"[Chunk] Remote always_active: {remoteChunked.always_active}, obj_visible: {remoteChunked.obj_visible}");
                }
                
                // SpriteRenderer count
                var localSprites = localPlayer.GetComponentsInChildren<SpriteRenderer>(true);
                var remoteSprites = remotePlayer.GetComponentsInChildren<SpriteRenderer>(true);
                sb.AppendLine($"[Sprites] Local count: {localSprites.Length}, Remote count: {remoteSprites.Length}");
                
                // Count enabled/disabled sprites
                int localEnabled = 0, localDisabled = 0, remoteEnabled = 0, remoteDisabled = 0;
                foreach (var sr in localSprites) { if (sr.enabled) localEnabled++; else localDisabled++; }
                foreach (var sr in remoteSprites) { if (sr.enabled) remoteEnabled++; else remoteDisabled++; }
                sb.AppendLine($"[Sprites] Local enabled: {localEnabled}, disabled: {localDisabled}");
                sb.AppendLine($"[Sprites] Remote enabled: {remoteEnabled}, disabled: {remoteDisabled}");
                
                // Check Rigidbody2D
                var localRb = localPlayer.GetComponentInChildren<Rigidbody2D>(true);
                var remoteRb = remotePlayer.GetComponentInChildren<Rigidbody2D>(true);
                if (localRb != null)
                    sb.AppendLine($"[RB2D] Local simulated: {localRb.simulated}, interpolation: {localRb.interpolation}");
                if (remoteRb != null)
                    sb.AppendLine($"[RB2D] Remote simulated: {remoteRb.simulated}, interpolation: {remoteRb.interpolation}");
                
                // Check AILerp
                var localAI = localPlayer.GetComponentInChildren<AILerp>(true);
                var remoteAI = remotePlayer.GetComponentInChildren<AILerp>(true);
                if (localAI != null)
                    sb.AppendLine($"[AILerp] Local enabled: {localAI.enabled}, canMove: {localAI.canMove}");
                if (remoteAI != null)
                    sb.AppendLine($"[AILerp] Remote enabled: {remoteAI.enabled}, canMove: {remoteAI.canMove}");
                
                sb.AppendLine("===== END COMPARISON =====");
                CoopMod.Logger.LogInfo(sb.ToString());
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] LogPlayerComparison error: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Teleport the remote player to a specific position.
        /// Called when the local player teleports (e.g., to "player_in_the_dark" for intro cutscene).
        /// </summary>
        public void TeleportRemotePlayerTo(Vector3 position)
        {
            if (remotePlayer == null)
            {
                CoopMod.Logger.LogWarning("[OnlineCoopManager] Cannot teleport remote player - remotePlayer is null");
                return;
            }
            
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Teleporting remote player to {position}");
            
            // Lock position sync for a brief period to prevent network messages from overwriting
            teleportLockActive = true;
            teleportLockEndTime = Time.time + 3f; // Lock for 3 seconds
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Teleport lock activated for 3 seconds");
            
            // Immediately set position on all transforms
            remotePlayer.transform.position = position;
            if (remotePlayer.wgo != null)
            {
                remotePlayer.wgo.transform.position = position;
            }
            
            // Force GhostDriver to snap to position (bypasses interpolation)
            if (ghostDriver != null)
            {
                ghostDriver.ForcePosition(position);
            }
            
            // Update target position so LateUpdate doesn't fight us
            targetRemotePosition = position;
            lastLocalPlayerPosition = MainGame.me?.player?.transform.position ?? position;
            
            // Recalculate chunk for proper rendering
            try
            {
                var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
                if (chunked != null)
                {
                    chunked.RecalculateChunk();
                }
            }
            catch { }
            
            // Re-disable AI pathfinding in case it got re-enabled
            DisableAIPathfinding();
            
            // Force visibility
            ForceRemotePlayerVisible();
            
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Remote player teleported successfully to {position}");
        }


        private bool ShouldUseIntroFollowPositioning()
        {
            return GameLoadSync.Instance?.IsInIntroPhase == true && !remotePositionSeededFromSidecar &&
                !introHouseLayoutCommitted;
        }

        /// <summary>
        /// Switches the visible intro party from the dark-zone formation to the
        /// house carpet as soon as vanilla teleports the local player home. The
        /// intro state remains alive for the final dialogue lines and is cleaned
        /// up when the script actually ends.
        /// </summary>
        public void TransitionRedEyeIntroFormationToHouse()
        {
            RedEyeIntroFormationState state = redEyeIntroFormation;
            if (state == null || state.PostIntroSlotsCommitted)
                return;

            if (!CommitRedEyePostIntroSlots(state))
            {
                CoopMod.Logger.LogWarning(
                    "[IntroFormation] Could not apply house layout at gd_player_respawn");
                return;
            }

            MaintainRedEyePostIntroHouseFormation(state);
            CoopMod.Logger.LogInfo(
                "[IntroFormation] Entered house; switched immediately to post-intro carpet layout while dialogue remains active");
        }

        private bool CommitRedEyePostIntroSlots(
            RedEyeIntroFormationState state)
        {
            if (state == null || state.SlotPositions.Count == 0)
                return false;

            PlayerComponent source = state.LocalSourcePlayer;
            if (source == null)
                return false;

            Vector3 anchorDelta =
                source.transform.position - state.LastLayoutAnchor;
            if (anchorDelta.sqrMagnitude > 0.0001f)
            {
                var slotIds = new List<ulong>(state.SlotPositions.Keys);
                for (int i = 0; i < slotIds.Count; i++)
                {
                    ulong slotId = slotIds[i];
                    state.SlotPositions[slotId] += anchorDelta;
                }
            }

            ApplyPostIntroHouseCarpetLayout(
                state,
                source.transform.position);

            CSteamID localSteamID = SteamUser.GetSteamID();
            if (localSteamID == CSteamID.Nil ||
                !state.SlotPositions.TryGetValue(
                    localSteamID.m_SteamID,
                    out Vector3 localSlot))
            {
                return false;
            }

            if (source.wgo != null)
                source.wgo.PlaceAtPos(localSlot);
            else
                source.transform.position = localSlot;
            ApplyRedEyePostIntroHouseFacing(source);

            ChunkedGameObject sourceChunked =
                source.GetComponent<ChunkedGameObject>();
            sourceChunked?.RecalculateChunk();

            if (remotePlayerSteamID != CSteamID.Nil &&
                state.SlotPositions.TryGetValue(
                    remotePlayerSteamID.m_SteamID,
                    out Vector3 primaryRemoteSlot))
            {
                targetRemotePosition = primaryRemoteSlot;
                hasReceivedRemotePlayerPosition = true;
                ghostDriver?.ForcePosition(primaryRemoteSlot);
            }

            foreach (KeyValuePair<ulong, SecondaryRemotePeer> entry in
                     secondaryRemotePeers)
            {
                SecondaryRemotePeer peer = entry.Value;
                if (peer == null ||
                    !state.SlotPositions.TryGetValue(
                        entry.Key,
                        out Vector3 remoteSlot))
                {
                    continue;
                }

                peer.TargetPosition = remoteSlot;
                peer.HasPosition = true;
                peer.Ghost?.ForcePosition(remoteSlot);
            }

            CoopMod.Logger.LogInfo(
                $"[IntroFormation] Committed post-intro party slots; local={localSlot}, players={state.SlotPositions.Count}, facing=Right");
            state.PostIntroSlotsCommitted = true;
            introHouseLayoutCommitted = true;
            return true;
        }

        private void MaintainRedEyePostIntroHouseFormation(
            RedEyeIntroFormationState state)
        {
            if (state == null || !state.PostIntroSlotsCommitted)
                return;

            CSteamID localSteamID = SteamUser.GetSteamID();
            if (localSteamID == CSteamID.Nil ||
                !state.SlotPositions.TryGetValue(
                    localSteamID.m_SteamID,
                    out Vector3 localSlot))
            {
                return;
            }

            PlayerComponent source = state.LocalSourcePlayer;
            if (source != null)
            {
                source.transform.position = localSlot;
                if (source.wgo != null)
                    source.wgo.transform.position = localSlot;
                ApplyRedEyePostIntroHouseFacing(source);
            }
            for (int i = 0; i < state.HiddenRenderers.Count; i++)
            {
                Renderer renderer = state.HiddenRenderers[i].Key;
                if (renderer != null)
                    renderer.enabled = false;
            }

            PlayerComponent presentation = state.LocalPresentationPlayer;
            PlaceRedEyePresentationPlayer(
                presentation,
                localSlot,
                null,
                null,
                RedEyePostIntroHouseFacing);

            RedEyeLineupRoster roster = GetRedEyeLineup(state);
            Transform presentationHead = presentation?.wgo?.bubble_pos_tf;
            Vector3 canonicalBubbleOffset = presentationHead != null
                ? presentationHead.position - presentation.transform.position
                : new Vector3(0f, 72f, 0f);

            for (int i = 0; i < roster.Count && i < 4; i++)
            {
                CSteamID steamID = roster[i];
                if (!state.SlotPositions.TryGetValue(
                        steamID.m_SteamID,
                        out Vector3 slotPosition))
                {
                    continue;
                }

                PlayerComponent representedPlayer =
                    state.LocalPresentationPlayer;
                if (steamID != localSteamID)
                {
                    PlayerComponent remote = GetRemotePlayerComponent(steamID);
                    if (remote == null)
                        continue;
                    representedPlayer = remote;

                    GhostDriver ghost = steamID == remotePlayerSteamID
                        ? ghostDriver
                        : secondaryRemotePeers.TryGetValue(
                            steamID.m_SteamID,
                            out SecondaryRemotePeer peer)
                            ? peer.Ghost
                            : null;
                    PlaceRedEyePresentationPlayer(
                        remote,
                        slotPosition,
                        ghost,
                        null,
                        RedEyePostIntroHouseFacing);
                }

                Transform dialogueAnchor = UpdateRedEyeDialogueAnchor(
                    state,
                    steamID,
                    slotPosition + canonicalBubbleOffset);
                RetargetPlayerNameTag(
                    state, steamID, representedPlayer, dialogueAnchor);
                ApplyDialogueNameTagVisibility(steamID);
            }

            if (state.LocalBubbleAnchor != null)
            {
                state.LocalBubbleAnchor.position =
                    localSlot + canonicalBubbleOffset;
            }

            ApplyRedEyeFormationNameTagLayout(state, roster);
        }

        private static void ApplyPostIntroHouseCarpetLayout(
            RedEyeIntroFormationState state,
            Vector3 anchor)
        {
            if (state == null)
                return;

            // The vanilla respawn is centered on the carpet. The calculator keeps
            // the original upper/lower pair and extends later slots toward the
            // chest at the open end of the carpet. It lays out only three and
            // four players (fewer keep the native respawn), and only the players
            // that have loaded into this world: a lobby member that has not
            // loaded has no slot and does not push anybody else. The roster is
            // read fresh here, and the line-up kept for the house hold is
            // refreshed on its next read.
            state.NextLineupRefreshAt = 0f;
            List<CSteamID> roster = GetDeterministicLobbyRoster();
            var orderedIds = new List<ulong>(roster.Count);
            for (int i = 0; i < roster.Count; i++)
                orderedIds.Add(roster[i].m_SteamID);

            var slots = new PartyFormationSlot[PartyFormationLayout.MaxPartySize];
            if (!PartyFormationLayout.TryBuild(
                    PartyFormationKind.HouseCarpet,
                    orderedIds,
                    0f,
                    0f,
                    CalculateRedEyeFormationSpacing(),
                    slots,
                    out int playerCount,
                    out PartyFormationFault fault))
            {
                // One or two players keep the native respawn; any other refusal
                // leaves the slots already placed where they are.
                if (fault != PartyFormationFault.UnsupportedPartySize)
                {
                    CoopMod.Logger.LogWarning(
                        $"[IntroFormation] Post-intro carpet layout refused: {fault}");
                }
                return;
            }

            for (int slot = 0; slot < playerCount; slot++)
            {
                state.SlotPositions[slots[slot].SteamId] = anchor +
                    new Vector3(slots[slot].OffsetX, slots[slot].OffsetY, 0f);
            }

            CoopMod.Logger.LogInfo(
                $"[IntroFormation] Applied {playerCount}-player post-intro carpet layout");
        }

        private static void ApplyRedEyePostIntroHouseFacing(
            PlayerComponent player)
        {
            BaseCharacterComponent character =
                player?.wgo?.components?.character;
            if (character == null)
                return;

            Vector2 facing = RedEyePostIntroHouseFacing;
            character.OnStopped();
            character.direction = facing;
            character.LookAt(facing);
        }

        private void RetargetPlayerNameTag(
            CSteamID steamID,
            Transform target)
        {
            GameObject nameTag = GetPlayerNameTag(steamID);
            PlayerNameTag component =
                nameTag != null ? nameTag.GetComponent<PlayerNameTag>() : null;
            if (component != null)
                component.Target = target;
        }

        private static void PlaceRedEyePresentationPlayer(
            PlayerComponent player,
            Vector3 position,
            GhostDriver ghost,
            WorldGameObject redEyeActor,
            Vector3 fallbackLookDirection)
        {
            if (player == null)
                return;

            if (!player.gameObject.activeSelf)
                player.gameObject.SetActive(true);
            player.transform.position = position;
            if (player.wgo != null)
                player.wgo.transform.position = position;
            ghost?.ForcePosition(position);

            ChunkedGameObject chunked = player.GetComponent<ChunkedGameObject>();
            if (chunked != null)
            {
                chunked.always_active = true;
                if (!chunked.obj_visible)
                {
                    chunked.obj_visible = true;
                    chunked.UpdateVisibility();
                }
            }

            Renderer[] renderers = player.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = true;
            }

            BaseCharacterComponent character = player.wgo?.components?.character;
            if (character != null)
            {
                // Stop first: native ProcessDirection ignores LookAt while a
                // work animation is still active.
                if (character.anim_state != CharAnimState.Idle)
                    character.OnStopped();
                if (redEyeActor != null)
                    character.LookAt(redEyeActor);
                else
                    character.LookAt((Vector2)fallbackLookDirection);
            }
        }

        private static WorldGameObject ResolveRedEyeActor(
            RedEyeIntroFormationState state)
        {
            if (state.RedEyeActor != null)
                return state.RedEyeActor;

            float now = Time.realtimeSinceStartup;
            if (now < state.NextActorLookupAt)
                return null;

            state.NextActorLookupAt = now + 0.25f;
            try
            {
                state.RedEyeActor = WorldMap.GetWorldGameObjectByCustomTag(
                    "stranger",
                    true);
            }
            catch { }
            return state.RedEyeActor;
        }

        private static float CalculateRedEyeFormationSpacing()
        {
            Camera cam = Camera.main;
            if (cam == null)
                return 90f;

            float viewportWidth = cam.orthographicSize * 2f * cam.aspect;
            float screenWidth = Screen.width > 0 ? Screen.width : 1920f;
            float worldUnitsPerPixel = viewportWidth / screenWidth;
            return Mathf.Clamp(
                RedEyeFormationPixelSpacing * worldUnitsPerPixel,
                6f,
                180f);
        }

        // The party that stands in the Red Eye line-up and on the house carpet:
        // this player plus every other lobby member that has loaded into this
        // world, ascending by Steam ID. A member that has not loaded gets no
        // slot and moves nobody until it has; a member that left closes up the
        // line on the next call. The loaded test is the transport's, so every
        // machine asks the same question; it is not the wider participation test,
        // which also counts an accepted joiner that is still loading.
        private static List<CSteamID> GetDeterministicLobbyRoster()
        {
            var roster = new List<CSteamID>();
            ulong local = SteamUser.GetSteamID().m_SteamID;
            var lobbyMembers = new List<ulong>();
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby &&
                lobby.CurrentLobbyID != CSteamID.Nil)
            {
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(
                    lobby.CurrentLobbyID);
                for (int i = 0; i < memberCount; i++)
                {
                    CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(
                        lobby.CurrentLobbyID,
                        i);
                    if (member != CSteamID.Nil)
                        lobbyMembers.Add(member.m_SteamID);
                }
            }

            // The transport settles who has loaded once for the whole call. With
            // no transport nobody else is proven loaded, so only this player.
            SteamP2PManager transport = SteamP2PManager.Instance;
            var ordered = new List<ulong>(4);
            bool built = transport != null
                ? transport.TryBuildLoadedPartyRoster(lobbyMembers, local, ordered)
                : PartyFormationLayout.TryOrderLoadedRoster(lobbyMembers, null, local, ordered);
            if (!built)
                return roster;

            for (int i = 0; i < ordered.Count; i++)
                roster.Add(new CSteamID(ordered[i]));
            return roster;
        }

        private static string BuildRosterSignature(List<CSteamID> roster)
        {
            var builder = new System.Text.StringBuilder();
            for (int i = 0; i < roster.Count && i < 4; i++)
            {
                if (i > 0)
                    builder.Append(", ");
                builder.Append(i + 1)
                    .Append('=')
                    .Append(NameTagManager.GetSteamDisplayName(roster[i]))
                    .Append('(')
                    .Append(roster[i].m_SteamID);
                builder.Append(')');
            }
            return builder.ToString();
        }

        private static void CopySortingLayer(
            PlayerComponent source,
            PlayerComponent destination)
        {
            if (source == null || destination == null)
                return;

            SpriteRenderer[] sourceSprites =
                source.GetComponentsInChildren<SpriteRenderer>(true);
            SpriteRenderer[] destinationSprites =
                destination.GetComponentsInChildren<SpriteRenderer>(true);
            if (sourceSprites.Length == 0 || destinationSprites.Length == 0)
                return;

            string sortingLayer = sourceSprites[0].sortingLayerName;
            for (int i = 0; i < sourceSprites.Length; i++)
            {
                SpriteRenderer renderer = sourceSprites[i];
                if (renderer != null &&
                    renderer.gameObject.name.IndexOf(
                        "shadow",
                        System.StringComparison.OrdinalIgnoreCase) < 0 &&
                    renderer.sortingLayerName != "Default")
                {
                    sortingLayer = renderer.sortingLayerName;
                    break;
                }
            }

            for (int i = 0; i < destinationSprites.Length; i++)
            {
                SpriteRenderer renderer = destinationSprites[i];
                if (renderer != null &&
                    renderer.gameObject.name.IndexOf(
                        "shadow",
                        System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    renderer.sortingLayerName = sortingLayer;
                }
            }
        }
        

        private static float Distance2D(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }
        
        
        // Track remote player animation state (tool use, attack, etc.)
        private CharAnimState remoteAnimState
        {
            get => CompatibilityRemotePeerRecord?.Animation ?? CharAnimState.Idle;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.Animation = value; }
        }

        private ItemDefinition.ItemType remoteAnimItemType
        {
            get => CompatibilityRemotePeerRecord?.ItemType ?? ItemDefinition.ItemType.None;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.ItemType = value; }
        }

        private bool remoteAnimIsToolActive
        {
            get => CompatibilityRemotePeerRecord?.ToolAnimationActive == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.ToolAnimationActive = value; }
        }
        // Vanilla StopUsingTool clears ToolComponent but can leave anim_state at
        // Tool. Do not let a slower parity/raw-visual packet resurrect that pose
        // after the reliable animation/work-stop signal.
        private bool remoteActionExplicitlyStopped
        {
            get => CompatibilityRemotePeerRecord?.ActionExplicitlyStopped == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.ActionExplicitlyStopped = value; }
        }

        // Legacy reads follow the currently selected exact admission; all
        // remote avatar contexts live on their owning SecondaryRemotePeer.
        private RemotePlayerRuntimeContext remoteRuntimeContext =>
            CompatibilityRemotePeerRecord?.RuntimeContext;

        private string remoteRuntimeZoneId =>
            remoteRuntimeContext?.ZoneId ?? string.Empty;

        private string remoteRuntimeSubZoneId =>
            remoteRuntimeContext?.SubZoneId ?? string.Empty;

        private bool remoteRuntimeIsInDungeon =>
            remoteRuntimeContext?.IsInDungeon == true;

        private int remoteRuntimeDungeonLevel =>
            remoteRuntimeContext?.DungeonLevel ?? -1;

        private string remoteRuntimeDungeonPresetName =>
            remoteRuntimeContext?.DungeonPresetName ?? string.Empty;

        private static readonly Dictionary<BaseCharacterComponent, Item>
            SessionActorOverheadProjections =
                new Dictionary<BaseCharacterComponent, Item>();
        
        public void ClearRemoteWorkAnimation()
        {
            ClearRemoteWorkAnimation(remotePlayerSteamID);
        }

        public void ClearRemoteWorkAnimation(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;
            var orderedPlayer = peer == remotePlayerSteamID ? remotePlayer :
                (secondaryRemotePeers.TryGetValue(peer.m_SteamID, out var orderedPeer) ? orderedPeer.Player : null);
            if (TryReplayOrderedPlayerPose(orderedPlayer)) return;
            if (FishingPresentationSync.Instance?.IsRemoteFishing(peer) == true)
                return;

            if (peer != remotePlayerSteamID)
            {
                if (!secondaryRemotePeers.TryGetValue(
                        peer.m_SteamID,
                        out SecondaryRemotePeer secondary))
                {
                    return;
                }

                secondary.Animation = CharAnimState.Idle;
                secondary.ItemType = ItemDefinition.ItemType.None;
                secondary.ToolAnimationActive = false;
                secondary.ActionExplicitlyStopped = true;
                ClearToolVisual(secondary.Player?.wgo?.components?.character);
                return;
            }

            remoteAnimState = CharAnimState.Idle;
            remoteAnimItemType = ItemDefinition.ItemType.None;
            remoteAnimIsToolActive = false;
            remoteActionExplicitlyStopped = true;
            ClearToolVisual(remotePlayer?.wgo?.components?.character);
            CoopMod.Logger.LogInfo(
                "[OnlineCoopManager] Cleared remote work animation");
        }

        public void ReconcileRemoteActionVisual(CSteamID peer)
        {
            // Fishing owns the shared tool sprites until its presentation ends.
            if (FishingPresentationSync.Instance?.IsRemoteFishing(peer) == true)
                return;
            if (peer == remotePlayerSteamID)
            {
                if (remoteActionExplicitlyStopped)
                    ClearStaleToolVisual(
                        remotePlayer?.wgo?.components?.character,
                        remoteIsMoving);
                return;
            }

            if (secondaryRemotePeers.TryGetValue(
                    peer.m_SteamID,
                    out SecondaryRemotePeer secondary) &&
                secondary.ActionExplicitlyStopped)
            {
                ClearStaleToolVisual(
                    secondary.Player?.wgo?.components?.character,
                    secondary.Moving);
            }
        }

        private static void ClearToolVisual(BaseCharacterComponent character)
        {
            if (character == null)
                return;

            character.SetAnimationState(
                CharAnimState.Idle,
                ItemDefinition.ItemType.None);
            ClearRemoteToolGraphics(character);
        }

        private static void ClearStaleToolVisual(
            BaseCharacterComponent character,
            bool isMoving)
        {
            PlayerComponent player = character?.player;
            bool toolVisible =
                player?.spr_tool?.sprite != null ||
                player?.spr_tool_2?.sprite != null;
            if (character == null ||
                (!toolVisible && character.anim_state != CharAnimState.Tool))
            {
                return;
            }

            if (character.anim_state == CharAnimState.Tool)
            {
                character.SetAnimationState(
                    isMoving ? CharAnimState.Walking : CharAnimState.Idle,
                    ItemDefinition.ItemType.None);
            }
            ClearRemoteToolGraphics(character);
        }

        // Match ordinary parity's stopped-tool rejection without touching native
        // animation. In particular, a newer Idle must replace a queued Tool;
        // otherwise formation cleanup would resurrect the obsolete action.
        private void CacheHeldRemoteParityAction(
            CSteamID peer, int animState, int itemType, int globalState)
        {
            var player = peer == remotePlayerSteamID ? remotePlayer :
                (secondaryRemotePeers.TryGetValue(peer.m_SteamID, out var record) ? record.Player : null);
            if (HasOrderedPlayerPose(player)) return;
            CharAnimState state = (CharAnimState)animState;
            ItemDefinition.ItemType type = (ItemDefinition.ItemType)itemType;
            bool active = state != CharAnimState.Idle && state != CharAnimState.Walking;
            if (peer == remotePlayerSteamID)
            {
                if (remoteActionExplicitlyStopped && IsToolActionState(state, globalState))
                    return;
                remoteAnimState = state;
                remoteAnimItemType = type;
                remoteAnimIsToolActive = active;
                // Idle/walk snapshots cannot clear an explicit stop; actual
                // action packets or a non-tool action can start a new action.
                if (active)
                    remoteActionExplicitlyStopped = false;
                return;
            }

            if (!secondaryRemotePeers.TryGetValue(peer.m_SteamID,
                    out SecondaryRemotePeer secondary) || secondary == null)
                return;
            if (secondary.ActionExplicitlyStopped && IsToolActionState(state, globalState))
                return;
            secondary.Animation = state;
            secondary.ItemType = type;
            secondary.ToolAnimationActive = active;
            if (active)
                secondary.ActionExplicitlyStopped = false;
        }

        /// <summary>
        /// Handles vanilla SetOverheadItem calls made against an online session
        /// actor. Vanilla couples that visual setter to local quest checks and
        /// auto-use against MainGame.me.player, so a remote actor must use the
        /// reduced side-effect-free projection below instead.
        /// </summary>
        internal bool TryHandleSessionActorOverheadSetter(
            BaseCharacterComponent character,
            Item item)
        {
            if (!IsManagedSessionActor(character))
                return false;

            try
            {
                if (item == null || item.IsEmpty())
                {
                    ApplyRemoteOverheadProjection(character, null);
                    return true;
                }

                if (!TryCreateRemoteOverheadProjection(
                        item,
                        out Item projection,
                        out string error))
                {
                    ReportRemoteOverheadRejection(
                        "Rejected a vanilla session-actor overhead mutation: " +
                        error);
                    return true;
                }

                ApplyRemoteOverheadProjection(character, projection);
            }
            catch (System.Exception ex)
            {
                ReportRemoteOverheadRejection(
                    "Failed to apply a session-actor overhead projection: " +
                    ex.GetType().Name);
            }

            // Once the target is known to be a remote/session actor, always skip
            // the side-effectful vanilla body even when projection fails.
            return true;
        }

        /// <summary>
        /// Preserves the separate carried-item visual when vanilla clears tool
        /// graphics. The original zero-tool branch reads the logical
        /// overhead_item field, which intentionally remains empty for a session
        /// actor, and then invokes the side-effectful overhead setter.
        /// </summary>
        internal bool TryHandleSessionActorToolGraphics(
            BaseCharacterComponent character,
            int toolNumber)
        {
            if (toolNumber != 0 || !IsManagedSessionActor(character))
                return false;

            try
            {
                ClearRemoteToolGraphics(character);
            }
            catch (System.Exception ex)
            {
                ReportRemoteOverheadRejection(
                    "Failed to clear session-actor tool graphics: " +
                    ex.GetType().Name);
            }
            return true;
        }

        internal bool IsManagedSessionActor(BaseCharacterComponent character)
        {
            if (character == null)
                return false;
            if (sessionActorSpawnDepth > 0)
                return true;
            if (remotePlayer?.wgo?.components?.character == character)
                return true;

            foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
            {
                if (peer?.Player?.wgo?.components?.character == character)
                    return true;
            }

            RedEyeIntroFormationState formation = redEyeIntroFormation;
            if (formation?.LocalPresentationPlayer?.wgo?.components?.character ==
                character)
            {
                return true;
            }
            return false;
        }

        private void ApplyRemoteOverheadItem(BaseCharacterComponent character, bool hasOverhead, string overheadItemJson)
        {
            if (PlayerVisualSync.Instance?.OwnsCarryVisual(character) == true) return;
            if (!hasOverhead || string.IsNullOrEmpty(overheadItemJson))
            {
                if (HasRemoteOverheadProjection(character))
                    ApplyRemoteOverheadProjection(character, null);
                return;
            }

            if (!BoundedItemJson.TryDeserialize(
                    overheadItemJson,
                    emptyCreatesDefaultItem: false,
                    ownershipContext:
                        ItemOwnershipContext.SessionActorProjection,
                    out Item item,
                    out string error))
            {
                ReportRemoteOverheadRejection(
                    "Rejected unsafe remote overhead item: " + error);
                return;
            }
            if (item == null || item.IsEmpty())
            {
                if (HasRemoteOverheadProjection(character))
                    ApplyRemoteOverheadProjection(character, null);
                return;
            }

            if (!TryCreateRemoteOverheadProjection(
                    item,
                    out Item projection,
                    out string projectionError))
            {
                ReportRemoteOverheadRejection(
                    "Rejected remote overhead projection: " + projectionError);
                return;
            }

            ApplyRemoteOverheadProjection(character, projection);
        }


        private static void ClearRemoteToolGraphics(
            BaseCharacterComponent character)
        {
            if (character == null)
                return;

            if (character.skin != null)
                character.skin.weapon = 0;
            PlayerComponent player = character.player;
            if (player?.spr_tool != null)
                player.spr_tool.sprite = null;
            if (player?.spr_tool_2 != null)
                player.spr_tool_2.sprite = null;
            if (player?.light_go != null)
                player.light_go.SetActive(false);

            // Vanilla SetToolGraphics(0) delegates to SetOverheadItem, which
            // checks local campaign quests even for a remote proxy. Restore the
            // separately held reduced visual through the side-effect-free path.
            SessionActorOverheadProjections.TryGetValue(
                character,
                out Item projection);
            ApplyRemoteOverheadProjection(character, projection);
        }

        private static bool HasRemoteOverheadProjection(
            BaseCharacterComponent character)
        {
            return character != null &&
                   SessionActorOverheadProjections.TryGetValue(
                       character,
                       out Item projection) &&
                   projection != null &&
                   !projection.IsEmpty();
        }

        private static void ForgetRemoteOverheadProjection(
            PlayerComponent player)
        {
            BaseCharacterComponent character =
                player?.wgo?.components?.character;
            if (character != null)
                SessionActorOverheadProjections.Remove(character);
        }

        private const int MaxRemoteOverheadDiagnostics = 16;
        private static readonly HashSet<string> RemoteOverheadDiagnostics =
            new HashSet<string>(System.StringComparer.Ordinal);

        private static void ReportRemoteOverheadRejection(string reason)
        {
            string bounded = string.IsNullOrEmpty(reason)
                ? "unspecified rejection"
                : reason.Length <= StateOwnershipPolicy.MaxDiagnosticKeyLength
                    ? reason
                    : reason.Substring(
                        0,
                        StateOwnershipPolicy.MaxDiagnosticKeyLength);
            lock (RemoteOverheadDiagnostics)
            {
                if (RemoteOverheadDiagnostics.Count >=
                        MaxRemoteOverheadDiagnostics ||
                    !RemoteOverheadDiagnostics.Add(bounded))
                {
                    return;
                }
            }

            CoopMod.Logger.LogWarning("[OnlineCoop] " + bounded);
        }
        
        // Track remote player movement state
        private Vector2 remoteDirection
        {
            get => CompatibilityRemotePeerRecord?.Direction ?? Vector2.down;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.Direction = value; }
        }

        private bool remoteIsMoving
        {
            get => CompatibilityRemotePeerRecord?.Moving == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.Moving = value; }
        }
        private bool lastSentIsMoving;
        private Vector2 lastSentDirection = Vector2.down;
        // The action pose the last published movement sample carried. A pose
        // change also goes out on this lane (see PoseChangedSinceLastSample).
        private int lastSentAnimationState = -1;
        private int lastSentItemType = -1;
        
        // Track last applied state to avoid resetting every frame
        private bool lastAppliedRemoteIsMoving
        {
            get => CompatibilityRemotePeerRecord?.AppliedMoving == true;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.AppliedMoving = value; }
        }

        private Vector2 lastAppliedRemoteDirection
        {
            get => CompatibilityRemotePeerRecord?.AppliedDirection ?? Vector2.down;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.AppliedDirection = value; }
        }
        
        // Smoothing: delay before transitioning to idle (prevents flicker)
        private float remoteIdleTimer
        {
            get => CompatibilityRemotePeerRecord?.IdleTimer ?? 0f;
            set { if (CompatibilityRemotePeerRecord is SecondaryRemotePeer record && IsRemotePeerRecordCurrent(record)) record.IdleTimer = value; }
        }
        private const float IDLE_DELAY = 0.15f; // Wait 150ms before showing idle
        
        // Logging throttle for intro phase to avoid spam
        private float lastIntroLogTime;
        private const float INTRO_LOG_INTERVAL = 0.5f;
        
        // Track control state to detect when player gains control after cutscene
        private bool wasControlDisabled;
        
        // Keepalive for heartbeat - send position even when idle to prevent false timeouts
        private float lastKeepAliveTime;
        private const float KEEPALIVE_INTERVAL = 3f; // Send keepalive every 3 seconds when idle
        
        private void Update()
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                UpdateInternal();
            }
            finally
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.Update", __profStart);
            }
        }

        private void UpdateInternal()
        {
            long section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            TickStateReceiverReadiness();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.Readiness", section);
            section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            TickStuckControlWatchdog();
            GameLoadSync.Instance?.TickJoinerIntroPresentation();
            UpdateSessionChatOverlayLifecycle();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.Misc", section);

            if (!IsOnlineCoopEnabled)
            {
                // Check if we should auto-enable online coop
                // But don't auto-re-enable right after a timeout disconnect
                if (Time.realtimeSinceStartup - lastTimeoutDisconnectTime > AUTO_ENABLE_COOLDOWN)
                {
                    CheckAutoEnable();
                }
                return;
            }

            section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            TickSecondaryRemotePeers();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.RemotePeers", section);

            section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            NpcInteractionSyncPatches.TickRemoteDonkeyStateSync();
            CutsceneSyncPatches.TickRemoteCutsceneSession();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.NpcCutscene", section);

            // Check if we're in the intro phase OR in a cutscene (control disabled)
            // Both require position sync so remote player follows teleports
            bool isInIntroPhase = GameLoadSync.Instance?.IsInIntroPhase == true;
            
            // Lobby-based disconnect detection: periodically check if remote player is still in the lobby
            // This is more reliable than packet-based heartbeat since idle players don't send packets
            if (Time.realtimeSinceStartup - lastLobbyCheckTime >= LOBBY_CHECK_INTERVAL)
            {
                lastLobbyCheckTime = Time.realtimeSinceStartup;
                section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                bool remoteStillInLobby = IsRemotePlayerInLobby();
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.LobbyCheck", section);
                
                if (!remoteStillInLobby)
                {
                    if (!remotePlayerMissingFromLobby)
                    {
                        // First time noticing they're missing
                        remotePlayerMissingFromLobby = true;
                        remotePlayerMissingSince = Time.realtimeSinceStartup;
                        CoopMod.Logger.LogWarning("[OnlineCoopManager] Remote player not found in lobby! Starting disconnect timer...");
                    }
                    else if (Time.realtimeSinceStartup - remotePlayerMissingSince >= LOBBY_DISCONNECT_TIMEOUT)
                    {
                        // They've been missing for too long
                        CoopMod.Logger.LogWarning($"[OnlineCoopManager] LOBBY DISCONNECT: Remote player missing from lobby for {LOBBY_DISCONNECT_TIMEOUT}s! Treating as disconnected.");
                        lastTimeoutDisconnectTime = Time.realtimeSinceStartup;
                        
                        if (!IsHost)
                        {
                            ShowDisconnectDialogAndReturnToTitle("Lost connection to host.");
                        }
                        else
                        {
                            CSteamID missingPeer = remotePlayerSteamID;
                            CoopMod.Logger.LogInfo(
                                "[OnlineCoopManager] Primary client left lobby; " +
                                "cleaning up only that peer...");
                            HandlePeerLeftLobby(
                                missingPeer,
                                SteamFriends.GetFriendPersonaName(missingPeer));
                        }
                        return;
                    }
                }
                else
                {
                    // They're back or still here
                    if (remotePlayerMissingFromLobby)
                    {
                        CoopMod.Logger.LogInfo("[OnlineCoopManager] Remote player found in lobby again.");
                    }
                    remotePlayerMissingFromLobby = false;
                }
            }
            bool hasPlayerChar = MainGame.me?.player_char != null;
            bool controlEnabled = hasPlayerChar && MainGame.me.player_char.control_enabled;
            bool useIntroFollowPositioning = ShouldUseIntroFollowPositioning();
            
            // Detect when player gains control after a cutscene (control transitions from disabled to enabled)
            // This is when we should end the intro phase
            if (isInIntroPhase && !useIntroFollowPositioning && controlEnabled)
            {
                CoopMod.Logger.LogInfo("[OnlineCoopManager] Ending intro phase for sidecar-seeded existing save");
                GameLoadSync.Instance?.EndIntroPhase();
                isInIntroPhase = false;
                useIntroFollowPositioning = false;
            }
            else if (wasControlDisabled && controlEnabled && useIntroFollowPositioning)
            {
                CoopMod.Logger.LogInfo("[OnlineCoopManager] Player gained control - ending intro phase (control transition detected)");
                GameLoadSync.Instance?.EndIntroPhase();
                isInIntroPhase = false;
                useIntroFollowPositioning = false;
            }
            wasControlDisabled = !controlEnabled;
            
            // DISABLED: the previous 5s auto-end fallback fired during the brief controllable
            // window between the intro animation and the dark-zone scene (camera_in_the_dark),
            // which broke the dark-zone follow logic in LateUpdate. The control-transition
            // detector above correctly ends intro phase when the dark scene finishes and the
            // player regains control for real. Existing-save lobby loads can still trip
            // ShowIntro, but sidecar-seeded loads are ended above and do not use dark-zone
            // follow positioning.
            //
            // If we ever discover a code path that leaves intro phase stuck TRUE, use a very
            // long conservative delay (>= 60s, covers full intro + dark scene) and require that
            // we've observed at least one disabled->enabled transition first (i.e. the dark
            // scene actually played) before auto-ending.
            // During cutscenes (control disabled), we're in "cutscene mode" - always sync positions
            bool isInCutscene = !controlEnabled;
            
            // Log during intro/cutscene phase for debugging (throttled)
            if ((useIntroFollowPositioning || isInCutscene) && Time.time - lastIntroLogTime >= INTRO_LOG_INTERVAL)
            {
                lastIntroLogTime = Time.time;
                Vector3 localPos = localPlayer != null ? localPlayer.transform.position : Vector3.zero;
                CoopMod.Logger.LogDebug($"[OnlineCoopManager] Update: useIntroFollowPositioning={useIntroFollowPositioning}, isInIntroPhase={isInIntroPhase}, isInCutscene={isInCutscene}, controlEnabled={controlEnabled}, localPlayer={localPlayer != null}, pos={localPos}");
            }
            
            // During normal gameplay, don't sync positions until player has control
            // During intro phase or cutscene, always sync so remote player follows teleports
            if (!useIntroFollowPositioning && !isInCutscene)
            {
                // Normal gameplay - position sync handled below
            }
            else if (!useIntroFollowPositioning && isInCutscene && !hasPlayerChar)
            {
                return;
            }
            
            section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            TickLocalAnimationPublication();
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.AnimPublish", section);
            section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();

            // Send our complete position, movement and action state to remote player
            // During intro phase or cutscene, use 30Hz cap (not per-frame) to catch teleports without flooding
            bool shouldSendNow;
            if (useIntroFollowPositioning || isInCutscene)
            {
                shouldSendNow = Time.time - lastCutsceneSyncTime >= cutsceneSyncInterval;
            }
            else
            {
                shouldSendNow = Time.time - lastPositionSyncTime >= positionSyncInterval;
            }
            
            if (localPlayer != null && shouldSendNow)
            {
                Vector3 currentPos = localPlayer.transform.position;
                
                // Get movement state from local player
                Vector2 currentDir = Vector2.down;
                bool isMoving = false;
                Vector3 positionDelta = currentPos - lastMovementVelocitySamplePosition;
                bool scriptedPositionMoving = (useIntroFollowPositioning || isInCutscene) &&
                                              hasMovementVelocitySample &&
                                              positionDelta.sqrMagnitude > 0.0004f &&
                                              positionDelta.sqrMagnitude < 128f * 128f;
                
                if (localPlayer.wgo?.components?.character != null)
                {
                    var character = localPlayer.wgo.components.character;
                    currentDir = character.direction;
                    // Trust the local character's actual walking animation for walk/idle sync.
                    // movement_dir can briefly retain/decay independent of the animation state.
                    isMoving = character.anim_state == CharAnimState.Walking &&
                               character.movement_dir.sqrMagnitude > 0.0001f;
                }

                if (scriptedPositionMoving)
                {
                    isMoving = true;
                    Vector2 scriptedDirection = new Vector2(positionDelta.x, positionDelta.y);
                    if (scriptedDirection.sqrMagnitude > 0.0001f)
                    {
                        currentDir = scriptedDirection.normalized;
                    }
                }
                
                // Determine whether to send this tick:
                // - While moving: ALWAYS send at tick rate (no threshold) for smooth curves
                // - While stopped: only send on state/direction changes or position drift
                // - During the intro phase: send on any tiny position change so the dark-zone follow stays tight
                bool introPositionChanged = useIntroFollowPositioning && Vector3.Distance(currentPos, lastSentPosition) > 0.01f;
                bool stoppedStateChanged = !isMoving && (isMoving != lastSentIsMoving || 
                                   Vector2.Distance(currentDir, lastSentDirection) > 0.1f ||
                                   Vector3.Distance(currentPos, lastSentPosition) > 0.1f);
                bool shouldSend = !hasSentPositionSample || isMoving || stoppedStateChanged || introPositionChanged ||
                                  PoseChangedSinceLastSample();
                bool published = !shouldSend;
                
                if (shouldSend)
                {
                    Vector2 velocity = isMoving ? CalculateSentPositionVelocity(currentPos) : Vector2.zero;
                    published = TryPublishLocalMovement(currentPos, currentDir, isMoving, velocity);
                }
                
                // Update throttle timer
                if (published && (useIntroFollowPositioning || isInCutscene))
                {
                    lastCutsceneSyncTime = Time.time;
                }
                else if (published)
                {
                    lastPositionSyncTime = Time.time;
                }
                if (published && shouldSend) lastKeepAliveTime = Time.realtimeSinceStartup;
            }
            if (!useIntroFollowPositioning && !isInCutscene && localPlayer != null &&
                     Time.realtimeSinceStartup - lastKeepAliveTime >= KEEPALIVE_INTERVAL)
            {
                // Keepalive: send current position even when idle to prevent heartbeat timeout
                Vector3 currentPos = localPlayer.transform.position;
                Vector2 currentDir = Vector2.down;
                bool isMoving = false;
                
                if (localPlayer.wgo?.components?.character != null)
                {
                    var character = localPlayer.wgo.components.character;
                    currentDir = character.direction;
                    isMoving = character.anim_state == CharAnimState.Walking &&
                               character.movement_dir.sqrMagnitude > 0.0001f;
                }
                
                Vector2 velocity = isMoving ? CalculateSentPositionVelocity(currentPos) : Vector2.zero;
                
                if (TryPublishLocalMovement(currentPos, currentDir, isMoving, velocity))
                    lastKeepAliveTime = Time.realtimeSinceStartup;
            }
            
            // Immediate stop packet: when transitioning from moving -> stopped,
            // send right away (bypass tick throttle) so remote player stops promptly
            if (localPlayer != null && !useIntroFollowPositioning && !isInCutscene && lastSentIsMoving)
            {
                bool currentlyMoving = false;
                if (localPlayer.wgo?.components?.character != null)
                {
                    var character = localPlayer.wgo.components.character;
                    currentlyMoving = character.anim_state == CharAnimState.Walking &&
                                      character.movement_dir.sqrMagnitude > 0.0001f;
                }
                if (!currentlyMoving)
                {
                    Vector3 currentPos2 = localPlayer.transform.position;
                    Vector2 currentDir2 = localPlayer.wgo?.components?.character?.direction ?? Vector2.down;
                    if (TryPublishLocalMovement(currentPos2, currentDir2, false, Vector2.zero))
                    {
                        lastPositionSyncTime = Time.time;
                        lastKeepAliveTime = Time.realtimeSinceStartup;
                    }
                }
            }
            GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.Movement", section);
            
            // Update remote player position and animation
            if (remotePlayer != null)
            {
                section = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                // Update remote player animation state
                UpdateRemotePlayerAnimation();
                
                // Update remote player's map indicator position
                Vector3 mapPosition = hasReceivedRemotePlayerPosition
                    ? targetRemotePosition
                    : remotePlayer.transform.position;
                Patches.MapGUIPatches.UpdateRemotePlayerIndicator(
                    remotePlayerSteamID.m_SteamID.ToString(),
                    remotePlayerDisplayName ?? "Player 2",
                    mapPosition,
                    new Color(0.3f, 0.5f, 1f, 1f) // Blue for remote player
                );
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("OCM.RemoteAnim", section);
            }
        }

        private void UpdateSessionChatOverlayLifecycle()
        {
            if (CanShowSessionChatOverlay())
            {
                EnsureSessionChatOverlayShown();
                return;
            }

            if (sessionChatOverlayShown)
            {
                UI.ChatOverlay.Instance?.Hide();
                sessionChatOverlayShown = false;
                nextSessionChatOverlayAttemptTime = 0f;
            }
        }

        private void EnsureSessionChatOverlayShown()
        {
            if (!CanShowSessionChatOverlay())
                return;

            // Some scene transitions rebuild the UI hierarchy. A stale lifecycle
            // flag must not prevent recreation after Unity destroys the old overlay.
            if (sessionChatOverlayShown && UI.ChatOverlay.Instance != null)
                return;

            sessionChatOverlayShown = false;

            if (Time.realtimeSinceStartup < nextSessionChatOverlayAttemptTime)
                return;

            nextSessionChatOverlayAttemptTime = Time.realtimeSinceStartup + 1f;

            var overlay = UI.ChatOverlay.Instance ?? UI.ChatOverlay.Create();
            if (overlay == null)
                return;

            overlay.Show();
            sessionChatOverlayShown = true;
            CoopMod.Logger.LogInfo("[OnlineCoopManager] Chat overlay shown for multiplayer session");
        }

        private static bool CanShowSessionChatOverlay()
        {
            // MainGame.game_started is restored early by some menu/load patches,
            // before the native loading screen actually leaves. LoadingGUI is the
            // authoritative presentation gate: creating the overlay while it is
            // shown makes chat render on top of save transfer and scene loading.
            return LobbyGUI.IsMultiplayerSessionActive &&
                   MainGame.game_started &&
                   MainGame.me?.player != null &&
                   SteamLobbyManager.Instance?.IsInLobby == true &&
                   !LoadingGUI.is_shown;
        }

        private void ResetPositionSyncState()
        {
            movementReceiverLifetime = new object();
            ResetMovementPublication();
            lastSentPosition = Vector3.zero;
            lastSentPositionSampleTime = 0f;
            hasSentPositionSample = false;
            lastSentIsMoving = false;
            lastSentDirection = Vector2.down;
            lastSentAnimationState = -1;
            lastSentItemType = -1;
            lastReceivedVelocity = Vector2.zero;
            remoteDirection = Vector2.down;
            remoteIsMoving = false;
            remoteAnimState = CharAnimState.Idle;
            remoteAnimItemType = ItemDefinition.ItemType.None;
            remoteAnimIsToolActive = false;
            remoteActionExplicitlyStopped = false;
            lastAppliedRemoteIsMoving = false;
            lastAppliedRemoteDirection = Vector2.down;
            remoteIdleTimer = IDLE_DELAY;
            AnimationSyncPatch.Reset();
        }
        
        // Track for cutscene position logging throttle in LateUpdate
        private float lastLateUpdateIntroLogTime;
        
        // Track last known local player position to detect teleports
        private Vector3 lastLocalPlayerPosition;
        
        /// <summary>
        /// LateUpdate runs after all Update calls - better for visual position updates
        /// This prevents camera jitter by ensuring positions are stable when camera updates
        /// </summary>
        private void LateUpdate()
        {
            if (!IsOnlineCoopEnabled || remotePlayer == null)
                return;
            
            // Drive the cutscene walk-to state machine (independent of remote player position logic)
            TickCutsceneWalk();
            TickObservedCutsceneFollow();
            RestoreLoweredLocalSpeedWhenFree();

            if (UpdateRedEyeIntroFormation())
            {
                // The formation owns positions now. Keep the teleport detector's
                // baseline current, so the formation ending is not mistaken for a
                // local teleport that snaps the remote avatar beside this player.
                if (localPlayer != null)
                    lastLocalPlayerPosition = localPlayer.transform.position;
                return;
            }
            
            // Check teleport lock - if active, check for expiry and don't override the teleported position
            if (teleportLockActive)
            {
                if (Time.time >= teleportLockEndTime)
                {
                    teleportLockActive = false;
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] LateUpdate: Teleport lock released");
                }
                else
                {
                    // Only the INTRO phase (dark zone) cancels the teleport lock so the
                    // dark-zone follow code below can override the remote position.
                    // During regular gameplay AND non-intro cutscenes, respect the lock.
                    bool lockIsInIntro = ShouldUseIntroFollowPositioning();
                    
                    if (lockIsInIntro)
                    {
                        teleportLockActive = false;
                        CoopMod.Logger.LogInfo("[OnlineCoopManager] Teleport lock cancelled - INTRO phase positioning takes priority");
                    }
                    else
                    {
                        // Normal gameplay or non-intro cutscene - keep the teleport lock and maintain position
                        ForceRemotePlayerVisible();
                        return;
                    }
                }
            }
            
            // Check if we're in the intro phase OR in a cutscene (control disabled)
            bool isInIntroPhase = GameLoadSync.Instance?.IsInIntroPhase == true;
            bool useIntroFollowPositioning = ShouldUseIntroFollowPositioning();
            bool hasPlayerChar = MainGame.me?.player_char != null;
            bool controlEnabled = hasPlayerChar && MainGame.me.player_char.control_enabled;
            bool isInCutscene = hasPlayerChar && !controlEnabled;
            
            // During normal gameplay, don't update positions until player has control.
            // Only the INTRO phase (dark zone) forces position updates while control is disabled —
            // generic cutscenes let GhostDriver handle remote position from the network.
            if (!isInIntroPhase && !controlEnabled)
            {
                return;
            }
            
            Vector3 currentPos = remotePlayer.transform.position;
            Vector3 newPos;
            
            // During a true INTRO phase ONLY, position the remote player NEXT TO the local player.
            // The intro "in the dark" scene uses a fixed camera and teleports the local player around;
            // network positions don't work because each player's camera only sees their own area.
            // Existing-save lobby loads also trip the intro flag, but they have sidecar positions;
            // those must keep using normal network positions instead of snapping next to local.
            //
            // For ALL other cutscenes (Gerry dig-up, etc.), the remote player must stay at their real
            // network position. The CutsceneWalkTo system makes the absent player walk over naturally.
            if (useIntroFollowPositioning && localPlayer != null)
            {
                Vector3 localPos = localPlayer.transform.position;
                
                // Detect teleports: if local player moved more than 50 units, it's a teleport
                // Immediately snap the remote player to follow
                float localMoveDelta = Vector3.Distance(localPos, lastLocalPlayerPosition);
                bool wasTeleported = localMoveDelta > 50f;
                
                // Position remote player next to local player with camera-aware offset.
                // The offset must be large enough in SCREEN PIXELS to see two distinct characters.
                // At orthoSize=810 (dark zone), 1.5 world units = ~1 pixel, so we need much more.
                float cutsceneOffset = CalculateCameraAwareOffset();
                Vector3 offset = new Vector3(cutsceneOffset, 0f, 0f);
                newPos = localPos + offset;
                
                if (wasTeleported)
                {
                    CoopMod.Logger.LogInfo($"[OnlineCoopManager] CUTSCENE TELEPORT detected! Local moved {localMoveDelta:F1} units. Snapping remote to {newPos}");
                    
                    // IMMEDIATELY snap position on ALL transforms - bypass any interpolation
                    remotePlayer.transform.position = newPos;
                    if (remotePlayer.wgo != null)
                    {
                        remotePlayer.wgo.transform.position = newPos;
                    }
                    
                    // Recalculate chunk after teleport to ensure proper rendering/fog state
                    try
                    {
                        var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
                        if (chunked != null)
                        {
                            chunked.RecalculateChunk();
                        }
                    }
                    catch { }
                    
                    // Re-disable AILerp in case it got re-enabled
                    DisableAIPathfinding();
                }
                
                lastLocalPlayerPosition = localPos;
                
                // Force visibility during cutscene - the dark scene might hide the player
                ForceRemotePlayerVisible();
                
                // One-time detailed render pipeline dump when entering cutscene
                if (!hasLoggedCutsceneRenderDump && isInCutscene)
                {
                    hasLoggedCutsceneRenderDump = true;
                    LogDetailedRenderState("CUTSCENE_ENTER");
                }
                
                // Periodic render diagnostics during cutscene (every 5s)
                if (Time.time - lastRenderDiagTime >= RENDER_DIAG_INTERVAL)
                {
                    lastRenderDiagTime = Time.time;
                    LogDetailedRenderState("PERIODIC");
                }
                
                // Slim cutscene position+state log every 2s for debugging
                if (Time.time - lastLateUpdateIntroLogTime >= 2f)
                {
                    lastLateUpdateIntroLogTime = Time.time;
                    float orthoSize = Camera.main != null ? Camera.main.orthographicSize : -1f;
                    CoopMod.Logger.LogInfo($"[DARKZONE] pos=({localPos.x:F0},{localPos.y:F0}) remote=({currentPos.x:F0},{currentPos.y:F0}) dist={Vector3.Distance(localPos, currentPos):F1} offset={cutsceneOffset:F1} orthoSize={orthoSize:F0} active={remotePlayer.gameObject.activeInHierarchy} intro={isInIntroPhase} cutscene={isInCutscene}");
                }
                

            }
            else if (useIntroFollowPositioning)
            {
                // INTRO phase fallback: no local player reference - use network position with camera-aware offset
                float fallbackOffset = CalculateCameraAwareOffset();
                newPos = targetRemotePosition + new Vector3(fallbackOffset, 0f, 0f);
                ForceRemotePlayerVisible();
            }
            else
            {
                // During normal gameplay, GhostDriver handles smooth interpolation
                if (ghostDriver != null && ghostDriver.IsEnabled)
                {
                    // Reset cutscene dump flag when leaving cutscene
                    hasLoggedCutsceneRenderDump = false;
                    
                    // GhostDriver is the SOLE authority on position during normal gameplay.
                    // Just sync wgo.transform to match what GhostDriver set in Update(),
                    // then return — do NOT do any additional position writes.
                    if (remotePlayer.wgo != null)
                    {
                        remotePlayer.wgo.transform.position = remotePlayer.transform.position;
                    }
                    
                    // Periodic diagnostic logging
                    if (Time.time - lastDiagnosticLogTime >= DIAGNOSTIC_LOG_INTERVAL)
                    {
                        LogCameraDiagnostics();
                        lastDiagnosticLogTime = Time.time;
                        positionUpdatesThisInterval = 0;
                        maxPositionDeltaThisInterval = 0f;
                    }
                    return;
                }
                else
                {
                    // Fallback: smoothly move to target position (old method, when GhostDriver is off)
                    float step = positionMoveSpeed * Time.deltaTime;
                    newPos = Vector3.MoveTowards(currentPos, targetRemotePosition, step);
                }
            }
            
            float positionDelta = Vector3.Distance(currentPos, newPos);
            
            // Track diagnostics
            if (positionDelta > 0.001f)
            {
                positionUpdatesThisInterval++;
                if (positionDelta > maxPositionDeltaThisInterval)
                    maxPositionDeltaThisInterval = positionDelta;
                
                // Set position on both the PlayerComponent transform AND the wgo transform
                remotePlayer.transform.position = newPos;
                
                if (remotePlayer.wgo != null)
                {
                    remotePlayer.wgo.transform.position = newPos;
                }
                
                // During cutscenes the transform write above is the authoritative snap.
                // Do not also call Rigidbody.MovePosition: the game can switch the remote
                // body to Static while control is disabled, which makes Unity emit costly
                // "Cannot use MovePosition on a static body" warnings during cutscene motion.
            }
            
            // Periodic diagnostic logging
            if (Time.time - lastDiagnosticLogTime >= DIAGNOSTIC_LOG_INTERVAL)
            {
                LogCameraDiagnostics();
                lastDiagnosticLogTime = Time.time;
                positionUpdatesThisInterval = 0;
                maxPositionDeltaThisInterval = 0f;
            }
        }
        
        // Track last visual state log time to avoid spam
        // Track last sorting layer sync time during cutscenes
        private float lastSortingLayerSyncTime;
        private const float SORTING_LAYER_SYNC_INTERVAL = 1f;
        
        // Track whether we've done the one-time detailed render dump for cutscene
        private bool hasLoggedCutsceneRenderDump;
        
        // Track last render diagnostic time (separate from visual state)
        private float lastRenderDiagTime;
        private const float RENDER_DIAG_INTERVAL = 5f;
        
        
        /// <summary>
        /// Calculate a camera-aware offset that ensures ~40 screen pixels of visible separation
        /// between the local and remote player, regardless of camera zoom level.
        /// At orthoSize=810 (dark zone), this gives ~60 world units instead of the old 1.5.
        /// </summary>
        private float CalculateCameraAwareOffset()
        {
            const float DESIRED_PIXEL_SEPARATION = 40f;
            
            var cam = Camera.main;
            if (cam == null)
                return 50f; // Safe fallback
            
            float viewportWidth = cam.orthographicSize * 2f * cam.aspect;
            float screenWidth = Screen.width > 0 ? Screen.width : 1920f;
            float worldUnitsPerPixel = viewportWidth / screenWidth;
            float offset = DESIRED_PIXEL_SEPARATION * worldUnitsPerPixel;
            
            // Clamp to reasonable range: at least 3 units, at most 120 units
            return Mathf.Clamp(offset, 3f, 120f);
        }

        /// <summary>
        /// Force the remote player to be visible during intro/cutscenes
        /// The game's "in the dark" scene and other cutscenes may hide or disable player objects
        /// </summary>
        private void ForceRemotePlayerVisible()
        {
            if (remotePlayer == null) return;
            
            try
            {
                // Ensure GameObject is active
                if (!remotePlayer.gameObject.activeInHierarchy)
                {
                    remotePlayer.gameObject.SetActive(true);
                    CoopMod.Logger.LogInfo("[OnlineCoopManager] Re-activated remote player GameObject");
                }
                
                // Ensure ChunkedGameObject is visible
                var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
                if (chunked != null)
                {
                    if (!chunked.always_active)
                    {
                        chunked.always_active = true;
                    }
                    if (!chunked.obj_visible)
                    {
                        chunked.obj_visible = true;
                        chunked.UpdateVisibility();
                    }
                }
                
                // Force enable all SpriteRenderers - the dark scene might disable them
                var spriteRenderers = remotePlayer.GetComponentsInChildren<SpriteRenderer>(true);
                int enabledCount = 0;
                int disabledCount = 0;
                int transparentCount = 0;
                
                foreach (var sr in spriteRenderers)
                {
                    if (sr.enabled)
                        enabledCount++;
                    else
                    {
                        disabledCount++;
                        sr.enabled = true;
                    }
                    
                    // Ensure they're not completely transparent
                    if (sr.color.a < 0.1f)
                    {
                        transparentCount++;
                        var c = sr.color;
                        c.a = 1f;
                        sr.color = c;
                    }
                }
                

                
                // Force enable all Renderers in general
                var renderers = remotePlayer.GetComponentsInChildren<Renderer>(true);
                foreach (var r in renderers)
                {
                    if (!r.enabled)
                    {
                        r.enabled = true;
                    }
                }
                
                // Periodically sync sorting layers from local player during cutscenes
                // The dark zone or other cutscenes may change sorting layers dynamically
                if (Time.time - lastSortingLayerSyncTime >= SORTING_LAYER_SYNC_INTERVAL)
                {
                    lastSortingLayerSyncTime = Time.time;
                    CopySortingLayerFromLocalPlayer();
                }
                
                // CRITICAL: Ensure remote player is on the same Unity Layer as local player
                // The camera's culling mask only renders specific layers - if the remote player
                // is on a different layer, the camera won't render it at all!
                if (localPlayer != null && remotePlayer.gameObject.layer != localPlayer.gameObject.layer)
                {
                    int targetLayer = localPlayer.gameObject.layer;
                    CoopMod.Logger.LogInfo($"[ForceVisible] Remote player layer {remotePlayer.gameObject.layer} differs from local {targetLayer}, fixing!");
                    SetLayerRecursive(remotePlayer.gameObject, targetLayer);
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] ForceRemotePlayerVisible error: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Log comprehensive render pipeline state for debugging invisible remote player.
        /// Checks: sprite null, camera culling, Unity layer, Animator, SortingGroup, material, Renderer.isVisible
        /// </summary>
        private void LogDetailedRenderState(string context)
        {
            if (remotePlayer == null || localPlayer == null) return;
            
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[RENDER_DIAG] === {context} ===");
                
                // Camera-aware offset diagnostic
                float calcOffset = CalculateCameraAwareOffset();
                sb.AppendLine($"[RENDER_DIAG] CameraAwareOffset={calcOffset:F1} worldUnits (target: ~40 screen pixels)");
                
                // 1. Unity Layer check (camera culling mask)
                int localLayer = localPlayer.gameObject.layer;
                int remoteLayer = remotePlayer.gameObject.layer;
                sb.AppendLine($"[RENDER_DIAG] Unity Layer: local={localLayer} ({LayerMask.LayerToName(localLayer)}), remote={remoteLayer} ({LayerMask.LayerToName(remoteLayer)})");
                
                var cam = Camera.main;
                if (cam != null)
                {
                    int cullingMask = cam.cullingMask;
                    bool localInMask = (cullingMask & (1 << localLayer)) != 0;
                    bool remoteInMask = (cullingMask & (1 << remoteLayer)) != 0;
                    sb.AppendLine($"[RENDER_DIAG] Camera cullingMask={cullingMask}, localInMask={localInMask}, remoteInMask={remoteInMask}");
                    sb.AppendLine($"[RENDER_DIAG] Camera pos={cam.transform.position}, orthoSize={cam.orthographicSize}");
                    
                    // FIX: If remote is not in camera mask, copy local layer
                    if (!remoteInMask && localInMask && remoteLayer != localLayer)
                    {
                        sb.AppendLine($"[RENDER_DIAG] FIXING: Remote layer {remoteLayer} not in camera mask! Changing to {localLayer}");
                        SetLayerRecursive(remotePlayer.gameObject, localLayer);
                    }
                }
                
                // 2. SortingGroup check
                var localSG = localPlayer.GetComponent<UnityEngine.Rendering.SortingGroup>();
                var remoteSG = remotePlayer.GetComponent<UnityEngine.Rendering.SortingGroup>();
                sb.AppendLine($"[RENDER_DIAG] SortingGroup: local={localSG != null}, remote={remoteSG != null}");
                if (localSG != null)
                    sb.AppendLine($"[RENDER_DIAG] Local SortingGroup: layer={localSG.sortingLayerName}, order={localSG.sortingOrder}");
                if (remoteSG != null)
                    sb.AppendLine($"[RENDER_DIAG] Remote SortingGroup: layer={remoteSG.sortingLayerName}, order={remoteSG.sortingOrder}");
                
                // 3. Character component check (drives animations/sprites)
                var localChar2 = localPlayer.wgo?.components?.character;
                var remoteChar2 = remotePlayer.wgo?.components?.character;
                sb.AppendLine($"[RENDER_DIAG] Character: local={localChar2 != null}, remote={remoteChar2 != null}");
                if (localChar2 != null)
                    sb.AppendLine($"[RENDER_DIAG] Local Character: enabled={localChar2.enabled}, direction={localChar2.direction}, anim_direction={localChar2.anim_direction}");
                if (remoteChar2 != null)
                    sb.AppendLine($"[RENDER_DIAG] Remote Character: enabled={remoteChar2.enabled}, direction={remoteChar2.direction}, anim_direction={remoteChar2.anim_direction}");
                
                // Check wgo.wop (the visual parts gameObject)
                var localWop = localPlayer.wgo?.wop;
                var remoteWop = remotePlayer.wgo?.wop;
                sb.AppendLine($"[RENDER_DIAG] WOP (visual parts): local={localWop != null} (active={localWop?.gameObject?.activeInHierarchy}), remote={remoteWop != null} (active={remoteWop?.gameObject?.activeInHierarchy})");
                
                // 4. Per-sprite diagnostics (check sprite != null, isVisible)
                var localSRs = localPlayer.GetComponentsInChildren<SpriteRenderer>(true);
                var remoteSRs = remotePlayer.GetComponentsInChildren<SpriteRenderer>(true);
                
                int localNullSprites = 0, remoteNullSprites = 0;
                int localInvisible = 0, remoteInvisible = 0;
                
                sb.AppendLine($"[RENDER_DIAG] --- LOCAL PLAYER SPRITES ({localSRs.Length}) ---");
                foreach (var sr in localSRs)
                {
                    if (sr.sprite == null) localNullSprites++;
                    if (!sr.isVisible) localInvisible++;
                    // Log body sprites only (head, top, bottom, top_2)
                    string n = sr.gameObject.name.ToLower();
                    if (n == "head" || n == "top" || n == "bottom" || n == "top_2")
                    {
                        sb.AppendLine($"[RENDER_DIAG]   [{n}] sprite={(sr.sprite != null ? sr.sprite.name : "NULL")}, enabled={sr.enabled}, visible={sr.isVisible}, alpha={sr.color.a:F2}, layer={sr.sortingLayerName}/{sr.sortingOrder}, mat={sr.material?.shader?.name}");
                    }
                }
                
                sb.AppendLine($"[RENDER_DIAG] --- REMOTE PLAYER SPRITES ({remoteSRs.Length}) ---");
                foreach (var sr in remoteSRs)
                {
                    if (sr.sprite == null) remoteNullSprites++;
                    if (!sr.isVisible) remoteInvisible++;
                    string n = sr.gameObject.name.ToLower();
                    if (n == "head" || n == "top" || n == "bottom" || n == "top_2")
                    {
                        sb.AppendLine($"[RENDER_DIAG]   [{n}] sprite={(sr.sprite != null ? sr.sprite.name : "NULL")}, enabled={sr.enabled}, visible={sr.isVisible}, alpha={sr.color.a:F2}, layer={sr.sortingLayerName}/{sr.sortingOrder}, mat={sr.material?.shader?.name}");
                    }
                }
                
                sb.AppendLine($"[RENDER_DIAG] Summary: Local nullSprites={localNullSprites}/{localSRs.Length}, invisible={localInvisible}. Remote nullSprites={remoteNullSprites}/{remoteSRs.Length}, invisible={remoteInvisible}");
                
                // 5. Check for any overlaid UI/Canvas that might block
                var canvases = GameObject.FindObjectsOfType<Canvas>();
                int screenOverlayCount = 0;
                foreach (var c in canvases)
                {
                    if (c.renderMode == RenderMode.ScreenSpaceOverlay && c.gameObject.activeInHierarchy)
                        screenOverlayCount++;
                }
                sb.AppendLine($"[RENDER_DIAG] Active ScreenSpaceOverlay canvases: {screenOverlayCount}");
                
                // 6. Check if the remote player's Renderer.isVisible reports false for ALL sprites
                // If so, the camera frustum doesn't include the remote player
                bool anyRemoteVisible = false;
                foreach (var sr in remoteSRs)
                {
                    if (sr.isVisible) { anyRemoteVisible = true; break; }
                }
                sb.AppendLine($"[RENDER_DIAG] Any remote sprite in camera frustum: {anyRemoteVisible}");
                
                // 6b. Screen-space positions - exactly where on screen each player appears
                if (cam != null)
                {
                    Vector3 localScreen = cam.WorldToScreenPoint(localPlayer.transform.position);
                    Vector3 remoteScreen = cam.WorldToScreenPoint(remotePlayer.transform.position);
                    float screenDist = Vector2.Distance(new Vector2(localScreen.x, localScreen.y), new Vector2(remoteScreen.x, remoteScreen.y));
                    sb.AppendLine($"[RENDER_DIAG] ScreenPos: local=({localScreen.x:F0},{localScreen.y:F0}), remote=({remoteScreen.x:F0},{remoteScreen.y:F0}), pixelDist={screenDist:F0}");
                }
                
                // 6c. Nearby Light components that could affect visibility
                try
                {
                    var lights = GameObject.FindObjectsOfType<Light>();
                    int lightCount = 0;
                    foreach (var light in lights)
                    {
                        if (!light.gameObject.activeInHierarchy || !light.enabled) continue;
                        float distToLocal = Vector2.Distance(light.transform.position, localPlayer.transform.position);
                        float distToRemote = Vector2.Distance(light.transform.position, remotePlayer.transform.position);
                        if (distToLocal < 500f || distToRemote < 500f)
                        {
                            sb.AppendLine($"[RENDER_DIAG] Light '{light.gameObject.name}': type={light.type}, intensity={light.intensity:F2}, range={light.range:F0}, distToLocal={distToLocal:F0}, distToRemote={distToRemote:F0}");
                            lightCount++;
                        }
                    }
                    if (lightCount == 0)
                        sb.AppendLine("[RENDER_DIAG] No active Light within 500 units of players");
                }
                catch (System.Exception lightEx)
                {
                    sb.AppendLine($"[RENDER_DIAG] Light check error: {lightEx.Message}");
                }
                
                // 7. Check BaseCharacterComponent state
                var localChar = localPlayer.wgo?.components?.character;
                var remoteChar = remotePlayer.wgo?.components?.character;
                if (localChar != null && remoteChar != null)
                {
                    sb.AppendLine($"[RENDER_DIAG] Character: local direction={localChar.direction}, remote direction={remoteChar.direction}");
                    sb.AppendLine($"[RENDER_DIAG] Character: local anim_direction={localChar.anim_direction}, remote anim_direction={remoteChar.anim_direction}");
                }
                
                // Log everything
                CoopMod.Logger.LogInfo(sb.ToString());
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[RENDER_DIAG] Error: {ex.Message}\n{ex.StackTrace}");
            }
        }
        
        /// <summary>
        /// Set Unity layer recursively on a game object and all its children
        /// </summary>
        private void SetLayerRecursive(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform child in go.transform)
            {
                SetLayerRecursive(child.gameObject, layer);
            }
        }
        
        /// <summary>
        /// Log diagnostic information to help debug camera stuttering
        /// </summary>
        private void LogCameraDiagnostics()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"[CameraDiag] IsHost={IsHost}, FPS={1f/Time.deltaTime:F1}");
                sb.AppendLine($"[CameraDiag] PosUpdates/2s={positionUpdatesThisInterval}, MaxDelta={maxPositionDeltaThisInterval:F3}");
                
                // Check camera targets
                bool remotePlayerInCameraTargets = false;
                if (CameraTools.pro_cam != null)
                {
                    var targets = CameraTools.pro_cam.CameraTargets;
                    sb.AppendLine($"[CameraDiag] CameraTargets.Count={targets?.Count ?? 0}");
                    if (targets != null)
                    {
                        for (int i = 0; i < targets.Count; i++)
                        {
                            var t = targets[i];
                            string name = t.TargetTransform?.name ?? "NULL";
                            sb.AppendLine($"[CameraDiag]   Target[{i}]: {name}, InfluenceH={t.TargetInfluenceH:F2}, InfluenceV={t.TargetInfluenceV:F2}");
                            
                            // Check if remote player somehow got into camera targets
                            if (remotePlayer != null && t.TargetTransform == remotePlayer.transform)
                            {
                                remotePlayerInCameraTargets = true;
                                sb.AppendLine($"[CameraDiag]   !!! REMOTE PLAYER IN CAMERA TARGETS - REMOVING !!!");
                            }
                        }
                    }
                }
                
                // If remote player is in camera targets, remove it
                if (remotePlayerInCameraTargets)
                {
                    CameraTools.RemoveFromCameraTargets(remotePlayer.transform, 0f);
                    sb.AppendLine($"[CameraDiag] Removed remote player from camera targets");
                }
                
                // Check remote player state
                if (remotePlayer != null)
                {
                    var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
                    sb.AppendLine($"[CameraDiag] RemotePlayer always_active={chunked?.always_active}, obj_visible={chunked?.obj_visible}");
                    sb.AppendLine($"[CameraDiag] RemotePlayer pos={remotePlayer.transform.position}, targetPos={targetRemotePosition}");
                    sb.AppendLine($"[CameraDiag] Distance to target={Vector3.Distance(remotePlayer.transform.position, targetRemotePosition):F2}");
                }
                
                // Check local player
                if (localPlayer != null)
                {
                    sb.AppendLine($"[CameraDiag] LocalPlayer pos={localPlayer.transform.position}");
                }
                
                CoopMod.Logger.LogDebug(sb.ToString());
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CameraDiag] Error: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Update the remote player's animation based on received movement state.
        /// Walk/idle sync runs every frame; tool animations are driven by the ordered pose stream.
        /// </summary>
        private void UpdateRemotePlayerAnimation()
        {
            // Unity's == also catches a destroyed object (the peer just left); the
            // C# ?. operator does not.
            if (remotePlayer == null || remotePlayer.wgo == null)
                return;
            TryReplayOrderedPlayerPose(remotePlayer);
            if (remotePlayer == null || remotePlayer.wgo == null ||
                remotePlayer.wgo.components?.character == null)
                return;
            // LateUpdate owns this pose. A network LookAt here would reach the
            // animator before LateUpdate corrects it, causing a one-frame turn.
            if (IsRedEyeFormationPresentationPlayer(remotePlayer))
                return;
            if (FishingPresentationSync.Instance?.IsRemoteFishing(remotePlayerSteamID) == true)
                return;
            
            var character = remotePlayer.wgo.components.character;
            
            // Update direction for facing (only when direction changes significantly)
            bool directionChanged = Vector2.Distance(remoteDirection, lastAppliedRemoteDirection) > 0.1f;
            if (directionChanged && remoteDirection.magnitude > 0.01f)
            {
                character.direction = remoteDirection;
                // LookAt updates the animator's direction_angle parameter through ProcessDirection
                character.LookAt(remoteDirection);
                lastAppliedRemoteDirection = remoteDirection;
            }
            
            // If the remote player is currently in a tool/attack animation, don't override with walk/idle.
            // The tool animation state is managed by the ordered pose stream and will be
            // cleared when the remote player sends Idle or starts moving again.
            if (remoteAnimIsToolActive)
                return;
            
            // Determine the smoothed movement state with idle delay
            bool shouldBeMoving;
            if (remoteIsMoving)
            {
                // Immediately show walking when moving
                shouldBeMoving = true;
            }
            else
            {
                // Delay before transitioning to idle (prevents flicker)
                remoteIdleTimer += Time.deltaTime;
                shouldBeMoving = remoteIdleTimer < IDLE_DELAY;
            }
            
            // Set animation state when the smoothed state changes OR when a parity/action
            // snapshot has stomped the animator back to Idle while position packets are still moving.
            if (shouldBeMoving && (!lastAppliedRemoteIsMoving || character.anim_state != CharAnimState.Walking))
            {
                character.OnStartWalking();
                lastAppliedRemoteIsMoving = true;
            }
            else if (!shouldBeMoving && (lastAppliedRemoteIsMoving || character.anim_state == CharAnimState.Walking))
            {
                character.OnStopped();
                lastAppliedRemoteIsMoving = false;
            }
        }
        
        /// <summary>
        /// Check if we should auto-enable online coop when game starts
        /// </summary>
        private void CheckAutoEnable()
        {
            // Only auto-enable if:
            // 1. We're in a multiplayer session
            // 2. Game has started
            // 3. Local player exists
            // 4. We're in a Steam lobby with other players
            
            if (!LobbyGUI.IsMultiplayerSessionActive)
                return;

            if (!MainGame.game_started || MainGame.me?.player == null)
                return;
            
            var lobbyManager = SteamLobbyManager.Instance;
            if (lobbyManager == null || !lobbyManager.IsInLobby)
                return;
            
            int memberCount = lobbyManager.GetLobbyMemberCount();
            if (memberCount <= 1)
                return;
            
            // We have other players in lobby, determine if we're host or client
            bool isHost = lobbyManager.IsHost;
            
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Auto-enabling online coop. IsHost: {isHost}, MemberCount: {memberCount}");
            
            if (isHost)
            {
                // Get the first client's Steam ID
                CSteamID myID = SteamUser.GetSteamID();
                for (int i = 0; i < memberCount; i++)
                {
                    CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyManager.CurrentLobbyID, i);
                    if (memberID != myID &&
                        SteamP2PManager.Instance?.CanPeerParticipateInActiveWorld(memberID) == true)
                    {
                        if (EnableAsHost(memberID))
                            break;
                    }
                }
            }
            else
            {
                // Get the host's Steam ID
                CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyManager.CurrentLobbyID);
                if (SteamP2PManager.Instance?.CanPeerParticipateInActiveWorld(hostID) == true)
                    EnableAsClient(hostID);
            }
        }
        
        private void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -=
                OnSceneLoadedForPeerRecords;
            if (_instance == this)
            {
                _instance = null;
            }
        }

        /// <summary>
        /// The shared sweep for records that refer to the old world root. Only
        /// a Single-mode load replaces every loaded scene, and the world root
        /// with them. The game loads its world scene once, additively, and
        /// streams story areas in and out as additive subscenes, which keep
        /// the world root, so those loads release nothing here. A save load
        /// raises no scene event; each store's own world-identity check covers
        /// it, and peer- and session-scoped stores keep their own boundaries.
        /// </summary>
        private static void OnSceneLoadedForPeerRecords(
            UnityEngine.SceneManagement.Scene scene,
            UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            if (mode != UnityEngine.SceneManagement.LoadSceneMode.Single)
                return;
            try
            {
                PeerSessionReleaseHub.Shared.ReleaseAll(
                    PeerRecordReleaseReason.SceneTransition);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[MultiPeer] Scene-bound peer record release failed: " + ex);
            }
        }
        
        /// <summary>
        /// Ensure the camera only follows the local player, not the remote player.
        /// This prevents camera stuttering when both players move.
        /// </summary>
        private void EnsureCameraFollowsLocalPlayer()
        {
            try
            {
                if (CameraTools.pro_cam == null)
                    return;

                bool remoteWasTarget = false;
                bool localIsTarget = false;
                var targets = CameraTools.pro_cam.CameraTargets;
                if (targets != null)
                {
                    for (int i = 0; i < targets.Count; i++)
                    {
                        Transform targetTransform = targets[i].TargetTransform;
                        if (remotePlayer != null && targetTransform == remotePlayer.transform)
                        {
                            remoteWasTarget = true;
                        }
                        if (localPlayer != null && targetTransform == localPlayer.transform)
                        {
                            localIsTarget = true;
                        }
                    }
                }

                if (remoteWasTarget)
                {
                    CameraTools.RemoveFromCameraTargets(remotePlayer.transform, 0f);
                }
                
                if (localPlayer != null && !localIsTarget)
                {
                    CameraTools.AddToCameraTargets(localPlayer.transform, true, 0.7f);
                }

                CoopMod.Logger.LogInfo("[OnlineCoopManager] Camera target verified for local player only");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[OnlineCoopManager] Error setting camera target: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Teleport remote player to be near local player (for scene changes)
        /// </summary>
        public void TeleportRemotePlayerToLocal(Vector3? offset = null)
        {
            if (localPlayer == null || remotePlayer == null)
                return;
            
            Vector3 actualOffset = offset ?? new Vector3(200f, 0f, 0f);
            Vector3 newPos = localPlayer.transform.position + actualOffset;
            remotePlayer.transform.position = newPos;
            targetRemotePosition = newPos;
            
            // Recalculate chunk
            var chunked = remotePlayer.GetComponent<ChunkedGameObject>();
            chunked?.RecalculateChunk();
            
            CoopMod.Logger.LogInfo($"[OnlineCoopManager] Remote player teleported to {newPos}");
        }
        
        /// <summary>
        /// Get distance between local and remote player
        /// </summary>
        public float GetPlayerDistance()
        {
            if (localPlayer == null || remotePlayer == null)
                return 0f;
            
            return Vector3.Distance(localPlayer.transform.position, remotePlayer.transform.position);
        }
        
        public PlayerComponent LocalPlayer => localPlayer;
        public PlayerComponent RemotePlayer => remotePlayer;

        #region Cutscene Walk-To (the absent player walks over to the cutscene)

        // When a remote player triggers a syncable cutscene (e.g. digging up Gerry), they also send
        // CutsceneWalkTo. We resolve our LOCAL player's MovementComponent and call GoTo so they
        // visibly walk over to the digger and stand beside them, facing the same direction.
        // 
        // For now this is unconditional: when the request arrives, we go. We'll add "don't disrupt me"
        // conditions (e.g. skip if the local player is in combat / in a menu / very far away) later.

        // After arrival, keep re-applying LookAt each frame until this timestamp. The mutable
        // timer and route state live on the exact presentation token in
        // ObservedMovementPresentation.cs.
        // The dialogue cutscene that fires immediately after the walk can run a DialogueActor
        // that keeps re-aiming the listener toward the speaker for several seconds. We need
        // to out-stamp it; 4 s covers the opening of most Gerry-style dig-up conversations.

        private void DisableSecondaryRemotePeers()
        {
            staleSecondaryPeerIds.Clear();
            PeerSessionKey selected = remotePeerRecords?.SelectedKey ??
                default(PeerSessionKey);
            IReadOnlyList<PeerSessionRecordEntry<SecondaryRemotePeer>> snapshot =
                remotePeerRecords?.SnapshotOrdered() ??
                new PeerSessionRecordEntry<SecondaryRemotePeer>[0];
            for (int i = 0; i < snapshot.Count; i++)
            {
                PeerSessionKey key = snapshot[i].Key;
                if (key != selected)
                    remotePeerRecords.Release(
                        key,
                        snapshot[i].Record,
                        PeerRecordReleaseReason.LobbyExit);
            }
        }

        private void TickSecondaryRemotePeers()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextSecondaryRosterRefreshAt)
            {
                nextSecondaryRosterRefreshAt = now + SecondaryRosterRefreshSeconds;
                RefreshSecondaryRemoteRoster();
            }

            foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
            {
                UpdateSecondaryRemoteAnimation(peer);
                UpdateSecondaryRemoteMapIndicator(peer);
            }
        }

        private void SpawnSecondaryRemotePeer(
            SecondaryRemotePeer peer,
            int ordinal)
        {
            if (peer == null)
                return;

            remotePeerRecords.RunOwnedCallback(
                peer.Key,
                peer,
                PeerRecordReleaseReason.Cancelled,
                captured =>
                {
                    SpawnSecondaryRemotePeerOwned(captured, ordinal);
                    return captured.SpawnComplete;
                });
        }

        private void SpawnSecondaryRemotePeerOwned(
            SecondaryRemotePeer peer,
            int ordinal)
        {
            if (!IsRemotePeerRecordCurrent(peer) || peer.Player != null)
                return;

            peer.SpawnComplete = false;
            CSteamID steamID = peer.SteamID;
            try
            {
                if (!remotePeerRecords.RunOwnedProducer(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled,
                        SpawnSessionActor,
                        orphan =>
                        {
                            if (orphan != null)
                                Destroy(orphan.gameObject);
                        },
                        out PlayerComponent player))
                {
                    return;
                }
                peer.Player = player;
                if (player == null)
                {
                    remotePeerRecords.Release(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled);
                    return;
                }

                player.gameObject.name = $"RemotePlayer_{steamID.m_SteamID}";
                if (player.wgo != null)
                {
                    player.wgo.unique_id = BuildRemotePlayerUniqueId(steamID);
                    player.wgo.data.SetParam("speed", LazyConsts.PLAYER_SPEED);
                    player.wgo.data.SetInventorySize(20);
                    if (MainGame.me?.player?.data != null)
                    {
                        player.wgo.data.hp = MainGame.me.player.data.hp;
                        player.wgo.data.SetParam(
                            "energy",
                            MainGame.me.player.data.GetParam("energy", 100f));
                        player.wgo.data.SetParam(
                            "sanity",
                            MainGame.me.player.data.GetParam("sanity", 100f));
                    }
                }

                BaseCharacterComponent character = player.wgo?.components?.character;
                if (character != null)
                {
                    character.can_be_locally_controlled = false;
                    character.control_enabled = false;
                }

                Vector3 spawnPosition = MainGame.me.player.transform.position +
                    new Vector3(FallbackRemoteSpawnOffset * ordinal, 0f, 0f);
                bool fromSave = MultiplayerSavePositions.TryGetSavedPositionForSteam(
                    steamID,
                    out Vector3 savedPosition);
                if (fromSave)
                    player.transform.localPosition = savedPosition;
                else
                    player.transform.position = spawnPosition;

                DisableRemoteSimulation(player);
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;
                CameraTools.RemoveFromCameraTargets(player.transform, 0f);
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;

                ChunkedGameObject chunked = player.GetComponent<ChunkedGameObject>();
                if (chunked != null)
                    chunked.always_active = true;

                if (!remotePeerRecords.RunOwnedProducer(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled,
                        () => player.gameObject.AddComponent<GhostDriver>(),
                        orphan =>
                        {
                            if (orphan == null)
                                return;
                            try { orphan.Disable(); }
                            finally { Destroy(orphan); }
                        },
                        out GhostDriver ghost))
                {
                    return;
                }
                peer.Ghost = ghost;
                if (ghost == null)
                {
                    remotePeerRecords.Release(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled);
                    return;
                }
                ghost.Enable();
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;

                if (!remotePeerRecords.RunOwnedProducer(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled,
                        () => player.gameObject.AddComponent<PlayerCosmeticsDriver>(),
                        orphan => { if (orphan != null) Destroy(orphan); },
                        out PlayerCosmeticsDriver cosmeticsDriver))
                {
                    return;
                }
                peer.CosmeticsDriver = cosmeticsDriver;
                if (cosmeticsDriver == null)
                {
                    remotePeerRecords.Release(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled);
                    return;
                }
                peer.CosmeticsDriver.Initialize();
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;
                peer.CosmeticsDriver.SetCosmetics(
                    PlayerCosmetics.FromSteamID(steamID.m_SteamID));
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;
                CosmeticsSync.Instance?.SetRemotePlayerDriver(
                    steamID,
                    peer.CosmeticsDriver);
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;
                CosmeticsSync.Instance?.RequestCosmeticsFrom(steamID);

                string name = NameTagManager.GetSteamDisplayName(steamID);
                if (!remotePeerRecords.RunOwnedProducer(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled,
                        () => NameTagManager.CreateNameTag(
                            player.gameObject,
                            name,
                            steamID),
                        DestroyRemotePeerNameTagObject,
                        out GameObject nameTag))
                {
                    return;
                }
                peer.NameTag = nameTag;
                peer.DisplayName = name;
                ChatGUI.Instance?.AddRemotePlayer(name, steamID);
                if (!IsRemotePeerRecordCurrentOrRelease(peer))
                    return;

                peer.TargetPosition = player.transform.position;
                peer.HasPosition = fromSave;
                if (!IsRemotePeerRecordCurrent(peer))
                {
                    if (remotePeerRecords.IsHeld(peer.Key, peer))
                        remotePeerRecords.Release(
                            peer.Key,
                            peer,
                            PeerRecordReleaseReason.AdmissionChanged);
                    return;
                }

                CoopMod.Logger.LogInfo(
                    $"[MultiPeer] Spawned remote avatar {name} " +
                    $"({steamID.m_SteamID}); remote_count={remotePeerRecords.Count + 1}");
                peer.SpawnComplete = true;
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError(
                    $"[MultiPeer] Failed to spawn peer {steamID.m_SteamID}: {ex}");
                if (remotePeerRecords.IsHeld(peer.Key, peer))
                    remotePeerRecords.Release(
                        peer.Key,
                        peer,
                        PeerRecordReleaseReason.Cancelled);
            }
        }

        private bool TryGetSecondaryRemoteSavePosition(
            CSteamID steamID,
            out Vector3 position)
        {
            position = Vector3.zero;
            if (steamID == CSteamID.Nil ||
                !TryGetRemotePeerRecord(
                    steamID.m_SteamID,
                    out _,
                    out SecondaryRemotePeer peer))
            {
                return false;
            }

            return TryGetRemotePeerSavePosition(peer, out position);
        }

        private bool TryGetRemotePeerSavePosition(
            SecondaryRemotePeer peer,
            out Vector3 position)
        {
            position = Vector3.zero;
            if (peer?.Player == null || !IsRemotePeerRecordCurrent(peer))
                return false;

            Vector3 world = peer.HasPosition
                ? peer.TargetPosition
                : peer.Player.transform.position;
            position = WorldToSavePosition(world);
            return true;
        }


        private static bool IsToolActionState(
            CharAnimState state,
            int globalState)
        {
            return state == CharAnimState.Tool || globalState >= 100;
        }

        private void ApplySecondaryAnimationState(SecondaryRemotePeer peer)
        {
            BaseCharacterComponent character = peer?.Player?.wgo?.components?.character;
            if (character == null)
                return;
            if (IsRedEyeFormationPresentationPlayer(peer.Player) ||
                FishingPresentationSync.Instance?.IsRemoteFishing(peer.SteamID) == true)
                return;

            if (TryReplayOrderedPlayerPose(peer.Player)) return;
            character.SetAnimationState(peer.Animation, peer.ItemType);
            if (peer.Animation == CharAnimState.Tool)
                character.SetToolGraphics((int)peer.ItemType);
            else if (peer.Animation == CharAnimState.Idle)
                ClearRemoteToolGraphics(character);
        }

        private void UpdateSecondaryRemoteAnimation(SecondaryRemotePeer peer)
        {
            TryReplayOrderedPlayerPose(peer?.Player);
            BaseCharacterComponent character = peer?.Player?.wgo?.components?.character;
            if (character == null)
                return;
            if (IsRedEyeFormationPresentationPlayer(peer.Player))
                return;
            if (FishingPresentationSync.Instance?.IsRemoteFishing(peer.SteamID) == true)
                return;

            if (Vector2.Distance(peer.Direction, peer.AppliedDirection) > 0.1f &&
                peer.Direction.sqrMagnitude > 0.0001f)
            {
                character.direction = peer.Direction;
                character.LookAt(peer.Direction);
                peer.AppliedDirection = peer.Direction;
            }

            if (peer.ToolAnimationActive)
                return;

            bool shouldMove;
            if (peer.Moving)
            {
                shouldMove = true;
            }
            else
            {
                peer.IdleTimer += Time.deltaTime;
                shouldMove = peer.IdleTimer < SecondaryIdleDelaySeconds;
            }

            if (shouldMove && (!peer.AppliedMoving ||
                               character.anim_state != CharAnimState.Walking))
            {
                character.OnStartWalking();
                peer.AppliedMoving = true;
            }
            else if (!shouldMove && (peer.AppliedMoving ||
                                     character.anim_state == CharAnimState.Walking))
            {
                character.OnStopped();
                peer.AppliedMoving = false;
            }
        }

        private static void UpdateSecondaryRemoteMapIndicator(
            SecondaryRemotePeer peer)
        {
            if (peer?.Player == null)
                return;

            Color color = Color.HSVToRGB(
                (peer.SteamID.m_SteamID % 997UL) / 997f,
                0.65f,
                1f);
            MapGUIPatches.UpdateRemotePlayerIndicator(
                peer.SteamID.m_SteamID.ToString(),
                peer.DisplayName ?? "Player",
                peer.HasPosition ? peer.TargetPosition : peer.Player.transform.position,
                color);
        }

        private static void DisableRemoteSimulation(PlayerComponent player)
        {
            if (player == null)
                return;

            Rigidbody2D body = player.GetComponentInChildren<Rigidbody2D>(true);
            if (body != null)
            {
                body.velocity = Vector2.zero;
                body.angularVelocity = 0f;
                body.simulated = false;
            }

            AILerp aiLerp = player.GetComponentInChildren<AILerp>(true);
            if (aiLerp != null)
            {
                aiLerp.canMove = false;
                aiLerp.enabled = false;
            }

            Seeker seeker = player.GetComponentInChildren<Seeker>(true);
            if (seeker != null)
                seeker.enabled = false;

            AIPath aiPath = player.GetComponentInChildren<AIPath>(true);
            if (aiPath != null)
                aiPath.enabled = false;

            // Remote presentation actors must never drive the shared footstep channel.
            if (player.Trail != null)
                player.Trail.UpdateTrails = false;

            ObjectDynamicShadow shadow =
                player.GetComponentInChildren<ObjectDynamicShadow>(true);
            if (shadow != null)
                Destroy(shadow.gameObject);

            ObjectDynamicShadowChild[] shadowChildren =
                player.GetComponentsInChildren<ObjectDynamicShadowChild>(true);
            for (int i = 0; i < shadowChildren.Length; i++)
            {
                if (shadowChildren[i] != null)
                    Destroy(shadowChildren[i].gameObject);
            }
        }

        private static bool IsCurrentLobbyMember(CSteamID steamID)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (steamID == CSteamID.Nil || lobby == null || !lobby.IsInLobby ||
                lobby.CurrentLobbyID == CSteamID.Nil)
            {
                return false;
            }

            int count = SteamMatchmaking.GetNumLobbyMembers(lobby.CurrentLobbyID);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i) ==
                    steamID)
                {
                    return true;
                }
            }
            return false;
        }

        private void TickStuckControlWatchdog()
        {
            var pc = MainGame.me?.player_char;
            if (pc == null)
            {
                // No character is left for an interrupted death to finish.
                PlayerDeathTransition.ClearInterrupted();
                return;
            }
            if (!MainGame.game_started)
            {
                // Loading disables control on purpose, and the native character is
                // not complete yet (its control setter throws), so there is
                // nothing for this safety net to recover until the world starts.
                stuckControlDisabledSince = -1f;
                return;
            }

            // A death that lost its owner is finished here even when another owner has already enabled control while the
            // character stays marked dead, so it is looked at before the control check. Every exemption below still
            // comes first: a live death dialog, the joiner hold and a live cutscene or dialogue delay the finish too.
            bool interruptedDeath = PlayerDeathTransition.HasInterruptedDeath;
            if (!pc.control_enabled || interruptedDeath)
            {
                if (PlayerDeathTransition.IsLocalDeathPending)
                {
                    // Waiting for the admitted local death dialog/respawn is
                    // intentional, even beyond 45 seconds. The death runtime
                    // owns this lock and expires its actor/world/session lease.
                    stuckControlDisabledSince = -1f;
                    return;
                }
                if (GameLoadSync.Instance?.IsHoldingForStateBaselines == true)
                {
                    // The joining player's hold for its starting data disabled
                    // control on purpose. It ends itself, bounded by the
                    // joiner hold bound, so this net must not unlock it.
                    stuckControlDisabledSince = -1f;
                    return;
                }
                bool liveLocalDialogue =
                    DialogueSync.Instance?.HasRecentLocalPresentationActivity() == true &&
                    OnlineDialoguePatches.HasVisibleLocalDialoguePresentation() &&
                    (NpcInteractionSyncPatches.IsAuthoritativeNpcAnimationWindowActive() ||
                     CutsceneSyncPatches.IsAuthoritativeNpcAnimationWindowActive());
                if (CutsceneSyncPatches.ShouldKeepLocalPlayerLocked(remotePlayerSteamID) ||
                    liveLocalDialogue)
                {
                    // A live admitted local dialogue can exceed 45 seconds too.
                    // Require a native bubble/menu, a bounded NPC/script lifetime,
                    // and recent local presentation activity; a stale session flag
                    // alone must never disable this recovery watchdog forever.
                    stuckControlDisabledSince = -1f;
                    return;
                }

                if (interruptedDeath)
                {
                    // Same bound as the control unlock below. The death finishes the native sequence once; it restores
                    // health, the count, the quest keys and control, and closes the orphaned dialog. It never charges
                    // the penalty again, and it forgets a death whose world, session or actor was replaced.
                    try { PlayerDeathTransition.TickInterrupted(Time.realtimeSinceStartup); }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning("[OnlineCoopManager] Finishing an interrupted death failed: " + ex.Message);
                    }
                    if (pc.control_enabled)
                    {
                        stuckControlDisabledSince = -1f;
                        return;
                    }
                }

                if (stuckControlDisabledSince < 0f)
                {
                    stuckControlDisabledSince = Time.realtimeSinceStartup;
                }
                else if (Time.realtimeSinceStartup - stuckControlDisabledSince > 45f)
                {
                    CoopMod.Logger.LogWarning("[OnlineCoopManager] Player stuck with control disabled for >45s — force-unlocking (safety net)");
                    // Restart the timer first: a failing unlock is retried after the
                    // next full interval, never every frame.
                    stuckControlDisabledSince = -1f;
                    try
                    {
                        pc.control_enabled = true;
                        if (pc.player_controlled_by_script)
                            pc.player_controlled_by_script = false;
                        GS.SetPlayerEnable(true, true);
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning("[OnlineCoopManager] Force-unlock failed: " + ex.Message);
                    }
                }
            }
            else
            {
                stuckControlDisabledSince = -1f;
            }
        }

        #endregion
    }
}
