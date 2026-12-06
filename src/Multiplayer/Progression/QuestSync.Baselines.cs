using System;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum QuestBaselineApplyResult { Rejected, Applied, Stale }

    public partial class QuestSync
    {
        private sealed class ReceiverBaselineLifetime
        {
            internal QuestSnapshotState Native;
            internal QuestSnapshotContext Context;
            internal bool IsCurrent() => QuestMessageCodec.EnsureWireFieldCoverage() &&
                Context.IsCurrent() && Native.IsOwnerLifetimeCurrent();
        }

        private ReceiverBaselineLifetime receiverBaselineLifetime;

        // Historical evidence is not a fingerprint of today's quest progress.
        // No native capture, asset lookup or live Steam query belongs in this getter.
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                if (receiverBaselineLifetime != null && !receiverBaselineLifetime.IsCurrent())
                    receiverBaselineLifetime = null;
                return receiverBaselineLifetime;
            }
        }

        private ReceiverBaselineLifetime PrepareReceiverBaselineLifetime(QuestSnapshotState native,
            QuestSnapshotContext context) => ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime ??
                new ReceiverBaselineLifetime { Native = native, Context = context };

        /// <summary>Read-only targeted offer capture; shares the event/full uint cursor.</summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || isStillReady == null ||
                handlingFullSnapshot || capturingFullSnapshot || reconcilingSnapshot ||
                dispatchingFullSnapshot || handlingQuestEvent || dispatchingQuestEvent ||
                !IsStateReceiverReady || !IsHost || GlobalRemoteApplyActive) return false;
            capturingFullSnapshot = true;
            try
            {
                if (!QuestSnapshotState.TryCapture(0, out var capture) ||
                    !TryCaptureQuestContext(true, out var context) || !capture.IsStillCurrent()) return false;
                uint sequence = context.Sequences.NextSequence;
                var source = capture.Snapshot;
                if (sequence == uint.MaxValue || !QuestSnapshotCodec.TryCreate(sequence, source.Npcs,
                    source.ActiveQuests, source.SucceededQuests, source.FailedQuests, source.ExecutedQuests,
                    out var numbered) || !QuestSnapshotCodec.TryEncode(numbered, out var body) ||
                    !QuestMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var frozen)) return false;
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                var lifetime = PrepareReceiverBaselineLifetime(capture, context);
                if (!context.IsCurrent(true) || !isStillReady() || !context.IsCurrent() ||
                    !capture.IsStillCurrent() || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !context.Sequences.TryReserve(sequence)) return false;
                NextSequence = context.Sequences.NextSequence;
                receiverBaselineLifetime = lifetime;
                payload = frozen;
                return true;
            }
            catch (Exception ex) { WarnQuestSnapshot("Quest receiver baseline capture deferred: " + ex.Message); return false; }
            finally { capturingFullSnapshot = false; }
        }

        internal QuestBaselineApplyResult ApplyReceiverBaseline(byte[] payload, CSteamID sender, Func<bool> isStillReady)
        {
            if (isStillReady == null || !QuestMessageCodec.TryDecode(payload, out var message) ||
                message.Subtype != QuestSnapshotCodec.FullSnapshotSubtype) return QuestBaselineApplyResult.Rejected;
            return ApplyFullSnapshot(message, sender, isStillReady);
        }
    }
}
