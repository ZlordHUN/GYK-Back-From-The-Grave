using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's side of worker.zombie:v1 (notes FI, FL, FM). It asks the host to create the crafted worker once, for
    /// one start of a craft's end script. Nothing is created here: the member applies only its own personal part, and the
    /// worker reaches every game through the host's worker registry.
    /// </summary>
    internal static class ZombieWorkerSend
    {
        /// <summary>No answer came back (the request failed or the host did not answer).</summary>
        public const byte NoAnswerCode = 0;

        /// <summary>
        /// Sends one Create with a fresh intent. False, with the reason, when nothing was sent. The callback runs once with
        /// the answer code, or <see cref="NoAnswerCode"/>.
        /// </summary>
        internal static bool TrySend(
            long stationUniqueId,
            string scriptName,
            ulong nonce,
            Action<byte> onAnswer,
            out string reason)
        {
            reason = null;
            if (!ZombieWorkerWire.TryEncodeCreatePayload(stationUniqueId, scriptName, nonce, out byte[] payload))
            {
                reason = "the craft is not a zombie creation";
                return false;
            }

            return SendPayload(payload, onAnswer, out reason);
        }

        /// <summary>
        /// Sends one Link or Take (<see cref="ZombieWorkerWire.LinkOperation"/> or <see cref="ZombieWorkerWire.TakeOperation"/>)
        /// with a fresh intent (notes FI, FL; decision 111). False, with the reason, when nothing was sent. The callback runs
        /// once with the answer code, or <see cref="NoAnswerCode"/>.
        /// </summary>
        internal static bool TrySendLinkOrTake(
            byte operation,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce,
            Action<byte> onAnswer,
            out string reason)
        {
            reason = null;
            if (!ZombieWorkerWire.TryEncodeLinkOrTakePayload(operation, targetUniqueId, workerUniqueId, nonce, out byte[] payload))
            {
                reason = "the request is not a zombie link or take";
                return false;
            }

            return SendPayload(payload, onAnswer, out reason);
        }

        private static bool SendPayload(byte[] payload, Action<byte> onAnswer, out string reason)
        {
            reason = null;
            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                reason = "the host command path is not open";
                return false;
            }

            if (!ZombieWorkerWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
            {
                reason = "the request has no trigger identity";
                return false;
            }

            var pending = new Pending(onAnswer);
            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    pending.HandleCreateAnswer,
                    out byte[] message, out HostCommandClientFailure failure))
            {
                reason = "request not sent: " + failure;
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        /// <summary>A fresh nonzero nonce for one start of the end script.</summary>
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

            internal void HandleCreateAnswer(HostCommandOutcome answer)
            {
                if (onAnswer == null)
                    return;
                if (answer == null || answer.Kind != HostCommandOutcomeKind.Completed || answer.Result == null ||
                    (answer.Result.Disposition != HostCommandDisposition.Committed &&
                     answer.Result.Disposition != HostCommandDisposition.Rejected) ||
                    !ZombieWorkerWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code))
                {
                    onAnswer(NoAnswerCode);
                    return;
                }

                onAnswer(code);
            }
        }
    }
}
