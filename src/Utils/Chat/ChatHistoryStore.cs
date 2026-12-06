using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Utils
{
    /// <summary>
    /// The bounded lobby/Chat-tab history. It replaces a list of strings so the
    /// sender that was known when a line arrived is still known when a view
    /// draws it. The bound is fixed at construction and is never raised by
    /// input: a full store drops its oldest line, and a host history larger
    /// than the bound keeps only its newest lines.
    /// </summary>
    public sealed class ChatHistoryStore
    {
        /// <summary>The history length the chat manager has always kept.</summary>
        public const int DefaultCapacity = 100;

        private readonly List<ChatMessageRecord> records;
        private readonly int capacity;

        /// <summary>Creates a store with the default bound.</summary>
        public ChatHistoryStore() : this(DefaultCapacity)
        {
        }

        /// <summary>Creates a store that keeps at most the given number of lines.</summary>
        public ChatHistoryStore(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException("capacity");

            this.capacity = capacity;
            records = new List<ChatMessageRecord>(capacity);
        }

        /// <summary>The fixed bound.</summary>
        public int Capacity
        {
            get { return capacity; }
        }

        /// <summary>The number of retained lines.</summary>
        public int Count
        {
            get { return records.Count; }
        }

        /// <summary>
        /// Appends a line, dropping the oldest when the store is full. A missing
        /// record is refused so a view never has to handle one.
        /// </summary>
        public bool Add(ChatMessageRecord record)
        {
            if (record == null)
                return false;

            if (records.Count >= capacity)
                records.RemoveRange(0, records.Count - capacity + 1);
            records.Add(record);
            return true;
        }

        /// <summary>A copy of the retained lines, oldest first.</summary>
        public IReadOnlyList<ChatMessageRecord> Snapshot()
        {
            return records.ToArray();
        }

        /// <summary>
        /// The retained lines as the strings the history wire and the legacy
        /// callers use, oldest first.
        /// </summary>
        public List<string> ToLegacyStrings()
        {
            var result = new List<string>(records.Count);
            for (int i = 0; i < records.Count; i++)
                result.Add(records[i].LegacyText);
            return result;
        }

        /// <summary>The newest lines as legacy strings, oldest first.</summary>
        public List<string> LastLegacyStrings(int count)
        {
            if (count <= 0 || records.Count == 0)
                return new List<string>();

            int start = Math.Max(0, records.Count - count);
            var result = new List<string>(records.Count - start);
            for (int i = start; i < records.Count; i++)
                result.Add(records[i].LegacyText);
            return result;
        }

        /// <summary>
        /// Installs the host's history in front of the lines already present,
        /// then keeps the newest lines up to the bound. Host lines arrive as
        /// text only, so each becomes a system or unattributed record: the
        /// replay never assigns a sender. Lines already present keep the
        /// identity they were stored with. Returns the number of host lines
        /// retained.
        /// </summary>
        public int ReplaceWithHostHistory(IList<string> history)
        {
            int historyCount = history == null ? 0 : history.Count;
            int localCount = records.Count;
            long total = (long)historyCount + localCount;
            int skip = total > capacity ? (int)(total - capacity) : 0;

            var rebuilt = new List<ChatMessageRecord>(capacity);
            for (int i = Math.Min(skip, historyCount); i < historyCount; i++)
                rebuilt.Add(ChatMessageRecord.FromLegacy(history[i]));
            int hostRetained = rebuilt.Count;

            int localSkip = skip > historyCount ? skip - historyCount : 0;
            for (int i = localSkip; i < localCount; i++)
                rebuilt.Add(records[i]);

            records.Clear();
            records.AddRange(rebuilt);
            return hostRetained;
        }

        /// <summary>Forgets every line.</summary>
        public void Clear()
        {
            records.Clear();
        }
    }
}
