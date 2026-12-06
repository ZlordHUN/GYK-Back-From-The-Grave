using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>The four answers the host-only debug command prints.</summary>
    internal enum HostCheckpointOperatorKind : byte
    {
        Accepted = 1,
        Busy,
        Rejected,
        Failed
    }

    /// <summary>
    /// Why ordinary writers (manual, autosave and teardown saves) are refused right now, as the
    /// service sees it. Only a running cleanup that nobody has asked to stop counts as the cleanup.
    /// </summary>
    internal enum HostCheckpointWriterHold : byte
    {
        /// <summary>Nothing holds the writers.</summary>
        None = 0,

        /// <summary>A checkpoint request is in flight.</summary>
        InFlight,

        /// <summary>A committed head still owes its native slot.</summary>
        OwedSlot,

        /// <summary>A record round is open.</summary>
        Round,

        /// <summary>Automatic checkpoint cleanup holds the store and has not been asked to stop.</summary>
        Cleanup
    }

    /// <summary>
    /// What the host is told about one checkpoint request: the kind, one plain
    /// summary line and, when the reason or the stage adds something, one detail line.
    /// Nothing here carries payload content.
    /// </summary>
    internal sealed class HostCheckpointOperatorReport
    {
        internal HostCheckpointOperatorReport(HostCheckpointOperatorKind kind, string summary,
            string detail, bool restartRequired, HostCheckpointResult result,
            string reason = null, string plainReason = null)
        {
            Kind = kind;
            Summary = summary ?? string.Empty;
            Detail = detail ?? string.Empty;
            RestartRequired = restartRequired;
            Result = result;
            Reason = reason ?? string.Empty;
            PlainReason = plainReason ?? string.Empty;
        }

        internal HostCheckpointOperatorKind Kind { get; }
        internal string Summary { get; }
        internal string Detail { get; }

        /// <summary>True when only a restart of the game can recover what an attempt left.</summary>
        internal bool RestartRequired { get; }

        /// <summary>The coordinator's own answer; null when the service refused first.</summary>
        internal HostCheckpointResult Result { get; }

        /// <summary>
        /// The cause in plain words with no "Checkpoint ..." framing, for a line that
        /// says why a save did not go through the checkpoint. Empty for an accepted one.
        /// </summary>
        internal string Reason { get; }

        /// <summary>
        /// The same cause as one plain clause for a player to read, with names where it concerns
        /// players and none of the stage or cause names <see cref="Reason"/> may carry. Empty for an
        /// accepted one.
        /// </summary>
        internal string PlainReason { get; }

        internal string[] Lines()
            => Detail.Length == 0 ? new[] { Summary } : new[] { Summary, Detail };
    }

    /// <summary>
    /// Who may ask for a host checkpoint: the default-off setting must be on, a campaign
    /// session must be running, and this process must be its host. A client is refused
    /// here, before the coordinator or any store is touched.
    /// </summary>
    internal static class HostCheckpointCommandPolicy
    {
        internal static bool TryAuthorize(bool settingEnabled, bool sessionRunning,
            bool localIsHost, out string refusal)
        {
            refusal = null;
            if (!settingEnabled) refusal = "the host checkpoint setting is off";
            else if (!sessionRunning) refusal = "no campaign session is running";
            else if (!localIsHost) refusal = "only the host can save a checkpoint";
            return refusal == null;
        }
    }

    /// <summary>
    /// The host-only entry to the checkpoint coordinator: one request on the local host's
    /// own authority, the answer in plain words, the writer hold, and the recovery rule.
    /// <para>
    /// Writers. While a checkpoint is in flight, or committed but not yet materialized,
    /// ordinary manual, autosave and teardown writers are refused through
    /// <see cref="SaveCutWriterGate"/>; the coordinator itself never touches that gate.
    /// </para>
    /// <para>
    /// Recovery. A publish that fails after it may have committed leaves a publication
    /// journal, and every later request would then fail until recovery runs. This service
    /// does not recover in the session. It refuses every later request and says that a
    /// restart recovers: the startup pass runs before any campaign is selected and no
    /// session pin exists, while recovering here would move the head, or roll it back,
    /// under a running enrollment, a typed custody and a slot receipt that know nothing
    /// of it, and could commit a head whose native slot nobody owes.
    /// </para>
    /// <para>
    /// Rounds. A roster of more than the host is saved through a record round
    /// (<see cref="TryEnableRounds"/>), never through <see cref="RunForLocalHost"/>, which
    /// refuses it. The writer hold covers the round as well as the coordinator, so an
    /// ordinary writer is refused from the moment a round opens until it exits. Only the
    /// production wiring of the multi-member switch enables rounds (slice NP3); with the
    /// switch off nothing does.
    /// </para>
    /// <para>
    /// Item hold. The service also gives the process-wide <see cref="SaveCutItemHold"/> its provider
    /// (<see cref="BindItemHold"/>): the item hold is on exactly while the record round is active,
    /// from the claim to the last exit step. It is narrower than the writer hold on purpose, since a
    /// native slot a committed head still owes and the retention maintenance can last long after any
    /// round, and no member's item move may wait for that. A direct request (a roster of the host
    /// alone) holds no item either: nobody else has an item to move. The session scope that guards
    /// the writer hold guards this one too.
    /// </para>
    /// <para>
    /// Interval writer. A direct request (the plain save and the debug command) holds the
    /// campaign's actor-operation interval writer from before the coordinator reads anything
    /// until its publish outcome is known, as a record round and newcomer enrollment do, so no
    /// interval can be born between the look and the publish. The guard answers in three ways:
    /// the store shows an interval, it shows none, or it could not be read. An interval, an
    /// unreadable store, a writer that cannot be held and a live head that is not this
    /// campaign's each refuse the request before an operation id, a reservation or a capture
    /// exists. The hold is released exactly once on every result, including a thrown one.
    /// A request that only finishes the native slot a committed head still owes captures and
    /// publishes nothing, so it takes no hold and is never refused by the guard.
    /// </para>
    /// </summary>
    internal sealed class HostCheckpointService
    {
        private readonly HostCheckpointSeams seams;
        private readonly HostCheckpointCoordinator coordinator;
        private readonly string storeRoot;
        private readonly Guid campaignId;
        private readonly Func<HostCheckpointCensusRefusal> censusRefusal;
        private readonly Func<bool> holdProvider;
        private readonly Func<bool> itemHoldProvider;
        private readonly IHostCheckpointIntervalGuard intervalGuard;
        private readonly PublishedManifestRecorder publishedManifests;
        private int recoveryRequired;
        private int retired;
        private HostCheckpointRecordRound round;

        private HostCheckpointService(HostCheckpointSeams ownedSeams,
            HostCheckpointCoordinator ownedCoordinator, string root, Guid campaign,
            Func<HostCheckpointCensusRefusal> explainCensus, Func<bool> holdScope,
            IHostCheckpointIntervalGuard guard, PublishedManifestRecorder recorder)
        {
            seams = ownedSeams;
            coordinator = ownedCoordinator;
            storeRoot = root;
            campaignId = campaign;
            censusRefusal = explainCensus;
            intervalGuard = guard;
            publishedManifests = recorder;
            holdProvider = () => IsHoldingWriters && (holdScope == null || holdScope());
            // The item hold is the round's own window and nothing wider: not an owed native slot, not
            // the retention maintenance and not the coordinator's flight, which can outlast a round.
            itemHoldProvider = () => RoundIsActive && (holdScope == null || holdScope());
        }

        /// <summary>
        /// Builds a service over one campaign's publication store. The census explanation
        /// is optional: it only words a refused census. The hold scope is optional too:
        /// it says whether the session the service belongs to is still the running one, so
        /// a checkpoint left unfinished by a session that has ended refuses no writer of
        /// the next.
        /// </summary>
        internal static bool TryCreate(HostCheckpointSeams seams, HostCheckpointPolicy policy,
            string storeRoot, Guid campaignId, Func<long> clock, Func<Guid> operationIds,
            Func<HostCheckpointCensusRefusal> explainCensus, Func<bool> holdScope,
            out HostCheckpointService service)
            => TryCreate(seams, policy, storeRoot, campaignId, clock, operationIds, explainCensus,
                holdScope, null, out service);

        /// <summary>
        /// As above, with the guard that looks at the campaign's interval store and holds its
        /// writer around every direct request (<see cref="RunForLocalHost"/>). Production always
        /// passes one; without it a direct request does not look at the interval store itself
        /// (the coordinator still checks its receipts under the cut).
        /// </summary>
        internal static bool TryCreate(HostCheckpointSeams seams, HostCheckpointPolicy policy,
            string storeRoot, Guid campaignId, Func<long> clock, Func<Guid> operationIds,
            Func<HostCheckpointCensusRefusal> explainCensus, Func<bool> holdScope,
            IHostCheckpointIntervalGuard intervalGuard, out HostCheckpointService service)
        {
            service = null;
            if (seams == null || policy == null || string.IsNullOrWhiteSpace(storeRoot) ||
                campaignId == Guid.Empty)
                return false;
            // The coordinator commits through this recording publisher, so the head a
            // publication notification names always comes with the exact manifest that
            // was committed for it (see PublishedManifestRecorder).
            HostCheckpointSeams recording = seams.Copy();
            var recorder = new PublishedManifestRecorder(recording.Publisher);
            if (recording.Publisher != null) recording.Publisher = recorder;
            if (!HostCheckpointCoordinator.TryCreate(recording, policy, storeRoot, clock,
                    operationIds, out HostCheckpointCoordinator coordinator))
                return false;
            service = new HostCheckpointService(recording.Copy(), coordinator, storeRoot,
                campaignId, explainCensus, holdScope, intervalGuard, recorder);
            return true;
        }

        internal HostCheckpointCoordinator Coordinator => coordinator;

        /// <summary>
        /// True from the claim of a request, or the opening of a record round, until its native
        /// slot is materialized or the round has exited, and while a cleanup holds the store and has
        /// not been asked to stop. A cleanup that a save (or the retirement of this service) has
        /// asked to stop ends before its next deletion and holds no writer meanwhile: it touches only
        /// the campaign's store, never a native save slot.
        /// </summary>
        internal bool IsHoldingWriters
            => coordinator.IsInFlight || coordinator.HasPendingMaterialization ||
               coordinator.IsInMaintenanceNotStopping || RoundIsActive;

        /// <summary>
        /// The cause that holds the writers now, in the order a host would hear it: a request in
        /// flight, an owed native slot, an open round, a running cleanup, or none. It is the words'
        /// source for the refusal a writer is shown and for the answer of a plain save.
        /// </summary>
        internal HostCheckpointWriterHold DescribeWriterHold()
        {
            if (coordinator.IsInFlight) return HostCheckpointWriterHold.InFlight;
            if (coordinator.HasPendingMaterialization) return HostCheckpointWriterHold.OwedSlot;
            if (RoundIsActive) return HostCheckpointWriterHold.Round;
            if (coordinator.IsInMaintenanceNotStopping) return HostCheckpointWriterHold.Cleanup;
            return HostCheckpointWriterHold.None;
        }

        /// <summary>
        /// What a writer that was just refused is told, by cause. Only an owed native slot is finished
        /// by the host's <c>/checkpoint</c> command; no other cause names it. A cleanup is also asked
        /// to stop, by the caller, so the next try is admitted.
        /// </summary>
        internal static string WriterRefusedWords(HostCheckpointWriterHold cause)
        {
            switch (cause)
            {
                case HostCheckpointWriterHold.OwedSlot:
                    return "A host checkpoint is unfinished, so this save was refused. Try again " +
                        "when it finishes (run /checkpoint to finish an unfinished one).";
                case HostCheckpointWriterHold.InFlight:
                case HostCheckpointWriterHold.Round:
                    return "A host checkpoint is saving, so this save was refused. Try again when " +
                        "it finishes.";
                case HostCheckpointWriterHold.Cleanup:
                    return "Checkpoint cleanup was running, so this save was refused; it is " +
                        "stopping now. Save again in a moment.";
                default:
                    return "A host checkpoint was saving, so this save was refused. Try again " +
                        "in a moment.";
            }
        }

        /// <summary>
        /// Called (on the caller's thread, after the answer exists) when a checkpoint
        /// of this campaign was published, by the host's own save or by a round. It
        /// only schedules work: the automatic checkpoint cleanup (slice A22) asks here
        /// and runs on a worker. An exception it throws is ignored.
        /// </summary>
        internal Action PublicationObserver { get; set; }

        /// <summary>
        /// Called with a head this service knows was committed, and the manifest that was
        /// committed for it. The manifest is null when this service did not see that head
        /// committed (an answer built from outside a publication), never another head's
        /// manifest. This observer also runs when the native slot still needs materialization,
        /// so party metadata can advance to a definite commit. It is separate from
        /// <see cref="PublicationObserver"/>, which remains a successful-save retention notice.
        /// An exception it throws is ignored, and it never changes a save's answer.
        /// </summary>
        internal Action<CampaignRevisionReference, CheckpointManifest> PublishedHeadObserver
        {
            get;
            set;
        }

        /// <summary>
        /// Claims this campaign's store for automatic cleanup. Refused while a cut, a
        /// round, a held checkpoint or a recovery is open, so the cleanup never runs
        /// inside a save and a save cannot start under it.
        /// </summary>
        internal bool TryBeginRetention()
        {
            if (RecoveryRequired || RoundIsActive || JournalPresent()) return false;
            if (!coordinator.TryBeginMaintenance()) return false;
            if (RoundIsActive || RecoveryRequired)
            {
                coordinator.EndMaintenance();
                return false;
            }
            return true;
        }

        internal void EndRetention() => coordinator.EndMaintenance();

        /// <summary>
        /// The cleanup's lifecycle gate: true while this service still holds the store for it and
        /// nothing has asked it to stop. A save, a round, the fork or this service's retirement asks;
        /// a recovery latch or a retired service never admits a deletion.
        /// </summary>
        internal bool IsRetentionStillAdmitted()
            => Volatile.Read(ref retired) == 0 && !RecoveryRequired &&
               coordinator.IsInMaintenanceNotStopping;

        /// <summary>Asks a running cleanup to stop before its next deletion; false when none runs.</summary>
        internal bool RequestRetentionStop() => coordinator.RequestMaintenanceStop();

        /// <summary>
        /// A writer was just refused. Returns the cause that held it, and when that cause is a running
        /// cleanup asks the cleanup to stop at once, so the next try is admitted. The caller words the
        /// refusal from the cause; it may throttle its chat line, never this call.
        /// </summary>
        internal HostCheckpointWriterHold NoteWriterRefused()
        {
            HostCheckpointWriterHold cause = DescribeWriterHold();
            if (cause == HostCheckpointWriterHold.Cleanup) RequestRetentionStop();
            return cause;
        }

        /// <summary>
        /// Asks a running cleanup to stop and waits for it, at most the coordinator's bound. True when
        /// no cleanup holds the store on return.
        /// </summary>
        internal bool StopRetentionAndWait() => coordinator.StopMaintenanceAndWait();

        private void NotifyPublished(CampaignRevisionReference head)
        {
            // Claim the exact manifest before an observer can reenter and publish a
            // newer head, replacing the recorder's last entry.
            CheckpointManifest manifest = publishedManifests.Take(head);
            try { PublicationObserver?.Invoke(); }
            catch (Exception) { /* a cleanup request never changes a save's answer */ }
            NotifyPublishedHead(head, manifest);
        }

        private void NotifyDefinitelyCommittedHead(CampaignRevisionReference head)
        {
            CheckpointManifest manifest = publishedManifests.Take(head);
            // Unlike an accepted round answer, a failed materialization may only
            // announce a head whose exact manifest this service recorded at commit.
            if (manifest == null) return;
            NotifyPublishedHead(head, manifest);
        }

        private void NotifyPublishedHead(CampaignRevisionReference head,
            CheckpointManifest manifest)
        {
            Action<CampaignRevisionReference, CheckpointManifest> observer = PublishedHeadObserver;
            if (observer == null || head == null) return;
            try { observer(head, manifest); }
            catch (Exception) { /* a party notice never changes a save's answer */ }
        }

        private static bool HasDefiniteMaterializationCommit(HostCheckpointResult result)
            => result != null && result.Kind == HostCheckpointResultKind.Failed &&
               result.Stage == HostCheckpointStage.Materialize && result.Head != null;

        /// <summary>
        /// Remembers the manifest of the last head the coordinator's publisher committed.
        /// The coordinator only reports the head, and reading it back from the store would
        /// verify every component on the caller's thread, so the publisher it commits
        /// through is wrapped here: when an outcome names the candidate's own head, that
        /// candidate's manifest is the exact committed one. One slot, replaced by the next
        /// publication; <see cref="Take"/> answers once for that exact head.
        /// </summary>
        private sealed class PublishedManifestRecorder : IHostCheckpointPublisher
        {
            private sealed class Published
            {
                internal CampaignRevisionReference Head;
                internal CheckpointManifest Manifest;
                internal int NotificationClaimed;
            }

            private readonly IHostCheckpointPublisher inner;
            private Published last;

            internal PublishedManifestRecorder(IHostCheckpointPublisher publisher)
            {
                inner = publisher;
            }

            public CompleteCheckpointPublicationOutcome TryPublish(string storeRoot,
                CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
                Guid operationId, CompleteCheckpointPublicationEvidence evidence)
            {
                CompleteCheckpointPublicationOutcome outcome = inner.TryPublish(storeRoot,
                    candidate, exactParentManifest, operationId, evidence);
                if (outcome != null && outcome.Published && outcome.Head != null &&
                    candidate != null && candidate.Manifest != null &&
                    candidate.Reference != null && outcome.Head.Equals(candidate.Reference))
                    Volatile.Write(ref last, new Published
                    {
                        Head = candidate.Reference,
                        Manifest = candidate.Manifest
                    });
                return outcome;
            }

            internal CheckpointManifest Take(CampaignRevisionReference head)
            {
                Published seen = Volatile.Read(ref last);
                if (seen == null || head == null || !seen.Head.Equals(head) ||
                    Interlocked.Exchange(ref seen.NotificationClaimed, 1) != 0)
                    return null;
                return seen.Manifest;
            }
        }

        private bool RoundIsActive
        {
            get
            {
                HostCheckpointRecordRound open = Volatile.Read(ref round);
                return open != null && open.IsActive;
            }
        }

        /// <summary>The record round of this service; null while rounds are not enabled.</summary>
        internal HostCheckpointRecordRound Round => Volatile.Read(ref round);

        /// <summary>
        /// Gives this service its record round, for a roster of more than the host. The
        /// service's record seam must be a composite record seam, because that is where the
        /// round hands the bodies it collected. Once. Only the production wiring of the
        /// multi-member switch calls this.
        /// </summary>
        internal bool TryEnableRounds(IHostCheckpointRecordTransport transport,
            IHostCheckpointFreeze freeze, HostCheckpointRoundPolicy roundPolicy, Func<long> clock,
            Func<Guid> roundIds, out HostCheckpointRecordRound enabled)
            => TryEnableRounds(transport, freeze, roundPolicy, clock, roundIds, null, out enabled);

        /// <summary>
        /// As above, with the guard that looks at the interval store before a round freezes anyone and
        /// holds its writer until the round has exited.
        /// </summary>
        internal bool TryEnableRounds(IHostCheckpointRecordTransport transport,
            IHostCheckpointFreeze freeze, HostCheckpointRoundPolicy roundPolicy, Func<long> clock,
            Func<Guid> roundIds, IHostCheckpointIntervalGuard intervalGuard,
            out HostCheckpointRecordRound enabled)
            => TryEnableRounds(transport, freeze, roundPolicy, clock, roundIds, intervalGuard, null,
                out enabled);

        /// <summary>
        /// As above, with what the round does for each asked member right before that member's ask
        /// (production passes the item hold's registry of lane preparers; optional).
        /// </summary>
        internal bool TryEnableRounds(IHostCheckpointRecordTransport transport,
            IHostCheckpointFreeze freeze, HostCheckpointRoundPolicy roundPolicy, Func<long> clock,
            Func<Guid> roundIds, IHostCheckpointIntervalGuard intervalGuard,
            IHostCheckpointAskPreparation askPreparation, out HostCheckpointRecordRound enabled)
        {
            enabled = null;
            if (Volatile.Read(ref round) != null ||
                !HostCheckpointRecordRound.TryCreate(coordinator, seams, transport, freeze,
                    roundPolicy, clock, roundIds, out HostCheckpointRecordRound created,
                    intervalGuard, askPreparation))
                return false;
            if (Interlocked.CompareExchange(ref round, created, null) != null) return false;
            enabled = created;
            return true;
        }

        internal bool RecoveryRequired => Volatile.Read(ref recoveryRequired) != 0;

        /// <summary>Registers this service's writer hold with the process-wide gate.</summary>
        internal void BindWriterHold() => SaveCutWriterGate.SetCheckpointHold(holdProvider);

        /// <summary>Removes the hold, only if it is still this service's.</summary>
        internal void ReleaseWriterHold() => SaveCutWriterGate.ClearCheckpointHold(holdProvider);

        /// <summary>
        /// Registers this service's item hold with the process-wide <see cref="SaveCutItemHold"/>: on
        /// exactly while this service's record round is active, and only while the session the
        /// service belongs to is still the running one.
        /// </summary>
        internal void BindItemHold() => SaveCutItemHold.Bind(itemHoldProvider);

        /// <summary>Removes the item hold, only if it is still this service's.</summary>
        internal void ReleaseItemHold() => SaveCutItemHold.Clear(itemHoldProvider);

        /// <summary>Runs one checkpoint on the local host's own authority.</summary>
        internal HostCheckpointOperatorReport RunForLocalHost() => RunForLocalHost(Guid.Empty);

        /// <summary>
        /// Runs one checkpoint on the local host's own authority. A non-empty
        /// <paramref name="newCampaignId"/> saves it as that separate new campaign (a fork of the
        /// running head); the running campaign is not written.
        /// </summary>
        internal HostCheckpointOperatorReport RunForLocalHost(Guid newCampaignId)
        {
            if (RecoveryRequired) return RestartReport(null);
            if (RoundIsActive)
                return Describe(HostCheckpointResult.Busy(HostCheckpointReason.InFlight));

            HostCheckpointCensus census;
            bool read;
            try { read = seams.Census.TryRead(out census); }
            catch (Exception)
            {
                census = null;
                read = false;
            }
            if (!read || census == null)
                return Rejected(Explain(censusRefusal == null
                    ? HostCheckpointCensusRefusal.SessionUnavailable : censusRefusal()));
            if (!census.LocalIsHost || census.LocalActorSteamId != census.HostSteamId)
                return Rejected("only the host can save a checkpoint");
            if (census.RosterCount > 1)
                return Rejected("a checkpoint of more than the host runs through a record round");
            HostCheckpointRequest request;
            bool formed = newCampaignId == Guid.Empty
                ? HostCheckpointRequest.TryCreate(census.HostSteamId, census.AcceptedSessionId,
                    out request)
                : HostCheckpointRequest.TryCreateNewCampaign(census.HostSteamId,
                    census.AcceptedSessionId, newCampaignId, out request);
            if (!formed)
                return Rejected("the host's request could not be formed");

            // A running cleanup is asked to stop, and waited for, before anything is held: the
            // writer below must not be kept while the main thread waits. A cleanup that does not stop
            // within the bound answers Busy, in words that say so; the redirect that follows is
            // admitted, because a cleanup that was asked to stop holds no writer.
            if (coordinator.IsInMaintenance)
            {
                coordinator.StopMaintenanceAndWait();
                if (coordinator.IsInMaintenance) return CleanupStillFinishing();
            }

            // The interval writer is taken before the coordinator reads anything, and let go
            // exactly once whatever the answer is, so it is held from before the Records stage
            // until the publish outcome (and the slot) is known.
            HostCheckpointResult result;
            IDisposable hold = null;
            try
            {
                if (intervalGuard != null)
                {
                    // A request that is bound to be answered Busy must not look at the
                    // writer another checkpoint of this process is holding.
                    if (coordinator.IsInFlight)
                        return Describe(HostCheckpointResult.Busy(HostCheckpointReason.InFlight));
                    // Only a cleanup that began after the wait above can still be here.
                    if (coordinator.IsInMaintenance) return CleanupStillFinishing();
                    // A request that only finishes the native slot a committed head still owes
                    // takes no hold and is never refused by the guard.
                    if (!OnlyFinishesAnOwedSlot(request) &&
                        !TryHoldInterval(out hold, out HostCheckpointOperatorReport refused))
                        return refused;
                }
                result = coordinator.Request(request);
            }
            finally { ReleaseIntervalHold(hold); }

            // The publisher's committed head is definite even when the host's native
            // slot could not be materialized. Advance party metadata from that exact
            // recorded manifest; retention remains tied to a completed accepted save.
            if (HasDefiniteMaterializationCommit(result))
                NotifyDefinitelyCommittedHead(result.Head);

            // A cleanup that claimed the store after the early checks (or while the request read the
            // census) leaves a Busy answer that nobody asked it to stop for, and the redirect that answer
            // promises would be refused by it. Ask now, and say what it was.
            if (result.Kind == HostCheckpointResultKind.Busy && coordinator.IsInMaintenance)
                return CleanupStillFinishing();

            if (!result.IsAccepted && JournalPresent())
            {
                Interlocked.Exchange(ref recoveryRequired, 1);
                return RestartReport(result);
            }
            // A new campaign's head is not the running campaign's: the party is not told of it.
            if (result.IsAccepted && !result.Coalesced &&
                !result.CompletedPendingMaterialization && !result.IsNewCampaign)
                NotifyPublished(result.Head);
            return Describe(result);
        }

        /// <summary>
        /// The answer of a request that met a cleanup which was asked to stop and had not ended: Busy,
        /// with the reason value every Busy of an occupied store has, and words that say what it was.
        /// Asking for the stop is what lets the write the save entry falls back to be admitted.
        /// </summary>
        private HostCheckpointOperatorReport CleanupStillFinishing()
        {
            coordinator.RequestMaintenanceStop();
            const string why = "checkpoint cleanup was still finishing";
            return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Busy,
                "Checkpoint busy: " + why + ".", "Nothing was started; try again in a moment.",
                false, HostCheckpointResult.Busy(HostCheckpointReason.InFlight), why, why);
        }

        /// <summary>
        /// True when the coordinator would only finish the native slot a committed head still
        /// owes. Such a request captures and publishes nothing, so it has no look-to-publish
        /// window to protect, and a record round does not ask its guard for it either. Asking
        /// would let a writer that cannot be held keep the slot owed, and an owed slot refuses
        /// the ordinary writer the save entry falls back to, so that save would be written
        /// nowhere. The preflight is advice only: the coordinator reads the world again, and a
        /// checkpoint that started after all would still refuse an interval at its Receipts
        /// stage. It is asked only while a slot is owed, so a request with nothing owed pays
        /// for no extra read of the session or the head.
        /// </summary>
        private bool OnlyFinishesAnOwedSlot(HostCheckpointRequest request)
        {
            if (!coordinator.HasPendingMaterialization) return false;
            try
            {
                return coordinator.Preflight(request, out _) ==
                    HostCheckpointPreflight.CompletesOwedSlot;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Reads the live head, then takes the interval writer and reads the store in three
        /// answers. True means the writer is held (<paramref name="hold"/>) and the store shows no
        /// interval. False means nothing is held and <paramref name="refusal"/> is the Rejected
        /// report: no head, a head of another campaign, no writer, an interval, or a store that
        /// could not be read. A guard that throws, or that answers true with no hold, holds nothing.
        /// </summary>
        private bool TryHoldInterval(out IDisposable hold, out HostCheckpointOperatorReport refusal)
        {
            hold = null;
            refusal = null;

            CampaignRevisionReference head;
            bool headRead;
            try { headRead = seams.LiveHead.TryRead(out head); }
            catch (Exception)
            {
                head = null;
                headRead = false;
            }
            if (!headRead || head == null)
            {
                refusal = Describe(HostCheckpointResult.Rejected(HostCheckpointReason.NoCampaignHead));
                return false;
            }
            if (head.CampaignId != campaignId)
            {
                refusal = Rejected("the live campaign head is not this campaign's");
                return false;
            }

            IDisposable taken = null;
            HostCheckpointIntervalEvidence evidence = HostCheckpointIntervalEvidence.Unreadable;
            string why = null;
            bool held;
            try { held = intervalGuard.TryHold(head, out taken, out evidence, out why); }
            catch (Exception)
            {
                ReleaseIntervalHold(taken);
                refusal = IntervalRefusal(IntervalNotHeldWords,
                    "the interval store could not be held", null);
                return false;
            }
            if (!held || taken == null)
            {
                ReleaseIntervalHold(taken);
                refusal = IntervalRefusal(IntervalNotHeldWords,
                    "the interval store could not be held", why);
                return false;
            }
            if (evidence != HostCheckpointIntervalEvidence.Absent)
            {
                ReleaseIntervalHold(taken);
                refusal = evidence == HostCheckpointIntervalEvidence.Present
                    ? IntervalRefusal(MultiplayerSaveWording.RoundFailure(
                            HostCheckpointRoundCause.IntervalPresent, null, null),
                        "the campaign has an actor-operation interval", null)
                    : IntervalRefusal(MultiplayerSaveWording.RoundFailure(
                            HostCheckpointRoundCause.IntervalUnreadable, null, null),
                        "the interval store could not be read", why);
                return false;
            }

            hold = taken;
            return true;
        }

        /// <summary>
        /// What the host reads when the interval writer could not be held at all: the writer or
        /// the campaign's selection was busy for a moment (another save of this process, a
        /// player being prepared to join) or its lock could not be opened. Nothing was read
        /// and found wrong, and nothing is latched, so the words say neither.
        /// </summary>
        internal const string IntervalNotHeldWords =
            "this game's record of player actions was busy or could not be opened; " +
            "the next save tries again";

        private static void ReleaseIntervalHold(IDisposable hold)
        {
            if (hold == null) return;
            try { hold.Dispose(); }
            catch (Exception) { /* a hold that cannot be released never changes the answer */ }
        }

        // An interval and an unreadable store use the plain words the record round has for the
        // same two causes; a writer that could not be held has its own. No coordinator ran, so
        // there is no result, no operation and no stage; the save entry falls back as for any
        // refusal that committed nothing.
        private static HostCheckpointOperatorReport IntervalRefusal(string plain, string detail,
            string guardWhy)
        {
            string line = string.IsNullOrEmpty(guardWhy) ? detail : guardWhy;
            return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Rejected,
                "Checkpoint rejected: " + plain + ".", line, false, null,
                plain + " (" + line + ")", plain);
        }

        /// <summary>
        /// Runs the host's own plain save as a checkpoint and answers in the terms of the
        /// save entry that asked: saved, or not saved with a fallback, or committed with
        /// the slot still owed. A committed head that still owed its native slot is
        /// completed first by the coordinator without capturing anything, so it is
        /// followed by one more request that captures this save's own state; the answer is
        /// Saved only when the head and its slot are both done for this call.
        /// <para>
        /// The words never claim a save this call did not make. An answer that leaves the call
        /// to the redirect promises an ordinary native write, and the entry tells the host that
        /// write was made; a committed head that still owes its slot refuses every ordinary
        /// writer (<see cref="IsHoldingWriters"/>). So while the slot of an earlier head is
        /// still owed after the call, the answer is the committed-slot-owed one (no fallback,
        /// the caller fails once) saying that this save was not made and that the earlier one
        /// is unfinished. Only a head this call itself published is called saved progress.
        /// </para>
        /// </summary>
        internal TypedHostSaveAnswer RunForPlainSave()
        {
            CampaignRevisionReference owedBefore = coordinator.PendingMaterializationHead;
            HostCheckpointOperatorReport report = RunForLocalHost();
            if (IsOwedSlotCompletion(report)) report = RunForLocalHost();
            TypedHostSaveAnswer answer = Classify(report);

            CampaignRevisionReference owed = coordinator.PendingMaterializationHead;
            if (owed == null) return NotPromisingARefusedRedirect(report, answer);
            // A slot is owed after the call. When it is the head that was already owed before
            // it, this call published nothing: it was refused (and the redirect it would fall
            // back to cannot write under the owed slot), or it only tried that slot again.
            bool publishedByThisCall = !answer.NeedsRedirect && !owed.Equals(owedBefore);
            return publishedByThisCall
                ? answer
                : NotSavedOverAnOwedSlot(report, owed, answer.NeedsRedirect);
        }

        /// <summary>
        /// An answer that leaves the call to the redirect promises an ordinary native write. While a
        /// record round is open (the shape a roster that shrank to the host leaves behind) the writer
        /// hold lasts across frames and refuses that write, so the promise would be false. Such a call
        /// gets the no-fallback answer instead, in words that say so; the caller fails once. (A request
        /// in flight is not asked about: it lives on this thread and has ended before the redirect.)
        /// </summary>
        private TypedHostSaveAnswer NotPromisingARefusedRedirect(HostCheckpointOperatorReport report,
            TypedHostSaveAnswer answer)
        {
            if (!answer.NeedsRedirect || report.Kind != HostCheckpointOperatorKind.Busy ||
                DescribeWriterHold() != HostCheckpointWriterHold.Round) return answer;
            return TypedHostSaveAnswer.CommittedSlotOwed(
                "This save was not made (a multiplayer save is running). Save again when it finishes.");
        }

        /// <summary>
        /// Runs the host's own save as the separate new campaign <paramref name="newCampaignId"/>
        /// (a named save that keeps every other save). Saved only when the new campaign's head and
        /// its own save slot are both written; the running campaign and the slot it may still owe
        /// are not touched, so nothing here is retried or redirected.
        /// </summary>
        internal TypedHostSaveAnswer RunForPlainSaveAsNewCampaign(Guid newCampaignId)
        {
            if (newCampaignId == Guid.Empty)
                return TypedHostSaveAnswer.NotSaved("the new save has no campaign id");
            return Classify(RunForLocalHost(newCampaignId));
        }

        private const int OwedSlotReasonCharacters = 170;

        private static TypedHostSaveAnswer NotSavedOverAnOwedSlot(
            HostCheckpointOperatorReport report, CampaignRevisionReference owed, bool refused)
        {
            string revision = "(revision " +
                owed.Revision.ToString(CultureInfo.InvariantCulture) + ")";
            string finish = report.RestartRequired
                ? "Restart the game to finish it."
                : "Save again, or restart the game, to finish it.";
            if (!refused)
                return TypedHostSaveAnswer.CommittedSlotOwed(
                    "This save was not made: the save slot of an earlier save in the campaign's " +
                    "checkpoint " + revision + " still could not be refreshed, and no new save " +
                    "is made until it is. " + finish);

            string why = report.PlainReason.Length != 0 ? report.PlainReason
                : report.Reason.Length != 0 ? report.Reason : report.Summary;
            if (why.Length > OwedSlotReasonCharacters)
                why = why.Substring(0, OwedSlotReasonCharacters) + "...";
            return TypedHostSaveAnswer.CommittedSlotOwed(
                "This save was not made (" + why + "). An earlier save is in the campaign's " +
                "checkpoint " + revision + ", but its save slot is still not refreshed, so no " +
                "separate co-op save could be written either. " + finish);
        }

        private static bool IsOwedSlotCompletion(HostCheckpointOperatorReport report)
            => report.Result != null && report.Result.IsAccepted &&
               report.Result.CompletedPendingMaterialization;

        private static TypedHostSaveAnswer Classify(HostCheckpointOperatorReport report)
        {
            HostCheckpointResult result = report.Result;
            if (report.Kind == HostCheckpointOperatorKind.Accepted)
            {
                // Only a checkpoint of this save's own moment is a save: an answer that
                // reused the one just completed, or only refreshed a slot an earlier one
                // owed, captured nothing of this call.
                if (result == null)
                    return TypedHostSaveAnswer.NotSaved("the checkpoint gave no answer");
                if (result.Coalesced)
                    return TypedHostSaveAnswer.NotSaved(
                        "an identical checkpoint was just completed, not this save");
                if (result.CompletedPendingMaterialization)
                    return TypedHostSaveAnswer.NotSaved(
                        "the checkpoint only refreshed the save slot an earlier one owed");
                return TypedHostSaveAnswer.Saved;
            }

            // A head committed only when the publisher moved it, and only the native
            // slot can fail after that.
            if (result != null && result.Kind == HostCheckpointResultKind.Failed &&
                result.Head != null)
            {
                string revision = " (revision " +
                    result.Head.Revision.ToString(CultureInfo.InvariantCulture) + ")";
                return TypedHostSaveAnswer.CommittedSlotOwed(
                    "Your progress is saved in the campaign's checkpoint" + revision +
                    ", but its save slot could not be refreshed; " +
                    (report.RestartRequired
                        ? "restart the game to finish it."
                        : "your next save, or a restart, refreshes it."));
            }

            string reason = report.Reason.Length == 0 ? report.Summary : report.Reason;
            if (report.RestartRequired && result != null)
                return TypedHostSaveAnswer.CommitUncertain(reason, report.PlainReason);
            return TypedHostSaveAnswer.NotSaved(reason, report.PlainReason);
        }

        /// <summary>
        /// Answers a finished record round in the terms of the save entry that asked: the same
        /// classification as a plain save of one, with the players named by the lobby's names.
        /// </summary>
        internal static TypedHostSaveAnswer ClassifyRound(HostCheckpointRoundResult result,
            Func<ulong, string> nameOf)
            => Classify(DescribeRound(result, nameOf));

        /// <summary>
        /// Records what a finished round means for the next one. A coordinator that stopped without
        /// an answer while a publication journal remains may have committed, so no later request is
        /// served until a restart recovers it, exactly as a direct request is treated.
        /// </summary>
        internal void NoteRoundResult(HostCheckpointRoundResult result)
        {
            if (result == null || result.Kind != HostCheckpointRoundResultKind.Answered) return;
            // A save as a new campaign moved nothing of the running campaign.
            if (result.IsAccepted && result.Coordinator != null && result.Coordinator.IsNewCampaign)
                return;
            if (result.IsAccepted && result.Coordinator != null &&
                !result.Coordinator.Coalesced &&
                !result.Coordinator.CompletedPendingMaterialization)
            {
                NotifyPublished(result.Coordinator.Head);
                return;
            }
            if (HasDefiniteMaterializationCommit(result.Coordinator))
                NotifyDefinitelyCommittedHead(result.Coordinator.Head);
            if (JournalPresent()) Interlocked.Exchange(ref recoveryRequired, 1);
        }

        /// <summary>
        /// Retires the service: a running cleanup is asked to stop, an open round is cancelled (its
        /// freeze thaws), then the holds (the writers' and the items') go, whether or not anything is owed.
        /// </summary>
        internal void Retire()
        {
            // A cleanup of a session that has ended stops before its next deletion.
            Volatile.Write(ref retired, 1);
            coordinator.RequestMaintenanceStop();
            try { Volatile.Read(ref round)?.Cancel(HostCheckpointAbortReason.Shutdown); }
            finally
            {
                try { ReleaseWriterHold(); }
                finally { ReleaseItemHold(); }
            }
        }

        private bool JournalPresent()
        {
            try
            {
                string journal = CheckpointPublicationStore.JournalPath(storeRoot, campaignId);
                return File.Exists(journal) || Directory.Exists(journal);
            }
            catch (Exception)
            {
                // A store that cannot be looked at cannot be trusted to be clean.
                return true;
            }
        }

        private static HostCheckpointOperatorReport RestartReport(HostCheckpointResult result)
            => new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Rejected,
                "Checkpoint rejected: a save of this campaign was interrupted and may have " +
                "committed.",
                "Restart the game to recover it before saving another checkpoint.", true,
                result, "a campaign checkpoint was interrupted; restart the game to recover it",
                MultiplayerSaveWording.RoundFailure(HostCheckpointRoundCause.RecoveryRequired, null, null));

        private static HostCheckpointOperatorReport Rejected(string reason)
            => new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Rejected,
                "Checkpoint rejected: " + reason + ".", string.Empty, false, null, reason, reason);

        private static string Explain(HostCheckpointCensusRefusal refusal)
        {
            string text = HostCheckpointCensusPolicy.Describe(refusal);
            return text.Length == 0 ? "the session's players could not be read" : text;
        }

        /// <summary>
        /// Words one coordinator answer: accepted, busy, rejected or failed, with the
        /// reason or the stage and the cause.
        /// </summary>
        internal static HostCheckpointOperatorReport Describe(HostCheckpointResult result)
        {
            if (result == null)
                return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Failed,
                    "Checkpoint failed: the coordinator gave no answer.", string.Empty, false, null);

            switch (result.Kind)
            {
                case HostCheckpointResultKind.Accepted:
                {
                    string revision = result.Head == null
                        ? string.Empty
                        : " (revision " + result.Head.Revision.ToString(CultureInfo.InvariantCulture) + ")";
                    string summary = result.Coalesced
                        ? "Checkpoint accepted: an identical one was just completed" + revision + "."
                        : result.CompletedPendingMaterialization
                            ? "Checkpoint accepted: the unfinished save slot is now refreshed" + revision + "."
                            : "Checkpoint accepted: saved" + revision + ".";
                    string detail = result.RetirementComplete
                        ? string.Empty
                        : "Some pending grant records could not be retired; they stay pending.";
                    return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Accepted,
                        summary, detail, false, result);
                }
                case HostCheckpointResultKind.Busy:
                {
                    string busy = result.Reason == HostCheckpointReason.InFlight
                        ? "another checkpoint is running"
                        : "another save holds the world";
                    return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Busy,
                        "Checkpoint busy: " + busy + ".",
                        "Nothing was started; try again in a moment.", false, result, busy,
                        MultiplayerSaveWording.RefusalReason(result.Reason, 0L));
                }
                case HostCheckpointResultKind.Rejected:
                {
                    string why = ReasonText(result);
                    return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Rejected,
                        "Checkpoint rejected: " + why + ".", string.Empty, false, result, why,
                        MultiplayerSaveWording.RefusalReason(result.Reason,
                            result.RetryAfterMilliseconds));
                }
                default:
                {
                    string stage = result.Stage.ToString();
                    string detail = string.IsNullOrEmpty(result.Detail)
                        ? string.Empty
                        : result.Detail;
                    if (result.Stage == HostCheckpointStage.Materialize && result.Head != null)
                        detail = "The checkpoint itself is saved (revision " +
                            result.Head.Revision.ToString(CultureInfo.InvariantCulture) +
                            "); run the command again to refresh the save slot." +
                            (detail.Length == 0 ? string.Empty : " " + detail);
                    return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Failed,
                        "Checkpoint failed at " + stage + " (" + result.Cause + ").", detail,
                        false, result,
                        "it failed at " + stage + " (" + result.Cause + ")" +
                        (string.IsNullOrEmpty(result.Detail) ? string.Empty : ": " + result.Detail),
                        MultiplayerSaveWording.CoordinatorFailure(result.Stage, result.Cause));
                }
            }
        }

        /// <summary>
        /// Words one round result for the host. A coordinator answer is worded as
        /// <see cref="Describe"/> words it; a round that failed on its own says why in plain words
        /// and names the players it concerns (who did not answer, who could not be reached, whose
        /// keeper holds a tracked story item) by the lobby's names from <paramref name="nameOf"/>.
        /// A Steam id is never printed: a player the lobby has no name for is "a player".
        /// </summary>
        internal static HostCheckpointOperatorReport DescribeRound(HostCheckpointRoundResult result,
            Func<ulong, string> nameOf = null)
        {
            if (result == null)
                return new HostCheckpointOperatorReport(HostCheckpointOperatorKind.Failed,
                    "Checkpoint failed: the round gave no answer.", string.Empty, false, null);
            if (result.Kind == HostCheckpointRoundResultKind.Answered)
                return Describe(result.Coordinator);

            string cause = MultiplayerSaveWording.RoundFailure(result.Cause,
                result.CopyMissingMembers(), nameOf, result.AskBlock);
            HostCheckpointOperatorKind kind = result.Cause == HostCheckpointRoundCause.Disabled
                ? HostCheckpointOperatorKind.Rejected
                : HostCheckpointOperatorKind.Failed;
            bool restart = result.Cause == HostCheckpointRoundCause.RecoveryRequired;
            return new HostCheckpointOperatorReport(kind,
                (kind == HostCheckpointOperatorKind.Rejected ? "Checkpoint rejected: " : "Checkpoint failed: ") +
                cause + ".", string.Empty, restart, null, cause, cause);
        }

        private static string ReasonText(HostCheckpointResult result)
        {
            switch (result.Reason)
            {
                case HostCheckpointReason.InvalidRequest: return "the request was not valid";
                case HostCheckpointReason.CensusUnavailable:
                    return "the session's players could not be read";
                case HostCheckpointReason.NotHost: return "only the host can save a checkpoint";
                case HostCheckpointReason.SessionMismatch:
                    return "the request is for another session";
                case HostCheckpointReason.RequesterNotAdmitted:
                    return "the requester is not an admitted player";
                case HostCheckpointReason.NoCampaignHead:
                    return "this game has no campaign checkpoint head to continue";
                case HostCheckpointReason.RateLimited:
                    long seconds = (result.RetryAfterMilliseconds + 999L) / 1000L;
                    return "too soon after the last one; try again in " +
                        seconds.ToString(CultureInfo.InvariantCulture) + " s";
                default: return result.Reason.ToString();
            }
        }
    }
}
