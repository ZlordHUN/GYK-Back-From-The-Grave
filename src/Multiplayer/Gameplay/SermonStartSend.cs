using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of sermon.start:v1 (decision 78). A start asks the host
    /// whether this press may run the ordinary sermon. An abandon gives back an
    /// accepted start the member could not run. A begun says the member's replay
    /// ran. Only a start reports an answer. Nothing is applied here: the native
    /// press runs only on an accepting answer.
    /// </summary>
    internal static class SermonStartSend
    {
        /// <summary>No answer came back: the request failed or the host did not answer.</summary>
        public const byte NoAnswerCode = 0;

        /// <summary>A fresh press nonce. Abandon and begun reuse their start's nonce.</summary>
        internal static byte[] NewNonce()
        {
            return Guid.NewGuid().ToByteArray();
        }

        /// <summary>
        /// Sends one message of a press with a fresh intent. The callback, when
        /// given, runs once with the answer code of a start. False, with the
        /// reason, when nothing was sent.
        /// </summary>
        internal static bool TrySend(byte kind, long altarUniqueId, byte[] nonce, string zoneId,
            string prayerCraftId, Action<byte> onAnswer, out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!SermonStartWire.TryEncodePayload(kind, altarUniqueId, nonce, zoneId, prayerCraftId, out byte[] payload) ||
                !SermonStartWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the church or the prayer is not a sermon start";
                return false;
            }

            var pending = new Pending(onAnswer);
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    pending.HandleStartAnswer,
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>One request's answer receiver. It reports the host's answer once.</summary>
        private sealed class Pending
        {
            private readonly Action<byte> onAnswer;
            private bool reported;

            public Pending(Action<byte> onAnswer)
            {
                this.onAnswer = onAnswer;
            }

            internal void HandleStartAnswer(HostCommandOutcome answer)
            {
                if (onAnswer == null || reported)
                    return;
                reported = true;
                if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                    (answer.Result.Disposition != HostCommandDisposition.Committed &&
                     answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                    !SermonStartWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code))
                {
                    onAnswer(NoAnswerCode);
                    return;
                }

                onAnswer(code);
            }
        }
    }
}
