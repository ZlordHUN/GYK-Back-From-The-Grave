using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Bounded content proof for advancing one exact installed history head to a
    /// later head in the same history segment. It is not source authentication,
    /// actor/session authority, or permission to choose the campaign head.
    /// </summary>
    internal sealed class CheckpointReplicaCatchUpEvidence
    {
        private readonly CheckpointHistoryMembershipProof membership;
        private readonly CheckpointHistoryConsistencyProof consistency;

        private CheckpointReplicaCatchUpEvidence(
            CheckpointHistoryMembershipProof ownedMembership,
            CheckpointHistoryConsistencyProof ownedConsistency)
        {
            membership = ownedMembership;
            consistency = ownedConsistency;
        }

        internal CampaignRevisionReference FromReference => membership.Reference;
        internal CheckpointHistoryMembershipProof Membership => membership;
        internal CheckpointHistoryConsistencyProof Consistency => consistency;

        internal static bool TryCreate(CheckpointHistoryMembershipProof membership,
            CheckpointHistoryConsistencyProof consistency,
            out CheckpointReplicaCatchUpEvidence evidence)
        {
            evidence = null;
            if (membership == null || membership.Reference == null || consistency == null ||
                consistency.FromRevision != membership.Reference.Revision ||
                consistency.ToRevision <= consistency.FromRevision ||
                !TryEncodeParts(membership, consistency, out _)) return false;
            evidence = new CheckpointReplicaCatchUpEvidence(membership, consistency);
            return true;
        }

        internal bool TryVerify(CheckpointManifest fromManifest,
            CheckpointManifest targetManifest,
            out CheckpointHistoryNodeRecord[] createdNodes)
        {
            createdNodes = null;
            if (fromManifest == null || targetManifest == null ||
                fromManifest.Lineage == null || targetManifest.Lineage == null ||
                targetManifest.Lineage.Kind != CampaignLineageKind.Continue ||
                FromReference == null || !FromReference.Equals(
                    ReferenceOf(fromManifest)) ||
                consistency.FromRevision != fromManifest.Lineage.Revision ||
                consistency.ToRevision != targetManifest.Lineage.Revision ||
                !CheckpointHistory.TryVerifyMembership(targetManifest, membership,
                    out VerifiedCheckpointAncestry ancestry, out _) || ancestry == null ||
                !ancestry.SelectedReference.Equals(FromReference) ||
                !ancestry.CurrentReference.Equals(ReferenceOf(targetManifest)) ||
                !CheckpointHistory.TryVerifyConsistency(fromManifest, targetManifest,
                    consistency, out createdNodes, out _))
            {
                createdNodes = null;
                return false;
            }
            return true;
        }

        internal static bool TryEncode(CheckpointReplicaCatchUpEvidence evidence,
            out byte[] bytes)
        {
            bytes = null;
            return evidence != null && TryEncodeParts(evidence.membership,
                evidence.consistency, out bytes);
        }

        internal static bool TryDecode(byte[] bytes,
            out CheckpointReplicaCatchUpEvidence evidence)
        {
            evidence = null;
            if (bytes == null || bytes.Length < MinimumEncodedBytes ||
                bytes.Length > MaximumEncodedBytes) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                for (int index = 0; index < Magic.Length; index++)
                    if (frozen[index] != Magic[index]) return false;
                if (frozen[4] != Version) return false;
                int checksumOffset = frozen.Length - DigestBytes;
                if (!EqualAt(frozen, checksumOffset,
                        Hash(frozen, 0, checksumOffset))) return false;
                int offset = 5;
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0,
                    referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference reference, out _)) return false;
                int siblingCount = frozen[offset++];
                if (siblingCount > CheckpointHistoryMembershipProof.MaximumSiblingCount ||
                    offset + siblingCount * DigestBytes + 8 + 8 + 2 > checksumOffset)
                    return false;
                var siblings = new List<byte[]>(siblingCount);
                for (int index = 0; index < siblingCount; index++)
                {
                    var hash = new byte[DigestBytes];
                    Buffer.BlockCopy(frozen, offset, hash, 0, hash.Length);
                    offset += hash.Length;
                    siblings.Add(hash);
                }
                ulong fromRevision = ReadUInt64(frozen, ref offset);
                ulong toRevision = ReadUInt64(frozen, ref offset);
                int suffixCount = ReadUInt16(frozen, ref offset);
                if (suffixCount > CheckpointHistoryConsistencyProof.MaximumSuffixNodeCount ||
                    offset + suffixCount * (1 + DigestBytes) != checksumOffset ||
                    fromRevision != reference.Revision || toRevision <= fromRevision)
                    return false;
                var suffix = new List<CheckpointHistoryNode>(suffixCount);
                for (int index = 0; index < suffixCount; index++)
                {
                    byte height = frozen[offset++];
                    var hash = new byte[DigestBytes];
                    Buffer.BlockCopy(frozen, offset, hash, 0, hash.Length);
                    offset += hash.Length;
                    if (!CheckpointHistoryNode.TryCreate(height, hash,
                            out CheckpointHistoryNode node, out _)) return false;
                    suffix.Add(node);
                }
                if (!CheckpointHistoryMembershipProof.TryCreate(reference, siblings,
                        out CheckpointHistoryMembershipProof membership, out _) ||
                    !CheckpointHistoryConsistencyProof.TryCreate(fromRevision,
                        toRevision, suffix, out CheckpointHistoryConsistencyProof consistency,
                        out _) || !TryCreate(membership, consistency, out evidence) ||
                    !TryEncode(evidence, out byte[] canonical) || !BytesEqual(frozen, canonical))
                {
                    evidence = null;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                evidence = null;
                return false;
            }
        }

        internal static int MaximumEncodedBytes => 5 + CampaignLineageCodec.ReferenceSize +
            1 + CheckpointHistoryMembershipProof.MaximumSiblingCount * DigestBytes +
            8 + 8 + 2 + CheckpointHistoryConsistencyProof.MaximumSuffixNodeCount *
            (1 + DigestBytes) + DigestBytes;

        private static int MinimumEncodedBytes => 5 + CampaignLineageCodec.ReferenceSize +
            1 + 8 + 8 + 2 + DigestBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'C', (byte)'U' };
        private const byte Version = 1;
        private const int DigestBytes = 32;

        private static bool TryEncodeParts(CheckpointHistoryMembershipProof membership,
            CheckpointHistoryConsistencyProof consistency, out byte[] bytes)
        {
            bytes = null;
            if (membership == null || membership.Reference == null || consistency == null ||
                membership.SiblingCount > CheckpointHistoryMembershipProof.MaximumSiblingCount ||
                consistency.SuffixNodeCount > CheckpointHistoryConsistencyProof.MaximumSuffixNodeCount ||
                consistency.FromRevision != membership.Reference.Revision ||
                consistency.ToRevision <= consistency.FromRevision ||
                !CampaignLineageCodec.TryEncodeReference(membership.Reference,
                    out byte[] reference, out _)) return false;
            int length = 5 + reference.Length + 1 + membership.SiblingCount * DigestBytes +
                8 + 8 + 2 + consistency.SuffixNodeCount * (1 + DigestBytes) + DigestBytes;
            if (length > MaximumEncodedBytes) return false;
            var frame = new byte[length];
            Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
            frame[4] = Version;
            int offset = 5;
            Buffer.BlockCopy(reference, 0, frame, offset, reference.Length);
            offset += reference.Length;
            frame[offset++] = (byte)membership.SiblingCount;
            for (int index = 0; index < membership.SiblingCount; index++)
            {
                byte[] hash = membership.GetSiblingHash(index);
                if (hash == null || hash.Length != DigestBytes) return false;
                Buffer.BlockCopy(hash, 0, frame, offset, hash.Length);
                offset += hash.Length;
            }
            WriteUInt64(frame, ref offset, consistency.FromRevision);
            WriteUInt64(frame, ref offset, consistency.ToRevision);
            WriteUInt16(frame, ref offset, (ushort)consistency.SuffixNodeCount);
            for (int index = 0; index < consistency.SuffixNodeCount; index++)
            {
                CheckpointHistoryNode node = consistency.GetSuffixNode(index);
                if (node == null) return false;
                frame[offset++] = node.Height;
                byte[] hash = node.GetHash();
                if (hash == null || hash.Length != DigestBytes) return false;
                Buffer.BlockCopy(hash, 0, frame, offset, hash.Length);
                offset += hash.Length;
            }
            byte[] checksum = Hash(frame, 0, offset);
            Buffer.BlockCopy(checksum, 0, frame, offset, checksum.Length);
            bytes = frame;
            return true;
        }

        private static CampaignRevisionReference ReferenceOf(CheckpointManifest manifest)
            => CheckpointManifestCodec.TryGetReference(manifest,
                out CampaignRevisionReference reference, out _) ? reference : null;

        private static void WriteUInt64(byte[] bytes, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                bytes[offset++] = (byte)(value >> shift);
        }
        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset++] << shift;
            return value;
        }
        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }
        private static int ReadUInt16(byte[] bytes, ref int offset)
        {
            int value = bytes[offset] | (bytes[offset + 1] << 8);
            offset += 2;
            return value;
        }
        private static byte[] Hash(byte[] bytes, int offset, int count)
        {
            using (SHA256 algorithm = SHA256.Create())
                return algorithm.ComputeHash(bytes, offset, count);
        }
        private static bool EqualAt(byte[] source, int offset, byte[] expected)
        {
            if (expected == null || offset < 0 || source.Length - offset != expected.Length)
                return false;
            int different = 0;
            for (int index = 0; index < expected.Length; index++)
                different |= source[offset + index] ^ expected[index];
            return different == 0;
        }
        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int index = 0; index < left.Length; index++)
                different |= left[index] ^ right[index];
            return different == 0;
        }
    }
}
