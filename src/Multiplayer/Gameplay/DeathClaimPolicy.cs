using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which game's kill counts for one object (protocol revision 60). The
    /// game whose hit brings an object to zero claims the death before its
    /// zero-health activity runs and sends the claim as the death animation
    /// (combat sub-type 7). The sender is the claimant, so a frame can only
    /// ever claim for the game that sent it. A game without a claim of its own
    /// presents the death and suppresses its own copy of the activity. Two
    /// games that both claim one dying object (a mob, whose activity waits for
    /// its dying animation) within one network delay apply the same order to
    /// the pair, so both reach the same answer without a round trip: the lobby
    /// owner wins every tie it is part of, and between two members the lower
    /// Steam id wins. The winner keeps its activity; a loser records the death
    /// as the sender's and suppresses the rest of its own. An ordinary object
    /// runs its whole activity at once, so a tie on one has already run on
    /// both claimants when the frames cross. A frame names its target by unique
    /// id and object id, so a late frame naming a different object id is
    /// refused. That pair cannot distinguish a later same-id state; a stale
    /// frame may still match it until lifecycle cleanup runs.
    /// </summary>
    internal enum DeathClaimWinner : byte
    {
        Neither = 0,
        Local = 1,
        Remote = 2,
    }

    /// <summary>What a receiver does with one death frame.</summary>
    internal enum DeathFrameOutcome : byte
    {
        // The frame names no object here, a player, or a different object id.
        Refuse = 0,
        // This game claimed the same object state and wins the tie: its own
        // activity stands and the frame changes nothing.
        LocalClaimWins = 1,
        // This game claimed the same object state and loses the tie: the
        // death becomes the sender's, and the rest of this game's activity is
        // suppressed.
        LocalClaimLoses = 2,
        // No live claim here: the frame goes on to the ordinary effect
        // admission, which refuses an object that is already dead.
        Admit = 3,
    }

    internal static class DeathClaimPolicy
    {
        internal const int MaxObjIdLength = 128;
        internal const int MaxRecords = 4096;

        // One state of one object: a unique id and the object id it holds.
        internal static bool IsValidObjectState(long uniqueId, string objId) =>
            uniqueId > 0L &&
            !string.IsNullOrEmpty(objId) &&
            objId.Length <= MaxObjIdLength;

        // Both claimants compute this from the two ids, so neither has to
        // learn the other's answer before acting on it.
        internal static DeathClaimWinner Winner(
            ulong localSteamId, bool localIsHost, ulong remoteSteamId, bool remoteIsHost)
        {
            if (localSteamId == 0UL || remoteSteamId == 0UL ||
                localSteamId == remoteSteamId)
                return DeathClaimWinner.Neither;
            if (localIsHost != remoteIsHost)
                return localIsHost ? DeathClaimWinner.Local : DeathClaimWinner.Remote;
            return localSteamId < remoteSteamId
                ? DeathClaimWinner.Local
                : DeathClaimWinner.Remote;
        }

        // A live claim of this game's own on the same identified object state
        // is settled before anything else: this game's dying animation has already
        // marked the object dead, so the effect admission would refuse the
        // frame before the tie was seen. A tie without an order (no identity
        // on either side) changes nothing.
        internal static DeathFrameOutcome ResolveIncoming(
            bool objectExists,
            bool objectIsPlayer,
            bool objectIdMatches,
            bool hasLiveLocalClaim,
            DeathClaimWinner tieWinner)
        {
            if (!objectExists || objectIsPlayer || !objectIdMatches)
                return DeathFrameOutcome.Refuse;
            if (!hasLiveLocalClaim)
                return DeathFrameOutcome.Admit;
            switch (tieWinner)
            {
                case DeathClaimWinner.Local:
                    return DeathFrameOutcome.LocalClaimWins;
                case DeathClaimWinner.Remote:
                    return DeathFrameOutcome.LocalClaimLoses;
                default:
                    return DeathFrameOutcome.Refuse;
            }
        }
    }

    /// <summary>What a receiver does with one incoming death claim before the tie order sees it.</summary>
    internal enum DeathClaimAdmission : byte
    {
        /// <summary>
        /// Refused whole: nothing is zeroed, marked dead, recorded or suppressed.
        /// The zero value, so an unset verdict can never read as permission.
        /// </summary>
        Refuse = 0,

        /// <summary>The claim goes on to the tie order and the presentation.</summary>
        Admit = 1,

        /// <summary>Who: the sender is not an admitted peer of this lobby, or is this game itself.</summary>
        RefuseClaimant = 2,

        /// <summary>Which target: the frame names no live non-player object state here.</summary>
        RefuseTarget = 3,

        /// <summary>Once: this claimant already claimed this object state and it is still down.</summary>
        RefuseRepeat = 4,

        /// <summary>The object state already carries as many claimants as a lobby has remote peers.</summary>
        RefuseBudget = 5
    }

    /// <summary>
    /// The check a receiver makes of a death claim (combat sub-type 7) before it
    /// settles a tie or presents a death. The frame is the sender's own word that
    /// its hit brought one object to zero, and until now it was acted on whoever
    /// sent it and whatever it named. The three questions are the ones the claim
    /// protocol is built on: who may claim (an admitted peer of this lobby, never
    /// this game itself, whose own claims are local), which target (the frame must
    /// name one live non-player object state that exists here, with the object id
    /// it holds) and once (a claimant claims an object state once while it stays
    /// down; a claim against a target that is up again is a new state). A refusal
    /// changes nothing. The check cannot prove that the claimant's hit killed the
    /// object; it keeps a claim from naming something that cannot have been
    /// killed, from someone who is not here, or twice.
    /// </summary>
    internal static class DeathClaimAdmissionPolicy
    {
        internal static DeathClaimAdmission Decide(
            bool claimantAdmitted,
            bool claimantIsThisGame,
            bool targetExists,
            bool targetIsPlayer,
            bool targetRemoved,
            bool objectIdMatches,
            bool claimantAlreadyClaimed,
            bool targetStillDown)
        {
            if (!claimantAdmitted || claimantIsThisGame)
                return DeathClaimAdmission.RefuseClaimant;
            if (!targetExists || targetIsPlayer || targetRemoved || !objectIdMatches)
                return DeathClaimAdmission.RefuseTarget;
            if (claimantAlreadyClaimed && targetStillDown)
                return DeathClaimAdmission.RefuseRepeat;
            return DeathClaimAdmission.Admit;
        }

        /// <summary>
        /// Whether a refusal is worth a warning. A claim that names an object
        /// this game no longer has, has removed or knows under another object id
        /// is an ordinary late frame, not an offence.
        /// </summary>
        internal static bool IsOffence(DeathClaimAdmission verdict, bool targetIsPlayer) =>
            verdict == DeathClaimAdmission.RefuseClaimant ||
            verdict == DeathClaimAdmission.RefuseRepeat ||
            verdict == DeathClaimAdmission.RefuseBudget ||
            (verdict == DeathClaimAdmission.RefuseTarget && targetIsPlayer);
    }

    /// <summary>One object state's incoming claimants.</summary>
    internal readonly struct IncomingDeathClaim
    {
        internal IncomingDeathClaim(string objId, object identity, ulong[] claimants)
        {
            ObjId = objId ?? string.Empty;
            Identity = identity;
            Claimants = claimants ?? new ulong[0];
        }

        internal string ObjId { get; }
        internal object Identity { get; }
        internal ulong[] Claimants { get; }
    }

    /// <summary>
    /// The claimants of the object states this game has admitted a death claim
    /// for, one record per unique id, keyed with the object id like the other
    /// death stores and released with them (destroy, replacement, sync toggles,
    /// world changes; the oldest record goes first). A record names each remote
    /// claimant once, and at most as many as a lobby has remote peers.
    /// </summary>
    internal sealed class IncomingDeathClaimStore
    {
        internal const int MaxClaimantsPerState = 4;

        private readonly DeathRecordMap<IncomingDeathClaim> records;

        internal IncomingDeathClaimStore(int capacity)
        {
            records = new DeathRecordMap<IncomingDeathClaim>(capacity);
        }

        internal int Count => records.Count;

        internal bool HasClaimed(long uniqueId, string objId, ulong claimant)
        {
            if (!records.TryGet(uniqueId, out IncomingDeathClaim record) ||
                !string.Equals(record.ObjId, objId, StringComparison.Ordinal))
                return false;
            for (int i = 0; i < record.Claimants.Length; i++)
                if (record.Claimants[i] == claimant)
                    return true;
            return false;
        }

        // Records one claimant of an object state. A restart, or a record left by
        // an earlier state with another object id, begins a fresh record with a
        // new identity. False for an invalid state or claimant and when the state
        // already names as many claimants as it may; nothing changes then.
        internal bool Record(long uniqueId, string objId, ulong claimant, bool restart)
        {
            if (claimant == 0UL || !DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;
            if (!restart &&
                records.TryGet(uniqueId, out IncomingDeathClaim existing) &&
                string.Equals(existing.ObjId, objId, StringComparison.Ordinal))
            {
                for (int i = 0; i < existing.Claimants.Length; i++)
                    if (existing.Claimants[i] == claimant)
                        return records.Put(uniqueId, existing);
                if (existing.Claimants.Length >= MaxClaimantsPerState)
                    return false;
                var grown = new ulong[existing.Claimants.Length + 1];
                Array.Copy(existing.Claimants, grown, existing.Claimants.Length);
                grown[existing.Claimants.Length] = claimant;
                return records.Put(uniqueId, new IncomingDeathClaim(objId, existing.Identity, grown));
            }
            return records.Put(uniqueId, new IncomingDeathClaim(objId, new object(), new[] { claimant }));
        }

        internal bool TryCaptureIdentity(long uniqueId, string objId, out object identity)
        {
            identity = null;
            if (!records.TryGet(uniqueId, out IncomingDeathClaim record) ||
                !string.Equals(record.ObjId, objId, StringComparison.Ordinal))
                return false;
            identity = record.Identity;
            return true;
        }

        internal bool RemoveIfCurrent(long uniqueId, string objId, object identity)
        {
            return identity != null &&
                records.TryGet(uniqueId, out IncomingDeathClaim record) &&
                string.Equals(record.ObjId, objId, StringComparison.Ordinal) &&
                ReferenceEquals(record.Identity, identity) &&
                records.Remove(uniqueId);
        }

        internal void Remove(long uniqueId) => records.Remove(uniqueId);

        internal void Clear() => records.Clear();
    }

    internal readonly struct LocalDeathClaim
    {
        internal LocalDeathClaim(string objId, bool lost, object identity)
        {
            ObjId = objId ?? string.Empty;
            Lost = lost;
            Identity = identity;
        }

        internal string ObjId { get; }
        internal bool Lost { get; }
        internal object Identity { get; }
    }

    /// <summary>
    /// This game's own death claims, one per object. A claim is taken once per
    /// object id under its unique id and can lose a tie once. It is released
    /// when the object is destroyed or replaced, when sync is disabled and
    /// when the world changes; the oldest claim is evicted first. A later
    /// same-id state has the same key until that lifecycle release runs.
    /// </summary>
    internal sealed class LocalDeathClaimStore
    {
        private readonly DeathRecordMap<LocalDeathClaim> claims;

        internal LocalDeathClaimStore(int capacity)
        {
            claims = new DeathRecordMap<LocalDeathClaim>(capacity);
        }

        internal int Count => claims.Count;

        // False for an invalid object state, and for an object state this
        // game already claimed, so a repeated activity announces nothing
        // again. A claim left by an earlier state with another object id is
        // replaced; a same-id state is indistinguishable without release.
        internal bool TryBegin(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;
            if (claims.TryGet(uniqueId, out LocalDeathClaim existing) &&
                string.Equals(existing.ObjId, objId, StringComparison.Ordinal))
                return false;
            return claims.Put(uniqueId, new LocalDeathClaim(objId, lost: false, identity: new object()));
        }

        internal bool HasLiveClaim(long uniqueId, string objId) =>
            claims.TryGet(uniqueId, out LocalDeathClaim claim) &&
            !claim.Lost &&
            string.Equals(claim.ObjId, objId, StringComparison.Ordinal);

        internal bool MarkLost(long uniqueId, string objId)
        {
            if (!HasLiveClaim(uniqueId, objId))
                return false;
            claims.TryGet(uniqueId, out LocalDeathClaim existing);
            return claims.Put(uniqueId, new LocalDeathClaim(objId, lost: true, identity: existing.Identity));
        }

        internal bool TryCaptureIdentity(long uniqueId, string objId, out object identity)
        {
            identity = null;
            if (!claims.TryGet(uniqueId, out LocalDeathClaim claim) ||
                !string.Equals(claim.ObjId, objId, StringComparison.Ordinal))
                return false;
            identity = claim.Identity;
            return true;
        }

        internal bool RemoveIfCurrent(long uniqueId, string objId, object identity)
        {
            return identity != null &&
                claims.TryGet(uniqueId, out LocalDeathClaim claim) &&
                string.Equals(claim.ObjId, objId, StringComparison.Ordinal) &&
                ReferenceEquals(claim.Identity, identity) &&
                claims.Remove(uniqueId);
        }

        internal void Remove(long uniqueId) => claims.Remove(uniqueId);

        internal void Clear() => claims.Clear();
    }

    /// <summary>
    /// A bounded map from a unique id to one record, oldest first out. A
    /// replaced or removed record leaves nothing behind in the eviction order,
    /// so the bound holds however many objects die and are released over a
    /// session.
    /// </summary>
    internal sealed class DeathRecordMap<TValue>
    {
        private readonly int capacity;
        private readonly Dictionary<long, LinkedListNode<KeyValuePair<long, TValue>>> nodes =
            new Dictionary<long, LinkedListNode<KeyValuePair<long, TValue>>>();
        private readonly LinkedList<KeyValuePair<long, TValue>> order =
            new LinkedList<KeyValuePair<long, TValue>>();

        internal DeathRecordMap(int capacity)
        {
            this.capacity = capacity > 0 ? capacity : 1;
        }

        internal int Count => nodes.Count;

        // The eviction order holds exactly the records the index holds.
        internal int OrderCount => order.Count;

        internal bool TryGet(long key, out TValue value)
        {
            value = default(TValue);
            if (key <= 0L ||
                !nodes.TryGetValue(key, out LinkedListNode<KeyValuePair<long, TValue>> node))
                return false;
            value = node.Value.Value;
            return true;
        }

        // Adds or replaces the record and makes it the newest.
        internal bool Put(long key, TValue value)
        {
            if (key <= 0L)
                return false;
            if (nodes.TryGetValue(key, out LinkedListNode<KeyValuePair<long, TValue>> existing))
            {
                order.Remove(existing);
                nodes.Remove(key);
            }
            nodes[key] = order.AddLast(new KeyValuePair<long, TValue>(key, value));
            while (nodes.Count > capacity)
            {
                LinkedListNode<KeyValuePair<long, TValue>> oldest = order.First;
                order.RemoveFirst();
                nodes.Remove(oldest.Value.Key);
            }
            return true;
        }

        internal bool Remove(long key)
        {
            if (key <= 0L ||
                !nodes.TryGetValue(key, out LinkedListNode<KeyValuePair<long, TValue>> node))
                return false;
            order.Remove(node);
            nodes.Remove(key);
            return true;
        }

        // Removes every record the predicate selects and returns how many.
        // The predicate must not change the map.
        internal int RemoveAll(Func<long, TValue, bool> match)
        {
            if (match == null)
                return 0;
            int removed = 0;
            LinkedListNode<KeyValuePair<long, TValue>> node = order.First;
            while (node != null)
            {
                LinkedListNode<KeyValuePair<long, TValue>> next = node.Next;
                if (match(node.Value.Key, node.Value.Value))
                {
                    order.Remove(node);
                    nodes.Remove(node.Value.Key);
                    removed++;
                }
                node = next;
            }
            return removed;
        }

        internal void Clear()
        {
            nodes.Clear();
            order.Clear();
        }
    }
}
