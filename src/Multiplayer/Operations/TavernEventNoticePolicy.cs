using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The member's side of a tavern event notice (decision 113, note FY). The member copy is reached through
    /// <see cref="ITavernEventNoticeMember"/>, so the policy is portable; the game's adapter is the only place that calls the
    /// native tavern engine and the world.
    /// </summary>
    internal interface ITavernEventNoticeMember
    {
        /// <summary>PlayersTavernEngine.visitors_temporarily_removed on this copy.</summary>
        bool VisitorsRemoved { get; }

        /// <summary>PlayersTavernEngine.TemporarilyRemoveVisitors on this copy. False when the engine is not running.</summary>
        bool TryRemoveVisitors();

        /// <summary>PlayersTavernEngine.PlaceVisitorsBackAfterEvent on this copy. False when the engine is not running.</summary>
        bool TryPlaceVisitorsBack();

        /// <summary>
        /// Sets the flags on this copy's object with the shared identity: is_in_event and is_custom_anim, each to 1 when its bit is set.
        /// False, with no change, when the object does not exist on this copy yet.
        /// </summary>
        bool TrySetFlags(long uniqueId, byte flags);
    }

    /// <summary>
    /// What a member's notice record does (decision 113, note FY and the owner's refinements). Each notice is applied once: its
    /// sequence must be above the last applied one in this session epoch, and the sender must be the host. A visitor flag entry for an
    /// object that does not exist yet is held, for at most <see cref="DeferSeconds"/>, and then dropped with one log line.
    /// </summary>
    internal sealed class TavernEventNoticeMemberPlan
    {
        /// <summary>The bound on a held flag entry, in seconds. Pinned by the tests.</summary>
        public const float DeferSeconds = 10f;

        private readonly Dictionary<long, PendingFlags> pending = new Dictionary<long, PendingFlags>();
        private ulong lastEpoch;
        private ulong lastSequence;
        private bool expiryLogged;

        /// <summary>The entries still held for a spawn that has not arrived.</summary>
        public int PendingCount => pending.Count;

        /// <summary>True once an expired entry has been logged. The log line is written once per plan.</summary>
        public bool ExpiryLogged => expiryLogged;

        /// <summary>
        /// Applies one notice record to the member copy. Returns true when the record was applied (its sequence is recorded), false when
        /// it is refused or undecodable; nothing changes then. Held entries are retried first, and expired ones dropped.
        /// </summary>
        public bool Accept(ITavernEventNoticeMember member, bool senderIsHost, ulong currentEpoch, byte[] record, float now,
            Action<string> logExpiry)
        {
            if (member == null)
                return false;
            Drain(member, now, logExpiry);
            if (!TavernEventNoticeWire.TryDecode(record, out byte operation, out ulong epoch, out ulong sequence,
                    out List<TavernEventNoticeWire.Entry> entries))
                return false;
            ulong last = epoch == lastEpoch ? lastSequence : 0UL;
            if (ZombieWorkerMemberNoticePolicy.Decide(senderIsHost, epoch, currentEpoch, sequence, last) !=
                ZombieWorkerNoticeVerdict.Apply)
                return false;

            switch (operation)
            {
                case TavernEventNoticeWire.RemoveOperation:
                    if (!member.VisitorsRemoved)
                        member.TryRemoveVisitors();
                    break;
                case TavernEventNoticeWire.PlaceBackOperation:
                    if (member.VisitorsRemoved)
                        member.TryPlaceVisitorsBack();
                    break;
                case TavernEventNoticeWire.SpawnOperation:
                    foreach (TavernEventNoticeWire.Entry entry in entries)
                        HoldOrSet(member, entry, now);
                    break;
                default:
                    return false;
            }

            lastEpoch = epoch;
            lastSequence = sequence;
            return true;
        }

        /// <summary>Retries every held entry, and drops the ones whose bound has run out (logged once per plan).</summary>
        public void Drain(ITavernEventNoticeMember member, float now, Action<string> logExpiry)
        {
            if (member == null || pending.Count == 0)
                return;
            var ids = new List<long>(pending.Keys);
            foreach (long id in ids)
            {
                PendingFlags held = pending[id];
                if (member.TrySetFlags(id, held.Flags))
                {
                    pending.Remove(id);
                    continue;
                }

                if (now >= held.Deadline)
                {
                    pending.Remove(id);
                    if (!expiryLogged)
                    {
                        expiryLogged = true;
                        if (logExpiry != null)
                            logExpiry("Tavern event notice: a visitor flag was not applied within " + DeferSeconds +
                                " s (its object did not arrive); the entry was dropped.");
                    }
                }
            }
        }

        private void HoldOrSet(ITavernEventNoticeMember member, TavernEventNoticeWire.Entry entry, float now)
        {
            if (member.TrySetFlags(entry.UniqueId, entry.Flags))
                return;
            if (pending.TryGetValue(entry.UniqueId, out PendingFlags held))
                pending[entry.UniqueId] = new PendingFlags((byte)(held.Flags | entry.Flags), held.Deadline);
            else
                pending[entry.UniqueId] = new PendingFlags(entry.Flags, now + DeferSeconds);
        }

        private struct PendingFlags
        {
            public PendingFlags(byte flags, float deadline)
            {
                Flags = flags;
                Deadline = deadline;
            }

            public byte Flags { get; }
            public float Deadline { get; }
        }
    }
}
