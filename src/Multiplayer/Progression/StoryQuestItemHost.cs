using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's story-item authority. Reports and host-owned observations share one bounded FIFO so an
    /// observation cannot jump ahead of an earlier report or another observation. Members can never crowd
    /// the host out: reports are held to a member share of the queue and to a cap per member, the rest is
    /// kept for the host's own observations, and an observation that still finds the queue full waits in a
    /// small bounded retry list (a drop is logged and counted). Report identity is
    /// checked again when the event reaches the head of the queue. A member report has no proof of the
    /// native producer or settlement, so it only advances the sender's acknowledgement cursor; the
    /// campaign record changes only from a host-owned observation carrying its captured binding.
    /// </summary>
    internal static class StoryQuestItemHost
    {
        internal const int QueueCapacity = 64;
        /// <summary>Slots only the host's own observations may take.</summary>
        internal const int HostReservedCapacity = 16;
        /// <summary>The most queued reports one member may hold (three members fill the member share).</summary>
        internal const int PerMemberReportCapacity = 16;
        internal const int MemberReportCapacity = QueueCapacity - HostReservedCapacity;
        /// <summary>Observations waiting for a free slot, and how many unfrozen passes each is retried.</summary>
        internal const int DeferredCapacity = 16;
        internal const int DeferredMaxAttempts = 20;

        private enum PendingKind : byte { Report, Observation }

        private sealed class PendingEvent
        {
            internal PendingKind Kind;
            internal object Origin;
            internal ulong Sender;
            internal StoryQuestItemMessage Report;
            internal StoryQuestItemHostEvidence Evidence;
            internal float NotBefore;
            internal bool Canceled;
            internal int Attempts;
        }

        private static StoryQuestItemHostRecorder recorder;
        private static object bindingOrigin;
        private static readonly List<PendingEvent> pending = new List<PendingEvent>();
        private static readonly List<PendingEvent> deferred = new List<PendingEvent>();
        private static readonly List<string> log = new List<string>();

        internal static bool IsBound => recorder != null;
        internal static StoryQuestItemRecord Current => recorder?.Current;
        internal static Guid CampaignId => recorder != null ? recorder.CampaignId : Guid.Empty;
        internal static int PendingCount => pending.Count;
        internal static int DeferredObservationCount => deferred.Count;
        /// <summary>Host observations lost because the queue stayed full; each is also logged once.</summary>
        internal static int DroppedObservationCount { get; private set; }
        internal static int ProcessedReportCount { get; private set; }

        internal static string[] TakeLog()
        {
            string[] lines = log.ToArray();
            log.Clear();
            return lines;
        }

        /// <summary>Starts a fresh binding and drops every event addressed to the previous game/session.</summary>
        internal static void Bind(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            StoryQuestItemRecord record, object origin)
        {
            if (record == null || origin == null) return;
            recorder = new StoryQuestItemHostRecorder(lobbyId, hostSteamId, sessionEpoch, record);
            bindingOrigin = origin;
            pending.Clear();
            deferred.Clear();
            DroppedObservationCount = 0;
            ProcessedReportCount = 0;
            StoryQuestItemView.Install(record);
        }

        internal static void Unbind()
        {
            recorder = null;
            bindingOrigin = null;
            pending.Clear();
            deferred.Clear();
            DroppedObservationCount = 0;
            ProcessedReportCount = 0;
            log.Clear();
            StoryQuestItemView.Clear();
        }

        /// <summary>Drops deferred work while preserving the committed same-game record and its binding.</summary>
        internal static void DiscardPending()
        {
            pending.Clear();
            deferred.Clear();
            ProcessedReportCount = 0;
            log.Clear();
        }

        /// <summary>
        /// Queues a host-owned producer or settlement observation. A new acquisition cancels a pending
        /// consumption of the same item while its settle window is open; otherwise FIFO order is retained.
        /// </summary>
        internal static bool Observe(StoryQuestItemHostEvidence evidence, float notBefore)
        {
            if (recorder == null || evidence == null || !evidence.IsValid ||
                !StoryQuestItemPolicy.IsRecordItem(evidence.ItemId) ||
                !ReferenceEquals(evidence.Origin, bindingOrigin))
                return false;
            var next = new PendingEvent
            {
                Kind = PendingKind.Observation,
                Origin = bindingOrigin,
                Evidence = evidence,
                NotBefore = notBefore
            };
            // Order is kept: nothing jumps ahead of an observation that is already waiting for a slot.
            bool appendToPending = deferred.Count == 0 && pending.Count < QueueCapacity;
            if (!appendToPending && deferred.Count >= DeferredCapacity)
            {
                DropObservation(next, "the retry list is full");
                return false;
            }
            // Cancellation is a consequence of an accepted acquisition. A refused
            // enqueue must not erase an already accepted consumption.
            if (evidence.Transition == StoryQuestItemTransition.Acquired)
                CancelLatestEarlierConsumption(evidence);
            if (appendToPending)
            {
                pending.Add(next);
                return true;
            }
            deferred.Add(next);
            return true;
        }

        private static void CancelLatestEarlierConsumption(StoryQuestItemHostEvidence evidence)
        {
            if (CancelLatestEarlierConsumption(deferred, evidence)) return;
            CancelLatestEarlierConsumption(pending, evidence);
        }

        private static bool CancelLatestEarlierConsumption(List<PendingEvent> list,
            StoryQuestItemHostEvidence evidence)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                PendingEvent earlier = list[i];
                if (earlier.Kind == PendingKind.Observation && !earlier.Canceled &&
                    earlier.Evidence.Transition == StoryQuestItemTransition.Consumed &&
                    string.Equals(earlier.Evidence.ItemId, evidence.ItemId, StringComparison.Ordinal))
                {
                    earlier.Canceled = true;
                    return true;
                }
            }
            return false;
        }

        private static void DropObservation(PendingEvent lost, string why)
        {
            DroppedObservationCount++;
            log.Add("host " + lost.Evidence.Transition + " " + lost.Evidence.ItemId +
                ": dropped, the event queue stayed full (" + why + ")");
        }

        // Moves waiting observations into freed slots in order. An attempt is counted only on an unfrozen
        // pass, because a hold cannot drain the queue and must not use the retries up.
        private static void DrainDeferred(bool frozen, bool countBlockedAttempt)
        {
            while (deferred.Count > 0)
            {
                PendingEvent head = deferred[0];
                if (head.Canceled || !ReferenceEquals(head.Origin, bindingOrigin))
                {
                    deferred.RemoveAt(0);
                    continue;
                }
                if (pending.Count < QueueCapacity)
                {
                    deferred.RemoveAt(0);
                    pending.Add(head);
                    continue;
                }
                if (frozen || !countBlockedAttempt) return;
                if (++head.Attempts >= DeferredMaxAttempts)
                {
                    deferred.RemoveAt(0);
                    DropObservation(head, "no slot after " + DeferredMaxAttempts + " passes");
                    continue;
                }
                return;
            }
        }

        /// <summary>Queues an admitted report. Admission is deliberately rechecked when it is processed.</summary>
        internal static bool Receive(ulong sender, StoryQuestItemMessage report)
        {
            if (recorder == null || sender == 0UL || sender == recorderHostId || report == null ||
                report.Kind != StoryQuestItemMessageKind.Report || !report.IsValid || deferred.Count != 0 ||
                !StoryQuestItemPolicy.IsRecordItem(report.ItemId) || pending.Count >= QueueCapacity)
                return false;
            // Members hold only the member share, and each only its own part of it.
            int reports = 0, fromSender = 0;
            foreach (PendingEvent held in pending)
            {
                if (held.Kind != PendingKind.Report) continue;
                reports++;
                if (held.Sender == sender) fromSender++;
            }
            if (reports >= MemberReportCapacity || fromSender >= PerMemberReportCapacity) return false;
            pending.Add(new PendingEvent
            {
                Kind = PendingKind.Report,
                Origin = bindingOrigin,
                Sender = sender,
                Report = report
            });
            return true;
        }

        private static ulong recorderHostId => recorder == null ? 0UL : recorder.HostSteamId;

        internal static ulong AcknowledgedSequence(ulong sender) =>
            recorder != null ? recorder.AcknowledgedSequence(sender) : 0UL;

        /// <summary>
        /// Processes events in arrival order. The supplied validators resolve current transport/world and
        /// game-binding state immediately before the corresponding recorder mutation.
        /// </summary>
        internal static int Process(bool frozen,
            Func<ulong, StoryQuestItemMessage, bool> isReportCurrent,
            Func<StoryQuestItemHostEvidence, bool> isEvidenceCurrent,
            float now)
        {
            ProcessedReportCount = 0;
            if (recorder == null) return 0;
            DrainDeferred(frozen, countBlockedAttempt: false);
            if (frozen) return 0;

            int changed = 0;
            while (pending.Count > 0)
            {
                PendingEvent next = pending[0];
                if (!ReferenceEquals(next.Origin, bindingOrigin))
                {
                    pending.RemoveAt(0);
                    continue;
                }
                if (next.Canceled)
                {
                    pending.RemoveAt(0);
                    continue;
                }
                if (next.Kind == PendingKind.Observation && next.NotBefore > now) break;

                pending.RemoveAt(0);
                if (next.Kind == PendingKind.Report)
                {
                    bool current = false;
                    try { current = isReportCurrent != null && isReportCurrent(next.Sender, next.Report); }
                    catch (Exception) { current = false; }
                    StoryQuestItemVerdict verdict = recorder.Judge(next.Sender, current, next.Report);
                    log.Add("member " + next.Sender + " " + next.Report.Transition + " " + next.Report.ItemId +
                        " (sequence " + next.Report.Sequence + "): " + verdict);
                    if (current && recorder.AcknowledgedSequence(next.Sender) >= next.Report.Sequence)
                        ProcessedReportCount++;
                    continue;
                }

                bool evidenceCurrent = false;
                try { evidenceCurrent = isEvidenceCurrent != null && isEvidenceCurrent(next.Evidence); }
                catch (Exception) { evidenceCurrent = false; }
                StoryQuestItemVerdict observationVerdict = evidenceCurrent
                    ? recorder.RecordHostObservation(next.Evidence)
                    : StoryQuestItemVerdict.NotAdmitted;
                log.Add("host " + next.Evidence.Transition + " " + next.Evidence.ItemId + ": " + observationVerdict);
                if (observationVerdict == StoryQuestItemVerdict.Recorded) changed++;
            }

            DrainDeferred(false, countBlockedAttempt: true);
            if (changed > 0) StoryQuestItemView.Install(recorder.Current);
            return changed;
        }

        internal static bool TryBuildSet(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch, ulong recipient,
            out StoryQuestItemMessage message)
        {
            message = null;
            return recorder != null && StoryQuestItemMessage.TryCreateSet(lobbyId, hostSteamId, sessionEpoch,
                recorder.AcknowledgedSequence(recipient), recorder.Current, out message);
        }
    }
}
