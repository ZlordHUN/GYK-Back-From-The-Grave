using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical version-1 bytes for the campaign grant ledger and one
    /// character's grant receipts. Format version 1 is independent of lineage,
    /// manifest and multiplayer protocol versions. Identifiers are exactly
    /// encoded printable ASCII, so one logical record has exactly one byte
    /// representation and the decoder can require exact consumption.
    /// </summary>
    public static class GrantRecordCodec
    {
        public const byte Version = 1;

        public const uint LedgerMagic = 0x4C474B47u;   // "GKGL"
        public const uint ReceiptsMagic = 0x52474B47u; // "GKGR"

        /// <summary>Magic, version and a UInt16 entry count.</summary>
        public const int CommonHeaderSize = 4 + 1 + 2;

        /// <summary>Common header plus the owning character's Steam ID.</summary>
        public const int ReceiptsHeaderSize = CommonHeaderSize + 8;

        public const int ChecksumSize = 4;

        public const int MaxLedgerEncodedBytes =
            CommonHeaderSize +
            GrantRecordLimits.MaxEntries * GrantRecordLimits.MaxEncodedEntryBytes +
            ChecksumSize;

        public const int MaxReceiptsEncodedBytes =
            ReceiptsHeaderSize +
            GrantRecordLimits.MaxEntries * GrantRecordLimits.MaxEncodedEntryBytes +
            ChecksumSize;

        public static bool TryEncodeLedger(
            CampaignGrantLedger ledger,
            out byte[] bytes,
            out GrantRecordFailure failure)
        {
            bytes = null;
            if (ledger == null)
            {
                failure = GrantRecordFailure.InvalidContainer;
                return false;
            }
            if (ledger.Count > GrantRecordLimits.MaxEntries)
            {
                failure = GrantRecordFailure.TooManyEntries;
                return false;
            }

            var buffer = new byte[MaxLedgerEncodedBytes];
            int position = 0;
            WriteUInt32(buffer, ref position, LedgerMagic);
            buffer[position++] = Version;
            WriteUInt16(buffer, ref position, (ushort)ledger.Count);
            for (int i = 0; i < ledger.Count; i++)
            {
                WriteEntry(buffer, ref position, ledger.GetEntry(i));
            }
            WriteUInt32(buffer, ref position, Checksum(buffer, position));

            bytes = Trim(buffer, position);
            failure = GrantRecordFailure.None;
            return true;
        }

        public static bool TryEncodeReceipts(
            CharacterGrantReceipts receipts,
            out byte[] bytes,
            out GrantRecordFailure failure)
        {
            bytes = null;
            if (receipts == null || receipts.SteamId == 0UL)
            {
                failure = GrantRecordFailure.InvalidContainer;
                return false;
            }
            if (receipts.Count > GrantRecordLimits.MaxEntries)
            {
                failure = GrantRecordFailure.TooManyEntries;
                return false;
            }

            var buffer = new byte[MaxReceiptsEncodedBytes];
            int position = 0;
            WriteUInt32(buffer, ref position, ReceiptsMagic);
            buffer[position++] = Version;
            WriteUInt16(buffer, ref position, (ushort)receipts.Count);
            WriteUInt64(buffer, ref position, receipts.SteamId);
            for (int i = 0; i < receipts.Count; i++)
            {
                WriteEntry(buffer, ref position, receipts.GetEntry(i));
            }
            WriteUInt32(buffer, ref position, Checksum(buffer, position));

            bytes = Trim(buffer, position);
            failure = GrantRecordFailure.None;
            return true;
        }

        /// <summary>
        /// Strict ledger decode: exact length, magic, version, bounded count,
        /// canonical ascending unique identities, nonzero unique ordinals and a
        /// matching checksum. No entry is dropped, reordered or defaulted.
        /// </summary>
        public static bool TryDecodeLedger(
            byte[] bytes,
            out CampaignGrantLedger ledger,
            out GrantRecordFailure failure)
        {
            ledger = null;
            if (!TryReadHeader(bytes, LedgerMagic, CommonHeaderSize + ChecksumSize,
                    MaxLedgerEncodedBytes, out int count, out int position,
                    out failure))
            {
                return false;
            }
            if (!TryReadEntries(bytes, count, ref position, out var entries,
                    out failure))
            {
                return false;
            }
            return CampaignGrantLedger.TryCreate(entries, out ledger, out failure);
        }

        /// <summary>
        /// Strict receipts decode for the expected character. A record bound to
        /// another Steam ID is rejected, never reassigned.
        /// </summary>
        public static bool TryDecodeReceipts(
            byte[] bytes,
            ulong expectedSteamId,
            out CharacterGrantReceipts receipts,
            out GrantRecordFailure failure)
        {
            receipts = null;
            if (expectedSteamId == 0UL)
            {
                failure = GrantRecordFailure.InvalidSteamId;
                return false;
            }
            if (!TryReadHeader(bytes, ReceiptsMagic, ReceiptsHeaderSize + ChecksumSize,
                    MaxReceiptsEncodedBytes, out int count, out int position,
                    out failure))
            {
                return false;
            }
            if (position + 8 > bytes.Length - ChecksumSize)
            {
                failure = GrantRecordFailure.InvalidContainer;
                return false;
            }
            ulong steamId = ReadUInt64(bytes, ref position);
            if (steamId == 0UL)
            {
                failure = GrantRecordFailure.InvalidSteamId;
                return false;
            }
            if (steamId != expectedSteamId)
            {
                failure = GrantRecordFailure.SteamIdMismatch;
                return false;
            }
            if (!TryReadEntries(bytes, count, ref position, out var entries,
                    out failure))
            {
                return false;
            }
            return CharacterGrantReceipts.TryCreate(
                steamId, entries, out receipts, out failure);
        }

        private static bool TryReadHeader(
            byte[] bytes,
            uint magic,
            int minBytes,
            int maxBytes,
            out int count,
            out int position,
            out GrantRecordFailure failure)
        {
            count = 0;
            position = 0;
            failure = GrantRecordFailure.InvalidContainer;
            if (bytes == null || bytes.Length < minBytes ||
                bytes.Length > maxBytes)
            {
                return false;
            }
            if (ReadUInt32(bytes, ref position) != magic)
                return false;
            if (position >= bytes.Length || bytes[position++] != Version)
            {
                failure = GrantRecordFailure.UnsupportedVersion;
                return false;
            }
            count = ReadUInt16(bytes, ref position);
            if (count > GrantRecordLimits.MaxEntries)
            {
                failure = GrantRecordFailure.TooManyEntries;
                return false;
            }
            return true;
        }

        private static bool TryReadEntries(
            byte[] bytes,
            int count,
            ref int position,
            out System.Collections.Generic.List<GrantEntry> entries,
            out GrantRecordFailure failure)
        {
            entries = new System.Collections.Generic.List<GrantEntry>(count);
            failure = GrantRecordFailure.InvalidContainer;
            for (int i = 0; i < count; i++)
            {
                if (position + 2 > bytes.Length - ChecksumSize)
                {
                    failure = GrantRecordFailure.InvalidContainer;
                    return false;
                }
                int questLength = ReadUInt16(bytes, ref position);
                if (questLength < 1 ||
                    questLength > GrantRecordLimits.MaxIdentifierBytes ||
                    position + questLength > bytes.Length - ChecksumSize)
                {
                    failure = GrantRecordFailure.InvalidIdentity;
                    return false;
                }
                string questId = ReadIdentifier(bytes, ref position, questLength);

                if (position + 2 > bytes.Length - ChecksumSize)
                {
                    failure = GrantRecordFailure.InvalidContainer;
                    return false;
                }
                int grantLength = ReadUInt16(bytes, ref position);
                if (grantLength < 1 ||
                    grantLength > GrantRecordLimits.MaxIdentifierBytes ||
                    position + grantLength > bytes.Length - ChecksumSize)
                {
                    failure = GrantRecordFailure.InvalidIdentity;
                    return false;
                }
                string grantId = ReadIdentifier(bytes, ref position, grantLength);

                if (position + 4 > bytes.Length - ChecksumSize)
                {
                    failure = GrantRecordFailure.InvalidContainer;
                    return false;
                }
                uint ordinal = ReadUInt32(bytes, ref position);
                if (!GrantIdentity.TryCreate(questId, grantId, out var identity))
                {
                    failure = GrantRecordFailure.InvalidIdentity;
                    return false;
                }
                entries.Add(new GrantEntry(identity, ordinal));
            }

            if (position != bytes.Length - ChecksumSize)
            {
                failure = GrantRecordFailure.InvalidContainer;
                return false;
            }
            int checksumPosition = bytes.Length - ChecksumSize;
            if (ReadUInt32(bytes, ref checksumPosition) !=
                Checksum(bytes, bytes.Length - ChecksumSize))
            {
                failure = GrantRecordFailure.InvalidChecksum;
                return false;
            }
            failure = GrantRecordFailure.None;
            return true;
        }

        private static void WriteEntry(
            byte[] buffer,
            ref int position,
            GrantEntry entry)
        {
            WriteIdentifier(buffer, ref position, entry.Identity.QuestId);
            WriteIdentifier(buffer, ref position, entry.Identity.GrantId);
            WriteUInt32(buffer, ref position, entry.Ordinal);
        }

        private static void WriteIdentifier(
            byte[] buffer,
            ref int position,
            string value)
        {
            WriteUInt16(buffer, ref position, (ushort)value.Length);
            for (int i = 0; i < value.Length; i++)
                buffer[position++] = (byte)value[i];
        }

        private static string ReadIdentifier(
            byte[] buffer,
            ref int position,
            int length)
        {
            char[] characters = new char[length];
            for (int i = 0; i < length; i++)
                characters[i] = (char)buffer[position++];
            return new string(characters);
        }

        private static byte[] Trim(byte[] buffer, int length)
        {
            var result = new byte[length];
            Buffer.BlockCopy(buffer, 0, result, 0, length);
            return result;
        }

        private static uint Checksum(byte[] buffer, int length)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < length; i++)
            {
                hash ^= buffer[i];
                hash *= 16777619u;
            }
            return hash;
        }

        private static void WriteUInt16(byte[] buffer, ref int position, ushort value)
        {
            buffer[position++] = (byte)(value & 0xFF);
            buffer[position++] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteUInt32(byte[] buffer, ref int position, uint value)
        {
            buffer[position++] = (byte)(value & 0xFF);
            buffer[position++] = (byte)((value >> 8) & 0xFF);
            buffer[position++] = (byte)((value >> 16) & 0xFF);
            buffer[position++] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            WriteUInt32(buffer, ref position, (uint)(value & 0xFFFFFFFFu));
            WriteUInt32(buffer, ref position, (uint)(value >> 32));
        }

        private static ushort ReadUInt16(byte[] buffer, ref int position)
        {
            ushort value = (ushort)(buffer[position] | (buffer[position + 1] << 8));
            position += 2;
            return value;
        }

        private static uint ReadUInt32(byte[] buffer, ref int position)
        {
            uint value =
                (uint)buffer[position] |
                ((uint)buffer[position + 1] << 8) |
                ((uint)buffer[position + 2] << 16) |
                ((uint)buffer[position + 3] << 24);
            position += 4;
            return value;
        }

        private static ulong ReadUInt64(byte[] buffer, ref int position)
        {
            ulong low = ReadUInt32(buffer, ref position);
            ulong high = ReadUInt32(buffer, ref position);
            return low | (high << 32);
        }
    }
}
