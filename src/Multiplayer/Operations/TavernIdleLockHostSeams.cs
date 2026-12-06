namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live inputs for tavern.idle-lock:v1 (note FG part 3): the graph manifest and the tavern locks of the host's save.
    /// The composition reads <see cref="Current"/> when it registers the route. Production installs the live seam before the
    /// composition begins; a composition without it refuses every idle-lock request.
    /// </summary>
    internal sealed class TavernIdleLockHostSeams
    {
        public static readonly TavernIdleLockHostSeams Unavailable = new TavernIdleLockHostSeams(null);

        private static TavernIdleLockHostSeams installed = Unavailable;

        public TavernIdleLockHostSeams(ITavernIdleLockHost host)
        {
            Host = host;
        }

        public ITavernIdleLockHost Host { get; }

        public static TavernIdleLockHostSeams Current => installed;

        public static void Install(TavernIdleLockHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
