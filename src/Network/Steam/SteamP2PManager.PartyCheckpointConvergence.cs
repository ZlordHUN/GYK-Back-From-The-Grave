using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    // Production hooks from the authenticated host checkpoint transfer into the
    // portable party-convergence bridge. The transfer has already authenticated
    // the sender, attempt, source and session; these hooks only hand those exact
    // objects to the coordinator. They do not send a party receipt or a notice.
    public partial class SteamP2PManager
    {
        partial void NoteHostPartyCheckpointSource(HostCheckpointTransfer transfer)
        {
            AcceptedCheckpointTransferRequest request = transfer?.Request;
            HostCheckpointSourceOwner owner = transfer?.SourceOwner;
            if (request == null || request.Attempt == null || request.Session == null ||
                request.Peer.m_SteamID == 0UL || owner == null || owner.Source == null)
                return;
            var source = owner.Source;
            OnlineCoopManager.Instance?.NoteHostPartyCheckpointSelection(
                request.Attempt, request.Session, request.Peer.m_SteamID,
                source.Reference, source.Manifest);
        }

        partial void NoteHostPartyCheckpointAccepted(HostCheckpointTransfer transfer)
        {
            AcceptedCheckpointTransferRequest request = transfer?.Request;
            HostCheckpointSourceOwner owner = transfer?.SourceOwner;
            if (request == null || request.Attempt == null || request.Session == null ||
                request.Peer.m_SteamID == 0UL || owner == null || owner.Source == null)
                return;
            var source = owner.Source;
            OnlineCoopManager.Instance?.NoteHostPartyCheckpointSelectionAccepted(
                request.Attempt, request.Session, request.Peer.m_SteamID,
                source.Reference);
        }
    }
}
