using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>The four answers one explicit fork request gets.</summary>
    internal enum CampaignForkKind : byte
    {
        /// <summary>The new campaign is published, selected and has its own native slot.</summary>
        Created = 1,

        /// <summary>Another fork, or another save cut, holds the host right now. Nothing started.</summary>
        Busy,

        /// <summary>The request is refused for a stated reason. Nothing started.</summary>
        Rejected,

        /// <summary>A fork started and stopped at a stated stage.</summary>
        Failed
    }

    /// <summary>Why a fork request was answered Busy or Rejected.</summary>
    internal enum CampaignForkReason : byte
    {
        None = 0,

        // Busy.
        InFlight,
        OtherCutOpen,

        // Rejected.
        InvalidRequest,
        CensusUnavailable,
        NotHost,
        SessionMismatch,
        RequesterNotAdmitted,

        /// <summary>Another player is admitted: forks of a shared session come later.</summary>
        RemotePlayerAdmitted,
        NoCampaignHead,

        /// <summary>An earlier fork publication was interrupted; only a restart recovers it.</summary>
        RecoveryRequired
    }

    /// <summary>The step a failed fork stopped at.</summary>
    internal enum CampaignForkStage : byte
    {
        None = 0,
        Parent,
        Cut,
        Identity,
        Reserve,
        Records,
        Capture,
        GrantTip,
        Positions,
        Compose,
        Seal,
        Publish,

        /// <summary>Selecting the committed fork and writing its own native slot.</summary>
        Install
    }

    /// <summary>
    /// One fork answer. A fork is explicit: it makes a new campaign with its own identity,
    /// history and native slot, parented to the source head. The source campaign's head,
    /// containers, history and slot are never written by it. Nothing here carries payload
    /// content.
    /// </summary>
    internal sealed class CampaignForkResult
    {
        internal const int MaximumDetailCharacters = 200;

        private CampaignForkResult(CampaignForkKind kind, CampaignForkReason reason,
            CampaignForkStage stage, HostCheckpointCause cause, string detail, Guid campaignId,
            Guid operationId,
            CampaignRevisionReference sourceHead, CampaignRevisionReference forkHead,
            string slotName, bool slotOwed, bool completedOwedSlot, bool uncertain)
        {
            Kind = kind;
            Reason = reason;
            Stage = stage;
            Cause = cause;
            Detail = Bound(detail);
            CampaignId = campaignId;
            OperationId = operationId;
            SourceHead = sourceHead;
            ForkHead = forkHead;
            SlotName = slotName ?? string.Empty;
            SlotOwed = slotOwed;
            CompletedOwedSlot = completedOwedSlot;
            Uncertain = uncertain;
        }

        internal CampaignForkKind Kind { get; }
        internal CampaignForkReason Reason { get; }
        internal CampaignForkStage Stage { get; }
        internal HostCheckpointCause Cause { get; }

        /// <summary>The cause in plain words; empty for a Created answer.</summary>
        internal string Detail { get; }

        /// <summary>
        /// The new campaign's identity. Empty until a fork chose one; set for Created and for
        /// any failure after the identity was reserved (that id is never reused).
        /// </summary>
        internal Guid CampaignId { get; }

        /// <summary>The exact reservation/publication operation, retained while its slot is owed.</summary>
        internal Guid OperationId { get; }

        internal CampaignRevisionReference SourceHead { get; }

        /// <summary>The new campaign's committed head; null until the fork committed.</summary>
        internal CampaignRevisionReference ForkHead { get; }

        /// <summary>The new campaign's native slot name; empty until it is written.</summary>
        internal string SlotName { get; }

        /// <summary>True once the new campaign's head is committed. It can be finished, never withdrawn.</summary>
        internal bool Committed => ForkHead != null;

        /// <summary>The fork committed but its selection or native slot is not finished.</summary>
        internal bool SlotOwed { get; }

        /// <summary>This call finished the slot an earlier fork owed, and made no new campaign.</summary>
        internal bool CompletedOwedSlot { get; }

        /// <summary>The publish may have committed (its journal is on disk): only a restart recovers it.</summary>
        internal bool Uncertain { get; }

        internal bool IsCreated => Kind == CampaignForkKind.Created;

        /// <summary>This answer in the terms the host's save entry needs.</summary>
        internal NewCampaignForkAnswer ToAnswer()
        {
            switch (Kind)
            {
                case CampaignForkKind.Created:
                    return NewCampaignForkAnswer.Created(ShortName, SlotName);
                case CampaignForkKind.Failed:
                    if (Uncertain) return NewCampaignForkAnswer.CommitUncertain(Detail);
                    if (Committed) return NewCampaignForkAnswer.CreatedSlotOwed(ShortName, Detail);
                    return NewCampaignForkAnswer.NotCreated(Detail);
                default:
                    return NewCampaignForkAnswer.NotCreated(Detail);
            }
        }

        /// <summary>
        /// The short name a player sees for the campaign: the first eight hexadecimal
        /// digits of its identity. A campaign has no other display name.
        /// </summary>
        internal string ShortName => CampaignId == Guid.Empty
            ? string.Empty
            : CampaignId.ToString("N").Substring(0, 8);

        internal static CampaignForkResult Created(Guid campaignId,
            Guid operationId, CampaignRevisionReference sourceHead,
            CampaignRevisionReference forkHead,
            string slotName, bool completedOwedSlot)
            => new CampaignForkResult(CampaignForkKind.Created, CampaignForkReason.None,
                CampaignForkStage.None, HostCheckpointCause.None, null, campaignId,
                operationId, sourceHead,
                forkHead, slotName, false, completedOwedSlot, false);

        internal static CampaignForkResult Busy(CampaignForkReason reason)
            => new CampaignForkResult(CampaignForkKind.Busy, reason, CampaignForkStage.None,
                HostCheckpointCause.None, ReasonText(reason), Guid.Empty, Guid.Empty,
                null, null, null,
                false, false, false);

        internal static CampaignForkResult Rejected(CampaignForkReason reason)
            => new CampaignForkResult(CampaignForkKind.Rejected, reason, CampaignForkStage.None,
                HostCheckpointCause.None, ReasonText(reason), Guid.Empty, Guid.Empty,
                null, null, null,
                false, false, false);

        internal static CampaignForkResult Failed(CampaignForkStage stage,
            HostCheckpointCause cause, string detail, Guid campaignId,
            Guid operationId,
            CampaignRevisionReference sourceHead, CampaignRevisionReference forkHead,
            bool slotOwed, bool uncertain)
            => new CampaignForkResult(CampaignForkKind.Failed, CampaignForkReason.None, stage,
                cause, "it failed at " + stage + " (" + cause + ")" +
                    (string.IsNullOrEmpty(detail) ? string.Empty : ": " + detail),
                campaignId, operationId, sourceHead, forkHead, null, slotOwed, false, uncertain);

        /// <summary>Plain words for a Busy or Rejected reason.</summary>
        internal static string ReasonText(CampaignForkReason reason)
        {
            switch (reason)
            {
                case CampaignForkReason.InFlight:
                    return "another save as a new campaign is running";
                case CampaignForkReason.OtherCutOpen:
                    return "another save holds the world";
                case CampaignForkReason.InvalidRequest:
                    return "the request was not valid";
                case CampaignForkReason.CensusUnavailable:
                    return "the session's players could not be read";
                case CampaignForkReason.NotHost:
                    return "only the host can save as a new campaign";
                case CampaignForkReason.SessionMismatch:
                    return "the request is for another session";
                case CampaignForkReason.RequesterNotAdmitted:
                    return "the requester is not an admitted player";
                case CampaignForkReason.RemotePlayerAdmitted:
                    return "saving as a new campaign with other players in the session " +
                        "comes in a later version";
                case CampaignForkReason.NoCampaignHead:
                    return "this game has no campaign checkpoint to start a new campaign from";
                case CampaignForkReason.RecoveryRequired:
                    return "a campaign save was interrupted and may have committed; " +
                        "restart the game to recover it";
                default:
                    return reason.ToString();
            }
        }

        private static string Bound(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            char[] clean = new char[Math.Min(text.Length, MaximumDetailCharacters)];
            for (int i = 0; i < clean.Length; i++)
                clean[i] = char.IsControl(text[i]) ? ' ' : text[i];
            return new string(clean);
        }
    }

    /// <summary>
    /// Publishes a fork candidate through the typed route into the source campaign's
    /// store. It is a seam so a test can stand in for the store; the production publisher
    /// is <see cref="TypedCampaignForkPublisher"/>.
    /// </summary>
    internal interface ICampaignForkPublisher
    {
        CompleteCheckpointPublicationOutcome TryPublish(string storeRoot,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactSourceManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence);
    }

    /// <summary>The standard fork publisher: the composed publisher's typed fork route.</summary>
    internal sealed class TypedCampaignForkPublisher : ICampaignForkPublisher
    {
        public CompleteCheckpointPublicationOutcome TryPublish(string storeRoot,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactSourceManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence)
            => CompleteCheckpointPublisher.TryPublishTypedFork(storeRoot, candidate,
                exactSourceManifest, operationId, evidence);
    }

    /// <summary>
    /// Every seam the fork is built from. The first group is the same game-bound
    /// readings the host checkpoint uses; nothing here names a Unity, Steam or native type.
    /// </summary>
    internal sealed class CampaignForkSeams
    {
        internal IHostCheckpointCensus Census { get; set; }
        internal IHostCheckpointLiveHead LiveHead { get; set; }
        internal IHostCheckpointParentSource Parents { get; set; }
        internal IHostCheckpointMemberRecords Records { get; set; }
        internal IHostCheckpointNativeCapture Capture { get; set; }
        internal IHostCheckpointGrantTips GrantTips { get; set; }
        internal HostCheckpointPositionsBuilder Positions { get; set; }
        internal ICompleteCheckpointTypedAdmission Admission { get; set; }
        internal ICampaignForkPublisher Publisher { get; set; }
        internal ICampaignForkInstaller Installer { get; set; }
        internal ICheckpointMaterializationIntentOwner MaterializationIntent { get; set; }

        internal bool IsComplete => Census != null && LiveHead != null && Parents != null &&
            Records != null && Capture != null && GrantTips != null && Positions != null &&
            Admission != null && Publisher != null && Installer != null;

        internal CampaignForkSeams Copy() => new CampaignForkSeams
        {
            Census = Census,
            LiveHead = LiveHead,
            Parents = Parents,
            Records = Records,
            Capture = Capture,
            GrantTips = GrantTips,
            Positions = Positions,
            Admission = Admission,
            Publisher = Publisher,
            Installer = Installer,
            MaterializationIntent = MaterializationIntent
        };
    }

    /// <summary>
    /// The explicit fork of the running campaign: a NEW campaign with its own identity, its
    /// own history and its own native slot, whose lineage records the source campaign and the
    /// exact source head as its parent. A host with other players admitted is refused: a
    /// shared session's fork needs every member's record, which no carrier supplies yet.
    /// <para>
    /// It runs the same stopped-save cut, fresh host record, native capture, grant tip,
    /// positions and typed admission as a continuation checkpoint, then publishes a Fork
    /// candidate through the typed fork route into the source's store, and installs the
    /// committed fork (local selection and its own <c>coop_&lt;id&gt;</c> slot). The source
    /// campaign's head, containers, history and slot are never written; its pending grants
    /// are not retired; its live session is not rebound.
    /// </para>
    /// <para>
    /// Failure. Before the head commits, nothing of the new campaign exists but a reserved,
    /// never reused identity: no head, journal, selection or slot. Once the head commits it is
    /// never withdrawn; if its selection or slot is then not finished, the next request
    /// finishes that fork instead of starting another. A publish that may have committed
    /// (its journal is on disk) latches: only a restart recovers it, and no further fork runs
    /// until then.
    /// </para>
    /// Single-threaded, main thread: a concurrent or re-entrant request is answered Busy.
    /// It makes a new campaign every time it is asked, so there is no coalescing and no rate
    /// limit.
    /// </summary>
    internal sealed class CampaignForkCoordinator
    {
        private readonly object sync = new object();
        private readonly CampaignForkSeams seams;
        private readonly string storeRoot;
        private readonly Func<Guid> newCampaignId;
        private readonly Func<Guid> newOperationId;
        private readonly Func<HostCheckpointCensusRefusal> censusRefusal;

        private bool inFlight;
        private bool recoveryRequired;
        private CampaignForkResult owed;

        private CampaignForkCoordinator(CampaignForkSeams ownedSeams, string root,
            Func<Guid> campaignIds, Func<Guid> operationIds,
            Func<HostCheckpointCensusRefusal> explainCensus)
        {
            seams = ownedSeams;
            storeRoot = root;
            newCampaignId = campaignIds;
            newOperationId = operationIds;
            censusRefusal = explainCensus;
        }

        /// <summary>
        /// Builds a coordinator over the source campaign's publication store root. The id
        /// sources must return a fresh, nonempty id every time; both default to new GUIDs.
        /// The census explanation is optional: it only words a refused census.
        /// </summary>
        internal static bool TryCreate(CampaignForkSeams seams, string storeRoot,
            Func<Guid> campaignIds, Func<Guid> operationIds,
            Func<HostCheckpointCensusRefusal> explainCensus,
            out CampaignForkCoordinator coordinator)
        {
            coordinator = null;
            if (seams == null || !seams.IsComplete || string.IsNullOrWhiteSpace(storeRoot))
                return false;
            coordinator = new CampaignForkCoordinator(seams.Copy(), storeRoot,
                campaignIds ?? Guid.NewGuid, operationIds ?? Guid.NewGuid, explainCensus);
            return true;
        }

        /// <summary>True from the moment a request is admitted to run until its result is returned.</summary>
        internal bool IsInFlight
        {
            get { lock (sync) return inFlight; }
        }

        /// <summary>True while a committed fork still owes its selection or native slot.</summary>
        internal bool HasOwedSlot
        {
            get { lock (sync) return owed != null; }
        }

        /// <summary>True after a publish that may have committed; only a restart recovers it.</summary>
        internal bool RecoveryRequired
        {
            get { lock (sync) return recoveryRequired; }
        }

        /// <summary>
        /// Called as each stage begins, before the stage does any work. It is for tests that
        /// must act between two stages; an exception it throws is ignored.
        /// </summary>
        internal Action<CampaignForkStage> StageObserver { get; set; }

        /// <summary>
        /// Runs one request to its single result. The caller supplies the host as the
        /// requester and its session; everything else is read from the seams.
        /// </summary>
        internal CampaignForkResult Request(HostCheckpointRequest request)
        {
            if (request == null || request.RequesterSteamId == 0UL ||
                request.SessionId == Guid.Empty)
                return CampaignForkResult.Rejected(CampaignForkReason.InvalidRequest);

            Run run;
            lock (sync)
            {
                if (inFlight) return CampaignForkResult.Busy(CampaignForkReason.InFlight);
                inFlight = true;
                run = new Run();
            }

            CampaignForkResult result = null;
            try
            {
                result = Execute(run, request);
            }
            catch (Exception ex)
            {
                result = Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "unexpected " + ex.GetType().Name);
            }
            finally
            {
                Finish(run, result);
            }
            return result;
        }

        // ------------------------------------------------------------------------
        // Admission

        private CampaignForkResult Execute(Run run, HostCheckpointRequest request)
        {
            if (RecoveryRequired)
                return CampaignForkResult.Rejected(CampaignForkReason.RecoveryRequired);

            CampaignForkResult refused = Admit(request, out HostCheckpointCensus census,
                out CampaignRevisionReference head);
            if (refused != null) return refused;
            run.Census = census;
            run.Head = head;

            // A committed fork that still owes its slot comes first: it is finished, and no
            // second campaign is made by the same request.
            CampaignForkResult pending;
            lock (sync) pending = owed;
            if (pending != null) return CompleteOwed(run, pending);

            return RunPipeline(run);
        }

        // The sender, the session, the host and the roster against the census, then the live
        // head. It reads and changes nothing; it answers the Rejected result, or null to go on.
        private CampaignForkResult Admit(HostCheckpointRequest request,
            out HostCheckpointCensus census, out CampaignRevisionReference head)
        {
            head = null;
            if (!TryReadCensus(out census))
                return CampaignForkResult.Rejected(ExplainCensus());
            if (!census.LocalIsHost || census.LocalActorSteamId != census.HostSteamId)
                return CampaignForkResult.Rejected(CampaignForkReason.NotHost);
            if (request.SessionId != census.AcceptedSessionId)
                return CampaignForkResult.Rejected(CampaignForkReason.SessionMismatch);
            if (!census.ContainsActor(request.RequesterSteamId))
                return CampaignForkResult.Rejected(CampaignForkReason.RequesterNotAdmitted);
            if (census.RosterCount > 1)
                return CampaignForkResult.Rejected(CampaignForkReason.RemotePlayerAdmitted);
            head = ReadLiveHead();
            if (head == null)
                return CampaignForkResult.Rejected(CampaignForkReason.NoCampaignHead);
            return null;
        }

        private CampaignForkReason ExplainCensus()
        {
            HostCheckpointCensusRefusal refusal;
            try
            {
                refusal = censusRefusal == null
                    ? HostCheckpointCensusRefusal.SessionUnavailable : censusRefusal();
            }
            catch (Exception)
            {
                refusal = HostCheckpointCensusRefusal.SessionUnavailable;
            }
            return refusal == HostCheckpointCensusRefusal.RemotePlayerAdmitted
                ? CampaignForkReason.RemotePlayerAdmitted
                : refusal == HostCheckpointCensusRefusal.NotHost
                    ? CampaignForkReason.NotHost
                    : CampaignForkReason.CensusUnavailable;
        }

        // ------------------------------------------------------------------------
        // The pipeline

        private CampaignForkResult RunPipeline(Run run)
        {
            CampaignForkResult stop;
            if ((stop = OpenParent(run)) != null) return stop;
            if ((stop = OpenCut(run)) != null) return stop;
            if ((stop = ChooseIdentity(run)) != null) return stop;
            if ((stop = Reserve(run)) != null) return stop;
            if ((stop = CollectRecords(run)) != null) return stop;
            if ((stop = CaptureNative(run)) != null) return stop;
            if ((stop = ReadGrantTip(run)) != null) return stop;
            if ((stop = BuildPositions(run)) != null) return stop;
            if ((stop = Compose(run)) != null) return stop;
            if ((stop = Seal(run)) != null) return stop;
            if ((stop = Publish(run)) != null) return stop;
            return Install(run, false);
        }

        // Finishes the slot of a fork that committed earlier. The source head the host has
        // moved on to since is irrelevant: the fork's head is its own and is never withdrawn.
        private CampaignForkResult CompleteOwed(Run run, CampaignForkResult pending)
        {
            run.Reserved = true;
            run.ForkId = pending.CampaignId;
            run.OperationId = pending.OperationId;
            run.Head = pending.SourceHead ?? run.Head;
            run.PublishedHead = pending.ForkHead;
            return Install(run, true);
        }

        private CampaignForkResult OpenParent(Run run)
        {
            Enter(run, CampaignForkStage.Parent);
            IHostCheckpointParent parent = null;
            try
            {
                string refusal;
                bool opened;
                try { opened = seams.Parents.TryOpen(run.Head, out parent, out refusal); }
                catch (Exception)
                {
                    return Fail(run, run.Stage, HostCheckpointCause.Fault,
                        "the parent source threw");
                }
                if (!opened || parent == null)
                    return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                        refusal);

                CheckpointManifest manifest = parent.Manifest;
                if (manifest == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference reference, out _) ||
                    !reference.Equals(run.Head))
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                        "the reopened source is not the live head");
                run.ParentManifest = manifest;
                run.ActiveParentRecords = new byte[run.Census.RosterCount][];

                // Every enrolled character that is not active is carried exactly: a fork
                // cannot invent an offline keeper, nor change one.
                for (int i = 0; i < manifest.CharacterCount; i++)
                {
                    CheckpointCharacterReference descriptor = manifest.GetCharacter(i);
                    if (run.Census.ContainsActor(descriptor.SteamId))
                    {
                        if (parent.TryReadCharacterRecord(descriptor.SteamId,
                                out byte[] activeBytes) &&
                            CompleteCheckpointCharacterRecord.TryCreate(activeBytes,
                                out CompleteCheckpointCharacterRecord activeParent, out _) &&
                            activeParent.Reference.Equals(descriptor))
                            run.ActiveParentRecords[
                                run.Census.IndexOfActor(descriptor.SteamId)] = activeBytes;
                        continue;
                    }
                    if (!parent.TryReadCharacterRecord(descriptor.SteamId, out byte[] bytes) ||
                        !CompleteCheckpointCharacterRecord.TryCreate(bytes,
                            out CompleteCheckpointCharacterRecord retained, out _) ||
                        !retained.Reference.Equals(descriptor))
                        return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                            "a retained record could not be carried exactly");
                    run.Carried.Add(retained);
                }
                return Revalidate(run);
            }
            finally
            {
                if (parent != null)
                {
                    try { parent.Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        // The new identity and its lineage. The identity must be nonempty and differ from the
        // source's; the lineage then names the exact source head as the fork's parent.
        private CampaignForkResult ChooseIdentity(Run run)
        {
            Enter(run, CampaignForkStage.Identity);
            Guid id;
            try { id = newCampaignId(); }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the campaign id source threw");
            }
            if (id == Guid.Empty || id == run.Head.CampaignId)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "no new campaign id");
            if (!CampaignLineage.TryFork(id, run.Head, out CampaignLineage lineage, out _))
                return Fail(run, run.Stage, HostCheckpointCause.Refused,
                    "the head cannot be forked");
            run.ForkId = id;
            run.Lineage = lineage;
            return null;
        }

        private CampaignForkResult OpenCut(Run run)
        {
            Enter(run, CampaignForkStage.Cut);
            HostCheckpointCensus census = run.Census;
            StoppedSaveCut cut;
            StoppedSaveCutFailure cutFailure;
            bool opened;
            try
            {
                // The cut is the SOURCE campaign's: it fences the exact source head the fork
                // parents, and holds the writer gate while the world is captured.
                opened = StoppedSaveCut.TryOpen(run.Head.CampaignId, run.Head,
                    run.ParentManifest, census.HostSteamId, census.LocalActorSteamId,
                    census.LocalIsHost, census.AcceptedSessionId, census.CopyRoster(),
                    () => IsPassivelyCurrent(run), ReadLiveHead, ReadHostSteamId,
                    out cut, out cutFailure);
            }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault, "opening the cut threw");
            }
            if (!opened)
            {
                if (cutFailure == StoppedSaveCutFailure.CutInProgress)
                    // Another save cut holds the writer gate. Nothing was ours.
                    return CampaignForkResult.Busy(CampaignForkReason.OtherCutOpen);
                return Fail(run, run.Stage, CauseOfCut(run, cutFailure), "cut " + cutFailure);
            }
            run.Cut = cut;
            return null;
        }

        private CampaignForkResult Reserve(Run run)
        {
            Enter(run, CampaignForkStage.Reserve);
            Guid operation;
            try { operation = newOperationId(); }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the operation id source threw");
            }
            if (operation == Guid.Empty)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput, "no operation id");
            run.OperationId = operation;

            // The stage id is the operation id, exactly as the publisher derives it, so the
            // publisher's own reservation is an exact retry of this one. The source head is
            // both the selected parent and the observed source head: this fork is of the
            // head the session is on, never of a historical revision.
            if (!CheckpointPublicationStore.TryReserveBeforeCapture(storeRoot, run.ForkId,
                    operation, operation, CampaignLineageKind.Fork, run.Head, run.Head,
                    out _, out CheckpointPublicationFailure failure))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    ReservationText(failure));
            run.Reserved = true;

            run.Context = new HostCheckpointContext(run.Census, run.Head, operation,
                () => IsPassivelyCurrent(run));
            if (!run.Cut.TryEnterWriter(out StoppedSaveCut.WriterScope scope))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "the cut would not admit its own writer");
            run.Scope = scope;
            return Revalidate(run);
        }

        private CampaignForkResult CollectRecords(Run run)
        {
            Enter(run, CampaignForkStage.Records);
            HostCheckpointCensus census = run.Census;
            for (int i = 0; i < census.RosterCount; i++)
            {
                ulong actor = census.GetRosterMember(i);
                CheckpointCharacterReference parentRecord = null;
                bool enrolled = run.ParentManifest.TryGetCharacter(actor, out parentRecord);
                ulong expected = enrolled ? parentRecord.Revision + 1UL : 1UL;
                var query = new HostCheckpointMemberQuery(run.Context, actor, parentRecord,
                    expected, run.ActiveParentRecords[i]);

                byte[] bytes;
                string refusal;
                bool prepared;
                try { prepared = seams.Records.TryPrepare(query, out bytes, out refusal); }
                catch (Exception)
                {
                    return Fail(run, run.Stage, HostCheckpointCause.Fault,
                        "the record source threw");
                }
                CampaignForkResult stale = Revalidate(run);
                if (stale != null) return stale;
                if (!prepared)
                    return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                        refusal);

                // The record must be this member's own and exactly one revision on: the
                // host's record never stands in for another member, and a record that did
                // not advance is stale state, not a save.
                if (!CompleteCheckpointCharacterRecord.TryCreate(bytes,
                        out CompleteCheckpointCharacterRecord record, out _) ||
                    record.SteamId != actor || record.Revision != expected)
                    return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                        "a member's record is not its own fresh record");
                if (!run.Cut.TryRecordMember(record.Reference,
                        out StoppedSaveCutFailure recordFailure))
                    return Fail(run, run.Stage, CauseOfCut(run, recordFailure),
                        "cut " + recordFailure);
                run.Active.Add(record);
            }
            return null;
        }

        private CampaignForkResult CaptureNative(Run run)
        {
            Enter(run, CampaignForkStage.Capture);
            HostCheckpointNativeCapture capture;
            string refusal;
            bool captured;
            try { captured = seams.Capture.TryCapture(run.Context, out capture, out refusal); }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the native capture threw");
            }
            CampaignForkResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!captured)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);
            if (capture == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the native capture produced nothing");
            run.NativeCapture = capture;
            return null;
        }

        private CampaignForkResult ReadGrantTip(Run run)
        {
            Enter(run, CampaignForkStage.GrantTip);
            CampaignGrantTip tip;
            string refusal;
            bool read;
            try { read = seams.GrantTips.TryRead(run.Head, out tip, out refusal); }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the grant tip source threw");
            }
            CampaignForkResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!read)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused), refusal);
            if (tip == null || tip.ParentHead == null || !tip.ParentHead.Equals(run.Head))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the grant tip is not the source head's");
            run.GrantTip = tip;
            return null;
        }

        private CampaignForkResult BuildPositions(Run run)
        {
            Enter(run, CampaignForkStage.Positions);
            run.AllRecords = AllRecordsAscending(run);
            var characters = new List<CheckpointCharacterReference>(run.AllRecords.Count);
            var capsules = new List<byte[]>(run.AllRecords.Count);
            foreach (CompleteCheckpointCharacterRecord record in run.AllRecords)
            {
                characters.Add(record.Reference);
                capsules.Add(record.CopyBytes());
            }

            CheckpointCharacterPositions positions;
            CheckpointCharacterPositionsFailure failure;
            bool built;
            try
            {
                built = seams.Positions(run.NativeCapture.DiagnosticSlot,
                    run.NativeCapture.SavedAtUtc, characters, capsules,
                    run.Census.CopyRoster(), run.Census.HostSteamId, run.Context.IsCurrent,
                    out positions, out failure);
            }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the positions builder threw");
            }
            CampaignForkResult stale = Revalidate(run);
            if (stale != null) return stale;
            if (!built)
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "positions " + failure);
            if (positions == null)
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "no positions were built");
            run.Positions = positions;
            return null;
        }

        private CampaignForkResult Compose(Run run)
        {
            Enter(run, CampaignForkStage.Compose);
            // The writer scope belongs to the stopped-world reads above and must end before
            // the cut seals.
            run.ReleaseScope();

            // A fork starts a fresh mutation interval of its own: the receipts are the empty
            // bootstrap set of its first checkpoint. The source's interval is not touched.
            if (!MutationReceipts.TryCreateBootstrap(run.Lineage,
                    out MutationReceipts receipts, out _))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the fork's receipts cannot be built");

            HostCheckpointNativeCapture capture = run.NativeCapture;
            if (!CompleteCheckpointBlob.TryCreate(1, capture.CopyData(),
                    out CompleteCheckpointBlob nativeData, out _) ||
                !CompleteCheckpointBlob.TryCreate(capture.InfoFormatVersion, capture.CopyInfo(),
                    out CompleteCheckpointBlob nativeInfo, out _) ||
                !CompleteCheckpointBlob.TryCreate((ushort)CheckpointCharacterPositionsCodec.Version,
                    run.Positions.GetEncodedBytes(), out CompleteCheckpointBlob nativePositions,
                    out _))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "a native component is empty");

            if (!CompleteCheckpointComposer.TryComposeWithHistory(run.Lineage,
                    run.ParentManifest, run.GrantTip, nativeData, nativeInfo, nativePositions,
                    receipts, run.AllRecords, run.Census.CopyRoster(),
                    capture.RootMemberDigests,
                    out CompleteCheckpointCandidate candidate,
                    out CompleteCheckpointFailure failure))
                return Fail(run, run.Stage, Classify(run, HostCheckpointCause.Refused),
                    "compose " + failure);
            run.Candidate = candidate;
            return Revalidate(run);
        }

        private CampaignForkResult Seal(Run run)
        {
            Enter(run, CampaignForkStage.Seal);
            if (!run.Cut.TrySeal(out StoppedSaveCutSealed sealedCut,
                    out StoppedSaveCutFailure failure) || sealedCut == null)
                return Fail(run, run.Stage, CauseOfCut(run, failure), "cut " + failure);
            run.Sealed = sealedCut;
            return null;
        }

        private CampaignForkResult Publish(Run run)
        {
            Enter(run, CampaignForkStage.Publish);
            CampaignForkResult stale = Revalidate(run);
            if (stale != null) return stale;
            // The operation is bound to the evidence; a fork states no managed
            // target because its new campaign is not selected until the installer
            // runs after the commit.
            if (!CompleteCheckpointPublicationEvidence.TryCreate(run.Sealed, seams.Admission,
                    () => IsPassivelyCurrent(run), run.OperationId, null, null,
                    out CompleteCheckpointPublicationEvidence evidence))
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publication evidence is incomplete");

            if (seams.MaterializationIntent != null)
            {
                string intentRefusal;
                bool prepared;
                try
                {
                    prepared = seams.MaterializationIntent.TryPrepare(run.Head,
                        run.Candidate.Reference, run.OperationId, out intentRefusal);
                }
                catch (Exception)
                {
                    prepared = false;
                    intentRefusal = "the native-slot recovery intent threw";
                }
                if (!prepared)
                    return Fail(run, run.Stage, HostCheckpointCause.Refused,
                        string.IsNullOrEmpty(intentRefusal)
                            ? "the native-slot recovery intent could not be saved"
                            : intentRefusal);
            }

            CompleteCheckpointPublicationOutcome outcome;
            try
            {
                outcome = seams.Publisher.TryPublish(storeRoot, run.Candidate,
                    run.ParentManifest, run.OperationId, evidence);
            }
            catch (Exception)
            {
                run.Uncertain = JournalPresent(run.ForkId);
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                return Fail(run, run.Stage, HostCheckpointCause.Fault, "the publisher threw");
            }
            if (outcome == null)
            {
                run.Uncertain = JournalPresent(run.ForkId);
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publisher answered nothing");
            }

            if (!outcome.Published || outcome.Head == null)
            {
                // A refusal before any durable intent leaves no journal. One that did leave a
                // journal may have committed, and only a restart recovers it.
                run.Uncertain = JournalPresent(run.ForkId);
                TryAbandonUncommittedIntent(run.Candidate.Reference, run.OperationId);
                HostCheckpointCause cause = HostCheckpointCause.Refused;
                if (outcome.AdmissionFailure == CompleteCheckpointAdmissionFailure.AuthorityNotCurrent)
                    cause = Classify(run, HostCheckpointCause.AuthorityLost);
                else if (outcome.PublicationFailure == CheckpointPublicationFailure.HeadMismatch)
                    cause = HostCheckpointCause.HeadChanged;
                else cause = Classify(run, cause);
                string detail = outcome.AdmissionRefusal != null
                    ? "admission " + outcome.AdmissionFailure
                    : outcome.BudgetExceeded ? "over budget"
                    : "publication " + outcome.PublicationFailure + "/" + outcome.StagingFailure;
                return Fail(run, run.Stage, cause, detail);
            }
            if (!outcome.Head.Equals(run.Candidate.Reference) ||
                outcome.Head.CampaignId != run.ForkId || outcome.Head.Revision != 1UL)
            {
                run.Uncertain = true;
                return Fail(run, run.Stage, HostCheckpointCause.InvalidOutput,
                    "the publisher committed a different head");
            }
            run.PublishedHead = outcome.Head;
            return null;
        }

        private CampaignForkResult Install(Run run, bool completingOwed)
        {
            Enter(run, CampaignForkStage.Install);
            string slotName;
            string refusal;
            bool installed;
            try { installed = seams.Installer.TryInstall(run.PublishedHead, out slotName, out refusal); }
            catch (Exception)
            {
                return Fail(run, run.Stage, HostCheckpointCause.Fault,
                    "the installer threw");
            }
            if (!installed || string.IsNullOrEmpty(slotName))
                return Fail(run, run.Stage, HostCheckpointCause.Refused,
                    string.IsNullOrEmpty(refusal) ? "the new campaign's save was not written"
                        : refusal);
            if (seams.MaterializationIntent != null)
            {
                try
                {
                    if (!seams.MaterializationIntent.TryComplete(run.PublishedHead,
                            run.OperationId, out refusal))
                        return Fail(run, run.Stage, HostCheckpointCause.Refused,
                            string.IsNullOrEmpty(refusal)
                                ? "the exact native-slot receipt could not be verified"
                                : refusal);
                }
                catch (Exception)
                {
                    return Fail(run, run.Stage, HostCheckpointCause.Fault,
                        "the native-slot recovery intent could not be verified");
                }
            }
            return CampaignForkResult.Created(run.ForkId, run.OperationId,
                run.Head, run.PublishedHead,
                slotName, completingOwed);
        }

        private void TryAbandonUncommittedIntent(CampaignRevisionReference target,
            Guid operationId)
        {
            if (seams.MaterializationIntent == null) return;
            try { seams.MaterializationIntent.TryAbandonUncommitted(target, operationId); }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------------
        // Authority and currentness

        private CampaignForkResult Revalidate(Run run)
        {
            HostCheckpointCause cause = Classify(run, HostCheckpointCause.None);
            return cause == HostCheckpointCause.None
                ? null
                : Fail(run, run.Stage, cause, "the world changed under the fork");
        }

        private HostCheckpointCause Classify(Run run, HostCheckpointCause fallback)
        {
            HostCheckpointCause authority = CheckAuthority(run);
            if (authority != HostCheckpointCause.None) return authority;
            CampaignRevisionReference head = ReadLiveHead();
            if (head == null || !head.Equals(run.Head)) return HostCheckpointCause.HeadChanged;
            return fallback;
        }

        // A cut refuses with a code; the census, the session and the live head say why.
        private HostCheckpointCause CauseOfCut(Run run, StoppedSaveCutFailure failure)
        {
            switch (failure)
            {
                case StoppedSaveCutFailure.HeadMismatch:
                    return Classify(run, HostCheckpointCause.HeadChanged);
                case StoppedSaveCutFailure.SessionChanged:
                case StoppedSaveCutFailure.CutAborted:
                case StoppedSaveCutFailure.CutClosed:
                    return Classify(run, HostCheckpointCause.AuthorityLost);
                default:
                    return Classify(run, HostCheckpointCause.Refused);
            }
        }

        // The passive fence: it reads only the census, so it is safe inside the cut's
        // callbacks and under the publication lease.
        private bool IsPassivelyCurrent(Run run) => CheckAuthority(run) == HostCheckpointCause.None;

        private HostCheckpointCause CheckAuthority(Run run)
        {
            if (!TryReadCensus(out HostCheckpointCensus now))
                return HostCheckpointCause.AuthorityLost;
            HostCheckpointCensus cut = run.Census;
            if (now.AcceptedSessionId != cut.AcceptedSessionId ||
                now.HostSteamId != cut.HostSteamId || !now.LocalIsHost ||
                now.LocalActorSteamId != cut.HostSteamId)
                return HostCheckpointCause.AuthorityLost;
            if (!now.SameRoster(cut)) return HostCheckpointCause.CensusChanged;
            return HostCheckpointCause.None;
        }

        private bool TryReadCensus(out HostCheckpointCensus census)
        {
            census = null;
            try
            {
                return seams.Census.TryRead(out census) && census != null;
            }
            catch (Exception)
            {
                census = null;
                return false;
            }
        }

        private CampaignRevisionReference ReadLiveHead()
        {
            try
            {
                return seams.LiveHead.TryRead(out CampaignRevisionReference head) ? head : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private ulong ReadHostSteamId()
            => TryReadCensus(out HostCheckpointCensus census) ? census.HostSteamId : 0UL;

        private static string ReservationText(CheckpointPublicationFailure failure)
        {
            switch (failure)
            {
                case CheckpointPublicationFailure.LegacyIdentityImportRequired:
                    return "this campaign was saved by an older version and needs a one-time " +
                        "import before it can start a new campaign";
                case CheckpointPublicationFailure.CampaignIdentityConflict:
                    return "the new campaign's identity conflicts with a known campaign";
                default:
                    return "the new campaign's identity could not be reserved (" + failure + ")";
            }
        }

        private bool JournalPresent(Guid campaignId)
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

        // ------------------------------------------------------------------------
        // State and results

        private void Enter(Run run, CampaignForkStage stage)
        {
            run.Stage = stage;
            Action<CampaignForkStage> observer = StageObserver;
            if (observer == null) return;
            try { observer(stage); }
            catch (Exception) { }
        }

        private CampaignForkResult Fail(Run run, CampaignForkStage stage,
            HostCheckpointCause cause, string detail)
        {
            // The new identity is reported only once it is reserved: before that nothing of the
            // new campaign exists, not even its id.
            bool committed = run.PublishedHead != null;
            return CampaignForkResult.Failed(stage, cause, detail,
                run.Reserved ? run.ForkId : Guid.Empty, run.OperationId,
                run.Head, run.PublishedHead,
                committed, run.Uncertain);
        }

        // Releases everything the attempt owns, then settles the machine. It never throws:
        // whatever happened, the cut, the writer gate and the claim are freed.
        private void Finish(Run run, CampaignForkResult result)
        {
            run.ReleaseResources();
            lock (sync)
            {
                if (result != null && result.IsCreated) owed = null;
                else if (result != null && result.Kind == CampaignForkKind.Failed &&
                    result.Committed && result.Stage == CampaignForkStage.Install)
                    owed = result;
                if (run.Uncertain) recoveryRequired = true;
                inFlight = false;
            }
        }

        private static List<CompleteCheckpointCharacterRecord> AllRecordsAscending(Run run)
        {
            var all = new List<CompleteCheckpointCharacterRecord>(run.Carried.Count +
                run.Active.Count);
            all.AddRange(run.Active);
            all.AddRange(run.Carried);
            all.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
            return all;
        }

        private sealed class Run
        {
            internal readonly List<CompleteCheckpointCharacterRecord> Carried =
                new List<CompleteCheckpointCharacterRecord>();
            internal readonly List<CompleteCheckpointCharacterRecord> Active =
                new List<CompleteCheckpointCharacterRecord>();
            internal byte[][] ActiveParentRecords;
            internal HostCheckpointCensus Census;
            internal CampaignRevisionReference Head;
            internal CheckpointManifest ParentManifest;
            internal CampaignLineage Lineage;
            internal StoppedSaveCut Cut;
            internal StoppedSaveCut.WriterScope Scope;
            internal StoppedSaveCutSealed Sealed;
            internal HostCheckpointContext Context;
            internal HostCheckpointNativeCapture NativeCapture;
            internal CampaignGrantTip GrantTip;
            internal CheckpointCharacterPositions Positions;
            internal List<CompleteCheckpointCharacterRecord> AllRecords;
            internal CompleteCheckpointCandidate Candidate;
            internal CampaignRevisionReference PublishedHead;
            internal Guid ForkId;
            internal Guid OperationId;
            internal CampaignForkStage Stage;
            internal bool Reserved;
            internal bool Uncertain;

            internal void ReleaseScope()
            {
                StoppedSaveCut.WriterScope scope = Scope;
                Scope = null;
                if (scope == null) return;
                try { scope.Dispose(); }
                catch (Exception) { }
            }

            internal void AbortCut()
            {
                StoppedSaveCut cut = Cut;
                if (cut == null || cut.IsSealed || cut.IsAborted) return;
                try { cut.TryAbort(out _); }
                catch (Exception) { }
            }

            internal void ReleaseResources()
            {
                ReleaseScope();
                AbortCut();
                CompleteCheckpointCandidate candidate = Candidate;
                Candidate = null;
                if (candidate == null) return;
                try { candidate.Dispose(); }
                catch (Exception) { }
            }
        }
    }
}
