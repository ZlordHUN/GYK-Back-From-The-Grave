using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        internal bool IsRedEyeIntroFormationActive =>
            IsOnlineCoopEnabled && redEyeIntroFormation != null;

        // The real local player still belongs to the vanilla FlowScript. Only
        // its visible duplicate and registered remote avatars belong to this
        // formation; NPCs and unrelated cutscenes retain their normal writers.
        internal bool IsRedEyeFormationPresentationPlayer(PlayerComponent player)
        {
            RedEyeIntroFormationState state = redEyeIntroFormation;
            if (!IsRedEyeIntroFormationActive || player == null ||
                player == state.LocalSourcePlayer)
                return false;

            if (player == state.LocalPresentationPlayer || player == remotePlayer)
                return true;

            foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
            {
                if (peer?.Player == player)
                    return true;
            }
            return false;
        }

        // Parity is still received while presentation is held. Keep its latest
        // valid facing for release, but never stamp it into the scene's animator.
        private bool HoldRedEyeFormationFacing(CSteamID peer, Vector2 direction)
        {
            if (peer == CSteamID.Nil)
                return false;
            if (peer == remotePlayerSteamID)
            {
                if (!IsRedEyeFormationPresentationPlayer(remotePlayer))
                    return false;
                if (direction.sqrMagnitude > 0.0001f)
                    remoteDirection = direction;
                return true;
            }

            if (!secondaryRemotePeers.TryGetValue(peer.m_SteamID,
                    out SecondaryRemotePeer secondary) ||
                !IsRedEyeFormationPresentationPlayer(secondary?.Player))
                return false;

            if (direction.sqrMagnitude > 0.0001f)
                secondary.Direction = direction;
            return true;
        }

        private void InvalidateRemoteFacingAfterFormation()
        {
            // The actual animator now holds the formation's facing, even when
            // the last received direction equals the pre-formation cache. Force
            // the next ordinary animation tick to apply that received direction.
            lastAppliedRemoteDirection = Vector2.zero;
            foreach (SecondaryRemotePeer peer in secondaryRemotePeers.Values)
            {
                if (peer != null)
                    peer.AppliedDirection = Vector2.zero;
            }
        }
    }
}
