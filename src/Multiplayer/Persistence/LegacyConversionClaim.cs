using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyConversionClaimFailure : byte
    {
        None = 0,
        MissingInput,
        InvalidLength,
        InvalidMagic,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidBinding,
        InvalidBasename,
        InvalidIdentity,
        InvalidDigest,
        InvalidHost,
        InvalidWorldSeed,
        InvalidRoster,
        NonCanonical,
        NotConvertible,
        NotConfirmed
    }

    /// <summary>
    /// The idempotence key of one legacy conversion: a SHA-256 over a domain
    /// tag, the basename and the SHA-256 of the exact <c>.dat</c> and <c>.info</c>
    /// bytes. The same slot read again unchanged always names the same claim; a
    /// changed byte in either file names a different one, so an old claim can
    /// never stand in for a save that has moved on.
    /// </summary>
    internal static class LegacyConversionClaimKey
    {
        internal const int DigestBytes = 32;
        internal const string FileExtension = ".claim";
        private static readonly byte[] Domain =
            Encoding.ASCII.GetBytes("BFTG/LEGACY-CONVERSION/KEY/v1\0");

        internal static bool TryCompute(string basename, byte[] datSha256,
            byte[] infoSha256, out byte[] key)
        {
            key = null;
            if (!LegacySlotNames.IsClaimSafe(basename) ||
                datSha256 == null || datSha256.Length != DigestBytes ||
                infoSha256 == null || infoSha256.Length != DigestBytes)
                return false;
            byte[] name = Encoding.ASCII.GetBytes(basename);
            var payload = new byte[Domain.Length + 1 + name.Length + 2 * DigestBytes];
            int offset = 0;
            Buffer.BlockCopy(Domain, 0, payload, offset, Domain.Length);
            offset += Domain.Length;
            payload[offset++] = (byte)name.Length;
            Buffer.BlockCopy(name, 0, payload, offset, name.Length);
            offset += name.Length;
            Buffer.BlockCopy(datSha256, 0, payload, offset, DigestBytes);
            offset += DigestBytes;
            Buffer.BlockCopy(infoSha256, 0, payload, offset, DigestBytes);
            key = LegacySlotEvidence.Sha256(payload);
            return true;
        }

        /// <summary>Lowercase hexadecimal, two digits per byte.</summary>
        internal static string ToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            var hex = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                hex.Append(HexDigit(bytes[i] >> 4));
                hex.Append(HexDigit(bytes[i] & 0x0f));
            }
            return hex.ToString();
        }

        /// <summary>The claim's file name: its key in hex and a fixed extension.</summary>
        internal static string FileName(byte[] key) => ToHex(key) + FileExtension;

        private static char HexDigit(int value) =>
            (char)(value < 10 ? '0' + value : 'a' + value - 10);
    }

    /// <summary>
    /// One durable record that a legacy save was judged convertible and which
    /// campaign, store, operation and stage identities were reserved for its
    /// conversion. It is written once and never rewritten (a later outcome is a
    /// separate append), and it is a claim on names and evidence only: it is
    /// not a campaign, a checkpoint, a character or permission to load anything.
    /// </summary>
    internal sealed class LegacyConversionClaim
    {
        private readonly byte[] datSha256;
        private readonly byte[] infoSha256;
        private readonly byte[] encoded;

        // Only LegacyConversionClaimCodec creates a claim, after it has checked every field.
        internal LegacyConversionClaim(string basename, LegacyHostBinding binding,
            Guid campaignId, Guid storeId, Guid operationId, Guid stageId,
            byte[] datDigest, byte[] infoDigest, ulong hostSteamId, int worldSeed,
            LegacyRoster legacyRoster, byte[] ownedEncoded)
        {
            Basename = basename;
            HostBinding = binding;
            CampaignId = campaignId;
            StoreId = storeId;
            OperationId = operationId;
            StageId = stageId;
            datSha256 = datDigest;
            infoSha256 = infoDigest;
            HostSteamId = hostSteamId;
            WorldSeed = worldSeed;
            Roster = legacyRoster;
            encoded = ownedEncoded;
        }

        internal string Basename { get; }

        /// <summary>How the host was established; never None.</summary>
        internal LegacyHostBinding HostBinding { get; }

        internal Guid CampaignId { get; }
        internal Guid StoreId { get; }
        internal Guid OperationId { get; }
        internal Guid StageId { get; }

        /// <summary>The host's Steam ID; always a member of <see cref="Roster"/>.</summary>
        internal ulong HostSteamId { get; }

        /// <summary>The <c>dungeon_seed</c> the save's <c>.dat</c> carried.</summary>
        internal int WorldSeed { get; }

        /// <summary>Every player the slot's own sidecar and identity record named, plus the host.</summary>
        internal LegacyRoster Roster { get; }

        internal byte[] GetDatSha256() => (byte[])datSha256.Clone();
        internal byte[] GetInfoSha256() => (byte[])infoSha256.Clone();
        internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();

        /// <summary>The idempotence key this claim answers to.</summary>
        internal byte[] GetKey()
        {
            LegacyConversionClaimKey.TryCompute(Basename, datSha256, infoSha256, out byte[] key);
            return key;
        }

        internal string FileName => LegacyConversionClaimKey.FileName(GetKey());
    }

    /// <summary>
    /// Canonical, versioned, bounded bytes for a <see cref="LegacyConversionClaim"/>,
    /// modelled on the H1 namespace claim: a magic and version, fixed-order
    /// fields, a sorted duplicate-free roster and a trailing SHA-256 of
    /// everything before it. Decoding checks every field, not only the
    /// checksum, and refuses anything that would not encode back to the same
    /// bytes. Layout, version 1:
    /// <code>
    /// "GKLC" | version | binding | nameLength | name (ASCII)
    /// campaignId | storeId | operationId | stageId          (16 bytes each)
    /// datSha256 | infoSha256                                (32 bytes each)
    /// hostSteamId (u64) | worldSeed (i32) | rosterCount (1..64) | roster (u64 each, ascending)
    /// SHA-256 of all preceding bytes
    /// </code>
    /// </summary>
    internal static class LegacyConversionClaimCodec
    {
        internal const byte Version = 1;
        internal const int MaximumRosterCount = CheckpointManifest.MaxCharacters;
        private const int ChecksumBytes = 32;
        private const int FixedBodyBytes = 4 * 16 + 2 * 32 + 8 + 4 + 1;
        internal const int MaximumEncodedBytes =
            4 + 1 + 1 + 1 + LegacySlotNames.MaximumClaimNameLength + FixedBodyBytes +
            MaximumRosterCount * 8 + ChecksumBytes;
        // Header, a one-character name, the fixed body (which ends with the
        // roster count) and the checksum; a roster is judged after that.
        private const int MinimumEncodedBytes =
            4 + 1 + 1 + 1 + 1 + FixedBodyBytes + ChecksumBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'C' };

        /// <summary>
        /// The only way a claim is minted from a verdict. A bound save is
        /// claimed as it stands. A save that needs confirmation is claimed
        /// only when <paramref name="userConfirmedOwnSave"/> is true, and then
        /// records the confirmation. Anything else is refused.
        /// </summary>
        internal static bool TryCreate(LegacySlotClassification classification,
            bool userConfirmedOwnSave, Guid campaignId, Guid storeId, Guid operationId,
            Guid stageId, out LegacyConversionClaim claim,
            out LegacyConversionClaimFailure failure)
        {
            claim = null;
            if (classification == null || !classification.IsConvertible)
            {
                failure = LegacyConversionClaimFailure.NotConvertible;
                return false;
            }
            LegacyHostBinding binding;
            if (classification.Outcome == LegacySlotOutcome.ConvertibleHostBound)
                binding = LegacyHostBinding.Sidecar;
            else if (userConfirmedOwnSave)
                binding = LegacyHostBinding.UserConfirmed;
            else
            {
                failure = LegacyConversionClaimFailure.NotConfirmed;
                return false;
            }
            return TryCreate(classification.Basename, binding, campaignId, storeId,
                operationId, stageId, classification.GetDatSha256(),
                classification.GetInfoSha256(), classification.HostSteamId,
                classification.WorldSeed, classification.Roster, out claim, out failure);
        }

        internal static bool TryCreate(string basename, LegacyHostBinding binding,
            Guid campaignId, Guid storeId, Guid operationId, Guid stageId,
            byte[] datSha256, byte[] infoSha256, ulong hostSteamId, int worldSeed,
            LegacyRoster roster, out LegacyConversionClaim claim,
            out LegacyConversionClaimFailure failure)
        {
            claim = null;
            if (!Validate(basename, binding, campaignId, storeId, operationId, stageId,
                    datSha256, infoSha256, hostSteamId, worldSeed, roster, out failure))
                return false;
            byte[] bytes = Encode(basename, binding, campaignId, storeId, operationId,
                stageId, datSha256, infoSha256, hostSteamId, worldSeed, roster);
            claim = new LegacyConversionClaim(basename, binding, campaignId, storeId,
                operationId, stageId, (byte[])datSha256.Clone(), (byte[])infoSha256.Clone(),
                hostSteamId, worldSeed, roster, bytes);
            failure = LegacyConversionClaimFailure.None;
            return true;
        }

        /// <summary>
        /// Decodes one claim file. Every refusal leaves no claim: a truncated,
        /// extended, altered, future-version or non-canonical file is never
        /// partly believed.
        /// </summary>
        internal static bool TryDecode(byte[] bytes, out LegacyConversionClaim claim,
            out LegacyConversionClaimFailure failure)
        {
            claim = null;
            if (bytes == null || bytes.Length == 0)
            {
                failure = LegacyConversionClaimFailure.MissingInput;
                return false;
            }
            if (bytes.Length > MaximumEncodedBytes || bytes.Length < MinimumEncodedBytes)
            {
                failure = LegacyConversionClaimFailure.InvalidLength;
                return false;
            }
            byte[] frozen = (byte[])bytes.Clone();
            for (int i = 0; i < Magic.Length; i++)
                if (frozen[i] != Magic[i])
                {
                    failure = LegacyConversionClaimFailure.InvalidMagic;
                    return false;
                }
            if (frozen[Magic.Length] != Version)
            {
                failure = LegacyConversionClaimFailure.UnsupportedVersion;
                return false;
            }

            int payloadLength = frozen.Length - ChecksumBytes;
            var payload = new byte[payloadLength];
            Buffer.BlockCopy(frozen, 0, payload, 0, payloadLength);
            byte[] expectedChecksum = LegacySlotEvidence.Sha256(payload);
            int difference = 0;
            for (int i = 0; i < ChecksumBytes; i++)
                difference |= expectedChecksum[i] ^ frozen[payloadLength + i];
            if (difference != 0)
            {
                failure = LegacyConversionClaimFailure.InvalidChecksum;
                return false;
            }

            var cursor = new Cursor(frozen, payloadLength) { Position = Magic.Length + 1 };
            LegacyHostBinding binding = (LegacyHostBinding)cursor.ReadByte();
            int nameLength = cursor.ReadByte();
            if (!cursor.Has(nameLength))
            {
                failure = LegacyConversionClaimFailure.InvalidLength;
                return false;
            }
            string basename = ReadAscii(cursor, nameLength);
            if (!cursor.Has(FixedBodyBytes))
            {
                failure = LegacyConversionClaimFailure.InvalidLength;
                return false;
            }
            Guid campaignId = cursor.ReadGuid();
            Guid storeId = cursor.ReadGuid();
            Guid operationId = cursor.ReadGuid();
            Guid stageId = cursor.ReadGuid();
            byte[] datSha256 = cursor.ReadBytes(32);
            byte[] infoSha256 = cursor.ReadBytes(32);
            ulong host = cursor.ReadUInt64();
            int worldSeed = unchecked((int)cursor.ReadUInt32());
            int rosterCount = cursor.ReadByte();
            if (rosterCount < 1 || rosterCount > MaximumRosterCount ||
                !cursor.Has(rosterCount * 8) || cursor.Remaining != rosterCount * 8)
            {
                failure = rosterCount < 1 || rosterCount > MaximumRosterCount
                    ? LegacyConversionClaimFailure.InvalidRoster
                    : LegacyConversionClaimFailure.InvalidLength;
                return false;
            }
            var members = new ulong[rosterCount];
            for (int i = 0; i < members.Length; i++)
            {
                members[i] = cursor.ReadUInt64();
                if (members[i] == 0UL || (i > 0 && members[i] <= members[i - 1]))
                {
                    failure = LegacyConversionClaimFailure.InvalidRoster;
                    return false;
                }
            }

            LegacyRoster roster = LegacyRoster.FromUnsorted(members);
            if (!Validate(basename, binding, campaignId, storeId, operationId, stageId,
                    datSha256, infoSha256, host, worldSeed, roster, out failure))
                return false;
            byte[] reencoded = Encode(basename, binding, campaignId, storeId, operationId,
                stageId, datSha256, infoSha256, host, worldSeed, roster);
            if (reencoded.Length != frozen.Length)
            {
                failure = LegacyConversionClaimFailure.NonCanonical;
                return false;
            }
            for (int i = 0; i < reencoded.Length; i++)
                if (reencoded[i] != frozen[i])
                {
                    failure = LegacyConversionClaimFailure.NonCanonical;
                    return false;
                }

            claim = new LegacyConversionClaim(basename, binding, campaignId, storeId,
                operationId, stageId, datSha256, infoSha256, host, worldSeed, roster, frozen);
            failure = LegacyConversionClaimFailure.None;
            return true;
        }

        /// <summary>
        /// Compares the complete canonical durable claim value. A live original
        /// native-read selection remains bound to its exact read handle, while a
        /// consumer may supply the same claim decoded again from durable storage.
        /// </summary>
        internal static bool SameCanonicalClaim(LegacyConversionClaim left,
            LegacyConversionClaim right)
        {
            if (left == null || right == null) return false;
            try
            {
                byte[] leftBytes = left.GetEncodedBytes();
                byte[] rightBytes = right.GetEncodedBytes();
                if (leftBytes == null || rightBytes == null ||
                    leftBytes.Length != rightBytes.Length)
                    return false;
                for (int index = 0; index < leftBytes.Length; index++)
                    if (leftBytes[index] != rightBytes[index]) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool Validate(string basename, LegacyHostBinding binding,
            Guid campaignId, Guid storeId, Guid operationId, Guid stageId,
            byte[] datSha256, byte[] infoSha256, ulong hostSteamId, int worldSeed,
            LegacyRoster roster, out LegacyConversionClaimFailure failure)
        {
            failure = LegacyConversionClaimFailure.InvalidBinding;
            if (binding != LegacyHostBinding.Sidecar && binding != LegacyHostBinding.UserConfirmed)
                return false;
            failure = LegacyConversionClaimFailure.InvalidBasename;
            if (!LegacySlotNames.IsClaimSafe(basename)) return false;
            failure = LegacyConversionClaimFailure.InvalidIdentity;
            if (campaignId == Guid.Empty || storeId == Guid.Empty ||
                operationId == Guid.Empty || stageId == Guid.Empty ||
                campaignId == storeId || campaignId == operationId ||
                campaignId == stageId || storeId == operationId ||
                storeId == stageId || operationId == stageId)
                return false;
            failure = LegacyConversionClaimFailure.InvalidDigest;
            if (!IsDigest(datSha256) || !IsDigest(infoSha256)) return false;
            failure = LegacyConversionClaimFailure.InvalidHost;
            if (hostSteamId == 0UL) return false;
            failure = LegacyConversionClaimFailure.InvalidWorldSeed;
            if (worldSeed < 0) return false;
            failure = LegacyConversionClaimFailure.InvalidRoster;
            if (roster == null || roster.Count < 1 || roster.Count > MaximumRosterCount ||
                !roster.Contains(hostSteamId))
                return false;
            failure = LegacyConversionClaimFailure.None;
            return true;
        }

        private static bool IsDigest(byte[] value)
        {
            if (value == null || value.Length != 32) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] != 0) return true;
            return false;
        }

        private static byte[] Encode(string basename, LegacyHostBinding binding,
            Guid campaignId, Guid storeId, Guid operationId, Guid stageId,
            byte[] datSha256, byte[] infoSha256, ulong hostSteamId, int worldSeed,
            LegacyRoster roster)
        {
            using (var body = new MemoryStream())
            using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write((byte)binding);
                byte[] name = Encoding.ASCII.GetBytes(basename);
                writer.Write((byte)name.Length);
                writer.Write(name);
                writer.Write(campaignId.ToByteArray());
                writer.Write(storeId.ToByteArray());
                writer.Write(operationId.ToByteArray());
                writer.Write(stageId.ToByteArray());
                writer.Write(datSha256);
                writer.Write(infoSha256);
                writer.Write(hostSteamId);
                writer.Write(worldSeed);
                writer.Write((byte)roster.Count);
                for (int i = 0; i < roster.Count; i++) writer.Write(roster[i]);
                writer.Flush();
                byte[] payload = body.ToArray();
                byte[] checksum = LegacySlotEvidence.Sha256(payload);
                var complete = new byte[payload.Length + checksum.Length];
                Buffer.BlockCopy(payload, 0, complete, 0, payload.Length);
                Buffer.BlockCopy(checksum, 0, complete, payload.Length, checksum.Length);
                return complete;
            }
        }

        private static string ReadAscii(Cursor cursor, int length)
        {
            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                byte value = cursor.ReadByte();
                // A byte above ASCII can never be a claim-safe name character.
                chars[i] = value < 0x80 ? (char)value : '\uFFFD';
            }
            return new string(chars);
        }

        /// <summary>Bounds-checked sequential reader over the payload part of one claim.</summary>
        private sealed class Cursor
        {
            private readonly byte[] bytes;
            private readonly int end;

            internal Cursor(byte[] source, int payloadEnd)
            {
                bytes = source;
                end = payloadEnd;
            }

            internal int Position { get; set; }
            internal int Remaining => end - Position;
            internal bool Has(int count) => count >= 0 && count <= Remaining;

            internal byte ReadByte() => Position < end ? bytes[Position++] : (byte)0;

            internal byte[] ReadBytes(int count)
            {
                var value = new byte[count];
                Buffer.BlockCopy(bytes, Position, value, 0, count);
                Position += count;
                return value;
            }

            internal Guid ReadGuid() => new Guid(ReadBytes(16));

            internal uint ReadUInt32()
            {
                uint value = 0;
                for (int shift = 0; shift < 32; shift += 8)
                    value |= (uint)bytes[Position++] << shift;
                return value;
            }

            internal ulong ReadUInt64()
            {
                ulong value = 0;
                for (int shift = 0; shift < 64; shift += 8)
                    value |= (ulong)bytes[Position++] << shift;
                return value;
            }
        }
    }
}
