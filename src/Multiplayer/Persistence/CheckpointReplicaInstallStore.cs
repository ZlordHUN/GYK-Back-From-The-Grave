using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointReplicaInstallFailure
    {
        None,
        InvalidRoot,
        InvalidStoreId,
        InvalidCandidate,
        InvalidWitness,
        Conflict,
        CapacityExceeded,
        ContentMismatch,
        Ambiguous,
        StorageFailure,
        AlreadyCommittedLocally
    }

    /// <summary>
    /// Passive, reopened description of one complete replica installed in an
    /// isolated local store. It proves storage custody only; it is not an ACK,
    /// authenticated selection, typed admission, or a live-session capability.
    /// </summary>
    internal sealed class CheckpointReplicaInstallReceipt
    {
        private readonly byte[] digest;

        internal CheckpointReplicaInstallReceipt(Guid storeId,
            CheckpointReplicaInstallRecord record, byte[] ownedDigest)
        {
            StoreId = storeId;
            Record = record ?? throw new ArgumentNullException(nameof(record));
            digest = ownedDigest == null ? throw new ArgumentNullException(nameof(ownedDigest))
                : (byte[])ownedDigest.Clone();
        }

        internal Guid StoreId { get; }
        internal CheckpointReplicaInstallRecord Record { get; }
        internal CampaignRevisionReference Reference => Record.Reference;
        internal byte[] GetDigest() => (byte[])digest.Clone();
    }

    internal sealed class CheckpointReplicaInstallRecord
    {
        private readonly byte[] containerDigest;
        private readonly byte[] witnessDigest;
        private readonly byte[] indexDigest;
        private readonly byte[] identitySupportDigest;
        private readonly byte[] enrollmentSeedDigest;

        internal CheckpointReplicaInstallRecord(Guid storeId,
            CampaignRevisionReference reference, long containerLength,
            byte[] ownedContainerDigest, byte[] ownedWitnessDigest,
            byte[] ownedIndexDigest, byte[] ownedIdentitySupportDigest = null,
            Guid ownedEnrollmentSeedId = default(Guid), byte[] ownedEnrollmentSeedDigest = null)
        {
            StoreId = storeId;
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            ContainerLength = containerLength;
            containerDigest = (byte[])ownedContainerDigest.Clone();
            witnessDigest = (byte[])ownedWitnessDigest.Clone();
            indexDigest = (byte[])ownedIndexDigest.Clone();
            identitySupportDigest = ownedIdentitySupportDigest == null ? null
                : (byte[])ownedIdentitySupportDigest.Clone();
            EnrollmentSeedId = ownedEnrollmentSeedId;
            enrollmentSeedDigest = ownedEnrollmentSeedDigest == null ? null
                : (byte[])ownedEnrollmentSeedDigest.Clone();
        }

        internal Guid StoreId { get; }
        internal CampaignRevisionReference Reference { get; }
        internal long ContainerLength { get; }
        internal byte[] GetContainerDigest() => (byte[])containerDigest.Clone();
        internal byte[] GetWitnessDigest() => (byte[])witnessDigest.Clone();
        internal byte[] GetIndexDigest() => (byte[])indexDigest.Clone();
        internal byte[] GetIdentitySupportDigest() => identitySupportDigest == null
            ? null : (byte[])identitySupportDigest.Clone();
        internal Guid EnrollmentSeedId { get; }
        internal byte[] GetEnrollmentSeedDigest() => enrollmentSeedDigest == null
            ? null : (byte[])enrollmentSeedDigest.Clone();
    }

    internal static class CheckpointReplicaInstallRecordCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'R', (byte)'R' };
        private const byte Version = 1;
        private const byte IdentitySupportVersion = 2;
        private const byte EnrollmentVersion = 3;
        private const byte IdentitySupportEnrollmentVersion = 4;
        private const int DigestBytes = 32;
        internal const int EncodedSize = 4 + 1 + 16 + CampaignLineageCodec.ReferenceSize + 8 +
            DigestBytes * 3 + DigestBytes;
        internal const int IdentitySupportEncodedSize = EncodedSize + DigestBytes;
        internal const int EnrollmentEncodedSize = EncodedSize + 16 + DigestBytes;
        internal const int IdentitySupportEnrollmentEncodedSize = IdentitySupportEncodedSize + 16 + DigestBytes;
        internal const int MaximumEncodedSize = IdentitySupportEnrollmentEncodedSize;

        internal static bool TryEncode(CheckpointReplicaInstallRecord record,
            out byte[] bytes)
        {
            bytes = null;
            if (record == null || record.StoreId == Guid.Empty || record.Reference == null ||
                record.ContainerLength <= 0 || record.ContainerLength > MaximumContainerBytes ||
                !CampaignLineageCodec.TryEncodeReference(record.Reference,
                    out byte[] reference, out _)) return false;
            byte[] containerDigest = record.GetContainerDigest();
            byte[] witnessDigest = record.GetWitnessDigest();
            byte[] indexDigest = record.GetIndexDigest();
            byte[] identitySupportDigest = record.GetIdentitySupportDigest();
            Guid enrollmentSeedId = record.EnrollmentSeedId;
            byte[] enrollmentSeedDigest = record.GetEnrollmentSeedDigest();
            bool hasEnrollmentSeed = enrollmentSeedId != Guid.Empty;
            if (containerDigest.Length != DigestBytes || witnessDigest.Length != DigestBytes ||
                indexDigest.Length != DigestBytes || identitySupportDigest != null &&
                    identitySupportDigest.Length != DigestBytes ||
                hasEnrollmentSeed != (enrollmentSeedDigest != null) ||
                enrollmentSeedDigest != null && enrollmentSeedDigest.Length != DigestBytes) return false;

            bool hasIdentitySupport = identitySupportDigest != null;
            int encodedSize = hasEnrollmentSeed
                ? hasIdentitySupport ? IdentitySupportEnrollmentEncodedSize : EnrollmentEncodedSize
                : hasIdentitySupport ? IdentitySupportEncodedSize : EncodedSize;
            var frame = new byte[encodedSize];
            Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
            frame[4] = hasEnrollmentSeed
                ? hasIdentitySupport ? IdentitySupportEnrollmentVersion : EnrollmentVersion
                : hasIdentitySupport ? IdentitySupportVersion : Version;
            int offset = 5;
            WriteGuid(frame, ref offset, record.StoreId);
            Buffer.BlockCopy(reference, 0, frame, offset, reference.Length);
            offset += reference.Length;
            WriteInt64(frame, ref offset, record.ContainerLength);
            Buffer.BlockCopy(containerDigest, 0, frame, offset, DigestBytes);
            offset += DigestBytes;
            Buffer.BlockCopy(witnessDigest, 0, frame, offset, DigestBytes);
            offset += DigestBytes;
            Buffer.BlockCopy(indexDigest, 0, frame, offset, DigestBytes);
            offset += DigestBytes;
            if (hasIdentitySupport)
            {
                Buffer.BlockCopy(identitySupportDigest, 0, frame, offset, DigestBytes);
                offset += DigestBytes;
            }
            if (hasEnrollmentSeed)
            {
                WriteGuid(frame, ref offset, enrollmentSeedId);
                Buffer.BlockCopy(enrollmentSeedDigest, 0, frame, offset, DigestBytes);
                offset += DigestBytes;
            }
            Hash(frame, 0, offset, out byte[] checksum);
            Buffer.BlockCopy(checksum, 0, frame, offset, checksum.Length);
            bytes = frame;
            return true;
        }

        internal static bool TryDecode(byte[] bytes,
            out CheckpointReplicaInstallRecord record)
        {
            record = null;
            if (bytes == null || bytes.Length != EncodedSize &&
                bytes.Length != IdentitySupportEncodedSize && bytes.Length != EnrollmentEncodedSize &&
                bytes.Length != IdentitySupportEnrollmentEncodedSize) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                for (int i = 0; i < Magic.Length; i++)
                    if (frozen[i] != Magic[i]) return false;
                bool hasIdentitySupport = frozen[4] == IdentitySupportVersion ||
                    frozen[4] == IdentitySupportEnrollmentVersion;
                bool hasEnrollmentSeed = frozen[4] == EnrollmentVersion ||
                    frozen[4] == IdentitySupportEnrollmentVersion;
                int expectedSize = hasEnrollmentSeed
                    ? hasIdentitySupport ? IdentitySupportEnrollmentEncodedSize : EnrollmentEncodedSize
                    : hasIdentitySupport ? IdentitySupportEncodedSize : EncodedSize;
                if (frozen[4] != Version && frozen[4] != IdentitySupportVersion &&
                    frozen[4] != EnrollmentVersion && frozen[4] != IdentitySupportEnrollmentVersion ||
                    frozen.Length != expectedSize) return false;
                int checksumOffset = frozen.Length - DigestBytes;
                Hash(frozen, 0, checksumOffset, out byte[] checksum);
                if (!EqualAt(frozen, checksumOffset, checksum)) return false;
                int offset = 5;
                Guid storeId = ReadGuid(frozen, ref offset);
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference reference, out _)) return false;
                long length = ReadInt64(frozen, ref offset);
                var containerDigest = new byte[DigestBytes];
                var witnessDigest = new byte[DigestBytes];
                var indexDigest = new byte[DigestBytes];
                Buffer.BlockCopy(frozen, offset, containerDigest, 0, DigestBytes);
                offset += DigestBytes;
                Buffer.BlockCopy(frozen, offset, witnessDigest, 0, DigestBytes);
                offset += DigestBytes;
                Buffer.BlockCopy(frozen, offset, indexDigest, 0, DigestBytes);
                offset += DigestBytes;
                byte[] identitySupportDigest = null;
                if (hasIdentitySupport)
                {
                    identitySupportDigest = new byte[DigestBytes];
                    Buffer.BlockCopy(frozen, offset, identitySupportDigest, 0, DigestBytes);
                    offset += DigestBytes;
                }
                Guid enrollmentSeedId = Guid.Empty;
                byte[] enrollmentSeedDigest = null;
                if (hasEnrollmentSeed)
                {
                    enrollmentSeedId = ReadGuid(frozen, ref offset);
                    enrollmentSeedDigest = new byte[DigestBytes];
                    Buffer.BlockCopy(frozen, offset, enrollmentSeedDigest, 0, DigestBytes);
                    offset += DigestBytes;
                    if (enrollmentSeedId == Guid.Empty) return false;
                }
                if (offset != checksumOffset) return false;
                if (storeId == Guid.Empty || length <= 0 || length > MaximumContainerBytes)
                    return false;
                record = new CheckpointReplicaInstallRecord(storeId, reference, length,
                    containerDigest, witnessDigest, indexDigest, identitySupportDigest,
                    enrollmentSeedId, enrollmentSeedDigest);
                if (!TryEncode(record, out byte[] canonical) || !Equal(frozen, canonical))
                {
                    record = null;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                record = null;
                return false;
            }
        }

        internal static long MaximumContainerBytes => 7L + CheckpointManifestCodec.MaxPayloadBytes +
            checked((long)CheckpointManifest.MaxTotalContentBytes);

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] encoded = value.ToByteArray();
            Buffer.BlockCopy(encoded, 0, bytes, offset, encoded.Length);
            offset += encoded.Length;
        }

        private static Guid ReadGuid(byte[] bytes, ref int offset)
        {
            var encoded = new byte[16];
            Buffer.BlockCopy(bytes, offset, encoded, 0, encoded.Length);
            offset += encoded.Length;
            return new Guid(encoded);
        }

        private static void WriteInt64(byte[] bytes, ref int offset, long value)
        {
            ulong encoded = unchecked((ulong)value);
            for (int shift = 0; shift < 64; shift += 8) bytes[offset++] = (byte)(encoded >> shift);
        }

        private static long ReadInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8) value |= (ulong)bytes[offset++] << shift;
            return unchecked((long)value);
        }

        private static void Hash(byte[] bytes, int offset, int count, out byte[] digest)
        {
            using (SHA256 algorithm = SHA256.Create())
                digest = algorithm.ComputeHash(bytes, offset, count);
        }

        private static bool EqualAt(byte[] source, int offset, byte[] expected)
        {
            if (expected == null || offset < 0 || source.Length - offset != expected.Length) return false;
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= source[offset + i] ^ expected[i];
            return different == 0;
        }

        private static bool Equal(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }
    }

    internal enum CheckpointReplicaInstallJournalFailure
    {
        None,
        Invalid,
        Malformed,
        NonCanonical
    }

    internal sealed class CheckpointReplicaInstallJournal
    {
        private readonly byte[] witnessBytes;
        private readonly byte[] catchUpEvidenceBytes;
        private readonly byte[] identitySupportBytes;

        internal CheckpointReplicaInstallJournal(Guid storeId, Guid operationId,
            Guid stageId, CampaignRevisionReference reference,
            CampaignRevisionReference expectedPriorHead, byte[] ownedWitnessBytes,
            byte[] ownedCatchUpEvidenceBytes, byte[] ownedIdentitySupportBytes = null)
        {
            StoreId = storeId;
            OperationId = operationId;
            StageId = stageId;
            Reference = reference;
            ExpectedPriorHead = expectedPriorHead;
            witnessBytes = (byte[])ownedWitnessBytes.Clone();
            catchUpEvidenceBytes = ownedCatchUpEvidenceBytes == null
                ? null : (byte[])ownedCatchUpEvidenceBytes.Clone();
            identitySupportBytes = ownedIdentitySupportBytes == null
                ? null : (byte[])ownedIdentitySupportBytes.Clone();
        }

        internal Guid StoreId { get; }
        internal Guid OperationId { get; }
        internal Guid StageId { get; }
        internal CampaignRevisionReference Reference { get; }
        internal CampaignRevisionReference ExpectedPriorHead { get; }
        internal byte[] GetWitnessBytes() => (byte[])witnessBytes.Clone();
        internal byte[] GetCatchUpEvidenceBytes() => catchUpEvidenceBytes == null
            ? null : (byte[])catchUpEvidenceBytes.Clone();
        internal byte[] GetIdentitySupportBytes() => identitySupportBytes == null
            ? null : (byte[])identitySupportBytes.Clone();

        internal static bool TryCreate(Guid storeId, Guid operationId, Guid stageId,
            CampaignRevisionReference reference, CampaignRevisionReference expectedPriorHead,
            CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            out CheckpointReplicaInstallJournal journal)
            => TryCreate(storeId, operationId, stageId, reference, expectedPriorHead,
                witness, catchUpEvidence, null, out journal);

        internal static bool TryCreate(Guid storeId, Guid operationId, Guid stageId,
            CampaignRevisionReference reference, CampaignRevisionReference expectedPriorHead,
            CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            CheckpointCampaignIdentitySupportStore.ExportedSupport support,
            out CheckpointReplicaInstallJournal journal)
        {
            journal = null;
            if (storeId == Guid.Empty || operationId == Guid.Empty || stageId == Guid.Empty ||
                reference == null || witness == null || !witness.ChildReference.Equals(reference) ||
                expectedPriorHead != null && (expectedPriorHead.CampaignId != reference.CampaignId ||
                    expectedPriorHead.Revision >= reference.Revision) ||
                catchUpEvidence != null && (expectedPriorHead == null ||
                    !catchUpEvidence.FromReference.Equals(expectedPriorHead)) ||
                !CheckpointTransitionWitnessCodec.TryEncode(witness, out byte[] witnessBytes, out _))
                return false;
            byte[] catchUpBytes = null;
            if (catchUpEvidence != null &&
                !CheckpointReplicaCatchUpEvidence.TryEncode(catchUpEvidence, out catchUpBytes))
                return false;
            byte[] supportBytes = support?.GetEncodedBytes();
            if (support != null && (support.Reference == null ||
                !support.Reference.Equals(reference) ||
                !CheckpointCampaignIdentitySupportCodec.TryDecode(supportBytes,
                    out CampaignRevisionReference supportReference, out _, out _) ||
                !supportReference.Equals(reference))) return false;
            journal = new CheckpointReplicaInstallJournal(storeId, operationId, stageId,
                reference, expectedPriorHead, witnessBytes, catchUpBytes, supportBytes);
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        internal static bool TryCreateWithIdentitySupport(Guid storeId,
            Guid operationId, Guid stageId,
            CampaignRevisionReference reference, CampaignRevisionReference expectedPriorHead,
            CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            CheckpointReplicaInstallStore.InstallIdentitySupport support,
            out CheckpointReplicaInstallJournal journal)
        {
            journal = null;
            if (storeId == Guid.Empty || operationId == Guid.Empty || stageId == Guid.Empty ||
                reference == null || witness == null || !witness.ChildReference.Equals(reference) ||
                expectedPriorHead != null && (expectedPriorHead.CampaignId != reference.CampaignId ||
                    expectedPriorHead.Revision >= reference.Revision) ||
                catchUpEvidence != null && (expectedPriorHead == null ||
                    !catchUpEvidence.FromReference.Equals(expectedPriorHead)) ||
                support == null || support.Reference == null ||
                !support.Reference.Equals(reference) ||
                !CheckpointTransitionWitnessCodec.TryEncode(witness,
                    out byte[] witnessBytes, out _)) return false;
            byte[] catchUpBytes = null;
            if (catchUpEvidence != null &&
                !CheckpointReplicaCatchUpEvidence.TryEncode(catchUpEvidence,
                    out catchUpBytes)) return false;
            byte[] supportBytes = support.GetEncodedBytes();
            if (supportBytes == null ||
                !CheckpointCampaignIdentitySupportCodec.TryDecode(supportBytes,
                    out CampaignRevisionReference supportReference,
                    out Guid[] supportIds, out _) || !supportReference.Equals(reference) ||
                !CheckpointCampaignIdentitySupportCodec.TryEncode(reference,
                    supportIds, out byte[] canonicalSupport) ||
                !BytesEqual(supportBytes, canonicalSupport) ||
                !BytesEqual(support.GetDigest(),
                    CheckpointCampaignIdentitySupportCodec.HashBytes(supportBytes))) return false;
            journal = new CheckpointReplicaInstallJournal(storeId, operationId, stageId,
                reference, expectedPriorHead, witnessBytes, catchUpBytes, supportBytes);
            return true;
        }
    }

    internal static class CheckpointReplicaInstallJournalCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'R', (byte)'J' };
        private const byte Version = 2;
        private const byte IdentitySupportVersion = 3;
        private static int MaximumBytes => 4 + 1 + 16 + 16 + 16 +
            CampaignLineageCodec.ReferenceSize + 1 + CampaignLineageCodec.ReferenceSize + 2 +
            CheckpointTransitionWitnessCodec.MaximumEncodedBytes + 2 +
            CheckpointReplicaCatchUpEvidence.MaximumEncodedBytes + 2 +
            CheckpointCampaignIdentitySupportCodec.MaximumEncodedBytes + 32;
        internal static int MaximumEncodedBytes => MaximumBytes;

        internal static bool TryEncode(CheckpointReplicaInstallJournal journal,
            out byte[] bytes)
        {
            bytes = null;
            if (journal == null || journal.StoreId == Guid.Empty || journal.OperationId == Guid.Empty ||
                journal.StageId == Guid.Empty || journal.Reference == null ||
                !CampaignLineageCodec.TryEncodeReference(journal.Reference, out byte[] reference, out _))
                return false;
            byte[] expectedPrior = null;
            if (journal.ExpectedPriorHead != null &&
                (journal.ExpectedPriorHead.CampaignId != journal.Reference.CampaignId ||
                journal.ExpectedPriorHead.Revision >= journal.Reference.Revision ||
                !CampaignLineageCodec.TryEncodeReference(journal.ExpectedPriorHead,
                    out expectedPrior, out _))) return false;
            byte[] witness = journal.GetWitnessBytes();
            byte[] catchUp = journal.GetCatchUpEvidenceBytes() ?? Array.Empty<byte>();
            byte[] identitySupport = journal.GetIdentitySupportBytes();
            if (witness.Length == 0 ||
                witness.Length > CheckpointTransitionWitnessCodec.MaximumEncodedBytes ||
                catchUp.Length > CheckpointReplicaCatchUpEvidence.MaximumEncodedBytes ||
                identitySupport != null && (identitySupport.Length == 0 ||
                    identitySupport.Length > CheckpointCampaignIdentitySupportCodec.MaximumEncodedBytes ||
                    !CheckpointCampaignIdentitySupportCodec.TryDecode(identitySupport,
                        out CampaignRevisionReference supportedReference, out _, out _) ||
                    !supportedReference.Equals(journal.Reference)) ||
                catchUp.Length > 0 && (expectedPrior == null ||
                    !CheckpointReplicaCatchUpEvidence.TryDecode(catchUp,
                        out CheckpointReplicaCatchUpEvidence evidence) ||
                    !evidence.FromReference.Equals(journal.ExpectedPriorHead))) return false;
            int size = 4 + 1 + 16 + 16 + 16 + reference.Length + 1 +
                (expectedPrior?.Length ?? 0) + 2 + witness.Length + 2 + catchUp.Length +
                (identitySupport == null ? 0 : 2 + identitySupport.Length) + 32;
            if (size > MaximumBytes) return false;
            var frame = new byte[size];
            Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
            frame[4] = identitySupport == null ? Version : IdentitySupportVersion;
            int offset = 5;
            WriteGuid(frame, ref offset, journal.StoreId);
            WriteGuid(frame, ref offset, journal.OperationId);
            WriteGuid(frame, ref offset, journal.StageId);
            Buffer.BlockCopy(reference, 0, frame, offset, reference.Length);
            offset += reference.Length;
            frame[offset++] = expectedPrior == null ? (byte)0 : (byte)1;
            if (expectedPrior != null)
            {
                Buffer.BlockCopy(expectedPrior, 0, frame, offset, expectedPrior.Length);
                offset += expectedPrior.Length;
            }
            frame[offset++] = (byte)witness.Length;
            frame[offset++] = (byte)(witness.Length >> 8);
            Buffer.BlockCopy(witness, 0, frame, offset, witness.Length);
            offset += witness.Length;
            frame[offset++] = (byte)catchUp.Length;
            frame[offset++] = (byte)(catchUp.Length >> 8);
            Buffer.BlockCopy(catchUp, 0, frame, offset, catchUp.Length);
            offset += catchUp.Length;
            if (identitySupport != null)
            {
                frame[offset++] = (byte)identitySupport.Length;
                frame[offset++] = (byte)(identitySupport.Length >> 8);
                Buffer.BlockCopy(identitySupport, 0, frame, offset, identitySupport.Length);
                offset += identitySupport.Length;
            }
            Hash(frame, 0, offset, out byte[] digest);
            Buffer.BlockCopy(digest, 0, frame, offset, digest.Length);
            bytes = frame;
            return true;
        }

        internal static bool TryDecode(byte[] bytes,
            out CheckpointReplicaInstallJournal journal,
            out CheckpointReplicaInstallJournalFailure failure)
        {
            journal = null;
            failure = CheckpointReplicaInstallJournalFailure.Malformed;
            if (bytes == null || bytes.Length < 4 + 1 + 48 +
                CampaignLineageCodec.ReferenceSize + 1 + 2 + 2 + 32 ||
                bytes.Length > MaximumBytes) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                for (int i = 0; i < Magic.Length; i++) if (frozen[i] != Magic[i]) return false;
                bool hasIdentitySupport = frozen[4] == IdentitySupportVersion;
                if (frozen[4] != Version && !hasIdentitySupport) return false;
                int checksumOffset = frozen.Length - 32;
                Hash(frozen, 0, checksumOffset, out byte[] digest);
                if (!EqualAt(frozen, checksumOffset, digest)) return false;
                int offset = 5;
                Guid store = ReadGuid(frozen, ref offset);
                Guid operation = ReadGuid(frozen, ref offset);
                Guid stage = ReadGuid(frozen, ref offset);
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                byte hasPrior = frozen[offset++];
                if (hasPrior > 1) return false;
                CampaignRevisionReference expectedPrior = null;
                if (hasPrior == 1)
                {
                    if (offset + CampaignLineageCodec.ReferenceSize > checksumOffset) return false;
                    var priorBytes = new byte[CampaignLineageCodec.ReferenceSize];
                    Buffer.BlockCopy(frozen, offset, priorBytes, 0, priorBytes.Length);
                    offset += priorBytes.Length;
                    if (!CampaignLineageCodec.TryDecodeReference(priorBytes,
                            out expectedPrior, out _)) return false;
                }
                int witnessLength = ReadUInt16(frozen, ref offset);
                if (witnessLength <= 0 || witnessLength > CheckpointTransitionWitnessCodec.MaximumEncodedBytes ||
                    offset + witnessLength + 2 > checksumOffset || store == Guid.Empty ||
                    operation == Guid.Empty || stage == Guid.Empty ||
                    !CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference reference, out _)) return false;
                var witnessBytes = new byte[witnessLength];
                Buffer.BlockCopy(frozen, offset, witnessBytes, 0, witnessLength);
                offset += witnessLength;
                int catchUpLength = ReadUInt16(frozen, ref offset);
                if (catchUpLength > CheckpointReplicaCatchUpEvidence.MaximumEncodedBytes ||
                    offset + catchUpLength > checksumOffset) return false;
                byte[] catchUpBytes = null;
                CheckpointReplicaCatchUpEvidence catchUp = null;
                if (catchUpLength > 0)
                {
                    if (expectedPrior == null) return false;
                    catchUpBytes = new byte[catchUpLength];
                    Buffer.BlockCopy(frozen, offset, catchUpBytes, 0, catchUpLength);
                    if (!CheckpointReplicaCatchUpEvidence.TryDecode(catchUpBytes, out catchUp) ||
                        !catchUp.FromReference.Equals(expectedPrior)) return false;
                }
                offset += catchUpLength;
                byte[] identitySupportBytes = null;
                if (hasIdentitySupport)
                {
                    if (offset + 2 > checksumOffset) return false;
                    int supportLength = ReadUInt16(frozen, ref offset);
                    if (supportLength <= 0 || supportLength >
                            CheckpointCampaignIdentitySupportCodec.MaximumEncodedBytes ||
                        offset + supportLength != checksumOffset) return false;
                    identitySupportBytes = new byte[supportLength];
                    Buffer.BlockCopy(frozen, offset, identitySupportBytes, 0, supportLength);
                    offset += supportLength;
                    if (!CheckpointCampaignIdentitySupportCodec.TryDecode(identitySupportBytes,
                            out CampaignRevisionReference supportReference, out _, out _) ||
                        !supportReference.Equals(reference)) return false;
                }
                if (offset != checksumOffset) return false;
                if (!CheckpointTransitionWitnessCodec.TryDecode(witnessBytes,
                        out CheckpointTransitionWitness witness, out _) ||
                    !witness.ChildReference.Equals(reference)) return false;
                journal = new CheckpointReplicaInstallJournal(store, operation, stage,
                    reference, expectedPrior, witnessBytes, catchUpBytes,
                    identitySupportBytes);
                if (!TryEncode(journal, out byte[] canonical) || !Equal(frozen, canonical))
                {
                    journal = null;
                    failure = CheckpointReplicaInstallJournalFailure.NonCanonical;
                    return false;
                }
                failure = CheckpointReplicaInstallJournalFailure.None;
                return true;
            }
            catch (Exception)
            {
                journal = null;
                failure = CheckpointReplicaInstallJournalFailure.Malformed;
                return false;
            }
        }

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] encoded = value.ToByteArray();
            Buffer.BlockCopy(encoded, 0, bytes, offset, encoded.Length);
            offset += encoded.Length;
        }
        private static Guid ReadGuid(byte[] bytes, ref int offset)
        {
            var encoded = new byte[16];
            Buffer.BlockCopy(bytes, offset, encoded, 0, 16);
            offset += 16;
            return new Guid(encoded);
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
        private static void Hash(byte[] bytes, int offset, int count, out byte[] digest)
        {
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(bytes, offset, count);
        }
        private static bool EqualAt(byte[] source, int offset, byte[] expected)
        {
            if (offset < 0 || source.Length - offset != expected.Length) return false;
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= source[offset + i] ^ expected[i];
            return different == 0;
        }
        private static bool Equal(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }
    }

    /// <summary>
    /// Durable, isolated replica storage. This path installs/reopens exact bytes
    /// and a passive record only. It never chooses the campaign's visible store,
    /// emits an ACK, or creates a playable/session capability.
    /// </summary>
    /// <summary>
    /// Storage-owned received-transfer journal boundary. This is intentionally a
    /// narrow typed capability; it carries no caller boolean or delegate and is
    /// only consumed by the install store's private received path.
    /// </summary>
    internal interface ICheckpointReplicaInstallJournalFence
    {
        bool IsCurrent { get; }
        bool IsOwnedBy(object exactOwner);
        bool TryPrepareJournalIntent(CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId);
        bool TryBeginJournal();
        bool TryAbortJournalIntent(CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId);
        bool TryMarkJournaled(CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease, Guid stageId);
        bool TryMarkInstalled(CheckpointPublicationLease heldCatalogLease,
            CheckpointPublicationLease heldStoreLease,
            CheckpointReplicaInstallReceipt receipt);
    }

    internal static partial class CheckpointReplicaInstallStore
    {
        private enum RetiredDispositionCheck
        {
            ReestablishDurability,
            ReadOnlyInitializedInterval
        }

        internal const string ManagedDirectoryName = "campaign-stores";
        private const string JournalFileName = ".replica-install.journal";
        private const string RetiredJournalFileName = ".replica-install.retired";
        private const string InstallRecordsDirectoryName = ".replica-installs";
        private const int BufferBytes = 64 * 1024;
        // One selected store plus at most eight preserved alternatives per
        // campaign. Install journals are root-wide single-flight; evidence is
        // refused at the cap and never evicted to make room.
        internal const int MaximumStoresPerCampaign = 9;
        private const int MaximumStoreDirectoriesToInspect = 1024;

        internal enum InstallIdentitySupportKind : byte
        {
            LocalExport = 1,
            AuthenticatedReceivedOffer = 2
        }

        /// <summary>
        /// Closed install-time discriminator. Its only factories live on the
        /// installer: local exports retain the exact local ExportedSupport object,
        /// while received support is created only in the received partial from a
        /// genuine admission and exact storage reservation.
        /// </summary>
        internal sealed partial class InstallIdentitySupport
        {
            private readonly byte[] encodedBytes;
            private readonly byte[] digest;
            private readonly Guid[] campaignIds;
            private readonly object exactOwner;

            private InstallIdentitySupport(CampaignRevisionReference reference,
                byte[] ownedEncodedBytes, byte[] ownedDigest, Guid[] ownedCampaignIds,
                InstallIdentitySupportKind kind, object owner)
            {
                Reference = reference ?? throw new ArgumentNullException(nameof(reference));
                encodedBytes = (byte[])ownedEncodedBytes.Clone();
                digest = (byte[])ownedDigest.Clone();
                campaignIds = (Guid[])ownedCampaignIds.Clone();
                Kind = kind;
                exactOwner = owner;
            }

            internal CampaignRevisionReference Reference { get; }
            internal InstallIdentitySupportKind Kind { get; }
            internal byte[] GetEncodedBytes() => (byte[])encodedBytes.Clone();
            internal byte[] GetDigest() => (byte[])digest.Clone();
            internal Guid[] GetCampaignIds() => (Guid[])campaignIds.Clone();
            internal bool IsOwnedBy(object owner) => ReferenceEquals(exactOwner, owner);

            internal static bool TryCreateLocal(
                CheckpointCampaignIdentitySupportStore.ExportedSupport support,
                out InstallIdentitySupport result)
            {
                result = null;
                if (support == null || support.Reference == null) return false;
                try
                {
                    byte[] encoded = support.GetEncodedBytes();
                    byte[] expectedDigest = support.GetDigest();
                    if (encoded == null || expectedDigest == null || expectedDigest.Length != 32 ||
                        !CheckpointCampaignIdentitySupportCodec.TryDecode(encoded,
                            out CampaignRevisionReference reference, out Guid[] ids, out _) ||
                        !reference.Equals(support.Reference) ||
                        !CheckpointCampaignIdentitySupportCodec.TryEncode(reference, ids,
                            out byte[] canonical) || !BytesEqual(encoded, canonical) ||
                        !BytesEqual(expectedDigest,
                            CheckpointCampaignIdentitySupportCodec.HashBytes(encoded))) return false;
                    result = new InstallIdentitySupport(reference, encoded, expectedDigest,
                        ids, InstallIdentitySupportKind.LocalExport, support);
                    return true;
                }
                catch (Exception) { result = null; return false; }
            }

            private static bool BytesEqual(byte[] left, byte[] right)
                => left != null && right != null && left.Length == right.Length &&
                    CheckpointReplicaInstallStore.BytesEqual(left, right);
        }

        internal static bool TryInstallPassiveReplica(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryInstallPassiveReplica(root, storeId, incoming, witness,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipt, out failure);

        internal static bool TryInstallPassiveReplica(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryInstallPassiveReplica(root, storeId, incoming, witness,
                (CheckpointReplicaCatchUpEvidence)null,
                files, out receipt, out failure);

        internal static bool TryInstallPassiveReplica(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryInstallPassiveReplica(root, storeId, incoming, witness,
                catchUpEvidence, null, files, out receipt, out failure);

        internal static bool TryInstallPassiveReplica(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            CheckpointCampaignIdentitySupportStore.ExportedSupport identitySupport,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryInstallPassiveReplica(root, storeId, incoming, witness,
                null, identitySupport, files, out receipt, out failure);

        internal static bool TryInstallPassiveReplica(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            CheckpointCampaignIdentitySupportStore.ExportedSupport identitySupport,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.ContentMismatch;
            InstallIdentitySupport evidence = null;
            if (identitySupport != null && !InstallIdentitySupport.TryCreateLocal(
                    identitySupport, out evidence)) return false;
            return TryInstallPassiveReplicaCore(root, storeId, incoming, witness,
                catchUpEvidence, evidence, null, files, out receipt, out failure);
        }

        private static bool TryInstallPassiveReplicaCore(string root, Guid storeId,
            CheckpointStagedCandidate incoming, CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            InstallIdentitySupport identitySupport,
            ICheckpointReplicaInstallJournalFence journalFence,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.InvalidCandidate;
            if (storeId == Guid.Empty || incoming == null || incoming.Manifest == null ||
                incoming.Reference == null || witness == null || files == null ||
                !witness.ChildReference.Equals(incoming.Reference) ||
                !witness.MatchesChild(incoming.Manifest))
            {
                failure = CheckpointReplicaInstallFailure.InvalidWitness;
                return false;
            }
            Guid[] incomingKnownIds = null;
            if (identitySupport != null &&
                (identitySupport.Reference == null ||
                !identitySupport.Reference.Equals(incoming.Reference) ||
                !CheckpointCampaignIdentitySupportCodec.TryDecode(
                    identitySupport.GetEncodedBytes(),
                    out CampaignRevisionReference supportReference,
                    out incomingKnownIds, out _) ||
                !supportReference.Equals(incoming.Reference) ||
                !BytesEqual(identitySupport.GetDigest(),
                    CheckpointCampaignIdentitySupportCodec.HashBytes(
                        identitySupport.GetEncodedBytes()))))
            {
                failure = CheckpointReplicaInstallFailure.ContentMismatch;
                return false;
            }
            if (identitySupport != null &&
                (identitySupport.Kind == InstallIdentitySupportKind.AuthenticatedReceivedOffer
                    ? journalFence == null || !identitySupport.IsOwnedBy(journalFence) ||
                        !journalFence.IsCurrent || catchUpEvidence != null
                    : journalFence != null) ||
                identitySupport == null && journalFence != null)
            {
                failure = CheckpointReplicaInstallFailure.Conflict;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string managedRoot))
            {
                failure = CheckpointReplicaInstallFailure.InvalidRoot;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease rootLease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (rootLease)
            {
            if (ActiveCampaignSelectionStore.HasActiveSelectionJournal(managedRoot,
                    incoming.Reference.CampaignId, files))
            {
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
            if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                    managedRoot, incoming.Reference.CampaignId, files))
            {
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
            if (!TryCheckStoreBudget(managedRoot, storeId,
                    incoming.Reference.CampaignId, files, out failure)) return false;
            if (!TryResolveStoreRoot(root, storeId, files, true, out string storeRoot))
            {
                failure = CheckpointReplicaInstallFailure.InvalidRoot;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (lease)
            {
                if (!EnsureStoreDirectories(storeRoot, files))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                if (!TryReestablishRetiredDispositionUnderLease(storeId, storeRoot,
                        incoming.Reference.CampaignId, files))
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                    incoming.Reference.CampaignId);
                CampaignRevisionReference current = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool headPresent);
                if (identitySupport != null &&
                    identitySupport.Kind == InstallIdentitySupportKind.AuthenticatedReceivedOffer &&
                    headPresent)
                {
                    failure = CheckpointReplicaInstallFailure.Conflict;
                    return false;
                }
                CampaignRevisionReference expectedPriorHead = null;
                string publicationJournal = CheckpointPublicationStore.JournalPath(
                    storeRoot, incoming.Reference.CampaignId);
                if (files.DirectoryExists(publicationJournal) ||
                    files.FileExists(publicationJournal))
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                string replicaJournalPath = JournalPath(storeRoot);
                if (files.DirectoryExists(replicaJournalPath))
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                if (files.FileExists(replicaJournalPath))
                {
                    receipt = null;
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                if (headPresent)
                {
                    if (current == null)
                    {
                        failure = CheckpointReplicaInstallFailure.Ambiguous;
                        return false;
                    }
                    if (current.Equals(incoming.Reference))
                    {
                        if (TryReopenReceiptUnderLease(storeId, storeRoot,
                                incoming.Reference, files, out receipt, out failure))
                        {
                            if (identitySupport == null || receipt.Record.GetIdentitySupportDigest() != null &&
                                BytesEqual(receipt.Record.GetIdentitySupportDigest(),
                                    identitySupport.GetDigest())) return true;
                            receipt = null;
                            failure = CheckpointReplicaInstallFailure.Conflict;
                            return false;
                        }
                        receipt = null;
                        string recordPath = InstallRecordPath(storeRoot,
                            incoming.Reference);
                        if (!files.FileExists(recordPath) && !files.DirectoryExists(recordPath) &&
                            CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                                incoming.Reference, files,
                                out CheckpointCommittedSnapshot localCommit, out _))
                        {
                            localCommit.Dispose();
                            failure = CheckpointReplicaInstallFailure.AlreadyCommittedLocally;
                        }
                        else if (failure == CheckpointReplicaInstallFailure.None)
                            failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                    expectedPriorHead = current;
                    bool hasCompleteIdentity =
                        CheckpointPublicationReservationStore.TryReadCompleteCampaignIdentityForSupportUnderLease(
                            storeRoot, current, files, out Guid[] currentKnownIds);
                    if (identitySupport != null && (!hasCompleteIdentity ||
                            !SameCampaignIds(incomingKnownIds, currentKnownIds)) ||
                        identitySupport == null && hasCompleteIdentity)
                    {
                        failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                    if (!TryValidateCatchUpAgainstCurrentUnderLease(storeId, storeRoot,
                            expectedPriorHead, incoming.Manifest, incoming.Reference,
                            witness, catchUpEvidence, files, false,
                            out _, out failure))
                    {
                        if (failure == CheckpointReplicaInstallFailure.None)
                            failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                }
                else if (catchUpEvidence != null)
                {
                    failure = CheckpointReplicaInstallFailure.InvalidWitness;
                    return false;
                }
                else if (identitySupport != null &&
                    (!CheckpointPublicationReservationStore.TryCanBeginSupportedIdentityImportUnderLease(
                        storeRoot, files) || !TryCanBeginSupportedReplicaImportUnderLease(
                        storeRoot, files)))
                {
                    failure = CheckpointReplicaInstallFailure.Conflict;
                    return false;
                }
                string journalPath = replicaJournalPath;
                Guid stageId = Guid.NewGuid();
                CheckpointReplicaInstallJournal journal;
                bool journalCreated;
                if (identitySupport == null)
                    journalCreated = CheckpointReplicaInstallJournal.TryCreate(
                        storeId, Guid.NewGuid(), stageId, incoming.Reference,
                        expectedPriorHead, witness, catchUpEvidence,
                        (CheckpointCampaignIdentitySupportStore.ExportedSupport)null,
                        out journal);
                else
                    journalCreated = CheckpointReplicaInstallJournal.TryCreateWithIdentitySupport(
                        storeId, Guid.NewGuid(), stageId, incoming.Reference,
                        expectedPriorHead, witness, catchUpEvidence, identitySupport,
                        out journal);
                if (!journalCreated ||
                    !CheckpointReplicaInstallJournalCodec.TryEncode(journal,
                        out byte[] journalBytes))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                if (journalFence != null)
                {
                    if (files.DirectoryExists(journalPath) || files.FileExists(journalPath) ||
                        !journalFence.TryPrepareJournalIntent(rootLease, lease, stageId))
                    {
                        failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                    if (!journalFence.TryBeginJournal())
                    {
                        journalFence.TryAbortJournalIntent(rootLease, lease, stageId);
                        failure = CheckpointReplicaInstallFailure.Conflict;
                        return false;
                    }
                    if (!WriteNewJournalAfterFence(files, journalPath, journalBytes) ||
                        !journalFence.TryMarkJournaled(rootLease, lease, stageId))
                    {
                        failure = CheckpointReplicaInstallFailure.StorageFailure;
                        return false;
                    }
                }
                else if (!WriteNew(files, journalPath, journalBytes))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                if (!TryCopyCandidateToStage(storeRoot, stageId, incoming, files))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                if (!TryCompleteJournalUnderLease(storeId, storeRoot, journal,
                        files, out receipt, out failure)) return false;
                if (journalFence != null &&
                    !journalFence.TryMarkInstalled(rootLease, lease, receipt))
                {
                    receipt = null;
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                return true;
            }
            }
        }

        internal static bool TryRecoverPassiveInstall(string root, Guid storeId,
            Guid campaignId, out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryRecoverPassiveInstall(root, storeId, campaignId,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipt, out failure);

        internal static bool TryRecoverPassiveInstall(string root, Guid storeId,
            Guid campaignId, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.InvalidRoot;
            if (storeId == Guid.Empty || campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string managedRoot)) return false;
            if (!CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease rootLease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (rootLease)
            {
            if (ActiveCampaignSelectionStore.HasActiveSelectionJournal(managedRoot,
                    campaignId, files))
            {
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
            if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                    managedRoot, campaignId, files))
            {
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
            if (!TryResolveStoreRoot(root, storeId, files, false, out string storeRoot))
                return false;
            if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (lease) return TryRecoverUnderLease(storeId, storeRoot, campaignId,
                files, out receipt, out failure);
            }
        }

        internal static bool TryReadInstalledReceipt(string root, Guid storeId,
            CampaignRevisionReference reference, out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryReadInstalledReceipt(root, storeId, reference,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out receipt, out failure);

        internal static bool TryReadInstalledReceipt(string root, Guid storeId,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.InvalidCandidate;
            if (storeId == Guid.Empty || reference == null || files == null ||
                !TryResolveStoreRoot(root, storeId, files, false, out string storeRoot)) return false;
            if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (lease) return TryReopenReceiptUnderLease(storeId, storeRoot,
                reference, files, out receipt, out failure);
        }

        internal static bool TryReadInstalledReceiptReadOnly(string root, Guid storeId,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.InvalidCandidate;
            if (storeId == Guid.Empty || reference == null || files == null ||
                !TryResolveStoreRoot(root, storeId, files, false, out string storeRoot)) return false;
            if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            using (lease) return TryReopenReceiptReadOnlyUnderLease(storeId, storeRoot,
                reference, files, out receipt, out failure);
        }

        internal static string StoreRootPath(string rootPath, Guid storeId)
            => Path.Combine(Path.Combine(rootPath, ManagedDirectoryName), storeId.ToString("N"));

        internal static bool TryGetManagedCatalogRootForStoreRoot(string storeRoot,
            out string managedRoot)
            => TryGetManagedCatalogRootForStoreRoot(storeRoot, out managedRoot, out _);

        internal static bool TryGetManagedCatalogRootForStoreRoot(string storeRoot,
            out string managedRoot, out Guid storeId)
        {
            managedRoot = null;
            storeId = Guid.Empty;
            try
            {
                if (string.IsNullOrEmpty(storeRoot)) return false;
                var store = new DirectoryInfo(Path.GetFullPath(storeRoot));
                DirectoryInfo stores = store.Parent;
                DirectoryInfo root = stores == null ? null : stores.Parent;
                if (root == null || !string.Equals(stores.Name, ManagedDirectoryName,
                        StringComparison.Ordinal) ||
                    !Guid.TryParseExact(store.Name, "N", out Guid parsedStoreId) ||
                    parsedStoreId == Guid.Empty ||
                    !string.Equals(Path.GetFullPath(StoreRootPath(root.FullName, parsedStoreId)),
                        store.FullName, StringComparison.Ordinal)) return false;
                managedRoot = root.FullName;
                storeId = parsedStoreId;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static string InstallRecordPath(string storeRoot,
            CampaignRevisionReference reference)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot, InstallRecordsDirectoryName),
                reference.CampaignId.ToString("N")), reference.Revision.ToString("D20",
                CultureInfo.InvariantCulture) + "-" + reference.ManifestHashText + ".record");

        private static bool TryCheckStoreBudget(string rootPath, Guid targetStoreId,
            Guid campaignId, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallFailure failure)
        {
            failure = CheckpointReplicaInstallFailure.Ambiguous;
            if (rootPath == null || targetStoreId == Guid.Empty || campaignId == Guid.Empty ||
                files == null) return false;
            string storesPath = Path.Combine(rootPath, ManagedDirectoryName);
            if (files.FileExists(storesPath)) return false;
            if (!files.DirectoryExists(storesPath))
            {
                failure = CheckpointReplicaInstallFailure.None;
                return true;
            }
            try
            {
                FileAttributes storeAttributes = File.GetAttributes(storesPath);
                if ((storeAttributes & FileAttributes.Directory) == 0 ||
                    (storeAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(storesPath)) return false;
                int inspected = 0;
                int campaignStores = 0;
                bool targetStoreAlreadyContainsCampaign = false;
                bool targetStoreDirectoryPresent = false;
                using (IEnumerator<string> entries = Directory.EnumerateDirectories(
                           storesPath).GetEnumerator())
                {
                    while (entries.MoveNext())
                    {
                        if (++inspected > MaximumStoreDirectoriesToInspect) return false;
                        string path = entries.Current;
                        string name = Path.GetFileName(path);
                        if (!Guid.TryParseExact(name, "N", out Guid storeId) ||
                            !string.Equals(storeId.ToString("N"), name,
                                StringComparison.Ordinal)) return false;
                        FileAttributes attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.Directory) == 0 ||
                            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                            !CheckpointPublicationDurability.ValidateExistingDirectory(path)) return false;
                        if (storeId == targetStoreId) targetStoreDirectoryPresent = true;
                        string journal = JournalPath(path);
                        if (files.DirectoryExists(journal)) return false;
                        if (files.FileExists(journal) && storeId != targetStoreId)
                            return false;
                        string head = CheckpointPublicationStore.HeadPath(path, campaignId);
                        string installEvidence = Path.Combine(Path.Combine(path,
                            InstallRecordsDirectoryName), campaignId.ToString("N"));
                        bool hasHead = files.FileExists(head) || files.DirectoryExists(head);
                        bool hasInstallEvidence = files.DirectoryExists(installEvidence) ||
                            files.FileExists(installEvidence);
                        if (!hasHead && !hasInstallEvidence) continue;
                        campaignStores++;
                        if (storeId == targetStoreId)
                            targetStoreAlreadyContainsCampaign = true;
                        if (files.DirectoryExists(head) || files.FileExists(head) &&
                            CheckpointPublicationStore.ReadHead(head, files, out _) == null)
                            return false;
                    }
                }
                if (!targetStoreDirectoryPresent &&
                    inspected >= MaximumStoreDirectoriesToInspect)
                {
                    failure = CheckpointReplicaInstallFailure.CapacityExceeded;
                    return false;
                }
                if (campaignStores >= MaximumStoresPerCampaign &&
                    !targetStoreAlreadyContainsCampaign)
                {
                    failure = CheckpointReplicaInstallFailure.CapacityExceeded;
                    return false;
                }
                failure = CheckpointReplicaInstallFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
        }

        private static bool TryRecoverUnderLease(Guid storeId, string storeRoot,
            Guid campaignId, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.Ambiguous;
            string journalPath = JournalPath(storeRoot);
            if (files.DirectoryExists(journalPath)) return false;
            if (!files.FileExists(journalPath))
            {
                if (!TryReestablishRetiredDispositionUnderLease(storeId,
                        storeRoot, campaignId, files))
                {
                    failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                string retiredPath = RetiredJournalPath(storeRoot);
                if (files.DirectoryExists(retiredPath)) return false;
                if (files.FileExists(retiredPath))
                {
                    if (!TryReadBounded(files, retiredPath,
                            CheckpointReplicaInstallJournalCodecMaximumBytes,
                            out byte[] retiredBytes) ||
                        !CheckpointReplicaInstallJournalCodec.TryDecode(retiredBytes,
                            out CheckpointReplicaInstallJournal retiredJournal, out _) ||
                        retiredJournal.StoreId != storeId ||
                        retiredJournal.Reference.CampaignId != campaignId ||
                        !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                            retiredPath, retiredBytes,
                            CheckpointReplicaInstallJournalCodecMaximumBytes))
                    {
                        failure = CheckpointReplicaInstallFailure.Ambiguous;
                        return false;
                    }
                    CampaignRevisionReference retiredHead = CheckpointPublicationStore.ReadHead(
                        CheckpointPublicationStore.HeadPath(storeRoot, campaignId), files,
                        out bool retiredHeadPresent);
                    if (retiredHeadPresent && retiredHead != null &&
                        retiredHead.Equals(retiredJournal.Reference))
                        return TryReopenReceiptUnderLease(storeId, storeRoot,
                            retiredJournal.Reference, files, out receipt, out failure);
                    if (retiredHeadPresent && retiredHead != null &&
                        CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                            retiredHead, files, out CheckpointCommittedSnapshot localHead, out _))
                    {
                        localHead.Dispose();
                        failure = CheckpointReplicaInstallFailure.AlreadyCommittedLocally;
                    }
                    else failure = CheckpointReplicaInstallFailure.Ambiguous;
                    return false;
                }
                string headPath = CheckpointPublicationStore.HeadPath(storeRoot, campaignId);
                CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool present);
                if (!present || head == null)
                {
                    failure = CheckpointReplicaInstallFailure.InvalidCandidate;
                    return false;
                }
                if (TryReopenReceiptUnderLease(storeId, storeRoot, head,
                        files, out receipt, out failure)) return true;
                receipt = null;
                string recordPath = InstallRecordPath(storeRoot, head);
                if (!files.FileExists(recordPath) && !files.DirectoryExists(recordPath) &&
                    CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot, head,
                        files, out CheckpointCommittedSnapshot localCommit, out _))
                {
                    localCommit.Dispose();
                    failure = CheckpointReplicaInstallFailure.AlreadyCommittedLocally;
                }
                return false;
            }
            if (!TryReadBounded(files, journalPath, CheckpointReplicaInstallJournalCodecMaximumBytes,
                    out byte[] journalPayload) ||
                !CheckpointReplicaInstallJournalCodec.TryDecode(journalPayload,
                    out CheckpointReplicaInstallJournal journal, out _) ||
                journal.StoreId != storeId || journal.Reference.CampaignId != campaignId)
                return false;
            if (!TryReestablishRetiredDispositionForOwnedJournalUnderLease(storeId,
                    storeRoot, journal, files)) return false;

            string headFile = CheckpointPublicationStore.HeadPath(storeRoot, campaignId);
            CampaignRevisionReference current = CheckpointPublicationStore.ReadHead(
                headFile, files, out bool headPresent);
            if (headPresent && (current == null ||
                !current.Equals(journal.Reference) &&
                (journal.ExpectedPriorHead == null || !current.Equals(journal.ExpectedPriorHead))) ||
                !headPresent && journal.ExpectedPriorHead != null) return false;
            string publicationJournal = CheckpointPublicationStore.JournalPath(storeRoot,
                campaignId);
            if (files.DirectoryExists(publicationJournal) ||
                files.FileExists(publicationJournal)) return false;
            if (!EnsureStoreDirectories(storeRoot, files))
            {
                failure = CheckpointReplicaInstallFailure.StorageFailure;
                return false;
            }
            if (!TryCompleteJournalUnderLease(storeId, storeRoot, journal,
                    files, out receipt, out failure)) return false;
            return true;
        }

        internal static bool TryReestablishRetiredDispositionUnderLease(Guid storeId,
            string storeRoot, Guid campaignId, ICheckpointPublicationFiles files)
            => TryReestablishRetiredDispositionCoreUnderLease(storeId, storeRoot,
                campaignId, files, null, false);

        internal static bool TryReestablishRetiredDispositionForOwnedJournalUnderLease(
            Guid storeId, string storeRoot, CheckpointReplicaInstallJournal ownedJournal,
            ICheckpointPublicationFiles files)
        {
            if (ownedJournal == null || ownedJournal.StoreId != storeId ||
                ownedJournal.Reference == null) return false;
            return TryReestablishRetiredDispositionCoreUnderLease(storeId, storeRoot,
                ownedJournal.Reference.CampaignId, files, ownedJournal, true);
        }

        internal static bool TryReestablishRetiredDispositionForManagedStoreUnderLease(
            string storeRoot, Guid campaignId, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(storeRoot) || campaignId == Guid.Empty || files == null)
                return false;
            try
            {
                DirectoryInfo store = new DirectoryInfo(Path.GetFullPath(storeRoot));
                bool inManagedStoreDirectory = store.Parent != null &&
                    string.Equals(store.Parent.Name, ManagedDirectoryName,
                        StringComparison.Ordinal);
                if (!inManagedStoreDirectory) return true;
                return TryGetManagedCatalogRootForStoreRoot(storeRoot,
                        out _, out Guid storeId) &&
                    TryReestablishAnyRetiredDispositionUnderLease(storeId,
                        storeRoot, files);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Reestablishes the store's one terminal replica disposition without
        /// assuming that the operation currently being admitted targets the same
        /// campaign as the older completed install. A store can legitimately
        /// advance that campaign or publish a fork while retaining its original
        /// install receipt.
        /// </summary>
        internal static bool TryReestablishAnyRetiredDispositionUnderLease(Guid storeId,
            string storeRoot, ICheckpointPublicationFiles files)
        {
            if (storeId == Guid.Empty || string.IsNullOrEmpty(storeRoot) || files == null ||
                TryGetManagedCatalogRootForStoreRoot(storeRoot,
                    out _, out Guid pathStoreId) && pathStoreId != storeId) return false;
            try
            {
                string activePath = JournalPath(storeRoot);
                string retiredPath = RetiredJournalPath(storeRoot);
                if (files.DirectoryExists(activePath) || files.FileExists(activePath) ||
                    files.DirectoryExists(retiredPath)) return false;
                if (!files.FileExists(retiredPath))
                    return !files.FileExists(retiredPath) && !files.DirectoryExists(retiredPath) &&
                        !files.FileExists(activePath) && !files.DirectoryExists(activePath);

                if (!TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] terminalBytes) ||
                    !CheckpointReplicaInstallJournalCodec.TryDecode(terminalBytes,
                        out CheckpointReplicaInstallJournal retired, out _) ||
                    retired.StoreId != storeId || retired.Reference == null ||
                    !CheckpointReplicaInstallJournalCodec.TryEncode(retired,
                        out byte[] canonical) || !BytesEqual(terminalBytes, canonical))
                    return false;

                string recordPath = InstallRecordPath(storeRoot, retired.Reference);
                if (!TryReadBounded(files, recordPath,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                        out byte[] recordBytes))
                    return false;

                if (!TryValidateRetiredIdentityRecordClosure(storeRoot, storeId,
                        retired, files, recordBytes)) return false;

                string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                    retired.Reference.CampaignId);
                CampaignRevisionReference current = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool headPresent);
                if (!headPresent || current == null ||
                    current.CampaignId != retired.Reference.CampaignId ||
                    current.Revision < retired.Reference.Revision ||
                    current.Revision == retired.Reference.Revision &&
                        !current.Equals(retired.Reference)) return false;

                if (!CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        retiredPath, terminalBytes,
                        CheckpointReplicaInstallJournalCodecMaximumBytes) ||
                    !TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] reopenedTerminal) ||
                    !BytesEqual(terminalBytes, reopenedTerminal) ||
                    files.FileExists(activePath) || files.DirectoryExists(activePath))
                    return false;
                // Reaffirmation can invoke storage callbacks. Reopen the exact
                // install record and its support closure only after that final
                // durability callback, before admitting any reservation mutation.
                if (!TryValidateRetiredIdentityRecordClosure(storeRoot, storeId,
                        retired, files, recordBytes)) return false;
                CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool finalHeadPresent);
                return finalHeadPresent && finalHead != null &&
                    finalHead.CampaignId == retired.Reference.CampaignId &&
                    finalHead.Revision >= retired.Reference.Revision &&
                    (finalHead.Revision != retired.Reference.Revision ||
                        finalHead.Equals(retired.Reference)) &&
                    !files.FileExists(activePath) && !files.DirectoryExists(activePath) &&
                    !files.DirectoryExists(retiredPath) &&
                    TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] finalTerminal) &&
                    BytesEqual(terminalBytes, finalTerminal);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Verifies the exact existing replica terminal disposition without
        /// reaffirming it. Initialized interval freshness uses this only while
        /// the same catalog/store leases that were durably admitted are held.
        /// Ambiguous, malformed or missing closure evidence is refused.
        /// </summary>
        internal static bool TryVerifyAnyRetiredDispositionReadOnlyUnderLease(
            Guid storeId, string storeRoot, ICheckpointPublicationFiles files)
        {
            if (storeId == Guid.Empty || string.IsNullOrEmpty(storeRoot) || files == null ||
                TryGetManagedCatalogRootForStoreRoot(storeRoot,
                    out _, out Guid pathStoreId) && pathStoreId != storeId) return false;
            try
            {
                string activePath = JournalPath(storeRoot);
                string retiredPath = RetiredJournalPath(storeRoot);
                if (files.DirectoryExists(activePath) || files.FileExists(activePath) ||
                    files.DirectoryExists(retiredPath)) return false;
                if (!files.FileExists(retiredPath))
                    return !files.FileExists(retiredPath) && !files.DirectoryExists(retiredPath) &&
                        !files.FileExists(activePath) && !files.DirectoryExists(activePath);

                if (!TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] terminalBytes) ||
                    !CheckpointReplicaInstallJournalCodec.TryDecode(terminalBytes,
                        out CheckpointReplicaInstallJournal retired, out _) ||
                    retired.StoreId != storeId || retired.Reference == null ||
                    !CheckpointReplicaInstallJournalCodec.TryEncode(retired,
                        out byte[] canonical) || !BytesEqual(terminalBytes, canonical)) return false;

                string recordPath = InstallRecordPath(storeRoot, retired.Reference);
                if (!TryReadBounded(files, recordPath,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                        out byte[] recordBytes) ||
                    !TryValidateRetiredIdentityRecordClosure(storeRoot, storeId,
                        retired, files, recordBytes)) return false;

                string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                    retired.Reference.CampaignId);
                CampaignRevisionReference current = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool headPresent);
                if (!headPresent || current == null ||
                    current.CampaignId != retired.Reference.CampaignId ||
                    current.Revision < retired.Reference.Revision ||
                    current.Revision == retired.Reference.Revision &&
                        !current.Equals(retired.Reference) ||
                    files.FileExists(activePath) || files.DirectoryExists(activePath) ||
                    !TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] reopenedTerminal) || !BytesEqual(terminalBytes, reopenedTerminal) ||
                    !TryValidateRetiredIdentityRecordClosure(storeRoot, storeId,
                        retired, files, recordBytes)) return false;

                CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool finalHeadPresent);
                return finalHeadPresent && finalHead != null &&
                    finalHead.CampaignId == retired.Reference.CampaignId &&
                    finalHead.Revision >= retired.Reference.Revision &&
                    (finalHead.Revision != retired.Reference.Revision ||
                        finalHead.Equals(retired.Reference)) &&
                    !files.FileExists(activePath) && !files.DirectoryExists(activePath) &&
                    !files.DirectoryExists(retiredPath) &&
                    TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] finalTerminal) && BytesEqual(terminalBytes, finalTerminal);
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateRetiredIdentityRecordClosure(string storeRoot,
            Guid storeId, CheckpointReplicaInstallJournal retired,
            ICheckpointPublicationFiles files, byte[] exactRecordBytes)
        {
            if (retired == null || retired.Reference == null || exactRecordBytes == null ||
                !TryReadBounded(files, InstallRecordPath(storeRoot, retired.Reference),
                    CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                    out byte[] reopenedRecordBytes) ||
                !BytesEqual(exactRecordBytes, reopenedRecordBytes) ||
                !CheckpointReplicaInstallRecordCodec.TryDecode(reopenedRecordBytes,
                    out CheckpointReplicaInstallRecord record) ||
                record.StoreId != storeId || !record.Reference.Equals(retired.Reference))
                return false;

            byte[] journalSupport = retired.GetIdentitySupportBytes();
            byte[] recordSupportDigest = record.GetIdentitySupportDigest();
            if ((journalSupport == null) != (recordSupportDigest == null)) return false;
            if (journalSupport == null) return true;

            if (!CheckpointCampaignIdentitySupportCodec.TryDecode(journalSupport,
                    out CampaignRevisionReference supportReference, out Guid[] knownIds, out _) ||
                !supportReference.Equals(retired.Reference) ||
                !CheckpointCampaignIdentitySupportCodec.TryEncode(retired.Reference,
                    knownIds, out byte[] canonicalSupport) ||
                !BytesEqual(journalSupport, canonicalSupport) ||
                !BytesEqual(recordSupportDigest,
                    CheckpointCampaignIdentitySupportCodec.HashBytes(journalSupport)) ||
                !CheckpointPublicationReservationStore
                    .TryValidateCompleteIdentityForSupportUnderLease(storeRoot,
                        retired.Reference, knownIds, files)) return false;
            return true;
        }

        private static bool TryReestablishRetiredDispositionCoreUnderLease(Guid storeId,
            string storeRoot, Guid campaignId, ICheckpointPublicationFiles files,
            CheckpointReplicaInstallJournal ownedJournal, bool requireOwnedJournal)
        {
            if (storeId == Guid.Empty || string.IsNullOrEmpty(storeRoot) ||
                campaignId == Guid.Empty || files == null ||
                requireOwnedJournal != (ownedJournal != null)) return false;
            if (TryGetManagedCatalogRootForStoreRoot(storeRoot,
                    out _, out Guid pathStoreId) && pathStoreId != storeId) return false;
            try
            {
                string activePath = JournalPath(storeRoot);
                string retiredPath = RetiredJournalPath(storeRoot);
                if (!ReplicaJournalStateMatchesUnderLease(storeId, campaignId,
                        activePath, files, ownedJournal, requireOwnedJournal) ||
                    files.DirectoryExists(retiredPath)) return false;
                if (!files.FileExists(retiredPath))
                    return !files.FileExists(retiredPath) &&
                        !files.DirectoryExists(retiredPath) &&
                        ReplicaJournalStateMatchesUnderLease(storeId, campaignId,
                            activePath, files, ownedJournal, requireOwnedJournal);
                if (!TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] terminalBytes) ||
                    !CheckpointReplicaInstallJournalCodec.TryDecode(terminalBytes,
                        out CheckpointReplicaInstallJournal retired, out _) ||
                    retired.StoreId != storeId || retired.Reference == null ||
                    retired.Reference.CampaignId != campaignId ||
                    !CheckpointReplicaInstallJournalCodec.TryEncode(retired,
                        out byte[] canonicalTerminal) ||
                    !BytesEqual(terminalBytes, canonicalTerminal) ||
                    !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        retiredPath, terminalBytes,
                        CheckpointReplicaInstallJournalCodecMaximumBytes) ||
                    !TryReadBounded(files, retiredPath,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out byte[] reopenedTerminal) ||
                    !BytesEqual(terminalBytes, reopenedTerminal) ||
                    !ReplicaJournalStateMatchesUnderLease(storeId, campaignId,
                        activePath, files, ownedJournal, requireOwnedJournal)) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool ReplicaJournalStateMatchesUnderLease(Guid storeId,
            Guid campaignId, string activePath, ICheckpointPublicationFiles files,
            CheckpointReplicaInstallJournal ownedJournal, bool requireOwnedJournal)
        {
            if (files == null || string.IsNullOrEmpty(activePath) ||
                files.DirectoryExists(activePath)) return false;
            bool activePresent = files.FileExists(activePath);
            if (!activePresent) return !requireOwnedJournal && ownedJournal == null;
            if (!requireOwnedJournal || ownedJournal == null ||
                ownedJournal.StoreId != storeId || ownedJournal.Reference == null ||
                ownedJournal.Reference.CampaignId != campaignId ||
                !CheckpointReplicaInstallJournalCodec.TryEncode(ownedJournal,
                    out byte[] expectedBytes) ||
                !TryReadBounded(files, activePath,
                    CheckpointReplicaInstallJournalCodecMaximumBytes,
                    out byte[] actualBytes) ||
                !CheckpointReplicaInstallJournalCodec.TryDecode(actualBytes,
                    out CheckpointReplicaInstallJournal actual, out _) ||
                actual.StoreId != storeId || actual.Reference == null ||
                actual.Reference.CampaignId != campaignId ||
                !CheckpointReplicaInstallJournalCodec.TryEncode(actual,
                    out byte[] canonicalActual) ||
                !BytesEqual(actualBytes, canonicalActual) ||
                !BytesEqual(actualBytes, expectedBytes)) return false;
            return true;
        }

        private static bool TryCompleteJournalUnderLease(Guid storeId, string storeRoot,
            CheckpointReplicaInstallJournal journal, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.Ambiguous;
            if (journal == null || journal.StoreId != storeId ||
                !TryValidateOwnedJournalHeadDispositionUnderLease(storeId,
                    storeRoot, journal, files) ||
                !TryReestablishRetiredDispositionForOwnedJournalUnderLease(storeId,
                    storeRoot, journal, files)) return false;
            CampaignRevisionReference reference = journal.Reference;
            string committedPath = CheckpointPublicationStore.CommittedPath(storeRoot, reference);
            string stagedPath = CheckpointStagingStore.StagePath(storeRoot, journal.StageId);
            if (files.DirectoryExists(committedPath) || files.DirectoryExists(stagedPath)) return false;
            bool committedWasPresent = files.FileExists(committedPath);
            if (!committedWasPresent)
            {
                if (!files.FileExists(stagedPath) ||
                    !CheckpointStagingStore.TryRecover(storeRoot, journal.StageId,
                        reference, new StagingFiles(files), out CheckpointStagedCandidate staged,
                        out _) || staged == null) return false;
                // The verified candidate owns an open handle to stagedPath. Close
                // it before the rename: Windows read handles intentionally deny
                // delete/rename sharing, so retaining this pin through Move makes
                // a valid recovery self-conflict.
                if (!DisposeCandidate(staged))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                if (!EnsureDirectory(files, Path.GetDirectoryName(committedPath)))
                {
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
                // A reported rename/barrier error is uncertain even if the
                // destination is readable. Leave the journal for a later pass
                // to reopen and durably reaffirm the exact canonical name.
                try { files.Move(stagedPath, committedPath); }
                catch (Exception) { return false; }
            }

            // If the canonical name predates this attempt, first verify and
            // durably reaffirm it with no caller-owned container pin outstanding.
            // Then reopen the exact result for the witness and index checks below.
            if (committedWasPresent &&
                !CheckpointPublicationStore.TryReaffirmVerifiedCommittedUnderLease(
                    files, committedPath, journal.StageId, reference)) return false;
            if (!TryOpenVerifiedContainer(files, committedPath, reference,
                    out CheckpointStagedCandidate verified) || verified == null) return false;
            using (verified)
            {
                byte[] witnessBytes = journal.GetWitnessBytes();
                if (!CheckpointTransitionWitnessCodec.TryDecode(witnessBytes,
                        out CheckpointTransitionWitness witness, out _) ||
                    !witness.ChildReference.Equals(reference) ||
                    !witness.MatchesChild(verified.Manifest) ||
                    !TryValidateJournalTransitionUnderLease(storeId, storeRoot,
                        journal, verified.Manifest, witness, files,
                        out CheckpointHistoryNodeRecord[] catchUpNodes) ||
                    !CheckpointTransitionWitnessStore.TryPersistVerifiedUnderLease(
                        storeRoot, verified.Manifest, witness.ParentManifest, files,
                        out CheckpointTransitionWitness persistedWitness, out _) ||
                    !BytesEqual(witnessBytes, EncodeWitness(persistedWitness)) ||
                    !CheckpointRevisionIndexStore.TryPersistVerifiedUnderLease(storeRoot,
                        verified, files, out _, out _) ||
                    !TryPersistHistoryCustody(storeRoot, verified.Manifest,
                        witness.ParentManifest, catchUpNodes, files, out _))
                    return false;

                if (!TryApplyJournalIdentitySupportUnderLease(storeRoot, journal, files))
                    return false;
                if (!TryBuildAndPersistRecord(storeId, storeRoot, verified,
                        persistedWitness, journal, files, out _))
                    return false;
                string headPath = CheckpointPublicationStore.HeadPath(storeRoot, reference.CampaignId);
                CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool present);
                bool headReady;
                if (present && head != null && head.Equals(reference))
                    headReady = CheckpointPublicationStore.TryReaffirmHead(files,
                        headPath, reference);
                else if (journal.ExpectedPriorHead == null)
                    headReady = !present && head == null &&
                        CheckpointPublicationStore.TryAdvanceHead(files, headPath,
                            null, reference);
                else
                    headReady = present && head != null &&
                        head.Equals(journal.ExpectedPriorHead) &&
                        CheckpointPublicationStore.TryAdvanceHead(files, headPath,
                            journal.ExpectedPriorHead, reference);
                if (!headReady) return false;
            }
            // The full-container candidate above is disposed before receipt
            // reopen performs its own canonical reaffirmation and full re-read.
            if (!TryReopenReceiptForOwnedJournalUnderLease(storeId, storeRoot,
                    reference, journal, files, out receipt, out failure)) return false;
            if (!CheckpointReplicaInstallJournalCodec.TryEncode(journal,
                    out byte[] journalBytes) ||
                    !CheckpointPublicationStore.TryRetireExactJournalUnderLease(files,
                        JournalPath(storeRoot), RetiredJournalPath(storeRoot), journalBytes,
                        CheckpointReplicaInstallJournalCodecMaximumBytes))
                {
                    receipt = null;
                    failure = CheckpointReplicaInstallFailure.StorageFailure;
                    return false;
                }
            return true;
        }

        private static bool TryValidateOwnedJournalHeadDispositionUnderLease(
            Guid storeId, string storeRoot, CheckpointReplicaInstallJournal journal,
            ICheckpointPublicationFiles files)
        {
            if (storeId == Guid.Empty || journal == null || files == null ||
                journal.StoreId != storeId || journal.Reference == null ||
                journal.Reference.CampaignId == Guid.Empty) return false;
            string publicationJournal = CheckpointPublicationStore.JournalPath(
                storeRoot, journal.Reference.CampaignId);
            if (files.FileExists(publicationJournal) ||
                files.DirectoryExists(publicationJournal)) return false;

            string headPath = CheckpointPublicationStore.HeadPath(
                storeRoot, journal.Reference.CampaignId);
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                headPath, files, out bool headPresent);
            if (headPresent && head == null) return false;
            if (!headPresent) return journal.ExpectedPriorHead == null;
            return head.Equals(journal.Reference) ||
                journal.ExpectedPriorHead != null && head.Equals(journal.ExpectedPriorHead);
        }

        private static bool TryApplyJournalIdentitySupportUnderLease(string storeRoot,
            CheckpointReplicaInstallJournal journal, ICheckpointPublicationFiles files)
        {
            byte[] supportBytes = journal?.GetIdentitySupportBytes();
            if (supportBytes == null) return true;
            if (!CheckpointCampaignIdentitySupportCodec.TryDecode(supportBytes,
                    out CampaignRevisionReference reference, out Guid[] ids, out _) ||
                journal.Reference == null || !reference.Equals(journal.Reference)) return false;
            if (journal.ExpectedPriorHead == null)
                return CheckpointPublicationReservationStore.TryInstallCompleteIdentityFromSupportUnderLease(
                    storeRoot, reference, supportBytes, files);
            return CheckpointPublicationReservationStore.TryReadCompleteCampaignIdentityForSupportUnderLease(
                    storeRoot, journal.ExpectedPriorHead, files, out Guid[] currentIds) &&
                SameCampaignIds(ids, currentIds);
        }

        internal static bool TryCanBeginSupportedReplicaImportUnderLease(string storeRoot,
            ICheckpointPublicationFiles files)
        {
            try
            {
                if (files == null || string.IsNullOrEmpty(storeRoot)) return false;
                string[] entries = Directory.GetFileSystemEntries(storeRoot);
                for (int index = 0; index < entries.Length; index++)
                {
                    string path = entries[index];
                    string name = Path.GetFileName(path);
                    if (IsExpectedStoreDirectoryMarker(storeRoot, path)) continue;
                    if (string.Equals(name, CheckpointPublicationLease.LockFileName,
                            StringComparison.Ordinal))
                    {
                        if (files.DirectoryExists(path)) return false;
                        continue;
                    }
                    if (string.Equals(name,
                            CheckpointPublicationReservationStore.ManagedDirectoryName,
                            StringComparison.Ordinal))
                    {
                        if (!files.DirectoryExists(path) || files.FileExists(path) ||
                            !CheckpointPublicationDurability.ValidateExistingDirectory(path))
                            return false;
                        continue;
                    }
                    if (string.Equals(name,
                            ActorOperationIntervalLifecycleStore.ManagedDirectoryName,
                            StringComparison.Ordinal))
                    {
                        if (!files.DirectoryExists(path) || files.FileExists(path) ||
                            !CheckpointPublicationDurability.ValidateExistingDirectory(path) ||
                            !ActorOperationIntervalLifecycleStore.TryValidateEnrollmentSeedInventory(
                                path, files)) return false;
                        continue;
                    }
                    bool expectedEmptyDirectory = string.Equals(name, "heads", StringComparison.Ordinal) ||
                        string.Equals(name, "committed", StringComparison.Ordinal) ||
                        string.Equals(name, "orphans", StringComparison.Ordinal) ||
                        string.Equals(name, CheckpointTransitionWitnessStore.ManagedDirectoryName,
                            StringComparison.Ordinal) ||
                        string.Equals(name, CheckpointRevisionIndexStore.ManagedDirectoryName,
                            StringComparison.Ordinal) ||
                        string.Equals(name, CheckpointHistoryStore.ManagedDirectoryName,
                            StringComparison.Ordinal) ||
                        string.Equals(name, InstallRecordsDirectoryName, StringComparison.Ordinal);
                    if (!expectedEmptyDirectory || !files.DirectoryExists(path) ||
                        files.FileExists(path) ||
                        !CheckpointPublicationDurability.ValidateExistingDirectory(path)) return false;
                    using (IEnumerator<string> children = Directory.EnumerateFileSystemEntries(
                               path).GetEnumerator())
                        if (children.MoveNext()) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsExpectedStoreDirectoryMarker(string storeRoot,
            string markerPath)
        {
            string[] expectedDirectories =
            {
                "heads",
                "committed",
                "orphans",
                CheckpointTransitionWitnessStore.ManagedDirectoryName,
                CheckpointRevisionIndexStore.ManagedDirectoryName,
                CheckpointHistoryStore.ManagedDirectoryName,
                CheckpointPublicationReservationStore.ManagedDirectoryName,
                InstallRecordsDirectoryName,
                ActorOperationIntervalLifecycleStore.ManagedDirectoryName
            };
            for (int index = 0; index < expectedDirectories.Length; index++)
                if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                        Path.Combine(storeRoot, expectedDirectories[index]), markerPath))
                    return true;
            return false;
        }

        private static bool SameCampaignIds(Guid[] left, Guid[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool TryOpenVerifiedPriorForTransition(Guid storeId,
            string storeRoot, CampaignRevisionReference expectedPriorHead,
            CampaignRevisionReference targetReference, ICheckpointPublicationFiles files,
            bool allowOwnReplicaJournal, out CheckpointStagedCandidate prior,
            out CheckpointReplicaInstallFailure failure)
        {
            prior = null;
            failure = CheckpointReplicaInstallFailure.Conflict;
            if (expectedPriorHead == null || targetReference == null || files == null ||
                expectedPriorHead.CampaignId != targetReference.CampaignId) return false;
            string selectionJournalRoot = storeRoot;
            if (ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                    selectionJournalRoot, expectedPriorHead.CampaignId, files))
                return false;
            string publicationJournal = CheckpointPublicationStore.JournalPath(storeRoot,
                expectedPriorHead.CampaignId);
            if (files.FileExists(publicationJournal) || files.DirectoryExists(publicationJournal))
                return false;

            string replicaJournal = JournalPath(storeRoot);
            byte[] exactOwnJournal = null;
            if (allowOwnReplicaJournal)
            {
                if (!TryReadBounded(files, replicaJournal,
                        CheckpointReplicaInstallJournalCodecMaximumBytes,
                        out exactOwnJournal) ||
                    !CheckpointReplicaInstallJournalCodec.TryDecode(exactOwnJournal,
                        out CheckpointReplicaInstallJournal ownJournal, out _) ||
                    ownJournal.StoreId != storeId ||
                    !ownJournal.Reference.Equals(targetReference) ||
                    ownJournal.ExpectedPriorHead == null ||
                    !ownJournal.ExpectedPriorHead.Equals(expectedPriorHead)) return false;
            }
            else if (files.FileExists(replicaJournal) || files.DirectoryExists(replicaJournal))
                return false;

            string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                expectedPriorHead.CampaignId);
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(headPath,
                files, out bool headPresent);
            if (!headPresent || head == null ||
                !head.Equals(expectedPriorHead) &&
                !(allowOwnReplicaJournal && head.Equals(targetReference))) return false;

            string priorPath = CheckpointPublicationStore.CommittedPath(storeRoot,
                expectedPriorHead);
            if (!CheckpointPublicationStore.TryReaffirmVerifiedCommittedUnderLease(files,
                    priorPath, Guid.Empty, expectedPriorHead) ||
                !TryOpenVerifiedContainer(files, priorPath, expectedPriorHead,
                    out prior) || prior == null)
            {
                failure = CheckpointReplicaInstallFailure.ContentMismatch;
                return false;
            }
            if (!CheckpointTransitionWitnessStore.TryOpenOrMigrateUnderLease(storeRoot,
                    prior.Manifest, expectedPriorHead, files,
                    out _, out _) ||
                !CheckpointRevisionIndexStore.TryPersistVerifiedUnderLease(storeRoot,
                    prior, files, out _, out _) ||
                prior.Manifest.HasHistory &&
                    !TryPersistHistoryCustody(storeRoot, prior.Manifest, null, null,
                        files, out _))
            {
                prior.Dispose();
                prior = null;
                failure = CheckpointReplicaInstallFailure.ContentMismatch;
                return false;
            }

            CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                headPath, files, out bool finalHeadPresent);
            bool journalStillExact = allowOwnReplicaJournal
                ? TryReadBounded(files, replicaJournal,
                    CheckpointReplicaInstallJournalCodecMaximumBytes,
                    out byte[] currentJournal) && BytesEqual(exactOwnJournal, currentJournal)
                : !files.FileExists(replicaJournal) && !files.DirectoryExists(replicaJournal);
            if (!finalHeadPresent || finalHead == null ||
                !finalHead.Equals(expectedPriorHead) &&
                !(allowOwnReplicaJournal && finalHead.Equals(targetReference)) ||
                !journalStillExact ||
                files.FileExists(publicationJournal) || files.DirectoryExists(publicationJournal) ||
                ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                    storeRoot, expectedPriorHead.CampaignId, files))
            {
                prior.Dispose();
                prior = null;
                failure = CheckpointReplicaInstallFailure.Ambiguous;
                return false;
            }
            failure = CheckpointReplicaInstallFailure.None;
            return true;
        }

        private static bool TryValidateCatchUpAgainstCurrentUnderLease(Guid storeId,
            string storeRoot, CampaignRevisionReference expectedPriorHead,
            CheckpointManifest targetManifest, CampaignRevisionReference targetReference,
            CheckpointTransitionWitness witness,
            CheckpointReplicaCatchUpEvidence catchUpEvidence,
            ICheckpointPublicationFiles files,
            bool allowOwnReplicaJournal,
            out CheckpointHistoryNodeRecord[] createdNodes,
            out CheckpointReplicaInstallFailure failure)
        {
            createdNodes = null;
            failure = CheckpointReplicaInstallFailure.Conflict;
            if (expectedPriorHead == null || targetManifest == null ||
                targetManifest.Lineage == null || targetReference == null || witness == null ||
                !witness.MatchesChild(targetManifest) ||
                !witness.ChildReference.Equals(targetReference) ||
                !CheckpointManifestCodec.TryGetReference(targetManifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !manifestReference.Equals(targetReference) ||
                targetManifest.Lineage.Kind != CampaignLineageKind.Continue ||
                targetReference.CampaignId != expectedPriorHead.CampaignId ||
                targetReference.Revision <= expectedPriorHead.Revision)
                return false;

            if (!TryOpenVerifiedPriorForTransition(storeId, storeRoot,
                    expectedPriorHead, targetReference, files, allowOwnReplicaJournal,
                    out CheckpointStagedCandidate prior, out failure) || prior == null)
                return false;
            using (prior)
            {
                CheckpointManifest priorManifest = prior.Manifest;
                if (witness.ParentReference == null ||
                    !witness.ParentReference.Equals(targetManifest.Lineage.Parent) ||
                    !CheckpointManifestCodec.TryGetReference(priorManifest,
                        out CampaignRevisionReference actualPrior, out _) ||
                    !actualPrior.Equals(expectedPriorHead)) return false;

                bool immediateParent = witness.ParentReference.Equals(expectedPriorHead) &&
                    expectedPriorHead.Revision != ulong.MaxValue &&
                    targetReference.Revision == expectedPriorHead.Revision + 1;
                if (immediateParent)
                {
                    if (priorManifest.HasHistory)
                    {
                        if (!targetManifest.HasHistory ||
                            priorManifest.HistoryStartRevision != targetManifest.HistoryStartRevision ||
                            !priorManifest.HistoryFrontier.TryAppend(expectedPriorHead,
                                out CheckpointHistoryFrontier expectedFrontier,
                                out createdNodes, out _) ||
                            !expectedFrontier.Equals(targetManifest.HistoryFrontier))
                        {
                            createdNodes = null;
                            return false;
                        }
                    }
                    else if (targetManifest.HasHistory &&
                        (targetManifest.HistoryStartRevision != targetReference.Revision ||
                        targetManifest.HistoryFrontier == null ||
                        targetManifest.HistoryFrontier.LeafCount != 0)) return false;
                    failure = CheckpointReplicaInstallFailure.None;
                    return true;
                }

                if (catchUpEvidence == null || !priorManifest.HasHistory ||
                    !targetManifest.HasHistory ||
                    !catchUpEvidence.TryVerify(priorManifest, targetManifest,
                        out createdNodes))
                {
                    createdNodes = null;
                    return false;
                }
                failure = CheckpointReplicaInstallFailure.None;
                return true;
            }
        }

        private static bool TryValidateJournalTransitionUnderLease(Guid storeId,
            string storeRoot, CheckpointReplicaInstallJournal journal,
            CheckpointManifest targetManifest, CheckpointTransitionWitness witness,
            ICheckpointPublicationFiles files,
            out CheckpointHistoryNodeRecord[] catchUpNodes)
        {
            catchUpNodes = null;
            if (journal == null || journal.Reference == null ||
                journal.ExpectedPriorHead == null)
                return journal != null && journal.ExpectedPriorHead == null &&
                    journal.GetCatchUpEvidenceBytes() == null;
            byte[] encoded = journal.GetCatchUpEvidenceBytes();
            CheckpointReplicaCatchUpEvidence evidence = null;
            if (encoded != null && !CheckpointReplicaCatchUpEvidence.TryDecode(encoded,
                    out evidence)) return false;
            return TryValidateCatchUpAgainstCurrentUnderLease(storeId, storeRoot,
                journal.ExpectedPriorHead, targetManifest, journal.Reference,
                witness, evidence, files, true, out catchUpNodes, out _);
        }

        private static bool TryPersistHistoryCustody(string storeRoot,
            CheckpointManifest manifest, CheckpointManifest exactImmediateParent,
            CheckpointHistoryNodeRecord[] catchUpNodes,
            ICheckpointPublicationFiles files,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.None;
            if (manifest == null || !manifest.HasHistory)
                return catchUpNodes == null || catchUpNodes.Length == 0;
            if (files is ICheckpointHistoryStoreFileOperationsProvider provider &&
                provider.HistoryStoreFileOperations != null)
            {
                if (!CheckpointHistoryStore.TryOpenForTesting(storeRoot,
                        provider.HistoryStoreFileOperations, out CheckpointHistoryStore testedHistory,
                        out failure)) return false;
                return TryPersistHistoryCustodyUnderLease(testedHistory, storeRoot, files, manifest,
                    exactImmediateParent, catchUpNodes, out failure);
            }
            if (!CheckpointHistoryStore.TryOpen(storeRoot,
                    out CheckpointHistoryStore history, out failure)) return false;
            return TryPersistHistoryCustodyUnderLease(history, storeRoot, files, manifest,
                exactImmediateParent, catchUpNodes, out failure);
        }

        private static bool TryPersistHistoryCustodyUnderLease(CheckpointHistoryStore history,
            string storeRoot, ICheckpointPublicationFiles files, CheckpointManifest manifest,
            CheckpointManifest exactImmediateParent,
            CheckpointHistoryNodeRecord[] catchUpNodes,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.None;
            if (catchUpNodes != null && catchUpNodes.Length > 0 &&
                !history.TryPersistAppendedNodesUnderLease(manifest.Lineage.CampaignId,
                    manifest.HistoryStartRevision, catchUpNodes, out failure)) return false;
            CheckpointManifest exactStartManifest = null;
            if (manifest.Lineage != null &&
                manifest.IsPlainHistory &&
                manifest.HistoryStartRevision == manifest.Lineage.Revision)
            {
                exactStartManifest = manifest;
            }
            else if (exactImmediateParent != null &&
                exactImmediateParent.IsPlainHistory &&
                exactImmediateParent.Lineage != null &&
                exactImmediateParent.Lineage.CampaignId == manifest.Lineage.CampaignId &&
                exactImmediateParent.Lineage.Revision == manifest.HistoryStartRevision &&
                exactImmediateParent.HistoryStartRevision == manifest.HistoryStartRevision &&
                manifest.Lineage.Kind == CampaignLineageKind.Continue &&
                manifest.Lineage.Parent != null &&
                CheckpointManifestCodec.TryGetReference(exactImmediateParent,
                    out CampaignRevisionReference parentReference, out _) &&
                manifest.Lineage.Parent.Equals(parentReference))
            {
                exactStartManifest = exactImmediateParent;
            }
            if (exactStartManifest != null)
            {
                if (!CheckpointManifestCodec.TryGetReference(exactStartManifest,
                        out CampaignRevisionReference exactStartReference, out _) ||
                    exactStartReference.CampaignId != manifest.Lineage.CampaignId ||
                    exactStartReference.Revision != manifest.HistoryStartRevision)
                {
                    failure = CheckpointHistoryStoreFailure.InvalidSegmentStart;
                    return false;
                }
                string exactStartPath = CheckpointPublicationStore.CommittedPath(storeRoot,
                    exactStartReference);
                bool startIsImportedChild = ReferenceEquals(exactStartManifest, manifest);
                bool exactStartIsDirectory = files.DirectoryExists(exactStartPath);
                bool exactStartPresent = files.FileExists(exactStartPath);
                if (exactStartIsDirectory || startIsImportedChild && !exactStartPresent)
                {
                    failure = CheckpointHistoryStoreFailure.InvalidSegmentStart;
                    return false;
                }

                // A latest-only import may carry S as witness metadata while
                // lacking S's committed container. That is not durable start
                // custody, so install the current head without seeding a locator.
                if (exactStartPresent)
                {
                    if (!TryOpenVerifiedContainer(files, exactStartPath,
                            exactStartReference, out CheckpointStagedCandidate verifiedStart) ||
                        verifiedStart == null)
                    {
                        failure = CheckpointHistoryStoreFailure.InvalidSegmentStart;
                        return false;
                    }
                    using (verifiedStart)
                    {
                        if (!verifiedStart.Manifest.IsPlainHistory ||
                            verifiedStart.Manifest.HistoryStartRevision != exactStartReference.Revision ||
                            !CheckpointManifestCodec.TryGetReference(verifiedStart.Manifest,
                                out CampaignRevisionReference verifiedStartReference, out _) ||
                            !verifiedStartReference.Equals(exactStartReference) ||
                            !history.TryPersistSegmentStartReferenceUnderLease(
                                exactStartReference.CampaignId, exactStartReference.Revision,
                                exactStartReference, out failure)) return false;
                    }
                }
            }
            return history.TryPersistFrontierPeaksUnderLease(manifest, out failure);
        }

        private static bool TryBuildAndPersistRecord(Guid storeId, string storeRoot,
            CheckpointStagedCandidate verified, CheckpointTransitionWitness witness,
            CheckpointReplicaInstallJournal journal,
            ICheckpointPublicationFiles files, out CheckpointReplicaInstallReceipt receipt)
        {
            receipt = null;
            string committedPath = CheckpointPublicationStore.CommittedPath(storeRoot,
                verified.Reference);
            string witnessPath = CheckpointTransitionWitnessStore.WitnessPath(storeRoot,
                verified.Reference);
            string indexPath = CheckpointRevisionIndexStore.GetPath(storeRoot,
                verified.Reference);
            if (!TryComputeFileDigest(files, committedPath,
                    CheckpointReplicaInstallRecordCodec.MaximumContainerBytes,
                    out long containerLength, out byte[] containerDigest) ||
                !TryComputeFileDigest(files, witnessPath,
                    CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                    out _, out byte[] witnessDigest) ||
                !TryComputeFileDigest(files, indexPath, CheckpointRevisionIndexStore.MaximumIndexBytesForReplica,
                    out _, out byte[] indexDigest)) return false;
            if (!BytesEqual(witnessDigest, Hash(EncodeWitness(witness)))) return false;
            byte[] identitySupportBytes = journal?.GetIdentitySupportBytes();
            byte[] identitySupportDigest = identitySupportBytes == null ? null
                : CheckpointCampaignIdentitySupportCodec.HashBytes(identitySupportBytes);
            Guid enrollmentSeedId = Guid.Empty;
            byte[] enrollmentSeedDigest = null;
            if (journal != null && journal.ExpectedPriorHead == null)
            {
                if (!CheckpointReplicaInstallJournalCodec.TryEncode(journal,
                        out byte[] sourceTransactionBytes) ||
                    !ActorOperationIntervalEnrollmentSeed.TryCreate(storeId,
                        verified.Reference, ActiveCampaignSelectionAnchorKind.ReplicaInstall,
                        ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall,
                        journal.OperationId, journal.StageId, sourceTransactionBytes,
                        out ActorOperationIntervalEnrollmentSeed enrollmentSeed) ||
                    !ActorOperationIntervalLifecycleStore.TryPersistOwnedSeed(files,
                        storeRoot, enrollmentSeed, out enrollmentSeedDigest)) return false;
                enrollmentSeedId = enrollmentSeed.SeedId;
            }
            else if (journal != null && journal.ExpectedPriorHead != null &&
                verified.Manifest.BootstrapPurpose?.Phase == CheckpointBootstrapPhase.EnrollmentComplete)
            {
                // The H2 receipt retains the H1 transaction's existing seed.
                // It does not mint another first-use identity. The exact H1
                // parent witness and manifest transition must still be present
                // while this install journal is owned.
                if (!TryOpenVerifiedPriorForTransition(storeId, storeRoot,
                        journal.ExpectedPriorHead, verified.Reference, files, true,
                        out CheckpointStagedCandidate parentCandidate, out _) || parentCandidate == null)
                    return false;
                using (parentCandidate)
                {
                    if (witness == null || !witness.MatchesChild(verified.Manifest) ||
                        witness.ParentReference == null ||
                        !witness.ParentReference.Equals(journal.ExpectedPriorHead) ||
                        !parentCandidate.Manifest.IsFreshEnrollmentBase ||
                        !parentCandidate.Reference.Equals(journal.ExpectedPriorHead) ||
                        verified.Manifest.Lineage?.Parent == null ||
                        !verified.Manifest.Lineage.Parent.Equals(journal.ExpectedPriorHead) ||
                        !CheckpointManifestSelection.TryValidateHistoryTransition(
                            verified.Manifest, parentCandidate.Manifest,
                            journal.ExpectedPriorHead, out _)) return false;
                }
                string parentRecordPath = InstallRecordPath(storeRoot,
                    journal.ExpectedPriorHead);
                if (!TryReadBounded(files, parentRecordPath,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                        out byte[] parentRecordBytes) ||
                    !CheckpointReplicaInstallRecordCodec.TryDecode(parentRecordBytes,
                        out CheckpointReplicaInstallRecord parentRecord) ||
                    parentRecord.StoreId != storeId ||
                    !parentRecord.Reference.Equals(journal.ExpectedPriorHead) ||
                    parentRecord.EnrollmentSeedId == Guid.Empty ||
                    !ActorOperationIntervalLifecycleStore.TryReadSeed(files, storeRoot,
                        journal.ExpectedPriorHead.CampaignId,
                        parentRecord.EnrollmentSeedId,
                        parentRecord.GetEnrollmentSeedDigest(),
                        out ActorOperationIntervalEnrollmentSeed parentSeed) ||
                    parentSeed.SourceKind != ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall ||
                    parentSeed.StoreId != storeId ||
                    !parentSeed.Reference.Equals(journal.ExpectedPriorHead)) return false;
                enrollmentSeedId = parentSeed.SeedId;
                enrollmentSeedDigest = parentRecord.GetEnrollmentSeedDigest();
            }
            var record = new CheckpointReplicaInstallRecord(storeId, verified.Reference,
                containerLength, containerDigest, witnessDigest, indexDigest,
                identitySupportDigest, enrollmentSeedId, enrollmentSeedDigest);
            if (!CheckpointReplicaInstallRecordCodec.TryEncode(record, out byte[] bytes)) return false;
            string path = InstallRecordPath(storeRoot, verified.Reference);
            if (!EnsureDirectory(files, Path.GetDirectoryName(path)) || !InstallImmutable(files, path, bytes) ||
                !TryReadBounded(files, path, CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                    out byte[] installed) || !CheckpointReplicaInstallRecordCodec.TryDecode(installed,
                    out CheckpointReplicaInstallRecord reopened) || !RecordEqual(record, reopened) ||
                !BytesEqual(Hash(installed), Hash(bytes))) return false;
            byte[] digest = Hash(installed);
            receipt = new CheckpointReplicaInstallReceipt(storeId, reopened, digest);
            return true;
        }

        internal static bool TryReopenReceiptUnderLease(Guid storeId, string storeRoot,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryReopenReceiptCoreUnderLease(storeId, storeRoot, reference, files,
                null, true, RetiredDispositionCheck.ReestablishDurability,
                out receipt, out failure);

        /// <summary>
        /// Reopens exact installed evidence for selection/currentness checks without
        /// reaffirming or migrating the container, receipt, witness, index, or
        /// identity-support files. It requires existing canonical witness/index data;
        /// common retired-disposition validation may reaffirm only the exact terminal
        /// journal marker while preserving its store/head/support fences. This path is
        /// safe while callers retain a snapshot handle to the committed container;
        /// durable recovery keeps using the repair-capable receipt API above.
        /// </summary>
        internal static bool TryReopenReceiptReadOnlyUnderLease(Guid storeId,
            string storeRoot, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryReopenReceiptCoreUnderLease(storeId, storeRoot, reference, files,
                null, false, RetiredDispositionCheck.ReestablishDurability,
                out receipt, out failure);

        /// <summary>
        /// Reopens selected replica evidence under an already durably admitted
        /// concrete catalog/store lease. The caller rechecks the read-only retired
        /// disposition after callback-capable work; this path never repairs or
        /// reaffirms a file.
        /// </summary>
        internal static bool TryReopenReceiptForInitializedIntervalUnderLease(
            Guid storeId, string storeRoot, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryReopenReceiptCoreUnderLease(storeId, storeRoot, reference, files,
                null, false, RetiredDispositionCheck.ReadOnlyInitializedInterval,
                out receipt, out failure);

        private static bool TryReopenReceiptForOwnedJournalUnderLease(Guid storeId,
            string storeRoot, CampaignRevisionReference reference,
            CheckpointReplicaInstallJournal ownedJournal,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
            => TryReopenReceiptCoreUnderLease(storeId, storeRoot, reference, files,
                ownedJournal, true, RetiredDispositionCheck.ReestablishDurability,
                out receipt, out failure);

        private static bool TryReopenReceiptCoreUnderLease(Guid storeId, string storeRoot,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            CheckpointReplicaInstallJournal ownedJournal,
            bool allowSupportRepair, RetiredDispositionCheck dispositionCheck,
            out CheckpointReplicaInstallReceipt receipt,
            out CheckpointReplicaInstallFailure failure)
        {
            receipt = null;
            failure = CheckpointReplicaInstallFailure.ContentMismatch;
            bool dispositionValid;
            if (ownedJournal == null)
            {
                dispositionValid = dispositionCheck == RetiredDispositionCheck.ReadOnlyInitializedInterval
                    ? TryVerifyAnyRetiredDispositionReadOnlyUnderLease(storeId, storeRoot, files)
                    : TryReestablishRetiredDispositionUnderLease(storeId, storeRoot,
                        reference?.CampaignId ?? Guid.Empty, files);
            }
            else
            {
                dispositionValid = dispositionCheck == RetiredDispositionCheck.ReestablishDurability &&
                    TryReestablishRetiredDispositionForOwnedJournalUnderLease(storeId,
                        storeRoot, ownedJournal, files) && ownedJournal.Reference.Equals(reference);
            }
            if (!dispositionValid) return false;
            string path = InstallRecordPath(storeRoot, reference);
            if (!TryReadBounded(files, path, CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                    out byte[] bytes) || !CheckpointReplicaInstallRecordCodec.TryDecode(bytes,
                    out CheckpointReplicaInstallRecord record) || record.StoreId != storeId ||
                !record.Reference.Equals(reference) ||
                record.EnrollmentSeedId != Guid.Empty &&
                    !ActorOperationIntervalLifecycleStore.TryReadSeed(files, storeRoot,
                        reference.CampaignId, record.EnrollmentSeedId,
                        record.GetEnrollmentSeedDigest(), out ActorOperationIntervalEnrollmentSeed _)) return false;
            byte[] recordSupportDigest = record.GetIdentitySupportDigest();
            byte[] journalSupportBytes = ownedJournal?.GetIdentitySupportBytes();
            if (ownedJournal != null &&
                (recordSupportDigest == null != (journalSupportBytes == null) ||
                recordSupportDigest != null && !BytesEqual(recordSupportDigest,
                    CheckpointCampaignIdentitySupportCodec.HashBytes(journalSupportBytes))))
                return false;
            string committed = CheckpointPublicationStore.CommittedPath(storeRoot, reference);
            // Currentness callers can retain the canonical container for the
            // lifetime of an active world. Their read-only closure path must not
            // replace that file while its Windows read handle denies deletion.
            if (allowSupportRepair &&
                    !CheckpointPublicationStore.TryReaffirmVerifiedCommittedUnderLease(files,
                        committed, Guid.Empty, reference) ||
                !TryOpenVerifiedContainer(files, committed, reference,
                    out CheckpointStagedCandidate verified) || verified == null) return false;
            using (verified)
            {
                CheckpointTransitionWitness witness;
                bool witnessValid = allowSupportRepair
                    ? CheckpointTransitionWitnessStore.TryOpenOrMigrateUnderLease(storeRoot,
                        verified.Manifest, reference, files,
                        out witness, out _)
                    : CheckpointTransitionWitnessStore.TryOpenExactUnderLease(storeRoot,
                        verified.Manifest, reference, files,
                        out witness);
                bool indexValid = allowSupportRepair
                    ? CheckpointRevisionIndexStore.TryPersistVerifiedUnderLease(storeRoot,
                        verified, files, out _, out _)
                    : CheckpointRevisionIndexStore.TryOpenExactVerifiedUnderLease(storeRoot,
                        verified, files, out _);
                if (!witnessValid ||
                    !BytesEqual(Hash(EncodeWitness(witness)), record.GetWitnessDigest()) ||
                    !indexValid) return false;
                if (recordSupportDigest != null)
                {
                    if (!CheckpointPublicationReservationStore.TryReadCompleteCampaignIdentityForSupportUnderLease(
                            storeRoot, reference, files, out Guid[] knownIds) ||
                        !CheckpointCampaignIdentitySupportCodec.TryEncode(reference,
                            knownIds, out byte[] identityFrame) ||
                        !BytesEqual(recordSupportDigest,
                            CheckpointCampaignIdentitySupportCodec.HashBytes(identityFrame))) return false;
                }
            }
            if (!TryComputeFileDigest(files, committed,
                    CheckpointReplicaInstallRecordCodec.MaximumContainerBytes,
                    out long length, out byte[] containerDigest) || length != record.ContainerLength ||
                !BytesEqual(containerDigest, record.GetContainerDigest()) ||
                !TryComputeFileDigest(files, CheckpointTransitionWitnessStore.WitnessPath(storeRoot,
                    reference), CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                    out _, out byte[] witnessDigest) ||
                !BytesEqual(witnessDigest, record.GetWitnessDigest()) ||
                !TryComputeFileDigest(files, CheckpointRevisionIndexStore.GetPath(storeRoot,
                    reference), CheckpointRevisionIndexStore.MaximumIndexBytesForReplica,
                    out _, out byte[] indexDigest) || !BytesEqual(indexDigest, record.GetIndexDigest()))
                return false;
            if (allowSupportRepair)
            {
                if (!CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files, path,
                        bytes, CheckpointReplicaInstallRecordCodec.MaximumEncodedSize)) return false;
            }
            else if (!TryReadBounded(files, path,
                         CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                         out byte[] finalBytes) || !BytesEqual(bytes, finalBytes) ||
                     !CheckpointReplicaInstallRecordCodec.TryDecode(finalBytes,
                         out CheckpointReplicaInstallRecord finalRecord) ||
                     !RecordEqual(record, finalRecord)) return false;
            receipt = new CheckpointReplicaInstallReceipt(storeId, record, Hash(bytes));
            failure = CheckpointReplicaInstallFailure.None;
            return true;
        }

        private static bool TryCopyCandidateToStage(string storeRoot, Guid stageId,
            CheckpointStagedCandidate incoming, ICheckpointPublicationFiles files)
        {
            try
            {
                return CheckpointStagingStore.TryStage(storeRoot, stageId, incoming.Manifest,
                    component => incoming.OpenComponentRead(component), new StagingFiles(files),
                    out CheckpointStagedCandidate staged, out _) && staged != null &&
                    staged.Reference.Equals(incoming.Reference) && DisposeStage(staged);
            }
            catch (Exception) { return false; }
        }

        private static bool DisposeStage(CheckpointStagedCandidate staged)
        {
            try { staged.Dispose(); return true; }
            catch (Exception) { return false; }
        }

        private static bool DisposeCandidate(CheckpointStagedCandidate candidate)
        {
            if (candidate == null) return true;
            try { candidate.Dispose(); return true; }
            catch (Exception) { return false; }
        }

        private static bool TryOpenVerifiedContainer(ICheckpointPublicationFiles files,
            string path, CampaignRevisionReference reference,
            out CheckpointStagedCandidate verified)
        {
            verified = null;
            return !files.DirectoryExists(path) && files.FileExists(path) &&
                CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                    new StagingFiles(files), reference, out verified, out _) && verified != null;
        }

        private static bool TryResolveStoreRoot(string root, Guid storeId,
            ICheckpointPublicationFiles files, bool create,
            out string storeRoot)
        {
            storeRoot = null;
            if (storeId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string baseRoot)) return false;
            try
            {
                string stores = Path.Combine(baseRoot, ManagedDirectoryName);
                if (create && !EnsureDirectory(files, stores)) return false;
                if (!files.DirectoryExists(stores)) return false;
                string path = StoreRootPath(baseRoot, storeId);
                if (create && !EnsureDirectory(files, path)) return false;
                if (!files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(path)) return false;
                storeRoot = Path.GetFullPath(path);
                return true;
            }
            catch (Exception) { storeRoot = null; return false; }
        }

        private static bool EnsureStoreDirectories(string storeRoot,
            ICheckpointPublicationFiles files)
        {
            foreach (string directory in new[] { "heads", "committed", "orphans" })
                if (!EnsureDirectory(files, Path.Combine(storeRoot, directory))) return false;
            return true;
        }

        private static bool EnsureDirectory(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (!files.DirectoryExists(path))
                {
                    if (files.FileExists(path)) return false;
                    string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (string.IsNullOrEmpty(parent) || !files.DirectoryExists(parent) &&
                        !EnsureDirectory(files, parent)) return false;
                    files.CreateDirectory(path);
                }
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool WriteNew(ICheckpointPublicationFiles files, string path,
            byte[] payload)
        {
            if (files.FileExists(path) || files.DirectoryExists(path)) return false;
            try
            {
                using (Stream stream = files.CreateNew(path))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(payload, 0, payload.Length);
                    files.FlushToDisk(stream);
                }
                return TryReadBounded(files, path, payload.Length, out byte[] reopened) &&
                    BytesEqual(payload, reopened);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Opens the already preflighted journal path as the first operation after
        /// the received attempt's atomic cancellation gate. Any create/write/flush
        /// uncertainty is preserved for exact recovery and is never cleaned here.
        /// </summary>
        private static bool WriteNewJournalAfterFence(ICheckpointPublicationFiles files,
            string path, byte[] payload)
        {
            if (files == null || string.IsNullOrEmpty(path) || payload == null ||
                payload.Length == 0) return false;
            try
            {
                using (Stream stream = files.CreateNew(path))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(payload, 0, payload.Length);
                    files.FlushToDisk(stream);
                }
                return TryReadBounded(files, path, payload.Length,
                        out byte[] reopened) && BytesEqual(payload, reopened);
            }
            catch (Exception) { return false; }
        }

        private static bool InstallImmutable(ICheckpointPublicationFiles files,
            string path, byte[] payload)
        {
            if (files.DirectoryExists(path)) return false;
            if (files.FileExists(path))
                return TryReadBounded(files, path, payload.Length, out byte[] existing) &&
                    BytesEqual(payload, existing) &&
                    CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        path, payload, payload.Length);
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            if (!WriteNew(files, temporary, payload)) return false;
            try { files.Move(temporary, path); }
            catch (Exception) { return false; }
            return TryReadBounded(files, path, payload.Length, out byte[] installed) &&
                BytesEqual(payload, installed);
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximumBytes, out byte[] payload)
        {
            payload = null;
            if (files == null || string.IsNullOrEmpty(path) || maximumBytes <= 0) return false;
            try
            {
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var buffer = new byte[maximumBytes];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read < 0 || read > buffer.Length - offset) return false;
                        if (read == 0) break;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    if (offset != buffer.Length) Array.Resize(ref buffer, offset);
                    payload = buffer;
                    return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        private static bool TryComputeFileDigest(ICheckpointPublicationFiles files,
            string path, long maximumBytes, out long length, out byte[] digest)
        {
            length = 0;
            digest = null;
            if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (Stream stream = files.OpenRead(path))
                using (SHA256 algorithm = SHA256.Create())
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    byte[] buffer = new byte[BufferBytes];
                    while (true)
                    {
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read < 0 || read > buffer.Length) return false;
                        if (read == 0) break;
                        length = checked(length + read);
                        if (length > maximumBytes) return false;
                        algorithm.TransformBlock(buffer, 0, read, buffer, 0);
                    }
                    algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    digest = algorithm.Hash;
                    return length > 0 && digest != null && digest.Length == 32;
                }
            }
            catch (Exception) { length = 0; digest = null; return false; }
        }

        private static bool RecordEqual(CheckpointReplicaInstallRecord left,
            CheckpointReplicaInstallRecord right)
            => left != null && right != null && left.StoreId == right.StoreId &&
                left.Reference.Equals(right.Reference) && left.ContainerLength == right.ContainerLength &&
                BytesEqual(left.GetContainerDigest(), right.GetContainerDigest()) &&
                BytesEqual(left.GetWitnessDigest(), right.GetWitnessDigest()) &&
                BytesEqual(left.GetIndexDigest(), right.GetIndexDigest()) &&
                OptionalBytesEqual(left.GetIdentitySupportDigest(),
                    right.GetIdentitySupportDigest()) &&
                left.EnrollmentSeedId == right.EnrollmentSeedId &&
                OptionalBytesEqual(left.GetEnrollmentSeedDigest(), right.GetEnrollmentSeedDigest());

        private static bool OptionalBytesEqual(byte[] left, byte[] right)
            => left == null ? right == null : BytesEqual(left, right);

        internal static string JournalPath(string storeRoot) => Path.Combine(storeRoot, JournalFileName);
        internal static string RetiredJournalPath(string storeRoot)
            => Path.Combine(storeRoot, RetiredJournalFileName);
        internal static bool HasActiveInstallJournal(string storeRoot,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(storeRoot) || files == null) return true;
            string path = JournalPath(storeRoot);
            return files.FileExists(path) || files.DirectoryExists(path);
        }
        private static int CheckpointReplicaInstallJournalCodecMaximumBytes =>
            CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes;
        private static byte[] EncodeWitness(CheckpointTransitionWitness witness)
            => CheckpointTransitionWitnessCodec.TryEncode(witness, out byte[] bytes, out _) ? bytes : null;
        private static byte[] Hash(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }
        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private sealed class StagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal StagingFiles(ICheckpointPublicationFiles files) => this.files = files;
            public Stream CreateNew(string path) => files.CreateNew(path);
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream) => files.FlushToDisk(stream);
            public void MoveNoReplace(string source, string destination) => files.Move(source, destination);
        }
    }
}
