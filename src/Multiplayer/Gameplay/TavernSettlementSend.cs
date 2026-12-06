using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of tavern.settlement:v1 (notes FG). It asks the host to settle one cashbox or one event
    /// report, or to give back a window's lease, and reports the answer once. Nothing is applied here: the member's
    /// window opens and its purse is credited only on a grant.
    /// </summary>
    internal static class TavernSettlementSend
    {
        /// <summary>No answer came back (the request failed or the host did not answer).</summary>
        public const byte NoAnswerCode = 0;

        /// <summary>The live host inputs of the tavern route: the campaign part, the registry's holder and the host clock.</summary>
        internal static TavernSettlementHostSeams LiveHostSeams()
        {
            return new TavernSettlementHostSeams(
                TavernSettlementLive.Effects,
                SteamIdCharacterResolver.TryResolveWorkstationHolder,
                () => SteamP2PManager.HostCommandNowTicks() / 10000000f);
        }

        /// <summary>
        /// Sends one settlement or close with a fresh intent. The callback runs once with the answer code, the lease
        /// revision and the granted amount. False, with the reason, when nothing was sent.
        /// </summary>
        internal static bool TrySend(
            byte kind,
            long targetUniqueId,
            uint revision,
            string eventId,
            ulong nonce,
            Action<byte, uint, float> onAnswer,
            out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!TavernSettlementWire.TryEncodePayload(kind, targetUniqueId, revision, eventId, nonce, out byte[] payload) ||
                !TavernSettlementWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the target is not a tavern settlement";
                return false;
            }

            var pending = new Pending(onAnswer);
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    pending.HandleSettlementAnswer,
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>A fresh nonzero nonce for one window open.</summary>
        internal static ulong NewNonce()
        {
            ulong nonce = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
            return nonce == 0UL ? 1UL : nonce;
        }

        /// <summary>One request's answer receiver. It reports the host's answer once.</summary>
        private sealed class Pending
        {
            private readonly Action<byte, uint, float> onAnswer;

            public Pending(Action<byte, uint, float> onAnswer)
            {
                this.onAnswer = onAnswer;
            }

            internal void HandleSettlementAnswer(HostCommandOutcome answer)
            {
                if (onAnswer == null)
                    return;
                if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                    (answer.Result.Disposition != HostCommandDisposition.Committed &&
                     answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                    !TavernSettlementWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code, out uint revision,
                        out float amount))
                {
                    onAnswer(NoAnswerCode, 0U, 0f);
                    return;
                }

                onAnswer(code, revision, amount);
            }
        }
    }
}
