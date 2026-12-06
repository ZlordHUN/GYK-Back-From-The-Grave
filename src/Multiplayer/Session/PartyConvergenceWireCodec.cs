using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Strict canonical body for one proactive party head notice. The envelope
    /// already names the lobby, host, session epoch, actor and request; this body
    /// adds the head revision, the previous-revision link (the revision the host
    /// last sent to this recipient, zero for its first notice), its manifest digest
    /// and a per-request notice sequence. It carries no state and grants no authority.
    /// </summary>
    internal static class PartyConvergenceWireCodec
    {
        internal const byte NoticeVersion = 2;
        internal const int NoticeBytes = 1 + 3 * sizeof(ulong) + 32;

        internal static bool TryEncodeNotice(ulong headRevision, ulong previousRevision,
            ulong noticeSequence, byte[] headDigest, out byte[] bytes)
        {
            bytes = null;
            if (!IsValidNoticeFields(headRevision, previousRevision, noticeSequence) ||
                !PartyCheckpointLoadPolicy.IsValidDigest(headDigest))
                return false;
            var copy = new byte[NoticeBytes];
            copy[0] = NoticeVersion;
            WriteUInt64(copy, 1, headRevision);
            WriteUInt64(copy, 9, previousRevision);
            WriteUInt64(copy, 17, noticeSequence);
            Buffer.BlockCopy(headDigest, 0, copy, 25, 32);
            bytes = copy;
            return true;
        }

        internal static bool TryDecodeNotice(byte[] bytes, out ulong headRevision,
            out ulong previousRevision, out ulong noticeSequence, out byte[] headDigest)
        {
            headRevision = 0UL;
            previousRevision = 0UL;
            noticeSequence = 0UL;
            headDigest = null;
            // Exact length first: a truncated body, trailing bytes or an older
            // version-1 body is refused before any field is read.
            if (bytes == null || bytes.Length != NoticeBytes ||
                bytes[0] != NoticeVersion)
                return false;
            ulong revision = ReadUInt64(bytes, 1);
            ulong previous = ReadUInt64(bytes, 9);
            ulong sequence = ReadUInt64(bytes, 17);
            var digest = new byte[32];
            Buffer.BlockCopy(bytes, 25, digest, 0, 32);
            if (!IsValidNoticeFields(revision, previous, sequence) ||
                !PartyCheckpointLoadPolicy.IsValidDigest(digest))
                return false;
            headRevision = revision;
            previousRevision = previous;
            noticeSequence = sequence;
            headDigest = digest;
            return true;
        }

        /// <summary>
        /// A link names an earlier revision only: it is zero for a recipient's
        /// first notice and below the head otherwise. A link at or above the head
        /// is refused, so a future revision can never be named.
        /// </summary>
        private static bool IsValidNoticeFields(ulong headRevision, ulong previousRevision,
            ulong noticeSequence) =>
            headRevision != 0UL && noticeSequence != 0UL && previousRevision < headRevision;

        /// <summary>The SHA-256 of a complete canonical receipt, the value a host
        /// compares in a receipt confirmation. The receipt is not transmitted.</summary>
        internal static byte[] ReceiptDigest(PartyCheckpointLoadReceipt receipt)
        {
            if (receipt == null) return null;
            byte[] bytes = receipt.CopyBytes();
            try
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return sha.ComputeHash(bytes);
            }
            catch (Exception) { return null; }
        }

        private static void WriteUInt64(byte[] bytes, int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                bytes[offset + (shift / 8)] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] bytes, int offset)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset + (shift / 8)] << shift;
            return value;
        }
    }
}
