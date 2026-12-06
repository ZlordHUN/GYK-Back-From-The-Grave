using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed partial class ReceivedSaveLoadCallbackBinding
    {
        /// <summary>
        /// Confirms that this exact admitted received-save callback is installing the current member's
        /// host campaign. Kept out of the portable callback lifecycle file because it binds game and Steam state.
        /// </summary>
        internal bool IsCurrentRemoteCampaignLoad(GameSave save,
            out ActorOperationSessionBinding session)
        {
            session = null;
            WorldEntryLoadAttempt attempt = capturedWorldEntryAttempt;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding capturedSession = transport?.WorldEntryAdmissionSession;
            if (save == null || !ReferenceEquals(CurrentCallback, this) || !NativeLoadAdmitted ||
                attempt == null || capturedSession == null ||
                capturedSession.Role != ActorOperationSessionRole.Client ||
                capturedSession.LocalActorSteamId == 0UL ||
                capturedSession.LocalActorSteamId == capturedSession.HostSteamId ||
                attempt.SessionEpoch == 0UL || attempt.SessionEpoch != capturedSession.Epoch ||
                !attempt.MatchesSession(capturedSession) ||
                capturedSession.LocalActorSteamId != SteamUser.GetSteamID().m_SteamID ||
                !ReferenceEquals(MainGame.me?.save, save) || !IsCurrentAndPublished())
                return false;

            if (!ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, capturedSession) ||
                !ReferenceEquals(CurrentCallback, this) || !NativeLoadAdmitted ||
                !ReferenceEquals(MainGame.me?.save, save))
                return false;

            session = capturedSession;
            return true;
        }
    }
}
