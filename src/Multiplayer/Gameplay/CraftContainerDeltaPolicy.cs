using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Part (a) of the craft container delta (craft slice, Phase D row 5). Everything here is portable: no game types.
    // The host's ledger state (the start binding, the completion, the cancel settlement, the lease holder, the
    // payer) and the host's view of each shared container are passed in as facts. Nothing is sent or applied yet;
    // the wire step (part b) builds on these rules. See Documentation/Features/Developer/CRAFT_SNAPSHOT_BOUNDARY.md.

    /// <summary>A consume removes items from shared containers; a produce adds outputs to them.</summary>
    internal enum CraftContainerDeltaKind : byte
    {
        Unknown = 0,
        Consume = 1,
        Produce = 2,
    }

    /// <summary>One container's share of a craft change. A consume entry removes; a produce entry adds.</summary>
    internal struct CraftContainerEntry
    {
        public long ContainerUniqueId;
        public string ContainerObjId;
        public string ItemId;
        public int Count;
        public bool Remove;
    }

    internal enum CraftContainerRefusal : byte
    {
        None = 0,
        Shape = 1,
        Repeated = 2,
        AlreadyApplied = 3,
        NotSender = 4,
        JobState = 5,
        ContainerMissing = 6,
        ContainerNotAdmitted = 7,
        ContainerOutsideZone = 8,
        ItemAbsent = 9,
        CountAboveHeld = 10,
    }

    /// <summary>The host's view of one named container, read once before any change.</summary>
    internal sealed class CraftContainerView
    {
        public bool Found { get; set; }
        public bool Admitted { get; set; }
        public string ObjId { get; set; } = string.Empty;
        public string ZoneId { get; set; } = string.Empty;
        public Func<string, int> HeldCount { get; set; }
    }

    /// <summary>The host's ledger and container facts for one craft job. Built by the host; the policy only reads it.</summary>
    internal sealed class CraftContainerDeltaFacts
    {
        /// <summary>The steam id that sent the delta.</summary>
        public ulong SenderSteamId { get; set; }
        /// <summary>The job's payer from the host's job record (0 when none).</summary>
        public ulong PayerSteamId { get; set; }
        /// <summary>The station's lease holder on the host (0 when none).</summary>
        public ulong LeaseHolderSteamId { get; set; }
        /// <summary>The station's current lease revision on the host.</summary>
        public uint CurrentLeaseRevision { get; set; }
        /// <summary>The lease revision the job started under.</summary>
        public uint JobLeaseRevision { get; set; }
        /// <summary>The host has a bound start for this operation on this station and recipe.</summary>
        public bool BoundStart { get; set; }
        /// <summary>The host has reserved this operation's completion (CompletionReplay).</summary>
        public bool Completed { get; set; }
        /// <summary>A cancel settlement for this job is in the Settled state.</summary>
        public bool Cancelled { get; set; }
        /// <summary>The operation key was already applied once on the host.</summary>
        public bool AlreadyApplied { get; set; }
        /// <summary>The station's zone id on the host.</summary>
        public string StationZoneId { get; set; } = string.Empty;
        /// <summary>Resolves a container by unique id on the host. Null means the host cannot see it.</summary>
        public Func<long, CraftContainerView> ResolveContainer { get; set; }
    }

    /// <summary>
    /// The host's admission rules for a craft container delta (part a). A delta is applied all or nothing, once per
    /// operation key, and only when the sender is the job's payer or holds the station's lease at the job's lease
    /// revision, and the job's state allows the change: a bound, uncancelled start for a consume, a reserved
    /// completion for a produce.
    /// </summary>
    internal static class CraftContainerDeltaPolicy
    {
        internal const int MaxEntries = 64;
        internal const int MaxCount = 100000;
        internal const int MaxTextBytes = 256;

        /// <summary>The once-only key of one craft iteration, from one sender, under one lease.</summary>
        internal static string OperationKey(ulong senderSteamId, long stationUniqueId, uint leaseRevision,
            string craftId, ulong operationId, ushort iteration)
        {
            return new StringBuilder()
                .Append(senderSteamId).Append('|').Append(stationUniqueId).Append('|').Append(leaseRevision)
                .Append('|').Append(craftId ?? string.Empty).Append('|').Append(operationId).Append('|')
                .Append(iteration).ToString();
        }

        /// <summary>The host's verdict for one delta. Mutates nothing; the caller applies all entries or none.</summary>
        internal static CraftContainerRefusal Evaluate(CraftContainerDeltaKind kind, IList<CraftContainerEntry> entries,
            CraftContainerDeltaFacts facts)
        {
            if (facts == null || entries == null || entries.Count == 0 || entries.Count > MaxEntries ||
                facts.ResolveContainer == null || string.IsNullOrEmpty(facts.StationZoneId) ||
                (kind != CraftContainerDeltaKind.Consume && kind != CraftContainerDeltaKind.Produce))
                return CraftContainerRefusal.Shape;

            bool wantRemove = kind == CraftContainerDeltaKind.Consume;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                CraftContainerEntry entry = entries[i];
                if (entry.ContainerUniqueId == 0 || entry.Remove != wantRemove ||
                    !IsText(entry.ContainerObjId) || !IsText(entry.ItemId) ||
                    entry.Count <= 0 || entry.Count > MaxCount)
                    return CraftContainerRefusal.Shape;
                if (!seen.Add(PairKey(entry.ContainerUniqueId, entry.ItemId, entry.Remove)))
                    return CraftContainerRefusal.Repeated;
            }

            // Once per operation key: a resend of an applied delta changes nothing.
            if (facts.AlreadyApplied) return CraftContainerRefusal.AlreadyApplied;
            if (!SenderIsAuthorized(facts)) return CraftContainerRefusal.NotSender;
            if (!JobStateAllows(kind, facts)) return CraftContainerRefusal.JobState;

            var required = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                CraftContainerEntry entry = entries[i];
                CraftContainerView view = facts.ResolveContainer(entry.ContainerUniqueId);
                if (view == null || !view.Found || view.HeldCount == null)
                    return CraftContainerRefusal.ContainerMissing;
                if (!view.Admitted)
                    return CraftContainerRefusal.ContainerNotAdmitted;
                if (!string.Equals(view.ZoneId, facts.StationZoneId, StringComparison.Ordinal))
                    return CraftContainerRefusal.ContainerOutsideZone;
                if (!string.Equals(view.ObjId, entry.ContainerObjId, StringComparison.Ordinal))
                    return CraftContainerRefusal.ContainerMissing;
                if (!entry.Remove) continue;

                string key = PairKey(entry.ContainerUniqueId, entry.ItemId, true);
                required.TryGetValue(key, out int total);
                total += entry.Count;
                required[key] = total;
                int held = view.HeldCount(entry.ItemId);
                if (held <= 0) return CraftContainerRefusal.ItemAbsent;
                if (total > held) return CraftContainerRefusal.CountAboveHeld;
            }
            return CraftContainerRefusal.None;
        }

        /// <summary>
        /// The sender is the job's payer, or holds the station's lease at the job's lease revision. The host records no
        /// worker, so a member that is neither is refused.
        /// </summary>
        internal static bool SenderIsAuthorized(CraftContainerDeltaFacts facts)
        {
            if (facts == null || facts.SenderSteamId == 0UL) return false;
            bool payer = facts.PayerSteamId != 0UL && facts.SenderSteamId == facts.PayerSteamId;
            bool holder = facts.LeaseHolderSteamId != 0UL && facts.SenderSteamId == facts.LeaseHolderSteamId &&
                          facts.CurrentLeaseRevision == facts.JobLeaseRevision;
            return payer || holder;
        }

        /// <summary>A consume needs a bound start that is not cancelled; a produce needs a reserved completion that is not cancelled.</summary>
        internal static bool JobStateAllows(CraftContainerDeltaKind kind, CraftContainerDeltaFacts facts)
        {
            if (facts == null || facts.Cancelled) return false;
            return kind == CraftContainerDeltaKind.Consume ? facts.BoundStart : facts.Completed;
        }

        /// <summary>The inverse of a change: removes become adds and adds become removes, with the same counts.</summary>
        internal static List<CraftContainerEntry> InvertForRestore(IList<CraftContainerEntry> applied)
        {
            var restore = new List<CraftContainerEntry>(applied?.Count ?? 0);
            if (applied == null) return restore;
            for (int i = 0; i < applied.Count; i++)
            {
                CraftContainerEntry entry = applied[i];
                entry.Remove = !entry.Remove;
                restore.Add(entry);
            }
            return restore;
        }

        private static string PairKey(long uniqueId, string itemId, bool remove) =>
            uniqueId.ToString() + "\u0001" + itemId + "\u0001" + (remove ? "r" : "a");

        private static bool IsText(string value) =>
            !string.IsNullOrEmpty(value) && Encoding.UTF8.GetByteCount(value) <= MaxTextBytes;
    }

    /// <summary>One shared container's counts before and after the native change, for the crafter-side planner.</summary>
    internal sealed class CraftContainerCount
    {
        public long Uid { get; set; }
        public string ObjId { get; set; } = string.Empty;
        /// <summary>Only shared containers take part. A personal inventory is never passed in as shared.</summary>
        public bool Shared { get; set; }
        public IDictionary<string, int> Before { get; set; }
        public IDictionary<string, int> After { get; set; }
    }

    /// <summary>
    /// The crafter-side planner (part a): the delta's removes and adds from the before and after counts of each shared
    /// container. A failed start plans nothing, because its ingredients go to the ground, not into a container.
    /// Pure: the production capture supplies the counts around the native start and around the finish outputs.
    /// </summary>
    internal static class CraftContainerDeltaPlanner
    {
        internal static List<CraftContainerEntry> Plan(IList<CraftContainerCount> containers, bool startFailed)
        {
            var plan = new List<CraftContainerEntry>();
            if (startFailed || containers == null) return plan;

            var ordered = new List<CraftContainerCount>();
            for (int i = 0; i < containers.Count; i++)
                if (containers[i] != null && containers[i].Shared) ordered.Add(containers[i]);
            ordered.Sort((a, b) => a.Uid.CompareTo(b.Uid));

            for (int c = 0; c < ordered.Count; c++)
            {
                CraftContainerCount container = ordered[c];
                var items = new SortedSet<string>(StringComparer.Ordinal);
                if (container.Before != null) foreach (string id in container.Before.Keys) items.Add(id);
                if (container.After != null) foreach (string id in container.After.Keys) items.Add(id);
                foreach (string id in items)
                {
                    int before = Count(container.Before, id);
                    int after = Count(container.After, id);
                    if (after == before) continue;
                    plan.Add(new CraftContainerEntry
                    {
                        ContainerUniqueId = container.Uid,
                        ContainerObjId = container.ObjId,
                        ItemId = id,
                        Count = Math.Abs(after - before),
                        Remove = after < before,
                    });
                }
            }
            return plan;
        }

        private static int Count(IDictionary<string, int> counts, string itemId)
        {
            if (counts == null) return 0;
            counts.TryGetValue(itemId, out int value);
            return value;
        }
    }

    /// <summary>
    /// The craft's hold on the shared containers it changes (part a). It mirrors <c>ZoneTakeHoldTable</c>: the containers
    /// stay out of this game's snapshots until the host answers, a refusal returns the exact inverse for restoring, an
    /// acceptance or the bound releases without restoring, and a session end clears. Holds write into the shared
    /// registry, so the one bound probe answers for them too.
    /// </summary>
    internal sealed class CraftContainerHoldTable
    {
        internal const double BoundSeconds = 10.0;

        private sealed class HoldRecord
        {
            public List<long> Uids;
            public List<CraftContainerEntry> Entries;
            public double DeadlineAt;
        }

        private readonly Dictionary<string, HoldRecord> holds = new Dictionary<string, HoldRecord>(StringComparer.Ordinal);
        private readonly SharedContainerHoldRegistry registry;

        internal CraftContainerHoldTable(SharedContainerHoldRegistry sharedRegistry)
        {
            registry = sharedRegistry ?? throw new ArgumentNullException(nameof(sharedRegistry));
        }

        internal int Count => holds.Count;

        /// <summary>Starts the hold for one craft operation. False for an empty change or a repeated key.</summary>
        internal bool Hold(string operationKey, IList<CraftContainerEntry> entries, double now)
        {
            if (entries == null || entries.Count == 0) return false;
            var uids = new List<long>(entries.Count);
            foreach (CraftContainerEntry entry in entries) uids.Add(entry.ContainerUniqueId);
            if (!HoldUids(operationKey, uids, now)) return false;
            return SetEntries(operationKey, entries);
        }

        /// <summary>
        /// Holds the named containers before the change is known (the native start or the native finish). Their entries
        /// are set later by <see cref="SetEntries"/>. False for an empty list or a repeated key.
        /// </summary>
        internal bool HoldUids(string operationKey, IList<long> uids, double now)
        {
            if (string.IsNullOrEmpty(operationKey) || uids == null || uids.Count == 0 || holds.ContainsKey(operationKey))
                return false;
            var copy = new List<long>(uids);
            holds.Add(operationKey, new HoldRecord { Uids = copy, Entries = new List<CraftContainerEntry>(), DeadlineAt = now + BoundSeconds });
            foreach (long uid in copy) registry.Add(uid);
            return true;
        }

        /// <summary>Sets the change a held operation sends; the entries' containers must have been held.</summary>
        internal bool SetEntries(string operationKey, IList<CraftContainerEntry> entries)
        {
            if (string.IsNullOrEmpty(operationKey) || entries == null || entries.Count == 0 ||
                !holds.TryGetValue(operationKey, out HoldRecord hold)) return false;
            foreach (CraftContainerEntry entry in entries)
                if (!hold.Uids.Contains(entry.ContainerUniqueId)) return false;
            hold.Entries = new List<CraftContainerEntry>(entries);
            return true;
        }

        /// <summary>The host accepted the change: the hold ends and nothing is restored.</summary>
        internal bool Accept(string operationKey) => Remove(operationKey, out _);

        /// <summary>The host refused the change: the hold ends and the exact inverse comes back for restoring.</summary>
        internal bool Refuse(string operationKey, out List<CraftContainerEntry> restore)
        {
            if (Remove(operationKey, out List<CraftContainerEntry> applied))
            {
                restore = InvertForRestore(applied);
                return true;
            }
            restore = new List<CraftContainerEntry>();
            return false;
        }

        /// <summary>Ends the holds past their bound, without restoring. Returns the released keys.</summary>
        internal int Expire(double now, List<string> released)
        {
            var due = new List<string>();
            foreach (KeyValuePair<string, HoldRecord> pair in holds)
                if (now >= pair.Value.DeadlineAt) due.Add(pair.Key);
            foreach (string key in due)
            {
                Remove(key, out _);
                released?.Add(key);
            }
            return due.Count;
        }

        /// <summary>Session end or a peer leaving: every craft hold ends, nothing is restored.</summary>
        internal void Clear()
        {
            foreach (HoldRecord hold in holds.Values)
                foreach (long uid in hold.Uids) registry.Release(uid);
            holds.Clear();
        }

        private static List<CraftContainerEntry> InvertForRestore(List<CraftContainerEntry> applied) =>
            CraftContainerDeltaPolicy.InvertForRestore(applied);

        private bool Remove(string operationKey, out List<CraftContainerEntry> entries)
        {
            entries = null;
            if (!holds.TryGetValue(operationKey, out HoldRecord hold)) return false;
            holds.Remove(operationKey);
            entries = hold.Entries;
            foreach (long uid in hold.Uids) registry.Release(uid);
            return true;
        }
    }
}
