using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live inputs for the vendor trade route (decision 77): who an
    /// actor is in the character registry, and the host clock. The composition
    /// reads <see cref="Current"/> when it registers the route. Production
    /// installs the live seams before the composition begins; a composition
    /// without them refuses every vendor request.
    /// </summary>
    internal sealed class VendorTradeHostSeams
    {
        public static readonly VendorTradeHostSeams Unavailable = new VendorTradeHostSeams(null, null);

        private static VendorTradeHostSeams installed = Unavailable;

        public VendorTradeHostSeams(VendorTradeHolderResolver resolver, Func<float> clockSeconds)
        {
            Resolver = resolver;
            ClockSeconds = clockSeconds;
        }

        public VendorTradeHolderResolver Resolver { get; }

        public Func<float> ClockSeconds { get; }

        public static VendorTradeHostSeams Current => installed;

        public static void Install(VendorTradeHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
