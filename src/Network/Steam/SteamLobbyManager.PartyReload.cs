using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    // The host's in-game Load for the whole party (PartyReload). One lobby
    // session holds one world, so the host ends the session and begins a new
    // one in the same Steam lobby before the members come back.
    public partial class SteamLobbyManager
    {
        /// <summary>
        /// Lobby data the host sets to ask every member in its running world to
        /// leave for a reload. Only the lobby owner can write lobby data.
        /// </summary>
        internal const string PartyReloadRequestKey = "party_reload";

        /// <summary>
        /// Lobby data the host sets, to the same token, once its new session
        /// is ready for the members to rejoin.
        /// </summary>
        internal const string PartyReloadReadyKey = "party_reload_ready";

        private bool partyReloadSessionEnded;

        /// <summary>
        /// Ends the lobby's session the way LeaveLobby does, without leaving
        /// the Steam lobby: the epoch, transport nonce, actor bindings and peer
        /// admissions go. Called from the host's exit, at the point a normal
        /// exit leaves the lobby, so the teardown runs while the world it
        /// releases still exists.
        /// </summary>
        internal void EndHostedSessionForPartyReload()
        {
            SteamFrameCache.InvalidateMembers();
            if (!ReferenceEquals(Instance, this) || !isInLobby || !isHost ||
                currentLobbyID == CSteamID.Nil)
                return;
            CSteamID lobby = currentLobbyID;
            CoopMod.Logger.LogInfo("[PartyReload] Ending the session in lobby " + lobby.m_SteamID +
                " and keeping the lobby");
            OnlineCoopManager.Instance?.ClearSoloHostProjectionOnTeardown();
            SteamP2PManager.CancelPendingLobbyLookup();
            ClearActorOperationSessionLobbyMetadata(lobby);
            SessionLogContext.EndLobby("party_reload");
            GraveyardKeeperCoop.Patches.CutsceneSyncPatches.EndObservedPresentationForLobbyExit("party_reload");
            SteamP2PManager.Instance?.ClearLobbySession();
            reliableTransportLobbyID = CSteamID.Nil;
            pendingMemberCompatibilityChecks.Clear();
            validatedMemberCompatibility.Clear();
            deferredRunningLobbyMembers.Clear();
            nextActorOperationSessionValidationAt = 0f;
            actorOperationSessionTransientFailureCount = 0;
            actorOperationSessionTransientRetryPending = false;
            partyReloadSessionEnded = true;
        }

        /// <summary>
        /// Begins a new session in the kept lobby, as OnLobbyCreated does: a
        /// new epoch is published and a new transport session opened. Host
        /// only, out of the world. Members still in the lobby find the new
        /// epoch on their next lobby-data check and must join again.
        /// </summary>
        internal bool TryBeginHostedSessionForPartyReload(out string failure)
        {
            failure = null;
            if (!isInLobby || !isHost || currentLobbyID == CSteamID.Nil)
            {
                failure = "not hosting a lobby";
                return false;
            }
            if (MainGame.game_started)
            {
                failure = "the host's world is still running";
                return false;
            }
            CSteamID lobby = currentLobbyID;
            if (SteamMatchmaking.GetLobbyOwner(lobby) != SteamUser.GetSteamID())
            {
                failure = "this player no longer owns the lobby";
                return false;
            }
            // The exit normally ended the old session already.
            if (!partyReloadSessionEnded)
                EndHostedSessionForPartyReload();
            partyReloadSessionEnded = false;

            CoopMod.Logger.LogInfo("[PartyReload] Beginning a new session in lobby " + lobby.m_SteamID +
                " (" + GetLobbyMemberCount() + " member(s) in it)");
            if (!TryCreateAndAdvertiseActorOperationSession(lobby, out string sessionFailure))
            {
                failure = "the new session was refused (" + sessionFailure + ")";
                return false;
            }
            if (!InitializeReliableTransport(lobby))
            {
                failure = "the new transport session did not start";
                return false;
            }
            SessionLogContext.BeginHostLobby(lobby);
            UpdateLobbyStatus(LobbyStatusInLobby);
            CoopMod.Logger.LogInfo("[PartyReload] The new session is open in lobby " + lobby.m_SteamID);
            return true;
        }
    }
}
