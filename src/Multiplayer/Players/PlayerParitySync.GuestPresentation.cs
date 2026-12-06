using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The receive side of the guest presentation lane (opcode 138, decisions B3 and D2). A client takes the pose,
    // carried item and area facts of another client straight from that client, through the same immutable
    // presentation, router and action receipts as the host's parity snapshot. The decisions are in
    // GuestPresentationReceiver, which the portable suites compile; this partial only reads the live game and the
    // transport. Nothing here touches campaign state, and the host never takes the lane.
    public partial class PlayerParitySync
    {
        // The per-origin floor of the lane. Released with the peer (OnPeerLeftLobby) and with the sync (DisableSync).
        private readonly GuestPresentationReceiver guestPresentation = new GuestPresentationReceiver();
        private SteamP2PManager guestPresentationTransport;

        // Subscribed while the sync is enabled, apart from the parity subscription: the lane is not part of the
        // receiver-readiness proof of campaign baselines.
        private void SubscribeGuestPresentation()
        {
            UnsubscribeGuestPresentation();
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null)
                return;
            transport.OnGuestPresentationReceived += OnGuestPresentationReceived;
            guestPresentationTransport = transport;
        }

        private void UnsubscribeGuestPresentation()
        {
            SteamP2PManager transport = guestPresentationTransport;
            guestPresentationTransport = null;
            if (transport != null)
                transport.OnGuestPresentationReceived -= OnGuestPresentationReceived;
        }

        private void OnGuestPresentationReceived(CSteamID senderID, byte[] body)
        {
            // Only a client takes the lane. The role is read again by the receiver from the bound session.
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!isSyncEnabled || onlineCoop == null || transport == null ||
                !ReferenceEquals(transport, guestPresentationTransport) ||
                !onlineCoop.IsOnlineCoopEnabled || onlineCoop.IsHost || !MainGame.game_started)
                return;

            GuestPresentationOutcome outcome = guestPresentation.Receive(
                transport.CreateGuestPresentationAuthority(),
                onlineCoop,
                senderID.m_SteamID,
                body,
                lastAppliedActionReceiptByOrigin);
            if (outcome != GuestPresentationOutcome.Applied)
                transport.LogGuestPresentationRefusal(senderID, outcome);
        }
    }
}
