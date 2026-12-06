using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum TavernSettlementReceiptNamespace : byte
    {
        TypedRequest = 0,
        NativeEventGraph = 1
    }

    /// <summary>
    /// The host's book of tavern settlements of one session (notes FG, decision 77). A cashbox or a barmen is a
    /// station for the lease table: its key is the target's unique ID, and the holder is the actor incarnation that
    /// opened the window. Only one settlement holds a target at a time. The book also keeps the settlement record:
    /// the answer of each settlement, keyed by the actor, the target and the window's nonce, so a resend is answered
    /// from the record and never settles twice.
    /// </summary>
    /// <remarks>
    /// The lease rules are the reviewed ones in <see cref="WorkstationLeaseTable"/>. A window's lease ends when the
    /// window closes (<see cref="WorkstationReleaseReason.Completed"/>) or when the holder leaves
    /// (<see cref="ReleasePeer"/>). A lapsed lease needs no sweep to be granted again.
    /// </remarks>
    internal sealed class TavernSettlementBook
    {
        /// <summary>One host-observed event craft can authorize one report for ten minutes.</summary>
        internal const float EventReportWitnessSeconds = 600f;
        internal const float EventCraftStartSeconds = 3600f;

        private const int MaximumEventWitnessesPerKey = 8;
        private const int MaximumEventCompletionIdentities = 8192;

        /// <summary>One settled answer: the granted lease revision and the amount that was granted.</summary>
        internal readonly struct Settled
        {
            internal Settled(uint revision, float amount)
            {
                Revision = revision;
                Amount = amount;
            }

            internal uint Revision { get; }

            internal float Amount { get; }
        }

        internal sealed class PendingEventReportGrant
        {
            internal PendingEventReportGrant(TavernEventReportGrantWire.Grant grant, WorkstationHolder holder,
                ulong characterRevision)
            {
                Grant = grant;
                Holder = holder;
                CharacterRevision = characterRevision;
            }

            internal TavernEventReportGrantWire.Grant Grant { get; }
            internal WorkstationHolder Holder { get; }
            internal ulong CharacterRevision { get; }
        }

        private readonly struct RecordKey : IEquatable<RecordKey>
        {
            internal RecordKey(ulong actorSteamId, long targetUniqueId, ulong nonce,
                TavernSettlementReceiptNamespace receiptNamespace)
            {
                ActorSteamId = actorSteamId;
                TargetUniqueId = targetUniqueId;
                Nonce = nonce;
                ReceiptNamespace = receiptNamespace;
            }

            internal ulong ActorSteamId { get; }

            internal long TargetUniqueId { get; }

            internal ulong Nonce { get; }
            internal TavernSettlementReceiptNamespace ReceiptNamespace { get; }

            public bool Equals(RecordKey other)
            {
                return ActorSteamId == other.ActorSteamId && TargetUniqueId == other.TargetUniqueId &&
                    Nonce == other.Nonce && ReceiptNamespace == other.ReceiptNamespace;
            }

            public override bool Equals(object obj)
            {
                return obj is RecordKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = ActorSteamId.GetHashCode();
                    hash = (hash * 397) ^ TargetUniqueId.GetHashCode();
                    hash = (hash * 397) ^ Nonce.GetHashCode();
                    return (hash * 397) ^ (int)ReceiptNamespace;
                }
            }
        }

        private readonly struct EventWitnessKey : IEquatable<EventWitnessKey>
        {
            internal EventWitnessKey(ulong actorSteamId, long targetUniqueId, string eventId)
            {
                ActorSteamId = actorSteamId;
                TargetUniqueId = targetUniqueId;
                EventId = eventId ?? string.Empty;
            }

            internal ulong ActorSteamId { get; }
            internal long TargetUniqueId { get; }
            internal string EventId { get; }

            public bool Equals(EventWitnessKey other)
            {
                return ActorSteamId == other.ActorSteamId && TargetUniqueId == other.TargetUniqueId &&
                    string.Equals(EventId, other.EventId, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) => obj is EventWitnessKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = ActorSteamId.GetHashCode();
                    hash = (hash * 397) ^ TargetUniqueId.GetHashCode();
                    return (hash * 397) ^ StringComparer.Ordinal.GetHashCode(EventId);
                }
            }
        }

        private sealed class EventReportWitness
        {
            public long CraftStationUniqueId;
            public string CraftId;
            public ulong OperationId;
            public float ObservedAt;
        }

        private sealed class EventCraftStart
        {
            internal ulong ActorSteamId;
            internal string CraftId;
            internal ulong OperationId;
            internal float ObservedAt;
        }

        private readonly struct EventCompletionIdentity : IEquatable<EventCompletionIdentity>
        {
            internal EventCompletionIdentity(ulong actorSteamId, long craftStationUniqueId, long targetUniqueId,
                string craftId, ulong operationId, ushort iteration)
            {
                ActorSteamId = actorSteamId;
                CraftStationUniqueId = craftStationUniqueId;
                TargetUniqueId = targetUniqueId;
                CraftId = craftId ?? string.Empty;
                OperationId = operationId;
                Iteration = iteration;
            }

            internal ulong ActorSteamId { get; }
            internal long CraftStationUniqueId { get; }
            internal long TargetUniqueId { get; }
            internal string CraftId { get; }
            internal ulong OperationId { get; }
            internal ushort Iteration { get; }

            public bool Equals(EventCompletionIdentity other) => ActorSteamId == other.ActorSteamId &&
                CraftStationUniqueId == other.CraftStationUniqueId && TargetUniqueId == other.TargetUniqueId &&
                OperationId == other.OperationId && Iteration == other.Iteration &&
                string.Equals(CraftId, other.CraftId, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is EventCompletionIdentity other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = ActorSteamId.GetHashCode();
                    hash = hash * 397 ^ CraftStationUniqueId.GetHashCode();
                    hash = hash * 397 ^ TargetUniqueId.GetHashCode();
                    hash = hash * 397 ^ StringComparer.Ordinal.GetHashCode(CraftId);
                    hash = hash * 397 ^ OperationId.GetHashCode();
                    return hash * 397 ^ Iteration.GetHashCode();
                }
            }
        }

        private readonly struct EventStartIdentity : IEquatable<EventStartIdentity>
        {
            internal EventStartIdentity(ulong actorSteamId, long stationUniqueId, string craftId, ulong operationId)
            {
                ActorSteamId = actorSteamId;
                StationUniqueId = stationUniqueId;
                CraftId = craftId ?? string.Empty;
                OperationId = operationId;
            }

            internal ulong ActorSteamId { get; }
            private long StationUniqueId { get; }
            private string CraftId { get; }
            private ulong OperationId { get; }

            public bool Equals(EventStartIdentity other) => ActorSteamId == other.ActorSteamId &&
                StationUniqueId == other.StationUniqueId && OperationId == other.OperationId &&
                string.Equals(CraftId, other.CraftId, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is EventStartIdentity other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = ActorSteamId.GetHashCode();
                    hash = hash * 397 ^ StationUniqueId.GetHashCode();
                    hash = hash * 397 ^ StringComparer.Ordinal.GetHashCode(CraftId);
                    return hash * 397 ^ OperationId.GetHashCode();
                }
            }
        }

        private readonly struct EventGrantKey : IEquatable<EventGrantKey>
        {
            internal EventGrantKey(ulong actorSteamId, long stationUniqueId, ulong operationId)
            {
                ActorSteamId = actorSteamId;
                StationUniqueId = stationUniqueId;
                OperationId = operationId;
            }

            private ulong ActorSteamId { get; }
            private long StationUniqueId { get; }
            private ulong OperationId { get; }

            public bool Equals(EventGrantKey other) => ActorSteamId == other.ActorSteamId &&
                StationUniqueId == other.StationUniqueId && OperationId == other.OperationId;
            public override bool Equals(object obj) => obj is EventGrantKey other && Equals(other);
            public override int GetHashCode()
            {
                unchecked { return ((ActorSteamId.GetHashCode() * 397) ^ StationUniqueId.GetHashCode()) * 397 ^ OperationId.GetHashCode(); }
            }
        }

        private readonly WorkstationLeaseTable table;
        private readonly List<WorkstationLeaseRelease> sink = new List<WorkstationLeaseRelease>();
        private readonly Dictionary<RecordKey, Settled> records = new Dictionary<RecordKey, Settled>();
        private readonly Dictionary<EventWitnessKey, List<EventReportWitness>> eventReportWitnesses =
            new Dictionary<EventWitnessKey, List<EventReportWitness>>();
        private readonly Dictionary<long, EventCraftStart> eventCraftStarts = new Dictionary<long, EventCraftStart>();
        private readonly Dictionary<EventStartIdentity, float> eventCraftStartIdentities =
            new Dictionary<EventStartIdentity, float>();
        private readonly Dictionary<EventCompletionIdentity, float> eventCompletionIdentities =
            new Dictionary<EventCompletionIdentity, float>();
        private readonly Dictionary<EventGrantKey, PendingEventReportGrant> pendingEventReportGrants =
            new Dictionary<EventGrantKey, PendingEventReportGrant>();

        internal TavernSettlementBook(ulong sessionEpoch)
        {
            table = new WorkstationLeaseTable(sessionEpoch);
        }

        internal ulong SessionEpoch => table.SessionEpoch;

        /// <summary>Targets with a stored lease, including lapsed ones not swept yet.</summary>
        internal int LiveLeaseCount => table.LiveLeaseCount;

        /// <summary>Settlements of this session, answered again on a resend.</summary>
        internal int RecordCount => records.Count;

        internal int EventReportWitnessCount
        {
            get
            {
                int count = 0;
                foreach (List<EventReportWitness> witnesses in eventReportWitnesses.Values)
                    count += witnesses.Count;
                return count;
            }
        }

        /// <summary>
        /// Binds a reviewed event recipe to one authenticated host-accepted start. A later native completion must match
        /// this exact station, recipe and operation before it can mint a report witness.
        /// </summary>
        internal bool NoteEventCraftStart(ulong epoch, ulong actorSteamId, long craftStationUniqueId,
            string craftId, ulong operationId, float now)
        {
            if (epoch != SessionEpoch || actorSteamId == 0UL || craftStationUniqueId <= 0L || operationId == 0UL ||
                !IsFinite(now) || !TavernEventReportPolicy.TryGetEventId(craftId, out string _))
                return false;

            if (!eventCraftStarts.ContainsKey(craftStationUniqueId) && eventCraftStarts.Count >= MaximumEventCompletionIdentities)
                return false;
            PruneEventCraftStartIdentities(now);
            var identity = new EventStartIdentity(actorSteamId, craftStationUniqueId, craftId, operationId);
            if (eventCraftStartIdentities.ContainsKey(identity) ||
                eventCraftStartIdentities.Count >= MaximumEventCompletionIdentities)
                return false;

            eventCraftStartIdentities.Add(identity, now);
            eventCraftStarts[craftStationUniqueId] = new EventCraftStart
            {
                ActorSteamId = actorSteamId,
                CraftId = craftId,
                OperationId = operationId,
                ObservedAt = now
            };
            return true;
        }

        /// <summary>Consumes the start proof only for the exact native-completed event recipe and operation.</summary>
        internal bool TryTakeEventCraftStart(ulong epoch, long craftStationUniqueId, string craftId,
            ulong operationId, float now, out ulong actorSteamId)
        {
            actorSteamId = 0UL;
            if (epoch != SessionEpoch || craftStationUniqueId <= 0L || operationId == 0UL || !IsFinite(now) ||
                !TavernEventReportPolicy.TryGetEventId(craftId, out string _) ||
                !eventCraftStarts.TryGetValue(craftStationUniqueId, out EventCraftStart current))
                return false;

            float age = now - current.ObservedAt;
            if (age < 0f || age > EventCraftStartSeconds || current.OperationId != operationId ||
                !string.Equals(current.CraftId, craftId, StringComparison.Ordinal))
            {
                if (age < 0f || age > EventCraftStartSeconds)
                    eventCraftStarts.Remove(craftStationUniqueId);
                return false;
            }

            eventCraftStarts.Remove(craftStationUniqueId);
            actorSteamId = current.ActorSteamId;
            return actorSteamId != 0UL;
        }

        /// <summary>Reads, without consuming, the exact accepted craft start while its native end graph is being created.</summary>
        internal bool TryReadEventCraftStart(ulong epoch, long craftStationUniqueId, string craftId,
            ulong operationId, float now, out ulong actorSteamId)
        {
            actorSteamId = 0UL;
            if (epoch != SessionEpoch || craftStationUniqueId <= 0L || operationId == 0UL || !IsFinite(now) ||
                !TavernEventReportPolicy.TryGetEventId(craftId, out string _) ||
                !eventCraftStarts.TryGetValue(craftStationUniqueId, out EventCraftStart current))
                return false;

            float age = now - current.ObservedAt;
            if (age < 0f || age > EventCraftStartSeconds || current.OperationId != operationId ||
                !string.Equals(current.CraftId, craftId, StringComparison.Ordinal))
            {
                if (age < 0f || age > EventCraftStartSeconds)
                    eventCraftStarts.Remove(craftStationUniqueId);
                return false;
            }

            actorSteamId = current.ActorSteamId;
            return actorSteamId != 0UL;
        }

        internal int EventCompletionIdentityCount => eventCompletionIdentities.Count;

        internal int PendingEventReportGrantCount => pendingEventReportGrants.Count;

        internal bool CanStoreEventReportGrant(ulong actorSteamId, long stationUniqueId, ulong operationId)
        {
            if (actorSteamId == 0UL || stationUniqueId <= 0L || operationId == 0UL)
                return false;
            return pendingEventReportGrants.ContainsKey(new EventGrantKey(actorSteamId, stationUniqueId, operationId)) ||
                pendingEventReportGrants.Count < MaximumEventCompletionIdentities;
        }

        /// <summary>Stores the personal report receipt until the addressed actor acknowledges applying it.</summary>
        internal bool TryStoreEventReportGrant(TavernEventReportGrantWire.Grant grant, WorkstationHolder holder,
            ulong characterRevision)
        {
            if (grant == null || grant.Epoch != SessionEpoch || !holder.IsValid ||
                holder.ActorSteamId != grant.ActorSteamId || characterRevision == 0UL ||
                grant.CharacterRevision != characterRevision ||
                !TavernEventReportGrantWire.TryEncode(grant, out byte[] _))
                return false;
            var key = new EventGrantKey(grant.ActorSteamId, grant.StationUniqueId, grant.OperationId);
            if (pendingEventReportGrants.TryGetValue(key, out PendingEventReportGrant current))
                return SameGrant(current.Grant, grant) && current.Holder == holder &&
                    current.CharacterRevision == characterRevision;
            if (pendingEventReportGrants.Count >= MaximumEventCompletionIdentities)
                return false;
            pendingEventReportGrants.Add(key, new PendingEventReportGrant(grant, holder, characterRevision));
            return true;
        }

        internal TavernEventReportGrantWire.Grant[] PendingEventReportGrants()
        {
            PendingEventReportGrant[] pending = new List<PendingEventReportGrant>(pendingEventReportGrants.Values).ToArray();
            var grants = new TavernEventReportGrantWire.Grant[pending.Length];
            for (int i = 0; i < pending.Length; i++)
                grants[i] = pending[i].Grant;
            return grants;
        }

        /// <summary>
        /// Attempts delivery to currently eligible actors. A false transport result leaves the original personal receipt
        /// pending; only an exact acknowledgment removes it. Delivery is fenced to the actor admission and character head
        /// that owned the original operation; a replacement generation waits for durable reconciliation.
        /// </summary>
        internal int PumpPendingEventReportGrants(ulong epoch,
            Func<TavernEventReportGrantWire.Grant, WorkstationHolder, ulong, bool> actorCanReceive,
            Func<TavernEventReportGrantWire.Grant, bool> send)
        {
            if (epoch == 0UL || epoch != SessionEpoch || actorCanReceive == null || send == null)
                return 0;

            PendingEventReportGrant[] pending = new List<PendingEventReportGrant>(pendingEventReportGrants.Values).ToArray();
            int sent = 0;
            for (int i = 0; i < pending.Length; i++)
            {
                PendingEventReportGrant entry = pending[i];
                TavernEventReportGrantWire.Grant grant = entry?.Grant;
                if (grant == null || grant.Epoch != epoch || !actorCanReceive(grant, entry.Holder, entry.CharacterRevision))
                    continue;
                if (send(grant))
                    sent++;
            }
            return sent;
        }

        /// <summary>Removes a pending receipt only for an identical acknowledgment from its actor in this epoch.</summary>
        internal bool TryAcknowledgeEventReportGrant(TavernEventReportGrantWire.Acknowledgement acknowledgement,
            WorkstationHolder holder, ulong characterRevision)
        {
            if (acknowledgement == null || acknowledgement.Epoch != SessionEpoch || !holder.IsValid ||
                holder.ActorSteamId != acknowledgement.ActorSteamId || characterRevision == 0UL ||
                characterRevision != acknowledgement.CharacterRevision)
                return false;
            var key = new EventGrantKey(acknowledgement.ActorSteamId, acknowledgement.StationUniqueId,
                acknowledgement.OperationId);
            if (!pendingEventReportGrants.TryGetValue(key, out PendingEventReportGrant current) ||
                current.Holder != holder || current.CharacterRevision != characterRevision ||
                current.Grant.TargetUniqueId != acknowledgement.TargetUniqueId ||
                current.Grant.Revision != acknowledgement.Revision ||
                current.Grant.CharacterRevision != acknowledgement.CharacterRevision ||
                !string.Equals(current.Grant.EventId, acknowledgement.EventId, StringComparison.Ordinal))
                return false;
            pendingEventReportGrants.Remove(key);
            return true;
        }

        private static bool SameGrant(TavernEventReportGrantWire.Grant left, TavernEventReportGrantWire.Grant right)
        {
            return left != null && right != null && left.Epoch == right.Epoch &&
                left.ActorSteamId == right.ActorSteamId && left.CharacterRevision == right.CharacterRevision &&
                left.StationUniqueId == right.StationUniqueId &&
                left.TargetUniqueId == right.TargetUniqueId && left.OperationId == right.OperationId &&
                left.Revision == right.Revision && left.Amount.Equals(right.Amount) &&
                string.Equals(left.EventId, right.EventId, StringComparison.Ordinal);
        }

        /// <summary>Hold the target for <paramref name="holder"/>. Only a fresh grant opens a window.</summary>
        internal WorkstationLeaseOutcome Open(ulong epoch, long targetUniqueId, WorkstationHolder holder, float now, out uint revision)
        {
            return table.TryAcquire(epoch, targetUniqueId, holder, now, out revision);
        }

        /// <summary>The holder's open window keeps its lease. Only the exact incarnation and lifetime renew.</summary>
        internal WorkstationLeaseOutcome Renew(ulong epoch, long targetUniqueId, WorkstationHolder holder, uint revision, float now)
        {
            return table.TryRenew(epoch, targetUniqueId, holder, revision, now);
        }

        /// <summary>The holder's window closed. Only the exact lifetime ends.</summary>
        internal WorkstationLeaseOutcome Close(ulong epoch, long targetUniqueId, WorkstationHolder holder, uint revision, float now)
        {
            return table.TryRelease(epoch, targetUniqueId, holder, revision, WorkstationReleaseReason.Completed, now);
        }

        /// <summary>A departed peer's leases end, whatever their incarnation. Returns how many ended.</summary>
        internal int ReleasePeer(ulong actorSteamId, float now)
        {
            var remove = new List<EventWitnessKey>();
            foreach (KeyValuePair<EventWitnessKey, List<EventReportWitness>> pair in eventReportWitnesses)
            {
                if (pair.Key.ActorSteamId == actorSteamId)
                {
                    remove.Add(pair.Key);
                }
            }

            foreach (EventWitnessKey key in remove)
                eventReportWitnesses.Remove(key);
            var removeStarts = new List<long>();
            foreach (KeyValuePair<long, EventCraftStart> pair in eventCraftStarts)
                if (pair.Value.ActorSteamId == actorSteamId)
                    removeStarts.Add(pair.Key);
            foreach (long stationUniqueId in removeStarts)
                eventCraftStarts.Remove(stationUniqueId);
            var removeStartIdentities = new List<EventStartIdentity>();
            foreach (KeyValuePair<EventStartIdentity, float> pair in eventCraftStartIdentities)
                if (pair.Key.ActorSteamId == actorSteamId)
                    removeStartIdentities.Add(pair.Key);
            foreach (EventStartIdentity identity in removeStartIdentities)
                eventCraftStartIdentities.Remove(identity);
            sink.Clear();
            return table.ReleasePeer(actorSteamId, now, sink);
        }

        /// <summary>True only while this exact incarnation holds this exact lifetime.</summary>
        internal bool IsHeldBy(ulong epoch, long targetUniqueId, WorkstationHolder holder, uint revision, float now)
        {
            return table.IsHeldBy(epoch, targetUniqueId, holder, revision, now);
        }

        /// <summary>The record of an earlier settlement of this window, if the book holds one.</summary>
        internal bool TryGetRecord(ulong actorSteamId, long targetUniqueId, ulong nonce, out Settled settled,
            TavernSettlementReceiptNamespace receiptNamespace = TavernSettlementReceiptNamespace.TypedRequest)
        {
            return records.TryGetValue(new RecordKey(actorSteamId, targetUniqueId, nonce, receiptNamespace), out settled);
        }

        /// <summary>Keeps the answer of a settlement. A record is written once; a second write is refused.</summary>
        internal bool TryRecord(ulong actorSteamId, long targetUniqueId, ulong nonce, Settled settled,
            TavernSettlementReceiptNamespace receiptNamespace = TavernSettlementReceiptNamespace.TypedRequest)
        {
            var key = new RecordKey(actorSteamId, targetUniqueId, nonce, receiptNamespace);
            if (records.ContainsKey(key))
                return false;
            records.Add(key, settled);
            return true;
        }

        /// <summary>
        /// Records one host-observed completion of a reviewed tavern event craft. Its actor, host-side craft station,
        /// canonical barman target and event ID travel together; a request cannot invent any of them.
        /// </summary>
        internal bool NoteEventReportWitness(ulong epoch, ulong actorSteamId, long craftStationUniqueId,
            long targetUniqueId, string craftId, ulong operationId, ushort iteration, float now)
        {
            if (epoch != SessionEpoch || actorSteamId == 0UL || craftStationUniqueId <= 0L || targetUniqueId <= 0L ||
                operationId == 0UL || iteration < 1 || !IsFinite(now))
                return false;
            if (!TavernEventReportPolicy.TryGetEventId(craftId, out string eventId))
                return false;

            PruneEventCompletionIdentities(now);
            var completion = new EventCompletionIdentity(actorSteamId, craftStationUniqueId, targetUniqueId,
                craftId, operationId, iteration);
            if (eventCompletionIdentities.ContainsKey(completion) ||
                eventCompletionIdentities.Count >= MaximumEventCompletionIdentities)
                return false;
            // Retain the completion identity even when the pending-witness cap is reached, so a duplicate cannot become
            // spendable later after another report drains the queue.
            eventCompletionIdentities.Add(completion, now);

            var key = new EventWitnessKey(actorSteamId, targetUniqueId, eventId);
            if (!eventReportWitnesses.TryGetValue(key, out List<EventReportWitness> witnesses))
            {
                witnesses = new List<EventReportWitness>();
                eventReportWitnesses.Add(key, witnesses);
            }

            PruneWitnesses(witnesses, now);
            if (witnesses.Count >= MaximumEventWitnessesPerKey)
                return false;
            witnesses.Add(new EventReportWitness
            {
                CraftStationUniqueId = craftStationUniqueId,
                CraftId = craftId,
                OperationId = operationId,
                ObservedAt = now
            });
            return true;
        }

        /// <summary>Consumes one fresh host completion witness for this exact actor, target and event.</summary>
        internal bool TryConsumeEventReportWitness(ulong epoch, ulong actorSteamId, long targetUniqueId,
            string eventId, float now, long expectedCraftStationUniqueId = 0L, ulong expectedOperationId = 0UL)
        {
            if (epoch != SessionEpoch || actorSteamId == 0UL || targetUniqueId <= 0L || !IsFinite(now) ||
                !TavernEventReportPolicy.IsSupportedEventId(eventId) ||
                (expectedCraftStationUniqueId == 0L) != (expectedOperationId == 0UL))
                return false;

            var key = new EventWitnessKey(actorSteamId, targetUniqueId, eventId);
            if (!eventReportWitnesses.TryGetValue(key, out List<EventReportWitness> witnesses))
                return false;
            PruneWitnesses(witnesses, now);
            if (witnesses.Count == 0)
            {
                eventReportWitnesses.Remove(key);
                return false;
            }

            int match = 0;
            if (expectedCraftStationUniqueId != 0L)
            {
                match = -1;
                for (int i = 0; i < witnesses.Count; i++)
                    if (witnesses[i].CraftStationUniqueId == expectedCraftStationUniqueId &&
                        witnesses[i].OperationId == expectedOperationId &&
                        TavernEventReportPolicy.TryGetEventId(witnesses[i].CraftId, out string witnessEvent) &&
                        string.Equals(witnessEvent, eventId, StringComparison.Ordinal))
                    {
                        match = i;
                        break;
                    }
                if (match < 0)
                    return false;
            }

            witnesses.RemoveAt(match);
            if (witnesses.Count == 0)
                eventReportWitnesses.Remove(key);
            return true;
        }

        /// <summary>Checks for an unexpired event report witness without consuming the one-use grant.</summary>
        internal bool HasEventReportWitness(ulong epoch, ulong actorSteamId, long targetUniqueId,
            string eventId, float now, long expectedCraftStationUniqueId = 0L, ulong expectedOperationId = 0UL)
        {
            if (epoch != SessionEpoch || actorSteamId == 0UL || targetUniqueId <= 0L ||
                !TavernEventReportPolicy.IsSupportedEventId(eventId) || !IsFinite(now) ||
                (expectedCraftStationUniqueId == 0L) != (expectedOperationId == 0UL))
                return false;
            var key = new EventWitnessKey(actorSteamId, targetUniqueId, eventId);
            if (!eventReportWitnesses.TryGetValue(key, out List<EventReportWitness> witnesses))
                return false;
            PruneWitnesses(witnesses, now);
            for (int i = 0; i < witnesses.Count; i++)
                if ((expectedCraftStationUniqueId == 0L ||
                    (witnesses[i].CraftStationUniqueId == expectedCraftStationUniqueId &&
                     witnesses[i].OperationId == expectedOperationId)) &&
                    TavernEventReportPolicy.TryGetEventId(witnesses[i].CraftId, out string witnessEvent) &&
                    string.Equals(witnessEvent, eventId, StringComparison.Ordinal))
                    return true;
            if (witnesses.Count != 0)
                return false;
            eventReportWitnesses.Remove(key);
            return false;
        }

        private static void PruneWitnesses(List<EventReportWitness> witnesses, float now)
        {
            for (int i = witnesses.Count - 1; i >= 0; i--)
            {
                float age = now - witnesses[i].ObservedAt;
                if (age < 0f || age > EventReportWitnessSeconds)
                    witnesses.RemoveAt(i);
            }
        }

        private void PruneEventCompletionIdentities(float now)
        {
            var expired = new List<EventCompletionIdentity>();
            foreach (KeyValuePair<EventCompletionIdentity, float> pair in eventCompletionIdentities)
            {
                float age = now - pair.Value;
                if (age < 0f || age > EventReportWitnessSeconds)
                    expired.Add(pair.Key);
            }

            foreach (EventCompletionIdentity identity in expired)
                eventCompletionIdentities.Remove(identity);
        }

        private void PruneEventCraftStartIdentities(float now)
        {
            var expired = new List<EventStartIdentity>();
            foreach (KeyValuePair<EventStartIdentity, float> pair in eventCraftStartIdentities)
            {
                float age = now - pair.Value;
                if (age < 0f || age > EventCraftStartSeconds)
                    expired.Add(pair.Key);
            }
            foreach (EventStartIdentity identity in expired)
                eventCraftStartIdentities.Remove(identity);
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
