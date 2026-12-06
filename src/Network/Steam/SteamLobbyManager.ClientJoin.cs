using System;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamLobbyManager
    {
        // The host pushes its save list when it admits this client. Holding the
        // join screen for that short transfer lets the lobby render with the
        // host's saves already present, instead of opening on an empty panel.
        // The wait starts once the reliable route to the host is ready (the
        // transport holds every message until then, which can itself take a few
        // seconds), and never exceeds the overall cap.
        private const float ClientLobbySaveListWaitSeconds = 3f;
        private const float ClientLobbySaveListMaxWaitSeconds = 10f;

        private bool pendingClientLobbyOpen;
        private CSteamID pendingClientLobbyOpenLobbyId;
        private CSteamID pendingClientLobbyOpenOwner;
        private string pendingClientLobbyOpenHostName;
        private FrozenLobbyAdmissionRoster pendingClientLobbyOpenRoster;
        private bool pendingClientLobbyOpenResuming;
        private float pendingClientLobbyOpenDeadline;
        private float pendingClientLobbyOpenRouteReadyAt = -1f;

        private static bool ShouldWaitForHostSaveList(string lobbyStatus)
        {
            // A running-game join has no lobby save panel to fill; keep its
            // existing admission-to-world route untouched.
            if (RunningWorldJoinAdmission.Readiness(lobbyStatus) !=
                LobbyJoinStatusReadiness.Waiting)
                return false;
            return LobbyGUI.Instance == null || !LobbyGUI.Instance.is_shown;
        }

        private void BeginPendingClientLobbyOpen(CSteamID owner, string hostName,
            FrozenLobbyAdmissionRoster roster, bool resumingFrozenRoster)
        {
            if (!pendingClientLobbyOpen ||
                pendingClientLobbyOpenLobbyId != currentLobbyID)
            {
                pendingClientLobbyOpenDeadline =
                    Time.realtimeSinceStartup + ClientLobbySaveListMaxWaitSeconds;
                pendingClientLobbyOpenRouteReadyAt = -1f;
            }
            pendingClientLobbyOpen = true;
            pendingClientLobbyOpenLobbyId = currentLobbyID;
            pendingClientLobbyOpenOwner = owner;
            pendingClientLobbyOpenHostName = hostName ?? "";
            pendingClientLobbyOpenRoster = roster;
            pendingClientLobbyOpenResuming = resumingFrozenRoster;
            // The UI treats a pending post-enter join as still joining, so the
            // join dialog's Cancel button can still retire this deferred open.
            isJoining = true;
        }

        private void CancelPendingClientLobbyOpen()
        {
            if (!pendingClientLobbyOpen) return;
            pendingClientLobbyOpen = false;
            isJoining = false;
            pendingClientLobbyOpenLobbyId = CSteamID.Nil;
            pendingClientLobbyOpenOwner = CSteamID.Nil;
            pendingClientLobbyOpenHostName = null;
            pendingClientLobbyOpenRoster = null;
            pendingClientLobbyOpenResuming = false;
            pendingClientLobbyOpenDeadline = 0f;
            pendingClientLobbyOpenRouteReadyAt = -1f;
        }

        /// <summary>
        /// Publishes the client lobby once the host's save list for this join
        /// has arrived, or once the bounded wait expires. A lobby/owner change
        /// cancels the pending open without publishing anything.
        /// </summary>
        private void PollPendingClientLobbyOpen()
        {
            if (!pendingClientLobbyOpen) return;

            if (!isInLobby || currentLobbyID == CSteamID.Nil ||
                currentLobbyID != pendingClientLobbyOpenLobbyId)
            {
                CancelPendingClientLobbyOpen();
                return;
            }

            // A transient Nil owner read must not discard the pending open; the
            // deadline still bounds the wait.
            CSteamID currentOwner = GetLobbyOwner();
            if (currentOwner == CSteamID.Nil)
            {
                if (Time.realtimeSinceStartup < pendingClientLobbyOpenDeadline)
                    return;
                CancelPendingClientLobbyOpen();
                return;
            }
            if (currentOwner != pendingClientLobbyOpenOwner)
            {
                CancelPendingClientLobbyOpen();
                return;
            }

            bool listReady = HostSaveListSync.IsHostListReadyFor(currentLobbyID);
            float now = Time.realtimeSinceStartup;
            if (pendingClientLobbyOpenRouteReadyAt < 0f &&
                HostSaveListSync.IsRouteToHostReady(
                    SteamP2PManager.Instance, pendingClientLobbyOpenOwner.m_SteamID))
                pendingClientLobbyOpenRouteReadyAt = now;
            float deadline = pendingClientLobbyOpenRouteReadyAt < 0f
                ? pendingClientLobbyOpenDeadline
                : Mathf.Min(pendingClientLobbyOpenDeadline,
                    pendingClientLobbyOpenRouteReadyAt + ClientLobbySaveListWaitSeconds);
            if (!listReady && now < deadline)
                return;

            CSteamID owner = pendingClientLobbyOpenOwner;
            string hostName = pendingClientLobbyOpenHostName ?? "";
            FrozenLobbyAdmissionRoster roster = pendingClientLobbyOpenRoster;
            bool resuming = pendingClientLobbyOpenResuming;
            bool routeWasReady = pendingClientLobbyOpenRouteReadyAt >= 0f;
            CancelPendingClientLobbyOpen();

            if (!listReady)
            {
                CoopMod.Logger.LogWarning(
                    "[LOBBY] The host's save list did not arrive in time (" +
                    (routeWasReady ? "route ready" : "no route to the host yet") +
                    "); opening the lobby with the save-list request fallback");
            }

            if (!TryRequireWaitingLobbyForClientAdmission(owner, roster, resuming))
                return;

            PublishClientLobbyAfterJoin(hostName);
        }

        private void PublishClientLobbyAfterJoin(string hostName)
        {
            CoopMod.Logger.LogInfo("[LOBBY] We are a CLIENT - transitioning to LobbyGUI...");

            if (LobbyGUI.Instance == null)
            {
                CoopMod.Logger.LogInfo("[LOBBY] Creating LobbyGUI...");
                LobbyGUI.Create();
            }
            if (LobbyGUI.Instance != null)
            {
                LobbyGUI.Instance.OpenAsClient(hostName);
            }
            else
            {
                CoopMod.Logger.LogError("[LOBBY] Failed to create LobbyGUI!");
            }

            // Notify subscribers only after the lobby is accepted. This prevents
            // side effects like host-save requests from incompatible DLC clients.
            try { OnLobbyJoined?.Invoke(currentLobbyID); }
            catch (Exception ex) { CoopMod.Logger.LogWarning($"[LOBBY] OnLobbyJoined handler threw: {ex.Message}"); }

            PostChatMessage($"[System] Joined lobby! ({GetLobbyMemberCount()} players)");
        }
    }
}
