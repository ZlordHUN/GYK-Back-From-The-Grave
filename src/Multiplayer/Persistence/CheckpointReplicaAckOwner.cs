using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointReplicaAckOwnerFailure
    {
        None,
        InvalidInput,
        OwnerRevoked,
        /// <summary>No live frozen roster of this owner names the reference.</summary>
        NotTracked,
        /// <summary>The report named a different peer than the authenticated one.</summary>
        PeerMismatch,
        NotRequiredPeer,
        SessionMismatch,
        /// <summary>The reopened container digest is not the frozen package digest.</summary>
        PackageMismatch,
        /// <summary>The frozen roster refused the evidence; see the store failure.</summary>
        RosterRefused,
        RetryLimitReached,
        StorageBusy,
        StorageFailure
    }

    /// <summary>
    /// The host-side owner of the replica ACKs of the checkpoints this host froze:
    /// a bounded, in-memory registry that is the only way an installed-replica
    /// report becomes a durable acknowledgement. The durable roster and the peer
    /// records stay the truth; the owner holds no durable state of its own and
    /// never a live capability on disk.
    /// <para>
    /// Lifecycle: an entry is created when a roster is frozen, survives later head
    /// advances and selected-campaign changes (a late peer may still acknowledge the
    /// revision it was offered) and leaves memory when its revision is retired, when
    /// the bound evicts it (completed rosters first, then the oldest), when its
    /// session is no longer current, or when the owner is revoked. Retiring never
    /// deletes the durable roster or any peer record; those are retention's.
    /// </para>
    /// <para>
    /// Acceptance validates before it mutates, and a report only ever touches its
    /// own peer: the authenticated peer must be the reporting peer and a member of
    /// the frozen roster, the ACK session GUID must be the frozen one, and the
    /// reopened container digest must be the frozen package digest. A report never
    /// moves the campaign head, a character, readiness or playable ownership.
    /// </para>
    /// <para>
    /// A transport may also record a required peer as failed (it left, refused,
    /// cancelled or timed out) for the checkpoints it never acknowledged, charge a
    /// report frame against a per-peer window before any heavier work, and retire
    /// every entry of a session that ended. A failed peer that later reports an exact
    /// acknowledgement is recovered by the store's own precedence.
    /// </para>
    /// </summary>
    internal sealed class CheckpointReplicaAckOwner
    {
        internal const int MaximumTrackedRevisions = 8;
        internal const int MaximumStoreAttemptsPerPeer = 4;

        // A timeout pass writes at most this many peer records; the rest wait
        // for the next pump so one old roster cannot hitch the host frame.
        private const int MaximumExpiredPeersPerRun = 8;

#if CHECKPOINT_DURABILITY_TEST_SEAM
        internal static Action<string> StageCallbackForTest;
        private static void StageForTest(string stage) => StageCallbackForTest?.Invoke(stage);
#else
        private static void StageForTest(string stage) { }
#endif

        private sealed class Entry
        {
            internal CheckpointReplicaAckOfferContext Offer;
            internal string StoreRoot;
            internal CheckpointReplicaAckRoster Roster;
            internal Func<bool> SessionCurrent;
            internal double FrozenAtSeconds;
            internal long Sequence;
            // The session binding the roster was frozen under, when the caller gave one.
            internal object SessionKey;
            // One counter per roster entry, in roster order.
            internal int[] StoreAttempts;
            // The report frame window of each roster entry, in roster order.
            internal float[] ReportWindowStart;
            internal int[] ReportWindowCount;
        }

        /// <summary>
        /// An immutable, bounded operation minted by this exact owner for one
        /// transport failure. It retains only the frozen entry incarnations that
        /// were pending when the failure was queued (at most the owner's eight live
        /// entries); it never resolves a revision against a later owner state.
        /// </summary>
        internal sealed class FailureOperation
        {
            private readonly CheckpointReplicaAckOwner owner;
            private readonly object sessionKey;
            private readonly CampaignRevisionReference referenceOrNull;
            private readonly ulong peerSteamId;
            private readonly byte reason;
            private readonly object[] targets;

            internal FailureOperation(CheckpointReplicaAckOwner owner, object sessionKey,
                CampaignRevisionReference referenceOrNull, ulong peerSteamId, byte reason,
                object[] targets)
            {
                if (owner == null || peerSteamId == 0UL || reason == 0 || targets == null ||
                    targets.Length == 0 || targets.Length > MaximumTrackedRevisions)
                    throw new ArgumentException("A failure operation needs bounded owner targets.");
                this.owner = owner;
                this.sessionKey = sessionKey;
                this.referenceOrNull = referenceOrNull;
                this.peerSteamId = peerSteamId;
                this.reason = reason;
                this.targets = (object[])targets.Clone();
            }

            internal object SessionKey => sessionKey;
            internal CampaignRevisionReference ReferenceOrNull => referenceOrNull;
            internal ulong PeerSteamId => peerSteamId;
            internal byte Reason => reason;
            internal int TargetCount => targets.Length;
            internal object GetTarget(int index) => targets[index];

            internal bool IsOwnedBy(CheckpointReplicaAckOwner candidate) =>
                ReferenceEquals(owner, candidate);
        }

        private static readonly Stopwatch AgeClock = Stopwatch.StartNew();
        private readonly object gate = new object();
        private readonly List<Entry> entries = new List<Entry>();
        private readonly Func<double> clock;
        private long sequence;
        private bool revoked;

        internal CheckpointReplicaAckOwner() : this(null) { }

        /// <summary>Test seam for the timeout age; production uses a process stopwatch.</summary>
        internal CheckpointReplicaAckOwner(Func<double> clock)
        {
            this.clock = clock ?? (() => AgeClock.Elapsed.TotalSeconds);
        }

        private double SafeNow()
        {
            try { return clock(); }
            catch (Exception) { return 0.0; }
        }

        internal int Count
        {
            get { lock (gate) { PurgeStaleUnderGate(); return entries.Count; } }
        }

        internal bool IsRevoked
        {
            get { lock (gate) return revoked; }
        }

        /// <summary>
        /// Freezes the pending roster of a just-committed head and tracks it. The
        /// outcome says whether anything was frozen; only <c>Frozen</c> creates an
        /// entry, and a refused or remote-peer-free freeze changes nothing here.
        /// </summary>
        internal CheckpointReplicaAckFreezeOutcome TryFreezeAndTrack(string storeRoot,
            CampaignRevisionReference committed, ulong hostSteamId,
            IReadOnlyList<ulong> sessionRoster, Func<bool> sessionCurrent,
            ICheckpointPublicationFiles files, Func<Guid> newSessionId,
            out CheckpointReplicaAckFailure failure)
            => TryFreezeAndTrack(storeRoot, committed, hostSteamId, sessionRoster, null,
                sessionCurrent, files, newSessionId, out failure);

        /// <summary>
        /// As above, binding the entry to the session it was frozen under, so that
        /// <see cref="RetireSession"/> can end every entry of that session at once.
        /// </summary>
        internal CheckpointReplicaAckFreezeOutcome TryFreezeAndTrack(string storeRoot,
            CampaignRevisionReference committed, ulong hostSteamId,
            IReadOnlyList<ulong> sessionRoster, object sessionKey, Func<bool> sessionCurrent,
            ICheckpointPublicationFiles files, Func<Guid> newSessionId,
            out CheckpointReplicaAckFailure failure)
        {
            failure = CheckpointReplicaAckFailure.InvalidInput;
            lock (gate)
            {
                if (revoked)
                {
                    failure = CheckpointReplicaAckFailure.None;
                    return CheckpointReplicaAckFreezeOutcome.SessionNotCurrent;
                }
            }
            CheckpointReplicaAckFreezeOutcome outcome = CheckpointReplicaAckFreeze.TryFreeze(
                storeRoot, committed, hostSteamId, sessionRoster, newSessionId,
                sessionCurrent, files, out CheckpointReplicaAckFrozen frozen, out failure);
            if (outcome != CheckpointReplicaAckFreezeOutcome.Frozen || frozen == null)
                return outcome;
            lock (gate)
            {
                if (revoked)
                {
                    failure = CheckpointReplicaAckFailure.None;
                    return CheckpointReplicaAckFreezeOutcome.SessionNotCurrent;
                }
                PurgeStaleUnderGate();
                RemoveUnderGate(committed);
                while (entries.Count >= MaximumTrackedRevisions)
                    entries.Remove(PickVictimUnderGate());
                entries.Add(new Entry
                {
                    Offer = frozen.Offer,
                    StoreRoot = frozen.StoreRoot,
                    Roster = frozen.Roster,
                    SessionCurrent = sessionCurrent,
                    FrozenAtSeconds = SafeNow(),
                    Sequence = ++sequence,
                    SessionKey = sessionKey,
                    StoreAttempts = new int[frozen.Roster.Count],
                    ReportWindowStart = new float[frozen.Roster.Count],
                    ReportWindowCount = new int[frozen.Roster.Count]
                });
            }
            return outcome;
        }

        /// <summary>
        /// Adopts a durable roster that was frozen by an earlier process. The
        /// restarted host has no live entry, so a late or resumed receiver would
        /// otherwise be answered NotTracked and its report could never reach the
        /// durable peer records. The durable roster is the truth: its ACK session
        /// GUID, package digest and transfer digest become the live offer, and the
        /// current host session supplies only the lifetime fence.
        /// <para>
        /// <paramref name="sessionCurrent"/> is called from the checkpoint worker
        /// when a report is applied or the entry is purged, so it must be
        /// thread-safe and must not read Unity or Steam main-thread state.
        /// </para>
        /// <para>
        /// A roster with no pending and no failed peer has nothing left to receive
        /// and is not tracked. An existing live entry for the same reference is
        /// reused only when its offer is exactly the durable one; a different live
        /// freeze is never replaced. <paramref name="adopted"/> is false for an exact
        /// no-op and true only when this call added the entry.
        /// </para>
        /// </summary>
        internal bool TryAdoptDurableRoster(string storeRoot,
            CampaignRevisionReference reference, Func<bool> sessionCurrent,
            object sessionKey, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckFailure failure, out bool adopted)
        {
            adopted = false;
            failure = CheckpointReplicaAckFailure.InvalidInput;
            if (string.IsNullOrEmpty(storeRoot) || reference == null ||
                sessionCurrent == null || sessionKey == null || files == null)
                return false;
            try { if (!sessionCurrent()) return false; }
            catch (Exception) { return false; }
            if (!CheckpointReplicaAckStore.TryRead(storeRoot, reference, files,
                    out CheckpointReplicaAckRoster roster, out failure) ||
                roster == null || roster.Count == 0) return false;
            if (!CheckpointReplicaAckOfferContext.TryCreate(reference, roster.SessionId,
                    roster.GetPackageDigest(), roster.GetTransferDigest(),
                    out CheckpointReplicaAckOfferContext offer))
            {
                failure = CheckpointReplicaAckFailure.InvalidRoster;
                return false;
            }
            if (roster.PendingCount == 0 && roster.FailedCount == 0)
            {
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }

            lock (gate)
            {
                if (revoked)
                {
                    failure = CheckpointReplicaAckFailure.StorageFailure;
                    return false;
                }
                PurgeStaleUnderGate();
                Entry existing = FindUnderGate(reference);
                if (existing != null)
                {
                    bool exact = string.Equals(existing.StoreRoot, storeRoot,
                            StringComparison.Ordinal) &&
                        existing.Offer.Matches(offer);
                    failure = exact
                        ? CheckpointReplicaAckFailure.None
                        : CheckpointReplicaAckFailure.RosterMismatch;
                    return exact;
                }
                while (entries.Count >= MaximumTrackedRevisions)
                    entries.Remove(PickVictimUnderGate());
                entries.Add(new Entry
                {
                    Offer = offer,
                    StoreRoot = storeRoot,
                    Roster = roster,
                    SessionCurrent = sessionCurrent,
                    FrozenAtSeconds = SafeNow(),
                    Sequence = ++sequence,
                    SessionKey = sessionKey,
                    StoreAttempts = new int[roster.Count],
                    ReportWindowStart = new float[roster.Count],
                    ReportWindowCount = new int[roster.Count]
                });
                adopted = true;
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }
        }

        /// <summary>The context a later offer carries for one live revision.</summary>
        internal bool TryGetOffer(CampaignRevisionReference reference,
            out CheckpointReplicaAckOfferContext offer)
        {
            offer = null;
            if (reference == null) return false;
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                Entry entry = FindUnderGate(reference);
                if (entry == null) return false;
                offer = entry.Offer;
                return true;
            }
        }

        /// <summary>
        /// The context a later offer carries to one required peer. A revision that is
        /// not tracked, or a peer the frozen roster does not name, gets none: the
        /// session GUID is only handed to the peers that may report with it.
        /// </summary>
        internal bool TryGetOfferForPeer(CampaignRevisionReference reference,
            ulong peerSteamId, out CheckpointReplicaAckOfferContext offer)
        {
            offer = null;
            if (reference == null || peerSteamId == 0UL) return false;
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                Entry entry = FindUnderGate(reference);
                if (entry == null || SlotOf(entry, peerSteamId) < 0) return false;
                offer = entry.Offer;
                return true;
            }
        }

        /// <summary>
        /// The session binding a live entry was frozen under, for a transport that
        /// must see the report arrive under that exact session.
        /// </summary>
        internal bool TryGetSessionKey(CampaignRevisionReference reference, out object sessionKey)
        {
            sessionKey = null;
            if (reference == null) return false;
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                Entry entry = FindUnderGate(reference);
                if (entry == null) return false;
                sessionKey = entry.SessionKey;
                return true;
            }
        }

        /// <summary>
        /// Charges one report frame of a required peer against its window for one
        /// live revision, before any heavier work. A revision that is not tracked and
        /// a sender the frozen roster does not name are refused and allocate nothing;
        /// the window is per roster entry, so it cannot grow with the senders.
        /// </summary>
        internal bool TryChargeReport(ulong authenticatedPeerSteamId,
            CampaignRevisionReference reference, float nowSeconds, int maximumFrames,
            float windowSeconds)
        {
            if (authenticatedPeerSteamId == 0UL || reference == null || maximumFrames <= 0 ||
                !(windowSeconds > 0f)) return false;
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                Entry entry = FindUnderGate(reference);
                if (entry == null) return false;
                int slot = SlotOf(entry, authenticatedPeerSteamId);
                if (slot < 0) return false;
                // A clock that went backwards opens a fresh window instead of stalling one.
                if (entry.ReportWindowCount[slot] == 0 ||
                    nowSeconds < entry.ReportWindowStart[slot] ||
                    nowSeconds - entry.ReportWindowStart[slot] >= windowSeconds)
                {
                    entry.ReportWindowStart[slot] = nowSeconds;
                    entry.ReportWindowCount[slot] = 0;
                }
                if (entry.ReportWindowCount[slot] >= maximumFrames) return false;
                entry.ReportWindowCount[slot]++;
                return true;
            }
        }

        /// <summary>The live roster's counts for one revision; false when it is not tracked.</summary>
        internal bool TryGetProgress(CampaignRevisionReference reference, out int pending,
            out int acknowledged, out int failed)
        {
            pending = acknowledged = failed = 0;
            if (reference == null) return false;
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                Entry entry = FindUnderGate(reference);
                if (entry == null) return false;
                pending = entry.Roster.PendingCount;
                acknowledged = entry.Roster.AcknowledgedCount;
                failed = entry.Roster.FailedCount;
                return true;
            }
        }

        /// <summary>
        /// Records one required peer as failed with a bounded reason, for the live
        /// revisions that still wait for it: every revision when
        /// <paramref name="referenceOrNull"/> is null, otherwise that one. A peer that
        /// already acknowledged or already failed keeps its record, a store write
        /// counts against the peer's attempts, and a refused or busy write changes
        /// nothing. Returns how many revisions recorded the failure.
        /// </summary>
        internal int TryMarkFailed(ulong peerSteamId, CampaignRevisionReference referenceOrNull,
            byte reason, ICheckpointPublicationFiles files)
        {
            if (files == null || !TryCaptureFailureOperation(peerSteamId,
                    referenceOrNull, reason, null, out FailureOperation operation)) return 0;
            return TryMarkFailed(operation, files);
        }

        /// <summary>
        /// Captures the exact current pending entry incarnations for a failure that
        /// will be processed later. A non-null session key scopes the operation to
        /// that exact frozen host session; null is reserved for synchronous legacy
        /// callers that have no session binding.
        /// </summary>
        internal bool TryCaptureFailureOperation(ulong peerSteamId,
            CampaignRevisionReference referenceOrNull, byte reason, object sessionKey,
            out FailureOperation operation)
        {
            operation = null;
            if (peerSteamId == 0UL || reason == 0) return false;
            var targets = new List<Entry>(MaximumTrackedRevisions);
            lock (gate)
            {
                if (revoked) return false;
                PurgeStaleUnderGate();
                for (int i = 0; i < entries.Count; i++)
                {
                    Entry entry = entries[i];
                    if (sessionKey != null && !ReferenceEquals(entry.SessionKey, sessionKey))
                        continue;
                    if (referenceOrNull != null &&
                        !entry.Offer.Reference.Equals(referenceOrNull)) continue;
                    int slot = SlotOf(entry, peerSteamId);
                    if (slot < 0 || entry.Roster.GetEntry(slot).State !=
                            CheckpointReplicaAckState.Pending) continue;
                    if (entry.StoreAttempts[slot] >= MaximumStoreAttemptsPerPeer) continue;
                    targets.Add(entry);
                }
                if (targets.Count == 0) return false;
                operation = new FailureOperation(this, sessionKey, referenceOrNull,
                    peerSteamId, reason, targets.ToArray());
            }
            return true;
        }

        /// <summary>
        /// Applies a previously captured failure only to its exact still-current
        /// entry incarnations. The owner/session/entry and pending-peer evidence are
        /// rechecked before each store operation and again at the store's durable
        /// install boundary.
        /// </summary>
        internal int TryMarkFailed(FailureOperation operation,
            ICheckpointPublicationFiles files)
        {
            if (operation == null || files == null || !operation.IsOwnedBy(this)) return 0;
            int marked = 0;
            for (int targetIndex = 0; targetIndex < operation.TargetCount; targetIndex++)
            {
                Entry entry = operation.GetTarget(targetIndex) as Entry;
                if (entry == null) continue;
                int slot;
                lock (gate)
                {
                    if (!TryGetCurrentFailureSlotUnderGate(operation, entry, out slot) ||
                        entry.StoreAttempts[slot] >= MaximumStoreAttemptsPerPeer) continue;
                    // Only a worker item that actually reaches this entry consumes
                    // one of its bounded durable-store attempts.
                    entry.StoreAttempts[slot]++;
                }

                if (!RunStoreAction(entry, "fail",
                        (out CheckpointReplicaAckRoster written,
                         out CheckpointReplicaAckFailure innerFailure) =>
                            CheckpointReplicaAckStore.TryMarkFailed(entry.StoreRoot,
                                entry.Offer.Reference, operation.PeerSteamId,
                                operation.Reason, files,
                                () => IsCurrentFailureTarget(operation, entry),
                                out written, out innerFailure),
                        () => IsCurrentFailureTarget(operation, entry),
                        out CheckpointReplicaAckRoster updated,
                        out CheckpointReplicaAckOwnerFailure ownerFailure,
                        out CheckpointReplicaAckFailure storeFailure))
                {
                    // A held lease is transient contention, not a failed durable
                    // attempt. Do not let four busy pumps exhaust the peer's retry
                    // budget and permanently prevent the timeout/failure record.
                    if (ownerFailure == CheckpointReplicaAckOwnerFailure.StorageBusy)
                    {
                        lock (gate)
                        {
                            int currentSlot = SlotOf(entry, operation.PeerSteamId);
                            if (currentSlot >= 0 && entry.StoreAttempts[currentSlot] > 0)
                                entry.StoreAttempts[currentSlot]--;
                        }
                    }
                    continue;
                }
                AdvanceRoster(entry, updated);
                marked++;
            }
            return marked;
        }

        /// <summary>
        /// Records the required peers of rosters older than
        /// <paramref name="timeoutSeconds"/> as failed, so a peer that neither
        /// reports nor leaves cannot keep a roster pending forever. Each peer is
        /// captured as its exact entry incarnation before any store write, and the
        /// existing failure path revalidates that incarnation under the store
        /// leases. A peer that reports later still recovers the failure.
        /// </summary>
        internal int TryExpirePending(double timeoutSeconds, byte reason,
            ICheckpointPublicationFiles files)
        {
            if (files == null || timeoutSeconds <= 0.0 || reason == 0) return 0;
            double now = SafeNow();
            var operations = new List<FailureOperation>();
            lock (gate)
            {
                if (revoked) return 0;
                PurgeStaleUnderGate();
                for (int i = 0; i < entries.Count; i++)
                {
                    if (operations.Count >= MaximumExpiredPeersPerRun) break;
                    Entry entry = entries[i];
                    if (now < entry.FrozenAtSeconds ||
                        now - entry.FrozenAtSeconds < timeoutSeconds) continue;
                    for (int slot = 0; slot < entry.Roster.Count; slot++)
                    {
                        if (operations.Count >= MaximumExpiredPeersPerRun) break;
                        CheckpointReplicaAckEntry peer = entry.Roster.GetEntry(slot);
                        if (peer == null ||
                            peer.State != CheckpointReplicaAckState.Pending ||
                            entry.StoreAttempts[slot] >= MaximumStoreAttemptsPerPeer)
                            continue;
                        operations.Add(new FailureOperation(this, entry.SessionKey,
                            entry.Offer.Reference, peer.SteamId, reason,
                            new object[] { entry }));
                    }
                }
            }
            int marked = 0;
            for (int i = 0; i < operations.Count; i++)
                marked += TryMarkFailed(operations[i], files);
            return marked;
        }

        private bool IsCurrentFailureTarget(FailureOperation operation, Entry entry)
        {
            lock (gate)
            {
                if (revoked || operation == null || !operation.IsOwnedBy(this) ||
                    operation.SessionKey != null &&
                        !ReferenceEquals(entry.SessionKey, operation.SessionKey) ||
                    operation.ReferenceOrNull != null &&
                    !entry.Offer.Reference.Equals(operation.ReferenceOrNull)) return false;
                PurgeStaleUnderGate();
                return TryGetCurrentFailureSlotUnderGate(operation, entry, out int slot) &&
                    entry.Roster.GetEntry(slot).State == CheckpointReplicaAckState.Pending &&
                    entry.StoreAttempts[slot] > 0;
            }
        }

        private bool TryGetCurrentFailureSlotUnderGate(FailureOperation operation,
            Entry entry, out int slot)
        {
            slot = -1;
            if (revoked || operation == null || entry == null ||
                !operation.IsOwnedBy(this)) return false;
            PurgeStaleUnderGate();
            if (!ContainsExactTarget(operation, entry) || !entries.Contains(entry) ||
                operation.SessionKey != null &&
                    !ReferenceEquals(entry.SessionKey, operation.SessionKey) ||
                operation.ReferenceOrNull != null &&
                    !entry.Offer.Reference.Equals(operation.ReferenceOrNull)) return false;
            slot = SlotOf(entry, operation.PeerSteamId);
            return slot >= 0 && entry.Roster.GetEntry(slot).State ==
                CheckpointReplicaAckState.Pending;
        }

        private static bool ContainsExactTarget(FailureOperation operation, Entry entry)
        {
            if (operation == null) return false;
            for (int i = 0; i < operation.TargetCount; i++)
                if (ReferenceEquals(operation.GetTarget(i), entry)) return true;
            return false;
        }

        /// <summary>
        /// Records one peer's installed-replica report. <paramref name="authenticatedPeerSteamId"/>
        /// must come from the authenticated transport peer, never from the report.
        /// An exact repeat of an already recorded report succeeds without touching
        /// storage; a different report for a recorded peer is refused.
        /// </summary>
        internal bool TryAccept(ulong authenticatedPeerSteamId,
            CheckpointReplicaAckEvidence evidence, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckOwnerFailure failure,
            out CheckpointReplicaAckFailure storeFailure)
        {
            storeFailure = CheckpointReplicaAckFailure.None;
            failure = CheckpointReplicaAckOwnerFailure.InvalidInput;
            if (authenticatedPeerSteamId == 0UL || evidence == null ||
                evidence.Reference == null || files == null) return false;
            Entry entry;
            lock (gate)
            {
                failure = CheckpointReplicaAckOwnerFailure.OwnerRevoked;
                if (revoked) return false;
                PurgeStaleUnderGate();
                failure = CheckpointReplicaAckOwnerFailure.PeerMismatch;
                if (evidence.SteamId != authenticatedPeerSteamId) return false;
                failure = CheckpointReplicaAckOwnerFailure.NotTracked;
                entry = FindUnderGate(evidence.Reference);
                if (entry == null) return false;
                failure = CheckpointReplicaAckOwnerFailure.NotRequiredPeer;
                if (!entry.Roster.TryGetEntry(authenticatedPeerSteamId, out _)) return false;
                failure = CheckpointReplicaAckOwnerFailure.SessionMismatch;
                if (evidence.SessionId != entry.Offer.SessionId) return false;
                failure = CheckpointReplicaAckOwnerFailure.PackageMismatch;
                if (!CheckpointReplicaAckIdentity.DigestsEqual(
                        evidence.GetInstalledContainerDigest(), entry.Offer.GetPackageDigest()))
                    return false;

                // The frozen roster decides before any storage is touched: a
                // conflicting or mismatched report never reaches disk, and an exact
                // repeat of a recorded one is already durable.
                failure = CheckpointReplicaAckOwnerFailure.RosterRefused;
                if (!entry.Roster.TryAcknowledge(evidence, out _, out storeFailure,
                        out bool changed)) return false;
                if (!changed)
                {
                    failure = CheckpointReplicaAckOwnerFailure.None;
                    return true;
                }

                failure = CheckpointReplicaAckOwnerFailure.RetryLimitReached;
                int slot = SlotOf(entry, authenticatedPeerSteamId);
                if (slot < 0) return false;
                if (entry.StoreAttempts[slot] >= MaximumStoreAttemptsPerPeer) return false;
                entry.StoreAttempts[slot]++;
            }

            // The write holds the catalog and store leases, not the gate: a caller on
            // another thread (the transport) is never made to wait for this disk work.
            if (!RunStoreAction(entry, "accept",
                    (out CheckpointReplicaAckRoster written,
                     out CheckpointReplicaAckFailure innerFailure) =>
                        CheckpointReplicaAckStore.TryAcknowledge(entry.StoreRoot, evidence,
                            files, out written, out innerFailure),
                    null,
                    out CheckpointReplicaAckRoster updated, out failure, out storeFailure))
            {
                // A held lease is transient contention, not a failed durable
                // attempt. Do not let busy reports exhaust the peer's retry budget
                // and permanently prevent the acknowledgement; the failure path
                // refunds the same attempt for the same reason.
                if (failure == CheckpointReplicaAckOwnerFailure.StorageBusy)
                {
                    lock (gate)
                    {
                        int currentSlot = SlotOf(entry, authenticatedPeerSteamId);
                        if (currentSlot >= 0 && entry.StoreAttempts[currentSlot] > 0)
                            entry.StoreAttempts[currentSlot]--;
                    }
                }
                return false;
            }
            AdvanceRoster(entry, updated);
            failure = CheckpointReplicaAckOwnerFailure.None;
            storeFailure = CheckpointReplicaAckFailure.None;
            return true;
        }

        /// <summary>
        /// Drops one revision's live entry. The durable roster and every peer
        /// record stay where they are.
        /// </summary>
        internal bool Retire(CampaignRevisionReference reference)
        {
            if (reference == null) return false;
            lock (gate) return RemoveUnderGate(reference);
        }

        /// <summary>
        /// Drops every live entry of a campaign older than the first revision its
        /// retention still keeps, so an owner entry never outlives its revision.
        /// </summary>
        internal int RetireCampaignBelow(Guid campaignId, ulong firstRetainedRevision)
        {
            if (campaignId == Guid.Empty) return 0;
            lock (gate)
            {
                int removed = 0;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    CampaignRevisionReference reference = entries[i].Offer.Reference;
                    if (reference.CampaignId != campaignId ||
                        reference.Revision >= firstRetainedRevision) continue;
                    entries.RemoveAt(i);
                    removed++;
                }
                return removed;
            }
        }

        /// <summary>
        /// Drops every live entry frozen under one session binding. A later report for
        /// any of them is not tracked. Durable rosters and records are untouched.
        /// </summary>
        internal int RetireSession(object sessionKey)
        {
            if (sessionKey == null) return 0;
            lock (gate)
            {
                int removed = 0;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(entries[i].SessionKey, sessionKey)) continue;
                    entries.RemoveAt(i);
                    removed++;
                }
                return removed;
            }
        }

        /// <summary>
        /// Session, host or owner replacement: no queued report can be accepted
        /// afterwards. Durable rosters and records are untouched.
        /// </summary>
        internal void Revoke()
        {
            lock (gate)
            {
                revoked = true;
                entries.Clear();
            }
        }

        private delegate bool StoreAction(out CheckpointReplicaAckRoster updated,
            out CheckpointReplicaAckFailure storeFailure);

        // The one durable write path of an entry: the catalog lease first, the store
        // lease inside it, then the action. It touches only the entry's immutable store
        // root and the store, never the owner's gate; the roster it returns is what the
        // store read back after the write.
        private bool RunStoreAction(Entry entry, string stage, StoreAction action,
            Func<bool> beforeAction,
            out CheckpointReplicaAckRoster updated,
            out CheckpointReplicaAckOwnerFailure failure,
            out CheckpointReplicaAckFailure storeFailure)
        {
            updated = null;
            failure = CheckpointReplicaAckOwnerFailure.StorageFailure;
            storeFailure = CheckpointReplicaAckFailure.StorageFailure;
            try
            {
                CheckpointPublicationLease catalogLease = null;
                if (CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        entry.StoreRoot, out string catalogRoot))
                {
                    if (!CheckpointPublicationLease.TryAcquireExisting(catalogRoot,
                            out catalogLease, out _))
                    {
                        failure = CheckpointReplicaAckOwnerFailure.StorageBusy;
                        return false;
                    }
                }
                using (catalogLease)
                {
                    StageForTest(stage + " catalog lease held");
                    if (!CheckpointPublicationLease.TryAcquireExisting(entry.StoreRoot,
                            out CheckpointPublicationLease storeLease, out _))
                    {
                        failure = CheckpointReplicaAckOwnerFailure.StorageBusy;
                        return false;
                    }
                    using (storeLease)
                    {
                        StageForTest(stage + " store lease held");
                        if (beforeAction != null && !beforeAction())
                        {
                            failure = CheckpointReplicaAckOwnerFailure.NotTracked;
                            storeFailure = CheckpointReplicaAckFailure.None;
                            return false;
                        }
                        if (!action(out updated, out storeFailure) || updated == null)
                        {
                            updated = null;
                            failure = storeFailure == CheckpointReplicaAckFailure.StorageFailure
                                ? CheckpointReplicaAckOwnerFailure.StorageFailure
                                : CheckpointReplicaAckOwnerFailure.RosterRefused;
                            return false;
                        }
                        failure = CheckpointReplicaAckOwnerFailure.None;
                        storeFailure = CheckpointReplicaAckFailure.None;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                updated = null;
                failure = CheckpointReplicaAckOwnerFailure.StorageFailure;
                storeFailure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
        }

        // After a durable write the live roster is replaced by what the store read
        // back, but only while the entry is still live and never by an older roster:
        // a peer's state only moves pending, failed, acknowledged. An entry that left
        // memory during the write keeps its durable record and nothing more.
        private void AdvanceRoster(Entry entry, CheckpointReplicaAckRoster updated)
        {
            lock (gate)
            {
                if (revoked || updated == null || !entries.Contains(entry)) return;
                if (Rank(updated) >= Rank(entry.Roster)) entry.Roster = updated;
            }
        }

        private static int Rank(CheckpointReplicaAckRoster roster) =>
            2 * roster.AcknowledgedCount + roster.FailedCount;

        private static int SlotOf(Entry entry, ulong steamId)
        {
            for (int i = 0; i < entry.Roster.Count; i++)
                if (entry.Roster.GetEntry(i).SteamId == steamId) return i;
            return -1;
        }

        private Entry FindUnderGate(CampaignRevisionReference reference)
        {
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Offer.Reference.Equals(reference)) return entries[i];
            return null;
        }

        private bool RemoveUnderGate(CampaignRevisionReference reference)
        {
            Entry entry = FindUnderGate(reference);
            return entry != null && entries.Remove(entry);
        }

        // A completed roster has nothing left to receive, so it goes first; then the
        // oldest. Only memory is freed.
        private Entry PickVictimUnderGate()
        {
            Entry victim = null;
            for (int i = 0; i < entries.Count; i++)
            {
                Entry candidate = entries[i];
                bool better = victim == null;
                if (!better)
                {
                    bool candidateDone = candidate.Roster.IsComplete;
                    bool victimDone = victim.Roster.IsComplete;
                    better = candidateDone != victimDone
                        ? candidateDone
                        : candidate.Sequence < victim.Sequence;
                }
                if (better) victim = candidate;
            }
            return victim;
        }

        private void PurgeStaleUnderGate()
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                bool current;
                try { current = entries[i].SessionCurrent(); }
                catch (Exception) { current = false; }
                if (!current) entries.RemoveAt(i);
            }
        }
    }
}
