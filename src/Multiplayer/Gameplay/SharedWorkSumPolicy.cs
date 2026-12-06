using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Why the host refused one work delta.</summary>
    internal enum SharedWorkRefusal : byte
    {
        None = 0,
        SessionNotCurrent = 1,
        SenderNotAdmitted = 2,
        WrongIncarnation = 3,
        UnknownTarget = 4,
        ObjIdMismatch = 5,
        PlayerTarget = 6,
        MobTarget = 7,
        PersonalTarget = 8,
        NotOrdinary = 9,
        TargetNotShared = 10,
        Untracked = 11,
        DeadTarget = 12,
        NonPositiveAmount = 13,
        AlreadySummed = 14,
        StaleSequence = 15,
        ContributorLimit = 16,
    }

    /// <summary>What the host knows about the object a delta names, from its live copy.</summary>
    internal struct SharedWorkTargetFacts
    {
        public bool Exists;
        public string ObjId;
        public bool IsPlayer;
        public bool IsMob;
        public bool IsPersonal;
        public bool IsOrdinary;
        public bool IsShared;
    }

    /// <summary>The session facts a delta is checked against.</summary>
    internal struct SharedWorkContext
    {
        public bool SessionCurrent;
        public ulong CurrentIncarnation;
        public ulong HostSteamId;
        public bool SenderAdmitted;
    }

    /// <summary>The outcome of one delta: refused with a reason, or summed with the HP it moved.</summary>
    internal struct SharedWorkResult
    {
        public SharedWorkRefusal Refusal;
        public bool Summed;
        public float HpBefore;
        public float HpAfter;
        /// <summary>True for the one delta that takes the host's HP from above zero to zero.</summary>
        public bool Finished;
        /// <summary>The finisher's Steam ID (the sender of the finishing delta), 0 when none.</summary>
        public ulong Finisher;
        public bool FinisherIsHost;
    }

    /// <summary>One of the member's own work deltas, for the overlay.</summary>
    internal struct SharedWorkPendingWork
    {
        public uint Sequence;
        public float Amount;
    }

    /// <summary>
    /// The host's sum of members' work on shared ordinary objects (part a, pure).
    /// It keeps one HP per tracked object and, per contributor, the last work
    /// sequence it summed. A delta is summed once: a repeated or older sequence
    /// is refused. Nothing here is wired into product code yet.
    /// </summary>
    internal sealed class SharedWorkSumPolicy
    {
        /// <summary>Most shared objects the host tracks at once.</summary>
        internal const int MaximumTargets = 64;

        /// <summary>A record with no work for this long, and no HP still to broadcast, is released.</summary>
        internal const float IdleReleaseSeconds = 60f;

        /// <summary>A record worked within this many seconds is active; only older records can be evicted for the bound.</summary>
        internal const float ActiveSeconds = 5f;

        private sealed class Record
        {
            public long Uid;
            public string ObjId;
            public ulong Incarnation;
            public float Hp;
            public bool Dead;
            public ulong Finisher;
            // True while the host's HP has changed and has not been broadcast yet.
            public bool Dirty;
            public float LastActivity;
            public readonly Dictionary<ulong, uint> LastSummed = new Dictionary<ulong, uint>();
        }

        private readonly Dictionary<long, Record> records = new Dictionary<long, Record>();

        /// <summary>The object id of the record the last Track evicted for the bound, or -1 when none.</summary>
        internal long LastEvicted { get; private set; } = -1L;

        internal int TargetCount => records.Count;

        /// <summary>
        /// Starts tracking a shared ordinary object at its current HP. At the bound,
        /// the oldest record that has been idle for <see cref="ActiveSeconds"/> and has
        /// nothing to broadcast is released first (see <see cref="LastEvicted"/>); when
        /// every record is active, the object is refused.
        /// </summary>
        internal bool Track(long uid, string objId, ulong incarnation, float hp, float now = 0f)
        {
            LastEvicted = -1L;
            if (uid <= 0L || string.IsNullOrEmpty(objId) || incarnation == 0UL ||
                float.IsNaN(hp) || float.IsInfinity(hp) || hp <= 0f)
                return false;
            if (records.ContainsKey(uid))
                return records[uid].Incarnation == incarnation && records[uid].ObjId == objId;
            if (records.Count >= MaximumTargets)
            {
                if (!EvictOldestIdle(now, out long evicted))
                    return false;
                LastEvicted = evicted;
            }

            records[uid] = new Record { Uid = uid, ObjId = objId, Incarnation = incarnation, Hp = hp, Dirty = true, LastActivity = now };
            return true;
        }

        // The oldest record idle for ActiveSeconds with nothing to broadcast.
        private bool EvictOldestIdle(float now, out long evicted)
        {
            evicted = -1L;
            Record oldest = null;
            foreach (Record record in records.Values)
            {
                if (record.Dirty || now - record.LastActivity < ActiveSeconds)
                    continue;
                if (oldest == null || record.LastActivity < oldest.LastActivity)
                    oldest = record;
            }
            if (oldest == null)
                return false;
            evicted = oldest.Uid;
            records.Remove(oldest.Uid);
            return true;
        }

        /// <summary>Releases one record (its object died, was destroyed or was replaced). True when one was released.</summary>
        internal bool Release(long uid) => records.Remove(uid);

        /// <summary>Releases every record idle for IdleReleaseSeconds with nothing to broadcast; adds each uid to <paramref name="released"/>.</summary>
        internal void ReleaseIdle(float now, List<long> released)
        {
            var due = new List<long>();
            foreach (Record record in records.Values)
            {
                if (!record.Dirty && now - record.LastActivity >= IdleReleaseSeconds)
                    due.Add(record.Uid);
            }
            foreach (long uid in due)
            {
                records.Remove(uid);
                released?.Add(uid);
            }
        }

        /// <summary>The host's HP for <paramref name="uid"/> was broadcast; the record is no longer dirty.</summary>
        internal void MarkBroadcast(long uid)
        {
            if (records.TryGetValue(uid, out Record record))
                record.Dirty = false;
        }

        /// <summary>Adds the uids of the records whose HP has not been broadcast yet.</summary>
        internal void DirtyUids(List<long> into)
        {
            foreach (Record record in records.Values)
            {
                if (record.Dirty)
                    into.Add(record.Uid);
            }
        }

        /// <summary>Adds every tracked uid.</summary>
        internal void Uids(List<long> into)
        {
            foreach (Record record in records.Values)
                into.Add(record.Uid);
        }

        /// <summary>The object id a record was tracked with, and its HP and death.</summary>
        internal bool TryReadRecord(long uid, out string objId, out float hp, out bool dead)
        {
            objId = null;
            hp = 0f;
            dead = false;
            if (!records.TryGetValue(uid, out Record record))
                return false;
            objId = record.ObjId;
            hp = record.Hp;
            dead = record.Dead;
            return true;
        }

        /// <summary>Stops tracking an object, for example when it is removed.</summary>
        internal void Untrack(long uid) => records.Remove(uid);

        /// <summary>Clears every record, for example at a session change.</summary>
        internal void Reset() => records.Clear();

        /// <summary>Drops one departed peer's contributor entries from every record.</summary>
        internal void ForgetActor(ulong steamId)
        {
            if (steamId == 0UL)
                return;
            foreach (Record record in records.Values)
                record.LastSummed.Remove(steamId);
        }

        /// <summary>
        /// Sets the host's canonical HP for a non-work write (for example a
        /// replacement that keeps the object id). Only a finite value above zero
        /// on a live record; anything else is refused.
        /// </summary>
        internal bool SetHp(long uid, float hp, float now = 0f)
        {
            if (!records.TryGetValue(uid, out Record record) || record.Dead ||
                float.IsNaN(hp) || float.IsInfinity(hp) || hp <= 0f)
                return false;
            record.Hp = hp;
            record.Dirty = true;
            record.LastActivity = now;
            return true;
        }

        /// <summary>
        /// Whether the host tracks the object, and if so whether it has finished
        /// and by whom. An untracked object is not a shared-work object.
        /// </summary>
        internal bool TryReadFinish(long uid, out bool tracked, out bool dead, out ulong finisher)
        {
            tracked = false;
            dead = false;
            finisher = 0UL;
            if (!records.TryGetValue(uid, out Record record))
                return false;
            tracked = true;
            dead = record.Dead;
            finisher = record.Finisher;
            return true;
        }

        /// <summary>The host's HP for a tracked object, and whether the host has finished it.</summary>
        internal bool TryRead(long uid, out float hp, out bool dead)
        {
            hp = 0f;
            dead = false;
            if (!records.TryGetValue(uid, out Record record))
                return false;
            hp = record.Hp;
            dead = record.Dead;
            return true;
        }

        /// <summary>
        /// Sums one delta from <paramref name="sender"/> (a member, or the host for
        /// its own work). The checks run in a fixed order and each refusal leaves
        /// every record unchanged.
        /// </summary>
        internal SharedWorkResult Apply(SharedWorkDeltaFrame delta, ulong sender, SharedWorkContext ctx,
            SharedWorkTargetFacts facts, float now = 0f)
        {
            var result = new SharedWorkResult();
            if (!ctx.SessionCurrent)
                return Refuse(result, SharedWorkRefusal.SessionNotCurrent);
            if (sender == 0UL || !ctx.SenderAdmitted)
                return Refuse(result, SharedWorkRefusal.SenderNotAdmitted);
            if (delta.Incarnation != ctx.CurrentIncarnation)
                return Refuse(result, SharedWorkRefusal.WrongIncarnation);
            if (!facts.Exists)
                return Refuse(result, SharedWorkRefusal.UnknownTarget);
            if (facts.ObjId != delta.TargetObjId)
                return Refuse(result, SharedWorkRefusal.ObjIdMismatch);
            if (facts.IsPlayer)
                return Refuse(result, SharedWorkRefusal.PlayerTarget);
            if (facts.IsMob)
                return Refuse(result, SharedWorkRefusal.MobTarget);
            if (facts.IsPersonal)
                return Refuse(result, SharedWorkRefusal.PersonalTarget);
            if (!facts.IsOrdinary)
                return Refuse(result, SharedWorkRefusal.NotOrdinary);
            if (!facts.IsShared)
                return Refuse(result, SharedWorkRefusal.TargetNotShared);
            if (!records.TryGetValue(delta.TargetUniqueId, out Record record))
                return Refuse(result, SharedWorkRefusal.Untracked);
            if (record.Incarnation != delta.Incarnation)
                return Refuse(result, SharedWorkRefusal.WrongIncarnation);
            if (record.Dead)
                return Refuse(result, SharedWorkRefusal.DeadTarget);
            if (!(delta.Amount > 0f))
                return Refuse(result, SharedWorkRefusal.NonPositiveAmount);

            uint last;
            bool known = record.LastSummed.TryGetValue(sender, out last);
            if (known && delta.Sequence == last)
                return Refuse(result, SharedWorkRefusal.AlreadySummed);
            if (known && delta.Sequence < last)
                return Refuse(result, SharedWorkRefusal.StaleSequence);
            if (!known && record.LastSummed.Count >= SharedWorkFrameCodec.MaximumContributors)
                return Refuse(result, SharedWorkRefusal.ContributorLimit);

            float before = record.Hp;
            float after = before - delta.Amount;
            if (after < 0f)
                after = 0f;
            record.Hp = after;
            record.LastSummed[sender] = delta.Sequence;
            record.Dirty = true;
            record.LastActivity = now;

            result.Summed = true;
            result.HpBefore = before;
            result.HpAfter = after;
            if (before > 0f && after <= 0f)
            {
                record.Dead = true;
                record.Finisher = sender;
                result.Finished = true;
                result.Finisher = sender;
                result.FinisherIsHost = sender == ctx.HostSteamId;
            }
            return result;
        }

        /// <summary>The contributors of one object, in ascending Steam ID order, for the host's HP frame.</summary>
        internal SharedWorkContributor[] ContributorsOf(long uid)
        {
            if (!records.TryGetValue(uid, out Record record))
                return new SharedWorkContributor[0];
            var ids = new List<ulong>(record.LastSummed.Keys);
            ids.Sort();
            var list = new SharedWorkContributor[ids.Count];
            for (int i = 0; i < ids.Count; i++)
            {
                list[i] = new SharedWorkContributor { SteamId = ids[i], LastSequence = record.LastSummed[ids[i]] };
            }
            return list;
        }

        private static SharedWorkResult Refuse(SharedWorkResult result, SharedWorkRefusal refusal)
        {
            result.Refusal = refusal;
            return result;
        }
    }

    /// <summary>
    /// A member's own work on one shared ordinary object (part b1, pure). Work is
    /// added as it is done. A flush sends at most one delta, with the next
    /// sequence. A refused send keeps the work and consumes no sequence, so the
    /// work folds into the next delta. The member keeps its last 64 sent deltas
    /// until the host confirms them, for the overlay.
    /// </summary>
    internal sealed class SharedWorkMemberLedger
    {
        /// <summary>Most sent, unconfirmed deltas kept for the overlay.</summary>
        internal const int MaximumSent = 64;

        private readonly SharedWorkPendingWork[] sent = new SharedWorkPendingWork[MaximumSent];
        private int sentCount;
        private uint lastSequence;
        private float pending;

        internal SharedWorkMemberLedger(long uid, string objId, ulong incarnation)
        {
            Uid = uid;
            ObjId = objId;
            Incarnation = incarnation;
        }

        internal long Uid { get; }
        internal string ObjId { get; }
        internal ulong Incarnation { get; }
        internal uint LastSequence => lastSequence;
        internal float Pending => pending;
        internal int SentCount => sentCount;

        /// <summary>When the member last did work on the object.</summary>
        internal float LastWork { get; private set; }

        /// <summary>Adds work done on the object. Only a finite, positive amount is kept.</summary>
        internal void AddWork(float amount, float now = 0f)
        {
            if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
                return;
            pending += amount;
            LastWork = now;
        }

        /// <summary>No unsent work, no unconfirmed delta, and no work for <paramref name="idleSeconds"/>.</summary>
        internal bool IsIdle(float now, float idleSeconds) =>
            pending <= 0f && sentCount == 0 && now - LastWork >= idleSeconds;

        /// <summary>
        /// Sends at most one delta with the next sequence. <paramref name="send"/>
        /// returns whether the transport accepted it; a refused send changes nothing.
        /// </summary>
        internal bool TryFlush(Func<SharedWorkDeltaFrame, bool> send)
        {
            if (send == null || !(pending > 0f) || lastSequence == uint.MaxValue)
                return false;
            float amount = pending > SharedWorkFrameCodec.MaximumAmount
                ? SharedWorkFrameCodec.MaximumAmount
                : pending;
            uint sequence = lastSequence + 1U;
            var frame = new SharedWorkDeltaFrame
            {
                Incarnation = Incarnation,
                Sequence = sequence,
                TargetUniqueId = Uid,
                TargetObjId = ObjId,
                Amount = amount,
            };
            if (!send(frame))
                return false;

            lastSequence = sequence;
            pending -= amount;
            if (pending < 0f)
                pending = 0f;
            if (sentCount == MaximumSent)
            {
                Array.Copy(sent, 1, sent, 0, MaximumSent - 1);
                sentCount--;
            }
            sent[sentCount++] = new SharedWorkPendingWork { Sequence = sequence, Amount = amount };
            return true;
        }

        /// <summary>Forgets the sent deltas the host has summed (sequence at or below the confirmed one).</summary>
        internal void Confirm(uint confirmedSequence)
        {
            int kept = 0;
            for (int i = 0; i < sentCount; i++)
            {
                if (sent[i].Sequence > confirmedSequence)
                    sent[kept++] = sent[i];
            }
            sentCount = kept;
        }

        /// <summary>
        /// The HP to show: the host's HP minus this member's sent work the host has
        /// not confirmed, minus its unsent work. Never below zero.
        /// </summary>
        internal float DisplayedHp(float hostHp, uint confirmedSequence)
        {
            var unconfirmed = new SharedWorkPendingWork[sentCount];
            Array.Copy(sent, unconfirmed, sentCount);
            float shown = SharedWorkOverlay.Displayed(hostHp, confirmedSequence, unconfirmed) - pending;
            return shown < 0f ? 0f : shown;
        }
    }

    /// <summary>The member's rules for the shared-work overlay and for peers' absolute writes (part a, pure).</summary>
    internal static class SharedWorkOverlay
    {
        /// <summary>
        /// The HP a member shows: the host's HP minus its own work whose sequence is
        /// above the last one the host summed for it. Work the host has summed is
        /// already in the host's HP, so the value does not change when the host
        /// catches up, and it never shows more HP than the last host value minus the
        /// member's unconfirmed work. Never below zero.
        /// </summary>
        internal static float Displayed(float hostHp, uint confirmedSequence, SharedWorkPendingWork[] ownDeltas)
        {
            float shown = hostHp;
            if (ownDeltas != null)
            {
                for (int i = 0; i < ownDeltas.Length; i++)
                {
                    if (ownDeltas[i].Sequence > confirmedSequence)
                        shown -= ownDeltas[i].Amount;
                }
            }
            return shown < 0f ? 0f : shown;
        }

        /// <summary>The last sequence the host summed for one member, 0 when the host names none.</summary>
        internal static uint ConfirmedSequenceFor(SharedWorkContributor[] contributors, ulong steamId)
        {
            if (contributors == null)
                return 0U;
            for (int i = 0; i < contributors.Length; i++)
            {
                if (contributors[i].SteamId == steamId)
                    return contributors[i].LastSequence;
            }
            return 0U;
        }
    }

    /// <summary>Which absolute HP writes a peer takes for a shared ordinary object (part a, pure).</summary>
    internal static class SharedWorkPeerRule
    {
        /// <summary>
        /// A shared ordinary object's absolute HP comes from the host only. Any other
        /// object keeps its existing rule, which this does not change.
        /// </summary>
        internal static bool AcceptsAbsoluteHp(bool sharedWorkObject, bool senderIsHost) =>
            !sharedWorkObject || senderIsHost;
    }
}
