namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The shared progression shovel is a once-per-character entitlement. A
    /// durable receipt takes precedence over current possession so consuming or
    /// selling the item cannot cause a later remote collect to mint another one.
    /// </summary>
    internal enum SharedProgressionRewardReceiptDecision
    {
        AlreadyReceived,
        AdoptExistingItem,
        Grant
    }

    internal static class SharedProgressionRewardReceiptPolicy
    {
        internal static SharedProgressionRewardReceiptDecision Decide(
            bool hasReceipt, bool alreadyOwnsItem)
        {
            if (hasReceipt)
                return SharedProgressionRewardReceiptDecision.AlreadyReceived;
            if (alreadyOwnsItem)
                return SharedProgressionRewardReceiptDecision.AdoptExistingItem;
            return SharedProgressionRewardReceiptDecision.Grant;
        }
    }
}
