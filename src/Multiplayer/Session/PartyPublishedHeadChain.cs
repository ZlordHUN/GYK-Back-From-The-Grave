using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What the published-head chain did with one head.</summary>
    public enum PartyPublishedHeadVerdict : byte
    {
        /// <summary>The head is malformed; the chain is unchanged.</summary>
        Invalid = 0,

        /// <summary>The head is newer than every head in the chain and was added.</summary>
        Appended = 1,

        /// <summary>The exact head is already in the chain; nothing changed.</summary>
        Duplicate = 2,

        /// <summary>The chain already holds this revision with another head digest; nothing changed.</summary>
        Conflict = 3,

        /// <summary>The head is lower than the newest head and is not one the chain holds; nothing changed.</summary>
        LowerRevision = 4,

        /// <summary>The head belongs to another campaign than the chain; nothing changed.</summary>
        ForeignCampaign = 5
    }

    /// <summary>
    /// The bounded record of the heads a host published, in order, for one
    /// campaign and one session epoch.
    ///
    /// The host answers a member that names the head it applied only when that
    /// head is one the host really published, and only heads move forward: this
    /// chain holds each published head's revision and digest in strictly
    /// ascending revision order. It keeps the newest sixteen. When a seventeenth
    /// head pushes the oldest out, the highest forgotten revision becomes the
    /// coverage floor: a head at or below that floor can no longer be judged, and
    /// is never reported as known.
    ///
    /// A head whose revision is already in the chain with another digest is a
    /// conflict and a head lower than the newest one is out of order; both leave
    /// the chain unchanged. A head of another campaign is refused. A head of
    /// another session epoch starts the chain over for that epoch, because
    /// revisions of one session say nothing about the next; the caller passes
    /// the epoch of the session it has already authenticated.
    ///
    /// The chain reads no clock, writes no log and touches no game state.
    /// </summary>
    public sealed class PartyPublishedHeadChain
    {
        /// <summary>How many published heads the chain holds.</summary>
        public const int Capacity = PartyConvergencePolicy.MaxTrackedHeadNotices;

        private sealed class Entry
        {
            internal ulong Revision;
            internal byte[] Digest;

            // The exact active membership of this head, ascending by Steam ID, or
            // null when the host did not establish it. Attached by the host from the
            // head's own transaction.
            internal PartyHeadChange[] Members;

            // The delta from the chain's previous head to this one, or null when either
            // head's membership is unknown. Replay serves a head only with its delta.
            internal PartyHeadDelta Delta;
            // This membership changed after another receipt for the same revision
            // may already have been sent. A replay starting here cannot prove which
            // same-revision view its receiver holds.
            internal bool ReplayStartAmbiguous;
            // A same-head return can make this receipt carry both a removal and an
            // active record for one owner. The existing delta format cannot express
            // both while crossing this head.
            internal bool DeltaUnrepresentable;
        }

        private readonly List<Entry> entries = new List<Entry>(Capacity);
        private readonly PartyDepartureHistory departureHistory =
            new PartyDepartureHistory();
        private Guid campaignId;
        private ulong sessionEpoch;
        private ulong coverageFloor;

        private PartyPublishedHeadChain(Guid scopeCampaign, ulong scopeEpoch)
        {
            campaignId = scopeCampaign;
            sessionEpoch = scopeEpoch;
        }

        /// <summary>The campaign this chain belongs to.</summary>
        public Guid CampaignId => campaignId;

        /// <summary>The session epoch this chain belongs to.</summary>
        public ulong SessionEpoch => sessionEpoch;

        /// <summary>How many heads the chain holds now.</summary>
        public int Count => entries.Count;

        /// <summary>The newest head revision, or zero when the chain is empty.</summary>
        public ulong NewestRevision =>
            entries.Count == 0 ? 0UL : entries[entries.Count - 1].Revision;

        /// <summary>Whether a head was ever pushed out of the chain.</summary>
        public bool HasCoverageFloor => coverageFloor != 0UL;

        /// <summary>
        /// The highest revision the chain has forgotten, or zero. Every head at or
        /// below it is beyond what the chain can judge.
        /// </summary>
        public ulong CoverageFloorRevision => coverageFloor;

        /// <summary>Create an empty chain for one campaign and one session epoch.</summary>
        public static bool TryCreate(Guid campaign, ulong epoch,
            out PartyPublishedHeadChain chain)
        {
            chain = null;
            if (campaign == Guid.Empty || epoch == 0UL) return false;
            chain = new PartyPublishedHeadChain(campaign, epoch);
            return true;
        }

        /// <summary>
        /// Forget every head and scope the chain to a campaign and session epoch.
        /// A zero campaign or epoch is refused and changes nothing.
        /// </summary>
        public bool Reset(Guid campaign, ulong epoch)
        {
            if (campaign == Guid.Empty || epoch == 0UL) return false;
            entries.Clear();
            coverageFloor = 0UL;
            departureHistory.Reset();
            campaignId = campaign;
            sessionEpoch = epoch;
            return true;
        }

        /// <summary>
        /// Record one published head. See <see cref="PartyPublishedHeadVerdict"/>
        /// for the outcomes; only Appended changes the chain, except that a new
        /// session epoch first empties it.
        /// </summary>
        public PartyPublishedHeadVerdict TryAppend(Guid campaign, ulong epoch,
            ulong revision, byte[] digestBytes)
        {
            if (campaign == Guid.Empty || epoch == 0UL || revision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(digestBytes))
                return PartyPublishedHeadVerdict.Invalid;
            if (campaign != campaignId)
                return PartyPublishedHeadVerdict.ForeignCampaign;
            if (epoch != sessionEpoch)
            {
                entries.Clear();
                coverageFloor = 0UL;
                departureHistory.Reset();
                sessionEpoch = epoch;
            }

            Entry existing = Find(revision);
            if (existing != null)
                return PartyCheckpointLoad.SameBytes(existing.Digest, digestBytes)
                    ? PartyPublishedHeadVerdict.Duplicate
                    : PartyPublishedHeadVerdict.Conflict;
            if (entries.Count != 0 && revision < NewestRevision)
                return PartyPublishedHeadVerdict.LowerRevision;

            if (entries.Count >= Capacity)
            {
                coverageFloor = entries[0].Revision;
                entries.RemoveAt(0);
            }
            entries.Add(new Entry
            {
                Revision = revision,
                Digest = (byte[])digestBytes.Clone()
            });
            return PartyPublishedHeadVerdict.Appended;
        }

        /// <summary>
        /// Whether the chain holds exactly this head. A head below the coverage
        /// floor, another digest at a held revision and a revision that was never
        /// published are all unknown.
        /// </summary>
        public bool IsKnown(ulong revision, byte[] digestBytes)
        {
            if (revision == 0UL || !PartyCheckpointLoadPolicy.IsValidDigest(digestBytes))
                return false;
            Entry existing = Find(revision);
            return existing != null &&
                PartyCheckpointLoad.SameBytes(existing.Digest, digestBytes);
        }

        /// <summary>
        /// The same question, scoped: the head is known only when the chain
        /// belongs to this campaign and session epoch.
        /// </summary>
        public bool IsKnown(Guid campaign, ulong epoch, ulong revision,
            byte[] digestBytes)
        {
            return campaign == campaignId && epoch == sessionEpoch &&
                IsKnown(revision, digestBytes);
        }

        /// <summary>Whether a revision is at or below the coverage floor.</summary>
        public bool IsAtOrBelowCoverageFloor(ulong revision)
        {
            return coverageFloor != 0UL && revision <= coverageFloor;
        }

        /// <summary>A copy of the newest head digest, or null when the chain is empty.</summary>
        public byte[] CopyNewestDigest()
        {
            return entries.Count == 0
                ? null : (byte[])entries[entries.Count - 1].Digest.Clone();
        }

        /// <summary>
        /// Attach the exact active membership of a head the chain holds. The digest
        /// must be that head's digest, and the members must be distinct and within the
        /// party bound. The head's delta from its predecessor, and its successor's
        /// delta from it, are recomputed from the memberships now known. Nothing changes
        /// when the head is not held or the membership is refused.
        /// </summary>
        public bool TryAttachMembership(ulong revision, byte[] digestBytes,
            IList<PartyHeadChange> members)
        {
            int index = FindIndex(revision);
            if (index < 0 || members == null ||
                members.Count > PartyConvergencePolicy.MaxActiveMembers ||
                !PartyCheckpointLoad.SameBytes(entries[index].Digest, digestBytes))
                return false;
            var sorted = new PartyHeadChange[members.Count];
            for (int position = 0; position < members.Count; position++)
            {
                if (members[position] == null) return false;
                sorted[position] = members[position];
            }
            Array.Sort(sorted, PartyHeadChange.Compare);
            for (int position = 1; position < sorted.Length; position++)
                if (sorted[position].SteamId == sorted[position - 1].SteamId) return false;

            Entry entry = entries[index];
            PartyHeadChange[] previousMembers = entry.Members;
            entry.Members = sorted;
            MarkAmbiguousReplayStart(entry, previousMembers);
            MarkUnrepresentableSameHeadDepartures(entry);
            RecomputeDelta(index);
            if (index + 1 < entries.Count) RecomputeDelta(index + 1);
            return true;
        }

        /// <summary>
        /// Preview host-authored departure history for an exact published head.
        /// This is scoped to the chain's campaign/session and has no side effects.
        /// </summary>
        public bool TryPreviewDepartureHistory(Guid campaign, ulong epoch,
            ulong revision, byte[] digestBytes,
            IList<PartyCheckpointMember> retained, IList<ulong> roster,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            if (campaign != campaignId || epoch != sessionEpoch || revision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(digestBytes)) return false;
            return departureHistory.TryPreview(revision, retained, roster,
                out removals);
        }

        /// <summary>
        /// Commit the host's accepted retained table and exact active membership
        /// against a head already in this chain. The host roster also becomes the
        /// chain membership used by replay deltas. A refusal leaves both unchanged.
        /// </summary>
        public bool TryCommitDepartureHistory(Guid campaign, ulong epoch,
            ulong revision, byte[] digestBytes,
            IList<PartyCheckpointMember> retained, IList<ulong> roster)
        {
            int index = FindIndex(revision);
            if (campaign != campaignId || epoch != sessionEpoch || index < 0 ||
                !PartyCheckpointLoad.SameBytes(entries[index].Digest, digestBytes) ||
                retained == null || roster == null ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(roster.Count) ||
                roster.Count > PartyConvergencePolicy.MaxActiveMembers)
                return false;

            var sortedRoster = new ulong[roster.Count];
            for (int position = 0; position < roster.Count; position++)
            {
                ulong actor = roster[position];
                if (actor == 0UL) return false;
                sortedRoster[position] = actor;
            }
            Array.Sort(sortedRoster);
            for (int position = 1; position < sortedRoster.Length; position++)
                if (sortedRoster[position] == sortedRoster[position - 1]) return false;
            if (!departureHistory.TryPreview(revision, retained, sortedRoster,
                    out _)) return false;

            var members = new List<PartyHeadChange>(retained.Count);
            for (int position = 0; position < retained.Count; position++)
            {
                PartyCheckpointMember member = retained[position];
                if (member == null || !PartyHeadChange.TryCreate(member.SteamId,
                        member.CharacterRevision, member.CopyDigest(),
                        out PartyHeadChange change)) return false;
                members.Add(change);
            }
            var activeMembers = new PartyHeadChange[sortedRoster.Length];
            for (int position = 0; position < sortedRoster.Length; position++)
            {
                ulong actor = sortedRoster[position];
                PartyHeadChange found = null;
                for (int memberIndex = 0; memberIndex < members.Count; memberIndex++)
                    if (members[memberIndex].SteamId == actor)
                    {
                        found = members[memberIndex];
                        break;
                    }
                if (found == null) return false;
                activeMembers[position] = found;
            }
            Entry entry = entries[index];
            PartyHeadChange[] previousMembers = entry.Members;
            if (!departureHistory.Commit(revision, retained, sortedRoster)) return false;
            entry.Members = activeMembers;
            MarkAmbiguousReplayStart(entry, previousMembers);
            MarkUnrepresentableSameHeadDepartures(entry);
            RecomputeDelta(index);
            if (index + 1 < entries.Count) RecomputeDelta(index + 1);
            return true;
        }

        /// <summary>Copy this chain's session-scoped departure history.</summary>
        public bool TryCopyDepartureSnapshot(
            out KeyValuePair<ulong, ulong>[] removals)
        {
            return departureHistory.TryCopySnapshot(out removals);
        }

        /// <summary>Copy claims no later than one candidate head in this session.</summary>
        public bool TryCopyDepartureSnapshot(ulong headRevision,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            return headRevision != 0UL &&
                departureHistory.TryCopySnapshot(headRevision, out removals);
        }

        /// <summary>
        /// The ordered deltas that take a receiver at <paramref name="fromRevision"/>
        /// to <paramref name="toRevision"/>: every held head newer than fromRevision up
        /// to and including toRevision, each with its link. Refused (and nothing is
        /// copied) when fromRevision is not a head this chain holds, toRevision is not a
        /// newer held head, the starting revision's membership changed after a
        /// same-revision receipt may have been sent, any head in the copied run lacks
        /// its delta or has a same-head removal/active-owner combination the delta
        /// format cannot express, or the run is longer than
        /// <paramref name="maxHeads"/>. A refusal means the caller sends no replay
        /// and the receiver recovers through a checkpoint.
        /// </summary>
        public bool TryCopyReplay(ulong fromRevision, ulong toRevision, int maxHeads,
            out PartyHeadDelta[] deltas)
        {
            deltas = null;
            if (maxHeads < 1) return false;
            int start = FindIndex(fromRevision);
            int end = FindIndex(toRevision);
            if (start < 0 || end <= start || end - start > maxHeads) return false;
            // The starting revision is not included in the copied run, but it
            // still names the receiver's assumed state. If its same-revision
            // membership changed, this chain cannot prove which view the recipient
            // holds, so require the current checkpoint first.
            if (entries[start].ReplayStartAmbiguous) return false;
            var copy = new PartyHeadDelta[end - start];
            for (int index = start + 1; index <= end; index++)
            {
                if (entries[index].Delta == null ||
                    entries[index].DeltaUnrepresentable) return false;
                copy[index - start - 1] = entries[index].Delta;
            }
            deltas = copy;
            return true;
        }

        // Recompute one entry's delta from its predecessor. Both memberships must be
        // known; the first entry of the chain has no predecessor and no delta.
        private void RecomputeDelta(int index)
        {
            Entry current = entries[index];
            current.Delta = null;
            if (index == 0 || current.Members == null ||
                entries[index - 1].Members == null) return;
            Entry previous = entries[index - 1];
            var changed = new List<PartyHeadChange>();
            foreach (PartyHeadChange member in current.Members)
            {
                PartyHeadChange before = null;
                foreach (PartyHeadChange candidate in previous.Members)
                    if (candidate.SteamId == member.SteamId) before = candidate;
                if (before == null || before.CharacterRevision != member.CharacterRevision ||
                    !PartyCheckpointLoad.SameBytes(before.CopyDigest(), member.CopyDigest()))
                    changed.Add(member);
            }
            var removed = new List<ulong>();
            foreach (PartyHeadChange member in previous.Members)
            {
                bool stays = false;
                foreach (PartyHeadChange candidate in current.Members)
                    if (candidate.SteamId == member.SteamId) stays = true;
                if (!stays) removed.Add(member.SteamId);
            }
            removed.Sort();
            if (PartyHeadDelta.TryCreate(current.Revision, previous.Revision, current.Digest,
                    changed, removed, out PartyHeadDelta delta))
                current.Delta = delta;
        }

        private static void MarkAmbiguousReplayStart(Entry entry,
            PartyHeadChange[] previousMembers)
        {
            if (entry == null || entry.Members == null || previousMembers == null ||
                entry.ReplayStartAmbiguous) return;
            if (previousMembers.Length != entry.Members.Length)
            {
                entry.ReplayStartAmbiguous = true;
                return;
            }
            for (int index = 0; index < previousMembers.Length; index++)
            {
                PartyHeadChange before = previousMembers[index];
                PartyHeadChange after = entry.Members[index];
                if (before.SteamId != after.SteamId ||
                    before.CharacterRevision != after.CharacterRevision ||
                    !PartyCheckpointLoad.SameBytes(before.CopyDigest(),
                        after.CopyDigest()))
                {
                    entry.ReplayStartAmbiguous = true;
                    return;
                }
            }
        }

        private void MarkUnrepresentableSameHeadDepartures(Entry entry)
        {
            if (entry == null || entry.Members == null ||
                entry.DeltaUnrepresentable ||
                !departureHistory.TryCopySnapshot(entry.Revision,
                    out KeyValuePair<ulong, ulong>[] removals))
                return;
            for (int removalIndex = 0; removalIndex < removals.Length; removalIndex++)
            {
                if (removals[removalIndex].Value != entry.Revision) continue;
                for (int memberIndex = 0; memberIndex < entry.Members.Length;
                    memberIndex++)
                    if (entry.Members[memberIndex].SteamId == removals[removalIndex].Key)
                    {
                        entry.DeltaUnrepresentable = true;
                        entry.ReplayStartAmbiguous = true;
                        return;
                    }
            }
        }

        private int FindIndex(ulong revision)
        {
            for (int index = 0; index < entries.Count; index++)
                if (entries[index].Revision == revision) return index;
            return -1;
        }

        private Entry Find(ulong revision)
        {
            for (int index = 0; index < entries.Count; index++)
                if (entries[index].Revision == revision) return entries[index];
            return null;
        }
    }
}
