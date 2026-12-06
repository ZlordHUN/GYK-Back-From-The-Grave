using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// What a delivery needs from the running game, supplied by the caller. Each
    /// callback is the caller's authority decision or native effect; nothing here
    /// authenticates anyone.
    /// </summary>
    internal sealed class PersonalGrantDeliveryEnvironment
    {
        internal PersonalGrantDeliveryEnvironment(Func<bool> isCurrent,
            Func<GrantEventRecord, bool> isDue,
            Func<GrantEventRecord, string, int, bool> applyNativeReward)
        {
            IsCurrent = isCurrent;
            IsDue = isDue;
            ApplyNativeReward = applyNativeReward;
        }

        /// <summary>
        /// The settlement fence: authenticated actor, accepted session, exact campaign
        /// head, native target and ownership, and no stopped-save cut or checkpoint
        /// in flight. Callback-free; checked around every native application.
        /// </summary>
        internal Func<bool> IsCurrent { get; }

        /// <summary>
        /// True when the caller's world makes the event deliverable now (the quest it
        /// records has succeeded in the loaded save, the item fits). An event that is
        /// not due stays owed. Pure; it may be asked more than once per event.
        /// </summary>
        internal Func<GrantEventRecord, bool> IsDue { get; }

        /// <summary>
        /// Applies the event's recorded reward to the authenticated character's native
        /// personal state. True only when that mutation is complete; a false result or
        /// a throw is an unresolved outcome.
        /// </summary>
        internal Func<GrantEventRecord, string, int, bool> ApplyNativeReward { get; }

        internal bool IsComplete => IsCurrent != null && IsDue != null &&
            ApplyNativeReward != null;
    }

    /// <summary>Reads the exact record the committed head holds for one character.</summary>
    internal delegate bool PersonalGrantCapsuleReader(CampaignRevisionReference head,
        ulong actorSteamId, out byte[] capsule);

    internal enum PersonalGrantTrackerStatus : byte
    {
        /// <summary>A transaction is open on the live head with the live tip's ledger.</summary>
        Ready = 1,

        /// <summary>The live head could not be read.</summary>
        NoHead = 2,

        /// <summary>The append tip of the live head could not be read.</summary>
        TipUnavailable = 3,

        /// <summary>The head holds no record the tracker can read for the character.</summary>
        RecordUnavailable = 4,

        /// <summary>The record is not one a transaction can carry (version one, projections, foreign receipts).</summary>
        RecordRefused = 5,

        /// <summary>A delivery or capture is in progress on this tracker.</summary>
        Busy = 6
    }

    internal sealed class PersonalGrantDeliveryReport
    {
        internal PersonalGrantDeliveryReport(PersonalGrantTrackerStatus status,
            DurableGrantBacklogOutcome outcome, bool unresolvedDelivery)
        {
            Status = status;
            Outcome = outcome;
            UnresolvedDelivery = unresolvedDelivery;
        }

        internal PersonalGrantTrackerStatus Status { get; }

        /// <summary>The backlog walk; null when the tracker was not ready.</summary>
        internal DurableGrantBacklogOutcome Outcome { get; }

        /// <summary>True when an earlier delivery of this transaction is unresolved.</summary>
        internal bool UnresolvedDelivery { get; }

        internal int Delivered => Outcome?.Delivered ?? 0;
        internal int AlreadyDelivered => Outcome?.AlreadyDelivered ?? 0;
        internal int Attempted => Outcome?.Attempted ?? 0;

        /// <summary>Events the character owes that this attempt did not (or could not) deliver.</summary>
        internal int Remaining => Outcome?.RemainingCount ?? 0;

        /// <summary>Events owed but not yet due in the caller's world.</summary>
        internal int Deferred => Outcome == null ? 0
            : Outcome.Plan.PendingCount - Outcome.Plan.PlannedCount;
    }

    internal enum PersonalGrantCaptureStatus : byte
    {
        /// <summary>
        /// The tracker holds no transaction for this head and revision: the caller
        /// keeps the receipts the parent record already carries.
        /// </summary>
        NotTracked = 1,

        /// <summary>The body and the receipts were taken as one pair.</summary>
        Captured = 2,

        /// <summary>The pair could not be taken; the member's record must be refused.</summary>
        Refused = 3
    }

    /// <summary>
    /// Keeps one authenticated character's grant transaction on the campaign's live
    /// head: the single place that opens it from the record the head holds, follows
    /// the append tip as the host records new events, delivers what is due through
    /// <see cref="DurableGrantRevisionTransaction"/>, and hands the checkpoint the
    /// pair to store.
    /// <para>
    /// The transaction belongs to one head. When the head moves (the host's own
    /// checkpoint committed, or another publisher advanced it) the tracker drops
    /// the transaction and opens the next one from the record the new head holds, so
    /// a delivery whose receipt was never stored is owed again and the character's
    /// own native receipt adopts it instead of granting twice. A ledger that grew
    /// under the same head extends the open transaction in place.
    /// </para>
    /// <para>
    /// Every call is bound to one authenticated character: only that character's
    /// record is read, only its receipts are advanced, and no other character is
    /// consulted. The caller supplies the live head, the record reader and the
    /// environment (fence, due rule and native application); main thread only.
    /// </para>
    /// </summary>
    internal sealed class PersonalGrantCharacterTracker
    {
        private readonly object sync = new object();
        private readonly ulong actorSteamId;
        private readonly string storeRoot;
        private readonly ulong sessionEpoch;
        private readonly Func<CampaignRevisionReference> readLiveHead;
        private readonly PersonalGrantCapsuleReader readCapsule;
        private readonly PersonalGrantDeliveryEnvironment environment;
        private readonly ICheckpointPublicationFiles files;
        private DurableGrantRevisionTransaction transaction;
        private bool busy;

        private PersonalGrantCharacterTracker(ulong actorSteamId, string storeRoot,
            ulong sessionEpoch, Func<CampaignRevisionReference> readLiveHead,
            PersonalGrantCapsuleReader readCapsule,
            PersonalGrantDeliveryEnvironment environment, ICheckpointPublicationFiles files)
        {
            this.actorSteamId = actorSteamId;
            this.storeRoot = storeRoot;
            this.sessionEpoch = sessionEpoch;
            this.readLiveHead = readLiveHead;
            this.readCapsule = readCapsule;
            this.environment = environment;
            this.files = files;
        }

        internal ulong ActorSteamId => actorSteamId;

        /// <summary>
        /// The standard record reader over a campaign store root: it reopens the exact
        /// committed head through the full verifier (framing, manifest, every
        /// component digest) and reads the character's record from that verified
        /// container, so the bytes are the record the head's manifest names. It reads
        /// only the one character it is asked for.
        /// </summary>
        internal static PersonalGrantCapsuleReader StoreRecordReader(string storeRoot,
            ICheckpointPublicationFiles files)
            => (CampaignRevisionReference head, ulong actor, out byte[] capsule) =>
                ReadStoreRecord(storeRoot, files, head, actor, out capsule);

        private static bool ReadStoreRecord(string storeRoot, ICheckpointPublicationFiles files,
            CampaignRevisionReference head, ulong actor, out byte[] capsule)
        {
            capsule = null;
            if (string.IsNullOrEmpty(storeRoot) || files == null || head == null ||
                actor == 0UL) return false;
            if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, head, files,
                    out CheckpointCommittedSnapshot snapshot, out _) || snapshot == null)
                return false;
            using (snapshot)
            {
                if (!snapshot.Manifest.TryGetCharacter(actor,
                        out CheckpointCharacterReference descriptor) ||
                    descriptor.State.ByteLength == 0UL ||
                    descriptor.State.ByteLength > CheckpointManifest.MaxCharacterBytes)
                    return false;
                try
                {
                    using (Stream input = snapshot.OpenCharacterRead(actor))
                    {
                        var bytes = new byte[(int)descriptor.State.ByteLength];
                        int offset = 0;
                        while (offset < bytes.Length)
                        {
                            int read = input.Read(bytes, offset, bytes.Length - offset);
                            if (read <= 0) return false;
                            offset += read;
                        }
                        if (input.ReadByte() != -1) return false;
                        capsule = bytes;
                        return true;
                    }
                }
                catch (Exception)
                {
                    capsule = null;
                    return false;
                }
            }
        }

        /// <summary>How many transactions this tracker has opened (diagnostic).</summary>
        internal int OpenCount { get; private set; }

        /// <summary>The open transaction, or null before the first refresh or after a refusal.</summary>
        internal DurableGrantRevisionTransaction Transaction
        {
            get { lock (sync) return transaction; }
        }

        internal static bool TryCreate(ulong actorSteamId, string storeRoot,
            ulong sessionEpoch, Func<CampaignRevisionReference> readLiveHead,
            PersonalGrantCapsuleReader readCapsule,
            PersonalGrantDeliveryEnvironment environment,
            out PersonalGrantCharacterTracker tracker)
            => TryCreate(actorSteamId, storeRoot, sessionEpoch, readLiveHead, readCapsule,
                environment, CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out tracker);

        internal static bool TryCreate(ulong actorSteamId, string storeRoot,
            ulong sessionEpoch, Func<CampaignRevisionReference> readLiveHead,
            PersonalGrantCapsuleReader readCapsule,
            PersonalGrantDeliveryEnvironment environment, ICheckpointPublicationFiles files,
            out PersonalGrantCharacterTracker tracker)
        {
            tracker = null;
            if (actorSteamId == 0UL || sessionEpoch == 0UL ||
                string.IsNullOrEmpty(storeRoot) || readLiveHead == null ||
                readCapsule == null || environment == null || !environment.IsComplete ||
                files == null)
                return false;
            tracker = new PersonalGrantCharacterTracker(actorSteamId, storeRoot,
                sessionEpoch, readLiveHead, readCapsule, environment, files);
            return true;
        }

        /// <summary>
        /// Brings the transaction up to the live head and its append tip: opens it
        /// from the head's record when there is none or the head moved, and extends
        /// its ledger when new events were recorded under the same head. Reads the
        /// store; call it outside any lease.
        /// </summary>
        internal PersonalGrantTrackerStatus TryRefresh()
        {
            lock (sync)
            {
                if (busy) return PersonalGrantTrackerStatus.Busy;
                busy = true;
            }
            try { return Refresh(); }
            finally { lock (sync) busy = false; }
        }

        /// <summary>
        /// Refreshes, then delivers at most <paramref name="maximumPerAttempt"/> due
        /// events through the backlog walk. The same call serves the present
        /// character (a just-recorded event), a reconnecting one and one returning
        /// after an absence: they differ only in how far the receipts trail the
        /// ledger. Returns true when the walk ran, even if it delivered nothing.
        /// </summary>
        internal bool TryDeliverDue(int maximumPerAttempt, out PersonalGrantDeliveryReport report)
        {
            report = null;
            lock (sync)
            {
                if (busy)
                {
                    report = new PersonalGrantDeliveryReport(PersonalGrantTrackerStatus.Busy,
                        null, false);
                    return false;
                }
                busy = true;
            }
            try
            {
                PersonalGrantTrackerStatus status = Refresh();
                if (status != PersonalGrantTrackerStatus.Ready)
                {
                    report = new PersonalGrantDeliveryReport(status, null, false);
                    return false;
                }
                DurableGrantRevisionTransaction tx = transaction;
                if (!tx.TryDeliverBacklog(maximumPerAttempt, environment.IsDue,
                        environment.IsCurrent, environment.ApplyNativeReward,
                        out DurableGrantBacklogOutcome outcome, out _))
                {
                    report = new PersonalGrantDeliveryReport(status, null,
                        tx.HasUnresolvedDelivery);
                    return false;
                }
                report = new PersonalGrantDeliveryReport(status, outcome,
                    tx.HasUnresolvedDelivery);
                return true;
            }
            finally { lock (sync) busy = false; }
        }

        /// <summary>
        /// The checkpoint's seam for the character's own record. When the tracker holds
        /// the transaction for <paramref name="head"/> whose target is
        /// <paramref name="expectedRevision"/>, takes the profile body and the
        /// receipts as one pair (the body is read inside the transaction's capture,
        /// after every native application whose receipt it carries) and builds the
        /// record's receipt and artifact sections from them. An unresolved delivery
        /// does not refuse the pair: its receipt is simply absent and
        /// <paramref name="unresolvedDeliveries"/> counts it. Otherwise the caller
        /// keeps the receipts the parent record carries.
        /// <para>
        /// <paramref name="readCapturedBodyDigest"/> is called after the body was
        /// captured and must return the digest of that very body as the serializer
        /// will bind it. The ledger the transaction holds must be contained in the
        /// tip the checkpoint publishes; the coordinator reads that tip after the
        /// member records, and the tip only grows.
        /// </para>
        /// </summary>
        internal PersonalGrantCaptureStatus TryCaptureRecordParts(
            CampaignRevisionReference head, ulong expectedRevision, byte[] parentCapsule,
            Func<bool> isCurrent, Func<byte[]> captureProfileBody,
            Func<byte[]> readCapturedBodyDigest,
            out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterArtifactProjectionSection artifacts,
            out byte[] profileBody, out int unresolvedDeliveries, out string refusal)
        {
            receipts = null;
            artifacts = null;
            profileBody = null;
            unresolvedDeliveries = 0;
            refusal = string.Empty;
            DurableGrantRevisionTransaction tx;
            lock (sync)
            {
                if (busy)
                {
                    refusal = "the member's grant delivery is in progress";
                    return PersonalGrantCaptureStatus.Refused;
                }
                tx = transaction;
                if (tx == null || head == null || !tx.Head.Equals(head) ||
                    tx.TargetCharacterRevision != expectedRevision)
                    return PersonalGrantCaptureStatus.NotTracked;
                busy = true;
            }
            try
            {
                if (isCurrent == null || captureProfileBody == null ||
                    readCapturedBodyDigest == null || parentCapsule == null)
                {
                    refusal = "the member's grant capture was not given its inputs";
                    return PersonalGrantCaptureStatus.Refused;
                }
                if (!tx.TryCapture(isCurrent, captureProfileBody,
                        out DurableGrantRevisionSnapshot snapshot,
                        out DurableGrantRevisionFailure captureFailure))
                {
                    refusal = "the member's grant pair could not be captured (" +
                        captureFailure + ")";
                    return PersonalGrantCaptureStatus.Refused;
                }
                byte[] digest;
                try { digest = readCapturedBodyDigest(); }
                catch (Exception) { digest = null; }
                if (!DurableGrantCharacterRecord.TryBuildSidecars(snapshot, parentCapsule,
                        digest, out receipts, out artifacts,
                        out DurableGrantRevisionFailure sidecarFailure))
                {
                    receipts = null;
                    artifacts = null;
                    refusal = "the member's grant receipts could not be framed (" +
                        sidecarFailure + ")";
                    return PersonalGrantCaptureStatus.Refused;
                }
                profileBody = snapshot.GetProfileBody();
                unresolvedDeliveries = snapshot.UnresolvedDeliveryCount;
                return PersonalGrantCaptureStatus.Captured;
            }
            finally { lock (sync) busy = false; }
        }

        private PersonalGrantTrackerStatus Refresh()
        {
            CampaignRevisionReference head;
            try { head = readLiveHead(); }
            catch (Exception) { head = null; }
            if (head == null) return PersonalGrantTrackerStatus.NoHead;

            CampaignGrantTip tip;
            try
            {
                if (!CampaignGrantAppendStore.TryReadTip(storeRoot, head, files, out tip,
                        out _) || tip == null)
                    return PersonalGrantTrackerStatus.TipUnavailable;
            }
            catch (Exception)
            {
                return PersonalGrantTrackerStatus.TipUnavailable;
            }

            DurableGrantRevisionTransaction open = transaction;
            if (open != null && open.Head.Equals(head))
            {
                if (tip.Ledger.Count == open.Ledger.Count) return PersonalGrantTrackerStatus.Ready;
                if (open.TryAdvanceLedger(tip.Ledger, out DurableGrantRevisionFailure advance))
                    return PersonalGrantTrackerStatus.Ready;
                if (advance == DurableGrantRevisionFailure.Busy)
                    return PersonalGrantTrackerStatus.Busy;
            }

            // A new head, or a ledger that is no extension of the open one: start again
            // from the record the head holds.
            transaction = null;
            byte[] capsule;
            try
            {
                if (!readCapsule(head, actorSteamId, out capsule) || capsule == null)
                    return PersonalGrantTrackerStatus.RecordUnavailable;
            }
            catch (Exception)
            {
                return PersonalGrantTrackerStatus.RecordUnavailable;
            }
            if (!DurableGrantCharacterRecord.TryOpen(actorSteamId, tip, capsule,
                    sessionEpoch, out DurableGrantRevisionTransaction opened, out _))
                return PersonalGrantTrackerStatus.RecordRefused;
            transaction = opened;
            OpenCount++;
            return PersonalGrantTrackerStatus.Ready;
        }
    }
}
