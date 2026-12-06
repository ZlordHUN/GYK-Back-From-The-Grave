using System;
using System.Collections.Generic;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;
using GraveyardKeeperCoop.Utils;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The host's in-game Load Game for an online party (user decision
    /// 2026-12-03): every player goes from the running world to the loading
    /// screen and on into the chosen save together. One lobby session holds
    /// one world (a world entry is claimed once per session epoch), so a
    /// reload ends the session and starts a new one in the same Steam lobby:
    /// <list type="number">
    /// <item>the host marks the lobby (lobby data only its owner can write, so
    /// Steam authenticates the request);</item>
    /// <item>each member leaves its world and the lobby, as Exit to Menu
    /// does, while the host's world still runs, so the host takes each
    /// departure the usual way;</item>
    /// <item>alone in the lobby, the host leaves its world, keeping the lobby,
    /// starts a new session (new epoch, new transport nonce) and marks the
    /// lobby ready;</item>
    /// <item>the members rejoin the same lobby and ready up, and the host
    /// starts the chosen save the way the lobby's Start does.</item>
    /// </list>
    /// The loading screen stays up throughout; the lobby screen runs hidden
    /// under it. A player who does not come back in time is left out: the
    /// host's lobby then shows for a manual Start.
    /// </summary>
    internal static class PartyReload
    {
        private enum HostPhase { None, Covering, WaitingForMembersToLeave, Restarting, WaitingForMembers, Starting }
        private enum MemberPhase { None, Exiting, WaitingForHost, Joining, InLobby }

        private const float CoverSeconds = 5f;
        private const float MembersLeaveSeconds = 20f;
        private const float RestartSeconds = 15f;
        private const float StartSeconds = 3f;
        private const float MembersReturnSeconds = 120f;
        private const float MemberTotalSeconds = 180f;
        private const float MemberJoinRetrySeconds = 15f;
        private const float PollSeconds = 1f;
        private const float ReadyRepeatSeconds = 3f;

        private static HostPhase hostPhase;
        private static ulong hostToken;
        private static string hostSlotFile;
        private static string hostSlotLabel;
        private static readonly HashSet<ulong> expectedMembers = new HashSet<ulong>();
        private static float hostDeadline;
        private static bool hostSlotSelected;
        private static float nextHostCheckAt;
        // The game's exit fades its loading screen out on a timer that ends by
        // hiding the screen. A loading screen shown before that timer ran would
        // be hidden by it, so the host starts nothing until the coordinator has
        // shown the screen again after the fade.
        private static bool loadingReshownAfterExit;

        private static MemberPhase memberPhase;
        private static ulong memberToken;
        private static ulong lastObservedToken;
        private static CSteamID memberLobby = CSteamID.Nil;
        private static CSteamID memberHost = CSteamID.Nil;
        private static float memberDeadline;
        private static float memberPhaseStartedAt;
        private static float nextMemberPollAt;
        private static float nextReadyAt;

        /// <summary>
        /// True while the host leaves its world for a reload: the exit keeps
        /// the Steam lobby (the members come back to it) instead of leaving it.
        /// </summary>
        internal static bool HostKeepsLobbyOnExit { get; private set; }

        internal static bool IsActive => hostPhase != HostPhase.None || memberPhase != MemberPhase.None;

        /// <summary>
        /// While true the lobby screen runs hidden under the loading screen
        /// and takes no input: the host's reopened lobby, and a member's lobby
        /// after the rejoin. It shows again when a reload stops early.
        /// </summary>
        internal static bool VeilsLobby =>
            hostPhase == HostPhase.WaitingForMembers || hostPhase == HostPhase.Starting ||
            memberPhase == MemberPhase.Joining || memberPhase == MemberPhase.InLobby;

        /// <summary>
        /// The host of a running online party may load another save for
        /// everyone. Members never may: the host owns the campaign.
        /// </summary>
        internal static bool CanHostOfferInGameLoad()
        {
            if (IsActive || !MainGame.game_started || ModConfig.EnableLocalCoop.Value)
                return false;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return lobby != null && lobby.IsInLobby && lobby.IsHost &&
                online != null && online.IsOnlineCoopEnabled && online.IsHost;
        }

        /// <summary>
        /// The host picked <paramref name="slot"/> in the in-game Load menu.
        /// False when this is not a party load (the caller keeps its old
        /// handling); true when this route took the click, whether or not the
        /// reload started.
        /// </summary>
        internal static bool TryBeginHost(SaveSlotsMenuGUI menu, SaveSlotData slot)
        {
            if (!CanHostOfferInGameLoad())
                return false;
            string file = slot?.filename_no_extension;
            if (string.IsNullOrEmpty(file) ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(file))
            {
                ChatManager.AddMessage(
                    "[System] Only a co-op campaign save can be loaded for everyone.");
                CoopMod.Logger.LogInfo(
                    "[PartyReload] Refused an in-game load of '" + (file ?? "<new game>") +
                    "': not a co-op campaign save");
                return true;
            }
            string label = string.IsNullOrEmpty(slot.real_time) ? file : slot.real_time;
            string question = "Load \"" + label + "\" for everyone?\n\n" +
                "Every player goes to the loading screen and into this save. " +
                "Progress since the last save is lost.";
            try
            {
                GUIElements.me.dialog.OpenYesNo(question,
                    () => StartHost(menu, file, label));
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[PartyReload] Could not ask the host to confirm: " + ex.Message);
            }
            return true;
        }

        private static void StartHost(SaveSlotsMenuGUI menu, string file, string label)
        {
            if (!CanHostOfferInGameLoad())
            {
                CoopMod.Logger.LogWarning(
                    "[PartyReload] The party changed before the load was confirmed; nothing was loaded");
                return;
            }
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby.CurrentLobbyID;
            CSteamID self = SteamUser.GetSteamID();
            expectedMembers.Clear();
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (member != CSteamID.Nil && member != self)
                    expectedMembers.Add(member.m_SteamID);
            }

            hostToken = NewToken();
            hostSlotFile = file;
            hostSlotLabel = label;
            hostSlotSelected = false;
            string tokenText = FormatToken(hostToken);
            lobby.SetLobbyData(SteamLobbyManager.PartyReloadReadyKey, string.Empty);
            if (!lobby.SetLobbyData(SteamLobbyManager.PartyReloadRequestKey, tokenText))
            {
                CoopMod.Logger.LogWarning("[PartyReload] Could not mark the lobby for the reload; nothing was loaded");
                ChatManager.AddMessage("[System] The save could not be loaded for everyone.");
                return;
            }
            string line = "[System] " + SteamFriends.GetPersonaName() + " is loading \"" + label +
                "\" for everyone...";
            ChatManager.AddMessage(line);
            try { LobbyChatSync.BroadcastChatMessage(line); }
            catch (Exception) { }
            CoopMod.Logger.LogInfo("[PartyReload] Host is loading '" + file + "' (\"" + label + "\") for " +
                expectedMembers.Count + " other player(s), token " + tokenText);

            hostPhase = HostPhase.Covering;
            hostDeadline = Time.realtimeSinceStartup + CoverSeconds;
            loadingReshownAfterExit = false;
            MainMenuPatches.IsLoadGameMode = false;
            MainMenuPatches.IsSaveGameMode = false;
            MainMenuPatches.WasInGame = false;
            MainMenuPatches.IsMultiplayerSaveMode = false;
            // Closing the save menu reopens the pause menu under it; the GUI
            // closer shuts that too, as the game's own exit does.
            try { menu?.Hide(true); }
            catch (Exception) { }
            OnlineCoopManager.CloseOpenGameGuiForPartyReload();
            ShowLoadingThen(OnHostCovered);
        }

        private static void OnHostCovered()
        {
            if (hostPhase != HostPhase.Covering)
                return;
            hostPhase = HostPhase.WaitingForMembersToLeave;
            hostDeadline = Time.realtimeSinceStartup + MembersLeaveSeconds;
            CoopMod.Logger.LogInfo("[PartyReload] Waiting for the other players to leave the lobby");
        }

        // Alone in the lobby (or out of time), the host leaves its world and
        // keeps the lobby for the members to come back to.
        private static void ExitHostWorld(int membersLeft)
        {
            if (membersLeft > 0)
                CoopMod.Logger.LogWarning("[PartyReload] " + membersLeft +
                    " player(s) did not leave the lobby in time; the new session starts without them");
            hostPhase = HostPhase.Restarting;
            hostDeadline = Time.realtimeSinceStartup + RestartSeconds;
            loadingReshownAfterExit = false;
            HostKeepsLobbyOnExit = true;
            try { GUIElements.me.ingame_menu.ReturnToMainMenu(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError("[PartyReload] The host could not leave its world: " + ex);
            }
            finally { HostKeepsLobbyOnExit = false; }
            CoverScreen();
            CoopMod.Logger.LogInfo("[PartyReload] Host left its world and kept the lobby");
        }

        /// <summary>
        /// A lobby-data update the member side accepted (its session already
        /// re-validated against the owner's epoch): the host asked for a
        /// reload. Only the lobby owner can write lobby data, and the request
        /// is taken only from the host this player's session was admitted
        /// under, while this player is in that host's running world.
        /// </summary>
        internal static void ObserveLobbyData(SteamLobbyManager lobby, CSteamID lobbyId, CSteamID owner)
        {
            if (lobby == null || lobby.IsHost || memberPhase != MemberPhase.None || hostPhase != HostPhase.None)
                return;
            string text = SteamMatchmaking.GetLobbyData(lobbyId, SteamLobbyManager.PartyReloadRequestKey);
            if (string.IsNullOrEmpty(text) || !TryParseToken(text, out ulong token) ||
                token == lastObservedToken)
                return;
            lastObservedToken = token;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            ActorOperationSessionBinding session = SteamP2PManager.Instance?.WorldEntryAdmissionSession;
            if (!MainGame.game_started || online == null || !online.IsOnlineCoopEnabled || online.IsHost ||
                session == null || session.Role != ActorOperationSessionRole.Client ||
                session.LobbyId != lobbyId.m_SteamID || session.HostSteamId != owner.m_SteamID)
            {
                CoopMod.Logger.LogInfo("[PartyReload] Ignored a reload request: this player is not in the host's running world");
                return;
            }

            memberToken = token;
            memberLobby = lobbyId;
            memberHost = owner;
            memberPhase = MemberPhase.Exiting;
            memberPhaseStartedAt = Time.realtimeSinceStartup;
            memberDeadline = Time.realtimeSinceStartup + MemberTotalSeconds;
            CoopMod.Logger.LogInfo("[PartyReload] The host is loading another save for everyone (token " +
                text + "); leaving this world and the lobby");
            OnlineCoopManager.CloseOpenGameGuiForPartyReload();
            ShowLoadingThen(ExitMemberWorld);
        }

        private static void ExitMemberWorld()
        {
            if (memberPhase != MemberPhase.Exiting)
                return;
            memberPhase = MemberPhase.WaitingForHost;
            try { GUIElements.me.ingame_menu.ReturnToMainMenu(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError("[PartyReload] This player could not leave its world: " + ex);
            }
            CoverScreen();
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby)
                lobby.LeaveLobby("party_reload");
            memberPhaseStartedAt = Time.realtimeSinceStartup;
            nextMemberPollAt = 0f;
            CoopMod.Logger.LogInfo("[PartyReload] Left the world and the lobby; waiting for the host's new session");
        }

        /// <summary>Once a frame.</summary>
        internal static void Pump()
        {
            if (hostPhase == HostPhase.None && memberPhase == MemberPhase.None)
                return;
            try
            {
                if (hostPhase != HostPhase.None) PumpHost();
                if (memberPhase != MemberPhase.None) PumpMember();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError("[PartyReload] " + ex);
                if (hostPhase != HostPhase.None) FailHost("an error stopped the reload");
                if (memberPhase != MemberPhase.None) FailMember("an error stopped the reload");
            }
        }

        private static void PumpHost()
        {
            float now = Time.realtimeSinceStartup;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (hostPhase == HostPhase.Covering)
            {
                // The loading screen's callback did not come: go on without
                // it; the screen is put up again below.
                if (now > hostDeadline)
                {
                    CoopMod.Logger.LogWarning("[PartyReload] The loading screen did not report shown; going on");
                    OnHostCovered();
                }
                return;
            }
            if (hostPhase == HostPhase.Starting)
            {
                PumpHostStart(now);
                return;
            }
            if (lobby == null || !lobby.IsInLobby || !lobby.IsHost)
            {
                FailHost("the lobby closed");
                return;
            }
            KeepLoadingShown();

            if (hostPhase == HostPhase.WaitingForMembersToLeave)
            {
                int others = Math.Max(0, lobby.GetLobbyMemberCount() - 1);
                if (others > 0 && now <= hostDeadline)
                    return;
                ExitHostWorld(others);
                return;
            }

            if (hostPhase == HostPhase.Restarting)
            {
                if (!loadingReshownAfterExit)
                {
                    if (now > hostDeadline) FailHost("the host's world did not close");
                    return;
                }
                if (!lobby.TryBeginHostedSessionForPartyReload(out string failure))
                {
                    FailHost("the new session could not start: " + failure);
                    return;
                }
                lobby.SetLobbyData(SteamLobbyManager.PartyReloadRequestKey, string.Empty);
                lobby.SetLobbyData(SteamLobbyManager.PartyReloadReadyKey, FormatToken(hostToken));
                hostPhase = HostPhase.WaitingForMembers;
                hostDeadline = now + MembersReturnSeconds;
                nextHostCheckAt = 0f;
                if (!LobbyGUI.OpenForPartyReload())
                {
                    FailHost("the lobby screen could not open");
                    return;
                }
                CoopMod.Logger.LogInfo("[PartyReload] New session started in the same lobby; waiting for " +
                    expectedMembers.Count + " player(s) to come back");
                return;
            }

            // WaitingForMembers. The ready check logs each player who is not
            // ready, so it runs once a second, not every frame.
            LobbyGUI gui = LobbyGUI.Instance;
            if (gui == null)
            {
                FailHost("the lobby screen closed");
                return;
            }
            if (now < nextHostCheckAt)
                return;
            nextHostCheckAt = now + PollSeconds;
            // Checked every time: the start uses whatever the lobby has
            // selected, so it must still be the chosen save.
            bool wasSelected = hostSlotSelected;
            hostSlotSelected = gui.TrySelectPartyReloadSlot(hostSlotFile);
            if (hostSlotSelected && !wasSelected)
                CoopMod.Logger.LogInfo("[PartyReload] Selected '" + hostSlotFile + "' in the lobby");
            // A returning player's admission can reset the lobby's ready
            // states, so the host's own Ready is set again whenever it is off.
            if (!LobbyReadySystem.IsLocalPlayerReady())
                gui.SetPartyReloadReady();

            bool everyoneBack = AreExpectedMembersInLobby(lobby);
            bool readyToStart = hostSlotSelected && everyoneBack &&
                (expectedMembers.Count == 0 || LobbyReadySystem.CheckAllPlayersReady());
            if (!readyToStart)
            {
                if (now > hostDeadline)
                    FailHost(hostSlotSelected
                        ? "not every player came back in time"
                        : "the save could not be selected in the lobby");
                return;
            }

            hostPhase = HostPhase.Starting;
            hostDeadline = now + StartSeconds;
            CoopMod.Logger.LogInfo("[PartyReload] Everyone is back and ready; starting '" + hostSlotFile +
                "' (\"" + hostSlotLabel + "\")");
            lobby.SetLobbyData(SteamLobbyManager.PartyReloadReadyKey, string.Empty);
            // The start shows its own loading screen, and the game's loading
            // screen ignores a second show: drop it, keep the black backdrop.
            HideLoadingKeepBlack();
            gui.StartPartyReload();
            PumpHostStart(now);
        }

        // The start has begun once its world entry, its loading screen or its
        // newcomer keepers exist. A start refused before any of them leaves
        // the lobby showing for a manual Start.
        private static void PumpHostStart(float now)
        {
            if (MainGame.game_started || LoadingGUI.is_shown ||
                SteamP2PManager.Instance?.ActiveWorldEntryAttempt != null ||
                CampaignNewcomerHostEnrollment.IsActive)
            {
                hostPhase = HostPhase.None;
                CoopMod.Logger.LogInfo("[PartyReload] The save is starting for everyone");
                return;
            }
            if (now <= hostDeadline)
                return;
            hostPhase = HostPhase.None;
            CoopMod.Logger.LogWarning("[PartyReload] The lobby start did not begin");
            UncoverScreen();
            ChatManager.AddMessage("[System] The save did not start; press Start to try again.");
        }

        private static void PumpMember()
        {
            float now = Time.realtimeSinceStartup;
            if (now > memberDeadline)
            {
                FailMember("the host's game did not come back in time");
                return;
            }
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null) return;
            switch (memberPhase)
            {
                case MemberPhase.Exiting:
                    if (now - memberPhaseStartedAt > CoverSeconds)
                    {
                        CoopMod.Logger.LogWarning("[PartyReload] The loading screen did not report shown; leaving anyway");
                        ExitMemberWorld();
                    }
                    return;
                case MemberPhase.WaitingForHost:
                    KeepLoadingShown();
                    if (lobby.IsInLobby)
                    {
                        lobby.LeaveLobby("party_reload");
                        return;
                    }
                    if (now < nextMemberPollAt) return;
                    nextMemberPollAt = now + PollSeconds;
                    SteamMatchmaking.RequestLobbyData(memberLobby);
                    string ready = SteamMatchmaking.GetLobbyData(memberLobby,
                        SteamLobbyManager.PartyReloadReadyKey);
                    if (!TryParseToken(ready, out ulong token) || token != memberToken)
                        return;
                    CoopMod.Logger.LogInfo("[PartyReload] The host's new session is ready; rejoining " +
                        memberHost.m_SteamID + "'s lobby " + memberLobby.m_SteamID);
                    memberPhase = MemberPhase.Joining;
                    memberPhaseStartedAt = now;
                    lobby.JoinLobby(memberLobby);
                    return;
                case MemberPhase.Joining:
                    KeepLoadingShown();
                    if (lobby.IsInLobby && lobby.CurrentLobbyID == memberLobby &&
                        LobbyGUI.Instance != null && LobbyGUI.Instance.is_shown)
                    {
                        memberPhase = MemberPhase.InLobby;
                        memberPhaseStartedAt = now;
                        nextReadyAt = now + 1f;
                        CoopMod.Logger.LogInfo("[PartyReload] Back in the host's lobby");
                        return;
                    }
                    if (!lobby.IsInLobby && now - memberPhaseStartedAt > MemberJoinRetrySeconds)
                    {
                        CoopMod.Logger.LogInfo("[PartyReload] The rejoin did not finish; trying again");
                        memberPhase = MemberPhase.WaitingForHost;
                        memberPhaseStartedAt = now;
                        nextMemberPollAt = 0f;
                    }
                    return;
                case MemberPhase.InLobby:
                    if (MainGame.game_started || SteamP2PManager.Instance?.ActiveWorldEntryAttempt != null)
                    {
                        CoopMod.Logger.LogInfo("[PartyReload] The host started the save; this reload is done");
                        EndMember();
                        return;
                    }
                    if (!lobby.IsInLobby || lobby.CurrentLobbyID != memberLobby)
                    {
                        FailMember("this player left the host's lobby");
                        return;
                    }
                    KeepLoadingShown();
                    if (now < nextReadyAt) return;
                    nextReadyAt = now + ReadyRepeatSeconds;
                    // Ready again whenever an admission step reset it; once
                    // ready, repeat it so a Ready sent before the host had
                    // admitted this player is not lost.
                    if (!LobbyReadySystem.IsLocalPlayerReady())
                        LobbyGUI.Instance?.SetPartyReloadReady();
                    else
                        LobbyReadySystem.ReannounceLocalReadyState();
                    return;
            }
        }

        private static bool AreExpectedMembersInLobby(SteamLobbyManager lobby)
        {
            if (expectedMembers.Count == 0) return true;
            CSteamID lobbyId = lobby.CurrentLobbyID;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
            int found = 0;
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (expectedMembers.Contains(member.m_SteamID)) found++;
            }
            return found == expectedMembers.Count;
        }

        private static void FailHost(string why)
        {
            CoopMod.Logger.LogWarning("[PartyReload] Host reload stopped: " + why);
            hostPhase = HostPhase.None;
            HostKeepsLobbyOnExit = false;
            UncoverScreen();
            if (MainGame.game_started)
                ChatManager.AddMessage("[System] Loading for everyone stopped: " + why + ".");
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby && lobby.IsHost)
            {
                lobby.SetLobbyData(SteamLobbyManager.PartyReloadRequestKey, string.Empty);
                if (LobbyGUI.Instance != null && LobbyGUI.Instance.is_shown)
                {
                    ChatManager.AddMessage("[System] Loading for everyone stopped: " + why +
                        ". Press Start when everyone is ready.");
                    return;
                }
                if (!MainGame.game_started)
                    lobby.LeaveLobby("party_reload_failed");
            }
            if (!MainGame.game_started)
                ShowTitleWithMessage("The save could not be loaded for everyone: " + why + ".");
        }

        private static void FailMember(string why)
        {
            CoopMod.Logger.LogWarning("[PartyReload] Rejoin stopped: " + why);
            CSteamID hostLobby = memberLobby;
            EndMember();
            UncoverScreen();
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby && lobby.CurrentLobbyID == hostLobby &&
                LobbyGUI.Instance != null && LobbyGUI.Instance.is_shown)
            {
                ChatManager.AddMessage("[System] Waiting for the host to start the game.");
                return;
            }
            if (!MainGame.game_started)
                ShowTitleWithMessage("Could not rejoin the host's game (" + why +
                    "). Join it again from the multiplayer menu.");
        }

        private static void EndMember()
        {
            memberPhase = MemberPhase.None;
            memberToken = 0UL;
            memberLobby = CSteamID.Nil;
            memberHost = CSteamID.Nil;
        }

        private static void ShowLoadingThen(Action next)
        {
            try
            {
                if (LoadingGUI.is_shown)
                {
                    next();
                    return;
                }
                LoadingGUI.Show(() => next());
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[PartyReload] Could not show the loading screen: " + ex.Message);
                next();
            }
        }

        // The game's exit hides the loading screen; the black backdrop covers
        // the title until the loading screen is shown again.
        private static void CoverScreen()
        {
            try { LoadingGUI.ShowBlackBackground(true, false); }
            catch (Exception) { }
            try { GUIElements.me.main_menu.Hide(false); }
            catch (Exception) { }
        }

        private static void KeepLoadingShown()
        {
            try
            {
                if (!LoadingGUI.is_shown)
                {
                    LoadingGUI.ShowWithProgressBar();
                    LoadingGUI.ShowBlackBackground(true, false);
                    loadingReshownAfterExit = true;
                }
            }
            catch (Exception) { }
        }

        private static void HideLoadingKeepBlack()
        {
            try { if (LoadingGUI.is_shown) LoadingGUI.HideImmediate(); }
            catch (Exception) { }
            try { LoadingGUI.ShowBlackBackground(true, false); }
            catch (Exception) { }
        }

        private static void UncoverScreen()
        {
            try { if (LoadingGUI.is_shown) LoadingGUI.HideImmediate(); }
            catch (Exception) { }
            try { LoadingGUI.ShowBlackBackground(false, false); }
            catch (Exception) { }
        }

        private static void ShowTitleWithMessage(string message)
        {
            try
            {
                if (LobbyGUI.Instance != null && LobbyGUI.Instance.is_shown)
                    LobbyGUI.Instance.Hide(false);
                GUIElements.me.main_menu.Open(true);
                GUIElements.me.dialog.OpenOK(message);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[PartyReload] Could not show the title screen: " + ex.Message);
            }
        }

        private static ulong NewToken()
        {
            byte[] bytes = new byte[8];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                ulong value = 0UL;
                while (value == 0UL)
                {
                    rng.GetBytes(bytes);
                    value = BitConverter.ToUInt64(bytes, 0);
                }
                return value;
            }
        }

        private static string FormatToken(ulong token) =>
            token.ToString("x16", CultureInfo.InvariantCulture);

        private static bool TryParseToken(string text, out ulong token)
        {
            token = 0UL;
            return !string.IsNullOrEmpty(text) && text.Length == 16 &&
                ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                    out token) && token != 0UL;
        }
    }
}
