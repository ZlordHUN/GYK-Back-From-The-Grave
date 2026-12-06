using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The order of an approval (decisions 89-92). The book commits the approval first (<see cref="SceneStartBook.TryApprove"/>
    /// stages it). The host sends the approval notice only after the dispatcher has committed the sender's answer as an
    /// accepted start. Any other answer for the staged start revokes it: the copy is ended and nothing is sent.
    /// </summary>
    internal static class SceneStartDispatch
    {
        /// <summary>
        /// Called once for each result the host sends back to a member. <paramref name="resultMessage"/> is the opcode 131
        /// message that was sent.
        /// </summary>
        public static void Deliver(ulong recipient, byte[] resultMessage, SceneStartBook book,
            ISceneStartApprovalFanOut fanOut)
        {
            if (book == null || !book.TryTakePending(recipient, out SceneStartBook.PendingApproval pending))
                return;

            if (!IsCommittedAcceptance(resultMessage))
            {
                book.EndScene(pending.Scene);
                return;
            }

            if (fanOut != null)
                fanOut.SendApproval(pending.Runner, pending.Scene, pending.Nonce, pending.Generation, pending.Sequence);
        }

        private static bool IsCommittedAcceptance(byte[] resultMessage)
        {
            return resultMessage != null &&
                HostCommandMessageCodec.TryDecodeResult(resultMessage, resultMessage.Length, out HostCommandResult result,
                    out HostCommandCodecFailure _) &&
                result != null &&
                result.Disposition == HostCommandDisposition.Committed &&
                SceneStartWire.TryReadAnswer(result.GetCanonicalResult(), out byte code) &&
                code == SceneStartWire.AcceptedCode;
        }
    }
}
