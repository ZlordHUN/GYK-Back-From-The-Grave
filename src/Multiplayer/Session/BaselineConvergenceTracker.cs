using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One lane's recorded progress, copied out for diagnostics and tests.</summary>
    public readonly struct BaselineLaneProgress
    {
        public BaselineLaneState State { get; }
        public BaselineFailureReason FailureReason { get; }

        /// <summary>False until the lane has been offered once in this request.</summary>
        public bool HasOfferedRevision { get; }

        /// <summary>The highest revision offered in this request; later offers must exceed it.</summary>
        public ulong LastOfferedRevision { get; }

        /// <summary>
        /// Stalled offers answered with a fresh capture. This and the two counts
        /// below describe the lane's current run: they start again at zero when
        /// its exact applied receipt arrives.
        /// </summary>
        public int Reconciles { get; }

        public int StaleRecaptures { get; }

        /// <summary>Outstanding offers retired because their receiver was replaced.</summary>
        public int LifetimeLosses { get; }

        /// <summary>
        /// True for an optional lane: tracked and judged, but never part of the
        /// aggregate, the summary or the joining player's hold.
        /// </summary>
        public bool Optional { get; }

        /// <summary>
        /// Applied lanes retired because the receiver's final report disagreed
        /// with the host's record. Unlike the three counts above, an applied
        /// receipt does not zero this one.
        /// </summary>
        public int Divergences { get; }

        public BaselineLaneProgress(
            BaselineLaneState state,
            BaselineFailureReason failureReason,
            bool hasOfferedRevision,
            ulong lastOfferedRevision,
            int reconciles,
            int staleRecaptures,
            int lifetimeLosses)
            : this(state, failureReason, hasOfferedRevision, lastOfferedRevision, reconciles,
                staleRecaptures, lifetimeLosses, false, 0)
        {
        }

        public BaselineLaneProgress(
            BaselineLaneState state,
            BaselineFailureReason failureReason,
            bool hasOfferedRevision,
            ulong lastOfferedRevision,
            int reconciles,
            int staleRecaptures,
            int lifetimeLosses,
            bool optional,
            int divergences)
        {
            State = state;
            FailureReason = failureReason;
            HasOfferedRevision = hasOfferedRevision;
            LastOfferedRevision = lastOfferedRevision;
            Reconciles = reconciles;
            StaleRecaptures = staleRecaptures;
            LifetimeLosses = lifetimeLosses;
            Optional = optional;
            Divergences = divergences;
        }
    }

    /// <summary>
    /// Host-side record of how far each receiver has come in applying its
    /// required baseline lanes, and the stall clock for each outstanding offer.
    ///
    /// The tracker is told four things and nothing else: a request began, an
    /// offer was published, an exact applied or stale receipt for the current
    /// offer arrived, or the receiver object an offer was made to is gone. It has
    /// no entry point for transport keepalives, acknowledgements, queue admission
    /// or send results, so a peer whose connection is healthy but whose gameplay
    /// apply has stopped cannot look like progress. A receipt only counts when
    /// its request, lane, revision and digest all equal the current offer; a
    /// receipt for a retired offer, another lane, another request or another
    /// peer changes nothing.
    ///
    /// Every verdict is reported once. A stalled lane asks for a fresh capture a
    /// bounded number of times and then fails; a failed lane stays failed until
    /// the caller begins a new request for that peer, because a lane that could
    /// quietly come back would hide the divergence the failure reported.
    ///
    /// Each lane keeps three counts of offers wasted without an answer: stalls,
    /// stale answers and offers lost to a replaced receiver. They describe one
    /// run, and the lane's exact applied receipt ends the run and sets them back
    /// to zero, so a lane that recovered starts its next, separate problem with
    /// the full bounds. Nothing else forgives anything.
    ///
    /// The tracker only records what the coordinator has already authorised: the
    /// caller validates the sender, session, target and receiver lifetime before
    /// recording anything here, and decides which request a peer is admitted
    /// under. It is main-thread state that reads no clock, writes no log and
    /// calls nothing back, so recording into it can never re-enter the
    /// coordinator.
    ///
    /// Both tables are bounded: at most <see cref="BaselineConvergencePolicy.MaxPeers"/>
    /// peers, each with the lane list fixed when its request began. A full table
    /// refuses a new peer rather than evicting one, since an evicted peer would
    /// silently lose its failure record.
    ///
    /// A request names required lanes and, optionally, optional ones. Optional
    /// lanes follow every rule above with a stall window of their own, but only
    /// the required lanes make up the aggregate and the summary; a failed optional
    /// lane is reported through <see cref="Evaluate"/> and changes nothing else.
    /// An optional lane may also settle as not applicable (the receiver says the
    /// lane means nothing to it), which a required lane may not.
    /// </summary>
    public sealed class BaselineConvergenceTracker
    {
        private sealed class Lane
        {
            public byte Kind;
            public BaselineLaneState State;

            // The floor survives a retired offer on purpose: a recreated receiver
            // must not be able to re-issue an old revision and borrow its delayed
            // receipt.
            public bool HasOfferedRevision;
            public ulong LastOfferedRevision;

            // Present only while an offer is outstanding or applied.
            public byte[] Digest;

            // When the current offer's stall window started, and when this lane
            // was last judged. NaN means "not armed": the next usable judgement
            // starts the window instead of measuring against garbage.
            public float EvidenceAt;
            public float ObservedAt;

            public int Reconciles;
            public int StaleRecaptures;
            public int LifetimeLosses;
            public int Divergences;
            public BaselineFailureReason FailureReason;
            public bool FailureReported;

            // Optional lanes are judged but never aggregated; each has its own
            // stall window. The wire sequence of the current offer is what the
            // receiver saw; the revision above is the host's own offer count.
            public bool Optional;
            public float StallAfterSeconds;
            public ulong Sequence;
            // A required lane of a kind the summary names as not-applicable-capable may settle as
            // not applicable (its receiver declines the snapshot). No other required lane may.
            public bool AllowsNotApplicable;
        }

        private sealed class Entry
        {
            public ulong Lobby;
            public ulong Host;
            public ulong Epoch;
            public ulong Actor;
            public ulong RequestId;
            public float BegunAt;

            // Ascending by lane kind, required and optional together; the summary
            // names the required ones in this order.
            public Lane[] Lanes;
        }

        private readonly Dictionary<ulong, Entry> peers = new Dictionary<ulong, Entry>();

        /// <summary>Number of tracked peers, for diagnostics and tests.</summary>
        public int Count => peers.Count;

        /// <summary>
        /// Start tracking a receiver request with required lanes only. See the
        /// overload that also takes optional lanes.
        /// </summary>
        public bool Begin(
            ulong peer,
            ulong lobby,
            ulong host,
            ulong sessionEpoch,
            ulong requestId,
            byte[] requiredLanes,
            float now)
        {
            return Begin(peer, lobby, host, sessionEpoch, requestId, requiredLanes, null, null, now);
        }

        /// <summary>
        /// Start tracking a receiver request. True when the peer is tracked under
        /// exactly this request and lane lists afterwards.
        ///
        /// A request is named by lobby, host, session epoch, actor and request
        /// id. Beginning the request that is already tracked changes nothing, so
        /// a repeated enrolment cannot forgive a failed lane or restart a spent
        /// bound. Any other request for the peer replaces its entry: that is the
        /// caller saying the peer was admitted anew, which is the only way out of
        /// a failure. Everything is validated before anything is replaced, so a
        /// refused call leaves the previous entry intact.
        ///
        /// Optional lanes ride along with their own stall window each
        /// (<paramref name="optionalStallSeconds"/> is parallel to
        /// <paramref name="optionalLanes"/>). They must not repeat a required lane
        /// and their windows must be usable; both lists are copied.
        /// </summary>
        public bool Begin(
            ulong peer,
            ulong lobby,
            ulong host,
            ulong sessionEpoch,
            ulong requestId,
            byte[] requiredLanes,
            byte[] optionalLanes,
            float[] optionalStallSeconds,
            float now)
        {
            if (peer == 0UL || lobby == 0UL || host == 0UL || sessionEpoch == 0UL ||
                requestId == 0UL || peer == host || requiredLanes == null)
            {
                return false;
            }

            // Freeze first: validation and the stored lists must describe the same
            // bytes, not caller-owned arrays.
            byte[] kinds = (byte[])requiredLanes.Clone();
            if (!BaselineConvergencePolicy.IsValidLaneSet(kinds))
                return false;
            byte[] optionalKinds = optionalLanes == null ? new byte[0] : (byte[])optionalLanes.Clone();
            float[] windows = optionalStallSeconds == null ? new float[0] : (float[])optionalStallSeconds.Clone();
            if (optionalKinds.Length != windows.Length ||
                !BaselineConvergencePolicy.IsValidOptionalLaneSet(optionalKinds, kinds))
            {
                return false;
            }

            for (int index = 0; index < windows.Length; index++)
            {
                if (!BaselineConvergencePolicy.IsValidStallWindow(windows[index]))
                    return false;
            }

            var lanes = new Lane[kinds.Length + optionalKinds.Length];
            for (int index = 0; index < kinds.Length; index++)
            {
                lanes[index] = new Lane
                {
                    Kind = kinds[index],
                    State = BaselineLaneState.NotOffered,
                    EvidenceAt = float.NaN,
                    ObservedAt = float.NaN,
                    StallAfterSeconds = BaselineConvergencePolicy.StallAfterSeconds,
                    AllowsNotApplicable = BaselineConvergenceSummary.IsNotApplicableLane(kinds[index])
                };
            }

            for (int index = 0; index < optionalKinds.Length; index++)
            {
                lanes[kinds.Length + index] = new Lane
                {
                    Kind = optionalKinds[index],
                    State = BaselineLaneState.NotOffered,
                    EvidenceAt = float.NaN,
                    ObservedAt = float.NaN,
                    Optional = true,
                    StallAfterSeconds = windows[index],
                    AllowsNotApplicable = BaselineConvergenceSummary.IsNotApplicableLane(optionalKinds[index])
                };
            }

            Array.Sort(lanes, (left, right) => left.Kind.CompareTo(right.Kind));

            if (peers.TryGetValue(peer, out Entry existing))
            {
                if (existing.Lobby == lobby && existing.Host == host &&
                    existing.Epoch == sessionEpoch && existing.RequestId == requestId)
                {
                    return HasExactlyLanes(existing, lanes);
                }
            }
            else if (peers.Count >= BaselineConvergencePolicy.MaxPeers)
            {
                return false;
            }

            peers[peer] = new Entry
            {
                Lobby = lobby,
                Host = host,
                Epoch = sessionEpoch,
                Actor = peer,
                RequestId = requestId,
                BegunAt = BaselineConvergencePolicy.IsFiniteSeconds(now) ? now : float.NaN,
                Lanes = lanes
            };
            return true;
        }

        /// <summary>
        /// Record that an offer was published for a lane. True when this offer is
        /// the lane's current offer afterwards.
        ///
        /// A new offer must carry a revision above every revision offered on this
        /// lane in this request; the first offer may be revision zero. It starts
        /// a fresh stall window. Recording the offer that is already current is
        /// the coordinator's once-a-second retry of the same bytes: it is
        /// accepted and changes nothing, so retrying can never postpone a stall.
        ///
        /// A revision that does not advance is refused and fails the lane. Once
        /// two offers could share a revision, a receipt can no longer be tied to
        /// one of them, and quietly keeping the older state would leave the
        /// coordinator publishing an offer this tracker is not watching.
        /// </summary>
        public bool RecordOffer(
            ulong peer,
            ulong requestId,
            byte lane,
            ulong revision,
            byte[] digest,
            float now)
        {
            return RecordOffer(peer, requestId, lane, revision, revision, digest, now);
        }

        /// <summary>
        /// Record an offer that also names its wire sequence: the number the
        /// receiver sees, which is what both ends write into the summary. The
        /// revision keeps the ordering job described above (it is the host's own
        /// offer count and always advances); the sequence is only stored with the
        /// offer. The same revision and digest with another sequence is not the
        /// offer already current: it is a revision that did not advance.
        /// </summary>
        public bool RecordOffer(
            ulong peer,
            ulong requestId,
            byte lane,
            ulong revision,
            ulong sequence,
            byte[] digest,
            float now)
        {
            if (!BaselineConvergencePolicy.IsValidDigest(digest) ||
                !TryFindLane(peer, requestId, lane, out Lane slot) ||
                slot.State == BaselineLaneState.Failed ||
                slot.State == BaselineLaneState.NotApplicable)
            {
                return false;
            }

            if (slot.Digest != null && slot.LastOfferedRevision == revision && slot.Sequence == sequence &&
                BaselineConvergencePolicy.DigestsMatch(slot.Digest, digest))
            {
                return true;
            }

            if (slot.HasOfferedRevision && revision <= slot.LastOfferedRevision)
            {
                Latch(slot, BaselineFailureReason.RevisionRegressed, false);
                return false;
            }

            slot.State = BaselineLaneState.Offered;
            slot.HasOfferedRevision = true;
            slot.LastOfferedRevision = revision;
            slot.Sequence = sequence;
            slot.Digest = (byte[])digest.Clone();
            // A clock reading we cannot use leaves the window unarmed; the offer
            // itself is still tracked, because refusing it over a bad clock would
            // put this record out of step with what was actually published.
            float startedAt = BaselineConvergencePolicy.IsFiniteSeconds(now) ? now : float.NaN;
            slot.EvidenceAt = startedAt;
            slot.ObservedAt = startedAt;
            return true;
        }

        /// <summary>
        /// Record the receiver's applied receipt. Effective only when request,
        /// lane, revision and digest equal the current outstanding offer; a
        /// duplicate, a receipt for a retired offer or a near miss is inert.
        /// Receipts take no clock reading: they are evidence whatever the clock
        /// says.
        ///
        /// This is the one place the lane's counts are forgiven. The receiver
        /// confirmed installing exactly what it was offered, which ends the run
        /// of wasted offers the three counts measure, so the reconciles, stale
        /// answers and lost offers all go back to zero. The next offer on this
        /// lane starts a new run; the coordinator only makes one after a lost
        /// receiver lifetime, which is a new, separate problem and gets the whole
        /// budget. The revision floor and a failed lane are not touched: a lane
        /// that failed takes no receipt at all.
        /// </summary>
        public bool RecordApplied(ulong peer, ulong requestId, byte lane, ulong revision, byte[] digest)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot) ||
                !MatchesOutstandingOffer(slot, revision, digest))
            {
                return false;
            }

            slot.State = BaselineLaneState.Applied;
            slot.EvidenceAt = float.NaN;
            slot.ObservedAt = float.NaN;
            slot.Reconciles = 0;
            slot.StaleRecaptures = 0;
            slot.LifetimeLosses = 0;
            return true;
        }

        /// <summary>
        /// Record the receiver's stale receipt: it processed the offer and found
        /// it overtaken, so the host must capture a newer one. Effective only on
        /// the same exact match as an applied receipt.
        ///
        /// The offer is retired, so its stall window ends with it and the
        /// replacement offer starts a full one: a receiver that is answering is
        /// not stalled. The answer is still counted, because an overtake race
        /// that never ends is its own failure.
        /// </summary>
        public bool RecordStale(ulong peer, ulong requestId, byte lane, ulong revision, byte[] digest)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot) ||
                !MatchesOutstandingOffer(slot, revision, digest))
            {
                return false;
            }

            slot.StaleRecaptures++;
            if (BaselineConvergencePolicy.JudgeWithWindow(
                    slot.StallAfterSeconds,
                    0f,
                    slot.Reconciles,
                    slot.StaleRecaptures,
                    slot.LifetimeLosses,
                    out BaselineFailureReason reason) == BaselineStallAction.Fail)
            {
                Latch(slot, reason, false);
            }
            else
            {
                Retire(slot);
            }

            return true;
        }

        /// <summary>
        /// Record the receiver's answer that an optional lane does not apply to it
        /// (the feature is off or not owned there). Effective only on the same
        /// exact match as an applied receipt, and only for an optional lane: a
        /// required lane has to be applied, so for one this is refused. The lane
        /// settles for the request: it holds no offer, is never judged and takes
        /// no further offer. Counts are zeroed as for an applied lane.
        /// </summary>
        public bool RecordNotApplicable(ulong peer, ulong requestId, byte lane, ulong revision, byte[] digest)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot) ||
                (!slot.Optional && !slot.AllowsNotApplicable) ||
                !MatchesOutstandingOffer(slot, revision, digest))
            {
                return false;
            }

            slot.State = BaselineLaneState.NotApplicable;
            slot.Digest = null;
            slot.EvidenceAt = float.NaN;
            slot.ObservedAt = float.NaN;
            slot.Reconciles = 0;
            slot.StaleRecaptures = 0;
            slot.LifetimeLosses = 0;
            return true;
        }

        /// <summary>
        /// The receiver's final report disagreed with the host's record of a
        /// required lane that the host had applied. Only that lane returns to
        /// not-offered, so the next pass captures it again; no other lane moves.
        /// The disagreement is counted against a bound of its own that an applied
        /// receipt does not zero (see
        /// <see cref="BaselineConvergencePolicy.MaxDivergencesPerLane"/>): past it
        /// the lane fails, so a receiver cannot keep the host capturing for ever.
        /// Refused for an optional lane and for a lane that is not applied.
        /// </summary>
        public bool RecordDiverged(ulong peer, ulong requestId, byte lane)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot) || slot.Optional ||
                (slot.State != BaselineLaneState.Applied &&
                    !(slot.AllowsNotApplicable && slot.State == BaselineLaneState.NotApplicable)))
            {
                return false;
            }

            slot.Divergences++;
            if (BaselineConvergencePolicy.JudgeDivergence(slot.Divergences, out BaselineFailureReason reason))
                Latch(slot, reason, false);
            else
                Retire(slot);
            return true;
        }

        /// <summary>
        /// The receiver object (or the peer's transport incarnation) an offer was
        /// made to is gone, so neither the offer nor an applied receipt describes
        /// the receiver that exists now. An offered or applied lane returns to
        /// not-offered. This is not the receiver's doing: it spends no reconcile,
        /// counts no stale answer and forgives nothing. The revision floor is
        /// kept. A failed lane stays failed.
        ///
        /// An offer that was still outstanding is counted as lost, because each
        /// one lets the next offer start a full stall window and a receiver
        /// replaced before every answer would otherwise be offered the lane for
        /// ever. Past the bound the lane fails at once and the next judgement
        /// reports it. Losing an applied mark retires no outstanding offer and
        /// is not counted: the receipt that earned it already ended the previous
        /// run, and the offer that follows starts the next.
        /// </summary>
        public bool RecordReceiverLifetimeLost(ulong peer, ulong requestId, byte lane)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot) ||
                (slot.State != BaselineLaneState.Offered && slot.State != BaselineLaneState.Applied))
            {
                return false;
            }

            bool wasOutstanding = slot.State == BaselineLaneState.Offered;
            Retire(slot);
            if (wasOutstanding)
            {
                slot.LifetimeLosses++;
                if (BaselineConvergencePolicy.JudgeWithWindow(
                        slot.StallAfterSeconds,
                        0f,
                        slot.Reconciles,
                        slot.StaleRecaptures,
                        slot.LifetimeLosses,
                        out BaselineFailureReason reason) == BaselineStallAction.Fail)
                {
                    Latch(slot, reason, false);
                }
            }

            return true;
        }

        /// <summary>
        /// Judge one lane of the peer's tracked request and report a verdict at
        /// most once: <see cref="BaselineStallAction.Reconcile"/> retires the
        /// offer so the next call has nothing to repeat, and
        /// <see cref="BaselineStallAction.Fail"/> is returned by exactly one call
        /// per failure. <paramref name="reason"/> is set only together with
        /// <see cref="BaselineStallAction.Fail"/>.
        ///
        /// Only an outstanding offer has a window. A lane the host has not been
        /// able to capture is not the receiver's stall, so it is never judged.
        /// A clock reading that is not finite is ignored; one that ran backwards,
        /// or that follows a local gap, restarts the window.
        /// </summary>
        public BaselineStallAction Evaluate(
            ulong peer,
            byte lane,
            float now,
            out BaselineFailureReason reason)
        {
            reason = BaselineFailureReason.None;
            if (!peers.TryGetValue(peer, out Entry entry))
                return BaselineStallAction.None;

            Lane slot = FindLane(entry, lane);
            if (slot == null)
                return BaselineStallAction.None;

            if (slot.State == BaselineLaneState.Failed)
            {
                // A failure latched by a receipt, a replaced receiver or a refused
                // offer is reported here, whatever the clock says: it was not
                // decided by the clock.
                if (slot.FailureReported)
                    return BaselineStallAction.None;
                slot.FailureReported = true;
                reason = slot.FailureReason;
                return BaselineStallAction.Fail;
            }

            if (slot.State != BaselineLaneState.Offered ||
                !BaselineConvergencePolicy.IsFiniteSeconds(now))
            {
                return BaselineStallAction.None;
            }

            if (BaselineConvergencePolicy.RestartsObservation(now - slot.ObservedAt))
            {
                slot.EvidenceAt = now;
                slot.ObservedAt = now;
                return BaselineStallAction.None;
            }

            slot.ObservedAt = now;
            BaselineStallAction action = BaselineConvergencePolicy.JudgeWithWindow(
                slot.StallAfterSeconds,
                now - slot.EvidenceAt,
                slot.Reconciles,
                slot.StaleRecaptures,
                slot.LifetimeLosses,
                out BaselineFailureReason judged);
            if (action == BaselineStallAction.Reconcile)
            {
                slot.Reconciles++;
                Retire(slot);
                return BaselineStallAction.Reconcile;
            }

            if (action == BaselineStallAction.Fail)
            {
                Latch(slot, judged, true);
                reason = judged;
                return BaselineStallAction.Fail;
            }

            return BaselineStallAction.None;
        }

        /// <summary>
        /// The aggregate for one request. Converged needs every required lane
        /// applied under exactly that request; one failed lane makes the whole
        /// request failed. A peer that is not tracked under that request is
        /// unknown, never converged. Optional lanes are not part of it: an
        /// unanswered, failed or settled optional lane changes nothing here.
        /// </summary>
        public BaselineConvergence GetConvergence(ulong peer, ulong requestId)
        {
            if (!TryFindEntry(peer, requestId, out Entry entry))
                return BaselineConvergence.Unknown;

            bool everyLaneApplied = true;
            for (int index = 0; index < entry.Lanes.Length; index++)
            {
                if (entry.Lanes[index].Optional)
                    continue;
                BaselineLaneState state = entry.Lanes[index].State;
                if (state == BaselineLaneState.Failed)
                    return BaselineConvergence.Failed;
                bool settledNotApplicable = state == BaselineLaneState.NotApplicable &&
                    entry.Lanes[index].AllowsNotApplicable;
                if (state != BaselineLaneState.Applied && !settledNotApplicable)
                    everyLaneApplied = false;
            }

            return everyLaneApplied ? BaselineConvergence.Converged : BaselineConvergence.Pending;
        }

        /// <summary>One lane's recorded progress under the given request.</summary>
        public bool TryGetLane(ulong peer, ulong requestId, byte lane, out BaselineLaneProgress progress)
        {
            if (!TryFindLane(peer, requestId, lane, out Lane slot))
            {
                progress = new BaselineLaneProgress();
                return false;
            }

            progress = new BaselineLaneProgress(
                slot.State,
                slot.FailureReason,
                slot.HasOfferedRevision,
                slot.LastOfferedRevision,
                slot.Reconciles,
                slot.StaleRecaptures,
                slot.LifetimeLosses,
                slot.Optional,
                slot.Divergences);
            return true;
        }

        /// <summary>
        /// The revision and digest of a lane's outstanding or applied offer. The
        /// digest is a copy: nothing a caller does to it reaches the tracker.
        /// </summary>
        public bool TryCopyCurrentOffer(
            ulong peer,
            ulong requestId,
            byte lane,
            out ulong revision,
            out byte[] digest)
        {
            revision = 0UL;
            digest = null;
            if (!TryFindLane(peer, requestId, lane, out Lane slot) || slot.Digest == null)
                return false;

            revision = slot.LastOfferedRevision;
            digest = (byte[])slot.Digest.Clone();
            return true;
        }

        /// <summary>
        /// How long ago this request began, for diagnostics. It is never judged:
        /// only an outstanding offer can stall. False when either clock reading
        /// is unusable or the clock ran backwards.
        /// </summary>
        public bool TryGetRequestAge(ulong peer, ulong requestId, float now, out float seconds)
        {
            seconds = 0f;
            if (!TryFindEntry(peer, requestId, out Entry entry) ||
                !BaselineConvergencePolicy.IsFiniteSeconds(now) ||
                float.IsNaN(entry.BegunAt) || now < entry.BegunAt)
            {
                return false;
            }

            float age = now - entry.BegunAt;
            if (!BaselineConvergencePolicy.IsFiniteSeconds(age))
                return false;

            seconds = age;
            return true;
        }

        /// <summary>
        /// The canonical description of what a converged receiver applied, and
        /// its SHA-256. Available only while the request is converged, so it can
        /// never describe a lane nobody confirmed.
        ///
        /// The layout is <see cref="BaselineConvergenceSummary"/>'s, which the
        /// receiver writes too: lobby, host, session epoch, actor and request id
        /// as u64, then one entry per required lane in ascending lane order: lane
        /// (u8), the applied offer's wire sequence (u64), offer digest. Optional
        /// lanes are not named. The order is fixed here rather than by the order
        /// lanes were listed or applied in, so both ends derive the same bytes.
        /// Both arrays are new on every call.
        /// </summary>
        public bool TryComputeSummary(
            ulong peer,
            ulong requestId,
            out byte[] canonicalBytes,
            out byte[] sha256)
        {
            canonicalBytes = null;
            sha256 = null;
            if (GetConvergence(peer, requestId) != BaselineConvergence.Converged ||
                !TryFindEntry(peer, requestId, out Entry entry))
            {
                return false;
            }

            for (int index = 0; index < entry.Lanes.Length; index++)
            {
                if (!entry.Lanes[index].Optional &&
                    Array.IndexOf(BaselineConvergenceSummary.Lanes, entry.Lanes[index].Kind) < 0)
                {
                    return false;
                }
            }

            int listed = BaselineConvergenceSummary.Lanes.Length;
            var statuses = new byte[listed];
            var sequences = new ulong[listed];
            var digests = new byte[listed][];
            for (int index = 0; index < listed; index++)
            {
                Lane slot = FindLane(entry, BaselineConvergenceSummary.Lanes[index]);
                if (slot == null || slot.Optional)
                {
                    statuses[index] = BaselineConvergencePolicy.SummaryNotRequired;
                }
                else if (slot.State == BaselineLaneState.Applied)
                {
                    statuses[index] = BaselineConvergencePolicy.SummaryApplied;
                    sequences[index] = slot.Sequence;
                    digests[index] = slot.Digest;
                }
                else if (slot.State == BaselineLaneState.NotApplicable && slot.AllowsNotApplicable)
                {
                    statuses[index] = BaselineConvergencePolicy.SummaryNotApplicable;
                }
                else
                {
                    return false;
                }
            }

            if (!BaselineConvergenceSummary.TryWrite(
                    entry.Lobby, entry.Host, entry.Epoch, entry.Actor, entry.RequestId,
                    statuses, sequences, digests, out byte[] bytes))
            {
                return false;
            }

            byte[] hash;
            try
            {
                using (SHA256 sha = SHA256.Create())
                    hash = sha.ComputeHash(bytes);
            }
            catch (Exception)
            {
                // A hash provider failure must not publish an unverifiable summary.
                return false;
            }

            if (!BaselineConvergencePolicy.IsValidDigest(hash))
                return false;

            canonicalBytes = bytes;
            sha256 = hash;
            return true;
        }

        /// <summary>
        /// Compare a receiver's final report with the host's own record. Nothing
        /// in the report is trusted for anything but this comparison: it is parsed
        /// strictly, must name this exact request, and is judged lane by lane
        /// against the offers the host applied. Only a converged request is
        /// compared; a lane retired or failed since the host announced its
        /// summary makes the report describe nothing current.
        ///
        /// <see cref="BaselineReportVerdict.Agreed"/> means the bytes are the
        /// host's own canonical summary. <see cref="BaselineReportVerdict.Diverged"/>
        /// lists, in ascending lane order, every required lane the report lacks or
        /// gives another sequence or digest for; the first
        /// <paramref name="divergedLanes"/> length of them are written there and
        /// <paramref name="divergedCount"/> is the exact number. A report that
        /// names a lane the host does not require, an optional lane included, is
        /// malformed. This records nothing: retiring a lane is
        /// <see cref="RecordDiverged"/>.
        /// </summary>
        public BaselineReportVerdict VerifyReport(
            ulong peer,
            ulong requestId,
            byte[] reportedBytes,
            byte[] divergedLanes,
            out int divergedCount)
        {
            divergedCount = 0;
            if (!TryFindEntry(peer, requestId, out Entry entry))
                return BaselineReportVerdict.Refused;
            if (GetConvergence(peer, requestId) != BaselineConvergence.Converged)
                return BaselineReportVerdict.NotConverged;

            if (!BaselineConvergenceSummary.TryParse(
                    reportedBytes,
                    out ulong lobby, out ulong host, out ulong epoch, out ulong actor, out ulong request,
                    out byte[] statuses, out ulong[] sequences, out byte[][] digests) ||
                lobby != entry.Lobby || host != entry.Host || epoch != entry.Epoch ||
                actor != entry.Actor || request != entry.RequestId)
            {
                return BaselineReportVerdict.Malformed;
            }

            int diverged = 0;
            for (int index = 0; index < BaselineConvergenceSummary.Lanes.Length; index++)
            {
                byte kind = BaselineConvergenceSummary.Lanes[index];
                Lane slot = FindLane(entry, kind);
                bool required = slot != null && !slot.Optional;
                if (!required)
                {
                    // A report that names a lane the host does not require is malformed.
                    if (statuses[index] != BaselineConvergencePolicy.SummaryNotRequired)
                        return BaselineReportVerdict.Malformed;
                    continue;
                }

                bool same = slot.State == BaselineLaneState.Applied
                    ? statuses[index] == BaselineConvergencePolicy.SummaryApplied &&
                        sequences[index] == slot.Sequence &&
                        BaselineConvergencePolicy.DigestsMatch(slot.Digest, digests[index])
                    : statuses[index] == BaselineConvergencePolicy.SummaryNotApplicable;
                if (same)
                    continue;
                if (divergedLanes != null && diverged < divergedLanes.Length)
                    divergedLanes[diverged] = kind;
                diverged++;
            }

            divergedCount = diverged;
            return diverged == 0 ? BaselineReportVerdict.Agreed : BaselineReportVerdict.Diverged;
        }

        /// <summary>
        /// Fail a required lane that has no offer once <see cref="BaselineConvergencePolicy.UnofferedLaneAfterSeconds"/>
        /// has passed since the request began. Returns <see cref="BaselineStallAction.Fail"/> once; a lane that has
        /// an offer, an optional lane, and a lane that already failed are not judged here.
        /// </summary>
        public BaselineStallAction EvaluateUnoffered(ulong peer, byte lane, float now, out BaselineFailureReason reason)
        {
            reason = BaselineFailureReason.None;
            if (!peers.TryGetValue(peer, out Entry entry) || !BaselineConvergencePolicy.IsFiniteSeconds(now) ||
                float.IsNaN(entry.BegunAt) || now < entry.BegunAt)
            {
                return BaselineStallAction.None;
            }

            Lane slot = FindLane(entry, lane);
            if (slot == null || slot.Optional || slot.State != BaselineLaneState.NotOffered ||
                now - entry.BegunAt < BaselineConvergencePolicy.UnofferedLaneAfterSeconds)
            {
                return BaselineStallAction.None;
            }

            Latch(slot, BaselineFailureReason.NeverOffered, true);
            reason = BaselineFailureReason.NeverOffered;
            return BaselineStallAction.Fail;
        }

        /// <summary>
        /// Make an optional not-applicable-capable lane required, because the host has offered its
        /// snapshot in this request. Only while the request is still pending: once it has converged,
        /// its lanes are fixed and the convergence it announced stands. True when the lane was promoted.
        /// </summary>
        public bool TryRequireOfferedLane(ulong peer, ulong requestId, byte lane)
        {
            if (!TryFindEntry(peer, requestId, out Entry entry)) return false;
            Lane slot = FindLane(entry, lane);
            if (slot == null || !slot.Optional || !slot.AllowsNotApplicable ||
                slot.State == BaselineLaneState.Failed ||
                GetConvergence(peer, requestId) != BaselineConvergence.Pending)
            {
                return false;
            }

            slot.Optional = false;
            return true;
        }

        /// <summary>Drop one peer's request (it left, or its admission ended).</summary>
        public void Forget(ulong peer)
        {
            if (peer != 0UL)
                peers.Remove(peer);
        }

        /// <summary>Drop every request (session teardown).</summary>
        public void Clear() => peers.Clear();

        private bool TryFindEntry(ulong peer, ulong requestId, out Entry entry)
        {
            if (peer != 0UL && requestId != 0UL && peers.TryGetValue(peer, out entry) &&
                entry.RequestId == requestId)
            {
                return true;
            }

            entry = null;
            return false;
        }

        private bool TryFindLane(ulong peer, ulong requestId, byte lane, out Lane slot)
        {
            slot = TryFindEntry(peer, requestId, out Entry entry) ? FindLane(entry, lane) : null;
            return slot != null;
        }

        private static Lane FindLane(Entry entry, byte lane)
        {
            // Zero is never a required lane, and the list is at most MaxLanes long.
            for (int index = 0; index < entry.Lanes.Length; index++)
            {
                if (entry.Lanes[index].Kind == lane)
                    return entry.Lanes[index];
            }

            return null;
        }

        private static bool HasExactlyLanes(Entry entry, Lane[] sortedCandidates)
        {
            if (entry.Lanes.Length != sortedCandidates.Length)
                return false;

            for (int index = 0; index < sortedCandidates.Length; index++)
            {
                Lane have = entry.Lanes[index];
                Lane want = sortedCandidates[index];
                if (have.Kind != want.Kind || have.Optional != want.Optional ||
                    have.StallAfterSeconds != want.StallAfterSeconds)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesOutstandingOffer(Lane slot, ulong revision, byte[] digest)
        {
            // The digest comparison runs in full before the revision is consulted.
            bool sameDigest = BaselineConvergencePolicy.DigestsMatch(slot.Digest, digest);
            return slot.State == BaselineLaneState.Offered &&
                slot.LastOfferedRevision == revision && sameDigest;
        }

        private static void Retire(Lane slot)
        {
            slot.State = BaselineLaneState.NotOffered;
            slot.Digest = null;
            slot.EvidenceAt = float.NaN;
            slot.ObservedAt = float.NaN;
        }

        private static void Latch(Lane slot, BaselineFailureReason reason, bool reported)
        {
            slot.State = BaselineLaneState.Failed;
            slot.Digest = null;
            slot.EvidenceAt = float.NaN;
            slot.ObservedAt = float.NaN;
            slot.FailureReason = reason;
            slot.FailureReported = reported;
        }
    }
}
