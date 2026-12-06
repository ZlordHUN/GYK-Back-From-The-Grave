using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The member side of quest.task-state:v1. The member's game sets the task
    /// locally at once; this sends the host the request with one fresh intent and
    /// the expected task revision, and resends it once when the host refuses it
    /// as stale. The resend names the host's revision and carries a fresh intent,
    /// so it goes through every host check again. A second stale answer is
    /// reported and dropped. The report, the retry bound and the answer reader are
    /// the quest lifecycle member helper's (QuestLifecycleMemberRequests); only the
    /// payload and the stale rule differ. No native call is made here.
    /// </summary>
    public static class QuestTaskStateMemberRequests
    {
        /// <summary>The stale answer code: the ledger's StaleRevision result.</summary>
        public static readonly byte StaleAnswer = (byte)QuestTaskResult.StaleRevision;

        /// <summary>True for a stale answer while the request has resends left. The task revision may be zero (no row).</summary>
        public static bool ShouldRetry(byte answer, int retriesMade)
        {
            return answer == StaleAnswer &&
                retriesMade >= 0 && retriesMade < QuestLifecycleMemberRequests.MaximumAutomaticRetries;
        }

        /// <summary>
        /// Sends one request through the client sender. transmit carries the encoded frame to the host. The answer is
        /// read in the sender's completion callback, which reports it, and resends once when ShouldRetry holds. False
        /// when the request could not be built or tracked; nothing was sent then.
        /// </summary>
        public static bool TrySend(
            HostCommandClientSender sender,
            Action<byte[]> transmit,
            Func<long> nowTicks,
            string npcId,
            string taskId,
            QuestTaskState state,
            ulong expectedRevision,
            int retriesMade,
            Action<QuestLifecycleMemberReport> report,
            out HostCommandClientFailure failure)
        {
            failure = HostCommandClientFailure.RequestRejected;
            if (sender == null || transmit == null || nowTicks == null || report == null)
                return false;
            if (!QuestTaskStateWire.TryEncodePayload(npcId, taskId, state, expectedRevision, out byte[] payload) ||
                !QuestTaskStateWire.TryDeriveTriggerIdentity(payload, out ActorOperationTriggerIdentity trigger))
                return false;

            // One intent for each send. A resend is a new send, so it carries a new intent.
            byte[] intentId = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intentId, nowTicks(),
                    answer => OnAnswer(sender, transmit, nowTicks, npcId, taskId, state, retriesMade, report, answer),
                    out byte[] message, out failure))
                return false;

            transmit(message);
            return true;
        }

        private static void OnAnswer(
            HostCommandClientSender sender,
            Action<byte[]> transmit,
            Func<long> nowTicks,
            string npcId,
            string taskId,
            QuestTaskState state,
            int retriesMade,
            Action<QuestLifecycleMemberReport> report,
            HostCommandOutcome answer)
        {
            var result = new QuestLifecycleMemberReport { RetriesMade = retriesMade };
            if (!QuestLifecycleMemberRequests.TryReadAnswer(answer, out byte code, out ulong revision))
            {
                report(result);
                return;
            }

            result.Answered = true;
            result.Answer = code;
            result.Revision = revision;
            if (ShouldRetry(code, retriesMade))
            {
                result.Retrying = true;
                report(result);
                if (TrySend(sender, transmit, nowTicks, npcId, taskId, state, revision, retriesMade + 1, report,
                        out HostCommandClientFailure _))
                    return;

                result.Retrying = false;
                result.Dropped = true;
                report(result);
                return;
            }

            result.Committed = code == (byte)QuestTaskResult.Applied;
            result.Dropped = code == StaleAnswer;
            report(result);
        }
    }
}
