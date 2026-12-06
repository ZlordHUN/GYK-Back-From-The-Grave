using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's tavern event notice (decision 113, note FY, and the owner's refinements under it): one record per host
    /// change of the tavern engine's visitor state, sent on opcode 131 under <c>HostCommandContract.TavernEventNoticeFrameKind</c>.
    /// Layout version 1: byte 0 is the layout (1), byte 1 the operation, bytes 2 to 9 the session epoch, bytes 10 to 17 the host's
    /// sequence (both 64-bit little endian), bytes 18 to 19 the entry count (16-bit little endian, at most
    /// <see cref="MaximumEntries"/>), then one 9-byte entry per object: its shared identity (64-bit little endian, above zero) and
    /// one flag byte (bit 0 is_in_event, bit 1 is_custom_anim, no other bit).
    /// Remove and PlaceBack carry no entries. Spawn carries one entry per visitor or viewer the host spawned.
    /// </summary>
    internal static class TavernEventNoticeWire
    {
        public const byte LayoutVersion = 1;
        public const byte RemoveOperation = 1;
        public const byte PlaceBackOperation = 2;
        public const byte SpawnOperation = 3;
        public const int HeaderBytes = 20;
        public const int EntryBytes = 9;
        public const int MaximumEntries = 64;
        public const byte IsInEventFlag = 1;
        public const byte IsCustomAnimFlag = 2;
        private const byte KnownFlags = IsInEventFlag | IsCustomAnimFlag;

        /// <summary>One spawned object: its shared identity and the flags the node set on it.</summary>
        internal struct Entry
        {
            public Entry(long uniqueId, byte flags)
            {
                UniqueId = uniqueId;
                Flags = flags;
            }

            public long UniqueId { get; }
            public byte Flags { get; }
        }

        /// <summary>True for an operation the layout knows.</summary>
        public static bool IsKnownOperation(byte operation)
        {
            return operation == RemoveOperation || operation == PlaceBackOperation || operation == SpawnOperation;
        }

        /// <summary>Encodes one notice. Remove and PlaceBack take no entries; Spawn takes one to <see cref="MaximumEntries"/>.</summary>
        public static bool TryEncode(byte operation, ulong sessionEpoch, ulong sequence, IList<Entry> entries, out byte[] record)
        {
            record = null;
            if (!IsKnownOperation(operation) || sessionEpoch == 0UL || sequence == 0UL || !BitConverter.IsLittleEndian)
                return false;
            int count = entries == null ? 0 : entries.Count;
            if (!EntriesFit(operation, count))
                return false;
            var bytes = new byte[HeaderBytes + EntryBytes * count];
            bytes[0] = LayoutVersion;
            bytes[1] = operation;
            WriteUInt64(bytes, 2, sessionEpoch);
            WriteUInt64(bytes, 10, sequence);
            bytes[18] = (byte)count;
            bytes[19] = (byte)(count >> 8);
            for (int i = 0; i < count; i++)
            {
                Entry entry = entries[i];
                if (entry.UniqueId <= 0L || (entry.Flags & ~KnownFlags) != 0)
                    return false;
                int at = HeaderBytes + EntryBytes * i;
                WriteUInt64(bytes, at, (ulong)entry.UniqueId);
                bytes[at + 8] = entry.Flags;
            }

            record = bytes;
            return true;
        }

        /// <summary>
        /// Decodes one notice. The length is checked against the count before any field is read, and the re-encoded bytes must
        /// match, so only one canonical form is accepted.
        /// </summary>
        public static bool TryDecode(byte[] record, out byte operation, out ulong sessionEpoch, out ulong sequence,
            out List<Entry> entries)
        {
            operation = 0;
            sessionEpoch = 0UL;
            sequence = 0UL;
            entries = null;
            if (record == null || record.Length < HeaderBytes || record[0] != LayoutVersion || !IsKnownOperation(record[1]))
                return false;
            int count = record[18] | (record[19] << 8);
            if (count > MaximumEntries || record.Length != HeaderBytes + EntryBytes * count || !EntriesFit(record[1], count))
                return false;
            var list = new List<Entry>(count);
            for (int i = 0; i < count; i++)
            {
                int at = HeaderBytes + EntryBytes * i;
                ulong id = ReadUInt64(record, at);
                if (id == 0UL || id > long.MaxValue || (record[at + 8] & ~KnownFlags) != 0)
                    return false;
                list.Add(new Entry((long)id, record[at + 8]));
            }

            ulong epoch = ReadUInt64(record, 2);
            ulong seq = ReadUInt64(record, 10);
            if (epoch == 0UL || seq == 0UL)
                return false;
            if (!TryEncode(record[1], epoch, seq, list, out byte[] again) || !SameBytes(again, record))
                return false;
            operation = record[1];
            sessionEpoch = epoch;
            sequence = seq;
            entries = list;
            return true;
        }

        private static bool EntriesFit(byte operation, int count)
        {
            if (count < 0 || count > MaximumEntries)
                return false;
            if (operation == SpawnOperation)
                return count > 0;
            return count == 0;
        }

        private static void WriteUInt64(byte[] bytes, int at, ulong value)
        {
            for (int i = 0; i < 8; i++)
                bytes[at + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadUInt64(byte[] bytes, int at)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)bytes[at + i] << (8 * i);
            return value;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }

            return true;
        }
    }
}
