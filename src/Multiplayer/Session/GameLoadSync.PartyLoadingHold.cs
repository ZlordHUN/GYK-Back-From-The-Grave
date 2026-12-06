using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// User decision 2026-12-03: every player stays on the loading screen until
    /// everyone and everything is loaded. World entry and the game start still
    /// complete when the barrier releases: the starting world data is only
    /// offered once the host's game has started, and only received once the
    /// joiner's has, so holding either start would wait forever. The loading
    /// screen stays up instead:
    ///   host: until every player who entered with it has its starting world
    ///         applied (the host received its matching final summary), its load
    ///         failed, or it left. The game's own "game_start" quest check,
    ///         which starts the opening scene, and the black-screen fade that
    ///         follows it wait until then;
    ///   joiner: until its own starting-world hold has finished.
    /// A bound keeps a lost confirmation from holding the screen forever.
    /// </summary>
    public partial class GameLoadSync
    {
        private const float PartyLoadingHoldMaxSeconds = 60f;
        private const float PartyLoadingHoldFadeSeconds = 5f;

        private object partyLoadingHoldCycle;
        private float partyLoadingHoldStartedAt;
        private float partyLoadingHoldEndingAt = -1f;
        private float nextPartyLoadingHoldCheckAt;
        private bool partyLoadingHoldIsHost;
        // Host: the opening scene's quest check waits for the party.
        private bool partyLoadingHoldHoldsGameStart;
        private bool partyLoadingHoldGameStartHeld;
        private bool partyLoadingHoldBlackFadeHeld;
        private static bool releasingHeldGameStart;
        private string partyLoadingHoldStatus;
        private readonly List<CSteamID> partyLoadingHoldPeers = new List<CSteamID>();

        partial void TryBeginPartyLoadingHold(object cycle, ref bool began)
        {
            began = false;
            if (IsPartyLoadingHoldActive || !IsCurrentWorldEntryCycle(cycle)) return;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled) return;
            bool shown;
            try { shown = LoadingGUI.is_shown; }
            catch (Exception) { shown = false; }
            if (!shown) return;

            bool host = online.IsHost;
            partyLoadingHoldPeers.Clear();
            if (host)
            {
                foreach (CSteamID peer in readyPlayers)
                    if (peer != CSteamID.Nil) partyLoadingHoldPeers.Add(peer);
                // Nobody entered with the host: nothing to wait for.
                if (partyLoadingHoldPeers.Count == 0) return;
            }

            IsPartyLoadingHoldActive = true;
            partyLoadingHoldCycle = cycle;
            partyLoadingHoldStartedAt = Time.realtimeSinceStartup;
            partyLoadingHoldEndingAt = -1f;
            nextPartyLoadingHoldCheckAt = 0f;
            partyLoadingHoldIsHost = host;
            partyLoadingHoldHoldsGameStart = false;
            partyLoadingHoldGameStartHeld = false;
            partyLoadingHoldBlackFadeHeld = false;
            partyLoadingHoldStatus = null;
            began = true;

            CreateSyncOverlay();
            SetPartyLoadingHoldStatus(host
                ? "Waiting For Other Players To Finish Loading"
                : "Loading The Starting World Data");
            CoopMod.Logger.LogInfo("[GameLoadSync] Keeping the loading screen up until every player has finished loading" +
                (host ? " (" + partyLoadingHoldPeers.Count + " joining)." : "."));
        }

        // The game start itself is never deferred (see the summary above). On
        // the host this arms the hold of the opening scene's quest check.
        partial void DeferIntroReleaseForPartyLoadingHold(object cycle,
            bool freshHostStagePrepared, ref bool deferred)
        {
            deferred = false;
            if (!IsPartyLoadingHoldActive || partyLoadingHoldEndingAt >= 0f ||
                !partyLoadingHoldIsHost ||
                !ReferenceEquals(partyLoadingHoldCycle, cycle)) return;
            partyLoadingHoldHoldsGameStart = true;
            CoopMod.Logger.LogInfo("[GameLoadSync] The opening scene waits until every player has finished loading.");
        }

        /// <summary>
        /// Called by the native QuestSystem.CheckKeyQuests prefix. True when
        /// the host's "game_start" check is held for the party; the held check
        /// runs when the loading screen goes away.
        /// </summary>
        internal bool TryHoldOpeningGameStartCheck(string key)
        {
            if (releasingHeldGameStart || !IsPartyLoadingHoldActive || !partyLoadingHoldIsHost ||
                !partyLoadingHoldHoldsGameStart ||
                !string.Equals(key, "game_start", StringComparison.Ordinal))
                return false;
            if (!partyLoadingHoldGameStartHeld)
                CoopMod.Logger.LogInfo("[GameLoadSync] Holding the opening scene until every player has finished loading.");
            partyLoadingHoldGameStartHeld = true;
            return true;
        }

        /// <summary>
        /// Called by the native LoadingGUI.ShowBlackBackground prefix. The game
        /// fades its black screen 0.1 s after the "game_start" check, once the
        /// opening scene has the camera; while that check is held, so is the fade.
        /// </summary>
        internal bool TryHoldOpeningBlackFade()
        {
            if (!IsPartyLoadingHoldActive || !partyLoadingHoldIsHost || !partyLoadingHoldGameStartHeld)
                return false;
            partyLoadingHoldBlackFadeHeld = true;
            return true;
        }

        private void RunHeldOpeningGameStart(bool fadeBlack)
        {
            QuestSystem quests = null;
            try { quests = MainGame.game_started ? MainGame.me?.save?.quests : null; }
            catch (Exception) { quests = null; }
            if (quests == null)
            {
                CoopMod.Logger.LogWarning("[GameLoadSync] The held opening scene could not start: the world is not running.");
            }
            else
            {
                CoopMod.Logger.LogInfo("[GameLoadSync] Starting the opening scene now that every player has loaded.");
                releasingHeldGameStart = true;
                try { quests.CheckKeyQuests("game_start"); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] The held opening scene failed to start: " + ex.Message);
                }
                finally { releasingHeldGameStart = false; }
            }
            if (!fadeBlack) return;
            try
            {
                GJTimer.AddTimer(0.1f, () =>
                {
                    try { LoadingGUI.ShowBlackBackground(false, true); }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning("[GameLoadSync] The held black screen could not fade: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[GameLoadSync] The held black screen could not be scheduled: " + ex.Message);
            }
        }

        partial void TickPartyLoadingHold()
        {
            if (!IsPartyLoadingHoldActive) return;
            object cycle = partyLoadingHoldCycle;
            if (!IsCurrentWorldEntryCycle(cycle))
            {
                // The world entry failed or was replaced; its own path owns the
                // screen from here.
                ClearPartyLoadingHold();
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (partyLoadingHoldEndingAt >= 0f)
            {
                // The fade-out normally calls back; never let a lost callback
                // keep the opening scene from starting.
                if (now - partyLoadingHoldEndingAt >= PartyLoadingHoldFadeSeconds)
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] The loading screen did not report its fade-out; continuing.");
                    FinishPartyLoadingHold(cycle);
                }
                return;
            }

            // Steam roster/name reads are slow under Wine; four checks a second.
            if (now < nextPartyLoadingHoldCheckAt) return;
            nextPartyLoadingHoldCheckAt = now + 0.25f;
            float held = now - partyLoadingHoldStartedAt;
            string waitingFor;
            bool settled = partyLoadingHoldIsHost
                ? ArePartyLoadingHoldPeersSettled(out waitingFor)
                : IsLocalPartyLoadSettled(out waitingFor);
            if (!settled && held < PartyLoadingHoldMaxSeconds)
            {
                if (partyLoadingHoldIsHost && !string.IsNullOrEmpty(waitingFor))
                    SetPartyLoadingHoldStatus("Waiting For " + waitingFor + " To Finish Loading");
                if (!IsOverlayVisible) CreateSyncOverlay();
                return;
            }
            if (settled)
                CoopMod.Logger.LogInfo("[GameLoadSync] Every player has finished loading after " +
                    held.ToString("0.0") + " s; showing the world.");
            else
                CoopMod.Logger.LogWarning("[GameLoadSync] Still waiting for " + (waitingFor ?? "the starting world data") +
                    " after " + (int)held + " s; showing the world anyway.");
            EndPartyLoadingHold(cycle);
        }

        partial void ResetPartyLoadingHold() => ClearPartyLoadingHold();

        private void ClearPartyLoadingHold()
        {
            IsPartyLoadingHoldActive = false;
            partyLoadingHoldCycle = null;
            partyLoadingHoldEndingAt = -1f;
            partyLoadingHoldHoldsGameStart = false;
            partyLoadingHoldGameStartHeld = false;
            partyLoadingHoldBlackFadeHeld = false;
            partyLoadingHoldStatus = null;
            partyLoadingHoldPeers.Clear();
        }

        private void SetPartyLoadingHoldStatus(string status)
        {
            if (string.Equals(partyLoadingHoldStatus, status, StringComparison.Ordinal)) return;
            partyLoadingHoldStatus = status;
            UpdateStatusText(status);
        }

        private void EndPartyLoadingHold(object cycle)
        {
            partyLoadingHoldEndingAt = Time.realtimeSinceStartup;
            bool shown;
            try { shown = LoadingGUI.is_shown; }
            catch (Exception) { shown = false; }
            if (shown)
            {
                try
                {
                    LoadingGUI.Hide(() => FinishPartyLoadingHold(cycle));
                    return;
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] Could not hide the loading screen: " + ex.Message);
                }
            }
            FinishPartyLoadingHold(cycle);
        }

        private void FinishPartyLoadingHold(object cycle)
        {
            if (!IsPartyLoadingHoldActive || !ReferenceEquals(partyLoadingHoldCycle, cycle)) return;
            bool runGameStart = partyLoadingHoldGameStartHeld;
            bool fadeBlack = partyLoadingHoldBlackFadeHeld;
            ClearPartyLoadingHold();
            if (!isWaitingForSync && !saveTransferPresentationActive && !stateBaselineHoldActive)
            {
                RestoreNativeLoadingLabel();
                HideSyncOverlay();
            }
            if (runGameStart && IsCurrentWorldEntryCycle(cycle))
                RunHeldOpeningGameStart(fadeBlack);
        }

        private bool ArePartyLoadingHoldPeersSettled(out string waitingFor)
        {
            waitingFor = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (online == null || !online.IsHost) return true;
            List<string> names = null;
            foreach (CSteamID peer in partyLoadingHoldPeers)
            {
                // A player who left is no longer waited for.
                if (lobby == null || !lobby.IsCurrentLobbyMember(peer)) continue;
                if (online.IsPeerJoinSettled(peer.m_SteamID)) continue;
                if (names == null) names = new List<string>();
                names.Add(PartyLoadingHoldPeerName(peer));
            }
            if (names == null) return true;
            waitingFor = string.Join(", ", names.ToArray());
            return false;
        }

        private static bool IsLocalPartyLoadSettled(out string waitingFor)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool settled = online == null || online.IsLocalJoinSettled();
            waitingFor = settled ? null : "the starting world data";
            return settled;
        }

        private static string PartyLoadingHoldPeerName(CSteamID peer)
        {
            try
            {
                string name = SteamFriends.GetFriendPersonaName(peer);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch (Exception) { }
            return "Another Player";
        }
    }
}
