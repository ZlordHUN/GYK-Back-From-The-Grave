namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live inputs for phrase.write:v1 (note FK): the graph manifest and the campaign lists of the host's save. The
    /// composition reads <see cref="Current"/> when it registers the route. Production installs the live seam before the
    /// composition begins; a composition without it refuses every phrase request.
    /// </summary>
    internal sealed class PhraseWriteHostSeams
    {
        public static readonly PhraseWriteHostSeams Unavailable = new PhraseWriteHostSeams(null);

        private static PhraseWriteHostSeams installed = Unavailable;

        public PhraseWriteHostSeams(IPhraseWriteHost host)
        {
            Host = host;
        }

        public IPhraseWriteHost Host { get; }

        public static PhraseWriteHostSeams Current => installed;

        public static void Install(PhraseWriteHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
