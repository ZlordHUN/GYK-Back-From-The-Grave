using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A bounded local-storage envelope for a current native profile record and
    /// the exact checkpoint capsule from which its passive sidecar custody came.
    /// It proves byte integrity and capsule framing only; it does not establish
    /// profile semantics, selected-checkpoint membership, or runtime authority.
    /// </summary>
    public sealed class CampaignCharacterProfileEnvelope
    {
        public const byte Version = 1;
        public const int HeaderBytes = 13;
        public const int ChecksumBytes = 32;
        public const int MaximumProfileRecordBytes = 16 * 1024 * 1024;
        public static readonly int MaximumEncodedBytes = checked(
            HeaderBytes + MaximumProfileRecordBytes +
            CampaignCharacterRecordCodec.MaximumFrameBytes + ChecksumBytes);

        private static readonly byte[] Magic = { 0x47, 0x4b, 0x50, 0x45 }; // GKPE
        private readonly byte[] encoded;
        private readonly int profileOffset;
        private readonly int profileLength;
        private readonly int capsuleOffset;
        private readonly int capsuleLength;
        private readonly CampaignCharacterRecordFrame capsuleFrame;

        private CampaignCharacterProfileEnvelope(byte[] ownedBytes,
            int profileAt, int profileBytes, int capsuleAt, int capsuleBytes,
            CampaignCharacterRecordFrame decodedCapsule)
        {
            encoded = ownedBytes;
            profileOffset = profileAt;
            profileLength = profileBytes;
            capsuleOffset = capsuleAt;
            capsuleLength = capsuleBytes;
            capsuleFrame = decodedCapsule;
        }

        public int ProfileRecordLength => profileLength;
        public int CapsuleLength => capsuleLength;
        public CampaignCharacterRecordFrame CapsuleFrame => capsuleFrame;

        public byte[] GetEncodedBytes() => (byte[])encoded.Clone();

        public byte[] GetProfileRecordBytes()
        {
            var result = new byte[profileLength];
            Buffer.BlockCopy(encoded, profileOffset, result, 0, profileLength);
            return result;
        }

        public byte[] GetCapsuleBytes()
        {
            var result = new byte[capsuleLength];
            Buffer.BlockCopy(encoded, capsuleOffset, result, 0, capsuleLength);
            return result;
        }

        public static bool HasMagic(byte[] bytes)
        {
            return bytes != null && bytes.Length >= Magic.Length &&
                bytes[0] == Magic[0] && bytes[1] == Magic[1] &&
                bytes[2] == Magic[2] && bytes[3] == Magic[3];
        }

        public static bool TryEncode(byte[] profileRecordBytes,
            byte[] exactCapsuleBytes,
            out CampaignCharacterProfileEnvelope envelope,
            out byte[] encodedBytes,
            out CampaignCharacterProfileEnvelopeFailure failure)
        {
            envelope = null;
            encodedBytes = null;
            failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
            if (profileRecordBytes == null || profileRecordBytes.Length == 0 ||
                profileRecordBytes.Length > MaximumProfileRecordBytes ||
                exactCapsuleBytes == null || exactCapsuleBytes.Length == 0 ||
                exactCapsuleBytes.Length > CampaignCharacterRecordCodec.MaximumFrameBytes)
                return false;

            byte[] frozenProfile;
            byte[] frozenCapsule;
            try
            {
                frozenProfile = (byte[])profileRecordBytes.Clone();
                frozenCapsule = (byte[])exactCapsuleBytes.Clone();
            }
            catch (Exception)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }

            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(frozenCapsule,
                    out CampaignCharacterRecordFrame frame, out _))
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidCapsule;
                return false;
            }

            long totalLong = (long)HeaderBytes + frozenProfile.Length +
                frozenCapsule.Length + ChecksumBytes;
            if (totalLong > MaximumEncodedBytes || totalLong > int.MaxValue)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }

            try
            {
                int total = (int)totalLong;
                var owned = new byte[total];
                int offset = 0;
                Buffer.BlockCopy(Magic, 0, owned, offset, Magic.Length);
                offset += Magic.Length;
                owned[offset++] = Version;
                WriteUInt32(owned, ref offset, (uint)frozenProfile.Length);
                WriteUInt32(owned, ref offset, (uint)frozenCapsule.Length);
                int profileOffset = offset;
                Buffer.BlockCopy(frozenProfile, 0, owned, offset, frozenProfile.Length);
                offset += frozenProfile.Length;
                int capsuleOffset = offset;
                Buffer.BlockCopy(frozenCapsule, 0, owned, offset, frozenCapsule.Length);
                offset += frozenCapsule.Length;
                AppendChecksum(owned, ref offset);
                if (offset != owned.Length)
                {
                    failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                    return false;
                }

                envelope = new CampaignCharacterProfileEnvelope(owned,
                    profileOffset, frozenProfile.Length, capsuleOffset,
                    frozenCapsule.Length, frame);
                encodedBytes = (byte[])owned.Clone();
                failure = CampaignCharacterProfileEnvelopeFailure.None;
                return true;
            }
            catch (Exception)
            {
                envelope = null;
                encodedBytes = null;
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }
        }

        public static bool TryDecode(byte[] bytes,
            out CampaignCharacterProfileEnvelope envelope,
            out CampaignCharacterProfileEnvelopeFailure failure)
        {
            envelope = null;
            failure = CampaignCharacterProfileEnvelopeFailure.MalformedEnvelope;
            if (bytes == null || bytes.Length < HeaderBytes + 1 + ChecksumBytes ||
                bytes.Length > MaximumEncodedBytes)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }

            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }
            if (!HasMagic(frozen)) return false;
            if (frozen[4] != Version)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.UnsupportedVersion;
                return false;
            }

            int offset = 5;
            uint profileLength = ReadUInt32(frozen, ref offset);
            uint capsuleLength = ReadUInt32(frozen, ref offset);
            if (profileLength == 0 || profileLength > MaximumProfileRecordBytes ||
                capsuleLength == 0 || capsuleLength > CampaignCharacterRecordCodec.MaximumFrameBytes ||
                (ulong)HeaderBytes + profileLength + capsuleLength + ChecksumBytes !=
                    (ulong)frozen.Length)
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidLength;
                return false;
            }

            int profileOffset = offset;
            offset += (int)profileLength;
            int capsuleOffset = offset;
            offset += (int)capsuleLength;
            if (!ChecksumMatches(frozen, offset))
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidChecksum;
                return false;
            }

            byte[] capsuleBytes = CopyRange(frozen, capsuleOffset, (int)capsuleLength);
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsuleBytes,
                    out CampaignCharacterRecordFrame frame, out _))
            {
                failure = CampaignCharacterProfileEnvelopeFailure.InvalidCapsule;
                return false;
            }

            envelope = new CampaignCharacterProfileEnvelope(frozen,
                profileOffset, (int)profileLength, capsuleOffset,
                (int)capsuleLength, frame);
            failure = CampaignCharacterProfileEnvelopeFailure.None;
            return true;
        }

        private static void AppendChecksum(byte[] bytes, ref int offset)
        {
            byte[] checksum;
            using (SHA256 algorithm = SHA256.Create())
                checksum = algorithm.ComputeHash(bytes, 0, offset);
            Buffer.BlockCopy(checksum, 0, bytes, offset, ChecksumBytes);
            offset += ChecksumBytes;
        }

        private static bool ChecksumMatches(byte[] bytes, int checksumOffset)
        {
            byte[] expected;
            using (SHA256 algorithm = SHA256.Create())
                expected = algorithm.ComputeHash(bytes, 0, checksumOffset);
            int difference = 0;
            for (int i = 0; i < ChecksumBytes; i++)
                difference |= expected[i] ^ bytes[checksumOffset + i];
            return difference == 0;
        }

        private static void WriteUInt32(byte[] bytes, ref int offset, uint value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
            bytes[offset++] = (byte)(value >> 16);
            bytes[offset++] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] bytes, ref int offset)
        {
            uint value = (uint)bytes[offset] |
                ((uint)bytes[offset + 1] << 8) |
                ((uint)bytes[offset + 2] << 16) |
                ((uint)bytes[offset + 3] << 24);
            offset += 4;
            return value;
        }

        private static byte[] CopyRange(byte[] bytes, int offset, int length)
        {
            var copy = new byte[length];
            Buffer.BlockCopy(bytes, offset, copy, 0, length);
            return copy;
        }
    }

    public enum CampaignCharacterProfileEnvelopeFailure
    {
        None,
        InvalidLength,
        MalformedEnvelope,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidCapsule
    }
}
