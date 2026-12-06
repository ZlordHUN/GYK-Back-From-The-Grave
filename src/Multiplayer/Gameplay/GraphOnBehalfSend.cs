using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of graph.onbehalf:v1 (note GB). It asks the host to run one reviewed object graph once, on the
    /// host's copy, for this start. Nothing runs here: the member holds the native start and sends this request.
    /// </summary>
    internal static class GraphOnBehalfSend
    {
        /// <summary>No answer came back (the request failed or the host did not answer).</summary>
        public const byte NoAnswerCode = 0;

        /// <summary>
        /// Sends one request with a fresh intent. False, with the reason, when nothing was sent. The callback runs once with
        /// the answer code, or <see cref="NoAnswerCode"/>.
        /// </summary>
        internal static bool TrySend(byte kind, long objectUniqueId, string objectId, string scriptName, ulong nonce,
            Action<byte> onAnswer, out string reason)
        {
            reason = null;
            if (!GraphOnBehalfWire.TryEncodeRequest(kind, objectUniqueId, objectId, scriptName, nonce, out byte[] payload))
            {
                reason = "the start is not a reviewed object graph";
                return false;
            }

            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!GraphOnBehalfWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the request has no trigger identity";
                return false;
            }

            var pending = new Pending(onAnswer);
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    pending.HandleAnswer, out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>A fresh nonzero nonce for one start.</summary>
        internal static ulong NewNonce()
        {
            ulong nonce = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            return nonce == 0UL ? 1UL : nonce;
        }

        /// <summary>One request's answer receiver. It reports the host's answer once.</summary>
        private sealed class Pending
        {
            private readonly Action<byte> onAnswer;

            public Pending(Action<byte> onAnswer)
            {
                this.onAnswer = onAnswer;
            }

            internal void HandleAnswer(HostCommandOutcome answer)
            {
                if (onAnswer == null)
                    return;
                if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                    (answer.Result.Disposition != HostCommandDisposition.Committed &&
                     answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                    !GraphOnBehalfWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code))
                {
                    onAnswer(NoAnswerCode);
                    return;
                }

                onAnswer(code);
            }
        }
    }
}
