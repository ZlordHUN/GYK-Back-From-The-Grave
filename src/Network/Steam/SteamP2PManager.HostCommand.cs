using System;
using System.Diagnostics;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Host-command transport (opcodes 130 and 131, protocol revision 66). The
    /// host receives a request through the composition's receiver, which
    /// admits the sender, dispatches the frame and returns at most one result,
    /// and this partial sends that result back on 131 over the reliable path.
    /// A peer with no composition, a client, refuses a request. A client sends
    /// its requests through its client sender, which also ticks their retries
    /// and its heads query (decision Z) while it holds no heads.
    /// On 131 a client offers a frame first to the client sender, which applies
    /// a result from its host, and then to the heads store, which accepts a
    /// heads notice from its host. Every other frame is refused.
    /// </summary>
    public partial class SteamP2PManager
    {
        private readonly HostCommandIngressRefusal hostCommandIngressRefusal =
            new HostCommandIngressRefusal(line => CoopMod.Logger.LogWarning(line));

        private void HandleHostCommandRequestFrame(CSteamID senderID, byte[] data, int length)
        {
            if (HostCommandMessageCodec.TryDecodeTavernEventReportGrantAcknowledgement(data, length,
                    out byte[] reportAckRecord))
            {
                HostCommandComposition ackHost = HostCommandComposition.Current;
                bool accepted = ackHost != null &&
                    Multiplayer.Operations.TavernEventReportGrantWire.TryDecodeAcknowledgement(reportAckRecord,
                        out Multiplayer.Operations.TavernEventReportGrantWire.Acknowledgement reportAck) &&
                    reportAck.ActorSteamId == senderID.m_SteamID &&
                    reportAck.Epoch == ackHost.TavernSettlements.SessionEpoch &&
                    ackHost.Heads.IsAdmittedActor(senderID.m_SteamID) &&
                    SteamIdCharacterResolver.TryResolveWorkstationHolder(senderID.m_SteamID,
                        out GraveyardKeeperCoop.Multiplayer.WorkstationHolder reportAckHolder) &&
                    ackHost.Heads.TryGetHeads(senderID.m_SteamID, out ulong _, out ulong reportAckCharacterRevision) &&
                    reportAck.CharacterRevision == reportAckCharacterRevision &&
                    ackHost.TavernSettlements.TryAcknowledgeEventReportGrant(reportAck, reportAckHolder,
                        reportAckCharacterRevision);
                if (!accepted)
                    hostCommandIngressRefusal.Refuse(Op.HostCommandRequest, senderID.m_SteamID);
                return;
            }

            HostCommandComposition composition = HostCommandComposition.Current;
            if (composition == null)
            {
                hostCommandIngressRefusal.Refuse(Op.HostCommandRequest, senderID.m_SteamID);
                return;
            }

            // Decisions 89-92: after the result is sent, a committed scene acceptance releases its approval notice.
            HostCommandReceiveOutcome outcome = composition.Receiver.Receive(
                senderID.m_SteamID, data, length, HostCommandNowTicks(),
                (recipient, message) =>
                {
                    SendHostCommandResult(recipient, message);
                    Multiplayer.SceneStartSend.DeliverHostResult(recipient, message);
                });
            if (outcome != HostCommandReceiveOutcome.Answered &&
                receiveFaults.ShouldLog((byte)Op.HostCommandRequest, senderID.m_SteamID, Time.realtimeSinceStartup))
            {
                CoopMod.Logger.LogWarning(
                    "[HostCommand] Request from " + senderID + " was not answered: " + outcome);
            }
        }

        private void HandleHostCommandResultFrame(CSteamID senderID, byte[] data, int length)
        {
            // Notes FI, FL, FQ (decision 111): one zombie worker notice from the host, applied on this copy.
            if (HostCommandMessageCodec.TryDecodeZombieWorkerNotice(data, length, out byte[] zombieRecord) &&
                Multiplayer.ZombieWorkerNoticeReceiver.TryAccept(senderID.m_SteamID, zombieRecord))
                return;

            // Decision 113, note FY: one tavern event notice from the host (visitor move, visitor spawn flags).
            if (HostCommandMessageCodec.TryDecodeTavernEventNotice(data, length, out byte[] tavernRecord) &&
                Multiplayer.TavernEventNoticeReceiver.TryAccept(senderID.m_SteamID, tavernRecord))
                return;

            // The host's guest-funded native event graph reports once to its admitted initiator (frame kind 8).
            if (HostCommandMessageCodec.TryDecodeTavernEventReportGrant(data, length, out byte[] reportGrant) &&
                Multiplayer.TavernEventReportGrantReceiver.TryAccept(senderID.m_SteamID, reportGrant))
                return;

            // Decisions 89-92: one scene approval notice from the host. Only the current host's notice is accepted.
            if (HostCommandMessageCodec.TryDecodeSceneStartNotice(data, length, out byte[] sceneRecord) &&
                Multiplayer.SceneStartSend.Approvals.TryAccept(senderID.m_SteamID, sceneRecord))
                return;

            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender != null && sender.TryAcceptResult(senderID.m_SteamID, data, length, HostCommandNowTicks(),
                    out HostCommandOutcome outcome, out byte[] resubmitMessage, out HostCommandClientFailure _))
            {
                LogHostCommandOutcome(outcome);
                if (resubmitMessage != null)
                    SendHostCommandRequest(sender.HostSteamId, resubmitMessage,
                        sender.GetRequestAdmissionGuard(resubmitMessage));
                return;
            }

            HostCommandHeadsStore store = HostCommandHeadsStore.Current;
            if (store != null && store.TryAccept(senderID.m_SteamID, data, length, out _))
                return;

            hostCommandIngressRefusal.Refuse(Op.HostCommandResult, senderID.m_SteamID);
        }

        /// <summary>
        /// The client's heads query, when one is due, and its retries that are
        /// due, sent on the reliable path. Called once per frame from the
        /// transport update. A closed or absent sender does nothing.
        /// </summary>
        private void TickHostCommandClient()
        {
            // Retry host-owned event report receipts until the addressed member confirms its personal credit.
            Multiplayer.TavernEventReportGrantHost.PumpPending();

            // The victim's unanswered death receipts (owner decision 82): resent until the host answers.
            Multiplayer.PlayerDeathReceiptNative.Pump();

            // The host releases the station lease frames held for the item hold, once the hold is off (decision AK).
            HostCommandComposition.Current?.TickLeaseHold(HostCommandNowTicks());

            // Decisions 89-92: a held guest start that no host answer reached inside the window is dropped.
            Multiplayer.SceneStartSend.Tick(UnityEngine.Time.realtimeSinceStartup);

            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender == null || sender.IsClosed)
                return;

            if (sender.TryTickHeadsQuery(HostCommandNowTicks(), out byte[] headsQuery))
                SendHostCommandRequest(sender.HostSteamId, headsQuery);

            if (!sender.TickWithAdmissionGuards(HostCommandNowTicks(),
                    out byte[][] messages, out Func<bool>[] requestGuards,
                    out HostCommandOutcome[] exhausted,
                    out HostCommandClientFailure _))
            {
                return;
            }

            for (int index = 0; index < messages.Length; index++)
            {
                SendHostCommandRequest(sender.HostSteamId, messages[index],
                    requestGuards == null ? null : requestGuards[index]);
            }
            foreach (HostCommandOutcome outcome in exhausted)
                LogHostCommandOutcome(outcome);
        }

        /// <summary>
        /// The client's request to its host, opcode 130, over the reliable path.
        /// Only the client sender calls it, with a message it built.
        /// </summary>
        private void SendHostCommandRequest(ulong hostSteamId, byte[] message)
        {
            SendBinary(new CSteamID(hostSteamId), message, EP2PSend.k_EP2PSendReliable);
        }

        private void SendHostCommandRequest(ulong hostSteamId, byte[] message,
            Func<bool> isStillCurrent)
        {
            SendBinary(new CSteamID(hostSteamId), message,
                EP2PSend.k_EP2PSendReliable, 0, isStillCurrent);
        }

        /// <summary>
        /// The craft lane's station lease request, as a host command request on opcode 130. Only the craft lane calls
        /// it, with a message its client sender built for one press.
        /// </summary>
        internal void SendHostCommandRequestFromClient(ulong hostSteamId, byte[] message)
        {
            SendHostCommandRequest(hostSteamId, message);
        }

        /// <summary>
        /// Client request on the reliable path, bound through immediate send,
        /// queue admission, queue drain and transport retries to the captured
        /// world/session admission that created it.
        /// </summary>
        internal void SendHostCommandRequestFromClient(ulong hostSteamId,
            byte[] message, Func<bool> isStillCurrent)
        {
            SendHostCommandRequest(hostSteamId, message, isStillCurrent);
        }

        private static void LogHostCommandOutcome(HostCommandOutcome outcome)
        {
            if (outcome.Kind != HostCommandOutcomeKind.Failed)
                return;

            CoopMod.Logger.LogWarning("[HostCommand] Operation " + outcome.OperationId + " failed: " +
                HostCommandPendingTracker.GetDiagnosticCode(outcome.FailureKind));
        }

        private void SendHostCommandResult(ulong recipientSteamId, byte[] message)
        {
            SendBinary(new CSteamID(recipientSteamId), message, EP2PSend.k_EP2PSendReliable);
        }

        /// <summary>
        /// The host's heads notice to one admitted member. It leaves on the same
        /// reliable opcode 131 send as a result. Only the composition calls it,
        /// once per admission.
        /// </summary>
        internal void SendHostCommandHeadsNotice(ulong recipientSteamId, byte[] message)
        {
            SendHostCommandResult(recipientSteamId, message);
        }

        /// <summary>
        /// The host's scene approval notice (decisions 89-92) to one admitted member, on the reliable opcode 131 path.
        /// Only the host's approval fan-out calls it, once per accepted scene.start:v1 request.
        /// </summary>
        internal void SendHostCommandSceneApproval(ulong recipientSteamId, byte[] message)
        {
            SendHostCommandResult(recipientSteamId, message);
        }

        /// <summary>The host's zombie worker notice to one member, on opcode 131 (notes FI, FL, FQ; decision 111).</summary>
        internal void SendHostCommandZombieNotice(ulong recipientSteamId, byte[] message)
        {
            SendHostCommandResult(recipientSteamId, message);
        }

        /// <summary>The host's tavern event notice to one member, on opcode 131 (decision 113, note FY).</summary>
        internal void SendHostCommandTavernNotice(ulong recipientSteamId, byte[] message)
        {
            SendHostCommandResult(recipientSteamId, message);
        }

        /// <summary>Delivers one event report grant to the exact admitted initiator on the reliable opcode 131 lane.</summary>
        internal bool SendHostCommandTavernReportGrant(ulong recipientSteamId, byte[] message)
        {
            return recipientSteamId != 0UL && message != null &&
                SendBinary(new CSteamID(recipientSteamId), message, EP2PSend.k_EP2PSendReliable);
        }

        /// <summary>Client acknowledgment for a grant it has applied or previously applied in this session.</summary>
        internal bool SendHostCommandTavernReportGrantAcknowledgement(ulong hostSteamId, byte[] message)
        {
            return hostSteamId != 0UL && message != null &&
                SendBinary(new CSteamID(hostSteamId), message, EP2PSend.k_EP2PSendReliable);
        }

        internal static long HostCommandNowTicks()
        {
            return (long)(Stopwatch.GetTimestamp() * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency));
        }
    }
}
