using System;
using System.Globalization;
using GraveyardKeeperCoop.LocalCoop;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamLobbyManager
    {
        // Retain a cancelled call until Steam resolves it so a late success can
        // be left without ever installing a character or enabling gameplay.
        // At most one native request may be outstanding, including cancellation.
        private sealed class PendingLobbyJoin
        {
            public CSteamID LobbyId;
            public bool Cancelled;
            public CallResult<LobbyEnter_t> Result;
        }

        private PendingLobbyJoin pendingLobbyJoin;

        public void JoinLobby(CSteamID lobbyID)
        {
            if (!TryJoinLobby(lobbyID, out string failure))
            {
                // A duplicate request must not cancel the join/session already
                // in progress through the browser's rejection cleanup.
                if (isInLobby || pendingLobbyJoin != null || isJoining)
                    ShowUserDialog(failure);
                else
                    RejectJoinAttempt(failure, leaveLobby: false);
            }
        }

        private bool TryJoinLobby(CSteamID lobbyID, out string failure)
        {
            if (!TryValidateLobbyJoinRequest(lobbyID, out failure))
                return false;

            // Status is useful for the lobby UI, but it is not join authority:
            // a running lobby may accept a newcomer through the explicit
            // Ready -> Join Game request after host-side slot/session checks.
            // Empty or stale cached metadata therefore never blocks JoinLobby.
            LobbyJoinStatusReadiness cachedJoinReadiness =
                RunningWorldJoinAdmission.Readiness(
                    SteamMatchmaking.GetLobbyData(lobbyID, "status"));
            if (cachedJoinReadiness == LobbyJoinStatusReadiness.Unknown)
                CoopMod.Logger.LogInfo(
                    $"[LOBBY] Cached status is unavailable for {lobbyID}; " +
                    "authoritative lobby admission will validate it after enter");

            // A join retires the previous session's settings; the host's token
            // replaces them once the native request starts. The client's own
            // configuration is not part of admission.

            // Best-effort preflight for lobby-browser/LAN entries where Steam has
            // already cached lobby metadata. Invite/rich-presence joins may not have
            // data yet, so OnLobbyEnter repeats this check authoritatively.
            string knownHostVersion =
                SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataModVersion);
            if (!string.IsNullOrEmpty(knownHostVersion) &&
                !TryValidateHostModVersion(
                    knownHostVersion,
                    out string versionRejectMessage))
            {
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Refusing to join lobby {lobbyID}: " +
                    versionRejectMessage.Replace('\n', ' '));
                failure = versionRejectMessage;
                return false;
            }

            string knownHostProtocol =
                SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataProtocolRevision);
            if (!string.IsNullOrEmpty(knownHostProtocol) &&
                !TryValidateHostProtocolRevision(
                    knownHostProtocol,
                    out string protocolRejectMessage))
            {
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Refusing to join lobby {lobbyID}: " +
                    protocolRejectMessage.Replace('\n', ' '));
                failure = protocolRejectMessage;
                return false;
            }

            string knownHostGameBuild =
                SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataGameBuild);
            if (!string.IsNullOrEmpty(knownHostGameBuild) &&
                !TryValidateHostGameBuild(
                    knownHostGameBuild,
                    out string gameBuildRejectMessage))
            {
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Refusing to join lobby {lobbyID}: " +
                    gameBuildRejectMessage.Replace('\n', ' '));
                failure = gameBuildRejectMessage;
                return false;
            }

            string knownAuthorityConfig =
                SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataAuthorityConfig);
            if (!string.IsNullOrEmpty(knownAuthorityConfig) &&
                !TryValidateHostAuthorityConfig(
                    knownAuthorityConfig,
                    out string authorityConfigRejectMessage))
            {
                CoopMod.Logger.LogWarning(
                    $"[LOBBY] Refusing to join lobby {lobbyID}: " +
                    authorityConfigRejectMessage.Replace('\n', ' '));
                failure = authorityConfigRejectMessage;
                return false;
            }

            string knownDLCRequirements = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataDLC);
            if (!string.IsNullOrEmpty(knownDLCRequirements) &&
                !TryValidateDLCRequirements(knownDLCRequirements, out string dlcRejectMessage))
            {
                CoopMod.Logger.LogWarning($"[LOBBY] Refusing to join lobby {lobbyID}: {dlcRejectMessage}");
                failure = dlcRejectMessage;
                return false;
            }

            if (!StartRequestedLobbyJoin(lobbyID, out failure))
                return false;

            // The token was validated above when it was present; bind the host's
            // settings now so the joining client adopts them before admission.
            if (!string.IsNullOrEmpty(knownAuthorityConfig))
                SessionAuthorityConfig.TryBindHost(knownAuthorityConfig, out _);
            return true;
        }

        public bool TryGetHostedLobbyJoinId(out string lobbyId, out string failure)
        {
            lobbyId = string.Empty;
            if (!TryGetHostedLobbyJoinTarget(out CSteamID target, out failure))
                return false;
            lobbyId = target.m_SteamID.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        public bool TryGetHostedLobbyJoinCode(out string code, out string failure)
        {
            code = string.Empty;
            if (!TryGetHostedLobbyJoinTarget(out CSteamID target, out failure))
                return false;
            code = SteamLobbyCode.Format(target);
            return code.Length != 0;
        }

        private bool TryGetHostedLobbyJoinTarget(out CSteamID target, out string failure)
        {
            target = CSteamID.Nil;
            failure = string.Empty;
            if (!SteamManager.Initialized || !SteamUser.BLoggedOn())
                failure = "Steam must be connected. Invisible is supported; Offline Mode is not.";
            else if (!isInLobby || !isHost || !SteamLobbyJoinTarget.IsLobbyId(currentLobbyID))
                failure = "Only the host of an active lobby can share its lobby code.";
            else if (currentSessionVisibility == ModConfig.SessionVisibility.Private)
                failure = "Private lobbies require a Steam invitation. Use Invite Friends.";
            else if (SteamMatchmaking.GetLobbyOwner(currentLobbyID) != SteamUser.GetSteamID())
                failure = "The lobby owner changed. Reopen the lobby before sharing it.";
            else
                target = currentLobbyID;
            return target != CSteamID.Nil;
        }

        public bool TryJoinLobbyId(string input, out string failure)
        {
            if (!SteamLobbyJoinTarget.TryParseLobbyId(input, out CSteamID lobbyId))
            {
                failure = "Enter the lobby code or numeric Lobby ID shared by the host, not their Steam player ID.";
                return false;
            }
            return TryJoinLobby(lobbyId, out failure);
        }

        private bool TryValidateLobbyJoinRequest(CSteamID lobbyId, out string failure)
        {
            failure = string.Empty;
            if (!SteamManager.Initialized || !SteamUser.BLoggedOn())
                failure = "Steam must be connected. Invisible is supported; Offline Mode is not.";
            // Owner decision 71: refused before any Steam join request is made.
            else if (!LocalCoopOnlineMixPolicy.Allows(CurrentLocalCoopMixState(), LocalCoopOnlineEntry.JoinOnlineLobby))
                failure = LocalCoopOnlineMixPolicy.RefusalMessage;
            else if (isInLobby)
                failure = "Leave the current lobby before joining another.";
            else if (pendingLobbyJoin != null)
                failure = pendingLobbyJoin.Cancelled
                    ? "The previous Steam join request is still finishing. Please retry shortly."
                    : "A Steam lobby join is already in progress.";
            else if (isJoining)
                failure = "A Steam lobby join is already in progress.";
            else if (!SteamLobbyJoinTarget.IsLobbyId(lobbyId))
                failure = "Invalid Steam lobby ID.";
            return failure.Length == 0;
        }

        private bool StartRequestedLobbyJoin(CSteamID lobbyId, out string failure)
        {
            // A joining client adopts the host's settings from lobby data; its own
            // local configuration is not part of admission and must not be able to
            // block the join.
            AuthorityConfigSnapshot.Invalidate();
            var attempt = new PendingLobbyJoin { LobbyId = lobbyId };
            pendingLobbyJoin = attempt;
            isJoining = true;
            failure = string.Empty;
            try
            {
                attempt.Result = CallResult<LobbyEnter_t>.Create(
                    (result, ioFailure) => CompleteRequestedLobbyJoin(attempt, result, ioFailure));
                SteamAPICall_t call = SteamMatchmaking.JoinLobby(lobbyId);
                if (call.m_SteamAPICall == 0)
                    throw new InvalidOperationException("Steam returned an invalid join request.");
                attempt.Result.Set(call);
                CoopMod.Logger.LogInfo($"[LOBBY] Direct Steam lobby join requested: {lobbyId}");
                return true;
            }
            catch (Exception ex)
            {
                attempt.Result?.Dispose();
                pendingLobbyJoin = null;
                isJoining = false;
                AuthorityConfigSnapshot.Invalidate();
                LeaveUnacceptedLobby(lobbyId);
                failure = "Steam could not start the lobby join. Check your connection and retry.";
                CoopMod.Logger.LogWarning($"[LOBBY] Join request failed: {ex.Message}");
                return false;
            }
        }

        private void CancelRequestedLobbyJoin()
        {
            if (pendingLobbyJoin == null)
                return;
            pendingLobbyJoin.Cancelled = true;
            isJoining = false;
            AuthorityConfigSnapshot.Invalidate();
            CoopMod.Logger.LogInfo("[LOBBY] Cancelled pending join; waiting to discard its Steam result.");
        }

        private void CompleteRequestedLobbyJoin(PendingLobbyJoin attempt, LobbyEnter_t result, bool ioFailure)
        {
            if (!ReferenceEquals(pendingLobbyJoin, attempt))
                return;
            pendingLobbyJoin = null;
            attempt.Result?.Dispose();
            isJoining = false;

            bool entered = !ioFailure && result.m_EChatRoomEnterResponse == 1;
            CSteamID returnedLobby = new CSteamID(result.m_ulSteamIDLobby);
            if (attempt.Cancelled || returnedLobby != attempt.LobbyId || ioFailure)
            {
                AuthorityConfigSnapshot.Invalidate();
                // An IO-failure payload is not reliable evidence of membership.
                // Leaving the exact requested lobby is harmless if we never
                // entered, and avoids retaining native membership on ambiguity.
                LeaveUnacceptedLobby(attempt.LobbyId);
                if (entered && returnedLobby != attempt.LobbyId &&
                    SteamLobbyJoinTarget.IsLobbyId(returnedLobby))
                    LeaveUnacceptedLobby(returnedLobby);
                if (!attempt.Cancelled)
                    RejectJoinAttempt("Steam could not complete the requested lobby join. Please retry.", leaveLobby: false);
                return;
            }
            if (!entered)
            {
                AuthorityConfigSnapshot.Invalidate();
                RejectJoinAttempt(
                    $"Cannot join this lobby (Steam error {result.m_EChatRoomEnterResponse}). " +
                    "It may have closed, become full, or require a Steam invitation.", leaveLobby: false);
                return;
            }

            // The real owner, friendship, compatibility, DLC and authenticated
            // actor/session checks remain in the existing admission path.
            OnLobbyEnter(result);
        }

        private static void LeaveUnacceptedLobby(CSteamID lobbyId)
        {
            try
            {
                SteamMatchmaking.LeaveLobby(lobbyId);
            }
            catch (Exception ex)
            {
                // Cleanup failure must never fall through into admission.
                CoopMod.Logger.LogWarning($"[LOBBY] Could not leave unaccepted native lobby {lobbyId}: {ex.Message}");
            }
        }

        private void OnLobbyEnterNotification(LobbyEnter_t result)
        {
            // CreateLobby delivers a global notification. Explicit client joins
            // are admitted only by their correlated CallResult, never twice and
            // never after Cancel from a global late notification.
            if (isHost && isInLobby && currentLobbyID.m_SteamID == result.m_ulSteamIDLobby)
                OnLobbyEnter(result);
        }
    }
}
