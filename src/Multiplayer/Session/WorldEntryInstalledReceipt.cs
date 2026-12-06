using System;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What one member of a frozen world-entry roster reports with its Prepared
    /// barrier frame: the campaign checkpoint revision it installed and the digest
    /// of its own character record inside that checkpoint. A peer with no typed
    /// campaign (a legacy save, or no checkpoint) reports <see cref="NoCampaign"/>.
    /// <para>
    /// The value is self-contained on purpose: it names the revision by campaign
    /// id, revision number and manifest hash (the head digest) and the record by
    /// the manifest's content address, so the barrier codec and the transport need
    /// no persistence types. Decoding it proves neither the bytes behind the
    /// digests nor who sent it; the transport authenticates the sender and the host
    /// compares it with what it expects for exactly that member.
    /// </para>
    /// </summary>
    public sealed class WorldEntryInstalledReceipt : IEquatable<WorldEntryInstalledReceipt>
    {
        public const int GuidBytes = 16;
        public const int HashBytes = 32;

        private readonly byte[] manifestHash;
        private readonly byte[] ownRecordDigest;

        private WorldEntryInstalledReceipt(bool hasCampaign, Guid campaignId, ulong revision,
            byte[] ownedManifestHash, byte[] ownedOwnRecordDigest)
        {
            HasCampaign = hasCampaign;
            CampaignId = campaignId;
            Revision = revision;
            manifestHash = ownedManifestHash;
            ownRecordDigest = ownedOwnRecordDigest;
        }

        /// <summary>No typed campaign checkpoint is installed. Every other field is zero.</summary>
        public static WorldEntryInstalledReceipt NoCampaign { get; } =
            new WorldEntryInstalledReceipt(false, Guid.Empty, 0UL,
                new byte[HashBytes], new byte[HashBytes]);

        public bool HasCampaign { get; }
        public Guid CampaignId { get; }
        public ulong Revision { get; }

        /// <summary>The 32-byte manifest hash that names the exact installed revision.</summary>
        public byte[] GetManifestHash() => (byte[])manifestHash.Clone();

        /// <summary>The 32-byte content address of the member's own record in that revision.</summary>
        public byte[] GetOwnRecordDigest() => (byte[])ownRecordDigest.Clone();

        /// <summary>
        /// A typed receipt. Campaign id, revision, both digests are required and
        /// never zero: an all-zero digest is the absent value, not a hash.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong revision, byte[] manifestHash,
            byte[] ownRecordDigest, out WorldEntryInstalledReceipt receipt)
        {
            receipt = null;
            if (campaignId == Guid.Empty || revision == 0UL ||
                !IsNonzeroHash(manifestHash) || !IsNonzeroHash(ownRecordDigest))
                return false;
            receipt = new WorldEntryInstalledReceipt(true, campaignId, revision,
                (byte[])manifestHash.Clone(), (byte[])ownRecordDigest.Clone());
            return true;
        }

        public bool Equals(WorldEntryInstalledReceipt other)
        {
            if (ReferenceEquals(other, null) || HasCampaign != other.HasCampaign ||
                CampaignId != other.CampaignId || Revision != other.Revision)
                return false;
            return SameManifest(other) && SameOwnRecord(other);
        }

        internal bool SameManifest(WorldEntryInstalledReceipt other) =>
            !ReferenceEquals(other, null) && SameBytes(manifestHash, other.manifestHash);

        internal bool SameOwnRecord(WorldEntryInstalledReceipt other) =>
            !ReferenceEquals(other, null) && SameBytes(ownRecordDigest, other.ownRecordDigest);

        public override bool Equals(object other) => Equals(other as WorldEntryInstalledReceipt);

        public override int GetHashCode()
        {
            unchecked
            {
                int code = (HasCampaign ? 1 : 0) * 31 + CampaignId.GetHashCode();
                code = code * 31 + Revision.GetHashCode();
                for (int i = 0; i < manifestHash.Length; i++) code = code * 31 + manifestHash[i];
                for (int i = 0; i < ownRecordDigest.Length; i++) code = code * 31 + ownRecordDigest[i];
                return code;
            }
        }

        /// <summary>Short text for logs and diagnostics; never player-facing.</summary>
        public string Describe()
        {
            if (!HasCampaign) return "no campaign";
            return "campaign " + CampaignId.ToString("N").Substring(0, 8) + " revision " +
                Revision + " manifest " + ShortHex(manifestHash) + " record " + ShortHex(ownRecordDigest);
        }

        internal static bool IsNonzeroHash(byte[] hash)
        {
            if (hash == null || hash.Length != HashBytes) return false;
            for (int i = 0; i < hash.Length; i++)
                if (hash[i] != 0) return true;
            return false;
        }

        internal static bool IsAllZero(byte[] bytes)
        {
            if (bytes == null) return false;
            for (int i = 0; i < bytes.Length; i++)
                if (bytes[i] != 0) return false;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static string ShortHex(byte[] bytes)
        {
            const string hex = "0123456789abcdef";
            var text = new StringBuilder(8);
            for (int i = 0; i < 4 && i < bytes.Length; i++)
                text.Append(hex[bytes[i] >> 4]).Append(hex[bytes[i] & 15]);
            return text.ToString();
        }
    }

    /// <summary>The first difference between what the host expects of a member and what it reported.</summary>
    public enum WorldEntryReceiptMismatch : byte
    {
        None = 0,

        /// <summary>The host installed a typed campaign; the member reports none.</summary>
        MissingCampaign = 1,

        /// <summary>The member reports a typed campaign; the host expects none.</summary>
        UnexpectedCampaign = 2,

        /// <summary>A different campaign id.</summary>
        DifferentCampaign = 3,

        /// <summary>The same campaign at a different revision number.</summary>
        DifferentRevision = 4,

        /// <summary>The same revision number with a different manifest hash.</summary>
        DifferentManifest = 5,

        /// <summary>The same revision, but not the host's digest of this member's record.</summary>
        DifferentOwnRecord = 6,

        /// <summary>One side of the comparison is absent; an absent receipt never matches.</summary>
        Unreported = 7
    }

    /// <summary>
    /// The host's release comparison. A member is released only when the receipt it
    /// reported equals, field for field, the receipt the host expects of exactly
    /// that member: the host's own installed revision and the digest of that
    /// member's record in it.
    /// </summary>
    public static class WorldEntryReceiptCheck
    {
        public static WorldEntryReceiptMismatch Compare(WorldEntryInstalledReceipt expected,
            WorldEntryInstalledReceipt reported)
        {
            // An absent side is never a match, whatever the other side holds.
            if (expected == null || reported == null)
                return WorldEntryReceiptMismatch.Unreported;
            if (expected.HasCampaign != reported.HasCampaign)
                return expected.HasCampaign
                    ? WorldEntryReceiptMismatch.MissingCampaign
                    : WorldEntryReceiptMismatch.UnexpectedCampaign;
            if (!expected.HasCampaign) return WorldEntryReceiptMismatch.None;
            if (expected.CampaignId != reported.CampaignId)
                return WorldEntryReceiptMismatch.DifferentCampaign;
            if (expected.Revision != reported.Revision)
                return WorldEntryReceiptMismatch.DifferentRevision;
            if (!expected.SameManifest(reported))
                return WorldEntryReceiptMismatch.DifferentManifest;
            if (!expected.SameOwnRecord(reported))
                return WorldEntryReceiptMismatch.DifferentOwnRecord;
            return WorldEntryReceiptMismatch.None;
        }

        /// <summary>The clause that follows a player's name in the abort message.</summary>
        public static string Describe(WorldEntryReceiptMismatch mismatch)
        {
            switch (mismatch)
            {
                case WorldEntryReceiptMismatch.MissingCampaign:
                    return "did not install the host's campaign";
                case WorldEntryReceiptMismatch.UnexpectedCampaign:
                    return "installed a campaign the host did not";
                case WorldEntryReceiptMismatch.DifferentCampaign:
                    return "installed a different campaign than the host";
                case WorldEntryReceiptMismatch.DifferentRevision:
                    return "installed a different campaign revision than the host";
                case WorldEntryReceiptMismatch.DifferentManifest:
                    return "installed a different copy of the host's campaign revision";
                case WorldEntryReceiptMismatch.DifferentOwnRecord:
                    return "installed a character record that differs from the host's copy";
                case WorldEntryReceiptMismatch.Unreported:
                    return "did not report what it installed";
                default:
                    return "matches the host";
            }
        }
    }

    /// <summary>
    /// Receipts of one attempt are kept in frozen-roster order: a member's position
    /// in the immutable roster is its slot, so no per-peer table outlives the
    /// attempt and a departed or replaced player has no slot to inherit.
    /// </summary>
    internal static class WorldEntryReceiptSlots
    {
        /// <summary>The roster position of <paramref name="steamId"/>, or -1 when it is not required.</summary>
        internal static int IndexOf(WorldEntryLoadAttempt attempt, ulong steamId)
        {
            if (attempt == null || steamId == 0UL) return -1;
            for (int i = 0; i < attempt.Roster.Count; i++)
                if (attempt.Roster[i] == steamId) return i;
            return -1;
        }
    }
}
