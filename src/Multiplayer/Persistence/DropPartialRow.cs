using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One partial row the host holds for a drop: the drop, its winner, the attempt, the item, the count taken and the remainder left.</summary>
    internal readonly struct DropPartialRow
    {
        public DropPartialRow(string dropId, ulong winner, ulong attempt, string itemId, int count, int remaining)
        {
            DropId = dropId;
            Winner = winner;
            Attempt = attempt;
            ItemId = itemId;
            Count = count;
            Remaining = remaining;
        }

        public string DropId { get; }
        public ulong Winner { get; }
        public ulong Attempt { get; }
        public string ItemId { get; }
        public int Count { get; }
        public int Remaining { get; }
    }

    /// <summary>d-wgo7c. The partial row key is the drop id, then '#', then the attempt.</summary>
    internal static class DropPartialRowKey
    {
        /// <summary>The drop id of a partial row key. Empty when the key has no '#' after its first character.</summary>
        internal static string DropIdOfRow(string rowKey)
        {
            int at = rowKey == null ? -1 : rowKey.LastIndexOf('#');
            return at <= 0 ? string.Empty : rowKey.Substring(0, at);
        }
    }
}
