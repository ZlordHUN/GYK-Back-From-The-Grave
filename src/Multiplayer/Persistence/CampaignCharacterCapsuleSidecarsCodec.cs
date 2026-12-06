using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical versioned wire frames for passive capsule receipt and artifact
    /// projection sidecars. Each public decoder bounds and clones its input once,
    /// then checks, parses and canonical-compares that same frozen copy.
    /// </summary>
    public static class CampaignCharacterCapsuleSidecarsCodec
    {
        public const byte Version = 1;
        public const int ChecksumBytes = 32;
        public const int MaximumGrantReceiptsBytes = 4 + 1 + 8 + 8 + 2 +
            CampaignCharacterCapsuleGrantReceipts.MaximumReceipts * 72 + ChecksumBytes;
        public const int MaximumArtifactProjectionsBytes = 4 + 1 + 8 + 8 + 32 + 2 +
            CampaignCharacterArtifactProjectionSection.MaximumRows *
                (16 + 16 + 8 + 16 + 32 + 2 + ArtifactProjectionBinding.MaximumLocatorBytes) +
            ChecksumBytes;
        private static readonly byte[] GrantMagic =
            { (byte)'G', (byte)'K', (byte)'C', (byte)'R' };
        private static readonly byte[] ArtifactMagic =
            { (byte)'G', (byte)'K', (byte)'A', (byte)'P' };

        public static bool TryEncodeGrantReceipts(
            CampaignCharacterCapsuleGrantReceipts receipts, out byte[] bytes,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            bytes = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (receipts == null || receipts.ActorSteamId == 0UL ||
                receipts.CapsuleCharacterRevision == 0UL) return false;
            if (receipts.Count > CampaignCharacterCapsuleGrantReceipts.MaximumReceipts)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(GrantMagic);
                    writer.Write(Version);
                    writer.Write(receipts.ActorSteamId);
                    writer.Write(receipts.CapsuleCharacterRevision);
                    writer.Write((ushort)receipts.Count);
                    for (int i = 0; i < receipts.Count; i++)
                    {
                        CampaignCharacterCapsuleGrantReceipt receipt = receipts.GetReceipt(i);
                        if (receipt == null || receipt.ActorSteamId != receipts.ActorSteamId ||
                            receipt.ResultingCharacterRevision == 0UL ||
                            receipt.ResultingCharacterRevision > receipts.CapsuleCharacterRevision ||
                            receipt.OriginCampaignId == Guid.Empty || receipt.EventId == Guid.Empty ||
                            receipt.GetEventDigest().Length != ChecksumBytes)
                        {
                            failure = CampaignCharacterCapsuleSidecarFailure.RevisionMismatch;
                            return false;
                        }
                        if (i > 0 && CampaignCharacterCapsuleGrantReceipts.CompareReceipt(
                                receipts.GetReceipt(i - 1), receipt) >= 0)
                        {
                            failure = CampaignCharacterCapsuleSidecarFailure.NonCanonicalOrder;
                            return false;
                        }
                        DurableOperationEncoding.WriteGuid(writer, receipt.OriginCampaignId);
                        DurableOperationEncoding.WriteGuid(writer, receipt.EventId);
                        writer.Write(receipt.GetEventDigest());
                        writer.Write(receipt.ResultingCharacterRevision);
                    }
                    writer.Flush();
                    if (stream.Length > MaximumGrantReceiptsBytes - ChecksumBytes)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                        return false;
                    }
                    AppendChecksum(writer, stream);
                    bytes = stream.ToArray();
                }
                failure = CampaignCharacterCapsuleSidecarFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeGrantReceipts(byte[] bytes,
            out CampaignCharacterCapsuleGrantReceipts receipts,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            receipts = null;
            if (!TryFreezeAndOpen(bytes, 4 + 1 + 8 + 8 + 2 + ChecksumBytes,
                    MaximumGrantReceiptsBytes, out byte[] frozen,
                    out CampaignCharacterCapsuleSidecarFailure openFailure))
            {
                failure = openFailure;
                return false;
            }
            try
            {
                int bodyLength = frozen.Length - ChecksumBytes;
                using (var stream = new MemoryStream(frozen, 0, bodyLength, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    RequireMagic(reader, GrantMagic);
                    if (reader.ReadByte() != Version)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    ulong actor = reader.ReadUInt64();
                    ulong capsuleRevision = reader.ReadUInt64();
                    int count = reader.ReadUInt16();
                    if (count > CampaignCharacterCapsuleGrantReceipts.MaximumReceipts)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
                        return false;
                    }
                    long expectedLength = 4 + 1 + 8 + 8 + 2 + (long)count * 72;
                    if (stream.Length != expectedLength)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    var rows = new CampaignCharacterCapsuleGrantReceipt[count];
                    for (int i = 0; i < rows.Length; i++)
                    {
                        Guid origin = DurableOperationEncoding.ReadGuid(reader);
                        Guid eventId = DurableOperationEncoding.ReadGuid(reader);
                        byte[] digest = ReadExact(reader, ChecksumBytes);
                        ulong resultingRevision = reader.ReadUInt64();
                        if (!CampaignCharacterCapsuleGrantReceipt.TryCreate(actor, origin,
                                eventId, digest, resultingRevision, out rows[i], out failure))
                            return false;
                    }
                    if (stream.Position != stream.Length)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    if (!CampaignCharacterCapsuleGrantReceipts.TryCreatePassive(actor,
                            capsuleRevision, rows, out receipts, out failure)) return false;
                }
                if (!TryEncodeGrantReceipts(receipts, out byte[] canonical, out failure) ||
                    !BytesEqual(frozen, canonical))
                {
                    receipts = null;
                    if (failure == CampaignCharacterCapsuleSidecarFailure.None)
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                    return false;
                }
                failure = CampaignCharacterCapsuleSidecarFailure.None;
                return true;
            }
            catch (Exception)
            {
                receipts = null;
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                return false;
            }
        }

        public static bool TryEncodeArtifactProjections(
            CampaignCharacterArtifactProjectionSection section, out byte[] bytes,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            bytes = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (section == null || section.OwnerSteamId == 0UL ||
                section.CharacterRevision == 0UL ||
                !ArtifactProjectionBinding.IsNonzeroDigest(section.GetProfileBodyDigest())) return false;
            if (section.Count > CampaignCharacterArtifactProjectionSection.MaximumRows)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ArtifactMagic);
                    writer.Write(Version);
                    writer.Write(section.OwnerSteamId);
                    writer.Write(section.CharacterRevision);
                    writer.Write(section.GetProfileBodyDigest());
                    writer.Write((ushort)section.Count);
                    for (int i = 0; i < section.Count; i++)
                    {
                        CampaignCharacterArtifactProjectionRow row = section.GetRow(i);
                        if (row == null || row.Key == null || row.CustodyRevision == 0UL ||
                            row.ProjectionId == Guid.Empty ||
                            !ArtifactProjectionBinding.IsNonzeroDigest(row.GetItemPayloadDigest()) ||
                            string.IsNullOrEmpty(row.ExactNodeLocator) ||
                            row.ExactNodeLocator.Length > ArtifactProjectionBinding.MaximumLocatorBytes)
                        {
                            failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
                            return false;
                        }
                        if (i > 0 && section.GetRow(i - 1).Key.CompareTo(row.Key) >= 0)
                        {
                            failure = CampaignCharacterCapsuleSidecarFailure.NonCanonicalOrder;
                            return false;
                        }
                        DurableOperationEncoding.WriteGuid(writer, row.Key.OriginCampaignId);
                        DurableOperationEncoding.WriteGuid(writer, row.Key.ArtifactId);
                        writer.Write(row.CustodyRevision);
                        DurableOperationEncoding.WriteGuid(writer, row.ProjectionId);
                        writer.Write(row.GetItemPayloadDigest());
                        DurableOperationEncoding.WriteAscii(writer, row.ExactNodeLocator);
                    }
                    writer.Flush();
                    if (stream.Length > MaximumArtifactProjectionsBytes - ChecksumBytes)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                        return false;
                    }
                    AppendChecksum(writer, stream);
                    bytes = stream.ToArray();
                }
                failure = CampaignCharacterCapsuleSidecarFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeArtifactProjections(byte[] bytes,
            out CampaignCharacterArtifactProjectionSection section,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            section = null;
            if (!TryFreezeAndOpen(bytes, 4 + 1 + 8 + 8 + 32 + 2 + ChecksumBytes,
                    MaximumArtifactProjectionsBytes, out byte[] frozen,
                    out CampaignCharacterCapsuleSidecarFailure openFailure))
            {
                failure = openFailure;
                return false;
            }
            try
            {
                int bodyLength = frozen.Length - ChecksumBytes;
                using (var stream = new MemoryStream(frozen, 0, bodyLength, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    RequireMagic(reader, ArtifactMagic);
                    if (reader.ReadByte() != Version)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    ulong owner = reader.ReadUInt64();
                    ulong characterRevision = reader.ReadUInt64();
                    byte[] profileBodyDigest = ReadExact(reader, DurableOperationCodec.DigestBytes);
                    int count = reader.ReadUInt16();
                    if (count > CampaignCharacterArtifactProjectionSection.MaximumRows)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.TooManyRecords;
                        return false;
                    }
                    if ((long)count * 90 > stream.Length - stream.Position)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    var rows = new CampaignCharacterArtifactProjectionRow[count];
                    for (int i = 0; i < rows.Length; i++)
                    {
                        ArtifactKey key;
                        if (!ArtifactKey.TryCreate(DurableOperationEncoding.ReadGuid(reader),
                                DurableOperationEncoding.ReadGuid(reader), out key))
                        {
                            failure = CampaignCharacterCapsuleSidecarFailure.InvalidIdentity;
                            return false;
                        }
                        ulong custodyRevision = reader.ReadUInt64();
                        Guid projectionId = DurableOperationEncoding.ReadGuid(reader);
                        byte[] itemDigest = ReadExact(reader, DurableOperationCodec.DigestBytes);
                        string locator = DurableOperationEncoding.ReadAscii(reader,
                            ArtifactProjectionBinding.MaximumLocatorBytes);
                        if (!CampaignCharacterArtifactProjectionRow.TryCreate(key,
                                custodyRevision, projectionId, itemDigest, locator,
                                out rows[i], out failure)) return false;
                    }
                    if (stream.Position != stream.Length)
                    {
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                        return false;
                    }
                    if (!CampaignCharacterArtifactProjectionSection.TryCreatePassive(owner,
                            characterRevision, profileBodyDigest, rows, out section, out failure))
                        return false;
                }
                if (!TryEncodeArtifactProjections(section, out byte[] canonical, out failure) ||
                    !BytesEqual(frozen, canonical))
                {
                    section = null;
                    if (failure == CampaignCharacterCapsuleSidecarFailure.None)
                        failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                    return false;
                }
                failure = CampaignCharacterCapsuleSidecarFailure.None;
                return true;
            }
            catch (Exception)
            {
                section = null;
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
                return false;
            }
        }

        private static bool TryFreezeAndOpen(byte[] bytes, int minimumBytes,
            int maximumBytes, out byte[] frozen,
            out CampaignCharacterCapsuleSidecarFailure failure)
        {
            frozen = null;
            failure = CampaignCharacterCapsuleSidecarFailure.InvalidContainer;
            if (bytes == null || bytes.Length < minimumBytes) return false;
            if (bytes.Length > maximumBytes)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                return false;
            }
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterCapsuleSidecarFailure.TooManyBytes;
                return false;
            }
            if (!ChecksumMatches(frozen))
            {
                frozen = null;
                failure = CampaignCharacterCapsuleSidecarFailure.InvalidDigest;
                return false;
            }
            failure = CampaignCharacterCapsuleSidecarFailure.None;
            return true;
        }

        private static bool ChecksumMatches(byte[] frozen)
        {
            int bodyLength = frozen.Length - ChecksumBytes;
            byte[] actual;
            using (SHA256 algorithm = SHA256.Create())
                actual = algorithm.ComputeHash(frozen, 0, bodyLength);
            for (int i = 0; i < ChecksumBytes; i++)
                if (actual[i] != frozen[bodyLength + i]) return false;
            return true;
        }

        private static void AppendChecksum(BinaryWriter writer, MemoryStream stream)
        {
            byte[] all = stream.ToArray();
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(all);
            writer.Write(digest);
            writer.Flush();
        }

        private static void RequireMagic(BinaryReader reader, byte[] magic)
        {
            byte[] actual = ReadExact(reader, magic.Length);
            for (int i = 0; i < magic.Length; i++)
                if (actual[i] != magic[i]) throw new InvalidDataException();
        }

        private static byte[] ReadExact(BinaryReader reader, int length)
        {
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
