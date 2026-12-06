using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why a full-party checkpoint load was refused before any member record was
    /// installed.
    /// </summary>
    public enum PartyCheckpointLoadRefusal : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The accepted join claim is missing or malformed.</summary>
        InvalidClaim = 1,

        /// <summary>A retained character descriptor is missing or malformed.</summary>
        InvalidMember = 2,

        /// <summary>Two retained descriptors name the same Steam ID.</summary>
        DuplicateMember = 3,

        /// <summary>The checkpoint's active roster is not the frozen one the claim names.</summary>
        RosterMismatch = 4,

        /// <summary>An active roster member has no retained character record.</summary>
        MissingActiveMember = 5,

        /// <summary>The local actor is not one of the checkpoint's active members.</summary>
        LocalActorNotActive = 6,

        /// <summary>The checkpoint's saved host is not one of its active members.</summary>
        HostNotActive = 7,

        /// <summary>The installed head belongs to another campaign.</summary>
        ForeignCampaign = 8,

        /// <summary>The same revision was installed with different bytes.</summary>
        HeadMismatch = 9,

        /// <summary>The installed head is newer than the checkpoint offered to load.</summary>
        StaleHead = 10,

        /// <summary>The exact head is already installed; there is nothing to load.</summary>
        AlreadyInstalled = 11,

        /// <summary>The load is not in a state that accepts the call.</summary>
        NotLoading = 12,

        /// <summary>The step named is not the current one.</summary>
        WrongMember = 13,

        /// <summary>The load cannot be completed until every active member is installed.</summary>
        Incomplete = 14,

        /// <summary>A receipt's active record differs from the retained record it names.</summary>
        MemberMismatch = 15
    }

    /// <summary>
    /// Bounds for one full-party checkpoint load. The active party is the
    /// reviewed one-to-four players the game supports; the retained table is the
    /// manifest's own ceiling. These are proposals until the owner signs them off
    /// against installed saves.
    /// </summary>
    public static class PartyCheckpointLoadPolicy
    {
        /// <summary>Active players in one party, the host included.</summary>
        public const int MaxActiveMembers = 4;

        /// <summary>Retained character records a manifest may carry.</summary>
        public const int MaxRetainedMembers = 64;

        /// <summary>Removal records a complete baseline may carry for convergence.</summary>
        public const int MaxBaselineRemovalRecords = MaxRetainedMembers;

        /// <summary>Length of every identity digest in this file.</summary>
        public const int DigestBytes = 32;

        // 4 magic, 1 version, 16 campaign, 8 head revision, 32 head digest,
        // 8 saved host, 8 local actor, 1 active count.
        /// <summary>Bytes in a receipt before any active member entry.</summary>
        public const int ReceiptHeaderBytes = 4 + 1 + 16 + 8 + DigestBytes + 8 + 8 + 1;

        /// <summary>Bytes in one active member entry: Steam ID, revision, digest.</summary>
        public const int ReceiptMemberBytes = 8 + 8 + DigestBytes;

        /// <summary>Bytes in one baseline removal entry: Steam ID and removal revision.</summary>
        public const int ReceiptRemovalBytes = 8 + 8;

        /// <summary>The largest receipt this layout can produce.</summary>
        public const int ReceiptMaxBytes = ReceiptHeaderBytes +
            MaxActiveMembers * ReceiptMemberBytes + 2 * DigestBytes + 1 +
            MaxBaselineRemovalRecords * ReceiptRemovalBytes;

        /// <summary>Whether an active count is a supported party.</summary>
        public static bool IsValidActiveCount(int count)
        {
            return count >= 1 && count <= MaxActiveMembers;
        }

        /// <summary>Whether a retained count is a supported manifest.</summary>
        public static bool IsValidRetainedCount(int count)
        {
            return count >= 1 && count <= MaxRetainedMembers;
        }

        /// <summary>
        /// Whether a digest can name bytes: exactly the digest length and not all
        /// zero. This matches the wire rule the baseline tracker uses.
        /// </summary>
        public static bool IsValidDigest(byte[] digest)
        {
            if (digest == null || digest.Length != DigestBytes)
                return false;

            int nonzero = 0;
            for (int index = 0; index < DigestBytes; index++)
                nonzero |= digest[index];
            return nonzero != 0;
        }
    }

    /// <summary>
    /// One retained character's exact identity: the Steam ID that owns it, that
    /// character's independent revision and the SHA-256 of its complete personal
    /// record. The descriptor is immutable and owns its digest bytes.
    /// </summary>
    public sealed class PartyCheckpointMember
    {
        private readonly byte[] digest;

        private PartyCheckpointMember(ulong steamId, ulong characterRevision, byte[] ownedDigest)
        {
            SteamId = steamId;
            CharacterRevision = characterRevision;
            digest = ownedDigest;
        }

        /// <summary>The owning Steam ID. Never zero.</summary>
        public ulong SteamId { get; }

        /// <summary>The character's independent nonzero revision.</summary>
        public ulong CharacterRevision { get; }

        /// <summary>A copy of the record digest.</summary>
        public byte[] CopyDigest()
        {
            return (byte[])digest.Clone();
        }

        /// <summary>Create one exact retained-character descriptor.</summary>
        public static bool TryCreate(ulong steamId, ulong characterRevision,
            byte[] digestBytes, out PartyCheckpointMember member)
        {
            member = null;
            if (steamId == 0UL || characterRevision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(digestBytes))
                return false;

            member = new PartyCheckpointMember(steamId, characterRevision,
                (byte[])digestBytes.Clone());
            return true;
        }

        internal static int Compare(PartyCheckpointMember left, PartyCheckpointMember right)
        {
            if (left == null) return right == null ? 0 : -1;
            if (right == null) return 1;
            return left.SteamId.CompareTo(right.SteamId);
        }
    }

    /// <summary>
    /// The accepted join identity a received checkpoint has to match: the exact
    /// campaign head the transfer admitted, the saved host, and the frozen active
    /// roster the join was accepted for. Nothing here proves the campaign, the
    /// sender or the session; the transfer admission already did that.
    /// </summary>
    public sealed class PartyCheckpointClaim
    {
        private readonly ulong[] activeRoster;

        private PartyCheckpointClaim(Guid campaignId, ulong headRevision,
            byte[] ownedHeadDigest, ulong hostSteamId, ulong[] ownedRoster)
        {
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headDigest = ownedHeadDigest;
            HostSteamId = hostSteamId;
            activeRoster = ownedRoster;
        }

        private readonly byte[] headDigest;

        /// <summary>The campaign the checkpoint belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The exact head revision the transfer admitted.</summary>
        public ulong HeadRevision { get; }

        /// <summary>The exact saved host. Never zero.</summary>
        public ulong HostSteamId { get; }

        /// <summary>How many active players the frozen roster names.</summary>
        public int ActiveCount => activeRoster.Length;

        /// <summary>A copy of the frozen active roster, ascending.</summary>
        public ulong[] CopyRoster()
        {
            return (ulong[])activeRoster.Clone();
        }

        /// <summary>The active Steam ID at one index of the frozen roster.</summary>
        public ulong GetActive(int index)
        {
            if (index < 0 || index >= activeRoster.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return activeRoster[index];
        }

        /// <summary>Whether the frozen roster contains the Steam ID.</summary>
        public bool IsActive(ulong steamId)
        {
            for (int index = 0; index < activeRoster.Length; index++)
                if (activeRoster[index] == steamId) return true;
            return false;
        }

        /// <summary>A copy of the exact head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>
        /// Create the claim. The roster is copied, must be ascending, unique,
        /// nonzero and one to four members. The host is checked against it by the
        /// load, because a claim whose host is not active is a bad claim and not a
        /// malformed roster.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong headRevision,
            byte[] headDigestBytes, ulong hostSteamId, IList<ulong> frozenRoster,
            out PartyCheckpointClaim claim)
        {
            claim = null;
            if (campaignId == Guid.Empty || headRevision == 0UL || hostSteamId == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(headDigestBytes) ||
                !TryCopyRoster(frozenRoster, out ulong[] roster))
                return false;

            claim = new PartyCheckpointClaim(campaignId, headRevision,
                (byte[])headDigestBytes.Clone(), hostSteamId, roster);
            return true;
        }

        private static bool TryCopyRoster(IList<ulong> source, out ulong[] roster)
        {
            roster = null;
            int count;
            try { count = source == null ? 0 : source.Count; }
            catch (Exception) { return false; }
            if (!PartyCheckpointLoadPolicy.IsValidActiveCount(count)) return false;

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
            catch (Exception)
            {
                return false;
            }

            roster = copy;
            return true;
        }
    }

    /// <summary>
    /// The head a machine already has installed. It is compared exactly with the
    /// candidate: another campaign is foreign, a newer revision makes the
    /// candidate stale, and the same revision with other bytes is a mismatch.
    /// Equal bytes mean there is nothing to load.
    /// </summary>
    public sealed class PartyCheckpointInstalledHead
    {
        private readonly byte[] digest;

        private PartyCheckpointInstalledHead(Guid campaignId, ulong revision, byte[] ownedDigest)
        {
            CampaignId = campaignId;
            Revision = revision;
            digest = ownedDigest;
        }

        /// <summary>The campaign that head belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The installed revision. Never zero.</summary>
        public ulong Revision { get; }

        /// <summary>A copy of the installed head digest.</summary>
        public byte[] CopyDigest()
        {
            return (byte[])digest.Clone();
        }

        /// <summary>Create an installed-head value.</summary>
        public static bool TryCreate(Guid campaignId, ulong revision, byte[] digestBytes,
            out PartyCheckpointInstalledHead installed)
        {
            installed = null;
            if (campaignId == Guid.Empty || revision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(digestBytes))
                return false;

            installed = new PartyCheckpointInstalledHead(campaignId, revision,
                (byte[])digestBytes.Clone());
            return true;
        }
    }

    /// <summary>One member's turn in a full-party load plan.</summary>
    public sealed class PartyCheckpointLoadStep
    {
        internal PartyCheckpointLoadStep(PartyCheckpointMember member, bool isLocal,
            bool isHost, int ordinal, int total)
        {
            Member = member;
            IsLocal = isLocal;
            IsHost = isHost;
            Ordinal = ordinal;
            Total = total;
        }

        /// <summary>The exact record this step installs.</summary>
        public PartyCheckpointMember Member { get; }

        /// <summary>The Steam ID of the record.</summary>
        public ulong SteamId => Member.SteamId;

        /// <summary>The character revision of the record.</summary>
        public ulong CharacterRevision => Member.CharacterRevision;

        /// <summary>Whether this is the loading player's own record.</summary>
        public bool IsLocal { get; }

        /// <summary>Whether this is the saved host's record.</summary>
        public bool IsHost { get; }

        /// <summary>One-based position in the plan.</summary>
        public int Ordinal { get; }

        /// <summary>Number of active records the plan installs.</summary>
        public int Total { get; }
    }

    /// <summary>
    /// The portable full-party checkpoint load.
    ///
    /// A received checkpoint carries one personal record per retained character,
    /// and a frozen active roster of one to four players. Loading the party means
    /// installing every active member's exact record, not only the newcomer's:
    /// the local player's record first (it has to exist before that keeper can be
    /// activated), then the other active members in ascending Steam-ID order. A
    /// retained character outside the active roster is not a load step; it stays
    /// carried by the checkpoint but is not made playable here.
    ///
    /// The load binds the exact campaign, head revision and head digest from the
    /// accepted claim, compares them with any installed head, and checks every
    /// active record against the retained table. It records what the caller has
    /// already installed: arrival of bytes is not installation, so only
    /// <see cref="MarkInstalled"/> moves the plan. Completion yields a canonical
    /// receipt, the portable statement a host can compare with a client's final
    /// summary. The caller supplies the complete bounded removal snapshot for
    /// this checkpoint; the receipt binds it to the exact head so replacement
    /// baselines preserve the history used by summaries. It reads no clock, writes
    /// no log, starts no work and touches no file or game state.
    /// </summary>
    public sealed class PartyCheckpointLoad
    {
        private readonly PartyCheckpointMember[] steps;
        private readonly bool[] installed;
        private readonly bool[] carried;
        private readonly byte[] retainedDigest;
        private readonly KeyValuePair<ulong, ulong>[] canonicalRemovals;
        private int nextStep;
        private int installedCount;
        private int carriedCount;
        private bool aborted;

        private PartyCheckpointLoad(PartyCheckpointClaim claim, ulong localActor,
            PartyCheckpointMember[] activeSteps, byte[] ownedRetainedDigest,
            KeyValuePair<ulong, ulong>[] ownedCanonicalRemovals)
        {
            Claim = claim;
            LocalActor = localActor;
            steps = activeSteps;
            installed = new bool[activeSteps.Length];
            carried = new bool[activeSteps.Length];
            retainedDigest = ownedRetainedDigest;
            canonicalRemovals = ownedCanonicalRemovals;
        }

        /// <summary>The accepted claim this load checks.</summary>
        public PartyCheckpointClaim Claim { get; }

        /// <summary>The loading player's Steam ID. Always an active member.</summary>
        public ulong LocalActor { get; }

        /// <summary>How many active records the plan installs.</summary>
        public int RequiredCount => steps.Length;

        /// <summary>How many active records have been installed.</summary>
        public int InstalledCount => installedCount;

        /// <summary>
        /// How many active records were verified as carried by the checkpoint but
        /// deliberately not installed on this machine. A remote owner's record is
        /// carried here; only that owner installs it into its own character state.
        /// </summary>
        public int CarriedCount => carriedCount;

        /// <summary>Whether every active record is installed on this machine.</summary>
        public bool IsComplete => !aborted && installedCount == steps.Length;

        /// <summary>
        /// Whether every active record has been accounted for: installed here, or
        /// verified as carried for another owner. This is the state a canonical
        /// receipt may describe; it is not proof that a remote owner installed its
        /// own record.
        /// </summary>
        public bool IsVerified => !aborted && nextStep == steps.Length;

        /// <summary>Whether the load was aborted.</summary>
        public bool IsAborted => aborted;

        /// <summary>
        /// Try to begin the load for one accepted claim. The retained table is
        /// copied, sorted and checked. An installed head is compared exactly: a
        /// newer revision is stale, the same revision with other bytes is a
        /// mismatch, equal bytes are already installed, and only an older
        /// revision in the same campaign proceeds.
        ///
        /// This overload records an empty canonical removal snapshot. Use it only
        /// when the caller knows the checkpoint has no removal history to carry.
        /// </summary>
        public static bool TryBegin(PartyCheckpointClaim claim,
            IList<PartyCheckpointMember> retainedMembers, ulong localActor,
            PartyCheckpointInstalledHead installedHead,
            out PartyCheckpointLoad load, out PartyCheckpointLoadRefusal refusal)
        {
            return TryBegin(claim, retainedMembers,
                new KeyValuePair<ulong, ulong>[0], localActor, installedHead,
                out load, out refusal);
        }

        /// <summary>
        /// Begin a load with the complete canonical removal snapshot captured at
        /// the checkpoint head. The snapshot is ascending by Steam ID, bounded by
        /// <see cref="PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords"/>,
        /// and is carried by the receipt so every replacement baseline imports
        /// the same tombstone history before it reports convergence.
        /// </summary>
        public static bool TryBegin(PartyCheckpointClaim claim,
            IList<PartyCheckpointMember> retainedMembers,
            IList<KeyValuePair<ulong, ulong>> canonicalRemovalSnapshot,
            ulong localActor, PartyCheckpointInstalledHead installedHead,
            out PartyCheckpointLoad load, out PartyCheckpointLoadRefusal refusal)
        {
            load = null;
            refusal = PartyCheckpointLoadRefusal.InvalidClaim;
            if (claim == null || localActor == 0UL)
                return false;
            if (!claim.IsActive(localActor))
            {
                refusal = PartyCheckpointLoadRefusal.LocalActorNotActive;
                return false;
            }
            if (!claim.IsActive(claim.HostSteamId))
            {
                refusal = PartyCheckpointLoadRefusal.HostNotActive;
                return false;
            }

            refusal = PartyCheckpointLoadRefusal.InvalidMember;
            if (!TryCopyRetained(retainedMembers, out PartyCheckpointMember[] retained))
                return false;
            if (!PartyCheckpointRosterDigest.TryCompute(retained,
                    out byte[] retainedDigest))
                return false;
            if (!TryCopyCanonicalRemovals(canonicalRemovalSnapshot,
                    claim.HeadRevision,
                    out KeyValuePair<ulong, ulong>[] ownedCanonicalRemovals))
                return false;

            // Every active member has to be one of the retained records, at exactly
            // the revision and digest that record names.
            var active = new PartyCheckpointMember[claim.ActiveCount];
            for (int index = 0; index < claim.ActiveCount; index++)
            {
                ulong steamId = claim.GetActive(index);
                int found = IndexOf(retained, steamId);
                if (found < 0)
                {
                    refusal = PartyCheckpointLoadRefusal.MissingActiveMember;
                    return false;
                }
                active[index] = retained[found];
            }

            refusal = PartyCheckpointLoadRefusal.None;
            if (installedHead != null)
            {
                if (installedHead.CampaignId != claim.CampaignId)
                {
                    refusal = PartyCheckpointLoadRefusal.ForeignCampaign;
                    return false;
                }
                if (installedHead.Revision > claim.HeadRevision)
                {
                    refusal = PartyCheckpointLoadRefusal.StaleHead;
                    return false;
                }
                if (installedHead.Revision == claim.HeadRevision)
                {
                    refusal = SameBytes(installedHead.CopyDigest(), claim.CopyHeadDigest())
                        ? PartyCheckpointLoadRefusal.AlreadyInstalled
                        : PartyCheckpointLoadRefusal.HeadMismatch;
                    return false;
                }
            }

            // Local record first, then the remaining active members ascending. A
            // stable order means two ends that receive the same party install it in
            // the same sequence and can compare progress.
            var ordered = new PartyCheckpointMember[active.Length];
            int next = 0;
            for (int index = 0; index < active.Length; index++)
                if (active[index].SteamId == localActor)
                    ordered[next++] = active[index];
            for (int index = 0; index < active.Length; index++)
                if (active[index].SteamId != localActor)
                    ordered[next++] = active[index];

            load = new PartyCheckpointLoad(claim, localActor, ordered, retainedDigest,
                ownedCanonicalRemovals);
            return true;
        }

        /// <summary>
        /// The exact step waiting to be installed. Returns false once every step is
        /// installed or the load was aborted. Repeated calls without
        /// <see cref="MarkInstalled"/> return the same step.
        /// </summary>
        public bool TryGetCurrentStep(out PartyCheckpointLoadStep step)
        {
            step = null;
            if (aborted || nextStep >= steps.Length) return false;
            PartyCheckpointMember member = steps[nextStep];
            step = new PartyCheckpointLoadStep(member, member.SteamId == LocalActor,
                member.SteamId == Claim.HostSteamId, nextStep + 1, steps.Length);
            return true;
        }

        /// <summary>
        /// Record that the current step's exact record was installed. Only the
        /// current step is accepted; an out-of-order, repeated or unknown Steam ID
        /// changes nothing.
        /// </summary>
        public bool MarkInstalled(ulong steamId)
        {
            if (aborted || nextStep >= steps.Length || steamId == 0UL) return false;
            if (steps[nextStep].SteamId != steamId) return false;
            installed[nextStep] = true;
            installedCount++;
            nextStep++;
            return true;
        }

        /// <summary>
        /// Record that the current active owner's exact record was verified as
        /// carried by the checkpoint and was deliberately not installed here. This
        /// is how a receiver accounts for the other active members without writing
        /// a remote record into the local player's state. Only the current step is
        /// accepted, and a step can be installed or carried once.
        /// </summary>
        public bool MarkCarried(ulong steamId)
        {
            if (aborted || nextStep >= steps.Length || steamId == 0UL) return false;
            if (steps[nextStep].SteamId != steamId) return false;
            carried[nextStep] = true;
            carriedCount++;
            nextStep++;
            return true;
        }

        /// <summary>
        /// Complete the load and produce its canonical receipt. Refused until every
        /// active record is installed; the receipt is derived from the exact claim,
        /// active records, retained digest and canonical removal snapshot this load
        /// checked, so a caller cannot substitute a different party or history.
        /// </summary>
        public bool TryComplete(out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;
            if (!IsComplete) return false;
            return TryCreateReceipt(out receipt);
        }

        /// <summary>
        /// Complete a load whose active records are accounted for: the local
        /// owner's record installed here or, for a host-side expectation, every
        /// record carried. The receipt still names the exact party; a carried
        /// record is not evidence that its owner installed it.
        /// </summary>
        public bool TryCompleteVerified(out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;
            if (!IsVerified) return false;
            return TryCreateReceipt(out receipt);
        }

        private bool TryCreateReceipt(out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;

            var active = new PartyCheckpointMember[steps.Length];
            Array.Copy(steps, active, steps.Length);
            if (!PartyCheckpointLoadReceipt.TryCreate(Claim, active, retainedDigest,
                    canonicalRemovals, LocalActor, out receipt))
                return false;
            return true;
        }

        /// <summary>
        /// Abandon the load. Installed steps stay installed as a record of what the
        /// caller did; no receipt can be produced afterwards.
        /// </summary>
        public void Abort()
        {
            aborted = true;
        }

        private static bool TryCopyRetained(IList<PartyCheckpointMember> source,
            out PartyCheckpointMember[] retained)
        {
            retained = null;
            int count;
            try { count = source == null ? 0 : source.Count; }
            catch (Exception) { return false; }
            if (!PartyCheckpointLoadPolicy.IsValidRetainedCount(count)) return false;

            var copy = new PartyCheckpointMember[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = source[index];
                    if (copy[index] == null) return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            Array.Sort(copy, PartyCheckpointMember.Compare);
            for (int index = 1; index < copy.Length; index++)
                if (copy[index].SteamId == copy[index - 1].SteamId)
                    return false;
            retained = copy;
            return true;
        }

        private static bool TryCopyCanonicalRemovals(
            IList<KeyValuePair<ulong, ulong>> source, ulong headRevision,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            int count;
            try { count = source == null ? -1 : source.Count; }
            catch (Exception) { return false; }
            if (count < 0 || count > PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords)
                return false;

            var copy = new KeyValuePair<ulong, ulong>[count];
            ulong previousSteamId = 0UL;
            try
            {
                for (int index = 0; index < count; index++)
                {
                    KeyValuePair<ulong, ulong> entry = source[index];
                    if (entry.Key == 0UL || entry.Key <= previousSteamId ||
                        entry.Value == 0UL || entry.Value > headRevision)
                        return false;
                    previousSteamId = entry.Key;
                    copy[index] = entry;
                }
            }
            catch (Exception)
            {
                return false;
            }

            removals = copy;
            return true;
        }

        private static int IndexOf(PartyCheckpointMember[] members, ulong steamId)
        {
            for (int index = 0; index < members.Length; index++)
                if (members[index].SteamId == steamId) return index;
            return -1;
        }

        internal static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }
    }

    /// <summary>
    /// A canonical digest of the complete retained character table: magic, version,
    /// count and each member's Steam ID, revision and record digest in ascending
    /// Steam-ID order. The version byte is a hash-domain tag, not a parsed format
    /// version. It binds a receipt to the checkpoint's full roster, not only its
    /// active part.
    /// </summary>
    public static class PartyCheckpointRosterDigest
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'P', (byte)'R' };
        private const byte Version = 1;

        /// <summary>Whether the input is a complete, bounded, duplicate-free table.</summary>
        public static bool TryCompute(IList<PartyCheckpointMember> members, out byte[] digest)
        {
            digest = null;
            int count;
            try { count = members == null ? 0 : members.Count; }
            catch (Exception) { return false; }
            if (!PartyCheckpointLoadPolicy.IsValidRetainedCount(count)) return false;

            var copy = new PartyCheckpointMember[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = members[index];
                    if (copy[index] == null) return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            Array.Sort(copy, PartyCheckpointMember.Compare);
            for (int index = 1; index < copy.Length; index++)
                if (copy[index].SteamId == copy[index - 1].SteamId) return false;

            var bytes = new List<byte>(4 + 1 + 1 + count * PartyCheckpointLoadPolicy.ReceiptMemberBytes);
            bytes.AddRange(Magic);
            bytes.Add(Version);
            bytes.Add((byte)count);
            for (int index = 0; index < copy.Length; index++)
            {
                WriteUInt64(bytes, copy[index].SteamId);
                WriteUInt64(bytes, copy[index].CharacterRevision);
                bytes.AddRange(copy[index].CopyDigest());
            }

            digest = PartyCheckpointLoadReceipt.Hash(bytes);
            return digest != null;
        }

        internal static void WriteUInt64(List<byte> bytes, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                bytes.Add((byte)(value >> shift));
        }

        internal static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset++] << shift;
            return value;
        }

        internal static bool SameBytes(byte[] left, byte[] right)
        {
            return PartyCheckpointLoad.SameBytes(left, right);
        }
    }

    /// <summary>
    /// The portable statement that one full-party load installed exactly one party
    /// at one campaign head, with the complete canonical removal snapshot captured
    /// at that head. Its bytes are canonical and self-checking; parsing is strict
    /// (exact length, order, counts and checksum), so a receipt cannot be edited to
    /// describe a different party or removal history. It is not a wire frame and
    /// carries no authority: the transfer admission that produced the claim remains
    /// the proof that the bytes belonged to this campaign.
    /// </summary>
    public sealed class PartyCheckpointLoadReceipt
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'P', (byte)'L' };
        private const byte Version = 2;

        private readonly byte[] bytes;
        private readonly byte[] headDigest;
        private readonly byte[] retainedDigest;
        private readonly PartyCheckpointMember[] active;
        private readonly ulong[] removedSteamIds;
        private readonly ulong[] removedRevisions;

        private PartyCheckpointLoadReceipt(byte[] ownedBytes, Guid campaignId,
            ulong headRevision, byte[] ownedHeadDigest, ulong hostSteamId,
            ulong localActor, PartyCheckpointMember[] ownedActive,
            byte[] ownedRetainedDigest, ulong[] ownedRemovedSteamIds,
            ulong[] ownedRemovedRevisions)
        {
            bytes = ownedBytes;
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headDigest = ownedHeadDigest;
            HostSteamId = hostSteamId;
            LocalActor = localActor;
            active = ownedActive;
            retainedDigest = ownedRetainedDigest;
            removedSteamIds = ownedRemovedSteamIds;
            removedRevisions = ownedRemovedRevisions;
        }

        /// <summary>The campaign the loaded party belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The head revision that was loaded.</summary>
        public ulong HeadRevision { get; }

        /// <summary>The saved host of that checkpoint.</summary>
        public ulong HostSteamId { get; }

        /// <summary>The player that performed the load.</summary>
        public ulong LocalActor { get; }

        /// <summary>How many active records were installed.</summary>
        public int ActiveCount => active.Length;

        /// <summary>How many canonical removal records this baseline imports.</summary>
        public int RemovalCount => removedSteamIds.Length;

        /// <summary>The active member at one ascending index.</summary>
        public PartyCheckpointMember GetActive(int index)
        {
            if (index < 0 || index >= active.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return active[index];
        }

        /// <summary>The removed Steam ID at one ascending index.</summary>
        public ulong GetRemovedSteamId(int index)
        {
            if (index < 0 || index >= removedSteamIds.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return removedSteamIds[index];
        }

        /// <summary>The canonical removal revision at one ascending index.</summary>
        public ulong GetRemovedRevision(int index)
        {
            if (index < 0 || index >= removedRevisions.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return removedRevisions[index];
        }

        /// <summary>A copy of the complete canonical removal snapshot.</summary>
        public KeyValuePair<ulong, ulong>[] CopyRemovalSnapshot()
        {
            var copy = new KeyValuePair<ulong, ulong>[removedSteamIds.Length];
            for (int index = 0; index < copy.Length; index++)
                copy[index] = new KeyValuePair<ulong, ulong>(removedSteamIds[index],
                    removedRevisions[index]);
            return copy;
        }

        /// <summary>Whether one Steam ID is an installed active member.</summary>
        public bool TryGetActive(ulong steamId, out PartyCheckpointMember member)
        {
            for (int index = 0; index < active.Length; index++)
                if (active[index].SteamId == steamId)
                {
                    member = active[index];
                    return true;
                }
            member = null;
            return false;
        }

        /// <summary>A copy of the exact head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>A copy of the canonical retained-table digest.</summary>
        public byte[] CopyRetainedDigest()
        {
            return (byte[])retainedDigest.Clone();
        }

        /// <summary>A copy of the complete canonical receipt bytes.</summary>
        public byte[] CopyBytes()
        {
            return (byte[])bytes.Clone();
        }

        /// <summary>A copy of the receipt checksum.</summary>
        public byte[] CopyDigest()
        {
            var digest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
            Buffer.BlockCopy(bytes, bytes.Length - PartyCheckpointLoadPolicy.DigestBytes,
                digest, 0, digest.Length);
            return digest;
        }

        /// <summary>
        /// Compare this receipt with an accepted claim and the retained table it
        /// was produced from. A receipt that names another campaign, head, host or
        /// active roster, or whose active record differs from the retained record,
        /// is refused with the exact reason.
        /// </summary>
        public bool VerifyAgainst(PartyCheckpointClaim claim,
            IList<PartyCheckpointMember> retainedMembers,
            out PartyCheckpointLoadRefusal refusal)
        {
            refusal = PartyCheckpointLoadRefusal.InvalidClaim;
            if (claim == null) return false;
            if (claim.CampaignId != CampaignId)
            {
                refusal = PartyCheckpointLoadRefusal.ForeignCampaign;
                return false;
            }
            if (claim.HostSteamId != HostSteamId)
            {
                refusal = PartyCheckpointLoadRefusal.RosterMismatch;
                return false;
            }
            if (claim.HeadRevision != HeadRevision ||
                !PartyCheckpointLoad.SameBytes(claim.CopyHeadDigest(), headDigest))
            {
                refusal = PartyCheckpointLoadRefusal.HeadMismatch;
                return false;
            }
            if (claim.ActiveCount != active.Length)
            {
                refusal = PartyCheckpointLoadRefusal.RosterMismatch;
                return false;
            }
            for (int index = 0; index < active.Length; index++)
            {
                ulong steamId = claim.GetActive(index);
                if (active[index].SteamId != steamId)
                {
                    refusal = PartyCheckpointLoadRefusal.RosterMismatch;
                    return false;
                }
            }

            refusal = PartyCheckpointLoadRefusal.InvalidMember;
            if (!PartyCheckpointRosterDigest.TryCompute(retainedMembers,
                    out byte[] computed))
                return false;
            if (!PartyCheckpointLoad.SameBytes(computed, retainedDigest))
            {
                refusal = PartyCheckpointLoadRefusal.RosterMismatch;
                return false;
            }
            for (int index = 0; index < active.Length; index++)
            {
                PartyCheckpointMember found = null;
                try
                {
                    for (int memberIndex = 0; memberIndex < retainedMembers.Count; memberIndex++)
                    {
                        PartyCheckpointMember candidate = retainedMembers[memberIndex];
                        if (candidate != null && candidate.SteamId == active[index].SteamId)
                        {
                            found = candidate;
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    return false;
                }
                if (found == null || found.CharacterRevision != active[index].CharacterRevision ||
                    !PartyCheckpointLoad.SameBytes(found.CopyDigest(),
                        active[index].CopyDigest()))
                {
                    refusal = PartyCheckpointLoadRefusal.MemberMismatch;
                    return false;
                }
            }

            refusal = PartyCheckpointLoadRefusal.None;
            return true;
        }

        internal static bool TryCreate(PartyCheckpointClaim claim,
            PartyCheckpointMember[] active, byte[] retainedDigest,
            KeyValuePair<ulong, ulong>[] canonicalRemovals, ulong localActor,
            out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;
            if (claim == null || active == null || retainedDigest == null ||
                canonicalRemovals == null ||
                active.Length != claim.ActiveCount ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(active.Length) ||
                canonicalRemovals.Length >
                    PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords ||
                !PartyCheckpointLoadPolicy.IsValidDigest(retainedDigest) ||
                !claim.IsActive(localActor))
                return false;

            var sorted = new PartyCheckpointMember[active.Length];
            Array.Copy(active, sorted, active.Length);
            Array.Sort(sorted, PartyCheckpointMember.Compare);
            for (int index = 0; index < sorted.Length; index++)
            {
                if (sorted[index] == null || sorted[index].SteamId != claim.GetActive(index))
                    return false;
            }

            ulong previousSteamId = 0UL;
            for (int index = 0; index < canonicalRemovals.Length; index++)
            {
                KeyValuePair<ulong, ulong> entry = canonicalRemovals[index];
                if (entry.Key == 0UL || entry.Key <= previousSteamId ||
                    entry.Value == 0UL || entry.Value > claim.HeadRevision)
                    return false;
                previousSteamId = entry.Key;
            }

            var bytes = new List<byte>(PartyCheckpointLoadPolicy.ReceiptMaxBytes);
            bytes.AddRange(Magic);
            bytes.Add(Version);
            bytes.AddRange(claim.CampaignId.ToByteArray());
            PartyCheckpointRosterDigest.WriteUInt64(bytes, claim.HeadRevision);
            bytes.AddRange(claim.CopyHeadDigest());
            PartyCheckpointRosterDigest.WriteUInt64(bytes, claim.HostSteamId);
            PartyCheckpointRosterDigest.WriteUInt64(bytes, localActor);
            bytes.Add((byte)sorted.Length);
            for (int index = 0; index < sorted.Length; index++)
            {
                PartyCheckpointRosterDigest.WriteUInt64(bytes, sorted[index].SteamId);
                PartyCheckpointRosterDigest.WriteUInt64(bytes, sorted[index].CharacterRevision);
                bytes.AddRange(sorted[index].CopyDigest());
            }
            bytes.AddRange(retainedDigest);
            bytes.Add((byte)canonicalRemovals.Length);
            for (int index = 0; index < canonicalRemovals.Length; index++)
            {
                PartyCheckpointRosterDigest.WriteUInt64(bytes,
                    canonicalRemovals[index].Key);
                PartyCheckpointRosterDigest.WriteUInt64(bytes,
                    canonicalRemovals[index].Value);
            }
            byte[] checksum = Hash(bytes);
            if (checksum == null) return false;
            bytes.AddRange(checksum);

            var ownedActive = new PartyCheckpointMember[sorted.Length];
            Array.Copy(sorted, ownedActive, sorted.Length);
            var ownedRemovedSteamIds = new ulong[canonicalRemovals.Length];
            var ownedRemovedRevisions = new ulong[canonicalRemovals.Length];
            for (int index = 0; index < canonicalRemovals.Length; index++)
            {
                ownedRemovedSteamIds[index] = canonicalRemovals[index].Key;
                ownedRemovedRevisions[index] = canonicalRemovals[index].Value;
            }
            receipt = new PartyCheckpointLoadReceipt(bytes.ToArray(), claim.CampaignId,
                claim.HeadRevision, claim.CopyHeadDigest(), claim.HostSteamId,
                localActor, ownedActive, (byte[])retainedDigest.Clone(),
                ownedRemovedSteamIds, ownedRemovedRevisions);
            return true;
        }

        /// <summary>
        /// Parse one exact canonical receipt. Input is bounded before it is copied.
        /// The length is derived from the active and removal counts, so truncation
        /// and trailing bytes are refused before any field is trusted; order,
        /// nonzero identities, removal revisions and the checksum are checked too.
        /// </summary>
        public static bool TryParse(byte[] encoded,
            out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;
            if (encoded == null ||
                encoded.Length < PartyCheckpointLoadPolicy.ReceiptHeaderBytes +
                    PartyCheckpointLoadPolicy.ReceiptMemberBytes +
                    2 * PartyCheckpointLoadPolicy.DigestBytes + 1 ||
                encoded.Length > PartyCheckpointLoadPolicy.ReceiptMaxBytes)
                return false;
            try
            {
                var owned = (byte[])encoded.Clone();
                for (int index = 0; index < Magic.Length; index++)
                    if (owned[index] != Magic[index]) return false;
                if (owned[4] != Version) return false;
                int offset = 5;
                var campaignBytes = new byte[16];
                Buffer.BlockCopy(owned, offset, campaignBytes, 0, 16);
                offset += 16;
                var campaignId = new Guid(campaignBytes);
                if (campaignId == Guid.Empty) return false;
                ulong headRevision = ReadUInt64(owned, ref offset);
                var headDigest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
                Buffer.BlockCopy(owned, offset, headDigest, 0, headDigest.Length);
                offset += headDigest.Length;
                ulong hostSteamId = ReadUInt64(owned, ref offset);
                ulong localActor = ReadUInt64(owned, ref offset);
                int count = owned[offset++];
                if (headRevision == 0UL || hostSteamId == 0UL || localActor == 0UL ||
                    !PartyCheckpointLoadPolicy.IsValidDigest(headDigest) ||
                    !PartyCheckpointLoadPolicy.IsValidActiveCount(count))
                    return false;

                int minimumLength = PartyCheckpointLoadPolicy.ReceiptHeaderBytes +
                    count * PartyCheckpointLoadPolicy.ReceiptMemberBytes +
                    2 * PartyCheckpointLoadPolicy.DigestBytes + 1;
                if (owned.Length < minimumLength) return false;

                var active = new PartyCheckpointMember[count];
                ulong previous = 0UL;
                for (int index = 0; index < count; index++)
                {
                    ulong steamId = ReadUInt64(owned, ref offset);
                    ulong characterRevision = ReadUInt64(owned, ref offset);
                    var digest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
                    Buffer.BlockCopy(owned, offset, digest, 0, digest.Length);
                    offset += digest.Length;
                    if (steamId == 0UL || steamId <= previous || characterRevision == 0UL ||
                        !PartyCheckpointLoadPolicy.IsValidDigest(digest))
                        return false;
                    previous = steamId;
                    if (!PartyCheckpointMember.TryCreate(steamId, characterRevision,
                            digest, out PartyCheckpointMember member))
                        return false;
                    active[index] = member;
                }

                var retainedDigest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
                Buffer.BlockCopy(owned, offset, retainedDigest, 0, retainedDigest.Length);
                offset += retainedDigest.Length;
                if (!PartyCheckpointLoadPolicy.IsValidDigest(retainedDigest)) return false;

                int removalCount = owned[offset++];
                if (removalCount > PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords)
                    return false;
                int expectedLength = minimumLength +
                    removalCount * PartyCheckpointLoadPolicy.ReceiptRemovalBytes;
                if (owned.Length != expectedLength) return false;

                var removedSteamIds = new ulong[removalCount];
                var removedRevisions = new ulong[removalCount];
                ulong previousRemovedSteamId = 0UL;
                for (int index = 0; index < removalCount; index++)
                {
                    ulong steamId = ReadUInt64(owned, ref offset);
                    ulong removalRevision = ReadUInt64(owned, ref offset);
                    if (steamId == 0UL || steamId <= previousRemovedSteamId ||
                        removalRevision == 0UL || removalRevision > headRevision)
                        return false;
                    previousRemovedSteamId = steamId;
                    removedSteamIds[index] = steamId;
                    removedRevisions[index] = removalRevision;
                }

                int checksumOffset = owned.Length - PartyCheckpointLoadPolicy.DigestBytes;
                if (offset != checksumOffset) return false;
                byte[] checksum = Hash(owned, 0, checksumOffset);
                if (checksum == null || !SameAt(owned, checksumOffset, checksum))
                    return false;

                bool localActive = false;
                bool hostActive = false;
                for (int index = 0; index < active.Length; index++)
                {
                    if (active[index].SteamId == localActor) localActive = true;
                    if (active[index].SteamId == hostSteamId) hostActive = true;
                }
                if (!localActive || !hostActive) return false;

                receipt = new PartyCheckpointLoadReceipt(owned, campaignId,
                    headRevision, headDigest, hostSteamId, localActor, active,
                    retainedDigest, removedSteamIds, removedRevisions);
                return true;
            }
            catch (Exception)
            {
                receipt = null;
                return false;
            }
        }

        internal static byte[] Hash(List<byte> bytes)
        {
            if (bytes == null) return null;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    return algorithm.ComputeHash(bytes.ToArray());
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] Hash(byte[] bytes, int offset, int count)
        {
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    return algorithm.ComputeHash(bytes, offset, count);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool SameAt(byte[] buffer, int offset, byte[] expected)
        {
            if (buffer == null || expected == null ||
                offset < 0 || offset + expected.Length > buffer.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < expected.Length; index++)
                difference |= buffer[offset + index] ^ expected[index];
            return difference == 0;
        }

        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset++] << shift;
            return value;
        }
    }
}
