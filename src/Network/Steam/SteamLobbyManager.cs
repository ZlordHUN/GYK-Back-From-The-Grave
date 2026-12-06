using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.UI;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Manages Steam lobby functionality including creation, joining, and invitations
    /// </summary>
    public partial class SteamLobbyManager
    {
        public const string LobbyStatusInLobby = "In Lobby";
        public const string LobbyStatusInGame = "In Game";
        public const string LobbyDataDLC = "dlc";
        public const string LobbyDataModVersion = "mod_version";
        public const string LobbyDataProtocolRevision = "protocol_revision";
        public const string LobbyDataGameBuild = "game_build";
        public const string LobbyDataAuthorityConfig = "authority_config";

        private static string localGameBuildToken;

        /// <summary>
        /// The installed game build, normalized from Unity's product version. An
        /// unavailable or malformed version yields an empty token, which never
        /// matches and therefore fails the compatibility check closed.
        /// </summary>
        public static string LocalGameBuildToken
        {
            get
            {
                if (localGameBuildToken == null)
                {
                    if (GameBuildIdentity.TryNormalize(
                            Application.version,
                            out string token))
                    {
                        localGameBuildToken = token;
                    }
                    else
                    {
                        localGameBuildToken = string.Empty;
                        CoopMod.Logger.LogWarning(
                            "[LOBBY] The installed game build is unavailable " +
                            $"(Application.version='{Application.version ?? "null"}'). " +
                            "The exact-compatibility check rejects peers when " +
                            "either build is unavailable, so no peer can be " +
                            "admitted until a valid product version is reported.");
                    }
                }
                return localGameBuildToken;
            }
        }
        /// <summary>
        /// The canonical token for this build's shared session settings. An empty
        /// token means the configuration could not be read, which never matches
        /// and therefore fails the compatibility check closed.
        /// </summary>
        public static string LocalAuthorityConfigToken =>
            AuthorityConfigSnapshot.LocalToken;

        private const float MemberCompatibilityValidationTimeout = 3f;
        private const float InviteCompatibilityLookupTimeout = 3f;
        private const float ActorOperationSessionValidationInterval = 1f;
        private const int ActorOperationSessionTransientFailureLimit = 3;

        private static SteamLobbyManager _instance;
        internal static SteamLobbyManager ExistingInstance => _instance;
        public static SteamLobbyManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new SteamLobbyManager();
                }
                return _instance;
            }
        }

        // Current lobby state
        private CSteamID currentLobbyID = CSteamID.Nil;
        private bool isInLobby = false;
        private bool isJoining = false; // True between JoinLobby() call and OnLobbyEnter callback
        private bool isHost = false;
        private CSteamID originalHostID = CSteamID.Nil; // Store the original host when joining
        private ModConfig.SessionVisibility currentSessionVisibility = ModConfig.SessionVisibility.Friends;
        private CSteamID reliableTransportLobbyID = CSteamID.Nil;
        private readonly Dictionary<ulong, float> pendingMemberCompatibilityChecks =
            new Dictionary<ulong, float>();
        private readonly HashSet<ulong> validatedMemberCompatibility =
            new HashSet<ulong>();
        private CSteamID pendingInviteLobbyID = CSteamID.Nil;
        private string pendingInviteFriendName;
        private float pendingInviteCompatibilityDeadline;
        // Public fork issue 23 (user decision 12-06): an invite that arrives while this player
        // is in a lobby or joining one is not shown over it. It waits until the Join Game screen
        // next opens with no lobby in the way, and Gerry shows it there as usual.
        private bool pendingInviteWaitsForJoinScreen;
        private float nextActorOperationSessionValidationAt;
        private int actorOperationSessionTransientFailureCount;
        private bool actorOperationSessionTransientRetryPending;
        private bool clientLobbyAdmissionPending;
        private CSteamID pendingClientLobbyID = CSteamID.Nil;
        private CSteamID pendingClientLobbyOwner = CSteamID.Nil;
        private FrozenLobbyAdmissionRoster pendingClientLobbyRoster;

        // Steam callbacks
        private Callback<LobbyCreated_t> lobbyCreatedCallback;
        private Callback<LobbyEnter_t> lobbyEnterCallback;
        private Callback<GameLobbyJoinRequested_t> joinRequestCallback;
        private Callback<LobbyChatUpdate_t> lobbyChatUpdateCallback;
        private Callback<LobbyDataUpdate_t> lobbyDataUpdateCallback;

        /// <summary>
        /// Fires after a successful OnLobbyEnter (i.e. the local player has actually
        /// joined a Steam lobby, whether as host or client). Subscribers can use this
        /// to dismiss any "Joining..." UI and react to a completed join.
        /// </summary>
        public event Action<CSteamID> OnLobbyJoined;

        public CSteamID CurrentLobbyID => currentLobbyID;

        /// <summary>
        /// True when <paramref name="player"/> is already a member of the lobby
        /// this player is in. Such a player needs no invite: one would reopen
        /// the join screen over the lobby they are in.
        /// </summary>
        public bool IsCurrentLobbyMember(CSteamID player) =>
            isInLobby && currentLobbyID != CSteamID.Nil && player != CSteamID.Nil &&
            SteamFrameCache.IsLobbyMember(currentLobbyID, player);
        public bool IsInLobby => isInLobby;
        public bool IsJoining => isJoining || clientLobbyAdmissionPending;
        public bool IsHost => isHost;
        public ModConfig.SessionVisibility CurrentSessionVisibility => currentSessionVisibility;
        public bool AllowsRichPresenceJoin => currentSessionVisibility != ModConfig.SessionVisibility.Private;

        public static bool IsRunningGameStatus(string status)
        {
            if (string.IsNullOrEmpty(status))
                return false;

            return status.IndexOf("in game", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   status.IndexOf("playing", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private SteamLobbyManager()
        {
            CoopMod.Logger.LogInfo("[LOBBY] ========== SteamLobbyManager() CONSTRUCTOR ==========");
            CoopMod.Logger.LogInfo($"[LOBBY] SteamManager.Initialized = {SteamManager.Initialized}");
            
            if (!SteamManager.Initialized)
            {
                CoopMod.Logger.LogError("[LOBBY] Steam is not initialized! Cannot set up lobby manager.");
                return;
            }

            // Register Steam callbacks
            CoopMod.Logger.LogInfo("[LOBBY] Registering Steam callbacks...");
            lobbyCreatedCallback = Callback<LobbyCreated_t>.Create(OnLobbyCreated);
            lobbyEnterCallback = Callback<LobbyEnter_t>.Create(OnLobbyEnterNotification);
            joinRequestCallback = Callback<GameLobbyJoinRequested_t>.Create(OnJoinRequest);
            lobbyChatUpdateCallback = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            lobbyDataUpdateCallback = Callback<LobbyDataUpdate_t>.Create(OnLobbyDataUpdate);

            CoopMod.Logger.LogInfo("[LOBBY] ✓ SteamLobbyManager initialized - callbacks registered");
            CoopMod.Logger.LogInfo($"[LOBBY] Local Steam ID: {SteamUser.GetSteamID()}");
            CoopMod.Logger.LogInfo($"[LOBBY] Local Steam Name: {SteamFriends.GetPersonaName()}");
        }

        /// <summary>
        /// Create a new Steam lobby
        /// </summary>
        /// <param name="maxMembers">Maximum number of players (2-4)</param>
        public void CreateLobby(int maxMembers = 4)
        {
            currentSessionVisibility = ModConfig.HostedSessionVisibility?.Value ?? ModConfig.SessionVisibility.Friends;
            CreateLobby(maxMembers, ToSteamLobbyType(currentSessionVisibility));
        }

        /// <param name="maxMembers">Maximum number of players</param>
        /// <param name="lobbyType">Lobby visibility type</param>
        public void CreateLobby(int maxMembers, ELobbyType lobbyType)
        {
            maxMembers = Mathf.Clamp(maxMembers, 2, 4);
            CoopMod.Logger.LogInfo("[LOBBY] ========== CreateLobby() CALLED ==========");
            CoopMod.Logger.LogInfo($"[LOBBY] SteamManager.Initialized = {SteamManager.Initialized}");
            CoopMod.Logger.LogInfo($"[LOBBY] isInLobby = {isInLobby}");
            CoopMod.Logger.LogInfo($"[LOBBY] currentLobbyID = {currentLobbyID}");

            // Owner decision 71: refuse before any Steam call, so nothing half-starts.
            if (!LocalCoopOnlineMixPolicy.Allows(CurrentLocalCoopMixState(), LocalCoopOnlineEntry.CreateOnlineLobby))
            {
                CoopMod.Logger.LogWarning("[LOBBY] Refusing to create lobby: local split-screen co-op is on or a Player 2 exists.");
                ShowUserDialog(LocalCoopOnlineMixPolicy.RefusalMessage);
                return;
            }

            if (!SteamManager.Initialized)
            {
                CoopMod.Logger.LogError("[LOBBY] Cannot create lobby - Steam not initialized!");
                return;
            }

            if (isInLobby)
            {
                CoopMod.Logger.LogWarning("[LOBBY] Already in a lobby! Leave current lobby before creating a new one.");
                return;
            }

            if (pendingLobbyJoin != null || isJoining)
            {
                ShowUserDialog("A Steam join request is still finishing. Retry hosting shortly.");
                return;
            }

            if (!ModConfig.CheckDLCAvailability(out string missingHostDLCs))
            {
                string dlcMessage = $"Cannot create lobby: DLC sync is enabled for DLC(s) you don't have:\n{missingHostDLCs}";
                CoopMod.Logger.LogWarning($"[LOBBY] Refusing to create lobby because enabled DLC is missing locally: {missingHostDLCs}");
                ShowUserDialog(dlcMessage);
                return;
            }

            CoopMod.Logger.LogInfo($"[LOBBY] Creating Steam lobby (max {maxMembers} players, visibility: {currentSessionVisibility}, type: {lobbyType})...");
            CoopMod.Logger.LogInfo($"[LOBBY] Local Steam ID: {SteamUser.GetSteamID()}");
            CoopMod.Logger.LogInfo($"[LOBBY] Local Steam Name: {SteamFriends.GetPersonaName()}");
            SteamMatchmaking.CreateLobby(lobbyType, maxMembers);
            CoopMod.Logger.LogInfo("[LOBBY] CreateLobby call sent to Steam API");
        }

        private static ELobbyType ToSteamLobbyType(ModConfig.SessionVisibility visibility)
        {
            switch (visibility)
            {
                case ModConfig.SessionVisibility.Public:
                    return ELobbyType.k_ELobbyTypePublic;
                case ModConfig.SessionVisibility.Private:
                    return ELobbyType.k_ELobbyTypePrivate;
                case ModConfig.SessionVisibility.Friends:
                    // Steam excludes k_ELobbyTypeFriendsOnly from RequestLobbyList.
                    // Use a searchable backend lobby and enforce the Friends policy
                    // through lobby metadata, browser filtering, and host admission.
                    return ELobbyType.k_ELobbyTypePublic;
                default:
                    return ELobbyType.k_ELobbyTypePublic;
            }
        }

        /// <summary>
        /// Leave the current lobby
        /// </summary>
        public void LeaveLobby(string reason = "local_leave")
        {
            SteamFrameCache.InvalidateMembers();
            if (!ReferenceEquals(Instance, this))
                return;
            // A solo host projection must clear with the lobby even though no
            // online session was ever enabled for it.
            OnlineCoopManager.Instance?.ClearSoloHostProjectionOnTeardown();

            SteamP2PManager teardownTransport = SteamP2PManager.Instance;
            ActorOperationSessionBinding teardownSession =
                teardownTransport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt teardownAttempt =
                teardownTransport?.ActiveWorldEntryAttempt;
            if (NativeCampaignBootstrapCoordinator.TryHandleSessionTeardown(
                    teardownTransport, teardownSession, teardownAttempt,
                    "The active lobby ended during native new-game bootstrap: " +
                        reason))
                return;
            if (NativeBootstrapEntrantRoute.TryHandleSessionTeardown(
                    teardownTransport, teardownSession, teardownAttempt,
                    "the lobby ended (" + reason + ")"))
                return;
            if (ReceivedSavePreHandoffOwner.TryHandleSessionTeardown(
                    teardownTransport, teardownSession, teardownAttempt,
                    "the lobby ended (" + reason + ")"))
                return;

            AuthorityConfigSnapshot.Invalidate();
            SteamP2PManager.CancelPendingLobbyLookup();
            CancelRequestedLobbyJoin();
            CancelPendingClientLobbyOpen();
            ClearPendingInviteCompatibilityCheck();
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                CoopMod.Logger.LogWarning("Not in a lobby!");
                return;
            }

            CoopMod.Logger.LogInfo($"Leaving Steam lobby {currentLobbyID}...");
            ClearActorOperationSessionLobbyMetadata(currentLobbyID);
            SessionLogContext.EndLobby(reason);
            // A cutscene this player is watching ends while the local actor is
            // still bound: ClearLobbySession ends that actor before its hub
            // release, and the camera and control restores belong to it.
            GraveyardKeeperCoop.Patches.CutsceneSyncPatches.EndObservedPresentationForLobbyExit(reason);
            SteamP2PManager.Instance.ClearLobbySession();
            SteamMatchmaking.LeaveLobby(currentLobbyID);
            SteamJoinFlow.ClearPresence();
            LanDiscoveryService.Instance.StopAdvertising();
            ChatOverlay.Instance?.EndSession();

            currentLobbyID = CSteamID.Nil;
            isInLobby = false;
            isJoining = false;
            isHost = false;
            originalHostID = CSteamID.Nil;
            reliableTransportLobbyID = CSteamID.Nil;
            AuthorityConfigSnapshot.Invalidate();
            currentSessionVisibility = ModConfig.SessionVisibility.Friends;
            pendingMemberCompatibilityChecks.Clear();
            validatedMemberCompatibility.Clear();
            deferredRunningLobbyMembers.Clear();
            ClearPendingInviteCompatibilityCheck();
            nextActorOperationSessionValidationAt = 0f;
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            ClearPendingClientLobbyAdmission();
        }

        /// <summary>
        /// Invite a Steam friend to the current lobby
        /// </summary>
        public bool InviteFriend(CSteamID friendID)
        {
            CoopMod.Logger.LogInfo("[INVITE] ========== InviteFriend() CALLED ==========");
            CoopMod.Logger.LogInfo($"[INVITE] Target friendID = {friendID}");
            CoopMod.Logger.LogInfo($"[INVITE] SteamManager.Initialized = {SteamManager.Initialized}");
            CoopMod.Logger.LogInfo($"[INVITE] isInLobby = {isInLobby}");
            CoopMod.Logger.LogInfo($"[INVITE] currentLobbyID = {currentLobbyID}");
            
            if (!SteamManager.Initialized)
            {
                CoopMod.Logger.LogError("[INVITE] Cannot invite friend - Steam not initialized!");
                return false;
            }

            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                CoopMod.Logger.LogError("[INVITE] Cannot invite friend - not in a lobby!");
                return false;
            }

            if (friendID == CSteamID.Nil)
            {
                CoopMod.Logger.LogError("[INVITE] Invalid friend Steam ID (CSteamID.Nil)!");
                return false;
            }

            if (IsCurrentLobbyMember(friendID))
            {
                CoopMod.Logger.LogWarning($"[INVITE] {friendID} is already in this lobby; no invite sent");
                return false;
            }

            string friendName = SteamFriends.GetFriendPersonaName(friendID);
            CoopMod.Logger.LogInfo($"[INVITE] Inviting {friendName} ({friendID}) to lobby {currentLobbyID}...");

            // Send Steam lobby invite (shows in Steam overlay)
            CoopMod.Logger.LogInfo($"[INVITE] Calling SteamMatchmaking.InviteUserToLobby({currentLobbyID}, {friendID})...");
            bool success = SteamMatchmaking.InviteUserToLobby(currentLobbyID, friendID);
            
            if (success)
            {
                CoopMod.Logger.LogInfo($"[INVITE] ✓ Steam lobby invite sent successfully to {friendName}");
                
                // Also send a P2P notification so they get Gerry in-game immediately!
                CoopMod.Logger.LogInfo($"[INVITE] Sending P2P invite notification...");
                bool p2pSent = SteamP2PManager.Instance.SendInviteNotification(friendID, currentLobbyID);
                if (p2pSent)
                {
                    CoopMod.Logger.LogInfo($"Sent P2P invite notification to {friendName}");
                }
                else
                {
                    CoopMod.Logger.LogWarning($"Failed to send P2P invite notification to {friendName}");
                }
            }
            else
            {
                CoopMod.Logger.LogError($"Failed to send invite to {friendName}");
            }

            return success;
        }

        /// <summary>
        /// Set lobby data (key-value pairs)
        /// </summary>
        public bool SetLobbyData(string key, string value)
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                CoopMod.Logger.LogError("Cannot set lobby data - not in a lobby!");
                return false;
            }

            if (!isHost)
            {
                CoopMod.Logger.LogError("Cannot set lobby data - not the host!");
                return false;
            }

            bool success = SteamMatchmaking.SetLobbyData(currentLobbyID, key, value);
            
            if (success)
            {
                CoopMod.Logger.LogInfo($"Set lobby data: {key} = {value}");
            }
            else
            {
                CoopMod.Logger.LogError($"Failed to set lobby data: {key} = {value}");
            }

            return success;
        }

        /// <summary>
        /// Get lobby data by key
        /// </summary>
        public string GetLobbyData(string key)
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                CoopMod.Logger.LogError("Cannot get lobby data - not in a lobby!");
                return null;
            }

            return SteamMatchmaking.GetLobbyData(currentLobbyID, key);
        }

        /// <summary>
        /// Get the number of members in the current lobby
        /// </summary>
        public int GetLobbyMemberCount()
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                return 0;
            }

            return SteamMatchmaking.GetNumLobbyMembers(currentLobbyID);
        }

        /// <summary>
        /// True while this game is in, or is entering, an online lobby. Read by the
        /// local split-screen mix policy (owner decision 71).
        /// </summary>
        internal bool HasOnlineLobbyOrSession =>
            isInLobby || isJoining || clientLobbyAdmissionPending || pendingLobbyJoin != null;

        /// <summary>Members of the current lobby other than this player.</summary>
        internal int OnlineRemoteMemberCount => Math.Max(0, GetLobbyMemberCount() - 1);

        /// <summary>
        /// The local and online facts for the local split-screen mix policy. Join,
        /// create and accept entries read them through this method, so a test
        /// double can supply them without the Unity layer.
        /// </summary>
        internal LocalCoopOnlineMixState CurrentLocalCoopMixState() =>
            LocalCoopManager.CurrentOnlineMixState();

        /// <summary>
        /// Get lobby owner Steam ID
        /// </summary>
        public CSteamID GetLobbyOwner()
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil)
            {
                return CSteamID.Nil;
            }

            return SteamMatchmaking.GetLobbyOwner(currentLobbyID);
        }

        /// <summary>
        /// Post a message to the lobby chat if it exists
        /// </summary>
        private void PostChatMessage(string message)
        {
            // Use ChatManager to ensure messages are stored in history for sync
            ChatManager.AddMessage(message);
        }

        public static bool TryValidateDLCRequirements(string hostRequirements, out string rejectionMessage)
        {
            rejectionMessage = "";
            if (ModConfig.HasRequiredDLCs(hostRequirements, out string missingDLCs))
                return true;

            rejectionMessage = $"Cannot join: the host requires DLC(s) you don't have:\n{missingDLCs}";
            return false;
        }

        public static bool TryValidateHostModVersion(
            string hostVersion,
            out string rejectionMessage)
        {
            string localVersion = PluginInfo.PLUGIN_VERSION ?? string.Empty;
            string normalizedHostVersion = (hostVersion ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(normalizedHostVersion) &&
                string.Equals(
                    normalizedHostVersion,
                    localVersion,
                    StringComparison.Ordinal))
            {
                rejectionMessage = string.Empty;
                return true;
            }

            string displayedHostVersion = string.IsNullOrEmpty(normalizedHostVersion)
                ? "unavailable (outdated mod)"
                : normalizedHostVersion;
            rejectionMessage =
                "Cannot join: mod version mismatch.\n" +
                $"Your version: {localVersion}\n" +
                $"Host version: {displayedHostVersion}";
            return false;
        }

        public static bool TryValidateHostProtocolRevision(
            string hostProtocolRevision,
            out string rejectionMessage)
        {
            string normalizedHostProtocol =
                (hostProtocolRevision ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(normalizedHostProtocol) &&
                string.Equals(
                    normalizedHostProtocol,
                    CoopProtocol.Revision,
                    StringComparison.Ordinal))
            {
                rejectionMessage = string.Empty;
                return true;
            }

            string displayedHostProtocol =
                string.IsNullOrEmpty(normalizedHostProtocol)
                    ? "unavailable (outdated mod)"
                    : normalizedHostProtocol;
            rejectionMessage =
                "Cannot join: multiplayer protocol mismatch.\n" +
                $"Your protocol: {CoopProtocol.Revision}\n" +
                $"Host protocol: {displayedHostProtocol}";
            return false;
        }

        public static bool TryValidateHostGameBuild(
            string hostGameBuild,
            out string rejectionMessage)
        {
            if (GameBuildIdentity.IsMatch(hostGameBuild, LocalGameBuildToken))
            {
                rejectionMessage = string.Empty;
                return true;
            }

            string displayedHostBuild =
                GameBuildIdentity.TryNormalize(hostGameBuild, out string token)
                    ? token
                    : "unavailable (outdated mod)";
            string displayedLocalBuild =
                GameBuildIdentity.TryNormalize(LocalGameBuildToken, out string local)
                    ? local
                    : "unavailable";
            rejectionMessage =
                "Cannot join: game build mismatch.\n" +
                $"Your game build: {displayedLocalBuild}\n" +
                $"Host game build: {displayedHostBuild}";
            return false;
        }

        public static bool TryValidateHostAuthorityConfig(
            string hostAuthorityConfig,
            out string rejectionMessage)
        {
            if (SessionAuthorityConfig.TryValidateHostToken(hostAuthorityConfig,
                    out _))
            {
                rejectionMessage = string.Empty;
                return true;
            }

            string displayedHost =
                AuthorityConfigIdentity.TryNormalize(
                    hostAuthorityConfig,
                    out string hostToken)
                    ? hostToken
                    : "unavailable or unrecognized (outdated mod)";
            rejectionMessage =
                "Cannot join: the host's shared session settings are unavailable.\n" +
                $"Host session settings: {displayedHost}";
            return false;
        }

        public static bool TryValidateHostCompatibility(
            string hostVersion,
            string hostProtocolRevision,
            string hostGameBuild,
            string hostAuthorityConfig,
            out string rejectionMessage)
        {
            if (!TryValidateHostModVersion(hostVersion, out rejectionMessage))
                return false;

            if (!TryValidateHostProtocolRevision(
                    hostProtocolRevision,
                    out rejectionMessage))
            {
                return false;
            }

            if (!TryValidateHostGameBuild(hostGameBuild, out rejectionMessage))
                return false;

            return TryValidateHostAuthorityConfig(
                hostAuthorityConfig,
                out rejectionMessage);
        }

        public static string BuildInviteCompatibilityNotice(
            string inviterName,
            string hostVersion,
            string hostProtocolRevision,
            string hostGameBuild,
            string hostAuthorityConfig)
        {
            string localVersion = PluginInfo.PLUGIN_VERSION ?? string.Empty;
            string normalizedHostVersion = (hostVersion ?? string.Empty).Trim();
            string invitation =
                $"{inviterName} has invited you to their graveyard, but ";

            if (string.IsNullOrEmpty(normalizedHostVersion))
            {
                return invitation +
                    "their mod is outdated and does not report a compatible version. " +
                    $"Please ask the host to update to {localVersion}.";
            }

            if (!string.Equals(
                    normalizedHostVersion,
                    localVersion,
                    StringComparison.Ordinal))
            {
                if (TryCompareSemanticVersions(
                        normalizedHostVersion,
                        localVersion,
                        out int comparison))
                {
                    if (comparison < 0)
                    {
                        return invitation +
                            "their mod is outdated. " +
                            $"Please downgrade to version {normalizedHostVersion} " +
                            $"or ask the host to update to {localVersion}.";
                    }

                    if (comparison > 0)
                    {
                        return invitation +
                            "your mod is outdated. " +
                            $"Please update to {normalizedHostVersion} or have the host " +
                            $"downgrade to {localVersion}.";
                    }
                }

                return invitation +
                    "your mod versions do not match. " +
                    $"Please use {normalizedHostVersion} or ask the host to use {localVersion}.";
            }

            string normalizedHostProtocol =
                (hostProtocolRevision ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(normalizedHostProtocol) &&
                string.Equals(
                    normalizedHostProtocol,
                    CoopProtocol.Revision,
                    StringComparison.Ordinal))
            {
                if (GameBuildIdentity.IsMatch(hostGameBuild, LocalGameBuildToken))
                {
                    return invitation +
                        "the host's shared session settings are unavailable or " +
                        "unrecognized, so the session cannot be joined safely. " +
                        "Please ask the host to update or reinstall the mod.";
                }

                string displayedLocalBuild =
                    GameBuildIdentity.TryNormalize(LocalGameBuildToken, out string localBuild)
                        ? localBuild
                        : "unavailable";
                string displayedHostBuild =
                    GameBuildIdentity.TryNormalize(hostGameBuild, out string hostBuild)
                        ? hostBuild
                        : "unavailable (outdated mod)";
                return invitation +
                    "you are playing different game builds. " +
                    $"Your game build is {displayedLocalBuild}, the host game build is " +
                    $"{displayedHostBuild}. Please update the game so both of you run " +
                    $"the same build.";
            }

            return invitation +
                "your multiplayer protocols are incompatible. " +
                $"Please reinstall matching builds of version {localVersion}. " +
                $"Your protocol is {CoopProtocol.Revision}; the host protocol is " +
                $"{(string.IsNullOrEmpty(normalizedHostProtocol) ? "unavailable" : normalizedHostProtocol)}.";
        }

        private static bool TryCompareSemanticVersions(
            string left,
            string right,
            out int comparison)
        {
            comparison = 0;
            if (!TrySplitSemanticVersion(left, out System.Version leftCore, out string leftPre) ||
                !TrySplitSemanticVersion(right, out System.Version rightCore, out string rightPre))
            {
                return false;
            }

            comparison = leftCore.CompareTo(rightCore);
            if (comparison != 0)
                return true;

            bool leftRelease = string.IsNullOrEmpty(leftPre);
            bool rightRelease = string.IsNullOrEmpty(rightPre);
            if (leftRelease || rightRelease)
            {
                comparison = leftRelease == rightRelease ? 0 : (leftRelease ? 1 : -1);
                return true;
            }

            string[] leftParts = leftPre.Split('.');
            string[] rightParts = rightPre.Split('.');
            int count = Math.Min(leftParts.Length, rightParts.Length);
            for (int i = 0; i < count; i++)
            {
                bool leftNumeric = int.TryParse(leftParts[i], out int leftNumber);
                bool rightNumeric = int.TryParse(rightParts[i], out int rightNumber);
                if (leftNumeric && rightNumeric)
                    comparison = leftNumber.CompareTo(rightNumber);
                else if (leftNumeric != rightNumeric)
                    comparison = leftNumeric ? -1 : 1;
                else
                    comparison = string.CompareOrdinal(leftParts[i], rightParts[i]);

                if (comparison != 0)
                    return true;
            }

            comparison = leftParts.Length.CompareTo(rightParts.Length);
            return true;
        }

        private static bool TrySplitSemanticVersion(
            string value,
            out System.Version core,
            out string prerelease)
        {
            core = null;
            prerelease = string.Empty;
            string normalized = (value ?? string.Empty).Trim();
            int buildMetadata = normalized.IndexOf('+');
            if (buildMetadata >= 0)
                normalized = normalized.Substring(0, buildMetadata);

            int prereleaseSeparator = normalized.IndexOf('-');
            if (prereleaseSeparator >= 0)
            {
                prerelease = normalized.Substring(prereleaseSeparator + 1);
                normalized = normalized.Substring(0, prereleaseSeparator);
            }

            return System.Version.TryParse(normalized, out core);
        }

        private static void ShowUserDialog(string message)
        {
            if (GUIElements.me != null && GUIElements.me.dialog != null)
            {
                GUIElements.me.dialog.OpenOK(message);
            }
            else
            {
                CoopMod.Logger.LogWarning($"[LOBBY] Could not show dialog: {message}");
            }
        }

        private void RejectJoinAttempt(string message, bool leaveLobby)
        {
            isJoining = false;

            if (ServerBrowserGUI.Instance != null)
            {
                ServerBrowserGUI.Instance.RejectJoin(message);
                return;
            }

            if (leaveLobby && isInLobby && currentLobbyID != CSteamID.Nil)
            {
                LeaveLobby();
            }

            ShowUserDialog(message);
        }

        private static bool IsImmediateSteamFriend(CSteamID steamID)
        {
            if (!SteamManager.Initialized || steamID == CSteamID.Nil)
                return false;

            int friendCount = SteamFriends.GetFriendCount(
                EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < friendCount; i++)
            {
                if (SteamFriends.GetFriendByIndex(
                        i,
                        EFriendFlags.k_EFriendFlagImmediate) == steamID)
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryCreateAndAdvertiseActorOperationSession(
            CSteamID lobbyID,
            out string failureCode)
        {
            CSteamID localActor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (!ActorOperationSession.TryCreateHost(
                    lobbyID.m_SteamID,
                    localActor.m_SteamID,
                    owner.m_SteamID,
                    out ActorOperationSessionBinding binding,
                    out ActorOperationSessionFailure failure))
            {
                failureCode = ActorOperationSession.GetDiagnosticCode(failure);
                return false;
            }

            // Publish the epoch before the publisher. If this lobby ever retained
            // an old owner's fields, the still-old publisher keeps the pair
            // inadmissible until the final owner field is visible; publishing in
            // the opposite order could momentarily bind a new owner to an old
            // epoch.
            bool epochWritten = SteamMatchmaking.SetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyDataKey,
                binding.EncodedEpoch);
            bool publisherWritten = epochWritten &&
                                    SteamMatchmaking.SetLobbyData(
                                        lobbyID,
                                        ActorOperationSession
                                            .LobbyPublisherDataKey,
                                        binding.EncodedPublisherSteamId);
            if (!epochWritten || !publisherWritten)
            {
                ClearActorOperationSessionLobbyMetadata(lobbyID);
                ActorOperationSession.TryClear(
                    lobbyID.m_SteamID,
                    out ActorOperationSessionFailure _);
                failureCode = "actor_session.metadata_publish_failed";
                return false;
            }

            if (!TryValidateActorOperationSession(
                    lobbyID,
                    owner,
                    out failureCode))
            {
                return false;
            }

            // The host's command path belongs to this binding's epoch. A refused
            // composition only leaves the path closed; the lobby carries on. The
            // station lease route reads the live craft lane through the reader, and
            // the quest routes read the live catalog, the host's parameters and the
            // host's quest ledger.
            Multiplayer.Operations.VendorTradeHostSeams.Install(Multiplayer.VendorTradeLeaseSend.LiveHostSeams());
            Multiplayer.Operations.TavernSettlementHostSeams.Install(Multiplayer.TavernSettlementSend.LiveHostSeams());
            Multiplayer.Operations.ZombieWorkerHostSeams.Install(Multiplayer.ZombieWorkerLiveStations.LiveSeams());
            // Note GB: the host's live reads and on-behalf runs for graph.onbehalf:v1.
            Multiplayer.Operations.GraphOnBehalfHostSeams.Install(new Multiplayer.GraphOnBehalfLive.HostStations());
            // Note FK: the host's graph manifest and campaign lists for phrase.write:v1.
            Multiplayer.Operations.PhraseWriteHostSeams.Install(new Multiplayer.Operations.PhraseWriteHostSeams(new Multiplayer.PhraseWriteHostLive()));
            // Note FG part 3: the host's graph manifest and tavern locks for tavern.idle-lock:v1.
            Multiplayer.Operations.TavernIdleLockHostSeams.Install(new Multiplayer.Operations.TavernIdleLockHostSeams(new Multiplayer.TavernIdleLockHostLive()));
            Multiplayer.Operations.PlayerDeathNoticeSeams.Install(Multiplayer.PlayerDeathReceiptNative.LiveNotice());
            Multiplayer.Operations.SermonStartHostSeams.Install(GraveyardKeeperCoop.Patches.SermonStartPatches.LiveSeams());
            Multiplayer.Operations.SceneStartHostSeams.Install(Multiplayer.SceneStartLive.Seams());
            Multiplayer.SceneWriteLive.Install();
            Multiplayer.SceneStartSend.ResetForSession();
            // Phase C: the host's script operations read the live world and admission, and close their scripts when a
            // new world generation becomes the active one. The subscription is idempotent, and the handler does
            // nothing while no host composition is current.
            Multiplayer.Operations.ScriptOperationHostSeams.Install(new LiveScriptOperationAuthority());
            SteamP2PManager.WorldGenerationActivated -= OnWorldGenerationActivatedForScripts;
            SteamP2PManager.WorldGenerationActivated += OnWorldGenerationActivatedForScripts;
            bool began = Multiplayer.Operations.HostCommandComposition.BeginWithSources(
                binding.Epoch,
                binding.LocalActorSteamId,
                Multiplayer.Operations.CraftLeaseStationReader.Live,
                () => Multiplayer.Persistence.SaveCutItemHold.IsHolding,
                Multiplayer.QuestHostSeams.Live(),
                Multiplayer.TechPurchaseHostSeams.Live(),
                Multiplayer.TechPopupConfirmHostSeams.Live(),
                Multiplayer.GameLogicsRequestRoute.Live(),
                message => CoopMod.Logger.LogInfo(message));
            // The host's quest sync may have been enabled before this composition began. Its lists are then
            // adopted into the new ledger now, so the routes do not refuse every catalogued quest as unknown.
            if (began)
                Multiplayer.QuestSync.Instance?.TryAdoptHostQuestLedger();
            return true;
        }

        /// <summary>
        /// A native world generation became the active one: the host session's script operations close every script
        /// that was authorized for another world. Nothing happens on a client or without a host composition.
        /// </summary>
        private static void OnWorldGenerationActivatedForScripts(ulong generation)
        {
            try
            {
                Multiplayer.Operations.HostCommandComposition.Current?.ScriptOperations
                    .OnWorldActivated(generation);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ScriptOperations] world activation release failed: " + ex.GetType().Name);
            }
        }

        /// <summary>
        /// What the host's script ledger reads from the running game: the active native world's generation, and the
        /// admission a player holds now in the character registry (the default key for a player with none). Facts
        /// only; it grants nothing and changes nothing.
        /// </summary>
        private sealed class LiveScriptOperationAuthority : Multiplayer.Operations.IScriptOperationAuthority
        {
            public ulong GetWorldGeneration()
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                return transport == null ? 0UL : transport.ActiveWorldGenerationId;
            }

            public Multiplayer.PeerSessionKey GetCurrentAdmission(ulong actorSteamId)
            {
                if (actorSteamId == 0UL ||
                    !SteamIdCharacterResolver.TryResolve(actorSteamId, out SteamIdCharacterHandle handle, out CharacterHandleFailure _) ||
                    handle == null ||
                    !SteamIdCharacterResolver.TryCaptureActorContext(handle, out CharacterActorContext context, out CharacterHandleFailure _) ||
                    context == null ||
                    !Multiplayer.PeerSessionKeyActorExtensions.TryFromActor(context, out Multiplayer.PeerSessionKey key))
                {
                    return default(Multiplayer.PeerSessionKey);
                }

                return key;
            }
        }

        private bool TryInstallClientActorOperationSession(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            out string failureCode)
        {
            CSteamID ownerBefore = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (expectedOwner == CSteamID.Nil || ownerBefore == CSteamID.Nil)
            {
                failureCode = "actor_session.invalid_host";
                return false;
            }
            if (ownerBefore != expectedOwner)
            {
                failureCode = "actor_session.host_mismatch";
                return false;
            }

            string encodedPublisherSteamId = SteamMatchmaking.GetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyPublisherDataKey);
            string encodedEpoch = SteamMatchmaking.GetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyDataKey);
            CSteamID ownerAfter = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (!ActorOperationSession.TryInstallClientFromOwnerMetadata(
                    lobbyID.m_SteamID,
                    SteamUser.GetSteamID().m_SteamID,
                    ownerBefore.m_SteamID,
                    ownerAfter.m_SteamID,
                    encodedPublisherSteamId,
                    encodedEpoch,
                    out ActorOperationSessionBinding installed,
                    out ActorOperationSessionFailure failure))
            {
                failureCode = ActorOperationSession.GetDiagnosticCode(failure);
                return false;
            }

            // The client's heads store follows this binding: it accepts heads only
            // from the binding's host, and it is released at lobby exit and epoch change.
            Multiplayer.Operations.HostCommandHeadsStore.Begin(
                installed.HostSteamId,
                installed.LocalActorSteamId,
                installed.Epoch,
                message => CoopMod.Logger.LogInfo(message));

            // The client's sender begins after its heads store, for the same session.
            // It is released with the store at lobby exit, epoch change and host departure.
            Multiplayer.Operations.HostCommandClientSender.Begin(
                message => CoopMod.Logger.LogInfo(message));

            failureCode = ActorOperationSession.GetDiagnosticCode(
                ActorOperationSessionFailure.None);
            return true;
        }

        private bool TryValidateActorOperationSession(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            out string failureCode)
        {
            CSteamID ownerBefore = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (expectedOwner == CSteamID.Nil || ownerBefore == CSteamID.Nil)
            {
                failureCode = "actor_session.invalid_host";
                return false;
            }
            if (ownerBefore != expectedOwner)
            {
                failureCode = "actor_session.host_mismatch";
                return false;
            }

            string encodedPublisherSteamId = SteamMatchmaking.GetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyPublisherDataKey);
            string encodedEpoch = SteamMatchmaking.GetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyDataKey);
            CSteamID ownerAfter = SteamMatchmaking.GetLobbyOwner(lobbyID);
            if (ownerAfter == CSteamID.Nil)
            {
                failureCode = "actor_session.unstable_owner";
                return false;
            }
            if (ownerAfter != ownerBefore)
            {
                failureCode = "actor_session.host_mismatch";
                return false;
            }
            if (!ActorOperationSession.TryValidateOwnerMetadata(
                    lobbyID.m_SteamID,
                    SteamUser.GetSteamID().m_SteamID,
                    ownerBefore.m_SteamID,
                    ownerAfter.m_SteamID,
                    encodedPublisherSteamId,
                    encodedEpoch,
                    out ActorOperationSessionBinding _,
                    out ActorOperationSessionFailure failure))
            {
                failureCode = ActorOperationSession.GetDiagnosticCode(failure);
                return false;
            }

            failureCode = ActorOperationSession.GetDiagnosticCode(
                ActorOperationSessionFailure.None);
            return true;
        }

        private void FailCurrentActorOperationSession(string failureCode)
        {
            const string message =
                "The multiplayer session identity is unavailable or changed. " +
                "The lobby was closed to protect campaign and character state.";
            CoopMod.Logger.LogError(
                $"[ActorSession] Closed lobby: {failureCode}");
            bool onlineWasEnabled =
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            LeaveLobby("actor_session_invalid");
            if (onlineWasEnabled)
                OnlineCoopManager.Instance?.DisableOnlineCoop();
            ShowUserDialog(message);
        }

        private void OnAuthorityConfigurationChanged()
        {
            const string message =
                "Shared multiplayer settings changed. The lobby was closed to " +
                "protect campaign state. Your changes were kept; create or join " +
                "a fresh lobby with matching settings.";
            bool onlineWasEnabled =
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            CoopMod.Logger.LogWarning("[LOBBY] " + message);
            LeaveLobby("authority_configuration_changed");
            if (onlineWasEnabled)
                OnlineCoopManager.Instance?.DisableOnlineCoop();
            RejectJoinAttempt(message, leaveLobby: false);
        }

        private static bool IsTransientActorOperationSessionFailure(
            string failureCode)
        {
            return string.Equals(
                       failureCode,
                       "actor_session.invalid_host",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       failureCode,
                       "actor_session.unstable_owner",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       failureCode,
                       "actor_session.missing_publisher",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       failureCode,
                       "actor_session.missing_epoch",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       failureCode,
                       "actor_session.metadata_read_failed",
                       StringComparison.Ordinal) ||
                   string.Equals(
                       failureCode,
                       "peer_compatibility.metadata_unavailable",
                       StringComparison.Ordinal);
        }

        /// <summary>
        /// A confirmed owner/publisher/epoch/role mismatch closes immediately.
        /// Steam may transiently return no owner, lobby metadata, or existing
        /// member compatibility metadata, so those unavailable reads receive a
        /// small bounded retry window instead of invalidating a valid lobby on
        /// one callback or poll.
        /// </summary>
        private bool RetryTransientActorOperationSessionFailure(
            string failureCode)
        {
            if (!IsTransientActorOperationSessionFailure(failureCode))
            {
                FailCurrentActorOperationSession(failureCode);
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (actorOperationSessionTransientRetryPending &&
                now < nextActorOperationSessionValidationAt)
            {
                // LobbyDataUpdate_t may be emitted in bursts for lobby and member
                // metadata. Those callbacks all describe the same unavailable
                // validation window and must not consume several retry attempts.
                return true;
            }

            actorOperationSessionTransientFailureCount++;
            if (actorOperationSessionTransientFailureCount >=
                ActorOperationSessionTransientFailureLimit)
            {
                FailCurrentActorOperationSession(failureCode);
                return false;
            }

            CoopMod.Logger.LogWarning(
                "[LobbyAdmission] Required metadata temporarily unavailable; " +
                $"retry {actorOperationSessionTransientFailureCount}/" +
                $"{ActorOperationSessionTransientFailureLimit} " +
                $"({failureCode})");
            nextActorOperationSessionValidationAt =
                now + ActorOperationSessionValidationInterval;
            actorOperationSessionTransientRetryPending = true;
            return true;
        }

        private void MarkActorOperationSessionValidationSuccessful()
        {
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            nextActorOperationSessionValidationAt =
                Time.realtimeSinceStartup +
                ActorOperationSessionValidationInterval;
        }

        private static void ClearActorOperationSessionLobbyMetadata(
            CSteamID lobbyID)
        {
            if (!SteamManager.Initialized || lobbyID == CSteamID.Nil)
                return;

            CSteamID localActor = SteamUser.GetSteamID();
            if (localActor == CSteamID.Nil ||
                SteamMatchmaking.GetLobbyOwner(lobbyID) != localActor)
            {
                return;
            }

            bool publisherCleared = SteamMatchmaking.SetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyPublisherDataKey,
                string.Empty);
            bool epochCleared = SteamMatchmaking.SetLobbyData(
                lobbyID,
                ActorOperationSession.LobbyDataKey,
                string.Empty);
            if (!publisherCleared || !epochCleared)
            {
                CoopMod.Logger.LogWarning(
                    "[ActorSession] Could not clear all lobby identity metadata; " +
                    "the embedded publisher binding will reject a transferred " +
                    "owner.");
            }
        }

        private void ClearPendingClientLobbyAdmission()
        {
            clientLobbyAdmissionPending = false;
            pendingClientLobbyID = CSteamID.Nil;
            pendingClientLobbyOwner = CSteamID.Nil;
            pendingClientLobbyRoster = null;
        }

        private bool BeginPendingClientLobbyAdmission(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            string failureCode)
        {
            if (!IsTransientActorOperationSessionFailure(failureCode) ||
                lobbyID == CSteamID.Nil)
            {
                return false;
            }

            clientLobbyAdmissionPending = true;
            pendingClientLobbyID = lobbyID;
            pendingClientLobbyOwner = expectedOwner;
            pendingClientLobbyRoster = null;
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            if (!RetryTransientActorOperationSessionFailure(failureCode))
            {
                ClearPendingClientLobbyAdmission();
                return false;
            }

            // LobbyEnter may race propagation of a newly published owner epoch.
            // No reliable transport, peer registry, gameplay transition, or
            // subscriber callback is started until a later read installs it.
            if (!SteamMatchmaking.RequestLobbyData(lobbyID))
            {
                CoopMod.Logger.LogWarning(
                    "[ActorSession] Steam rejected the pending lobby metadata " +
                    "refresh; bounded polling remains active");
            }
            return true;
        }

        private bool BeginPendingClientRosterAdmission(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            FrozenLobbyAdmissionRoster frozenRoster,
            string failureCode)
        {
            if (!IsTransientActorOperationSessionFailure(failureCode) ||
                lobbyID == CSteamID.Nil || expectedOwner == CSteamID.Nil ||
                frozenRoster == null)
            {
                return false;
            }

            clientLobbyAdmissionPending = true;
            pendingClientLobbyID = lobbyID;
            pendingClientLobbyOwner = expectedOwner;
            pendingClientLobbyRoster = frozenRoster;
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            if (!RetryTransientActorOperationSessionFailure(failureCode))
            {
                ClearPendingClientLobbyAdmission();
                return false;
            }

            // Freeze this exact roster for every retry. RequestLobbyData can
            // accelerate propagation, while the bounded poll remains the source
            // of progress if Steam emits no matching callback.
            if (!SteamMatchmaking.RequestLobbyData(lobbyID))
            {
                CoopMod.Logger.LogWarning(
                    "[LobbyAdmission] Steam rejected the pending compatibility " +
                    "metadata refresh; bounded polling remains active");
            }
            return true;
        }

        private bool RetryPendingClientRosterAdmission(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            FrozenLobbyAdmissionRoster frozenRoster,
            string failureCode,
            bool resumingFrozenRoster)
        {
            if (!IsTransientActorOperationSessionFailure(failureCode))
                return false;

            // The first unavailable read starts this admission stage once. Every
            // later read consumes that same counter and retains the same immutable
            // owner/roster binding; it must never reset the timeout window.
            return resumingFrozenRoster
                ? RetryTransientActorOperationSessionFailure(failureCode)
                : BeginPendingClientRosterAdmission(
                    lobbyID,
                    expectedOwner,
                    frozenRoster,
                    failureCode);
        }

        private bool TryResumePendingClientLobbyAdmission()
        {
            if (!clientLobbyAdmissionPending)
                return false;

            CSteamID lobbyID = pendingClientLobbyID;
            CSteamID expectedOwner = pendingClientLobbyOwner;
            FrozenLobbyAdmissionRoster frozenRoster =
                pendingClientLobbyRoster;
            if (!isInLobby || isHost || lobbyID == CSteamID.Nil ||
                currentLobbyID != lobbyID)
            {
                ClearPendingClientLobbyAdmission();
                FailCurrentActorOperationSession(
                    "actor_session.pending_admission_invalid");
                return true;
            }

            if (!TryRequireWaitingLobbyForClientAdmission(
                    expectedOwner,
                    frozenRoster,
                    resumingFrozenRoster: true))
            {
                return true;
            }

            if (frozenRoster != null)
            {
                if (expectedOwner == CSteamID.Nil)
                {
                    ClearPendingClientLobbyAdmission();
                    FailCurrentActorOperationSession(
                        "actor_session.pending_admission_invalid");
                    return true;
                }

                CompleteLobbyAdmission(
                    expectedOwner,
                    SteamUser.GetSteamID(),
                    frozenRoster,
                    resumingFrozenRoster: true);
                return true;
            }

            if (expectedOwner == CSteamID.Nil)
            {
                CSteamID observedOwner =
                    SteamMatchmaking.GetLobbyOwner(lobbyID);
                if (observedOwner == CSteamID.Nil)
                {
                    RetryTransientActorOperationSessionFailure(
                        "actor_session.invalid_host");
                    return true;
                }
                if (observedOwner == SteamUser.GetSteamID())
                {
                    ClearPendingClientLobbyAdmission();
                    FailCurrentActorOperationSession(
                        "actor_session.host_mismatch");
                    return true;
                }

                expectedOwner = observedOwner;
                pendingClientLobbyOwner = observedOwner;
                originalHostID = observedOwner;
            }

            if (!TryInstallClientActorOperationSession(
                    lobbyID,
                    expectedOwner,
                    out string failureCode))
            {
                if (!RetryTransientActorOperationSessionFailure(failureCode))
                    ClearPendingClientLobbyAdmission();
                return true;
            }

            if (!TryRequireWaitingLobbyForClientAdmission(
                    expectedOwner,
                    frozenRoster: null,
                    resumingFrozenRoster: true))
            {
                return true;
            }

            CSteamID localPlayer = SteamUser.GetSteamID();
            ClearPendingClientLobbyAdmission();
            MarkActorOperationSessionValidationSuccessful();
            CompleteLobbyAdmission(expectedOwner, localPlayer);
            return true;
        }

        private static bool TryValidateLobbyMemberCompatibility(
            CSteamID lobbyID,
            CSteamID member,
            out string failureCode)
        {
            if (lobbyID == CSteamID.Nil || member == CSteamID.Nil)
            {
                failureCode = "peer_compatibility.invalid_identity";
                return false;
            }

            string memberVersion = SteamMatchmaking.GetLobbyMemberData(
                lobbyID,
                member,
                LobbyDataModVersion);
            string memberProtocol = SteamMatchmaking.GetLobbyMemberData(
                lobbyID,
                member,
                LobbyDataProtocolRevision);
            string memberGameBuild = SteamMatchmaking.GetLobbyMemberData(
                lobbyID,
                member,
                LobbyDataGameBuild);
            if (string.IsNullOrEmpty(memberVersion) ||
                string.IsNullOrEmpty(memberProtocol) ||
                string.IsNullOrEmpty(memberGameBuild))
            {
                failureCode = "peer_compatibility.metadata_unavailable";
                return false;
            }
            if (!string.Equals(
                    memberVersion.Trim(),
                    PluginInfo.PLUGIN_VERSION ?? string.Empty,
                    StringComparison.Ordinal))
            {
                failureCode = "peer_compatibility.product_mismatch";
                return false;
            }
            if (!string.Equals(
                    memberProtocol.Trim(),
                    CoopProtocol.Revision,
                    StringComparison.Ordinal))
            {
                failureCode = "peer_compatibility.protocol_mismatch";
                return false;
            }
            if (!GameBuildIdentity.IsMatch(memberGameBuild, LocalGameBuildToken))
            {
                failureCode = "peer_compatibility.game_build_mismatch";
                return false;
            }

            failureCode = "peer_compatibility.none";
            return true;
        }

        private bool TryRequireWaitingLobbyForClientAdmission(
            CSteamID expectedOwner,
            FrozenLobbyAdmissionRoster frozenRoster,
            bool resumingFrozenRoster)
        {
            if (isHost)
                return true;

            LobbyJoinStatusReadiness readiness =
                RunningWorldJoinAdmission.Readiness(GetLobbyData("status"));
            if (readiness == LobbyJoinStatusReadiness.Waiting ||
                readiness == LobbyJoinStatusReadiness.Running)
                return true;

            const string statusUnavailable = "actor_session.metadata_read_failed";
            bool retryPending;
            if (frozenRoster != null)
            {
                retryPending = RetryPendingClientRosterAdmission(
                    currentLobbyID,
                    expectedOwner,
                    frozenRoster,
                    statusUnavailable,
                    resumingFrozenRoster && clientLobbyAdmissionPending);
            }
            else if (clientLobbyAdmissionPending)
            {
                retryPending = RetryTransientActorOperationSessionFailure(
                    statusUnavailable);
            }
            else
            {
                retryPending = BeginPendingClientLobbyAdmission(
                    currentLobbyID,
                    expectedOwner,
                    statusUnavailable);
            }

            if (retryPending || !isInLobby)
                return false;

            RejectJoinAttempt(
                "Cannot join: the lobby's waiting state could not be verified. " +
                "Please retry.",
                leaveLobby: true);
            return false;
        }

        private bool TryValidateWaitingLobbyStatus(out string failureCode)
        {
            LobbyJoinStatusReadiness readiness =
                RunningWorldJoinAdmission.Readiness(GetLobbyData("status"));
            if (readiness == LobbyJoinStatusReadiness.Waiting ||
                readiness == LobbyJoinStatusReadiness.Running)
            {
                failureCode = "actor_session.none";
                return true;
            }

            failureCode = "actor_session.metadata_read_failed";
            return false;
        }

        private bool RevalidateClientLobbyAdmissionBeforePublication(
            CSteamID expectedOwner,
            FrozenLobbyAdmissionRoster frozenRoster)
        {
            if (isHost)
                return true;

            CSteamID observedOwner =
                SteamMatchmaking.GetLobbyOwner(currentLobbyID);
            if (observedOwner != expectedOwner || expectedOwner == CSteamID.Nil)
            {
                RejectJoinAttempt(
                    "Cannot join: the lobby owner changed during admission.",
                    leaveLobby: true);
                return false;
            }

            if (!TryValidateActorOperationSession(
                    currentLobbyID,
                    expectedOwner,
                    out string failureCode) ||
                !TryMatchFrozenClientLobbyAdmissionRoster(
                    currentLobbyID,
                    frozenRoster,
                    out failureCode))
            {
                CoopMod.Logger.LogWarning(
                    "[ActorSession] Final client admission revalidation failed: " +
                    failureCode);
                RejectJoinAttempt(
                    "Cannot join: the lobby session or member roster changed " +
                    "during admission.",
                    leaveLobby: true);
                return false;
            }

            return TryRequireWaitingLobbyForClientAdmission(
                expectedOwner,
                frozenRoster,
                resumingFrozenRoster: false);
        }

        private static bool TryFreezeClientLobbyAdmissionRoster(
            CSteamID lobbyID,
            CSteamID localActor,
            CSteamID expectedOwner,
            out FrozenLobbyAdmissionRoster frozenRoster,
            out string failureCode)
        {
            frozenRoster = null;
            if (!TryCaptureLobbyRoster(lobbyID, out HashSet<ulong> initial) ||
                !TryCaptureLobbyRoster(lobbyID, out HashSet<ulong> confirmed))
            {
                failureCode = "actor_session.unstable_roster";
                return false;
            }
            if (!FrozenLobbyAdmissionRoster.TryCreate(
                    initial,
                    confirmed,
                    localActor.m_SteamID,
                    expectedOwner.m_SteamID,
                    out frozenRoster,
                    out FrozenLobbyAdmissionRosterFailure rosterFailure))
            {
                failureCode = GetLobbyAdmissionRosterFailureCode(
                    rosterFailure,
                    frozenSnapshotExists: false);
                return false;
            }

            failureCode = "actor_session.none";
            return true;
        }

        private static bool TryMatchFrozenClientLobbyAdmissionRoster(
            CSteamID lobbyID,
            FrozenLobbyAdmissionRoster frozenRoster,
            out string failureCode)
        {
            if (frozenRoster == null ||
                !TryCaptureLobbyRoster(lobbyID, out HashSet<ulong> current))
            {
                failureCode = "actor_session.roster_changed";
                return false;
            }
            if (!frozenRoster.Matches(
                    current,
                    out FrozenLobbyAdmissionRosterFailure rosterFailure))
            {
                failureCode = GetLobbyAdmissionRosterFailureCode(
                    rosterFailure,
                    frozenSnapshotExists: true);
                return false;
            }

            failureCode = "actor_session.none";
            return true;
        }

        private static string GetLobbyAdmissionRosterFailureCode(
            FrozenLobbyAdmissionRosterFailure failure,
            bool frozenSnapshotExists)
        {
            if (failure == FrozenLobbyAdmissionRosterFailure.CapacityExceeded)
                return "actor_session.roster_capacity";
            if (failure == FrozenLobbyAdmissionRosterFailure.InvalidIdentity ||
                failure ==
                    FrozenLobbyAdmissionRosterFailure.RequiredMemberMissing)
            {
                return "actor_session.invalid_client_roster";
            }

            return frozenSnapshotExists
                ? "actor_session.roster_changed"
                : "actor_session.unstable_roster";
        }

        private bool TryAdmitExistingClientLobbyMembers(
            CSteamID lobbyID,
            CSteamID expectedOwner,
            FrozenLobbyAdmissionRoster frozenRoster,
            out string failureCode)
        {
            CSteamID localActor = SteamUser.GetSteamID();
            if (!isInLobby || isHost || lobbyID == CSteamID.Nil ||
                currentLobbyID != lobbyID || localActor == CSteamID.Nil ||
                expectedOwner == CSteamID.Nil || expectedOwner == localActor ||
                frozenRoster == null)
            {
                failureCode = "actor_session.invalid_client_roster";
                return false;
            }

            // Bind roster admission to the already-installed owner/epoch before
            // minting any remote character handles. Every phase must still match
            // the two-snapshot roster frozen by CompleteLobbyAdmission.
            if (!TryValidateActorOperationSession(
                    lobbyID,
                    expectedOwner,
                    out failureCode))
            {
                return false;
            }
            if (!TryMatchFrozenClientLobbyAdmissionRoster(
                    lobbyID,
                    frozenRoster,
                    out failureCode))
            {
                return false;
            }
            if (!TryValidateWaitingLobbyStatus(out failureCode))
                return false;

            var compatibleMembers = new List<CSteamID>();
            ulong[] frozenMembers = frozenRoster.CopyMemberSteamIds();
            for (int memberIndex = 0;
                 memberIndex < frozenMembers.Length;
                 memberIndex++)
            {
                ulong memberValue = frozenMembers[memberIndex];
                if (memberValue == localActor.m_SteamID)
                    continue;

                CSteamID member = new CSteamID(memberValue);
                if (!TryValidateLobbyMemberCompatibility(
                        lobbyID,
                        member,
                        out failureCode))
                {
                    return false;
                }
                compatibleMembers.Add(member);
            }

            // Do not mint a character handle until every member in the stable
            // snapshot has exact product/protocol evidence and the owner-authored
            // epoch is still the one we installed. A minted registry handle is
            // globally resolvable structural identity, not private authorization;
            // compatibility membership and OnPeerEnteredLobby remain withheld.
            if (!TryValidateActorOperationSession(
                    lobbyID,
                    expectedOwner,
                    out failureCode))
            {
                return false;
            }
            if (!TryMatchFrozenClientLobbyAdmissionRoster(
                    lobbyID,
                    frozenRoster,
                    out failureCode))
            {
                return false;
            }
            for (int i = 0; i < compatibleMembers.Count; i++)
            {
                if (!TryValidateLobbyMemberCompatibility(
                        lobbyID,
                        compatibleMembers[i],
                        out failureCode))
                {
                    return false;
                }
            }

            for (int i = 0; i < compatibleMembers.Count; i++)
            {
                CSteamID member = compatibleMembers[i];
                bool alreadyAdmitted = SteamIdCharacterResolver.TryResolve(
                    member,
                    out SteamIdCharacterHandle _,
                    out CharacterHandleFailure _);
                if (!alreadyAdmitted &&
                    !SteamIdCharacterResolver.TryAdmit(
                        member,
                        out SteamIdCharacterHandle _,
                        out CharacterHandleFailure handleFailure))
                {
                    failureCode =
                        $"character_handle.roster_admission.{handleFailure}";
                    return false;
                }
            }

            if (!TryValidateWaitingLobbyStatus(out failureCode))
                return false;

            // Commit only after the prepared handles still belong to the exact
            // owner/epoch, roster, and compatibility snapshot. Until this point
            // no remote peer is application-compatible or reliable-transport
            // eligible.
            if (!TryValidateActorOperationSession(
                    lobbyID,
                    expectedOwner,
                    out failureCode))
            {
                return false;
            }
            if (!TryMatchFrozenClientLobbyAdmissionRoster(
                    lobbyID,
                    frozenRoster,
                    out failureCode))
            {
                return false;
            }
            for (int i = 0; i < compatibleMembers.Count; i++)
            {
                if (!TryValidateLobbyMemberCompatibility(
                        lobbyID,
                        compatibleMembers[i],
                        out failureCode))
                {
                    return false;
                }
            }

            if (!TryValidateWaitingLobbyStatus(out failureCode))
                return false;

            // Publish the already-validated batch only after the final checks.
            // A later publication failure is rejected by the caller through the
            // normal lobby teardown, which revokes every prepared handle.
            try
            {
                for (int i = 0; i < compatibleMembers.Count; i++)
                {
                    validatedMemberCompatibility.Add(
                        compatibleMembers[i].m_SteamID);
                }
                // Publish every prepared member. Structural registry admission is
                // intentionally separate from compatibility membership and
                // OnPeerEnteredLobby, so an already-minted handle must not make
                // this commit omit that peer.
                for (int i = 0; i < compatibleMembers.Count; i++)
                {
                    SteamP2PManager.Instance.OnPeerEnteredLobby(
                        compatibleMembers[i]);
                    if (!TryValidateWaitingLobbyStatus(out failureCode))
                        return false;
                    SteamP2PManager.Instance.MarkLobbyPeerAdmissionCompleted(
                        compatibleMembers[i]);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError(
                    "[CharacterHandle] Existing roster publication failed: " +
                    ex.Message);
                failureCode = "actor_session.roster_publish_failed";
                return false;
            }

            failureCode = ActorOperationSession.GetDiagnosticCode(
                ActorOperationSessionFailure.None);
            return true;
        }

        private static bool TryCaptureLobbyRoster(
            CSteamID lobbyID,
            out HashSet<ulong> roster)
        {
            roster = new HashSet<ulong>();
            if (lobbyID == CSteamID.Nil)
                return false;

            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            if (memberCount <= 0)
                return false;

            for (int i = 0; i < memberCount; i++)
            {
                CSteamID member =
                    SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (member == CSteamID.Nil ||
                    !roster.Add(member.m_SteamID))
                {
                    roster.Clear();
                    return false;
                }
            }

            return roster.Count == memberCount;
        }

        // ===== Steam Callback Handlers =====

        private bool InitializeReliableTransport(CSteamID lobbyID)
        {
            if (lobbyID == CSteamID.Nil)
                return false;

            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (p2p?.Reliable == null)
                return false;

            if (reliableTransportLobbyID != lobbyID)
            {
                if (!p2p.BeginLobbySession(lobbyID))
                    return false;
                reliableTransportLobbyID = lobbyID;
            }

            // Publish the session nonce before capability so peers never observe v2 support
            // without the nonce required to authenticate its handshake.
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                LobbyDataModVersion,
                PluginInfo.PLUGIN_VERSION ?? string.Empty);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                LobbyDataProtocolRevision,
                CoopProtocol.Revision);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                LobbyDataGameBuild,
                LocalGameBuildToken);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                LobbyDataAuthorityConfig,
                LocalAuthorityConfigToken);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                ReliableTransport.LegacyCapabilityKey,
                string.Empty);
            // Debug/ForceNativeReliableRoute, before the capability: a peer that
            // sees the capability also sees whether this player has the setting on.
            // A player without it publishes nothing, as before.
            if (p2p.Reliable.ForcesNativeRoute)
                SteamMatchmaking.SetLobbyMemberData(
                    lobbyID,
                    ReliableTransport.ForceNativeKey,
                    ReliableTransport.ForceNativeValue);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                ReliableTransport.NonceKey,
                p2p.Reliable.LocalNonceValue);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                ReliableTransport.CapabilityKey,
                ReliableTransport.CapabilityValue);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                Multiplayer.SpawnSync.BuildingPreviewCapabilityKey,
                Multiplayer.SpawnSync.BuildingPreviewCapabilityValue);
            SteamMatchmaking.SetLobbyMemberData(
                lobbyID,
                Multiplayer.InventorySync.PersonalUseCapabilityKey,
                Multiplayer.InventorySync.PersonalUseCapabilityValue);

            // Existing peers are added only by stable-roster admission after
            // their exact member product/protocol metadata has been checked.
            // Future peers follow the same validation path from LobbyChatUpdate.
            return true;
        }

        private void OnLobbyCreated(LobbyCreated_t callback)
        {
            CoopMod.Logger.LogInfo("[LOBBY] ========== OnLobbyCreated CALLBACK ==========");
            CoopMod.Logger.LogInfo($"[LOBBY] Result: {callback.m_eResult}");
            CoopMod.Logger.LogInfo($"[LOBBY] Lobby ID: {callback.m_ulSteamIDLobby}");
            
            if (callback.m_eResult != EResult.k_EResultOK)
            {
                CoopMod.Logger.LogError($"[LOBBY] ✗ Failed to create lobby! Result: {callback.m_eResult}");
                PostChatMessage($"[System] Failed to create Steam lobby: {callback.m_eResult}");
                return;
            }

            currentLobbyID = new CSteamID(callback.m_ulSteamIDLobby);
            isInLobby = true;
            isHost = true;
            pendingMemberCompatibilityChecks.Clear();
            validatedMemberCompatibility.Clear();
            deferredRunningLobbyMembers.Clear();
            CancelPendingClientLobbyOpen();

            if (!TryCreateAndAdvertiseActorOperationSession(
                    currentLobbyID,
                    out string actorSessionFailure))
            {
                const string error =
                    "Could not establish the authoritative multiplayer session.";
                CoopMod.Logger.LogError(
                    $"[ActorSession] Host setup failed: {actorSessionFailure}");
                LeaveLobby("actor_session_setup_failed");
                ShowUserDialog(error);
                return;
            }

            if (!InitializeReliableTransport(currentLobbyID))
            {
                const string error =
                    "Could not establish the Steam-ID character session.";
                CoopMod.Logger.LogError("[LOBBY] " + error);
                LeaveLobby("character_scope_failed");
                ShowUserDialog(error);
                return;
            }

            CoopMod.Logger.LogInfo($"[LOBBY] ✓ Successfully created lobby: {currentLobbyID}");
            CoopMod.Logger.LogInfo("[LOBBY] You are the HOST!");
            CoopMod.Logger.LogInfo($"[LOBBY] isInLobby = {isInLobby}, isHost = {isHost}");

            // Set some default lobby data. The shared configuration is snapshotted
            // here for the whole session. A later shared-setting edit closes it
            // rather than running with an obsolete advertised identity.
            if (!AuthorityConfigSnapshot.TryBeginSession(OnAuthorityConfigurationChanged))
            {
                LeaveLobby("authority_configuration_unavailable");
                ShowUserDialog("Cannot host: shared session settings are unavailable.");
                return;
            }
            SetLobbyData("game", "Graveyard Keeper");
            SetLobbyData("mod", PluginInfo.PLUGIN_DISPLAY_NAME);
            SetLobbyData(LobbyDataModVersion, PluginInfo.PLUGIN_VERSION);
            SetLobbyData(LobbyDataProtocolRevision, CoopProtocol.Revision);
            SetLobbyData(LobbyDataGameBuild, LocalGameBuildToken);
            SetLobbyData(LobbyDataAuthorityConfig, LocalAuthorityConfigToken);
            SetLobbyData("host_name", SteamFriends.GetPersonaName());
            SetLobbyData("max_players", ModConfig.MaxPlayers.Value.ToString());
            SetLobbyData("visibility", currentSessionVisibility.ToString());
            SetLobbyData("status", LobbyStatusInLobby);
            SetLobbyData(LobbyDataDLC, ModConfig.GetDLCRequirementsString());
            SessionLogContext.BeginHostLobby(currentLobbyID);
            RefreshLanAdvertisement();

            // Publish joinable presence only after compatibility metadata exists.
            SteamJoinFlow.SetHosting(SteamUser.GetSteamID(), AllowsRichPresenceJoin);

            // Notify via chat
            PostChatMessage("[System] Steam lobby created successfully! You can now invite friends.");
        }

        private void OnLobbyEnter(LobbyEnter_t callback)
        {
            SteamFrameCache.InvalidateMembers();
            CoopMod.Logger.LogInfo("[LOBBY] ========== OnLobbyEnter CALLBACK ==========");
            CoopMod.Logger.LogInfo($"[LOBBY] Lobby ID: {callback.m_ulSteamIDLobby}");
            CoopMod.Logger.LogInfo($"[LOBBY] Chat Room Enter Response: {callback.m_EChatRoomEnterResponse}");
            CoopMod.Logger.LogInfo($"[LOBBY] Permissions: {callback.m_rgfChatPermissions}");
            CoopMod.Logger.LogInfo($"[LOBBY] Locked: {callback.m_bLocked}");

            isJoining = false; // Always clear - the async join attempt is resolved

            // Response 1 = success, anything else = failure
            if (callback.m_EChatRoomEnterResponse != 1)
            {
                CoopMod.Logger.LogError($"[LOBBY] ✗ Failed to enter lobby! Response: {callback.m_EChatRoomEnterResponse}");
                PostChatMessage($"[System] Failed to join lobby (error {callback.m_EChatRoomEnterResponse})");
                return;
            }

            currentLobbyID = new CSteamID(callback.m_ulSteamIDLobby);
            isInLobby = true;

            // Check if we're the host
            CSteamID owner = GetLobbyOwner();
            CSteamID localPlayer = SteamUser.GetSteamID();
            isHost = (owner == localPlayer);
            originalHostID = owner; // Store for later host-left detection
            pendingMemberCompatibilityChecks.Clear();
            validatedMemberCompatibility.Clear();
            deferredRunningLobbyMembers.Clear();
            ClearPendingClientLobbyAdmission();
            CancelPendingClientLobbyOpen();
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            nextActorOperationSessionValidationAt = 0f;

            string declaredVisibility = GetLobbyData("visibility");
            if (!isHost &&
                owner != CSteamID.Nil &&
                string.Equals(
                    declaredVisibility,
                    ModConfig.SessionVisibility.Friends.ToString(),
                    StringComparison.OrdinalIgnoreCase) &&
                !IsImmediateSteamFriend(owner))
            {
                const string rejection =
                    "Cannot join: this lobby is restricted to the host's Steam friends.";
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Rejecting Friends lobby {currentLobbyID}: " +
                    $"owner {owner} is not an immediate Steam friend");
                RejectJoinAttempt(rejection, leaveLobby: true);
                return;
            }

            if (!isHost &&
                !TryRequireWaitingLobbyForClientAdmission(
                    owner,
                    frozenRoster: null,
                    resumingFrozenRoster: false))
            {
                return;
            }

            if (!isHost)
            {
                string hostVersion = GetLobbyData(LobbyDataModVersion);
                string hostProtocol = GetLobbyData(LobbyDataProtocolRevision);
                string hostGameBuild = GetLobbyData(LobbyDataGameBuild);
                string hostAuthorityConfig = GetLobbyData(LobbyDataAuthorityConfig);
                if (!TryValidateHostCompatibility(
                        hostVersion,
                        hostProtocol,
                        hostGameBuild,
                        hostAuthorityConfig,
                        out string compatibilityRejectMessage))
                {
                    CoopMod.Logger.LogWarning(
                        $"[LOBBY] Compatibility check failed for lobby " +
                        $"{currentLobbyID}: " +
                        compatibilityRejectMessage.Replace('\n', ' '));
                    RejectJoinAttempt(compatibilityRejectMessage, leaveLobby: true);
                    return;
                }

                // The host's settings are the session's settings. Bind them
                // before any shared behaviour reads a local ModConfig value.
                if (!SessionAuthorityConfig.TryBindHost(hostAuthorityConfig,
                        out string authorityBindError))
                {
                    CoopMod.Logger.LogWarning(
                        $"[LOBBY] Refusing lobby {currentLobbyID}: " +
                        authorityBindError.Replace('\n', ' '));
                    RejectJoinAttempt(authorityBindError, leaveLobby: true);
                    return;
                }
            }

            string actorSessionFailure;
            bool actorSessionReady = isHost
                ? TryValidateActorOperationSession(
                    currentLobbyID,
                    owner,
                    out actorSessionFailure)
                : TryInstallClientActorOperationSession(
                    currentLobbyID,
                    owner,
                    out actorSessionFailure);
            if (!actorSessionReady)
            {
                CoopMod.Logger.LogWarning(
                    $"[ActorSession] Lobby admission failed: " +
                    actorSessionFailure);
                if (!isHost &&
                    BeginPendingClientLobbyAdmission(
                        currentLobbyID,
                        owner,
                        actorSessionFailure))
                {
                    return;
                }
                RejectJoinAttempt(
                    "Cannot join: the host's authoritative multiplayer " +
                    "session metadata is unavailable or invalid.",
                    leaveLobby: true);
                return;
            }

            if (!TryRequireWaitingLobbyForClientAdmission(
                    owner,
                    frozenRoster: null,
                    resumingFrozenRoster: false))
            {
                return;
            }

            MarkActorOperationSessionValidationSuccessful();
            CompleteLobbyAdmission(owner, localPlayer);
        }

        private void CompleteLobbyAdmission(
            CSteamID owner,
            CSteamID localPlayer,
            FrozenLobbyAdmissionRoster frozenRoster = null,
            bool resumingFrozenRoster = false)
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil ||
                owner == CSteamID.Nil || localPlayer == CSteamID.Nil ||
                SteamUser.GetSteamID() != localPlayer)
            {
                RejectJoinAttempt(
                    "Cannot join: the lobby admission identity is invalid.",
                    leaveLobby: true);
                return;
            }

            CSteamID observedOwner =
                SteamMatchmaking.GetLobbyOwner(currentLobbyID);
            if (observedOwner == CSteamID.Nil)
            {
                if (frozenRoster != null &&
                    RetryPendingClientRosterAdmission(
                        currentLobbyID,
                        owner,
                        frozenRoster,
                        "actor_session.invalid_host",
                        resumingFrozenRoster))
                {
                    return;
                }
                if (!isInLobby)
                    return;

                RejectJoinAttempt(
                    "Cannot join: the lobby owner is unavailable during " +
                    "admission.",
                    leaveLobby: true);
                return;
            }
            if (observedOwner != owner)
            {
                RejectJoinAttempt(
                    "Cannot join: the lobby owner changed during admission.",
                    leaveLobby: true);
                return;
            }

            if (!TryRequireWaitingLobbyForClientAdmission(
                    owner,
                    frozenRoster,
                    resumingFrozenRoster))
            {
                return;
            }

            if (!isHost)
            {
                string declaredVisibility = GetLobbyData("visibility");
                if (string.Equals(
                        declaredVisibility,
                        ModConfig.SessionVisibility.Friends.ToString(),
                        StringComparison.OrdinalIgnoreCase) &&
                    !IsImmediateSteamFriend(owner))
                {
                    RejectJoinAttempt(
                        "Cannot join: this lobby is restricted to the host's " +
                        "Steam friends.",
                        leaveLobby: true);
                    return;
                }

                string hostAuthorityConfig = GetLobbyData(LobbyDataAuthorityConfig);
                if (!TryValidateHostCompatibility(
                        GetLobbyData(LobbyDataModVersion),
                        GetLobbyData(LobbyDataProtocolRevision),
                        GetLobbyData(LobbyDataGameBuild),
                        hostAuthorityConfig,
                        out string compatibilityRejectMessage))
                {
                    RejectJoinAttempt(
                        compatibilityRejectMessage,
                        leaveLobby: true);
                    return;
                }

                if (!SessionAuthorityConfig.TryBindHost(hostAuthorityConfig,
                        out string authorityBindError))
                {
                    RejectJoinAttempt(authorityBindError, leaveLobby: true);
                    return;
                }

                string hostDLC = GetLobbyData(LobbyDataDLC);
                if (!TryValidateDLCRequirements(
                        hostDLC,
                        out string dlcRejectMessage))
                {
                    CoopMod.Logger.LogWarning(
                        $"[LOBBY] DLC compatibility check failed: " +
                        dlcRejectMessage);
                    RejectJoinAttempt(dlcRejectMessage, leaveLobby: true);
                    return;
                }

                if (!TryRequireWaitingLobbyForClientAdmission(
                        owner,
                        frozenRoster,
                        resumingFrozenRoster))
                {
                    return;
                }
            }

            if (!isHost)
            {
                if (resumingFrozenRoster && frozenRoster == null)
                {
                    RejectJoinAttempt(
                        "Cannot join: the frozen lobby roster is unavailable.",
                        leaveLobby: true);
                    return;
                }
                if (frozenRoster == null &&
                    !TryFreezeClientLobbyAdmissionRoster(
                        currentLobbyID,
                        localPlayer,
                        owner,
                        out frozenRoster,
                        out string rosterFreezeFailure))
                {
                    CoopMod.Logger.LogError(
                        "[CharacterHandle] Could not freeze the existing lobby " +
                        $"roster: {rosterFreezeFailure}");
                    RejectJoinAttempt(
                        "Could not establish the lobby's Steam-ID character " +
                        $"session ({rosterFreezeFailure}).",
                        leaveLobby: true);
                    return;
                }

                if (!TryRequireWaitingLobbyForClientAdmission(
                        owner,
                        frozenRoster,
                        resumingFrozenRoster))
                {
                    return;
                }
            }

            if (!InitializeReliableTransport(currentLobbyID))
            {
                RejectJoinAttempt(
                    "Could not establish the Steam-ID character session.",
                    leaveLobby: true);
                return;
            }

            if (!TryRequireWaitingLobbyForClientAdmission(
                    owner,
                    frozenRoster,
                    resumingFrozenRoster))
            {
                return;
            }

            if (!isHost)
            {
                // LobbyEnter supplies the complete current roster. Prepare every
                // authenticated existing handle and publish the peer batch only
                // after exact owner/epoch/roster revalidation succeeds.
                if (!TryAdmitExistingClientLobbyMembers(
                        currentLobbyID,
                        owner,
                        frozenRoster,
                        out string rosterFailure))
                {
                    if (IsTransientActorOperationSessionFailure(rosterFailure))
                    {
                        CoopMod.Logger.LogWarning(
                            "[CharacterHandle] Existing lobby admission evidence " +
                            "is temporarily unavailable; retaining the exact " +
                            "owner and frozen roster for a bounded retry");
                        bool retryPending = RetryPendingClientRosterAdmission(
                            currentLobbyID,
                            owner,
                            frozenRoster,
                            rosterFailure,
                            resumingFrozenRoster);
                        if (retryPending || !isInLobby)
                            return;
                    }

                    CoopMod.Logger.LogError(
                        "[CharacterHandle] Existing lobby roster admission " +
                        $"failed: {rosterFailure}");
                    RejectJoinAttempt(
                        "Could not establish the lobby's Steam-ID character " +
                        $"session ({rosterFailure}).",
                        leaveLobby: true);
                    return;
                }

                if (!RevalidateClientLobbyAdmissionBeforePublication(
                        owner,
                        frozenRoster))
                {
                    return;
                }

                if (!TryRequireWaitingLobbyForClientAdmission(
                        owner,
                        frozenRoster,
                        resumingFrozenRoster))
                {
                    return;
                }

                if (resumingFrozenRoster)
                {
                    ClearPendingClientLobbyAdmission();
                    MarkActorOperationSessionValidationSuccessful();
                }

                // Confirm our product and protocol over native Steam reliable
                // only after the existing peer batch has committed. No subscriber
                // can send save, transfer, or gameplay traffic before this point.
                SteamP2PManager.Instance.SendCompatibilityHello(owner);

                if (!RevalidateClientLobbyAdmissionBeforePublication(
                        owner,
                        frozenRoster))
                {
                    return;
                }
            }

            int memberCount = GetLobbyMemberCount();
            
            CoopMod.Logger.LogInfo($"[LOBBY] ✓ Entered lobby: {currentLobbyID}");
            CoopMod.Logger.LogInfo($"[LOBBY] Owner Steam ID: {owner}");
            CoopMod.Logger.LogInfo($"[LOBBY] Local Steam ID: {localPlayer}");
            CoopMod.Logger.LogInfo($"[LOBBY] Members in lobby: {memberCount}");
            CoopMod.Logger.LogInfo($"[LOBBY] You are {(isHost ? "the HOST" : "a CLIENT")}");

            // Get lobby info
            string gameName = GetLobbyData("game");
            string modVersion = GetLobbyData("mod");
            string lobbyStatus = GetLobbyData("status");
            if (!string.IsNullOrEmpty(gameName))
            {
                CoopMod.Logger.LogInfo($"Lobby game: {gameName}");
            }
            if (!string.IsNullOrEmpty(modVersion))
            {
                CoopMod.Logger.LogInfo($"Lobby mod: {modVersion}");
            }
            CoopMod.Logger.LogInfo($"Lobby status: {(string.IsNullOrEmpty(lobbyStatus) ? "(empty)" : lobbyStatus)}");

            if (!isHost &&
                !TryRequireWaitingLobbyForClientAdmission(
                    owner,
                    frozenRoster,
                    resumingFrozenRoster: false))
            {
                return;
            }

            // If we're a client (not host), we need to transition to the LobbyGUI
            if (!isHost)
            {
                SessionLogContext.BeginJoinedLobby(currentLobbyID, owner);

                // Get the host's name for display
                string hostName = SteamFriends.GetFriendPersonaName(owner);
                CoopMod.Logger.LogInfo($"[LOBBY] Host name: {hostName}");
                
                // Set Rich Presence for Steam overlay "Join Game"
                SteamJoinFlow.SetInGame(hostName);

                if (!TryRequireWaitingLobbyForClientAdmission(
                        owner,
                        frozenRoster,
                        resumingFrozenRoster: false))
                {
                    return;
                }

                // Start the host's save list transfer while this peer is still
                // on the join screen. Publishing the lobby only after the list
                // arrives means the client never renders an empty save panel.
                if (ShouldWaitForHostSaveList(GetLobbyData("status")))
                {
                    HostSaveListSync.BeginClientJoin(currentLobbyID);
                    BeginPendingClientLobbyOpen(owner, hostName, frozenRoster,
                        resumingFrozenRoster);
                    ServerBrowserGUI.Instance?.ShowHostSaveListWaitStatus(hostName);
                    CoopMod.Logger.LogInfo(
                        "[LOBBY] Client admitted; holding the join screen until " +
                        "the host's save list arrives");
                    return;
                }

                PublishClientLobbyAfterJoin(hostName);
                return;
            }

            SessionLogContext.BeginJoinedLobby(currentLobbyID, owner);

            // Notify subscribers only after the lobby is accepted. This prevents
            // side effects like host-save requests from incompatible DLC clients.
            try { OnLobbyJoined?.Invoke(currentLobbyID); }
            catch (Exception ex) { CoopMod.Logger.LogWarning($"[LOBBY] OnLobbyJoined handler threw: {ex.Message}"); }

            PostChatMessage($"[System] You are hosting the lobby ({memberCount} players)");
        }

        private void OnJoinRequest(GameLobbyJoinRequested_t callback)
        {
            CoopMod.Logger.LogInfo("[INVITE] ========== OnJoinRequest CALLBACK (Steam Overlay) ==========");
            CoopMod.Logger.LogInfo($"[INVITE] Lobby ID: {callback.m_steamIDLobby}");
            CoopMod.Logger.LogInfo($"[INVITE] From Friend: {callback.m_steamIDFriend}");
            
            string friendName = SteamFriends.GetFriendPersonaName(callback.m_steamIDFriend);
            CoopMod.Logger.LogInfo($"[INVITE] Friend Name: {friendName}");
            CoopMod.Logger.LogInfo("[INVITE] This callback means user clicked Steam overlay invite!");

            if (isInLobby && currentLobbyID == callback.m_steamIDLobby)
            {
                CoopMod.Logger.LogInfo("[INVITE] Already in that lobby; ignoring the join request");
                return;
            }

            pendingInviteLobbyID = callback.m_steamIDLobby;
            pendingInviteFriendName = friendName;
            pendingInviteCompatibilityDeadline =
                Time.realtimeSinceStartup + InviteCompatibilityLookupTimeout;
            pendingInviteWaitsForJoinScreen = MustInviteWaitForJoinScreen();
            if (pendingInviteWaitsForJoinScreen)
            {
                CoopMod.Logger.LogInfo(
                    "[INVITE] Holding the invite until the Join Game screen opens: " +
                    "this player is in a lobby");
                ShowInviteHeldNotice(friendName);
                return;
            }

            // Cached metadata may already be sufficient. Otherwise ask Steam for
            // the lobby data and defer Gerry until compatibility is known.
            if (TryPresentPendingInvite(allowMissingMetadata: false))
                return;

            if (!SteamMatchmaking.RequestLobbyData(callback.m_steamIDLobby))
            {
                CoopMod.Logger.LogWarning(
                    "[INVITE] Steam rejected the compatibility metadata request");
                TryPresentPendingInvite(allowMissingMetadata: true);
            }
        }

        // Set once the game's main menu has opened (MainMenuInviteReadinessPatch). The join screen
        // and the menu screens that hide the main menu are built from then on.
        private static bool mainMenuShown;

        /// <summary>Called when the game's main menu opens.</summary>
        internal static void NoteMainMenuShown() => mainMenuShown = true;

        /// <summary>
        /// Whether an invite can be shown now: no loading screen is up, and a game is running or the
        /// game's main menu has opened at least once. Before that (the preloader) the game's input
        /// and menu screens are not set up, so building or opening the join screen throws and the
        /// invite was lost. A held invite is shown once this holds. Contributed by IXANOR (public
        /// fork pull request 25).
        /// </summary>
        internal static bool IsInviteUiReady()
        {
            GUIElements gui = GUIElements.me;
            if (gui == null || LoadingGUI.is_shown)
                return false;
            if (MainGame.game_started)
                return true;
            if (!mainMenuShown && gui.main_menu != null && gui.main_menu.is_shown)
                mainMenuShown = true;
            return mainMenuShown;
        }

        /// <summary>
        /// Whether an invite arriving now has to wait for the Join Game screen (public fork issue
        /// 23): this player is in a lobby, on its screen or in a running co-op game, or is joining
        /// one. Opening the join screen over it broke both screens, and accepting could only fail.
        /// </summary>
        internal static bool MustInviteWaitForJoinScreen()
        {
            SteamLobbyManager lobby = Instance;
            return lobby != null &&
                (lobby.isInLobby || lobby.isJoining || lobby.clientLobbyAdmissionPending ||
                 lobby.pendingLobbyJoin != null);
        }

        /// <summary>
        /// Whether a held invite can be shown now: the Join Game screen is open and no lobby is in
        /// the way.
        /// </summary>
        internal static bool IsJoinScreenReadyForHeldInvite()
        {
            if (MustInviteWaitForJoinScreen() || !IsInviteUiReady())
                return false;
            JoinGameGUI joinScreen = JoinGameGUI.Instance;
            return joinScreen != null && joinScreen.is_shown;
        }

        /// <summary>Whether Steam's own copy of an invite to this lobby is waiting here.</summary>
        internal bool HasPendingInviteFor(CSteamID lobbyId) =>
            lobbyId != CSteamID.Nil && pendingInviteLobbyID == lobbyId;

        /// <summary>
        /// Tells this player (only) that an invite is waiting for the Join Game screen. The line
        /// stays out of the chat history, which the host sends to players who join later.
        /// </summary>
        internal static void ShowInviteHeldNotice(string inviterName)
        {
            string name = string.IsNullOrEmpty(inviterName) ? "A friend" : inviterName;
            ChatManager.ShowLocalNotice(
                $"[System] {name} invited you to their game. " +
                "Leave this one and open Join Game to answer.");
        }

        private bool TryPresentPendingInvite(bool allowMissingMetadata)
        {
            if (pendingInviteLobbyID == CSteamID.Nil)
                return false;

            // Held, not dropped, until the join screen can be built.
            if (!IsInviteUiReady())
                return false;
            // An invite held while this player was in a lobby opens only on the Join Game screen.
            if (pendingInviteWaitsForJoinScreen && !IsJoinScreenReadyForHeldInvite())
                return false;

            string hostVersion = SteamMatchmaking.GetLobbyData(
                pendingInviteLobbyID,
                LobbyDataModVersion);
            string hostProtocol = SteamMatchmaking.GetLobbyData(
                pendingInviteLobbyID,
                LobbyDataProtocolRevision);
            string hostGameBuild = SteamMatchmaking.GetLobbyData(
                pendingInviteLobbyID,
                LobbyDataGameBuild);
            string hostAuthorityConfig = SteamMatchmaking.GetLobbyData(
                pendingInviteLobbyID,
                LobbyDataAuthorityConfig);
            string localVersion = PluginInfo.PLUGIN_VERSION ?? string.Empty;
            bool productKnown = !string.IsNullOrEmpty(hostVersion);
            bool productMatches = productKnown && string.Equals(
                hostVersion.Trim(),
                localVersion,
                StringComparison.Ordinal);

            // A known product mismatch is enough to reject immediately. Matching
            // products still need the independent protocol, game-build and
            // session-configuration fields before offering Join.
            bool matchedProductNeedsMetadata = productMatches &&
                (string.IsNullOrEmpty(hostProtocol) ||
                 string.IsNullOrEmpty(hostGameBuild) ||
                 string.IsNullOrEmpty(hostAuthorityConfig));
            if (!allowMissingMetadata &&
                (!productKnown || matchedProductNeedsMetadata))
            {
                return false;
            }

            CSteamID lobbyID = pendingInviteLobbyID;
            string friendName = pendingInviteFriendName;
            ClearPendingInviteCompatibilityCheck();

            if (JoinGameGUI.Instance == null)
            {
                CoopMod.Logger.LogInfo("Creating JoinGameGUI for Steam invitation");
                JoinGameGUI.Create();
            }

            if (JoinGameGUI.Instance == null)
                return true;

            if (!JoinGameGUI.Instance.is_shown)
                JoinGameGUI.Instance.Open();

            if (!TryValidateHostCompatibility(
                    hostVersion,
                    hostProtocol,
                    hostGameBuild,
                    hostAuthorityConfig,
                    out string compatibilityRejectMessage))
            {
                CoopMod.Logger.LogWarning(
                    $"[INVITE] Gerry rejected incompatible overlay invite: " +
                    compatibilityRejectMessage.Replace('\n', ' '));
                JoinGameGUI.Instance.ShowIncompatibleInvitation(
                    friendName,
                    BuildInviteCompatibilityNotice(
                        friendName,
                        hostVersion,
                        hostProtocol,
                        hostGameBuild,
                        hostAuthorityConfig));
                return true;
            }

            JoinGameGUI.Instance.ShowInvitation(
                friendName,
                () => AcceptInvite(lobbyID, friendName),
                () => DeclineInvite(friendName));
            return true;
        }

        private void ClearPendingInviteCompatibilityCheck()
        {
            pendingInviteLobbyID = CSteamID.Nil;
            pendingInviteFriendName = null;
            pendingInviteCompatibilityDeadline = 0f;
            pendingInviteWaitsForJoinScreen = false;
        }

        /// <summary>
        /// Called when a lobby member's state changes (join/leave/disconnect)
        /// </summary>
        private void OnLobbyChatUpdate(LobbyChatUpdate_t callback)
        {
            SteamFrameCache.InvalidateMembers();
            CoopMod.Logger.LogInfo("[LOBBY] ========== OnLobbyChatUpdate CALLBACK ==========");
            
            // Only process updates for our current lobby
            if (callback.m_ulSteamIDLobby != currentLobbyID.m_SteamID)
            {
                CoopMod.Logger.LogInfo("[LOBBY] Update for different lobby, ignoring");
                return;
            }

            CSteamID userChanged =
                new CSteamID(callback.m_ulSteamIDUserChanged);
            EChatMemberStateChange stateChange =
                (EChatMemberStateChange)callback.m_rgfChatMemberStateChange;

            // Do not let membership callbacks create peer, UI, or gameplay state
            // while initial client admission is pending. Once a roster is frozen,
            // every remote lifecycle event is proof that Steam observed a roster
            // transition even if an immediate roster read happens to look equal.
            // Only the exact local Entered notification from this join is benign.
            if (clientLobbyAdmissionPending)
            {
                if (pendingClientLobbyRoster != null)
                {
                    CSteamID localActor = SteamUser.GetSteamID();
                    bool exactExpectedLocalEntered =
                        localActor != CSteamID.Nil &&
                        userChanged == localActor &&
                        stateChange ==
                            EChatMemberStateChange.k_EChatMemberStateChangeEntered;
                    if (!exactExpectedLocalEntered)
                    {
                        CoopMod.Logger.LogError(
                            "[CharacterHandle] Frozen lobby roster invalidated " +
                            $"by membership callback for {userChanged}: " +
                            stateChange);
                        RejectJoinAttempt(
                            "Could not establish the lobby's Steam-ID character " +
                            "session because membership changed during " +
                            "admission.",
                            leaveLobby: true);
                    }
                }
                return;
            }

            CSteamID userMakingChange = new CSteamID(callback.m_ulSteamIDMakingChange);
            
            string userName = SteamFriends.GetFriendPersonaName(userChanged);
            CoopMod.Logger.LogInfo($"[LOBBY] User: {userName} ({userChanged})");
            CoopMod.Logger.LogInfo($"[LOBBY] State change: {stateChange}");

            // Handle different state changes
            if ((stateChange & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                if (userChanged == SteamUser.GetSteamID())
                    return;

                if (isHost &&
                    currentSessionVisibility == ModConfig.SessionVisibility.Friends &&
                    !IsImmediateSteamFriend(userChanged))
                {
                    const string rejection =
                        "This lobby is restricted to the host's Steam friends.";
                    CoopMod.Logger.LogWarning(
                        $"[LOBBY] Rejecting non-friend {userName} ({userChanged}) " +
                        "from Friends session");
                    bool sent = SteamP2PManager.Instance.SendLobbyKick(
                        userChanged,
                        rejection);
                    CoopMod.Logger.LogInfo(
                        $"[LOBBY] Friends-only rejection sent to {userChanged}: {sent}");
                    PostChatMessage(
                        $"[System] Rejected {userName}: Friends-only session.");
                    return;
                }

                if (RejectNewHostPeerDuringWorldEntry(
                        userChanged,
                        userName,
                        alreadyAdmitted: HasCompletedHostPeerAdmission(userChanged)))
                    return;

                ValidateOrQueueLobbyMember(userChanged, userName);
            }
            else if ((stateChange & EChatMemberStateChange.k_EChatMemberStateChangeLeft) != 0 ||
                     (stateChange & EChatMemberStateChange.k_EChatMemberStateChangeDisconnected) != 0 ||
                     (stateChange & EChatMemberStateChange.k_EChatMemberStateChangeKicked) != 0 ||
                     (stateChange & EChatMemberStateChange.k_EChatMemberStateChangeBanned) != 0)
            {
                ForgetDepartedMember(userChanged);
                SteamP2PManager.Instance?.OnRunningJoinPeerLeft(userChanged);
                CSteamID departureLobby = currentLobbyID;
                if (GraveyardKeeperCoop.Multiplayer.GameLoadSync.Instance
                    ?.NotifyRequiredPlayerLeftLobby(userChanged) == true)
                {
                    // The required-player failure above runs first, unchanged. Then the
                    // departed peer's per-peer state is released once, as the normal path
                    // releases it, while this lobby session is still the live one. A failure
                    // that already left the lobby leaves that release to the session teardown.
                    // Presentation, host-left and lobby UI handling stay on the normal path.
                    if (departureLobby != CSteamID.Nil && isInLobby &&
                        currentLobbyID == departureLobby)
                    {
                        SteamP2PManager.Instance?.OnPeerLeftLobby(userChanged);
                        GraveyardKeeperCoop.Multiplayer.GameTimeSync.Instance
                            ?.NotifySleepPeerLeft(userChanged);
                        GraveyardKeeperCoop.Multiplayer.LobbyReadySystem.RemovePlayer(userChanged);
                    }
                    return;
                }
                CoopMod.Logger.LogInfo($"[LOBBY] {userName} left the lobby!");
                SessionLogContext.PeerLeft(userChanged, stateChange.ToString());
                SteamP2PManager.Instance.OnPeerLeftLobby(userChanged);
                OnlineCoopManager.Instance?.HandlePeerLeftLobby(userChanged, userName);
                GraveyardKeeperCoop.Multiplayer.GameTimeSync.Instance
                    ?.NotifySleepPeerLeft(userChanged);
                
                // Check if the person who left was the original host
                // We compare against originalHostID (stored when we joined) because
                // GetLobbyOwner may return a new owner after transfer or Nil if lobby closed
                bool hostLeft = (userChanged == originalHostID);
                CoopMod.Logger.LogInfo($"[LOBBY] userChanged={userChanged}, originalHostID={originalHostID}, hostLeft={hostLeft}, isHost={isHost}");
                
                // If we're not the host and the host left, we need to leave too
                if (!isHost && hostLeft)
                {
                    CoopMod.Logger.LogInfo("[LOBBY] Host left the lobby - returning to menu");
                    ChatManager.AddMessage("[System] The host has closed the lobby.");
                    
                    // Force leave and return to menu
                    LeaveLobby("original_host_left");
                    
                    // If game is loaded and online coop is active, use the in-game disconnect flow
                    // (shows dialog, returns to title screen) instead of just toggling LobbyGUI
                    if (MainGame.game_started && OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true)
                    {
                        CoopMod.Logger.LogInfo("[LOBBY] Game is active - triggering in-game disconnect flow");
                        OnlineCoopManager.Instance.HandleHostDisconnectedFromLobby();
                    }
                    else
                    {
                        // Not in-game yet (still in lobby screen) - just return to multiplayer menu
                        if (LobbyGUI.Instance != null)
                        {
                            LobbyGUI.Instance.OnHostDisconnected();
                        }
                        else
                        {
                            // The deferred join may still be holding the join
                            // dialog, so dismiss it with the host's reason.
                            ServerBrowserGUI.Instance?.RejectJoin(
                                "The host has closed the lobby.");
                        }
                    }
                    return;
                }
                
                // Update the LobbyGUI if open - remove the specific player's avatar
                if (LobbyGUI.Instance != null && LobbyGUI.Instance.gameObject.activeSelf)
                {
                    LobbyGUI.Instance.RemovePlayerBySteamID(userChanged, userName);
                }
                
                // Remove from ready system
                GraveyardKeeperCoop.Multiplayer.LobbyReadySystem.RemovePlayer(userChanged);

                if (isHost)
                {
                    RefreshLanAdvertisement();
                }
            }
        }

        private void OnLobbyDataUpdate(LobbyDataUpdate_t callback)
        {
            if (pendingInviteLobbyID != CSteamID.Nil &&
                callback.m_ulSteamIDLobby == pendingInviteLobbyID.m_SteamID)
            {
                TryPresentPendingInvite(allowMissingMetadata: false);
                if (callback.m_ulSteamIDLobby != currentLobbyID.m_SteamID)
                    return;
            }

            if (callback.m_ulSteamIDLobby != currentLobbyID.m_SteamID)
                return;

            if (clientLobbyAdmissionPending)
            {
                if (callback.m_bSuccess != 0)
                {
                    TryResumePendingClientLobbyAdmission();
                }
                else if (callback.m_ulSteamIDMember ==
                         callback.m_ulSteamIDLobby)
                {
                    if (!RetryTransientActorOperationSessionFailure(
                            "actor_session.metadata_read_failed"))
                    {
                        ClearPendingClientLobbyAdmission();
                    }
                }
                return;
            }

            CSteamID member = new CSteamID(callback.m_ulSteamIDMember);
            if (callback.m_bSuccess == 0)
            {
                if (callback.m_ulSteamIDMember ==
                    callback.m_ulSteamIDLobby)
                {
                    RetryTransientActorOperationSessionFailure(
                        "actor_session.metadata_read_failed");
                }
                else
                {
                    // Per-member metadata failures belong to compatibility
                    // handling. They say nothing about the owner-authored lobby
                    // epoch and must not consume its bounded validation budget.
                    CoopMod.Logger.LogWarning(
                        "[ActorSession] Ignoring unrelated failed member-data " +
                        $"update for {member.m_SteamID}");
                }
                return;
            }

            CSteamID currentOwner = SteamMatchmaking.GetLobbyOwner(currentLobbyID);
            if (!TryValidateActorOperationSession(
                    currentLobbyID,
                    currentOwner,
                    out string actorSessionFailure))
            {
                RetryTransientActorOperationSessionFailure(
                    actorSessionFailure);
                return;
            }
            MarkActorOperationSessionValidationSuccessful();

            // A reload request is taken only after the owner's session was
            // checked, from the owner this player's session was admitted under.
            PartyReload.ObserveLobbyData(this, currentLobbyID, currentOwner);

            SessionLogContext.RefreshFromLobby(currentLobbyID);

            if (validatedMemberCompatibility.Contains(member.m_SteamID))
            {
                if (!TryValidateLobbyMemberCompatibility(
                        currentLobbyID,
                        member,
                        out string _))
                {
                    RejectLobbyMemberCompatibility(
                        member,
                        SteamFriends.GetFriendPersonaName(member),
                        SteamMatchmaking.GetLobbyMemberData(
                            currentLobbyID,
                            member,
                            LobbyDataModVersion),
                        SteamMatchmaking.GetLobbyMemberData(
                            currentLobbyID,
                            member,
                            LobbyDataProtocolRevision),
                        SteamMatchmaking.GetLobbyMemberData(
                            currentLobbyID,
                            member,
                            LobbyDataGameBuild),
                        SteamMatchmaking.GetLobbyMemberData(
                            currentLobbyID,
                            member,
                            LobbyDataAuthorityConfig));
                }
                return;
            }

            if (!pendingMemberCompatibilityChecks.ContainsKey(member.m_SteamID))
                return;

            string memberName = SteamFriends.GetFriendPersonaName(member);
            ValidateOrQueueLobbyMember(member, memberName, preserveDeadline: true);
        }

        public void Update()
        {
            // The host's in-game Load for the whole party runs here, in and out
            // of a lobby.
            PartyReload.Pump();

            if (clientLobbyAdmissionPending)
            {
                if (Time.realtimeSinceStartup >=
                    nextActorOperationSessionValidationAt)
                {
                    actorOperationSessionTransientRetryPending = false;
                    TryResumePendingClientLobbyAdmission();
                }

                if (clientLobbyAdmissionPending)
                    return;
            }

            PollPendingClientLobbyOpen();

            if (isInLobby &&
                currentLobbyID != CSteamID.Nil &&
                Time.realtimeSinceStartup >=
                    nextActorOperationSessionValidationAt)
            {
                actorOperationSessionTransientRetryPending = false;
                CSteamID currentOwner =
                    SteamMatchmaking.GetLobbyOwner(currentLobbyID);
                if (!TryValidateActorOperationSession(
                        currentLobbyID,
                        currentOwner,
                        out string actorSessionFailure))
                {
                    if (!RetryTransientActorOperationSessionFailure(
                            actorSessionFailure))
                    {
                        return;
                    }
                }
                else
                {
                    MarkActorOperationSessionValidationSuccessful();
                }
            }

            if (pendingInviteLobbyID != CSteamID.Nil)
            {
                if (pendingInviteWaitsForJoinScreen && isInLobby &&
                    currentLobbyID == pendingInviteLobbyID)
                {
                    CoopMod.Logger.LogInfo(
                        "[INVITE] Dropped the held invite: this player is in that lobby now");
                    ClearPendingInviteCompatibilityCheck();
                }
                else if (!IsInviteUiReady() ||
                         pendingInviteWaitsForJoinScreen && !IsJoinScreenReadyForHeldInvite())
                {
                    // Held while the game loads, or until the Join Game screen opens with
                    // no lobby in the way; the wait for the host's compatibility details
                    // starts once the invite can be shown.
                    pendingInviteCompatibilityDeadline =
                        Time.realtimeSinceStartup + InviteCompatibilityLookupTimeout;
                }
                else if (pendingInviteWaitsForJoinScreen)
                {
                    // The Join Game screen is open. The inviter's lobby may have changed
                    // while the invite waited, so ask Steam for its details again; the
                    // usual compatibility wait then shows it.
                    pendingInviteWaitsForJoinScreen = false;
                    pendingInviteCompatibilityDeadline =
                        Time.realtimeSinceStartup + InviteCompatibilityLookupTimeout;
                    CoopMod.Logger.LogInfo("[INVITE] Showing the held invite on the Join Game screen");
                    if (!SteamMatchmaking.RequestLobbyData(pendingInviteLobbyID))
                        TryPresentPendingInvite(allowMissingMetadata: true);
                }
                else if (Time.realtimeSinceStartup >= pendingInviteCompatibilityDeadline)
                {
                    CoopMod.Logger.LogWarning(
                        "[INVITE] Compatibility metadata lookup timed out; treating the invite as incompatible");
                    TryPresentPendingInvite(allowMissingMetadata: true);
                }
                else
                {
                    // The details may have arrived while the invite was held.
                    TryPresentPendingInvite(allowMissingMetadata: false);
                }
            }

            ResumeDeferredRunningPeerAdmissions();

            if (!isInLobby || pendingMemberCompatibilityChecks.Count == 0)
                return;

            float now = Time.realtimeSinceStartup;
            var members = new List<ulong>(pendingMemberCompatibilityChecks.Keys);
            for (int i = 0; i < members.Count; i++)
            {
                ulong memberValue = members[i];
                if (!pendingMemberCompatibilityChecks.TryGetValue(
                        memberValue,
                        out float deadline))
                {
                    continue;
                }

                CSteamID member = new CSteamID(memberValue);
                string memberName = SteamFriends.GetFriendPersonaName(member);
                string memberVersion = SteamMatchmaking.GetLobbyMemberData(
                    currentLobbyID,
                    member,
                    LobbyDataModVersion);
                string memberProtocol = SteamMatchmaking.GetLobbyMemberData(
                    currentLobbyID,
                    member,
                    LobbyDataProtocolRevision);
                string memberGameBuild = SteamMatchmaking.GetLobbyMemberData(
                    currentLobbyID,
                    member,
                    LobbyDataGameBuild);
                string memberAuthorityConfig = SteamMatchmaking.GetLobbyMemberData(
                    currentLobbyID,
                    member,
                    LobbyDataAuthorityConfig);
                if (!string.IsNullOrEmpty(memberVersion) &&
                    !string.IsNullOrEmpty(memberProtocol) &&
                    !string.IsNullOrEmpty(memberGameBuild) &&
                    !string.IsNullOrEmpty(memberAuthorityConfig))
                {
                    CompleteLobbyMemberCompatibilityValidation(
                        member,
                        memberName,
                        memberVersion,
                        memberProtocol,
                        memberGameBuild,
                        memberAuthorityConfig);
                }
                else if (now >= deadline)
                {
                    RejectLobbyMemberCompatibility(
                        member,
                        memberName,
                        memberVersion,
                        memberProtocol,
                        memberGameBuild,
                        memberAuthorityConfig);
                    if (!isInLobby)
                        return;
                }
            }
        }

        private void ValidateOrQueueLobbyMember(
            CSteamID member,
            string memberName,
            bool preserveDeadline = false)
        {
            if (!isInLobby || currentLobbyID == CSteamID.Nil ||
                member == CSteamID.Nil || member == SteamUser.GetSteamID() ||
                !TryCaptureLobbyRoster(
                    currentLobbyID,
                    out HashSet<ulong> currentRoster) ||
                !currentRoster.Contains(member.m_SteamID))
            {
                pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
                validatedMemberCompatibility.Remove(member.m_SteamID);
                return;
            }

            if (RejectNewHostPeerDuringWorldEntry(
                    member,
                    memberName,
                    alreadyAdmitted: HasCompletedHostPeerAdmission(member)))
                return;

            string memberVersion = SteamMatchmaking.GetLobbyMemberData(
                currentLobbyID,
                member,
                LobbyDataModVersion);
            string memberProtocol = SteamMatchmaking.GetLobbyMemberData(
                currentLobbyID,
                member,
                LobbyDataProtocolRevision);
            string memberGameBuild = SteamMatchmaking.GetLobbyMemberData(
                currentLobbyID,
                member,
                LobbyDataGameBuild);
            string memberAuthorityConfig = SteamMatchmaking.GetLobbyMemberData(
                currentLobbyID,
                member,
                LobbyDataAuthorityConfig);
            if (!string.IsNullOrEmpty(memberVersion) &&
                !string.IsNullOrEmpty(memberProtocol) &&
                !string.IsNullOrEmpty(memberGameBuild) &&
                !string.IsNullOrEmpty(memberAuthorityConfig))
            {
                CompleteLobbyMemberCompatibilityValidation(
                    member,
                    memberName,
                    memberVersion,
                    memberProtocol,
                    memberGameBuild,
                    memberAuthorityConfig);
                return;
            }

            if (!preserveDeadline ||
                !pendingMemberCompatibilityChecks.ContainsKey(member.m_SteamID))
            {
                pendingMemberCompatibilityChecks[member.m_SteamID] =
                    Time.realtimeSinceStartup + MemberCompatibilityValidationTimeout;
            }
            CoopMod.Logger.LogInfo(
                $"[LOBBY] Waiting for compatibility metadata from {memberName} ({member})");
        }

        private void CompleteLobbyMemberCompatibilityValidation(
            CSteamID member,
            string memberName,
            string memberVersion,
            string memberProtocol,
            string memberGameBuild,
            string memberAuthorityConfig)
        {
            if (validatedMemberCompatibility.Contains(member.m_SteamID))
            {
                pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
                return;
            }

            if (RejectNewHostPeerDuringWorldEntry(
                    member,
                    memberName,
                    alreadyAdmitted: HasCompletedHostPeerAdmission(member)))
                return;

            string localVersion = PluginInfo.PLUGIN_VERSION ?? string.Empty;
            if (!string.Equals(
                    (memberVersion ?? string.Empty).Trim(),
                    localVersion,
                    StringComparison.Ordinal))
            {
                RejectLobbyMemberCompatibility(
                    member,
                    memberName,
                    memberVersion,
                    memberProtocol,
                    memberGameBuild,
                    memberAuthorityConfig);
                return;
            }

            if (!string.Equals(
                    (memberProtocol ?? string.Empty).Trim(),
                    CoopProtocol.Revision,
                    StringComparison.Ordinal))
            {
                RejectLobbyMemberCompatibility(
                    member,
                    memberName,
                    memberVersion,
                    memberProtocol,
                    memberGameBuild,
                    memberAuthorityConfig);
                return;
            }

            if (!GameBuildIdentity.IsMatch(memberGameBuild, LocalGameBuildToken))
            {
                RejectLobbyMemberCompatibility(
                    member,
                    memberName,
                    memberVersion,
                    memberProtocol,
                    memberGameBuild,
                    memberAuthorityConfig);
                return;
            }

            if (!isHost &&
                !TryValidateLobbyMemberCompatibility(
                    currentLobbyID,
                    member,
                    out string peerCompatibilityFailure))
            {
                if (string.Equals(
                        peerCompatibilityFailure,
                        "peer_compatibility.metadata_unavailable",
                        StringComparison.Ordinal))
                {
                    if (!pendingMemberCompatibilityChecks.ContainsKey(
                            member.m_SteamID))
                    {
                        pendingMemberCompatibilityChecks[member.m_SteamID] =
                            Time.realtimeSinceStartup +
                            MemberCompatibilityValidationTimeout;
                    }
                    return;
                }

                RejectLobbyMemberCompatibility(
                    member,
                    memberName,
                    memberVersion,
                    memberProtocol,
                    memberGameBuild,
                    memberAuthorityConfig);
                return;
            }

            CSteamID currentOwner = SteamMatchmaking.GetLobbyOwner(currentLobbyID);
            if (!TryValidateActorOperationSession(
                    currentLobbyID,
                    currentOwner,
                    out string actorSessionFailure))
            {
                if (RetryTransientActorOperationSessionFailure(
                        actorSessionFailure) &&
                    isInLobby &&
                    !pendingMemberCompatibilityChecks.ContainsKey(
                        member.m_SteamID))
                {
                    pendingMemberCompatibilityChecks[member.m_SteamID] =
                        Time.realtimeSinceStartup +
                        MemberCompatibilityValidationTimeout;
                }
                return;
            }
            MarkActorOperationSessionValidationSuccessful();

            if (RejectNewHostPeerDuringWorldEntry(member, memberName))
                return;

            if (!TryCaptureLobbyRoster(
                    currentLobbyID,
                    out HashSet<ulong> currentRoster) ||
                !currentRoster.Contains(member.m_SteamID))
            {
                pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
                validatedMemberCompatibility.Remove(member.m_SteamID);
                return;
            }

            if (RejectNewHostPeerDuringWorldEntry(member, memberName))
                return;

            pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
            validatedMemberCompatibility.Add(member.m_SteamID);
            CoopMod.Logger.LogInfo(
                $"[LOBBY] Accepted {memberName} ({member}) with mod version " +
                $"{memberVersion}, protocol {memberProtocol}, game build " +
                $"{memberGameBuild} and session settings '{memberAuthorityConfig}'");
            AdmitLobbyMember(member, memberName);
        }

        internal void HandleCompatibilityHello(
            CSteamID member,
            string memberVersion,
            string memberProtocol,
            string memberGameBuild,
            string memberAuthorityConfig)
        {
            if (!isHost || !isInLobby || member == CSteamID.Nil)
                return;

            CompleteLobbyMemberCompatibilityValidation(
                member,
                SteamFriends.GetFriendPersonaName(member),
                memberVersion,
                memberProtocol,
                memberGameBuild,
                memberAuthorityConfig);
        }

        private void RejectLobbyMemberCompatibility(
            CSteamID member,
            string memberName,
            string memberVersion,
            string memberProtocol,
            string memberGameBuild,
            string memberAuthorityConfig)
        {
            pendingMemberCompatibilityChecks.Remove(member.m_SteamID);
            validatedMemberCompatibility.Remove(member.m_SteamID);
            string localVersion = PluginInfo.PLUGIN_VERSION ?? string.Empty;
            string displayedMemberVersion = string.IsNullOrEmpty(memberVersion)
                ? "unavailable (outdated mod)"
                : memberVersion.Trim();
            string displayedMemberProtocol = string.IsNullOrEmpty(memberProtocol)
                ? "unavailable (outdated mod)"
                : memberProtocol.Trim();
            string displayedMemberGameBuild =
                GameBuildIdentity.TryNormalize(memberGameBuild, out string memberBuildToken)
                    ? memberBuildToken
                    : "unavailable (outdated mod)";
            string displayedMemberAuthorityConfig =
                AuthorityConfigIdentity.TryNormalize(
                    memberAuthorityConfig,
                    out string memberConfigToken)
                    ? memberConfigToken
                    : "unavailable (outdated mod)";
            bool productMismatch = !string.Equals(
                displayedMemberVersion,
                localVersion,
                StringComparison.Ordinal);
            bool protocolMismatch = !string.Equals(
                displayedMemberProtocol,
                CoopProtocol.Revision,
                StringComparison.Ordinal);
            string rejection;
            if (productMismatch)
            {
                rejection =
                    "Cannot join: mod version mismatch.\n" +
                    $"Host version: {localVersion}\n" +
                    $"Your version: {displayedMemberVersion}";
            }
            else if (protocolMismatch)
            {
                rejection =
                    "Cannot join: multiplayer protocol mismatch.\n" +
                    $"Host protocol: {CoopProtocol.Revision}\n" +
                    $"Your protocol: {displayedMemberProtocol}";
            }
            else if (!GameBuildIdentity.IsMatch(
                         memberGameBuild,
                         LocalGameBuildToken))
            {
                string displayedLocalBuild =
                    GameBuildIdentity.TryNormalize(LocalGameBuildToken, out string localBuild)
                        ? localBuild
                        : "unavailable";
                rejection =
                    "Cannot join: game build mismatch.\n" +
                    $"Host game build: {displayedLocalBuild}\n" +
                    $"Your game build: {displayedMemberGameBuild}";
            }
            else
            {
                rejection = "Cannot join: incompatible lobby member metadata.";
            }

            if (!isHost)
            {
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Client closed after incompatible lobby member " +
                    $"{member.m_SteamID}");
                RejectJoinAttempt(
                    "The lobby contains a player with an incompatible mod " +
                    "version, multiplayer protocol or game build.",
                    leaveLobby: true);
                return;
            }

            bool sent = SteamP2PManager.Instance?.SendLobbyKick(
                member,
                rejection) == true;
            CoopMod.Logger.LogWarning(
                $"[LOBBY] Rejected {memberName} ({member}) with mod version " +
                $"'{displayedMemberVersion}', protocol " +
                $"'{displayedMemberProtocol}', game build " +
                $"'{displayedMemberGameBuild}' and session settings " +
                $"'{displayedMemberAuthorityConfig}'; kick_sent={sent}");
            PostChatMessage(
                $"[System] Rejected {memberName}: multiplayer compatibility mismatch.");
        }

        internal bool IsPeerCompatibilityValidated(CSteamID peer)
        {
            if (peer == CSteamID.Nil || peer == SteamFrameCache.LocalSteamId)
                return false;

            return !clientLobbyAdmissionPending &&
                validatedMemberCompatibility.Contains(peer.m_SteamID) &&
                SteamP2PManager.Instance?.HasCompletedLobbyPeerAdmission(peer) == true;
        }

        // Passive revocation proof after live Steam queries. This is only a
        // cached compatibility bit; callers must separately authenticate the
        // physical peer, local identity and current application/lobby session.
        internal bool HasCachedPeerCompatibility(ulong peerSteamId) =>
            !clientLobbyAdmissionPending && peerSteamId != 0 &&
            validatedMemberCompatibility.Contains(peerSteamId);

        /// <summary>
        /// Called when player accepts a Steam invitation
        /// </summary>
        private void AcceptInvite(CSteamID lobbyID, string friendName)
        {
            CoopMod.Logger.LogInfo($"Player accepted invitation from {friendName}");
            // Owner decision 71: refuse before the chat line and the join request.
            if (!LocalCoopOnlineMixPolicy.Allows(CurrentLocalCoopMixState(), LocalCoopOnlineEntry.AcceptOnlineInvite))
            {
                CoopMod.Logger.LogWarning($"[INVITE] Refusing invitation from {friendName}: local split-screen co-op is on or a Player 2 exists.");
                ShowUserDialog(LocalCoopOnlineMixPolicy.RefusalMessage);
                return;
            }
            PostChatMessage($"[System] Joining {friendName}'s game...");
            JoinLobby(lobbyID);
        }

        /// <summary>
        /// Called when player declines a Steam invitation
        /// </summary>
        private void DeclineInvite(string friendName)
        {
            CoopMod.Logger.LogInfo($"Player declined invitation from {friendName}");
        }


        /// <summary>
        /// Update lobby status metadata (call when game state changes)
        /// </summary>
        public void UpdateLobbyStatus(string status)
        {
            if (isInLobby && isHost)
            {
                SetLobbyData("status", status);
                SetLobbyData(LobbyDataDLC, ModConfig.GetDLCRequirementsString());
                if (IsRunningGameStatus(status))
                {
                    SteamJoinFlow.SetHostInGame(SteamUser.GetSteamID(), AllowsRichPresenceJoin);
                }
                else
                {
                    SteamJoinFlow.SetHosting(SteamUser.GetSteamID(), AllowsRichPresenceJoin);
                }
                RefreshLanAdvertisement();
            }
        }

        public void RefreshLobbyDLCRequirements()
        {
            if (!isInLobby || !isHost)
                return;

            if (!ModConfig.CheckDLCAvailability(out string missingDLCs))
            {
                CoopMod.Logger.LogWarning($"[LOBBY] DLC requirements were changed to include missing local DLC: {missingDLCs}");
                ShowUserDialog($"DLC sync is enabled for DLC(s) you don't have:\n{missingDLCs}");
                return;
            }

            SetLobbyData(LobbyDataDLC, ModConfig.GetDLCRequirementsString());
            if (IsRunningGameStatus(SteamMatchmaking.GetLobbyData(currentLobbyID, "status")))
                SteamJoinFlow.SetHostInGame(SteamUser.GetSteamID(), AllowsRichPresenceJoin);
            else
                SteamJoinFlow.SetHosting(SteamUser.GetSteamID(), AllowsRichPresenceJoin);
            RefreshLanAdvertisement();
        }

        public void MarkGameRunning()
        {
            UpdateLobbyStatus(LobbyStatusInGame);
        }

        private void RefreshLanAdvertisement()
        {
            if (!isInLobby || !isHost || currentLobbyID == CSteamID.Nil ||
                currentSessionVisibility == ModConfig.SessionVisibility.Private)
            {
                LanDiscoveryService.Instance.StopAdvertising();
                return;
            }

            string status = SteamMatchmaking.GetLobbyData(currentLobbyID, "status");
            if (string.IsNullOrEmpty(status))
                status = LobbyStatusInLobby;

            int maxPlayers = SteamMatchmaking.GetLobbyMemberLimit(currentLobbyID);
            if (maxPlayers <= 0)
                maxPlayers = ModConfig.MaxPlayers.Value;

            LanDiscoveryService.Instance.SetAdvertisedSession(new LanServerInfo
            {
                LobbyID = currentLobbyID,
                HostSteamID = SteamUser.GetSteamID(),
                HostName = SteamFriends.GetPersonaName(),
                CurrentPlayers = GetLobbyMemberCount(),
                MaxPlayers = maxPlayers,
                Status = status,
                Visibility = currentSessionVisibility.ToString(),
                ModVersion = PluginInfo.PLUGIN_VERSION,
                ProtocolRevision = CoopProtocol.Revision,
                GameBuild = LocalGameBuildToken,
                AuthorityConfig = LocalAuthorityConfigToken,
                DLCRequirements = ModConfig.GetDLCRequirementsString()
            });
            LanDiscoveryService.Instance.StartAdvertising();
        }
    }

}
