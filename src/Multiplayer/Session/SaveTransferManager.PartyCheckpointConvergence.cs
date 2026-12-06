using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Production hook from the authenticated receiver checkpoint offer into the
    // coordinator's bounded later-head observer. The offer has already passed the
    // exact sender/session/attempt/support checks; this hook only hands those
    // objects to the coordinator. It sends nothing and changes no transfer state.
    public static partial class SaveTransferManager
    {
        static partial void NoteClientPartyCheckpointOffer(
            PendingCheckpointTransferRequest row, CampaignRevisionReference reference)
        {
            if (row == null || reference == null || row.Session == null ||
                row.Attempt == null || row.Request == null)
                return;
            OnlineCoopManager.Instance?.NoteClientPartyCheckpointOffer(row.Session,
                row.Attempt, row.Request.Actor.m_SteamID, reference);
        }
    }
}
