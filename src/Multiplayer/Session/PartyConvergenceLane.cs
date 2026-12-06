using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Why a party convergence lane refused an operation.</summary>
    public enum PartyConvergenceRefusal : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The replication epoch is missing or invalid.</summary>
        InvalidEpoch = 1,

        /// <summary>The baseline receipt cannot begin a lane in its current state.</summary>
        InvalidBaseline = 2,

        /// <summary>The expected head digest is not the baseline's head digest.</summary>
        HeadMismatch = 3,

        /// <summary>The head delta is malformed or cannot be applied on this state.</summary>
        InvalidDelta = 4,

        /// <summary>No converged summary exists to compare a report with.</summary>
        NotConverged = 5,

        /// <summary>The notice or summary is malformed or names another scope.</summary>
        InvalidNotice = 6,

        /// <summary>A bound the sender controls was spent.</summary>
        OverBound = 7
    }

    /// <summary>What a client concludes from one host head announcement.</summary>
    public enum PartyLaterHeadVerdict : byte
    {
        /// <summary>The announcement is malformed, out of contract or over its bound.</summary>
        Refused = 0,

        /// <summary>The announcement is duplicate, delayed or from another scope.</summary>
        Ignored = 1,

        /// <summary>The announcement names exactly the head this lane holds.</summary>
        Current = 2,

        /// <summary>The host advanced and this lane may apply the ordered deltas.</summary>
        AdvanceDetected = 3,

        /// <summary>The lane cannot reach the announced head; a full checkpoint is required.</summary>
        CheckpointRequired = 4
    }

    /// <summary>
    /// Bounds for the party convergence lane. They are derived from the reviewed
    /// baseline policy where the same decision is made there, and from the
    /// sequencer's own ceilings for the buffer.
    /// </summary>
    public static class PartyConvergencePolicy
    {
        /// <summary>Active players in one party, the host included.</summary>
        public const int MaxActiveMembers = PartyCheckpointLoadPolicy.MaxActiveMembers;

        /// <summary>Removal records a lane may hold; one per distinct Steam ID.</summary>
        public const int MaxRemovalRecords = PartyCheckpointLoadPolicy.MaxRetainedMembers;

        /// <summary>Length of every digest used here.</summary>
        public const int DigestBytes = PartyCheckpointLoadPolicy.DigestBytes;

        /// <summary>Canonical summary layout version.</summary>
        public const byte SummaryVersion = 1;

        /// <summary>Deltas held while a baseline is applied, before any overflow.</summary>
        public const int DefaultBufferedDeltas = 256;

        /// <summary>Payload bytes held while a baseline is applied, before overflow.</summary>
        public const long DefaultBufferedBytes = 8L * 1024L * 1024L;

        /// <summary>The sequencer's reviewed count ceiling.</summary>
        public const int MaxBufferedDeltasCeiling =
            EpochDeltaSequencerPolicy.MaxBufferedDeltasCeiling;

        /// <summary>The sequencer's reviewed byte ceiling.</summary>
        public const long MaxBufferedBytesCeiling =
            EpochDeltaSequencerPolicy.MaxBufferedBytesCeiling;

        /// <summary>Notices the host makes of one advanced head.</summary>
        public const int MaxHeadNotices = BaselineConvergencePolicy.MaxConvergenceNoticeAttempts;

        /// <summary>
        /// Refresh episodes of the baseline delivery schedule. Each episode allows
        /// MaxHeadNotices sends; after the last episode the member stays unconfirmed.
        /// </summary>
        public const int BaselineRefreshEpisodes = 3;

        /// <summary>Seconds between two baseline-delivery refresh episodes.</summary>
        public const float BaselineRefreshSeconds = 15f;

        /// <summary>Seconds between two notices of the same head.</summary>
        public const float HeadNoticeRetrySeconds =
            BaselineConvergencePolicy.ConvergenceNoticeRetrySeconds;

        /// <summary>Advanced heads one client tracks before requiring a checkpoint.</summary>
        public const int MaxTrackedHeadNotices = 16;

        /// <summary>The client's post-release hold bound, the same as the ordinary join.</summary>
        public const float PostReleaseHoldSeconds =
            BaselineConvergencePolicy.JoinerHoldMaxSeconds;

        // 4 magic, 1 version, 24 epoch, 16 campaign, 8 head revision,
        // 32 head digest, 1 member count.
        /// <summary>Bytes before the summary's member entries.</summary>
        public const int SummaryHeaderBytes = 4 + 1 + 24 + 16 + 8 + DigestBytes + 1;

        /// <summary>Bytes in one member entry: Steam ID, revision, digest.</summary>
        public const int SummaryMemberBytes = 8 + 8 + DigestBytes;

        /// <summary>Bytes in one removal entry: Steam ID, revision.</summary>
        public const int SummaryRemovalBytes = 8 + 8;

        /// <summary>The largest summary this layout can produce.</summary>
        public const int SummaryMaxBytes = SummaryHeaderBytes +
            MaxActiveMembers * SummaryMemberBytes + 1 +
            MaxRemovalRecords * SummaryRemovalBytes + DigestBytes;

        /// <summary>Whether a bounded sequencer configuration is reviewable.</summary>
        public static bool IsValidBufferedBounds(int maxBufferedDeltas, long maxBufferedBytes)
        {
            return EpochDeltaSequencerPolicy.AreValidBounds(maxBufferedDeltas,
                maxBufferedBytes);
        }

        /// <summary>Whether a member count is a supported active party.</summary>
        public static bool IsValidMemberCount(int count)
        {
            return count >= 1 && count <= MaxActiveMembers;
        }

        /// <summary>Whether a removal count fits the lane's table.</summary>
        public static bool IsValidRemovalCount(int count)
        {
            return count >= 0 && count <= MaxRemovalRecords;
        }

        /// <summary>Whether a digest can name bytes.</summary>
        public static bool IsValidDigest(byte[] digest)
        {
            return BaselineConvergencePolicy.IsValidDigest(digest);
        }
    }

    /// <summary>
    /// One member's new exact record inside a later head: the Steam ID, that
    /// character's new revision and the SHA-256 of its complete personal record.
    /// </summary>
    public sealed class PartyHeadChange
    {
        private readonly byte[] digest;

        private PartyHeadChange(ulong steamId, ulong characterRevision, byte[] ownedDigest)
        {
            SteamId = steamId;
            CharacterRevision = characterRevision;
            digest = ownedDigest;
        }

        /// <summary>The owning Steam ID. Never zero.</summary>
        public ulong SteamId { get; }

        /// <summary>The character's new nonzero revision.</summary>
        public ulong CharacterRevision { get; }

        /// <summary>A copy of the record digest.</summary>
        public byte[] CopyDigest()
        {
            return (byte[])digest.Clone();
        }

        /// <summary>Create one exact changed-record descriptor.</summary>
        public static bool TryCreate(ulong steamId, ulong characterRevision,
            byte[] digestBytes, out PartyHeadChange change)
        {
            change = null;
            if (steamId == 0UL || characterRevision == 0UL ||
                !PartyConvergencePolicy.IsValidDigest(digestBytes))
                return false;
            change = new PartyHeadChange(steamId, characterRevision,
                (byte[])digestBytes.Clone());
            return true;
        }

        internal static int Compare(PartyHeadChange left, PartyHeadChange right)
        {
            if (left == null) return right == null ? 0 : -1;
            if (right == null) return 1;
            return left.SteamId.CompareTo(right.SteamId);
        }
    }

    /// <summary>
    /// One host head advance in the ordered party stream. It names the new head
    /// revision and digest, the revision it was sent after (the contiguous link),
    /// the members whose records changed and the members removed at this head.
    /// A removal is a tombstone: a later record for the same Steam ID is refused
    /// unless its character revision is above the removal.
    /// </summary>
    public sealed class PartyHeadDelta
    {
        private readonly byte[] headDigest;
        private readonly PartyHeadChange[] changed;
        private readonly ulong[] removed;

        private PartyHeadDelta(ulong revision, ulong previousRevision,
            byte[] ownedHeadDigest, PartyHeadChange[] ownedChanged, ulong[] ownedRemoved)
        {
            Revision = revision;
            PreviousRevision = previousRevision;
            headDigest = ownedHeadDigest;
            changed = ownedChanged;
            removed = ownedRemoved;
        }

        /// <summary>The head revision this delta advances to. Never zero.</summary>
        public ulong Revision { get; }

        /// <summary>The revision sent before this one; the contiguous ordering link.</summary>
        public ulong PreviousRevision { get; }

        /// <summary>How many member records this delta changes.</summary>
        public int ChangedCount => changed.Length;

        /// <summary>How many members this delta removes.</summary>
        public int RemovedCount => removed.Length;

        /// <summary>A copy of the head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>One changed member, ascending by Steam ID.</summary>
        public PartyHeadChange GetChanged(int index)
        {
            if (index < 0 || index >= changed.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return changed[index];
        }

        /// <summary>One removed Steam ID, ascending.</summary>
        public ulong GetRemoved(int index)
        {
            if (index < 0 || index >= removed.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return removed[index];
        }

        /// <summary>Whether the delta names exactly this head.</summary>
        public bool MatchesHead(ulong revision, byte[] digest)
        {
            return revision == Revision && PartyCheckpointLoad.SameBytes(digest, headDigest);
        }

        /// <summary>Create one bounded, ordered head delta.</summary>
        public static bool TryCreate(ulong revision, ulong previousRevision,
            byte[] headDigestBytes, IList<PartyHeadChange> changedMembers,
            IList<ulong> removedMembers, out PartyHeadDelta delta)
        {
            delta = null;
            if (revision == 0UL || previousRevision >= revision ||
                !PartyConvergencePolicy.IsValidDigest(headDigestBytes) ||
                !TryCopyChanges(changedMembers, out PartyHeadChange[] changes) ||
                !TryCopyRemoved(removedMembers, out ulong[] removals))
                return false;

            for (int index = 0; index < changes.Length; index++)
                for (int removedIndex = 0; removedIndex < removals.Length; removedIndex++)
                    if (changes[index].SteamId == removals[removedIndex]) return false;

            delta = new PartyHeadDelta(revision, previousRevision,
                (byte[])headDigestBytes.Clone(), changes, removals);
            return true;
        }

        private static bool TryCopyChanges(IList<PartyHeadChange> source,
            out PartyHeadChange[] changes)
        {
            changes = null;
            int count;
            try { count = source == null ? 0 : source.Count; }
            catch (Exception) { return false; }
            if (count > PartyConvergencePolicy.MaxActiveMembers) return false;
            var copy = new PartyHeadChange[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = source[index];
                    if (copy[index] == null) return false;
                }
            }
            catch (Exception) { return false; }

            Array.Sort(copy, PartyHeadChange.Compare);
            for (int index = 1; index < copy.Length; index++)
                if (copy[index].SteamId == copy[index - 1].SteamId) return false;
            changes = copy;
            return true;
        }

        private static bool TryCopyRemoved(IList<ulong> source, out ulong[] removed)
        {
            removed = null;
            int count;
            try { count = source == null ? 0 : source.Count; }
            catch (Exception) { return false; }
            if (count > PartyConvergencePolicy.MaxActiveMembers) return false;
            var copy = new ulong[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = source[index];
                    if (copy[index] == 0UL) return false;
                    if (index > 0 && copy[index] <= copy[index - 1]) return false;
                }
            }
            catch (Exception) { return false; }
            removed = copy;
            return true;
        }
    }

    /// <summary>
    /// One receiver's ordered party lane. A full-party checkpoint receipt is the
    /// baseline; each later host head advance is a delta linked to the revision
    /// sent before it. The lane keeps an <see cref="EpochDeltaSequencer{TDelta}"/>
    /// so a head that arrives while the checkpoint is still being applied is held
    /// and replayed in order afterwards, and a
    /// <see cref="TombstoneLedger{TKey}"/> so a removed member cannot be put back
    /// by an older capture. Each replacement baseline imports the receipt's
    /// complete canonical removal snapshot, keeping its summary comparable with
    /// an unchanged host after recovery.
    ///
    /// Arrival is not application. A delta the sequencer releases is applied to
    /// this lane's member table only by <see cref="TryApplyNow"/> or
    /// <see cref="TryDequeueReplay"/>, and the sequencer's applied revision moves
    /// with it. A released delta the caller never applies therefore leaves a gap
    /// in contiguous mode, exactly as a lost delta does.
    ///
    /// Once the baseline is applied, replay is drained and nothing is held, the
    /// lane can write a canonical summary of the exact party and head it holds.
    /// A host compares a receiver's report with its own lane's summary. The
    /// summary is a portable comparison value, not a wire frame.
    /// </summary>
    public sealed class PartyConvergenceLane
    {
        private readonly EpochDeltaSequencer<PartyHeadDelta> sequencer;
        private readonly TombstoneLedger<ulong> removals;
        private readonly SortedDictionary<ulong, PartyHeadChange> members =
            new SortedDictionary<ulong, PartyHeadChange>();

        private PartyCheckpointLoadReceipt pendingBaseline;
        private ReplicationEpoch pendingBaselineEpoch;
        private PartyCheckpointLoadReceipt appliedBaseline;
        private PartyHeadDelta releasedDelta;
        private bool baselineApplied;
        private ulong appliedHeadRevision;
        private byte[] appliedHeadDigest;

        /// <summary>Create a lane with the reviewed default buffer bounds.</summary>
        public PartyConvergenceLane()
            : this(PartyConvergencePolicy.DefaultBufferedDeltas,
                   PartyConvergencePolicy.DefaultBufferedBytes)
        {
        }

        /// <summary>Create a lane with explicit, reviewable buffer bounds.</summary>
        public PartyConvergenceLane(int maxBufferedDeltas, long maxBufferedBytes)
        {
            if (!PartyConvergencePolicy.IsValidBufferedBounds(maxBufferedDeltas,
                    maxBufferedBytes))
                throw new ArgumentOutOfRangeException(nameof(maxBufferedDeltas),
                    "The party lane buffer must stay inside the sequencer ceilings.");
            sequencer = new EpochDeltaSequencer<PartyHeadDelta>(maxBufferedDeltas,
                maxBufferedBytes, true);
            removals = new TombstoneLedger<ulong>(
                PartyConvergencePolicy.MaxRemovalRecords);
        }

        /// <summary>The epoch this lane is scoped to, once a baseline or delta established it.</summary>
        public ReplicationEpoch Epoch => sequencer.Epoch;

        /// <summary>Whether an epoch is established.</summary>
        public bool HasEpoch => sequencer.HasEpoch;

        /// <summary>Whether a full-party baseline is being applied.</summary>
        public bool HasPendingBaseline => pendingBaseline != null;

        /// <summary>The baseline revision currently applied, or zero before one completes.</summary>
        public ulong BaselineRevision => appliedBaseline == null ? 0UL : appliedBaseline.HeadRevision;

        /// <summary>Whether any baseline has completed.</summary>
        public bool IsBaselineApplied => baselineApplied;

        /// <summary>The applied head revision, or zero before a baseline completes.</summary>
        public ulong AppliedHeadRevision => appliedHeadRevision;

        /// <summary>The sequencer's state.</summary>
        public DeltaSequencerState State => sequencer.State;

        /// <summary>Whether loss was seen and a new baseline is required.</summary>
        public bool NeedsResync => sequencer.NeedsResync;

        /// <summary>The reason a resync is required, when one is.</summary>
        public DeltaResyncReason ResyncReason => sequencer.ResyncReason;

        /// <summary>The highest dropped revision a new baseline has to reach.</summary>
        public ulong CoverageFloorRevision => sequencer.CoverageFloorRevision;

        /// <summary>Whether a coverage floor is set.</summary>
        public bool HasCoverageFloor => sequencer.HasCoverageFloor;

        /// <summary>Deltas currently held.</summary>
        public int BufferedCount => sequencer.BufferedCount;

        /// <summary>Payload bytes currently held.</summary>
        public long BufferedBytes => sequencer.BufferedBytes;

        /// <summary>Active members currently applied.</summary>
        public int MemberCount => members.Count;

        /// <summary>A copy of the applied head digest, or null before one exists.</summary>
        public byte[] CopyAppliedHeadDigest()
        {
            return appliedHeadDigest == null ? null : (byte[])appliedHeadDigest.Clone();
        }

        /// <summary>A copy of the currently applied active roster, ascending.</summary>
        public ulong[] CopyActiveRoster()
        {
            var roster = new ulong[members.Count];
            int index = 0;
            foreach (ulong steamId in members.Keys)
                roster[index++] = steamId;
            return roster;
        }

        /// <summary>One applied member's exact record.</summary>
        public bool TryGetMember(ulong steamId, out PartyHeadChange member)
        {
            return members.TryGetValue(steamId, out member);
        }

        /// <summary>
        /// Begin applying one full-party checkpoint baseline. A new baseline at or
        /// below the applied revision is refused (that is the stale answer); a
        /// baseline that does not reach the coverage floor is refused too. The
        /// caller applies the checkpoint's content and then calls
        /// <see cref="CompleteBaseline"/>, because receiving the receipt is not
        /// applying it.
        /// </summary>
        public bool TryBeginBaseline(ReplicationEpoch epoch,
            PartyCheckpointLoadReceipt receipt, byte[] expectedHeadDigest,
            out PartyConvergenceRefusal refusal)
        {
            refusal = PartyConvergenceRefusal.InvalidEpoch;
            if (!epoch.IsValid) return false;
            if (receipt == null)
            {
                refusal = PartyConvergenceRefusal.InvalidBaseline;
                return false;
            }
            if (expectedHeadDigest != null &&
                !PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(), expectedHeadDigest))
            {
                refusal = PartyConvergenceRefusal.HeadMismatch;
                return false;
            }
            if (pendingBaseline != null)
            {
                bool samePendingBaseline = pendingBaselineEpoch.Equals(epoch) &&
                    PartyCheckpointLoad.SameBytes(pendingBaseline.CopyBytes(),
                        receipt.CopyBytes());
                refusal = samePendingBaseline
                    ? PartyConvergenceRefusal.None
                    : PartyConvergenceRefusal.InvalidBaseline;
                return samePendingBaseline;
            }
            if (appliedBaseline != null && sequencer.HasEpoch &&
                sequencer.Epoch == epoch &&
                appliedBaseline.CampaignId != receipt.CampaignId)
            {
                refusal = PartyConvergenceRefusal.InvalidBaseline;
                return false;
            }

            if (!sequencer.BeginBaseline(epoch, receipt.HeadRevision))
            {
                refusal = PartyConvergenceRefusal.InvalidBaseline;
                return false;
            }

            pendingBaseline = receipt;
            pendingBaselineEpoch = epoch;
            releasedDelta = null;
            refusal = PartyConvergenceRefusal.None;
            return true;
        }

        /// <summary>
        /// Report that the exact checkpoint content was applied, completing the
        /// baseline. This installs the receipt's active members as the lane's
        /// applied party and replaces the removal ledger with the receipt's
        /// canonical snapshot, because a baseline replaces the state rather than
        /// advancing it.
        /// </summary>
        public bool CompleteBaseline(ReplicationEpoch epoch, ulong revision)
        {
            if (pendingBaseline == null || !pendingBaselineEpoch.Equals(epoch) ||
                revision != pendingBaseline.HeadRevision)
                return false;
            if (!sequencer.CompleteBaseline(epoch, revision)) return false;

            members.Clear();
            for (int index = 0; index < pendingBaseline.ActiveCount; index++)
            {
                PartyCheckpointMember record = pendingBaseline.GetActive(index);
                if (!PartyHeadChange.TryCreate(record.SteamId, record.CharacterRevision,
                        record.CopyDigest(), out PartyHeadChange change))
                {
                    Reset();
                    return false;
                }
                members.Add(change.SteamId, change);
            }
            removals.Clear();
            for (int index = 0; index < pendingBaseline.RemovalCount; index++)
                removals.Record(pendingBaseline.GetRemovedSteamId(index),
                    pendingBaseline.GetRemovedRevision(index));
            appliedBaseline = pendingBaseline;
            pendingBaseline = null;
            pendingBaselineEpoch = default;
            releasedDelta = null;
            baselineApplied = true;
            appliedHeadRevision = appliedBaseline.HeadRevision;
            appliedHeadDigest = appliedBaseline.CopyHeadDigest();
            return true;
        }

        /// <summary>Abandon a baseline that is being applied; the applied state does not move.</summary>
        public bool AbortBaseline()
        {
            if (pendingBaseline == null) return false;
            if (!sequencer.AbortBaseline()) return false;
            pendingBaseline = null;
            pendingBaselineEpoch = default;
            releasedDelta = null;
            return true;
        }

        /// <summary>
        /// Offer one later head delta. This only asks the sequencer what to do with
        /// it; nothing is applied and no applied revision moves. A held delta is
        /// released by <see cref="TryDequeueReplay"/>.
        /// </summary>
        public DeltaAdmission Admit(ReplicationEpoch epoch, PartyHeadDelta delta,
            int costBytes)
        {
            if (delta == null) return DeltaAdmission.Refused;
            DeltaAdmission admission = sequencer.Admit(epoch, delta.Revision,
                delta.PreviousRevision, costBytes, delta);
            if (admission == DeltaAdmission.ApplyNow)
                releasedDelta = delta;
            else if (admission == DeltaAdmission.GapResync ||
                admission == DeltaAdmission.OverflowResync)
                releasedDelta = null;
            return admission;
        }

        /// <summary>
        /// Apply a delta the sequencer just returned as
        /// <see cref="DeltaAdmission.ApplyNow"/>. The content and the applied
        /// revision move together, or neither does. Only the same immutable
        /// delta instance admitted for immediate application is accepted.
        /// </summary>
        public bool TryApplyNow(PartyHeadDelta delta)
        {
            if (delta == null || !ReferenceEquals(releasedDelta, delta) ||
                !CanApply(delta)) return false;
            if (!sequencer.MarkApplied(delta.Revision)) return false;
            ApplyContent(delta);
            releasedDelta = null;
            return true;
        }

        /// <summary>
        /// Hand out the lowest held delta, apply its content and move the applied
        /// revision. False means nothing is held (the lane is live again), or the
        /// replay stopped at a gap; <see cref="NeedsResync"/> says which.
        /// </summary>
        public bool TryDequeueReplay(out PartyHeadDelta delta)
        {
            delta = null;
            if (!sequencer.TryDequeueReplay(out ulong revision, out PartyHeadDelta held))
                return false;
            if (revision == 0UL || held == null || held.Revision != revision ||
                !CanApply(held))
            {
                // The replay cursor moved but this lane cannot hold the content.
                // Reset so the caller asks for a fresh baseline instead of
                // believing it applied a set with a hole in it.
                Reset();
                return false;
            }
            ApplyContent(held);
            delta = held;
            return true;
        }

        /// <summary>
        /// Whether this lane holds exactly one full party at the head its
        /// sequencer is on: the baseline is applied, no delta is held, no loss is
        /// pending and the party is one to four members.
        /// </summary>
        public bool IsConverged =>
            baselineApplied && appliedBaseline != null && sequencer.HasEpoch &&
            sequencer.HasAppliedRevision && !sequencer.NeedsResync &&
            sequencer.State == DeltaSequencerState.Live &&
            sequencer.BufferedCount == 0 &&
            appliedHeadDigest != null &&
            PartyConvergencePolicy.IsValidMemberCount(members.Count);

        /// <summary>
        /// Write the canonical summary of the exact party and head this lane
        /// holds, or refuse while it is not converged or its removal table has
        /// truncated. Both outputs are new arrays.
        /// </summary>
        public bool TryComputeSummary(out byte[] summaryBytes, out byte[] summaryDigest)
        {
            summaryBytes = null;
            summaryDigest = null;
            if (!IsConverged || appliedBaseline == null) return false;

            var removalList = new List<KeyValuePair<ulong, ulong>>(
                PartyConvergencePolicy.MaxRemovalRecords);
            if (!removals.TryCopySince(0UL, removalList)) return false;
            removalList.Sort(CompareRemoval);
            if (!PartyConvergencePolicy.IsValidRemovalCount(removalList.Count))
                return false;

            var bytes = new List<byte>(PartyConvergencePolicy.SummaryMaxBytes);
            bytes.Add((byte)'G');
            bytes.Add((byte)'K');
            bytes.Add((byte)'P');
            bytes.Add((byte)'Z');
            bytes.Add(PartyConvergencePolicy.SummaryVersion);
            PartyCheckpointRosterDigest.WriteUInt64(bytes, sequencer.Epoch.SessionEpoch);
            PartyCheckpointRosterDigest.WriteUInt64(bytes, sequencer.Epoch.WorldGenerationId);
            PartyCheckpointRosterDigest.WriteUInt64(bytes, sequencer.Epoch.BaselineRequestId);
            bytes.AddRange(appliedBaseline.CampaignId.ToByteArray());
            PartyCheckpointRosterDigest.WriteUInt64(bytes, appliedHeadRevision);
            bytes.AddRange(appliedHeadDigest);
            bytes.Add((byte)members.Count);
            foreach (KeyValuePair<ulong, PartyHeadChange> entry in members)
            {
                PartyCheckpointRosterDigest.WriteUInt64(bytes, entry.Key);
                PartyCheckpointRosterDigest.WriteUInt64(bytes, entry.Value.CharacterRevision);
                bytes.AddRange(entry.Value.CopyDigest());
            }
            bytes.Add((byte)removalList.Count);
            for (int index = 0; index < removalList.Count; index++)
            {
                PartyCheckpointRosterDigest.WriteUInt64(bytes, removalList[index].Key);
                PartyCheckpointRosterDigest.WriteUInt64(bytes, removalList[index].Value);
            }
            byte[] checksum = PartyCheckpointLoadReceipt.Hash(bytes);
            if (checksum == null) return false;
            bytes.AddRange(checksum);
            summaryBytes = bytes.ToArray();
            // The comparison digest is the SHA-256 of the complete canonical
            // summary, the same convention the baseline tracker's final summary
            // uses. The embedded checksum additionally catches transport damage
            // in the bytes themselves.
            summaryDigest = PartyCheckpointLoadReceipt.Hash(bytes);
            return summaryDigest != null;
        }

        /// <summary>
        /// Copy the complete removal snapshot a same-head replacement baseline
        /// must carry. The result is canonical ascending Steam-ID order. False
        /// means this lane is not converged or its bounded tombstone ledger has
        /// truncated, so it cannot provide a complete import snapshot.
        /// </summary>
        public bool TryCopyCanonicalRemovalSnapshot(
            out KeyValuePair<ulong, ulong>[] snapshot)
        {
            snapshot = null;
            if (!IsConverged) return false;
            var removalsSinceStart = new List<KeyValuePair<ulong, ulong>>(
                PartyConvergencePolicy.MaxRemovalRecords);
            if (!removals.TryCopySince(0UL, removalsSinceStart) ||
                !PartyConvergencePolicy.IsValidRemovalCount(removalsSinceStart.Count))
                return false;
            removalsSinceStart.Sort(CompareRemoval);
            snapshot = removalsSinceStart.ToArray();
            return true;
        }

        /// <summary>
        /// Compare one receiver's final summary with this lane's own. Refused when
        /// no baseline was ever applied, NotConverged while this lane is not
        /// converged, Malformed when the bytes are not a summary of this epoch and
        /// campaign, Agreed for the exact bytes, and Diverged otherwise with the
        /// differing member Steam IDs in ascending order.
        /// </summary>
        public BaselineReportVerdict VerifyReport(byte[] reportBytes,
            List<ulong> divergedMembers, out bool headDiverged,
            out bool removalsDiverged)
        {
            headDiverged = false;
            removalsDiverged = false;
            if (divergedMembers != null) divergedMembers.Clear();
            if (appliedBaseline == null) return BaselineReportVerdict.Refused;
            if (!TryComputeSummary(out byte[] ownBytes, out _))
                return BaselineReportVerdict.NotConverged;
            if (!PartyConvergenceSummary.TryParse(reportBytes,
                    out PartyConvergenceSummary report, out _))
                return BaselineReportVerdict.Malformed;
            if (!report.Epoch.Equals(sequencer.Epoch) ||
                report.CampaignId != appliedBaseline.CampaignId)
                return BaselineReportVerdict.Malformed;
            if (PartyCheckpointLoad.SameBytes(ownBytes, reportBytes))
                return BaselineReportVerdict.Agreed;

            headDiverged = report.HeadRevision != appliedHeadRevision ||
                !PartyCheckpointLoad.SameBytes(report.CopyHeadDigest(),
                    appliedHeadDigest);

            var union = new SortedSet<ulong>();
            foreach (ulong steamId in members.Keys) union.Add(steamId);
            for (int index = 0; index < report.MemberCount; index++)
                union.Add(report.GetMember(index).SteamId);
            foreach (ulong steamId in union)
            {
                bool ownHas = members.TryGetValue(steamId,
                    out PartyHeadChange ownMember);
                bool reportHas = report.TryGetMember(steamId,
                    out PartyHeadChange reportMember);
                bool equal = ownHas && reportHas &&
                    ownMember.CharacterRevision == reportMember.CharacterRevision &&
                    PartyCheckpointLoad.SameBytes(ownMember.CopyDigest(),
                        reportMember.CopyDigest());
                if (!equal && divergedMembers != null) divergedMembers.Add(steamId);
            }

            var ownRemovals = new List<KeyValuePair<ulong, ulong>>();
            if (!removals.TryCopySince(0UL, ownRemovals))
                return BaselineReportVerdict.NotConverged;
            ownRemovals.Sort(CompareRemoval);
            if (ownRemovals.Count != report.RemovalCount)
            {
                removalsDiverged = true;
            }
            else
            {
                for (int index = 0; index < ownRemovals.Count; index++)
                {
                    if (ownRemovals[index].Key != report.GetRemovedSteamId(index) ||
                        ownRemovals[index].Value != report.GetRemovedRevision(index))
                    {
                        removalsDiverged = true;
                        break;
                    }
                }
            }

            return BaselineReportVerdict.Diverged;
        }

        /// <summary>
        /// The joining player's post-release hold for this party set. Release needs
        /// a converged lane and the host's matching summary; the same 120-second
        /// bound ends it, and complete data wins over a spent bound. An unusable
        /// held time never times it out.
        /// </summary>
        public JoinerHoldVerdict JudgePostReleaseHold(float heldSeconds,
            bool hostConfirmed)
        {
            return BaselineConvergencePolicy.JudgeJoinerHold(heldSeconds,
                IsConverged ? 1 : 0, 1, hostConfirmed);
        }

        /// <summary>Whether a summary digest is exactly the one this lane holds now.</summary>
        public bool MatchesSummaryDigest(byte[] digest)
        {
            return TryComputeSummary(out _, out byte[] ownDigest) &&
                BaselineConvergencePolicy.DigestsMatch(digest, ownDigest);
        }

        /// <summary>Forget everything, including the epoch. A later baseline starts over.</summary>
        public void Reset()
        {
            sequencer.Reset();
            members.Clear();
            removals.Clear();
            pendingBaseline = null;
            pendingBaselineEpoch = default;
            appliedBaseline = null;
            releasedDelta = null;
            baselineApplied = false;
            appliedHeadRevision = 0UL;
            appliedHeadDigest = null;
        }

        private bool CanApply(PartyHeadDelta delta)
        {
            int projected = members.Count;
            for (int index = 0; index < delta.ChangedCount; index++)
            {
                PartyHeadChange change = delta.GetChanged(index);
                if (members.TryGetValue(change.SteamId, out PartyHeadChange existing))
                {
                    if (existing.CharacterRevision > change.CharacterRevision)
                        return false;
                    if (existing.CharacterRevision == change.CharacterRevision &&
                        !PartyCheckpointLoad.SameBytes(existing.CopyDigest(),
                            change.CopyDigest()))
                        return false;
                }
                else
                {
                    // A player who left can return only at a later head than the
                    // one that recorded the removal; a record at or below it would
                    // resurrect a tombstoned member.
                    if (removals.TryGetRevision(change.SteamId,
                            out ulong removedAtRevision) &&
                        delta.Revision <= removedAtRevision)
                        return false;
                    projected++;
                }
            }
            for (int index = 0; index < delta.RemovedCount; index++)
                if (members.ContainsKey(delta.GetRemoved(index))) projected--;
            return PartyConvergencePolicy.IsValidMemberCount(projected);
        }

        private void ApplyContent(PartyHeadDelta delta)
        {
            for (int index = 0; index < delta.RemovedCount; index++)
            {
                ulong steamId = delta.GetRemoved(index);
                members.Remove(steamId);
                removals.Record(steamId, delta.Revision);
            }
            for (int index = 0; index < delta.ChangedCount; index++)
                members[delta.GetChanged(index).SteamId] = delta.GetChanged(index);
            appliedHeadRevision = delta.Revision;
            appliedHeadDigest = delta.CopyHeadDigest();
        }

        private static int CompareRemoval(KeyValuePair<ulong, ulong> left,
            KeyValuePair<ulong, ulong> right)
        {
            return left.Key.CompareTo(right.Key);
        }
    }

    /// <summary>Why a party summary was refused.</summary>
    public enum PartyConvergenceSummaryFailure : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The bytes are not a whole summary.</summary>
        InvalidLength = 1,

        /// <summary>The four magic bytes are wrong.</summary>
        InvalidMagic = 2,

        /// <summary>The version byte is not supported.</summary>
        InvalidVersion = 3,

        /// <summary>The epoch is missing or invalid.</summary>
        InvalidEpoch = 4,

        /// <summary>The campaign is missing.</summary>
        InvalidCampaign = 5,

        /// <summary>The head revision or digest is malformed.</summary>
        InvalidHead = 6,

        /// <summary>A member entry is malformed, unordered or repeated.</summary>
        InvalidMember = 7,

        /// <summary>A removal entry is malformed, unordered or repeated.</summary>
        InvalidRemoval = 8,

        /// <summary>The checksum is wrong or not a digest.</summary>
        InvalidDigest = 9
    }

    /// <summary>
    /// The strict parser for a lane's canonical party summary. The layout is the
    /// lane's, not a wire frame: magic, version, epoch, campaign, head revision and
    /// digest, a bounded ascending member table, a bounded ascending removal table
    /// and a checksum. A summary is a comparison value for the final-summary
    /// exchange; it carries no authority and is never trusted for anything except
    /// agreement with the host's own lane.
    /// </summary>
    public sealed class PartyConvergenceSummary
    {
        private readonly byte[] bytes;
        private readonly byte[] digest;
        private readonly byte[] headDigest;
        private readonly PartyHeadChange[] members;
        private readonly ulong[] removedSteamIds;
        private readonly ulong[] removedRevisions;

        private PartyConvergenceSummary(byte[] ownedBytes, byte[] ownedDigest,
            ReplicationEpoch epoch, Guid campaignId, ulong headRevision,
            byte[] ownedHeadDigest, PartyHeadChange[] ownedMembers,
            ulong[] ownedRemovedSteamIds, ulong[] ownedRemovedRevisions)
        {
            bytes = ownedBytes;
            digest = ownedDigest;
            Epoch = epoch;
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headDigest = ownedHeadDigest;
            members = ownedMembers;
            removedSteamIds = ownedRemovedSteamIds;
            removedRevisions = ownedRemovedRevisions;
        }

        /// <summary>The epoch the summary is scoped to.</summary>
        public ReplicationEpoch Epoch { get; }

        /// <summary>The campaign the party belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The exact head revision applied.</summary>
        public ulong HeadRevision { get; }

        /// <summary>How many active members the summary holds.</summary>
        public int MemberCount => members.Length;

        /// <summary>How many removal records the summary holds.</summary>
        public int RemovalCount => removedSteamIds.Length;

        /// <summary>One active member, ascending.</summary>
        public PartyHeadChange GetMember(int index)
        {
            if (index < 0 || index >= members.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return members[index];
        }

        /// <summary>Whether one Steam ID is an active member.</summary>
        public bool TryGetMember(ulong steamId, out PartyHeadChange member)
        {
            for (int index = 0; index < members.Length; index++)
                if (members[index].SteamId == steamId)
                {
                    member = members[index];
                    return true;
                }
            member = null;
            return false;
        }

        /// <summary>One removed Steam ID, ascending.</summary>
        public ulong GetRemovedSteamId(int index)
        {
            if (index < 0 || index >= removedSteamIds.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return removedSteamIds[index];
        }

        /// <summary>The revision at which the removal at this index happened.</summary>
        public ulong GetRemovedRevision(int index)
        {
            if (index < 0 || index >= removedRevisions.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return removedRevisions[index];
        }

        /// <summary>A copy of the head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>A copy of the complete canonical summary bytes.</summary>
        public byte[] CopyBytes()
        {
            return (byte[])bytes.Clone();
        }

        /// <summary>
        /// A copy of the comparison digest: the SHA-256 of the complete canonical
        /// summary bytes, which is what the final-summary exchange compares.
        /// </summary>
        public byte[] CopyDigest()
        {
            return (byte[])digest.Clone();
        }

        /// <summary>A copy of the summary's embedded checksum (its last 32 bytes).</summary>
        public byte[] CopyChecksum()
        {
            var checksum = new byte[PartyConvergencePolicy.DigestBytes];
            Buffer.BlockCopy(bytes, bytes.Length - PartyConvergencePolicy.DigestBytes,
                checksum, 0, checksum.Length);
            return checksum;
        }

        /// <summary>Parse one exact canonical summary.</summary>
        public static bool TryParse(byte[] encoded,
            out PartyConvergenceSummary summary,
            out PartyConvergenceSummaryFailure failure)
        {
            summary = null;
            failure = PartyConvergenceSummaryFailure.InvalidLength;
            if (encoded == null ||
                encoded.Length < PartyConvergencePolicy.SummaryHeaderBytes +
                    PartyConvergencePolicy.SummaryMemberBytes + 1 +
                    PartyConvergencePolicy.DigestBytes ||
                encoded.Length > PartyConvergencePolicy.SummaryMaxBytes)
                return false;
            try
            {
                var owned = (byte[])encoded.Clone();
                if (owned[0] != (byte)'G' || owned[1] != (byte)'K' ||
                    owned[2] != (byte)'P' || owned[3] != (byte)'Z')
                {
                    failure = PartyConvergenceSummaryFailure.InvalidMagic;
                    return false;
                }
                if (owned[4] != PartyConvergencePolicy.SummaryVersion)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidVersion;
                    return false;
                }

                int offset = 5;
                ulong sessionEpoch = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                ulong worldGeneration = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                ulong baselineRequest = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                if (sessionEpoch == 0UL)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidEpoch;
                    return false;
                }
                var epoch = new ReplicationEpoch(sessionEpoch, worldGeneration,
                    baselineRequest);

                var campaignBytes = new byte[16];
                Buffer.BlockCopy(owned, offset, campaignBytes, 0, 16);
                offset += 16;
                var campaignId = new Guid(campaignBytes);
                if (campaignId == Guid.Empty)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidCampaign;
                    return false;
                }

                ulong headRevision = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                var headDigest = new byte[PartyConvergencePolicy.DigestBytes];
                Buffer.BlockCopy(owned, offset, headDigest, 0, headDigest.Length);
                offset += headDigest.Length;
                if (headRevision == 0UL ||
                    !PartyConvergencePolicy.IsValidDigest(headDigest))
                {
                    failure = PartyConvergenceSummaryFailure.InvalidHead;
                    return false;
                }

                int memberCount = owned[offset++];
                if (!PartyConvergencePolicy.IsValidMemberCount(memberCount))
                {
                    failure = PartyConvergenceSummaryFailure.InvalidMember;
                    return false;
                }
                int expectedLength = PartyConvergencePolicy.SummaryHeaderBytes +
                    memberCount * PartyConvergencePolicy.SummaryMemberBytes + 1 +
                    PartyConvergencePolicy.DigestBytes;
                if (owned.Length < expectedLength)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidLength;
                    return false;
                }

                var members = new PartyHeadChange[memberCount];
                ulong previous = 0UL;
                for (int index = 0; index < memberCount; index++)
                {
                    ulong steamId = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                    ulong characterRevision = PartyCheckpointRosterDigest.ReadUInt64(
                        owned, ref offset);
                    var digest = new byte[PartyConvergencePolicy.DigestBytes];
                    Buffer.BlockCopy(owned, offset, digest, 0, digest.Length);
                    offset += digest.Length;
                    if (steamId == 0UL || steamId <= previous ||
                        characterRevision == 0UL ||
                        !PartyConvergencePolicy.IsValidDigest(digest) ||
                        !PartyHeadChange.TryCreate(steamId, characterRevision, digest,
                            out PartyHeadChange member))
                    {
                        failure = PartyConvergenceSummaryFailure.InvalidMember;
                        return false;
                    }
                    previous = steamId;
                    members[index] = member;
                }

                int removalCount = owned[offset++];
                if (!PartyConvergencePolicy.IsValidRemovalCount(removalCount))
                {
                    failure = PartyConvergenceSummaryFailure.InvalidRemoval;
                    return false;
                }
                expectedLength += removalCount *
                    PartyConvergencePolicy.SummaryRemovalBytes;
                if (owned.Length != expectedLength)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidLength;
                    return false;
                }

                var removedSteamIds = new ulong[removalCount];
                var removedRevisions = new ulong[removalCount];
                previous = 0UL;
                for (int index = 0; index < removalCount; index++)
                {
                    ulong steamId = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                    ulong revision = PartyCheckpointRosterDigest.ReadUInt64(owned, ref offset);
                    if (steamId == 0UL || steamId <= previous || revision == 0UL)
                    {
                        failure = PartyConvergenceSummaryFailure.InvalidRemoval;
                        return false;
                    }
                    previous = steamId;
                    removedSteamIds[index] = steamId;
                    removedRevisions[index] = revision;
                }

                // A member and a removal may name the same Steam ID: a player who
                // left and rejoined later appears in both tables, and the removal
                // is kept so an older capture cannot resurrect them. The lane's
                // ordered application is what proves the rejoin came later; the
                // summary only carries the exact values.
                int checksumOffset = owned.Length - PartyConvergencePolicy.DigestBytes;
                if (offset != checksumOffset)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidLength;
                    return false;
                }
                byte[] checksum = Hash(owned, 0, checksumOffset);
                if (checksum == null || !SameAt(owned, checksumOffset, checksum))
                {
                    failure = PartyConvergenceSummaryFailure.InvalidDigest;
                    return false;
                }

                byte[] comparisonDigest = Hash(owned, 0, owned.Length);
                if (comparisonDigest == null)
                {
                    failure = PartyConvergenceSummaryFailure.InvalidDigest;
                    return false;
                }

                summary = new PartyConvergenceSummary(owned, comparisonDigest, epoch,
                    campaignId, headRevision, headDigest, members,
                    removedSteamIds, removedRevisions);
                failure = PartyConvergenceSummaryFailure.None;
                return true;
            }
            catch (Exception)
            {
                summary = null;
                failure = PartyConvergenceSummaryFailure.InvalidLength;
                return false;
            }
        }

        private static byte[] Hash(byte[] bytes, int offset, int count)
        {
            try
            {
                using (System.Security.Cryptography.SHA256 algorithm =
                    System.Security.Cryptography.SHA256.Create())
                    return algorithm.ComputeHash(bytes, offset, count);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool SameAt(byte[] buffer, int offset, byte[] expected)
        {
            if (buffer == null || expected == null || offset < 0 ||
                offset + expected.Length > buffer.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < expected.Length; index++)
                difference |= buffer[offset + index] ^ expected[index];
            return difference == 0;
        }
    }

    /// <summary>
    /// One host-authored statement of the head the host currently holds. The
    /// sequence is monotonic for one lane and epoch, so a client can reject a
    /// duplicate or delayed notice; the digest lets it tell an agreement from a
    /// same-revision disagreement.
    /// </summary>
    public sealed class PartyHeadAnnouncement
    {
        private readonly byte[] headDigest;

        private PartyHeadAnnouncement(ReplicationEpoch epoch, ulong revision,
            byte[] ownedDigest, ulong sequence)
        {
            Epoch = epoch;
            Revision = revision;
            headDigest = ownedDigest;
            Sequence = sequence;
        }

        /// <summary>The epoch the notice is scoped to.</summary>
        public ReplicationEpoch Epoch { get; }

        /// <summary>The host's current head revision.</summary>
        public ulong Revision { get; }

        /// <summary>The notice's monotonic sequence for this lane.</summary>
        public ulong Sequence { get; }

        /// <summary>A copy of the announced head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>Create one exact announcement.</summary>
        public static bool TryCreate(ReplicationEpoch epoch, ulong revision,
            byte[] digest, ulong sequence, out PartyHeadAnnouncement announcement)
        {
            announcement = null;
            if (!epoch.IsValid || revision == 0UL || sequence == 0UL ||
                !PartyConvergencePolicy.IsValidDigest(digest))
                return false;
            announcement = new PartyHeadAnnouncement(epoch, revision,
                (byte[])digest.Clone(), sequence);
            return true;
        }
    }

    /// <summary>
    /// The host's bounded replication of one later head. A head is announced once a
    /// second, at most five times (the same bound the final-summary notice uses);
    /// an acknowledged episode ends at once, a newer head starts a fresh episode
    /// and continues the same sequence, and an older or conflicting head is
    /// refused. Reset clears only the episode; the immutable epoch's sequence
    /// continues for the lifetime of this instance. Nothing is sent from here: the
    /// caller takes each announcement to its transport.
    /// </summary>
    public sealed class PartyHeadReplicator
    {
        private readonly ReplicationEpoch epoch;
        private bool hasHead;
        private bool complete;
        private ulong revision;
        private byte[] headDigest;
        private ulong sequence;
        private int attempts;
        private float nextNoticeAt;

        private PartyHeadReplicator(ReplicationEpoch ownedEpoch)
        {
            epoch = ownedEpoch;
        }

        /// <summary>The epoch every notice is scoped to.</summary>
        public ReplicationEpoch Epoch => epoch;

        /// <summary>Whether a head is being announced.</summary>
        public bool HasHead => hasHead;

        /// <summary>Whether the current episode was acknowledged.</summary>
        public bool IsComplete => complete;

        /// <summary>Whether the current episode spent its notice bound.</summary>
        public bool IsExhausted => hasHead && !complete &&
            attempts >= PartyConvergencePolicy.MaxHeadNotices;

        /// <summary>Notices made in the current episode.</summary>
        public int Attempts => attempts;

        /// <summary>The last notice sequence used.</summary>
        public ulong Sequence => sequence;

        /// <summary>Create one replicator scoped to a valid epoch.</summary>
        public static bool TryCreate(ReplicationEpoch epoch,
            out PartyHeadReplicator replicator)
        {
            replicator = null;
            if (!epoch.IsValid) return false;
            replicator = new PartyHeadReplicator(epoch);
            return true;
        }

        /// <summary>
        /// Begin announcing a head the host has advanced to. The same head is a
        /// no-op, an older head is refused, and the same revision with another
        /// digest is refused as a conflict. A newer head starts a fresh episode.
        /// </summary>
        public bool TryBegin(ulong headRevision, byte[] digest)
        {
            if (headRevision == 0UL || !PartyConvergencePolicy.IsValidDigest(digest))
                return false;
            if (hasHead)
            {
                if (headRevision < revision) return false;
                if (headRevision == revision) return false;
            }
            revision = headRevision;
            headDigest = (byte[])digest.Clone();
            attempts = 0;
            nextNoticeAt = 0f;
            complete = false;
            hasHead = true;
            return true;
        }

        /// <summary>
        /// The next notice that is due: at most
        /// <see cref="PartyConvergencePolicy.MaxHeadNotices"/> per episode, one a
        /// second. A non-finite or negative reading produces no notice.
        /// </summary>
        public bool TryNextNotice(float nowSeconds,
            out PartyHeadAnnouncement announcement)
        {
            announcement = null;
            if (!hasHead || complete ||
                attempts >= PartyConvergencePolicy.MaxHeadNotices ||
                !BaselineConvergencePolicy.IsFiniteSeconds(nowSeconds) ||
                nowSeconds < nextNoticeAt)
                return false;
            if (sequence == ulong.MaxValue) return false;

            sequence++;
            attempts++;
            nextNoticeAt = nowSeconds + PartyConvergencePolicy.HeadNoticeRetrySeconds;
            return PartyHeadAnnouncement.TryCreate(epoch, revision, headDigest,
                sequence, out announcement);
        }

        /// <summary>End the current episode: the receiver reported this head.</summary>
        public bool Acknowledge()
        {
            if (!hasHead || complete) return false;
            complete = true;
            return true;
        }

        /// <summary>The head being announced, when there is one.</summary>
        public bool TryGetHead(out ulong headRevision, out byte[] digest)
        {
            headRevision = revision;
            digest = headDigest == null ? null : (byte[])headDigest.Clone();
            return hasHead;
        }

        /// <summary>
        /// Forget the head and the episode while keeping the sequence monotonic
        /// for this instance's immutable epoch. Create a new replicator for a new
        /// epoch.
        /// </summary>
        public void Reset()
        {
            hasHead = false;
            complete = false;
            revision = 0UL;
            headDigest = null;
            attempts = 0;
            nextNoticeAt = 0f;
        }
    }

    /// <summary>
    /// The client's detection of later host heads. It keeps a bounded table of
    /// announced heads this lane has not applied yet, refuses duplicates and
    /// out-of-order notices by the sequence, and says whether the lane can still
    /// bridge the advance with ordered deltas or needs a fresh checkpoint. It
    /// decides nothing about authority: the caller validates the sender, session
    /// and epoch before offering a notice.
    /// </summary>
    public sealed class PartyLaterHeadObserver
    {
        private sealed class PendingHead
        {
            internal byte[] Digest;
            internal int Attempts;
        }

        private readonly ReplicationEpoch epoch;
        private readonly SortedDictionary<ulong, PendingHead> pending =
            new SortedDictionary<ulong, PendingHead>();
        private ulong highWaterSequence;

        private PartyLaterHeadObserver(ReplicationEpoch ownedEpoch)
        {
            epoch = ownedEpoch;
        }

        /// <summary>The epoch every notice is checked against.</summary>
        public ReplicationEpoch Epoch => epoch;

        /// <summary>How many announced heads are still unapplied.</summary>
        public int PendingCount => pending.Count;

        /// <summary>The highest accepted notice sequence.</summary>
        public ulong HighWaterSequence => highWaterSequence;

        /// <summary>Create one observer scoped to a valid epoch.</summary>
        public static bool TryCreate(ReplicationEpoch epoch,
            out PartyLaterHeadObserver observer)
        {
            observer = null;
            if (!epoch.IsValid) return false;
            observer = new PartyLaterHeadObserver(epoch);
            return true;
        }

        /// <summary>
        /// Judge one host announcement against the lane's applied head. A duplicate
        /// or delayed sequence is ignored; an announcement of the applied head
        /// agrees or reports a same-revision disagreement; a newer head is detected
        /// as an advance while the lane can still bridge it, and requires a
        /// checkpoint after loss, a gap, a conflicting digest or a full table. The
        /// sixth notice of one head is out of contract and refused.
        /// </summary>
        public PartyLaterHeadVerdict Observe(PartyConvergenceLane lane,
            PartyHeadAnnouncement announcement)
        {
            if (lane == null) return PartyLaterHeadVerdict.Refused;
            if (!lane.HasEpoch || !lane.Epoch.Equals(epoch))
                return PartyLaterHeadVerdict.Ignored;
            return Observe(announcement, lane.AppliedHeadRevision,
                lane.CopyAppliedHeadDigest(), lane.NeedsResync);
        }

        /// <summary>
        /// The same judgement without a lane, for a production path that has the
        /// exact applied head and its digest from a canonical receipt. It performs
        /// the same sequence, epoch, revision, digest and bound rules and changes
        /// nothing but this observer's bounded announcement table.
        /// </summary>
        public PartyLaterHeadVerdict Observe(PartyHeadAnnouncement announcement,
            ulong appliedHeadRevision, byte[] appliedHeadDigest, bool needsResync)
        {
            if (announcement == null) return PartyLaterHeadVerdict.Refused;
            if (!announcement.Epoch.Equals(epoch))
                return PartyLaterHeadVerdict.Ignored;
            if (announcement.Sequence <= highWaterSequence ||
                announcement.Sequence == ulong.MaxValue)
                return PartyLaterHeadVerdict.Ignored;
            highWaterSequence = announcement.Sequence;

            if (announcement.Revision < appliedHeadRevision)
                return PartyLaterHeadVerdict.Ignored;
            if (announcement.Revision == appliedHeadRevision)
            {
                if (appliedHeadDigest != null && PartyCheckpointLoad.SameBytes(
                        appliedHeadDigest, announcement.CopyHeadDigest()))
                {
                    RemoveApplied(appliedHeadRevision);
                    return PartyLaterHeadVerdict.Current;
                }
                return PartyLaterHeadVerdict.CheckpointRequired;
            }

            if (needsResync)
                return PartyLaterHeadVerdict.CheckpointRequired;

            if (pending.TryGetValue(announcement.Revision, out PendingHead existing))
            {
                if (!PartyCheckpointLoad.SameBytes(existing.Digest,
                        announcement.CopyHeadDigest()))
                    return PartyLaterHeadVerdict.CheckpointRequired;
                if (existing.Attempts >= PartyConvergencePolicy.MaxHeadNotices)
                    return PartyLaterHeadVerdict.Refused;
                existing.Attempts++;
                return PartyLaterHeadVerdict.AdvanceDetected;
            }

            if (pending.Count >= PartyConvergencePolicy.MaxTrackedHeadNotices)
                return PartyLaterHeadVerdict.CheckpointRequired;

            var added = new PendingHead
            {
                Digest = announcement.CopyHeadDigest(),
                Attempts = 1
            };
            pending.Add(announcement.Revision, added);
            return PartyLaterHeadVerdict.AdvanceDetected;
        }

        /// <summary>
        /// Match the pending table with what the lane applied. Entries at or below
        /// the applied head are cleared; an entry at exactly the applied revision
        /// must agree with its digest. Returns Current when nothing is pending,
        /// AdvanceDetected while a newer head is still outstanding, and
        /// CheckpointRequired when the applied head contradicts a pending entry or
        /// the lane needs a resync.
        /// </summary>
        public PartyLaterHeadVerdict Synchronize(PartyConvergenceLane lane)
        {
            if (lane == null) return PartyLaterHeadVerdict.Refused;
            if (!lane.HasEpoch || !lane.Epoch.Equals(epoch))
                return PartyLaterHeadVerdict.Ignored;
            return Synchronize(lane.AppliedHeadRevision,
                lane.CopyAppliedHeadDigest(), lane.NeedsResync);
        }

        /// <summary>
        /// The same synchronization without a lane, for a production receipt holder.
        /// </summary>
        public PartyLaterHeadVerdict Synchronize(ulong appliedHeadRevision,
            byte[] appliedHeadDigest, bool needsResync)
        {
            if (needsResync) return PartyLaterHeadVerdict.CheckpointRequired;
            if (pending.TryGetValue(appliedHeadRevision, out PendingHead atApplied))
            {
                if (appliedHeadDigest == null || !PartyCheckpointLoad.SameBytes(
                        atApplied.Digest, appliedHeadDigest))
                    return PartyLaterHeadVerdict.CheckpointRequired;
            }
            RemoveApplied(appliedHeadRevision);
            return pending.Count == 0
                ? PartyLaterHeadVerdict.Current
                : PartyLaterHeadVerdict.AdvanceDetected;
        }

        /// <summary>Forget every pending head and the sequence high-water mark.</summary>
        public void Reset()
        {
            pending.Clear();
            highWaterSequence = 0UL;
        }

        private void RemoveApplied(ulong appliedRevision)
        {
            var remove = new List<ulong>();
            foreach (ulong revision in pending.Keys)
            {
                if (revision > appliedRevision) continue;
                remove.Add(revision);
            }
            for (int index = 0; index < remove.Count; index++)
                pending.Remove(remove[index]);
        }
    }
}
