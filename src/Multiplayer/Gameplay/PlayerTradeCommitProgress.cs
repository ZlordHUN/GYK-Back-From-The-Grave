using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a committed delivery has already granted to its owner, so that a
    /// resumed attempt grants only what is still owed. Items are granted in
    /// order and recorded the moment their native call returned; money is
    /// recorded once its checked write was verified. An attempt that failed
    /// inside a native call leaves that one item unrecorded: resuming repeats it,
    /// which can at worst duplicate that item, never lose one. This is an
    /// in-memory ledger for one live trade, not a durable receipt.
    /// </summary>
    internal sealed class PlayerTradeCommitProgress
    {
        private const int MaximumItems = 6;

        public int ItemCount { get; }
        public bool MoneyOwed { get; }
        public int ItemsGranted { get; private set; }
        public bool MoneyGranted { get; private set; }

        public bool IsComplete =>
            ItemsGranted == ItemCount && (!MoneyOwed || MoneyGranted);

        public PlayerTradeCommitProgress(int itemCount, bool moneyOwed)
        {
            if (itemCount < 0 || itemCount > MaximumItems)
                throw new ArgumentOutOfRangeException(nameof(itemCount));
            ItemCount = itemCount;
            MoneyOwed = moneyOwed;
        }

        /// <summary>Only the next item in order can be recorded, once.</summary>
        public bool TryRecordItemGranted(int index)
        {
            if (index != ItemsGranted || index >= ItemCount)
                return false;
            ItemsGranted++;
            return true;
        }

        public bool TryRecordMoneyGranted()
        {
            if (!MoneyOwed || MoneyGranted)
                return false;
            MoneyGranted = true;
            return true;
        }
    }
}
