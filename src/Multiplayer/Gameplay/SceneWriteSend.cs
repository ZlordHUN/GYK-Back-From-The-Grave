using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The guest's receiver of one scene.write:v1 answer (decisions 90 and CS). It reads the host's answer code and passes
    /// it on, and passes nothing on for an answer it cannot read. <see cref="SceneWriteGuestLive"/> builds one for each
    /// write it sends, and the answer goes to the write's log. The host's write gate is <see cref="SceneWritePolicy"/>.
    /// </summary>
    internal sealed class SceneWriteAnswerReceiver
    {
        private readonly Action<byte, long> onAnswer;

        public SceneWriteAnswerReceiver(Action<byte, long> onAnswer)
        {
            this.onAnswer = onAnswer ?? throw new ArgumentNullException(nameof(onAnswer));
            Receive = HandleWriteAnswer;
        }

        /// <summary>The handler the answer is delivered to.</summary>
        public Action<HostCommandOutcome> Receive { get; }

        private void HandleWriteAnswer(HostCommandOutcome answer)
        {
            if (answer != null && answer.Kind == HostCommandOutcomeKind.Completed && answer.Result != null &&
                (answer.Result.Disposition == HostCommandDisposition.Committed ||
                 answer.Result.Disposition == HostCommandDisposition.Rejected) &&
                SceneWriteWire.TryReadAnswer(answer.Result.GetCanonicalResult(), out byte code, out long spawnedId))
            {
                onAnswer(code, spawnedId);
            }
        }
    }
}
