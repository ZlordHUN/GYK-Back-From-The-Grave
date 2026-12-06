namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One personal item grant a producer (a quest success, a task milestone) asks
    /// the campaign to record as an immutable event. The two keys form the event's
    /// semantic occurrence namespace: <see cref="ProducerKey"/> is the exact quest
    /// or milestone identifier that declared the grant and <see cref="ReceiptId"/>
    /// is its catalogue receipt identifier, so a retry of the same success names
    /// the same event. The reward is only an item and a count; what a character
    /// finally holds is decided where the event is delivered.
    /// </summary>
    internal sealed class PersonalGrantDeclaration
    {
        private PersonalGrantDeclaration(string producerKey, string receiptId,
            string itemId, int count)
        {
            ProducerKey = producerKey;
            ReceiptId = receiptId;
            ItemId = itemId;
            Count = count;
        }

        internal string ProducerKey { get; }
        internal string ReceiptId { get; }
        internal string ItemId { get; }
        internal int Count { get; }

        /// <summary>
        /// Accepts exactly what <see cref="StoryPersonalGrantEvent"/> accepts, so a
        /// declaration that is created can always be recorded: printable ASCII
        /// identifiers within the field bound and a count within the reward bounds.
        /// </summary>
        internal static bool TryCreate(string producerKey, string receiptId,
            string itemId, int count, out PersonalGrantDeclaration declaration)
        {
            declaration = null;
            if (!GrantEventRecord.IsAsciiField(producerKey,
                    StoryPersonalGrantEvent.MaximumFieldBytes) ||
                !GrantEventRecord.IsAsciiField(receiptId,
                    StoryPersonalGrantEvent.MaximumFieldBytes) ||
                !GrantEventRecord.IsAsciiField(itemId,
                    StoryPersonalGrantEvent.MaximumFieldBytes) ||
                count < StoryPersonalGrantEvent.MinimumCount ||
                count > StoryPersonalGrantEvent.MaximumCount)
                return false;
            declaration = new PersonalGrantDeclaration(producerKey, receiptId, itemId,
                count);
            return true;
        }
    }
}
