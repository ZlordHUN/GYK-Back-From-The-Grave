using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Closes a recovery-owner query after its actor/lobby callbacks have
        // completed. This is identity-only: it cannot establish recovery by
        // itself and must always follow IsWorldEntryNativeReadRecoveryOwner.
        internal bool IsWorldEntryNativeReadRecoveryOwnerPassive(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            SteamLobbyManager expectedLobby, ulong expectedLobbyId,
            bool expectedInLobby,
            ActorOperationSessionBinding expectedApplicationSession)
        {
            if (attempt == null || session == null ||
                !attempt.MatchesSession(session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                expectedLobby == null || !expectedInLobby ||
                expectedLobbyId != session.LobbyId ||
                !ReferenceEquals(SteamLobbyManager.Instance, expectedLobby) ||
                !expectedLobby.IsInLobby ||
                expectedLobby.CurrentLobbyID.m_SteamID != expectedLobbyId ||
                !ReferenceEquals(expectedApplicationSession, session) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId,
                    out ActorOperationSessionBinding currentApplicationSession) ||
                !ReferenceEquals(currentApplicationSession,
                    expectedApplicationSession))
                return false;

            if (ReferenceEquals(activeWorldEntryAttempt, attempt))
                return true;

            return activeWorldEntryAttempt == null &&
                ReferenceEquals(peerRevokedWorldEntryAttempt, attempt) &&
                ReferenceEquals(peerRevokedWorldEntrySession, session) &&
                peerRevokedWorldEntryGeneration == worldEntryAttemptGeneration;
        }
    }
}
