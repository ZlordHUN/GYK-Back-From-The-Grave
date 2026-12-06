namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What the host has to do about one offered baseline lane after judging how
    /// long its current offer has gone without an exact receipt.
    /// </summary>
    public enum BaselineStallAction
    {
        /// <summary>Nothing to do, or nothing that can be judged.</summary>
        None = 0,

        /// <summary>
        /// Retire the current offer and capture a fresh one. Re-sending the same
        /// bytes again cannot help a receiver that refused or deferred them.
        /// </summary>
        Reconcile = 1,

        /// <summary>
        /// Stop offering this lane for this request and report it. The bounds are
        /// spent; continuing would be an unbounded retry in disguise.
        /// </summary>
        Fail = 2
    }

    /// <summary>Where one required lane stands for one receiver request.</summary>
    public enum BaselineLaneState
    {
        /// <summary>No current offer: never offered, or the last one was retired.</summary>
        NotOffered = 0,

        /// <summary>An offer is outstanding and its stall window is running.</summary>
        Offered = 1,

        /// <summary>The receiver confirmed applying exactly the current offer.</summary>
        Applied = 2,

        /// <summary>Terminal for the request; only a new request starts over.</summary>
        Failed = 3,

        /// <summary>
        /// The receiver answered that this lane does not apply to it (an optional
        /// lane whose feature it has turned off or does not own). Settled for the
        /// request, like an applied lane, and never offered again. Only an optional
        /// lane can be here: a required lane has to be applied.
        /// </summary>
        NotApplicable = 4
    }

    /// <summary>The aggregate over every required lane of one receiver request.</summary>
    public enum BaselineConvergence
    {
        /// <summary>
        /// The peer is not tracked under that request. This is the refused value:
        /// a caller that cannot name the tracked request learns nothing.
        /// </summary>
        Unknown = 0,

        /// <summary>At least one required lane is not applied yet.</summary>
        Pending = 1,

        /// <summary>Every required lane is applied under that request.</summary>
        Converged = 2,

        /// <summary>At least one required lane failed; no later receipt undoes it.</summary>
        Failed = 3
    }

    /// <summary>Why a lane is <see cref="BaselineLaneState.Failed"/>.</summary>
    public enum BaselineFailureReason
    {
        /// <summary>The lane has not failed.</summary>
        None = 0,

        /// <summary>
        /// Every allowed fresh capture went unanswered for a whole stall window
        /// each: the receiver is reachable enough to stay in the session but is
        /// not applying this lane.
        /// </summary>
        ApplyStalled = 1,

        /// <summary>
        /// The receiver kept answering "stale" faster than the host could offer a
        /// newer capture, past the bound on that race.
        /// </summary>
        StaleLivelock = 2,

        /// <summary>
        /// The host tried to offer a revision that does not exceed one it already
        /// offered in this request. A receipt for that revision could belong to
        /// either offer, so the lane can no longer be vouched for.
        /// </summary>
        RevisionRegressed = 3,

        /// <summary>
        /// The receiver an offer was made to was replaced again and again before
        /// any offer was answered, past the bound on that. Each replacement
        /// retires the outstanding offer without a verdict, so without a bound
        /// the host would offer the lane again for as long as it lasted.
        /// </summary>
        ReceiverReplaced = 4,

        /// <summary>
        /// The receiver's own final report disagreed with the host's record of
        /// this lane again and again, past the bound on that. Each disagreement
        /// retires an applied lane for a fresh capture, so without a bound a
        /// receiver that keeps disagreeing would be offered the lane for ever.
        /// </summary>
        ReportDiverged = 5,
        /// <summary>
        /// A required lane that no offer reached within <see cref="UnofferedLaneAfterSeconds"/>
        /// of its request beginning. Nothing was sent, so nothing can stall; the bound still ends it.
        /// </summary>
        NeverOffered = 6
    }

    /// <summary>What a joining client holding for its starting data does next.</summary>
    public enum JoinerHoldVerdict
    {
        /// <summary>Keep holding: the data is incomplete and the bound is not spent.</summary>
        Wait = 0,

        /// <summary>Every required lane is applied: release the player.</summary>
        Release = 1,

        /// <summary>The bound is spent with the data incomplete: fail the load.</summary>
        TimedOut = 2
    }

    /// <summary>What the host concludes from a receiver's final report of what it applied.</summary>
    public enum BaselineReportVerdict
    {
        /// <summary>
        /// The peer is not tracked under that request. The refused value: a
        /// report that cannot name the tracked request is not looked at.
        /// </summary>
        Refused = 0,

        /// <summary>
        /// The request is not converged now (a lane was retired or failed since
        /// the host announced it), so the report describes nothing current.
        /// </summary>
        NotConverged = 1,

        /// <summary>
        /// The bytes are not a well-formed summary of this request: wrong length,
        /// unordered, repeated or unknown lanes, a digest that is not a digest,
        /// or another request's identity.
        /// </summary>
        Malformed = 2,

        /// <summary>The report is exactly the host's own canonical summary.</summary>
        Agreed = 3,

        /// <summary>
        /// Well formed, but at least one required lane is missing or differs from
        /// what the host applied. Only those lanes are named.
        /// </summary>
        Diverged = 4
    }

    /// <summary>
    /// The reviewed bounds for deciding that a reachable receiver has stopped
    /// applying a baseline lane, and the canonical layout of the applied-lane
    /// summary.
    ///
    /// A receiver that refuses, defers or only partly applies a lane sends no
    /// receipt. An offer retry that only ever re-sends the same bytes once a
    /// second therefore never ends for such a receiver and never says so, while
    /// the transport underneath stays perfectly healthy. These bounds are what
    /// ends it. The only evidence this policy counts is an exact applied or stale
    /// receipt for the current offer; transport keepalives, acknowledgements,
    /// queue admission and send results say that bytes moved, never that gameplay
    /// state was applied, and there is deliberately no input for them here.
    ///
    /// <list type="bullet">
    /// <item>Fifteen seconds without an exact receipt is a stall: fifteen
    /// one-second offer retries went unanswered.</item>
    /// <item>A stall is answered with a fresh capture at most three times. The
    /// fourth stall fails the lane, about a minute after the first offer.</item>
    /// <item>Sixteen stale answers are tolerated; a busy host can legitimately be
    /// overtaken by its own later traffic, but not without end.</item>
    /// <item>Two offers retired because the receiver they were made to was
    /// replaced are tolerated. A replacement is not the receiver's doing, so it
    /// spends neither bound above; but a lane whose receiver is replaced again
    /// and again before it answers is not making progress either, and the third
    /// such loss fails it.</item>
    /// <item>An exact applied receipt ends the lane's run. The three counts
    /// measure offers wasted with no success in between, so the receipt sets all
    /// three back to zero and a lane that recovered carries nothing into a later,
    /// separate problem. A failed lane is never forgiven, and the revision floor
    /// is kept.</item>
    /// <item>A gap of six seconds or more between two judgements means the host
    /// itself was not running its tick (a synchronous load, a suspend). It could
    /// not have observed a receipt, so the window restarts instead of blaming the
    /// receiver. This is the same local-stall rule the transport silence ladder
    /// uses.</item>
    /// <item>The joining client holds play until every required lane is applied
    /// and the host has confirmed that it sees the same set (the final
    /// convergence notice and the client's report of what it applied). The host's
    /// failure, with its message, normally ends that hold first; the client's own
    /// bound outlasts the host's whole ladder, replaced receivers included, by
    /// two stall windows and only covers a host that cannot judge or a lost
    /// notice.</item>
    /// <item>A request can also carry optional lanes. They are tracked, judged
    /// and reported like any other lane, with a window of their own, but they
    /// are never part of the aggregate, the summary or the hold: a failed
    /// optional lane is a report and nothing else.</item>
    /// <item>A receiver whose final report disagrees with the host's record of a
    /// lane gets that lane, and only that lane, retired and captured again. Three
    /// such disagreements are tolerated per lane and are never forgiven by a
    /// later receipt, so a receiver cannot keep the host capturing for ever.</item>
    /// </list>
    ///
    /// All arithmetic is on caller-supplied real-time seconds. Nothing here reads
    /// a clock, so a paused game cannot manufacture a stall.
    /// </summary>
    public static class BaselineConvergencePolicy
    {
        /// <summary>Seconds without an exact receipt after which an offer is stalled.</summary>
        public const float StallAfterSeconds = 15f;

        /// <summary>
        /// Fresh captures granted to one lane after stalls, per run: the count
        /// starts again at zero when the lane's exact applied receipt arrives.
        /// </summary>
        public const int MaxReconcilesPerLane = 3;

        /// <summary>Stale answers tolerated on one lane, per run (see above).</summary>
        public const int MaxStaleRecapturesPerLane = 16;

        /// <summary>
        /// Offers one lane may lose to a replaced receiver, per run (see above).
        /// The next loss fails the lane. Every loss restarts a stall window, so
        /// the longest the host can spend on a lane that is only ever unanswered
        /// or replaced is <c>StallAfterSeconds * (MaxReconcilesPerLane +
        /// MaxLifetimeLossesPerLane + 1)</c>, ninety seconds. Two is the largest
        /// value that keeps the joining player's backstop, which is not
        /// changed here, two whole stall windows behind that.
        /// </summary>
        public const int MaxLifetimeLossesPerLane = 2;

        /// <summary>
        /// Disagreements between a receiver's final report and the host's record
        /// that one lane may cause per request. Unlike the three counts above this
        /// one is never zeroed by an applied receipt: the disagreement is found
        /// after that receipt, so forgiving it there would make the bound empty.
        /// The next disagreement fails the lane.
        /// </summary>
        public const int MaxDivergencesPerLane = 3;

        /// <summary>
        /// A gap between two judgements of one lane at least this long restarts
        /// its window. Judging has to happen more often than this, or no stall can
        /// ever be observed; the offer retry it belongs beside runs once a second.
        /// </summary>
        public const float LocalGapSeconds = 6f;

        /// <summary>Defensive cap on required lanes per request; nine exist today.</summary>
        public const int MaxLanes = 16;

        /// <summary>Defensive cap on tracked peers; a lobby has at most three clients.</summary>
        public const int MaxPeers = 16;

        /// <summary>Optional lanes one request may carry (three exist; the cap is defensive).</summary>
        public const int MaxOptionalLanes = 4;

        /// <summary>
        /// The stall window of the slowest optional lane, the world-object refresh:
        /// its snapshot is applied in budgeted frames, and fifteen seconds is far
        /// too short for a large world. A proposal, to be measured against real
        /// worlds; the same reconcile and stale bounds apply. No optional lane
        /// gates anything, so the joining player's backstop does not depend on it.
        /// </summary>
        public const float RefreshStallAfterSeconds = 60f;
        /// <summary>
        /// The longest a required lane may go without any offer after its request begins. A
        /// required lane that is never offered has no stall window of its own, so this bound ends it.
        /// </summary>
        public const float UnofferedLaneAfterSeconds = RefreshStallAfterSeconds;

        /// <summary>The longest stall window an optional lane may be given.</summary>
        public const float MaxOptionalStallSeconds = 120f;

        /// <summary>
        /// Convergence notices the host makes per announced summary: the final
        /// message to a peer whose lanes it has all seen applied. One accepted
        /// frame and its report are enough; a missing report is asked for again
        /// once a second, at most this many times, as the failed-load notice is.
        /// </summary>
        public const int MaxConvergenceNoticeAttempts = 5;

        /// <summary>Seconds between two notices of one announced summary.</summary>
        public const float ConvergenceNoticeRetrySeconds = 1f;

        /// <summary>
        /// Attempts a receiver makes to report one optional lane's result. The
        /// host does not repeat a refresh, so a receipt the transport refused is
        /// tried again once a second, this many times in all.
        /// </summary>
        public const int MaxRefreshReceiptAttempts = 5;

        /// <summary>Seconds between two attempts to report an optional lane's result.</summary>
        public const float RefreshReceiptRetrySeconds = 1f;

        /// <summary>
        /// The longest a joining client holds play for its starting data, counted
        /// in its own uninterrupted seconds. The host fails a lane about
        /// <c>StallAfterSeconds * (MaxReconcilesPerLane + 1)</c> seconds after its
        /// first offer (at most <c>StallAfterSeconds * (MaxReconcilesPerLane +
        /// MaxLifetimeLossesPerLane + 1)</c> when the receiver is replaced on the
        /// way) and tells the client why, so this is twice the first figure and
        /// two stall windows longer than the second. It is a backstop for a host
        /// that cannot judge (not ready to dispatch, unable to capture) or a lost
        /// notice, never the policy itself.
        /// </summary>
        public const float JoinerHoldMaxSeconds = 120f;

        /// <summary>
        /// Attempts to ask a peer whose load failed to leave. One accepted
        /// request is enough; a refused one is repeated once a second.
        /// </summary>
        public const int MaxLoadFailureNoticeAttempts = 5;

        /// <summary>Length of an offer digest and of the summary digest (SHA-256).</summary>
        public const int DigestBytes = 32;

        /// <summary>
        /// Summary version, the first byte of every summary (revision 66, version 2).
        /// Version 1 had no version byte and listed only the applied required lanes.
        /// </summary>
        public const byte SummaryVersion = 2;
        /// <summary>Summary prefix: version, then lobby, host, session epoch, actor and request as u64.</summary>
        public const int SummaryHeaderBytes = sizeof(byte) + 5 * sizeof(ulong);

        /// <summary>One summary entry: lane, status, the offer's wire sequence (u64) and the digest.</summary>
        public const int SummaryLaneBytes = sizeof(byte) + sizeof(byte) + sizeof(ulong) + DigestBytes;
        /// <summary>Summary entry status: the lane is not part of this request.</summary>
        public const byte SummaryNotRequired = 0;
        /// <summary>Summary entry status: the lane is required and its exact offer was applied.</summary>
        public const byte SummaryApplied = 1;
        /// <summary>
        /// Summary entry status: the lane is required by this request, of a kind that may settle
        /// as not applicable (see BaselineConvergenceSummary.IsNotApplicableLane), and the
        /// receiver settled it as not applicable.
        /// </summary>
        public const byte SummaryNotApplicable = 2;

        /// <summary>
        /// The action this much unanswered waiting and these spent bounds add up
        /// to. See the overload that also names the failure reason.
        /// </summary>
        public static BaselineStallAction Judge(
            float secondsWithoutEvidence,
            int reconciles,
            int staleRecaptures)
        {
            return Judge(secondsWithoutEvidence, reconciles, staleRecaptures, out _);
        }

        /// <summary>
        /// The action this much unanswered waiting and these spent bounds add up
        /// to, and the reason when that action is <see cref="BaselineStallAction.Fail"/>.
        /// No offer has been lost to a replaced receiver.
        /// </summary>
        public static BaselineStallAction Judge(
            float secondsWithoutEvidence,
            int reconciles,
            int staleRecaptures,
            out BaselineFailureReason reason)
        {
            return Judge(secondsWithoutEvidence, reconciles, staleRecaptures, 0, out reason);
        }

        /// <summary>
        /// The whole verdict table for a lane with the standard stall window. The
        /// action this much unanswered waiting and these spent bounds add up to,
        /// and the reason when that action is <see cref="BaselineStallAction.Fail"/>.
        ///
        /// The stale bound and then the lifetime-loss bound are checked first and
        /// do not depend on the clock: they count receipts and replacements, so a
        /// broken clock must not be able to hide them. Waiting only counts when
        /// it is a finite number at or above the stall window; a non-finite or
        /// negative value is not evidence of anything, so it never asks for a
        /// reconcile and never fails a lane.
        /// </summary>
        public static BaselineStallAction Judge(
            float secondsWithoutEvidence,
            int reconciles,
            int staleRecaptures,
            int lifetimeLosses,
            out BaselineFailureReason reason)
        {
            return JudgeWithWindow(
                StallAfterSeconds,
                secondsWithoutEvidence,
                reconciles,
                staleRecaptures,
                lifetimeLosses,
                out reason);
        }

        /// <summary>
        /// The same verdict table for a lane with a stall window of its own (an
        /// optional lane). A window that is not finite or is below the standard
        /// one is not a window: the standard one is used, so a bad value can make
        /// a lane judged sooner but can never keep it from being judged.
        /// </summary>
        public static BaselineStallAction JudgeWithWindow(
            float stallAfterSeconds,
            float secondsWithoutEvidence,
            int reconciles,
            int staleRecaptures,
            int lifetimeLosses,
            out BaselineFailureReason reason)
        {
            if (!IsFiniteSeconds(stallAfterSeconds) || stallAfterSeconds < StallAfterSeconds)
                stallAfterSeconds = StallAfterSeconds;
            reason = BaselineFailureReason.None;
            if (staleRecaptures > MaxStaleRecapturesPerLane)
            {
                reason = BaselineFailureReason.StaleLivelock;
                return BaselineStallAction.Fail;
            }

            if (lifetimeLosses > MaxLifetimeLossesPerLane)
            {
                reason = BaselineFailureReason.ReceiverReplaced;
                return BaselineStallAction.Fail;
            }

            if (!IsFiniteSeconds(secondsWithoutEvidence) ||
                secondsWithoutEvidence < stallAfterSeconds)
            {
                return BaselineStallAction.None;
            }

            if (reconciles >= MaxReconcilesPerLane)
            {
                reason = BaselineFailureReason.ApplyStalled;
                return BaselineStallAction.Fail;
            }

            return BaselineStallAction.Reconcile;
        }

        /// <summary>
        /// Whether the disagreements one lane has caused are over the bound. The
        /// count is checked after it was incremented, so the third is tolerated
        /// and the fourth fails the lane.
        /// </summary>
        public static bool JudgeDivergence(int divergences, out BaselineFailureReason reason)
        {
            if (divergences > MaxDivergencesPerLane)
            {
                reason = BaselineFailureReason.ReportDiverged;
                return true;
            }

            reason = BaselineFailureReason.None;
            return false;
        }

        /// <summary>
        /// What a joining client holding for its starting data does next, from how
        /// long it has been held and how many of its required lanes are applied.
        /// Complete data wins over a spent bound, so a lane applied in the same
        /// pass that the bound runs out still releases the player. An empty or
        /// oversized lane set never releases, and an unusable wait never times the
        /// hold out.
        /// </summary>
        public static JoinerHoldVerdict JudgeJoinerHold(
            float heldSeconds,
            int appliedLanes,
            int requiredLanes)
        {
            return JudgeJoinerHold(heldSeconds, appliedLanes, requiredLanes, true);
        }

        /// <summary>
        /// The same verdict when the host's confirmation is part of the release:
        /// complete data releases the player only once the host has announced a
        /// summary that is exactly the one this player derives from its own
        /// record. Without that confirmation complete data keeps waiting (the
        /// host may not have seen every receipt), and the bound still ends the
        /// wait. The three-argument form is this one with the confirmation given.
        /// </summary>
        public static JoinerHoldVerdict JudgeJoinerHold(
            float heldSeconds,
            int appliedLanes,
            int requiredLanes,
            bool hostConfirmed)
        {
            if (requiredLanes >= 1 && requiredLanes <= MaxLanes && appliedLanes >= requiredLanes && hostConfirmed)
                return JoinerHoldVerdict.Release;
            if (IsFiniteSeconds(heldSeconds) && heldSeconds >= JoinerHoldMaxSeconds)
                return JoinerHoldVerdict.TimedOut;
            return JoinerHoldVerdict.Wait;
        }

        /// <summary>
        /// Whether the host still keeps a joining peer's keeper out of mob
        /// targeting. It mirrors the joiner's final-summary hold from the host's
        /// state alone: protected from the peer's enrolled request until a matching
        /// summary report releases the join, the load failed, or the joiner's own
        /// bound would have ended its hold. An unusable age never ends it early.
        /// </summary>
        public static bool JoinProtectionApplies(
            bool joinReleased,
            bool loadFailed,
            float enrolledSeconds)
        {
            if (joinReleased || loadFailed)
                return false;
            return !(IsFiniteSeconds(enrolledSeconds) && enrolledSeconds >= JoinerHoldMaxSeconds);
        }

        /// <summary>
        /// The held seconds after one more observation. An observation after a
        /// local gap (a synchronous load, a suspend), a backwards clock or an
        /// unusable reading adds nothing: the client was not running, so that
        /// time is not the host's failure to deliver.
        /// </summary>
        public static float AccumulateHeldSeconds(float heldSeconds, float secondsSinceLastObservation)
        {
            if (!IsFiniteSeconds(heldSeconds) || heldSeconds < 0f)
                heldSeconds = 0f;
            return RestartsObservation(secondsSinceLastObservation)
                ? heldSeconds
                : heldSeconds + secondsSinceLastObservation;
        }

        /// <summary>
        /// Whether a caller-supplied clock reading can be used at all. The mod
        /// targets a framework without a finite test on floats, so this spells it
        /// out once.
        /// </summary>
        public static bool IsFiniteSeconds(float seconds)
        {
            return !float.IsNaN(seconds) && !float.IsInfinity(seconds);
        }

        /// <summary>
        /// Whether the distance to the previous judgement of a lane forces a fresh
        /// window: the host was away for a local gap, the clock ran backwards, or
        /// there is no usable previous reading. Only a non-negative distance
        /// below the local gap continues an existing window.
        /// </summary>
        public static bool RestartsObservation(float secondsSinceLastObservation)
        {
            return !(secondsSinceLastObservation >= 0f &&
                secondsSinceLastObservation < LocalGapSeconds);
        }

        /// <summary>
        /// Whether a digest could name offered bytes: exactly the digest length
        /// and not all zero. This matches the wire rule for baseline offers, so
        /// the tracker can never hold an offer the wire would have refused.
        /// </summary>
        public static bool IsValidDigest(byte[] digest)
        {
            if (digest == null || digest.Length != DigestBytes)
                return false;

            int nonzero = 0;
            for (int index = 0; index < DigestBytes; index++)
                nonzero |= digest[index];
            return nonzero != 0;
        }

        /// <summary>
        /// Compare two digests without leaving early on the first difference.
        /// Anything that is not exactly a digest never matches.
        /// </summary>
        public static bool DigestsMatch(byte[] expected, byte[] candidate)
        {
            if (expected == null || candidate == null ||
                expected.Length != DigestBytes || candidate.Length != DigestBytes)
            {
                return false;
            }

            int mismatch = 0;
            for (int index = 0; index < DigestBytes; index++)
                mismatch |= expected[index] ^ candidate[index];
            return mismatch == 0;
        }

        /// <summary>
        /// Whether a required-lane list can open a request: between one lane and
        /// the cap, no zero lane (zero is not a baseline kind) and no lane twice.
        /// Convergence is "every required lane applied", so an empty list would
        /// converge at once and a duplicate could never be satisfied twice.
        /// </summary>
        public static bool IsValidLaneSet(byte[] lanes)
        {
            if (lanes == null || lanes.Length < 1 || lanes.Length > MaxLanes)
                return false;

            for (int index = 0; index < lanes.Length; index++)
            {
                if (lanes[index] == 0)
                    return false;
                for (int earlier = 0; earlier < index; earlier++)
                {
                    if (lanes[earlier] == lanes[index])
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Whether an optional-lane list can ride along with a required one:
        /// at most the cap, no zero lane, no lane twice and none of them required.
        /// An empty list is fine (no optional lanes). Together the two lists stay
        /// within the lane cap.
        /// </summary>
        public static bool IsValidOptionalLaneSet(byte[] optionalLanes, byte[] requiredLanes)
        {
            if (optionalLanes == null || optionalLanes.Length == 0)
                return true;
            if (requiredLanes == null || optionalLanes.Length > MaxOptionalLanes ||
                optionalLanes.Length + requiredLanes.Length > MaxLanes)
            {
                return false;
            }

            for (int index = 0; index < optionalLanes.Length; index++)
            {
                if (optionalLanes[index] == 0)
                    return false;
                for (int earlier = 0; earlier < index; earlier++)
                {
                    if (optionalLanes[earlier] == optionalLanes[index])
                        return false;
                }

                for (int required = 0; required < requiredLanes.Length; required++)
                {
                    if (requiredLanes[required] == optionalLanes[index])
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Whether a stall window can belong to an optional lane: finite, at least
        /// the standard window and at most the optional cap.
        /// </summary>
        public static bool IsValidStallWindow(float seconds)
        {
            return IsFiniteSeconds(seconds) && seconds >= StallAfterSeconds &&
                seconds <= MaxOptionalStallSeconds;
        }

        /// <summary>One diagnostic line for a verdict, naming the bounds it used.</summary>
        public static string DescribeVerdict(
            BaselineStallAction action,
            BaselineFailureReason reason,
            float secondsWithoutEvidence,
            int reconciles,
            int staleRecaptures)
        {
            string counts = $"reconciles {reconciles}/{MaxReconcilesPerLane}, " +
                $"stale recaptures {staleRecaptures}/{MaxStaleRecapturesPerLane}";
            switch (action)
            {
                case BaselineStallAction.Reconcile:
                    return $"reconcile (no exact receipt for {secondsWithoutEvidence:F1}s, {counts})";
                case BaselineStallAction.Fail:
                    return $"failed: {DescribeReason(reason)} ({counts})";
                default:
                    return $"waiting ({counts})";
            }
        }

        private static string DescribeReason(BaselineFailureReason reason)
        {
            switch (reason)
            {
                case BaselineFailureReason.ApplyStalled:
                    return "the receiver stopped applying this lane";
                case BaselineFailureReason.StaleLivelock:
                    return "the receiver kept reporting the offer as stale";
                case BaselineFailureReason.RevisionRegressed:
                    return "the offered revision did not advance";
                case BaselineFailureReason.ReceiverReplaced:
                    return "the receiver was replaced again and again before it answered";
                case BaselineFailureReason.ReportDiverged:
                    return "the receiver's final report kept disagreeing with the host's record";
                case BaselineFailureReason.NeverOffered:
                    return "no offer reached the receiver within its bound";
                default:
                    return "no reason recorded";
            }
        }
    }
}
