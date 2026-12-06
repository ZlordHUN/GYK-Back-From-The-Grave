using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a player's remove click does to a shared timed removal (decisions 107 and 109). Start and Cancel are requests
    /// to the host; the member never starts, cancels, refunds or completes the removal locally.
    /// </summary>
    internal enum TimedRemovalAction : byte
    {
        /// <summary>The native call runs (a personal object, or no shared timed removal).</summary>
        Native = 0,
        /// <summary>A start request is sent to the host.</summary>
        Start = 1,
        /// <summary>A cancel request is sent to the host (anyone may cancel, decision 109).</summary>
        Cancel = 2,
        /// <summary>A request for this object is still waiting for the host; nothing is sent again.</summary>
        Hold = 3,
        /// <summary>Nothing is sent: the object names no incarnation the member can address.</summary>
        Skip = 4
    }

    /// <summary>The facts a host checks a timed start or cancel request against.</summary>
    internal struct TimedRemovalFacts
    {
        internal bool SenderAdmitted;
        internal bool Present;
        internal bool SharedTarget;
        internal bool RevisionMatches;
        /// <summary>The object's removal is a timed craft (not an immediate branch).</summary>
        internal bool Timed;
        /// <summary>The object's removal is running now (is_removing).</summary>
        internal bool Removing;
    }

    /// <summary>
    /// Which copy of a cancelled removal may start a queued station craft. The native CancelRemovalCraft runs End(), whose
    /// TryStartCraftFromQueue starts the next queued craft; that start is the host's, under its craft lease. A member's
    /// mirror of the cancel clears the removal state only and never starts a queued craft.
    /// </summary>
    internal static class RemovalCancelRules
    {
        internal const bool MemberMirrorStartsQueuedCraft = false;
        internal const bool HostNativeCancelStartsQueuedCraft = true;

        /// <summary>The queued crafts left after a cancel, and how many of them start, on a copy of the given kind.</summary>
        internal static void Apply(bool hostCopy, int queuedBefore, out int queuedAfter, out int started)
        {
            bool starts = hostCopy ? HostNativeCancelStartsQueuedCraft : MemberMirrorStartsQueuedCraft;
            started = starts && queuedBefore > 0 ? 1 : 0;
            queuedAfter = queuedBefore - started;
        }
    }

    /// <summary>One contributor's last summed work sequence on a removal.</summary>
    internal struct RemovalContributor
    {
        internal ulong SteamId;
        internal uint LastSequence;
    }

    /// <summary>Why the host refused one removal work delta.</summary>
    internal enum RemovalWorkRefusal : byte
    {
        None = 0,
        NonPositiveAmount = 1,
        NotTracked = 2,
        StaleIncarnation = 3,
        Duplicate = 4,
        TooManyTargets = 5,
        Malformed = 6
    }

    /// <summary>
    /// Decisions 107 and 109: the timed removal rules. A timed removal is any removal craft that is not an immediate
    /// branch (RemovalRules.Classify) and is not already running for the cancel check. The rules are pure: the native
    /// calls live in SpawnSync.TimedRemoval.cs and CombatSync.Dismantle.cs.
    /// </summary>
    internal static class TimedRemovalRules
    {
        /// <summary>
        /// Whether the object's removal is a timed craft: a dismantle definition exists and is not locked, and the
        /// branch is not one of the two immediate branches (RemovalRules.Classify). A "_place" object without its put
        /// definition falls through to the timed craft, as native MarkForRemoval does.
        /// </summary>
        internal static bool IsTimedDefinition(RemovalReading reading)
        {
            if (!reading.RemoveDefinitionPresent || reading.Locked) return false;
            bool immediate = reading.PlaceSuffix ? reading.PutDefinitionPresent : reading.RemoveWithoutHpWork;
            return !immediate;
        }

        /// <summary>
        /// The member's order for a shared timed removal. A remove click on a running removal is a cancel request, on an
        /// idle one a start request. A request still waiting for the host is held; nothing is sent until its deadline.
        /// </summary>
        internal static TimedRemovalAction DecideMember(bool sharedTimed, bool hasIncarnation, bool pending, bool removing)
        {
            if (!sharedTimed) return TimedRemovalAction.Native;
            if (!hasIncarnation) return TimedRemovalAction.Skip;
            if (pending) return TimedRemovalAction.Hold;
            return removing ? TimedRemovalAction.Cancel : TimedRemovalAction.Start;
        }

        /// <summary>
        /// The host's order for a timed start (cancel false) or cancel (cancel true), first failing check wins. A retry of
        /// an applied operation is answered as done. Only Apply records the operation.
        /// </summary>
        internal static RemovalHostVerdict DecideTimed(RemovalLedger ledger, ulong sender, long opId, long uniqueId,
            bool cancel, TimedRemovalFacts facts, out RemovalRefusal refusal)
        {
            refusal = RemovalRefusal.None;
            if (!facts.SenderAdmitted) return Refuse(RemovalRefusal.Sender, out refusal);
            if (ledger.TryGetTarget(sender, opId, out long recorded))
            {
                if (recorded == uniqueId) return RemovalHostVerdict.AlreadyDone;
                return Refuse(RemovalRefusal.Malformed, out refusal);
            }
            if (!facts.Present) return Refuse(RemovalRefusal.Gone, out refusal);
            if (!facts.SharedTarget) return Refuse(RemovalRefusal.Personal, out refusal);
            if (!facts.RevisionMatches) return Refuse(RemovalRefusal.StaleRevision, out refusal);
            if (!facts.Timed) return Refuse(RemovalRefusal.NotImmediate, out refusal);
            if (facts.Removing != cancel) return Refuse(RemovalRefusal.NotRemoving, out refusal);

            ledger.Record(sender, opId, uniqueId);
            return RemovalHostVerdict.Apply;
        }

        private static RemovalHostVerdict Refuse(RemovalRefusal reason, out RemovalRefusal refusal)
        {
            refusal = reason;
            return RemovalHostVerdict.Refused;
        }
    }

    /// <summary>
    /// The host's sum of dismantling work on the removals it runs. Each delta is summed once per contributor and work
    /// sequence; a contributor's sequence never goes back. The host adds an applied amount to the object's progress.
    /// Bounded by MaximumTargets; a record is dropped when its removal ends.
    /// </summary>
    internal sealed class RemovalWorkSum
    {
        internal const int MaximumTargets = 64;
        internal const float MaximumAmount = 1f;

        private sealed class Record
        {
            internal uint Incarnation;
            internal readonly Dictionary<ulong, uint> LastSequence = new Dictionary<ulong, uint>();
        }

        private readonly Dictionary<long, Record> records = new Dictionary<long, Record>();

        internal int Count => records.Count;

        internal IEnumerable<long> Uids => records.Keys;

        /// <summary>Starts tracking a removal of this incarnation. False when the table is full.</summary>
        internal bool Track(long uniqueId, uint incarnation)
        {
            if (records.TryGetValue(uniqueId, out Record existing))
            {
                if (existing.Incarnation == incarnation) return true;
                records.Remove(uniqueId);
            }
            if (records.Count >= MaximumTargets) return false;
            records[uniqueId] = new Record { Incarnation = incarnation };
            return true;
        }

        internal void Untrack(long uniqueId) => records.Remove(uniqueId);

        /// <summary>A departed member's sequences are forgotten on every removal, so a member that rejoins is summed afresh.</summary>
        internal void ForgetSender(ulong sender)
        {
            foreach (Record record in records.Values) record.LastSequence.Remove(sender);
        }

        /// <summary>Drops every record when SpawnSync is enabled or disabled.</summary>
        internal void Clear() => records.Clear();

        internal bool IsTracked(long uniqueId, uint incarnation) =>
            records.TryGetValue(uniqueId, out Record record) && record.Incarnation == incarnation;

        /// <summary>Sums one delta once. The applied amount is the delta's amount, or zero when refused.</summary>
        internal RemovalWorkRefusal Apply(long uniqueId, uint incarnation, ulong sender, uint sequence, float amount)
        {
            if (!(amount > 0f) || amount > MaximumAmount) return RemovalWorkRefusal.NonPositiveAmount;
            if (!records.TryGetValue(uniqueId, out Record record)) return RemovalWorkRefusal.NotTracked;
            if (record.Incarnation != incarnation) return RemovalWorkRefusal.StaleIncarnation;
            if (record.LastSequence.TryGetValue(sender, out uint last) && sequence <= last)
                return RemovalWorkRefusal.Duplicate;
            record.LastSequence[sender] = sequence;
            return RemovalWorkRefusal.None;
        }

        /// <summary>The contributors' last summed sequences on a removal, for the host's broadcast.</summary>
        internal List<RemovalContributor> ContributorsOf(long uniqueId, int maximum)
        {
            var list = new List<RemovalContributor>();
            if (!records.TryGetValue(uniqueId, out Record record)) return list;
            foreach (KeyValuePair<ulong, uint> pair in record.LastSequence)
            {
                if (list.Count >= maximum) break;
                list.Add(new RemovalContributor { SteamId = pair.Key, LastSequence = pair.Value });
            }
            return list;
        }
    }
}
