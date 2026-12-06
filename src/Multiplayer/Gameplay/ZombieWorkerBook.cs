using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's book of crafted-zombie creations of one session (notes FI, FL, FM; decision 111). It holds three things,
    /// all keyed by the crafting member and the station:
    /// <list type="bullet">
    /// <item>the decision record of each request (keyed by the nonce), so a resend is answered and never creates twice;</item>
    /// <item>the completion tokens: one per craft completion the host has booked whose creation has not run yet; and</item>
    /// <item>the open lease creation: a creation the host ran while the craft was still running, which the matching
    /// completion closes without adding a token.</item>
    /// </list>
    /// Each craft completion therefore pays for at most one creation, whichever message arrives first. Tokens and open
    /// creations expire after a bound, so a craft that is cancelled does not block the next one for good.
    /// </summary>
    internal sealed class ZombieWorkerBook
    {
        /// <summary>How long a completion token waits for its creation, in seconds of the host clock.</summary>
        internal const float TokenSeconds = 30f;

        /// <summary>How long an open lease creation waits for its completion, in seconds of the host clock.</summary>
        internal const float OpenCreationSeconds = 600f;

        private readonly struct PairKey : IEquatable<PairKey>
        {
            internal PairKey(ulong actorSteamId, long stationUniqueId)
            {
                ActorSteamId = actorSteamId;
                StationUniqueId = stationUniqueId;
            }

            internal ulong ActorSteamId { get; }

            internal long StationUniqueId { get; }

            public bool Equals(PairKey other)
            {
                return ActorSteamId == other.ActorSteamId && StationUniqueId == other.StationUniqueId;
            }

            public override bool Equals(object obj)
            {
                return obj is PairKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (ActorSteamId.GetHashCode() * 397) ^ StationUniqueId.GetHashCode();
                }
            }
        }

        private readonly struct RecordKey : IEquatable<RecordKey>
        {
            internal RecordKey(ulong actorSteamId, long stationUniqueId, ulong nonce)
            {
                Pair = new PairKey(actorSteamId, stationUniqueId);
                Nonce = nonce;
            }

            internal PairKey Pair { get; }

            internal ulong Nonce { get; }

            public bool Equals(RecordKey other)
            {
                return Pair.Equals(other.Pair) && Nonce == other.Nonce;
            }

            public override bool Equals(object obj)
            {
                return obj is RecordKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (Pair.GetHashCode() * 397) ^ Nonce.GetHashCode();
                }
            }
        }

        private sealed class Tokens
        {
            public int Count;
            public float LastAt;
            public string CraftId;
        }

        private sealed class PendingCreation
        {
            public float At;
        }

        private sealed class UncertainRemoval
        {
            public ulong ActorSteamId;
            public long TargetUniqueId;
            public WeakReference TargetIdentity;
            public byte Operation;
        }

        private sealed class ActiveWorkerRemoval
        {
            public WorkerMutationLease Lease;
        }

        internal sealed class WorkerMutationLease : IDisposable
        {
            private ZombieWorkerBook owner;
            private bool completed;

            internal WorkerMutationLease(ZombieWorkerBook owner, ulong actorSteamId, long targetUniqueId,
                long workerUniqueId, byte operation, object targetIdentity)
            {
                this.owner = owner;
                ActorSteamId = actorSteamId;
                TargetUniqueId = targetUniqueId;
                WorkerUniqueId = workerUniqueId;
                Operation = operation;
                TargetIdentity = targetIdentity;
            }

            internal ulong ActorSteamId { get; }
            internal long TargetUniqueId { get; }
            internal long WorkerUniqueId { get; }
            internal byte Operation { get; }
            internal object TargetIdentity { get; }

            internal void Complete(ZombieWorkerRemovalOutcome outcome)
            {
                if (completed) return;
                completed = true;
                ZombieWorkerBook book = owner;
                owner = null;
                book?.CompleteWorkerRemoval(this, outcome);
            }

            public void Dispose() => Complete(ZombieWorkerRemovalOutcome.Interrupted);
        }

        internal sealed class CheckpointLease : IDisposable
        {
            private ZombieWorkerBook owner;

            internal CheckpointLease(ZombieWorkerBook owner) { this.owner = owner; }

            public void Dispose()
            {
                ZombieWorkerBook book = owner;
                owner = null;
                book?.EndCheckpoint();
            }
        }

        private readonly ulong sessionEpoch;
        private readonly ulong hostActorSteamId;
        private readonly Dictionary<RecordKey, byte> records = new Dictionary<RecordKey, byte>();
        private readonly Dictionary<PairKey, Tokens> tokens = new Dictionary<PairKey, Tokens>();
        private readonly Dictionary<PairKey, PendingCreation> open = new Dictionary<PairKey, PendingCreation>();
        private readonly Dictionary<long, ulong> carriers = new Dictionary<long, ulong>();
        private readonly Dictionary<long, UncertainRemoval> uncertainRemovals = new Dictionary<long, UncertainRemoval>();
        private readonly Dictionary<long, ActiveWorkerRemoval> activeWorkerRemovals = new Dictionary<long, ActiveWorkerRemoval>();
        private readonly object workerMutationSync = new object();
        private bool uncertainRemovalTableFull;
        private bool checkpointActive;
        private ulong noticeSequence;

        /// <summary>The world's worker registry is capped at this many entries; overflow poisons worker removals for this session.</summary>
        internal const int MaximumUncertainRemovals = 4096;

        internal ZombieWorkerBook(ulong sessionEpoch)
            : this(sessionEpoch, 0UL)
        {
        }

        internal ZombieWorkerBook(ulong sessionEpoch, ulong hostActorSteamId)
        {
            this.sessionEpoch = sessionEpoch;
            this.hostActorSteamId = hostActorSteamId;
        }

        internal ulong SessionEpoch => sessionEpoch;

        internal ulong HostActorSteamId => hostActorSteamId;

        /// <summary>
        /// The next host sequence of a zombie notice in this session (slice s-body3b: the craft handler and the object-graph chain share
        /// one sequence, so every member sees the notices in order). False when the sequence is exhausted.
        /// </summary>
        internal bool TryNextNoticeSequence(out ulong sequence)
        {
            sequence = 0UL;
            if (noticeSequence == ulong.MaxValue)
                return false;
            noticeSequence++;
            sequence = noticeSequence;
            return true;
        }

        /// <summary>Creations answered and kept in this session.</summary>
        internal int RecordCount => records.Count;

        /// <summary>The answer of an earlier request with this nonce, if the book holds one.</summary>
        internal bool TryGetRecord(ulong actorSteamId, long stationUniqueId, ulong nonce, out byte code)
        {
            return records.TryGetValue(new RecordKey(actorSteamId, stationUniqueId, nonce), out code);
        }

        /// <summary>Keeps the answer of a granted creation. A record is written once; a second write is refused.</summary>
        internal bool TryRecord(ulong actorSteamId, long stationUniqueId, ulong nonce, byte code)
        {
            var key = new RecordKey(actorSteamId, stationUniqueId, nonce);
            if (records.ContainsKey(key))
                return false;
            records.Add(key, code);
            return true;
        }

        /// <summary>The steam ID of the peer that last took the worker from a workbench or mine, if any.</summary>
        internal bool TryGetCarrier(long workerUniqueId, out ulong carrierSteamId)
        {
            return carriers.TryGetValue(workerUniqueId, out carrierSteamId);
        }

        /// <summary>Records the peer that took the worker. A granted take replaces the earlier carrier.</summary>
        internal bool SetCarrier(long workerUniqueId, ulong carrierSteamId)
        {
            if (workerUniqueId <= 0L || carrierSteamId == 0UL)
                return false;
            carriers[workerUniqueId] = carrierSteamId;
            return true;
        }

        /// <summary>
        /// Ends the carrier record of a worker that went into stock by an applied removal (a worker with no record keeps none).
        /// True when a record ended. The record names the peer that last took the worker out of a bench; once any removal has put
        /// the worker back into stock, the next player to pick it up is its carrier and may link it.
        /// </summary>
        internal bool RetireCarrier(long workerUniqueId)
        {
            return workerUniqueId > 0L && carriers.Remove(workerUniqueId);
        }

        /// <summary>True when an interrupted native removal has made this worker unsafe to act on again this session.</summary>
        internal bool IsWorkerRemovalUncertain(long workerUniqueId)
        {
            lock (workerMutationSync)
                return workerUniqueId > 0L && (uncertainRemovalTableFull || uncertainRemovals.ContainsKey(workerUniqueId));
        }

        /// <summary>
        /// Starts one worker mutation under this book's exact session identity. Reentry for the same worker and any mutation
        /// while a typed checkpoint owns the book are refused before reaching the live station. Disposing an unfinished lease
        /// is treated as an interrupted native mutation.
        /// </summary>
        internal bool TryBeginWorkerMutation(ulong actorSteamId, long targetUniqueId, long workerUniqueId,
            byte operation, out WorkerMutationLease lease)
            => TryBeginWorkerMutation(actorSteamId, targetUniqueId, workerUniqueId, operation, null, out lease);

        internal bool TryBeginWorkerMutation(ulong actorSteamId, long targetUniqueId, long workerUniqueId,
            byte operation, object targetIdentity, out WorkerMutationLease lease)
        {
            lease = null;
            bool supportedOperation = operation == ZombieWorkerWire.TakeOperation ||
                operation == ZombieWorkerWire.PorterTakeOperation || operation == ZombieWorkerWire.RemoveOperation ||
                operation == ZombieWorkerWire.FlowRemoveOperation;
            if (sessionEpoch == 0UL || actorSteamId == 0UL || workerUniqueId <= 0L || !supportedOperation ||
                operation == ZombieWorkerWire.FlowRemoveOperation && targetUniqueId < 0L ||
                operation != ZombieWorkerWire.FlowRemoveOperation && targetUniqueId <= 0L)
                return false;

            lock (workerMutationSync)
            {
                if (checkpointActive || uncertainRemovalTableFull || uncertainRemovals.ContainsKey(workerUniqueId) ||
                    activeWorkerRemovals.ContainsKey(workerUniqueId))
                    return false;
                if (activeWorkerRemovals.Count + uncertainRemovals.Count >= MaximumUncertainRemovals)
                {
                    uncertainRemovalTableFull = true;
                    return false;
                }

                lease = new WorkerMutationLease(this, actorSteamId, targetUniqueId, workerUniqueId, operation,
                    targetIdentity);
                activeWorkerRemovals.Add(workerUniqueId, new ActiveWorkerRemoval { Lease = lease });
                return true;
            }
        }

        private void CompleteWorkerRemoval(WorkerMutationLease lease, ZombieWorkerRemovalOutcome outcome)
        {
            if (lease == null) return;
            lock (workerMutationSync)
            {
                if (!activeWorkerRemovals.TryGetValue(lease.WorkerUniqueId, out ActiveWorkerRemoval active) ||
                    !ReferenceEquals(active.Lease, lease))
                    return;
                activeWorkerRemovals.Remove(lease.WorkerUniqueId);
                if (outcome == ZombieWorkerRemovalOutcome.Interrupted)
                    MarkWorkerRemovalUncertain(lease.WorkerUniqueId, lease.ActorSteamId,
                        lease.TargetUniqueId, lease.Operation, lease.TargetIdentity);
            }
        }

        /// <summary>
        /// True while a mutation or retained interruption belongs to this exact station object in this session.
        /// Matching the reference as well as the world ID lets a replacement station reuse an ID without inheriting
        /// an old object's interrupted demolition.
        /// </summary>
        internal bool HasUnresolvedWorkerRemovalForTarget(long targetUniqueId, object targetIdentity)
        {
            if (targetUniqueId <= 0L || targetIdentity == null) return false;
            lock (workerMutationSync)
            {
                if (uncertainRemovalTableFull) return true;
                foreach (ActiveWorkerRemoval active in activeWorkerRemovals.Values)
                {
                    WorkerMutationLease lease = active?.Lease;
                    if (lease != null && lease.TargetUniqueId == targetUniqueId &&
                        ReferenceEquals(lease.TargetIdentity, targetIdentity))
                        return true;
                }
                foreach (UncertainRemoval uncertain in uncertainRemovals.Values)
                {
                    if (uncertain != null && uncertain.TargetUniqueId == targetUniqueId &&
                        ReferenceEquals(uncertain.TargetIdentity?.Target, targetIdentity))
                        return true;
                }
                return false;
            }
        }

        /// <summary>True when an exact active native removal already owns this worker and station.</summary>
        internal bool HasActiveWorkerMutationForTarget(long targetUniqueId, long workerUniqueId,
            object targetIdentity)
        {
            if (targetUniqueId < 0L || workerUniqueId <= 0L || targetUniqueId == 0L && targetIdentity != null ||
                targetUniqueId > 0L && targetIdentity == null) return false;
            lock (workerMutationSync)
                return activeWorkerRemovals.TryGetValue(workerUniqueId, out ActiveWorkerRemoval active) &&
                    active?.Lease != null && active.Lease.TargetUniqueId == targetUniqueId &&
                    ReferenceEquals(active.Lease.TargetIdentity, targetIdentity);
        }

        /// <summary>Acquires the book for the whole typed checkpoint run; no worker mutation may enter until disposal.</summary>
        internal bool TryBeginCheckpoint(out CheckpointLease lease)
        {
            lease = null;
            lock (workerMutationSync)
            {
                if (checkpointActive || activeWorkerRemovals.Count != 0 || uncertainRemovalTableFull ||
                    uncertainRemovals.Count != 0)
                    return false;
                checkpointActive = true;
                lease = new CheckpointLease(this);
                return true;
            }
        }

        private void EndCheckpoint()
        {
            lock (workerMutationSync) checkpointActive = false;
        }

        internal bool HasUnresolvedWorkerMutation
        {
            get
            {
                lock (workerMutationSync)
                    return activeWorkerRemovals.Count != 0 || uncertainRemovalTableFull || uncertainRemovals.Count != 0;
            }
        }

        internal bool CheckpointLeaseActive
        {
            get { lock (workerMutationSync) return checkpointActive; }
        }

        /// <summary>
        /// Retains the exact session's worker, actor, target, operation and target-object identity after a native removal may have partially run.
        /// The bounded overflow state fails closed for every worker until this session's book is replaced.
        /// </summary>
        private bool MarkWorkerRemovalUncertain(long workerUniqueId, ulong actorSteamId, long targetUniqueId,
            byte operation, object targetIdentity)
        {
            if (uncertainRemovals.ContainsKey(workerUniqueId) || uncertainRemovalTableFull)
                return true;
            if (uncertainRemovals.Count >= MaximumUncertainRemovals)
            {
                uncertainRemovalTableFull = true;
                return true;
            }
            uncertainRemovals.Add(workerUniqueId, new UncertainRemoval
            {
                ActorSteamId = actorSteamId,
                TargetUniqueId = targetUniqueId,
                TargetIdentity = targetIdentity == null ? null : new WeakReference(targetIdentity),
                Operation = operation
            });
            return true;
        }

        internal bool TryGetWorkerRemovalUncertainty(long workerUniqueId, out ulong actorSteamId,
            out long targetUniqueId, out byte operation)
        {
            actorSteamId = 0UL;
            targetUniqueId = 0L;
            operation = 0;
            lock (workerMutationSync)
            {
                if (!uncertainRemovals.TryGetValue(workerUniqueId, out UncertainRemoval uncertainty))
                    return false;
                actorSteamId = uncertainty.ActorSteamId;
                targetUniqueId = uncertainty.TargetUniqueId;
                operation = uncertainty.Operation;
                return true;
            }
        }

        /// <summary>
        /// Books one craft completion of the sender at the station (called once per accepted completion). A completion
        /// that closes an open lease creation adds no token; any other completion adds one token and names its craft.
        /// </summary>
        internal void NoteCompletion(ulong actorSteamId, long stationUniqueId, string craftId, float now)
        {
            var key = new PairKey(actorSteamId, stationUniqueId);
            if (open.TryGetValue(key, out PendingCreation pending) && now - pending.At <= OpenCreationSeconds)
            {
                open.Remove(key);
                return;
            }

            open.Remove(key);
            if (!tokens.TryGetValue(key, out Tokens held) || now - held.LastAt > TokenSeconds)
            {
                held = new Tokens();
                tokens[key] = held;
            }

            held.Count++;
            held.LastAt = now;
            held.CraftId = craftId;
        }

        /// <summary>The craft a live token names, if one is held and has not expired. Nothing is taken.</summary>
        internal bool TryPeekToken(ulong actorSteamId, long stationUniqueId, float now, out string craftId)
        {
            craftId = null;
            if (!tokens.TryGetValue(new PairKey(actorSteamId, stationUniqueId), out Tokens held) || held.Count <= 0 ||
                now - held.LastAt > TokenSeconds)
                return false;
            craftId = held.CraftId;
            return true;
        }

        /// <summary>Spends one live token for a granted creation.</summary>
        internal bool TakeToken(ulong actorSteamId, long stationUniqueId, float now)
        {
            if (!TryPeekToken(actorSteamId, stationUniqueId, now, out _))
                return false;
            tokens[new PairKey(actorSteamId, stationUniqueId)].Count--;
            return true;
        }

        /// <summary>True when no open lease creation of this sender at the station is waiting for its completion.</summary>
        internal bool CanOpenCreation(ulong actorSteamId, long stationUniqueId, float now)
        {
            return !open.TryGetValue(new PairKey(actorSteamId, stationUniqueId), out PendingCreation pending) ||
                now - pending.At > OpenCreationSeconds;
        }

        /// <summary>Notes a granted creation that ran while its craft is still running. Its completion closes it.</summary>
        internal bool OpenCreation(ulong actorSteamId, long stationUniqueId, float now)
        {
            if (!CanOpenCreation(actorSteamId, stationUniqueId, now))
                return false;
            open[new PairKey(actorSteamId, stationUniqueId)] = new PendingCreation { At = now };
            return true;
        }

        /// <summary>A departed peer's live tokens and open creations end. Its decision records stay, so a resend is still answered.</summary>
        internal int ReleasePeer(ulong actorSteamId)
        {
            int released = 0;
            var tokenKeys = new List<PairKey>();
            foreach (PairKey key in tokens.Keys)
            {
                if (key.ActorSteamId == actorSteamId)
                    tokenKeys.Add(key);
            }

            foreach (PairKey key in tokenKeys)
            {
                tokens.Remove(key);
                released++;
            }

            var openKeys = new List<PairKey>();
            foreach (PairKey key in open.Keys)
            {
                if (key.ActorSteamId == actorSteamId)
                    openKeys.Add(key);
            }

            foreach (PairKey key in openKeys)
            {
                open.Remove(key);
                released++;
            }

            // A departed carrier's records end with it: a later link of its worker is judged like one with no record.
            var carrierKeys = new List<long>();
            foreach (KeyValuePair<long, ulong> carrier in carriers)
            {
                if (carrier.Value == actorSteamId)
                    carrierKeys.Add(carrier.Key);
            }

            foreach (long workerUniqueId in carrierKeys)
            {
                carriers.Remove(workerUniqueId);
                released++;
            }

            return released;
        }
    }

    /// <summary>
    /// The one place a booked craft completion reaches the composition's book. CraftSync calls it once a remote completion
    /// is accepted and applied. It is empty outside a host session, and the composition installs and clears it.
    /// </summary>
    internal static class ZombieWorkerFinishHook
    {
        private static ZombieWorkerBook installed;

        /// <summary>The installed book, read by the scene start's craft-end proof (decision 113). Null when none is installed.</summary>
        internal static ZombieWorkerBook Installed => installed;

        internal static void Install(ZombieWorkerBook book)
        {
            installed = book;
        }

        internal static void Clear()
        {
            installed = null;
        }

        internal static void Observe(ulong actorSteamId, long stationUniqueId, string craftId, float now)
        {
            ZombieWorkerBook book = installed;
            if (book == null || actorSteamId == 0UL || stationUniqueId <= 0L)
                return;
            book.NoteCompletion(actorSteamId, stationUniqueId, craftId, now);
        }
    }
}
