using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>What the story does with one quest item, as the host records it.</summary>
    public enum StoryQuestItemState : byte
    {
        /// <summary>The story holds the item: every admitted player gets one copy.</summary>
        Held = 1,

        /// <summary>The story used the item up: every copy is removed from every player, chest and drop.</summary>
        Consumed = 2
    }

    /// <summary>A story acquisition or a story consumption of one quest item, as a player's game saw it.</summary>
    public enum StoryQuestItemTransition : byte
    {
        Acquired = 1,
        Consumed = 2
    }

    /// <summary>What one transition did to a record.</summary>
    public enum StoryQuestItemMove : byte
    {
        None = 0,

        /// <summary>The record changed: its revision advanced by one.</summary>
        Recorded = 1,

        /// <summary>The story already holds the item (acquired) or already used it up (consumed): no change.</summary>
        AlreadyRecorded = 2,

        /// <summary>Consumed for an item the story does not hold.</summary>
        Implausible = 3,

        InvalidItem = 4,
        InvalidTransition = 5,
        RecordFull = 6
    }

    public enum StoryQuestItemRecordFailure : byte
    {
        None = 0,
        Malformed = 1,
        UnsupportedVersion = 2,
        InvalidChecksum = 3,
        TooManyRecords = 4,
        NonCanonical = 5
    }

    /// <summary>One quest item in a record: its state and the record revision that put it there.</summary>
    public sealed class StoryQuestItemEntry
    {
        public StoryQuestItemEntry(string itemId, StoryQuestItemState state, ulong ordinal)
        {
            ItemId = itemId;
            State = state;
            Ordinal = ordinal;
        }

        public string ItemId { get; }
        public StoryQuestItemState State { get; }

        /// <summary>
        /// The revision of the record at which the item entered this state. A new ordinal is a new
        /// episode: the story used the item up and later holds it again.
        /// </summary>
        public ulong Ordinal { get; }
    }

    /// <summary>
    /// The campaign's record of which quest items the story holds and which it has used up. It is
    /// campaign state, not character state: it changes only after the host verifies a reviewed native
    /// producer or settled acquisition/consumption event, and every player's inventory follows it. A
    /// member's report alone is not proof. It is an immutable value; <see cref="TryApply"/> returns the successor.
    /// <para>
    /// An item enters as held. Held to consumed and consumed to held (the story gives it again) are
    /// the only changes; consumed is accepted only for an item the story holds, so a stale or forged
    /// report cannot remove an item from everyone. The revision counts accepted changes, never
    /// decreases and is the ordinal of the entry the last change touched. The record knows nothing of
    /// which items are reviewed quest items: that policy is the host's, and this type checks only the
    /// shape of an id.
    /// </para>
    /// </summary>
    public sealed class StoryQuestItemRecord
    {
        public const int MaximumEntries = 128;
        public const int MaximumItemIdBytes = 64;

        private readonly StoryQuestItemEntry[] entries;

        private StoryQuestItemRecord(Guid campaignId, ulong revision, StoryQuestItemEntry[] entries)
        {
            CampaignId = campaignId;
            Revision = revision;
            this.entries = entries;
        }

        /// <summary>
        /// The campaign the record belongs to; empty for a game that was not opened from a campaign
        /// checkpoint, whose record lives and ends with the session.
        /// </summary>
        public Guid CampaignId { get; }

        public ulong Revision { get; }
        public int Count => entries.Length;
        public bool IsEmpty => entries.Length == 0;

        public StoryQuestItemEntry GetEntry(int index) => entries[index];

        public static StoryQuestItemRecord Empty(Guid campaignId) =>
            new StoryQuestItemRecord(campaignId, 0UL, new StoryQuestItemEntry[0]);

        /// <summary>An id is printable ASCII without spaces, one to <see cref="MaximumItemIdBytes"/> characters.</summary>
        public static bool IsValidItemId(string itemId)
        {
            if (string.IsNullOrEmpty(itemId) || itemId.Length > MaximumItemIdBytes) return false;
            for (int i = 0; i < itemId.Length; i++)
                if (itemId[i] < '!' || itemId[i] > '~') return false;
            return true;
        }

        public bool TryGetEntry(string itemId, out StoryQuestItemEntry entry)
        {
            entry = null;
            int index = IndexOf(itemId);
            if (index < 0) return false;
            entry = entries[index];
            return true;
        }

        /// <summary>The state of one item; false when the record says nothing about it.</summary>
        public bool TryGetState(string itemId, out StoryQuestItemState state)
        {
            state = default(StoryQuestItemState);
            if (!TryGetEntry(itemId, out StoryQuestItemEntry entry)) return false;
            state = entry.State;
            return true;
        }

        /// <summary>
        /// Builds a record from decoded or restored entries, which must be unique by id, valid, and
        /// consistent with the revision (each ordinal nonzero and distinct, the greatest equal to the
        /// revision, an empty record at revision zero).
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong revision, IList<StoryQuestItemEntry> source,
            out StoryQuestItemRecord record)
        {
            record = null;
            if (source == null || source.Count > MaximumEntries) return false;
            var sorted = new StoryQuestItemEntry[source.Count];
            var ordinals = new HashSet<ulong>();
            ulong greatest = 0UL;
            for (int i = 0; i < sorted.Length; i++)
            {
                StoryQuestItemEntry entry = source[i];
                if (entry == null || !IsValidItemId(entry.ItemId) ||
                    (entry.State != StoryQuestItemState.Held && entry.State != StoryQuestItemState.Consumed) ||
                    entry.Ordinal == 0UL || entry.Ordinal > revision || !ordinals.Add(entry.Ordinal))
                    return false;
                if (entry.Ordinal > greatest) greatest = entry.Ordinal;
                sorted[i] = entry;
            }
            Array.Sort(sorted, (a, b) => string.CompareOrdinal(a.ItemId, b.ItemId));
            for (int i = 1; i < sorted.Length; i++)
                if (string.Equals(sorted[i - 1].ItemId, sorted[i].ItemId, StringComparison.Ordinal))
                    return false;
            if (greatest != revision) return false;
            record = new StoryQuestItemRecord(campaignId, revision, sorted);
            return true;
        }

        /// <summary>
        /// Applies one transition. <paramref name="next"/> is the successor when the move is
        /// <see cref="StoryQuestItemMove.Recorded"/> and this record otherwise.
        /// </summary>
        public StoryQuestItemMove TryApply(string itemId, StoryQuestItemTransition transition,
            out StoryQuestItemRecord next)
        {
            next = this;
            if (!IsValidItemId(itemId)) return StoryQuestItemMove.InvalidItem;
            if (transition != StoryQuestItemTransition.Acquired &&
                transition != StoryQuestItemTransition.Consumed)
                return StoryQuestItemMove.InvalidTransition;
            int index = IndexOf(itemId);
            StoryQuestItemState target = transition == StoryQuestItemTransition.Acquired
                ? StoryQuestItemState.Held : StoryQuestItemState.Consumed;
            if (index >= 0)
            {
                if (entries[index].State == target) return StoryQuestItemMove.AlreadyRecorded;
            }
            else if (transition == StoryQuestItemTransition.Consumed)
            {
                return StoryQuestItemMove.Implausible;
            }
            if (Revision == ulong.MaxValue || (index < 0 && entries.Length >= MaximumEntries))
                return StoryQuestItemMove.RecordFull;

            ulong revision = Revision + 1UL;
            StoryQuestItemEntry changed = new StoryQuestItemEntry(itemId, target, revision);
            StoryQuestItemEntry[] successor;
            if (index >= 0)
            {
                successor = (StoryQuestItemEntry[])entries.Clone();
                successor[index] = changed;
            }
            else
            {
                int insertAt = ~Array.BinarySearch(entries, changed,
                    Comparer<StoryQuestItemEntry>.Create((a, b) => string.CompareOrdinal(a.ItemId, b.ItemId)));
                successor = new StoryQuestItemEntry[entries.Length + 1];
                Array.Copy(entries, 0, successor, 0, insertAt);
                successor[insertAt] = changed;
                Array.Copy(entries, insertAt, successor, insertAt + 1, entries.Length - insertAt);
            }
            next = new StoryQuestItemRecord(CampaignId, revision, successor);
            return StoryQuestItemMove.Recorded;
        }

        /// <summary>The same entries under another campaign (a fork inherits the story as it stood).</summary>
        public StoryQuestItemRecord WithCampaign(Guid campaignId) =>
            campaignId == CampaignId ? this : new StoryQuestItemRecord(campaignId, Revision, entries);

        public bool SameContent(StoryQuestItemRecord other)
        {
            if (other == null || other.CampaignId != CampaignId || other.Revision != Revision ||
                other.entries.Length != entries.Length) return false;
            for (int i = 0; i < entries.Length; i++)
                if (!string.Equals(entries[i].ItemId, other.entries[i].ItemId, StringComparison.Ordinal) ||
                    entries[i].State != other.entries[i].State || entries[i].Ordinal != other.entries[i].Ordinal)
                    return false;
            return true;
        }

        private int IndexOf(string itemId)
        {
            if (string.IsNullOrEmpty(itemId)) return -1;
            int low = 0, high = entries.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                int order = string.CompareOrdinal(entries[middle].ItemId, itemId);
                if (order == 0) return middle;
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }
    }

    /// <summary>
    /// The canonical bytes of a <see cref="StoryQuestItemRecord"/>: ASCII <c>GKSQ</c>, a version byte,
    /// the campaign GUID (RFC 4122 order), the revision (UInt64), the entry count (UInt16), the entries
    /// in ascending id order (id length byte, ASCII id, state byte, UInt64 ordinal) and a SHA-256 digest
    /// of every preceding byte. Decoding is strict: exact length and digest, a supported version, bounded
    /// counts, valid ids in strictly ascending order, valid states and ordinals, and a revision that the
    /// ordinals prove. A frame that is not the canonical encoding of its content is rejected, never
    /// repaired. It is the third section of the checkpoint's obligations component and the body of the
    /// host's current-set message.
    /// </summary>
    public static class StoryQuestItemRecordCodec
    {
        public const byte Version = 1;
        public const int DigestBytes = 32;
        public const int FrameOverhead = 4 + 1 + 16 + 8 + 2 + DigestBytes;
        public const int MaximumEncodedBytes =
            FrameOverhead + StoryQuestItemRecord.MaximumEntries *
            (1 + StoryQuestItemRecord.MaximumItemIdBytes + 1 + 8);

        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'S', (byte)'Q' };

        public static int EncodedLength(StoryQuestItemRecord record)
        {
            if (record == null) return 0;
            long length = FrameOverhead;
            for (int i = 0; i < record.Count; i++)
                length += 1 + record.GetEntry(i).ItemId.Length + 1 + 8;
            return length > MaximumEncodedBytes ? 0 : (int)length;
        }

        public static bool TryEncode(StoryQuestItemRecord record, out byte[] bytes)
        {
            bytes = null;
            int expected = EncodedLength(record);
            if (expected == 0) return false;
            try
            {
                using (var stream = new MemoryStream(expected))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    WriteGuid(writer, record.CampaignId);
                    writer.Write(record.Revision);
                    writer.Write((ushort)record.Count);
                    for (int i = 0; i < record.Count; i++)
                    {
                        StoryQuestItemEntry entry = record.GetEntry(i);
                        writer.Write((byte)entry.ItemId.Length);
                        writer.Write(Encoding.ASCII.GetBytes(entry.ItemId));
                        writer.Write((byte)entry.State);
                        writer.Write(entry.Ordinal);
                    }
                    writer.Flush();
                    byte[] body = stream.ToArray();
                    byte[] digest;
                    using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(body);
                    bytes = new byte[body.Length + DigestBytes];
                    Buffer.BlockCopy(body, 0, bytes, 0, body.Length);
                    Buffer.BlockCopy(digest, 0, bytes, body.Length, DigestBytes);
                }
                if (bytes.Length != expected)
                {
                    bytes = null;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        public static bool TryDecode(byte[] bytes, out StoryQuestItemRecord record,
            out StoryQuestItemRecordFailure failure)
        {
            record = null;
            failure = StoryQuestItemRecordFailure.Malformed;
            if (bytes == null || bytes.Length < FrameOverhead || bytes.Length > MaximumEncodedBytes)
                return false;
            byte[] frozen = (byte[])bytes.Clone();
            if (!DigestMatches(frozen))
            {
                failure = StoryQuestItemRecordFailure.InvalidChecksum;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    for (int i = 0; i < Magic.Length; i++)
                        if (reader.ReadByte() != Magic[i]) return false;
                    if (reader.ReadByte() != Version)
                    {
                        failure = StoryQuestItemRecordFailure.UnsupportedVersion;
                        return false;
                    }
                    Guid campaignId = ReadGuid(reader);
                    ulong revision = reader.ReadUInt64();
                    int count = reader.ReadUInt16();
                    if (count > StoryQuestItemRecord.MaximumEntries)
                    {
                        failure = StoryQuestItemRecordFailure.TooManyRecords;
                        return false;
                    }
                    var entries = new StoryQuestItemEntry[count];
                    string previous = null;
                    for (int i = 0; i < count; i++)
                    {
                        if (stream.Position >= stream.Length - DigestBytes) return false;
                        int idLength = reader.ReadByte();
                        if (idLength < 1 || idLength > StoryQuestItemRecord.MaximumItemIdBytes ||
                            stream.Position + idLength + 1 + 8 > stream.Length - DigestBytes)
                            return false;
                        // An id is ASCII. A byte above 0x7F is refused here, not decoded as '?'.
                        byte[] idBytes = reader.ReadBytes(idLength);
                        if (Array.Exists(idBytes, b => b > 0x7F))
                        {
                            failure = StoryQuestItemRecordFailure.NonCanonical;
                            return false;
                        }
                        string id = Encoding.ASCII.GetString(idBytes);
                        StoryQuestItemState state = (StoryQuestItemState)reader.ReadByte();
                        ulong ordinal = reader.ReadUInt64();
                        if (!StoryQuestItemRecord.IsValidItemId(id) ||
                            (previous != null && string.CompareOrdinal(previous, id) >= 0))
                        {
                            failure = StoryQuestItemRecordFailure.NonCanonical;
                            return false;
                        }
                        previous = id;
                        entries[i] = new StoryQuestItemEntry(id, state, ordinal);
                    }
                    if (stream.Position != stream.Length - DigestBytes) return false;
                    if (!StoryQuestItemRecord.TryCreate(campaignId, revision, entries, out record))
                    {
                        failure = StoryQuestItemRecordFailure.NonCanonical;
                        return false;
                    }
                    if (!TryEncode(record, out byte[] canonical) || !SameBytes(frozen, canonical))
                    {
                        record = null;
                        failure = StoryQuestItemRecordFailure.NonCanonical;
                        return false;
                    }
                    failure = StoryQuestItemRecordFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                record = null;
                failure = StoryQuestItemRecordFailure.Malformed;
                return false;
            }
        }

        private static bool DigestMatches(byte[] frame)
        {
            byte[] body = new byte[frame.Length - DigestBytes];
            Buffer.BlockCopy(frame, 0, body, 0, body.Length);
            byte[] expected;
            using (SHA256 sha = SHA256.Create()) expected = sha.ComputeHash(body);
            for (int i = 0; i < DigestBytes; i++)
                if (frame[body.Length + i] != expected[i]) return false;
            return true;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void WriteGuid(BinaryWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            writer.Write(bytes);
        }

        private static Guid ReadGuid(BinaryReader reader)
        {
            byte[] bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new EndOfStreamException();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            return new Guid(bytes);
        }
    }

    /// <summary>
    /// Where the next checkpoint's story-item section comes from while a host runs a campaign. The
    /// checkpoint's obligations tip is the head's component plus what was appended since; the
    /// story-item record has no append chain, because it is part of the game state captured at the
    /// cut. The host's running game registers its live record here, and the tip then carries that
    /// record instead of the head's. With nothing registered, or another campaign's source, the tip
    /// carries the head's own section, exactly as before. The source returns an immutable value and is
    /// read at the cut; it is registered only after the live record was seeded from the head, so a
    /// failed seed can never replace a stored record with an empty one.
    /// </summary>
    public static class StoryQuestItemTipSource
    {
        private static volatile Func<Guid, StoryQuestItemRecord> source;

        /// <summary>Registers the live record source of this process; null removes it.</summary>
        public static void Register(Func<Guid, StoryQuestItemRecord> liveRecord) => source = liveRecord;

        public static bool IsRegistered => source != null;

        /// <summary>The record the tip carries for a head whose own record is <paramref name="head"/>.</summary>
        public static StoryQuestItemRecord Merge(StoryQuestItemRecord head)
        {
            Func<Guid, StoryQuestItemRecord> read = source;
            if (read == null || head == null) return head;
            try
            {
                StoryQuestItemRecord live = read(head.CampaignId);
                if (live != null && live.CampaignId == head.CampaignId && live.Revision >= head.Revision)
                    return live;
            }
            catch (Exception)
            {
                // A failing source must not fail the checkpoint: the head's record is carried.
            }
            return head;
        }
    }
}
