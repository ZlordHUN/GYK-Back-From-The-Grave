using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live inputs for tavern.settlement:v1 (notes FG): the campaign part of a settlement, who an actor
    /// is in the character registry, and the host clock. The composition reads <see cref="Current"/> when it
    /// registers the route. Production installs the live seams before the composition begins; a composition
    /// without them refuses every settlement.
    /// </summary>
    internal sealed class TavernSettlementHostSeams
    {
        public static readonly TavernSettlementHostSeams Unavailable = new TavernSettlementHostSeams(null, null, null);

        private static TavernSettlementHostSeams installed = Unavailable;

        public TavernSettlementHostSeams(
            ITavernSettlementEffects effects,
            VendorTradeHolderResolver resolver,
            Func<float> clockSeconds)
        {
            Effects = effects;
            Resolver = resolver;
            ClockSeconds = clockSeconds;
        }

        public ITavernSettlementEffects Effects { get; }

        public VendorTradeHolderResolver Resolver { get; }

        public Func<float> ClockSeconds { get; }

        public static TavernSettlementHostSeams Current => installed;

        public static void Install(TavernSettlementHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
