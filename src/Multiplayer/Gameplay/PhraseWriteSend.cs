using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's side of phrase.write:v1 (note FK). A guest's phrase node that no scene.write token covers asks the host
    /// to apply its campaign part once. Nothing is applied here: the guest's own copy is replaced by the host's TechSync
    /// snapshot, which carries the host's result to every member.
    /// </summary>
    internal sealed class PhraseWriteSend : IPhraseWriteTransport
    {
        /// <summary>Sends one phrase request with a fresh intent. False when nothing was sent.</summary>
        public bool Send(byte node, bool remove, uint nodeIndex, string graph, string phrase)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
                return false;

            ulong nonce = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            if (nonce == 0UL)
                nonce = 1UL;
            if (!PhraseWriteWire.TryEncodePayload(node, remove, nodeIndex, graph, phrase, nonce, out byte[] payload) ||
                !PhraseWriteWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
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

        /// <summary>The host's answer is not applied here. A refused or missing answer leaves the host's snapshot to correct the copy.</summary>
        private static void HandleAnswer(HostCommandOutcome answer)
        {
        }
    }
}
