using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Passive, immutable history retained only on the original native-importing
    /// owner's typed character record. It is evidence to preserve the imported
    /// owner's native achievement vectors and source max_version bits; it is
    /// not permission to call platform APIs or apply values to a live save.
    /// </summary>
    public sealed partial class CampaignCharacterOwnerHistory
    {
        public const int MaximumVectorEntries = 16384;
        public const int MaximumIdentifierLength = 512;
        public const int MaximumAchievementCounter = 1000000;

        private readonly byte[] originClaimSha256;
        private readonly string[] completedIds;
        private readonly int[] completionCounters;
        private readonly string[] completedFullyIds;
        private readonly byte[] encoded;

        private CampaignCharacterOwnerHistory(ulong ownerSteamId,
            byte[] ownedOriginClaimSha256, uint maxVersionBits,
            string[] ownedCompletedIds, int[] ownedCompletionCounters,
            string[] ownedCompletedFullyIds, byte[] ownedEncoded)
        {
            OwnerSteamId = ownerSteamId;
            originClaimSha256 = (byte[])ownedOriginClaimSha256.Clone();
            MaxVersionBits = maxVersionBits;
            completedIds = (string[])ownedCompletedIds.Clone();
            completionCounters = (int[])ownedCompletionCounters.Clone();
            completedFullyIds = (string[])ownedCompletedFullyIds.Clone();
            encoded = ownedEncoded == null ? null : (byte[])ownedEncoded.Clone();
        }

        public ulong OwnerSteamId { get; }
        public uint MaxVersionBits { get; }
        public int CompletedCount => completedIds.Length;
        public int CompletedFullyCount => completedFullyIds.Length;

        public byte[] GetOriginClaimSha256() => (byte[])originClaimSha256.Clone();
        public string[] GetCompletedIds() => (string[])completedIds.Clone();
        public int[] GetCompletionCounters() => (int[])completionCounters.Clone();
        public string[] GetCompletedFullyIds() => (string[])completedFullyIds.Clone();
        public byte[] GetEncodedBytes() => encoded == null ? null : (byte[])encoded.Clone();

        /// <summary>Reads the exact finite IEEE-754 value represented by MaxVersionBits.</summary>
        public float GetMaxVersion() => BitConverter.ToSingle(BitConverter.GetBytes(MaxVersionBits), 0);

        /// <summary>
        /// Compares immutable retained contents. Vector order is significant and
        /// the max_version comparison uses raw bits, including the sign of zero.
        /// </summary>
        public bool ExactlyEquals(CampaignCharacterOwnerHistory other)
        {
            if (other == null || OwnerSteamId != other.OwnerSteamId ||
                MaxVersionBits != other.MaxVersionBits ||
                !BytesEqual(originClaimSha256, other.originClaimSha256) ||
                !StringsEqual(completedIds, other.completedIds) ||
                !IntegersEqual(completionCounters, other.completionCounters) ||
                !StringsEqual(completedFullyIds, other.completedFullyIds)) return false;
            return true;
        }

        internal static bool TryCreateDecoded(ulong ownerSteamId,
            byte[] claimSha256, uint maxVersionBits, string[] completedIds,
            int[] completionCounters, string[] completedFullyIds,
            out CampaignCharacterOwnerHistory history,
            out CampaignCharacterOwnerHistoryFailure failure)
        {
            history = null;
            if (!Validate(ownerSteamId, claimSha256, maxVersionBits,
                    completedIds, completionCounters, completedFullyIds, out failure))
                return false;
            if (!CampaignCharacterOwnerHistoryCodec.TryEncodeFields(ownerSteamId,
                    claimSha256, maxVersionBits, completedIds, completionCounters,
                    completedFullyIds, out byte[] bytes, out failure))
                return false;
            history = new CampaignCharacterOwnerHistory(ownerSteamId, claimSha256,
                maxVersionBits, completedIds, completionCounters, completedFullyIds, bytes);
            failure = CampaignCharacterOwnerHistoryFailure.None;
            return true;
        }

        internal static bool Validate(ulong ownerSteamId, byte[] claimSha256,
            uint maxVersionBits, IReadOnlyList<string> completedIds,
            IReadOnlyList<int> completionCounters, IReadOnlyList<string> completedFullyIds,
            out CampaignCharacterOwnerHistoryFailure failure)
        {
            failure = CampaignCharacterOwnerHistoryFailure.InvalidOwner;
            if (ownerSteamId == 0UL) return false;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidClaimDigest;
            if (claimSha256 == null || claimSha256.Length != 32 || IsZero(claimSha256)) return false;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidMaxVersion;
            float maxVersion = BitConverter.ToSingle(BitConverter.GetBytes(maxVersionBits), 0);
            if (float.IsNaN(maxVersion) || float.IsInfinity(maxVersion)) return false;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
            if (completedIds == null || completionCounters == null || completedFullyIds == null)
                return false;
            int idsCount, countersCount, fullyCount;
            try
            {
                idsCount = completedIds.Count;
                countersCount = completionCounters.Count;
                fullyCount = completedFullyIds.Count;
            }
            catch (Exception) { return false; }
            if (idsCount < 0 || idsCount > MaximumVectorEntries || countersCount != idsCount ||
                fullyCount < 0 || fullyCount > MaximumVectorEntries)
                return false;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < idsCount; i++)
            {
                string id;
                int counter;
                try { id = completedIds[i]; counter = completionCounters[i]; }
                catch (Exception) { return false; }
                if (!IsIdentifier(id) || !ids.Add(id) || counter < 0 ||
                    counter > MaximumAchievementCounter) return false;
            }
            var fully = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < fullyCount; i++)
            {
                string id;
                try { id = completedFullyIds[i]; }
                catch (Exception) { return false; }
                if (!IsIdentifier(id) || !fully.Add(id) || !ids.Contains(id)) return false;
            }
            failure = CampaignCharacterOwnerHistoryFailure.None;
            return true;
        }

        internal static CampaignCharacterOwnerHistory FromEncodedFields(
            ulong ownerSteamId, byte[] claimSha256, uint maxVersionBits,
            string[] completedIds, int[] completionCounters,
            string[] completedFullyIds, byte[] encoded) =>
            new CampaignCharacterOwnerHistory(ownerSteamId, claimSha256,
                maxVersionBits, completedIds, completionCounters,
                completedFullyIds, encoded);

        private static bool IsIdentifier(string value) =>
            !string.IsNullOrEmpty(value) && value.Length <= MaximumIdentifierLength;

        private static bool IsZero(byte[] value)
        {
            int bits = 0;
            for (int i = 0; i < value.Length; i++) bits |= value[i];
            return bits == 0;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static bool StringsEqual(string[] left, string[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool IntegersEqual(int[] left, int[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    public enum CampaignCharacterOwnerHistoryFailure
    {
        None,
        InvalidContainer,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidOwner,
        InvalidClaimDigest,
        InvalidMaxVersion,
        InvalidVectors,
        InvalidLength,
        NonCanonical
    }

    /// <summary>Canonical, separately versioned GKOH bytes for owner history.</summary>
    public static class CampaignCharacterOwnerHistoryCodec
    {
        public const byte Version = 1;
        public const int ChecksumBytes = 32;
        public const int MaximumEncodedBytes = CampaignCharacterRecordCodec.MaximumFrameBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'O', (byte)'H' };
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool TryEncodeFields(ulong ownerSteamId, byte[] claimSha256,
            uint maxVersionBits, IReadOnlyList<string> completedIds,
            IReadOnlyList<int> completionCounters, IReadOnlyList<string> completedFullyIds,
            out byte[] bytes, out CampaignCharacterOwnerHistoryFailure failure)
        {
            bytes = null;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
            if (!CampaignCharacterOwnerHistory.Validate(ownerSteamId, claimSha256,
                    maxVersionBits, completedIds, completionCounters, completedFullyIds,
                    out failure)) return false;
            long encodedLength = 4 + 1 + 8 + 32 + 4 + 2 + 2 + 2 + ChecksumBytes;
            encodedLength += 4L * completionCounters.Count;
            try
            {
                for (int i = 0; i < completedIds.Count; i++)
                    encodedLength += 2L + StrictUtf8.GetByteCount(completedIds[i]);
                for (int i = 0; i < completedFullyIds.Count; i++)
                    encodedLength += 2L + StrictUtf8.GetByteCount(completedFullyIds[i]);
            }
            catch (Exception)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
                return false;
            }
            if (encodedLength > MaximumEncodedBytes)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidLength;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream((int)encodedLength))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write(ownerSteamId);
                    writer.Write(claimSha256);
                    writer.Write(maxVersionBits);
                    WriteStrings(writer, completedIds);
                    writer.Write((ushort)completionCounters.Count);
                    for (int i = 0; i < completionCounters.Count; i++)
                        writer.Write(completionCounters[i]);
                    WriteStrings(writer, completedFullyIds);
                    writer.Flush();
                    if (stream.Length > MaximumEncodedBytes - ChecksumBytes)
                    {
                        failure = CampaignCharacterOwnerHistoryFailure.InvalidLength;
                        return false;
                    }
                    byte[] body = stream.ToArray();
                    byte[] digest;
                    using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(body);
                    writer.Write(digest);
                    writer.Flush();
                    bytes = stream.ToArray();
                }
                failure = CampaignCharacterOwnerHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignCharacterOwnerHistoryFailure.InvalidLength;
                return false;
            }
        }

        public static bool TryDecode(byte[] bytes,
            out CampaignCharacterOwnerHistory history,
            out CampaignCharacterOwnerHistoryFailure failure)
        {
            history = null;
            failure = CampaignCharacterOwnerHistoryFailure.InvalidContainer;
            if (bytes == null || bytes.Length < 4 + 1 + 8 + 32 + 4 + 2 + 2 + 2 + ChecksumBytes ||
                bytes.Length > MaximumEncodedBytes) return false;
            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidLength;
                return false;
            }
            for (int i = 0; i < Magic.Length; i++) if (frozen[i] != Magic[i]) return false;
            if (frozen[4] != Version)
            {
                failure = CampaignCharacterOwnerHistoryFailure.UnsupportedVersion;
                return false;
            }
            int checksumOffset = frozen.Length - ChecksumBytes;
            byte[] digest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    digest = algorithm.ComputeHash(frozen, 0, checksumOffset);
            }
            catch (Exception)
            {
                failure = CampaignCharacterOwnerHistoryFailure.InvalidChecksum;
                return false;
            }
            for (int i = 0; i < ChecksumBytes; i++)
                if (digest[i] != frozen[checksumOffset + i])
                {
                    failure = CampaignCharacterOwnerHistoryFailure.InvalidChecksum;
                    return false;
                }
            try
            {
                using (var stream = new MemoryStream(frozen, 0, checksumOffset, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    reader.ReadBytes(Magic.Length);
                    reader.ReadByte();
                    ulong owner = reader.ReadUInt64();
                    byte[] claimDigest = ReadExact(reader, 32);
                    uint maxVersionBits = reader.ReadUInt32();
                    string[] completedIds = ReadStrings(reader);
                    int counterCount = reader.ReadUInt16();
                    if (counterCount > CampaignCharacterOwnerHistory.MaximumVectorEntries)
                    {
                        failure = CampaignCharacterOwnerHistoryFailure.InvalidVectors;
                        return false;
                    }
                    var counters = new int[counterCount];
                    for (int i = 0; i < counters.Length; i++) counters[i] = reader.ReadInt32();
                    string[] fully = ReadStrings(reader);
                    if (stream.Position != stream.Length)
                    {
                        failure = CampaignCharacterOwnerHistoryFailure.InvalidContainer;
                        return false;
                    }
                    if (!CampaignCharacterOwnerHistory.TryCreateDecoded(owner, claimDigest,
                            maxVersionBits, completedIds, counters, fully,
                            out history, out failure)) return false;
                    if (!BytesEqual(frozen, history.GetEncodedBytes()))
                    {
                        history = null;
                        failure = CampaignCharacterOwnerHistoryFailure.NonCanonical;
                        return false;
                    }
                }
                failure = CampaignCharacterOwnerHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                history = null;
                failure = CampaignCharacterOwnerHistoryFailure.InvalidContainer;
                return false;
            }
        }

        private static void WriteStrings(BinaryWriter writer, IReadOnlyList<string> values)
        {
            writer.Write((ushort)values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                byte[] encoded = StrictUtf8.GetBytes(values[i]);
                if (encoded.Length > ushort.MaxValue)
                    throw new InvalidDataException("Owner-history identifier is too long.");
                writer.Write((ushort)encoded.Length);
                writer.Write(encoded);
            }
        }

        private static string[] ReadStrings(BinaryReader reader)
        {
            int count = reader.ReadUInt16();
            if (count > CampaignCharacterOwnerHistory.MaximumVectorEntries)
                throw new InvalidDataException("Owner-history vector is too long.");
            var values = new string[count];
            for (int i = 0; i < values.Length; i++)
            {
                int length = reader.ReadUInt16();
                byte[] encoded = ReadExact(reader, length);
                values[i] = StrictUtf8.GetString(encoded);
            }
            return values;
        }

        private static byte[] ReadExact(BinaryReader reader, int count)
        {
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException();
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
