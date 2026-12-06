using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's side of tavern.idle-lock:v1 (note FG part 3). A guest's talk to a tavern visitor locks an idle point on the
    /// guest's copy; this sends the same lock to the host once. Nothing is applied here: the host's tavern snapshot carries
    /// the host's result to every member.
    /// </summary>
    internal static class TavernIdleLockSend
    {
        /// <summary>Sends one idle-lock request with a fresh intent. False when nothing was sent.</summary>
        public static bool Send(string graph, uint nodeIndex, int pointNumber, long visitorUniqueId)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
                return false;

            ulong nonce = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            if (nonce == 0UL)
                nonce = 1UL;
            if (!TavernIdleLockWire.TryEncodePayload(graph, nodeIndex, pointNumber, visitorUniqueId, nonce, out byte[] payload) ||
                !TavernIdleLockWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                return false;
            }

            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(), HandleAnswer,
                    out byte[] message, out HostCommandClientFailure _))
            {
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>The host's answer is not applied here. A refused or missing answer leaves the host's tavern snapshot to correct the copy.</summary>
        private static void HandleAnswer(HostCommandOutcome answer)
        {
        }
    }
}
