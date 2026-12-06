using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Where a receiver stands between asking for a baseline and applying live deltas.</summary>
    public enum DeltaSequencerState
    {
        /// <summary>
        /// No usable baseline. This is the starting value and the one a failed
        /// baseline returns to: nothing can be released from it.
        /// </summary>
        AwaitingBaseline = 0,

        /// <summary>A baseline is being applied. Deltas are held until it finishes.</summary>
        ApplyingBaseline = 1,

        /// <summary>The baseline is applied and held deltas are being handed out in order.</summary>
        Replaying = 2,

        /// <summary>Nothing is held: an in-order delta can be applied as it arrives.</summary>
        Live = 3,

        /// <summary>
        /// The sequencer saw loss it cannot repair from what it holds. Nothing is
        /// released until another baseline completes; the caller has to obtain one.
        /// </summary>
        ResyncRequired = 4
    }

    /// <summary>What became of one delta handed to <see cref="EpochDeltaSequencer{TDelta}.Admit"/>.</summary>
    public enum DeltaAdmission
    {
        /// <summary>
        /// The call itself was unusable (an invalid epoch, a negative cost, or in
        /// contiguous mode a link that is not below its own revision). Nothing
        /// changed. This is the refused value.
        /// </summary>
        Refused = 0,

        /// <summary>The delta belongs to another epoch. It is inert.</summary>
        WrongEpoch = 1,

        /// <summary>The applied baseline already contains this revision. Discard it.</summary>
        CoveredByBaseline = 2,

        /// <summary>This revision is already applied or already held. Discard it.</summary>
        Duplicate = 3,

        /// <summary>The sequencer keeps the delta and will hand it out in order later.</summary>
        Buffered = 4,

        /// <summary>
        /// Apply the delta now and then report it with
        /// <see cref="EpochDeltaSequencer{TDelta}.MarkApplied"/>. The sequencer did
        /// not keep it and did not count it as applied.
        /// </summary>
        ApplyNow = 5,

        /// <summary>
        /// The delta does not follow the last applied revision, so one before it
        /// is missing. It is held, and the state is now
        /// <see cref="DeltaSequencerState.ResyncRequired"/>.
        /// </summary>
        GapResync = 6,

        /// <summary>
        /// Holding the delta would exceed a buffer bound. It and everything held
        /// were dropped; only a baseline that reaches the dropped revisions makes
        /// the receiver whole again.
        /// </summary>
        OverflowResync = 7
    }

    /// <summary>Why the state is <see cref="DeltaSequencerState.ResyncRequired"/>.</summary>
    public enum DeltaResyncReason
    {
        /// <summary>No resync is required.</summary>
        None = 0,

        /// <summary>Contiguous mode found a delta whose predecessor never arrived.</summary>
        Gap = 1,

        /// <summary>Held deltas were dropped because a buffer bound was reached.</summary>
        Overflow = 2
    }

    /// <summary>
    /// The ceilings every sequencer's buffer bounds must stay under, and the
    /// wording for its verdicts.
    ///
    /// The bounds themselves belong to the lane that owns a sequencer, because
    /// only the lane knows how large its deltas are. The ceilings exist so a
    /// mistyped bound cannot quietly turn a bounded buffer into an unbounded
    /// one: they are far above the largest per-peer queue the mod keeps today
    /// (64 frames and 512 KiB).
    /// </summary>
    public static class EpochDeltaSequencerPolicy
    {
        /// <summary>The most deltas any sequencer may be configured to hold.</summary>
        public const int MaxBufferedDeltasCeiling = 4096;

        /// <summary>The most payload bytes any sequencer may be configured to hold.</summary>
        public const long MaxBufferedBytesCeiling = 64L * 1024L * 1024L;

        /// <summary>Whether a pair of buffer bounds is positive and under the ceilings.</summary>
        public static bool AreValidBounds(int maxBufferedDeltas, long maxBufferedBytes)
        {
            return maxBufferedDeltas >= 1 && maxBufferedDeltas <= MaxBufferedDeltasCeiling &&
                maxBufferedBytes >= 1L && maxBufferedBytes <= MaxBufferedBytesCeiling;
        }

        /// <summary>
        /// Whether the caller must apply the delta itself. True for
        /// <see cref="DeltaAdmission.ApplyNow"/> only; every other value means the
        /// delta is either held by the sequencer or to be discarded.
        /// </summary>
        public static bool ReleasesDelta(DeltaAdmission admission)
        {
            return admission == DeltaAdmission.ApplyNow;
        }

        /// <summary>Whether the sequencer kept the delta for later.</summary>
        public static bool HoldsDelta(DeltaAdmission admission)
        {
            return admission == DeltaAdmission.Buffered || admission == DeltaAdmission.GapResync;
        }

        /// <summary>One diagnostic phrase for an admission result.</summary>
        public static string DescribeAdmission(DeltaAdmission admission)
        {
            switch (admission)
            {
                case DeltaAdmission.WrongEpoch:
                    return "ignored: it belongs to another epoch";
                case DeltaAdmission.CoveredByBaseline:
                    return "discarded: the applied baseline already contains it";
                case DeltaAdmission.Duplicate:
                    return "discarded: already applied or already held";
                case DeltaAdmission.Buffered:
                    return "held for ordered replay";
                case DeltaAdmission.ApplyNow:
                    return "released to apply now";
                case DeltaAdmission.GapResync:
                    return "held: an earlier delta is missing, a new baseline is required";
                case DeltaAdmission.OverflowResync:
                    return "dropped with every held delta: a buffer bound was reached, a new baseline is required";
                default:
                    return "refused: the call was not usable";
            }
        }

        /// <summary>One diagnostic phrase for a resync reason.</summary>
        public static string DescribeResync(DeltaResyncReason reason)
        {
            switch (reason)
            {
                case DeltaResyncReason.Gap:
                    return "a delta arrived whose predecessor never did";
                case DeltaResyncReason.Overflow:
                    return "held deltas were dropped at a buffer bound";
                default:
                    return "no resync is required";
            }
        }
    }

    /// <summary>
    /// Orders one origin's baseline and deltas for one receiver: deltas that
    /// arrive before or while the baseline is applied are held, the ones the
    /// baseline already contains are discarded, the rest are handed out in
    /// strictly ascending order, and only then are new deltas applied as they
    /// arrive.
    ///
    /// The failure this exists to rule out is "received, then discarded". A
    /// receiver that is busy applying a baseline and drops what arrives
    /// meanwhile ends up behind without knowing it, and a sender that only ever
    /// resends on change never repairs it. So the sequencer never counts a delta
    /// as applied because it arrived. <see cref="Admit"/> moves no cursor; the
    /// applied revision advances only when a held delta is handed out by
    /// <see cref="TryDequeueReplay"/> or when the caller reports an applied
    /// delta with <see cref="MarkApplied"/>. When it cannot keep a delta it says
    /// so, drops everything it held rather than a part, and refuses to release
    /// anything until a baseline that reaches the dropped revisions has
    /// completed.
    ///
    /// Two modes, fixed at construction:
    ///
    /// <list type="bullet">
    /// <item>Monotonic (<c>contiguous: false</c>) knows only that a revision is
    /// above the last applied one. It cannot see a missing delta, and a delta
    /// that arrives after a higher one was applied is discarded as a duplicate.
    /// This is what a stream without a previous-revision link can offer, and it
    /// is the position of every lane whose targeted captures draw from the same
    /// counter as its broadcasts: a receiver sees numbers skipped that were
    /// never meant for it.</item>
    /// <item>Contiguous (<c>contiguous: true</c>) requires each delta to name
    /// the revision sent to this receiver just before it. A delta is released
    /// only when that link meets what is applied: exactly the last applied
    /// delta, or anything at or below the baseline when the baseline was the
    /// last thing applied (a capture can take a number of its own, or sit
    /// between two deltas, so its revision need not be a link). A link is
    /// judged only when its delta is about to be released, because until the
    /// baseline revision is known a missing delta may still turn out to be
    /// covered.</item>
    /// </list>
    ///
    /// The buffer is bounded by a count and by caller-supplied payload bytes,
    /// both fixed at construction; nothing a sender does can grow it. The
    /// sequencer records what the caller has already authorised: validating the
    /// sender, the session and the target, and deciding which epoch is current,
    /// stays with the caller. It is main-thread state that reads no clock,
    /// writes no log and calls nothing back.
    /// </summary>
    public sealed class EpochDeltaSequencer<TDelta>
    {
        private struct HeldDelta
        {
            public ulong Revision;
            public ulong PreviousRevision;
            public int CostBytes;
            public TDelta Delta;
        }

        private readonly int maxBufferedDeltas;
        private readonly long maxBufferedBytes;
        private readonly bool contiguous;

        // Ascending by revision from index firstHeld, no revision twice. Entries
        // before firstHeld were handed out and are cleared slots; they are
        // removed before the next insertion, so the list never outgrows the
        // count bound.
        private readonly List<HeldDelta> held = new List<HeldDelta>();
        private int firstHeld;
        private long heldBytes;

        private DeltaSequencerState state;

        // Kept while a baseline is being applied, so that an aborted apply
        // returns to the unresolved need instead of forgetting it.
        private DeltaResyncReason resyncReason;

        private bool hasEpoch;
        private ReplicationEpoch currentEpoch;

        private bool hasApplied;
        private ulong appliedRevision;

        // True while the last thing applied was a baseline rather than a delta.
        private bool appliedIsBaseline;

        private bool hasBaseline;
        private ulong baselineRevision;

        // Meaningful only while a baseline is being applied.
        private ulong pendingBaselineRevision;

        // The delta last released with ApplyNow and not yet reported applied.
        private bool hasPendingApply;
        private ulong pendingApplyRevision;

        // The highest revision ever dropped at a buffer bound and not yet
        // covered by a completed baseline.
        private bool hasCoverageFloor;
        private ulong coverageFloor;

        /// <summary>
        /// Create a sequencer that holds at most <paramref name="maxBufferedDeltas"/>
        /// deltas and <paramref name="maxBufferedBytes"/> of caller-counted
        /// payload. Bounds outside <see cref="EpochDeltaSequencerPolicy"/>'s
        /// ceilings are a programming error, not something to clamp quietly.
        /// </summary>
        public EpochDeltaSequencer(int maxBufferedDeltas, long maxBufferedBytes, bool contiguous)
        {
            if (!EpochDeltaSequencerPolicy.AreValidBounds(maxBufferedDeltas, maxBufferedBytes))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxBufferedDeltas),
                    "Delta buffer bounds must be positive and within the reviewed ceilings.");
            }

            this.maxBufferedDeltas = maxBufferedDeltas;
            this.maxBufferedBytes = maxBufferedBytes;
            this.contiguous = contiguous;
        }

        public int MaxBufferedDeltas => maxBufferedDeltas;

        public long MaxBufferedBytes => maxBufferedBytes;

        /// <summary>Whether deltas must carry a previous-revision link.</summary>
        public bool IsContiguous => contiguous;

        public DeltaSequencerState State => state;

        /// <summary>True exactly while the state is <see cref="DeltaSequencerState.ResyncRequired"/>.</summary>
        public bool NeedsResync => state == DeltaSequencerState.ResyncRequired;

        /// <summary>Why a resync is required; <see cref="DeltaResyncReason.None"/> whenever none is.</summary>
        public DeltaResyncReason ResyncReason => NeedsResync ? resyncReason : DeltaResyncReason.None;

        /// <summary>False until a baseline or a delta has established the epoch.</summary>
        public bool HasEpoch => hasEpoch;

        /// <summary>The epoch everything held and applied belongs to; the default value when there is none.</summary>
        public ReplicationEpoch Epoch => currentEpoch;

        /// <summary>False until a baseline has completed in this epoch. Revision zero is a real revision.</summary>
        public bool HasAppliedRevision => hasApplied;

        /// <summary>
        /// The revision the receiver's state reflects: the last completed
        /// baseline or the last delta handed out or reported applied after it.
        /// </summary>
        public ulong AppliedRevision => appliedRevision;

        /// <summary>False until a baseline has completed in this epoch.</summary>
        public bool HasBaselineRevision => hasBaseline;

        /// <summary>The revision of the last completed baseline.</summary>
        public ulong BaselineRevision => baselineRevision;

        /// <summary>True while dropped deltas are not yet covered by a completed baseline.</summary>
        public bool HasCoverageFloor => hasCoverageFloor;

        /// <summary>
        /// The highest revision dropped at a buffer bound. A baseline below it
        /// was captured before something that is now lost, so it is refused.
        /// </summary>
        public ulong CoverageFloorRevision => coverageFloor;

        /// <summary>Deltas currently held.</summary>
        public int BufferedCount => held.Count - firstHeld;

        /// <summary>Caller-counted payload bytes currently held.</summary>
        public long BufferedBytes => heldBytes;

        /// <summary>
        /// Record that a baseline at <paramref name="baselineRevision"/> has
        /// started to apply. True when that baseline is the one in progress
        /// afterwards.
        ///
        /// A different epoch starts over: everything held, applied and latched
        /// belongs to the scope the caller has just declared finished. The
        /// sequencer cannot order epochs, so presenting one is the caller's
        /// statement that it is current.
        ///
        /// Within one epoch a baseline is refused, and nothing changes, when it
        /// could not leave the receiver whole: at or below the applied revision
        /// (it would roll the receiver back, or only repeat what it already
        /// reflects), or below a dropped revision (it was captured before
        /// something that is lost). Both are what a receiver answers "stale" to,
        /// and a fresh capture cures both. While one baseline is being applied
        /// only that same baseline is accepted again; a different one has to wait
        /// for <see cref="CompleteBaseline"/> or <see cref="AbortBaseline"/>, so a
        /// completion can never be credited to the wrong capture.
        /// </summary>
        public bool BeginBaseline(ReplicationEpoch epoch, ulong baselineRevision)
        {
            if (!epoch.IsValid)
                return false;

            if (hasEpoch && !currentEpoch.Equals(epoch))
                Reset();

            if (state == DeltaSequencerState.ApplyingBaseline)
                return baselineRevision == pendingBaselineRevision;

            if ((hasApplied && baselineRevision <= appliedRevision) ||
                (hasCoverageFloor && baselineRevision < coverageFloor))
            {
                return false;
            }

            currentEpoch = epoch;
            hasEpoch = true;
            pendingBaselineRevision = baselineRevision;
            hasPendingApply = false;
            state = DeltaSequencerState.ApplyingBaseline;
            return true;
        }

        /// <summary>
        /// Offer one delta. The result says what the caller must do with it;
        /// the applied revision never moves here.
        ///
        /// <paramref name="previousRevision"/> is the revision sent to this
        /// receiver just before this delta. Contiguous mode requires it to be
        /// below <paramref name="revision"/>; monotonic mode ignores it.
        /// <paramref name="costBytes"/> is the caller's count of what holding the
        /// delta costs, normally its frame length.
        ///
        /// The first delta offered while no epoch is established establishes
        /// its own, so deltas that outrun their baseline are kept. The caller
        /// must therefore only offer frames it has already scoped to its current
        /// session, world and request, and must <see cref="Reset"/> when that
        /// scope changes: a delta of any other epoch is inert, and deltas of a
        /// new epoch are not kept until the sequencer has left the old one.
        ///
        /// While <see cref="DeltaSequencerState.Live"/>, release one delta at a
        /// time: apply it and report it before offering the next. Contiguous
        /// mode enforces this (an unreported delta makes the next one a gap);
        /// monotonic mode cannot.
        /// </summary>
        public DeltaAdmission Admit(
            ReplicationEpoch epoch,
            ulong revision,
            ulong previousRevision,
            int costBytes,
            TDelta delta)
        {
            if (!epoch.IsValid || costBytes < 0 || (contiguous && previousRevision >= revision))
                return DeltaAdmission.Refused;

            if (hasEpoch)
            {
                if (!currentEpoch.Equals(epoch))
                    return DeltaAdmission.WrongEpoch;
            }
            else
            {
                currentEpoch = epoch;
                hasEpoch = true;
            }

            if (hasBaseline && revision <= baselineRevision)
                return DeltaAdmission.CoveredByBaseline;
            if (hasApplied && revision <= appliedRevision)
                return DeltaAdmission.Duplicate;

            int index = LowerBound(revision);
            if (index < held.Count && held[index].Revision == revision)
                return DeltaAdmission.Duplicate;

            if (state == DeltaSequencerState.Live)
            {
                if (!contiguous || LinkMeetsApplied(previousRevision))
                {
                    hasPendingApply = true;
                    pendingApplyRevision = revision;
                    return DeltaAdmission.ApplyNow;
                }

                // The delta is real and newer than anything applied, so it is
                // kept for the baseline that will have to follow.
                hasPendingApply = false;
                resyncReason = DeltaResyncReason.Gap;
                state = DeltaSequencerState.ResyncRequired;
                return TryHold(revision, previousRevision, costBytes, delta)
                    ? DeltaAdmission.GapResync
                    : DropEverything(revision);
            }

            return TryHold(revision, previousRevision, costBytes, delta)
                ? DeltaAdmission.Buffered
                : DropEverything(revision);
        }

        /// <summary>
        /// Record that the baseline begun with exactly this epoch and revision
        /// finished applying. True when it was recorded; any other epoch,
        /// revision or state changes nothing.
        ///
        /// The receiver's state now reflects the baseline, so the applied
        /// revision becomes its revision and every held delta at or below it is
        /// discarded. Held deltas above it are handed out next, and the state is
        /// <see cref="DeltaSequencerState.Replaying"/>. The one exception is a
        /// baseline that deltas dropped during its own apply have outrun: it is
        /// still recorded, because it was applied, but the state is
        /// <see cref="DeltaSequencerState.ResyncRequired"/> and nothing is
        /// released.
        /// </summary>
        public bool CompleteBaseline(ReplicationEpoch epoch, ulong baselineRevision)
        {
            if (state != DeltaSequencerState.ApplyingBaseline || !hasEpoch ||
                !currentEpoch.Equals(epoch) || baselineRevision != pendingBaselineRevision)
            {
                return false;
            }

            hasApplied = true;
            appliedRevision = baselineRevision;
            appliedIsBaseline = true;
            hasBaseline = true;
            this.baselineRevision = baselineRevision;
            while (BufferedCount > 0 && held[firstHeld].Revision <= baselineRevision)
                RemoveFirstHeld();

            if (hasCoverageFloor && baselineRevision < coverageFloor)
            {
                resyncReason = DeltaResyncReason.Overflow;
                state = DeltaSequencerState.ResyncRequired;
                return true;
            }

            hasCoverageFloor = false;
            coverageFloor = 0UL;
            resyncReason = DeltaResyncReason.None;
            state = DeltaSequencerState.Replaying;
            return true;
        }

        /// <summary>
        /// Hand out the lowest held delta. Each call returns a higher revision
        /// than the one before, and handing a delta out is what advances the
        /// applied revision: a delta taken here is the caller's to apply. If it
        /// cannot, the receiver no longer matches the cursor and the caller has
        /// to <see cref="Reset"/> and obtain a baseline under a new epoch.
        ///
        /// False with nothing held ends the replay: the state becomes
        /// <see cref="DeltaSequencerState.Live"/>. A delta that arrives between
        /// two calls is held and handed out in its place in the order. In
        /// contiguous mode a held delta whose link does not meet the applied
        /// revision stops the replay instead: it and everything after it stay
        /// held, and the state becomes
        /// <see cref="DeltaSequencerState.ResyncRequired"/>.
        /// </summary>
        public bool TryDequeueReplay(out ulong revision, out TDelta delta)
        {
            revision = 0UL;
            delta = default(TDelta);
            if (state != DeltaSequencerState.Replaying)
                return false;

            if (BufferedCount == 0)
            {
                state = DeltaSequencerState.Live;
                return false;
            }

            HeldDelta next = held[firstHeld];
            if (contiguous && !LinkMeetsApplied(next.PreviousRevision))
            {
                resyncReason = DeltaResyncReason.Gap;
                state = DeltaSequencerState.ResyncRequired;
                return false;
            }

            RemoveFirstHeld();
            appliedRevision = next.Revision;
            appliedIsBaseline = false;
            revision = next.Revision;
            delta = next.Delta;
            return true;
        }

        /// <summary>
        /// Report that the delta last released with
        /// <see cref="DeltaAdmission.ApplyNow"/> was applied. True when the
        /// applied revision advanced to it.
        ///
        /// Only that one delta can be reported, and only once. A revision that
        /// was never released, was superseded by a later release, or was
        /// released before the state left <see cref="DeltaSequencerState.Live"/>
        /// is refused, so a caller cannot move the cursor past work it did not
        /// do.
        /// </summary>
        public bool MarkApplied(ulong revision)
        {
            if (state != DeltaSequencerState.Live || !hasPendingApply ||
                pendingApplyRevision != revision)
            {
                return false;
            }

            hasPendingApply = false;
            appliedRevision = revision;
            appliedIsBaseline = false;
            return true;
        }

        /// <summary>
        /// Record that the baseline being applied did not finish. True when
        /// there was one.
        ///
        /// Whatever the failed apply wrote is not trusted, so nothing is
        /// released until another baseline completes. Held deltas are kept for
        /// it and the applied revision does not move. The state returns to
        /// <see cref="DeltaSequencerState.ResyncRequired"/> when a gap or a drop
        /// was still unresolved, and to
        /// <see cref="DeltaSequencerState.AwaitingBaseline"/> otherwise.
        /// </summary>
        public bool AbortBaseline()
        {
            if (state != DeltaSequencerState.ApplyingBaseline)
                return false;

            state = resyncReason != DeltaResyncReason.None
                ? DeltaSequencerState.ResyncRequired
                : DeltaSequencerState.AwaitingBaseline;
            return true;
        }

        /// <summary>
        /// Forget everything, including the epoch. Use it when the caller's own
        /// scope changes (a new session, world or baseline request), so the
        /// first delta of the new scope is kept instead of being measured
        /// against the old one.
        /// </summary>
        public void Reset()
        {
            ClearHeld();
            state = DeltaSequencerState.AwaitingBaseline;
            resyncReason = DeltaResyncReason.None;
            hasEpoch = false;
            currentEpoch = default(ReplicationEpoch);
            hasApplied = false;
            appliedRevision = 0UL;
            appliedIsBaseline = false;
            hasBaseline = false;
            baselineRevision = 0UL;
            pendingBaselineRevision = 0UL;
            hasPendingApply = false;
            pendingApplyRevision = 0UL;
            hasCoverageFloor = false;
            coverageFloor = 0UL;
        }

        // After a baseline any link at or below it is sound: everything up to
        // the link is inside the baseline and the link says nothing lies between
        // it and this delta. After a delta only that delta itself will do.
        private bool LinkMeetsApplied(ulong previousRevision)
        {
            if (!hasApplied)
                return false;

            return appliedIsBaseline
                ? previousRevision <= appliedRevision
                : previousRevision == appliedRevision;
        }

        // Index of the first held delta at or above the revision.
        private int LowerBound(ulong revision)
        {
            int low = firstHeld;
            int high = held.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (held[middle].Revision < revision)
                    low = middle + 1;
                else
                    high = middle;
            }

            return low;
        }

        private bool TryHold(ulong revision, ulong previousRevision, int costBytes, TDelta delta)
        {
            // Written as a subtraction so a hostile cost cannot overflow the sum.
            if (BufferedCount >= maxBufferedDeltas || costBytes > maxBufferedBytes - heldBytes)
                return false;

            if (firstHeld > 0)
            {
                held.RemoveRange(0, firstHeld);
                firstHeld = 0;
            }

            held.Insert(LowerBound(revision), new HeldDelta
            {
                Revision = revision,
                PreviousRevision = previousRevision,
                CostBytes = costBytes,
                Delta = delta
            });
            heldBytes += costBytes;
            return true;
        }

        private void RemoveFirstHeld()
        {
            heldBytes -= held[firstHeld].CostBytes;
            // Clear the slot so a handed-out payload is not kept alive here.
            held[firstHeld] = default(HeldDelta);
            firstHeld++;
            if (firstHeld == held.Count)
            {
                held.Clear();
                firstHeld = 0;
            }
        }

        private void ClearHeld()
        {
            held.Clear();
            firstHeld = 0;
            heldBytes = 0L;
        }

        // A bound was reached. Keeping some of the held deltas and not others
        // would let a later replay apply a set with a hole in it, so all of them
        // go, and the highest revision lost becomes the floor the next baseline
        // has to reach. While a baseline is being applied the state is left
        // alone: only its completion can tell whether it covers the drop.
        private DeltaAdmission DropEverything(ulong incomingRevision)
        {
            ulong highest = incomingRevision;
            if (BufferedCount > 0 && held[held.Count - 1].Revision > highest)
                highest = held[held.Count - 1].Revision;
            if (!hasCoverageFloor || highest > coverageFloor)
                coverageFloor = highest;
            hasCoverageFloor = true;

            ClearHeld();
            hasPendingApply = false;
            resyncReason = DeltaResyncReason.Overflow;
            if (state != DeltaSequencerState.ApplyingBaseline)
                state = DeltaSequencerState.ResyncRequired;
            return DeltaAdmission.OverflowResync;
        }
    }
}
