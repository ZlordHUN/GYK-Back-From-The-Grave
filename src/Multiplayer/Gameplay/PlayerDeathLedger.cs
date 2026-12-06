using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum PlayerDeathLedgerVerdict
    {
        Applied,
        Duplicate,
        RefusedNotAdmitted,
        RefusedInactiveSession,
        RefusedNotVictim,
        RefusedInvalidDeath
    }

    // Pure record of which personal death penalties have been applied. It holds
    // no game types. A caller applies a penalty only for Applied, and only to the
    // character named by the victim. The host's ledger is written into the campaign
    // records and restored through TryRestoreApplied; a restored game starts with
    // the applied deaths of its last checkpoint.
    // A death is keyed by the victim, its death number and the nonce the victim
    // drew for it, so an unfinished death never collides with the next one.
    internal sealed class PlayerDeathLedger
    {
        private readonly HashSet<AppliedDeathRecord> applied = new HashSet<AppliedDeathRecord>();

        internal int AppliedCount => applied.Count;

        internal bool Contains(ulong victimSteamId, int deathCounter) =>
            Contains(victimSteamId, deathCounter, 0UL);

        internal bool Contains(ulong victimSteamId, int deathCounter, ulong nonce) =>
            applied.Contains(new AppliedDeathRecord(victimSteamId, deathCounter, nonce));

        // The nonce-less form keys a death by its counter alone (nonce zero).
        internal PlayerDeathLedgerVerdict Record(
            bool actorAdmitted,
            ulong authenticatedActorSteamId,
            ulong activeSessionId,
            ulong reportSessionId,
            ulong victimSteamId,
            int deathCounter)
        {
            return Record(actorAdmitted, authenticatedActorSteamId, activeSessionId, reportSessionId,
                victimSteamId, deathCounter, 0UL);
        }

        // A report is recorded only when the authenticated actor is admitted,
        // the report comes from the active session, the actor is the victim,
        // and the death is well formed. Any other input changes nothing.
        // A replayed report for an already applied (victim, counter, nonce) is a
        // duplicate, including one that arrives after a reconnect.
        internal PlayerDeathLedgerVerdict Record(
            bool actorAdmitted,
            ulong authenticatedActorSteamId,
            ulong activeSessionId,
            ulong reportSessionId,
            ulong victimSteamId,
            int deathCounter,
            ulong nonce)
        {
            if (!actorAdmitted || authenticatedActorSteamId == 0UL)
                return PlayerDeathLedgerVerdict.RefusedNotAdmitted;
            if (activeSessionId == 0UL || reportSessionId != activeSessionId)
                return PlayerDeathLedgerVerdict.RefusedInactiveSession;
            if (victimSteamId == 0UL || deathCounter < 1)
                return PlayerDeathLedgerVerdict.RefusedInvalidDeath;
            if (victimSteamId != authenticatedActorSteamId)
                return PlayerDeathLedgerVerdict.RefusedNotVictim;
            if (!applied.Add(new AppliedDeathRecord(victimSteamId, deathCounter, nonce)))
                return PlayerDeathLedgerVerdict.Duplicate;
            return PlayerDeathLedgerVerdict.Applied;
        }

        /// <summary>
        /// Every applied death, as (victim, death number, nonce), in no particular order. The host writes these
        /// into the campaign records so a restored host still answers Duplicate for each death it applied.
        /// </summary>
        internal void CopyApplied(List<AppliedDeathRecord> into)
        {
            if (into == null) throw new ArgumentNullException(nameof(into));
            into.Clear();
            foreach (var key in applied) into.Add(key);
        }

        /// <summary>
        /// Restores applied deaths into an empty ledger. Each key is a death whose penalty was already applied, so
        /// a replayed report for it answers Duplicate. Refuses, and changes nothing, when the ledger already holds
        /// a death, a key is malformed or a key repeats.
        /// </summary>
        internal bool TryRestoreApplied(IReadOnlyList<AppliedDeathRecord> keys)
        {
            if (keys == null || applied.Count != 0) return false;
            var seen = new HashSet<AppliedDeathRecord>();
            foreach (var key in keys)
            {
                if (key.VictimSteamId == 0UL || key.DeathCounter < 1 || !seen.Add(key)) return false;
            }
            foreach (var key in keys) applied.Add(key);
            return true;
        }
    }
}
