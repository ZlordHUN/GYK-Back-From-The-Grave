using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        // A paced legacy save message is accepted only when the transport takes
        // it into a queue; a refusal is offered again by the outgoing transfer.
        static partial void SendSaveLaneMessage(CSteamID client, string message,
            ref bool handled, ref bool accepted)
        {
            handled = true;
            accepted = Network.SteamP2PManager.Instance?.SendP2PMessage(client, message) == true;
        }
    }
}
