using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable readiness snapshot. Authentication, actor binding, transport and
    /// terminal trade decisions remain the coordinator's responsibility.
    /// </summary>
    internal sealed class PlayerTradeReadyState
    {
        public ulong SessionId { get; }
        public ulong StateVersion { get; }
        public int RequestSequence { get; }
        public int OwnRevision { get; }
        public int PartnerRevision { get; }
        public bool OwnReady { get; }
        public bool PartnerReady { get; }

        private PlayerTradeReadyState(
            ulong sessionId, ulong stateVersion, int requestSequence,
            int ownRevision, int partnerRevision, bool ownReady, bool partnerReady)
        {
            SessionId = sessionId;
            StateVersion = stateVersion;
            RequestSequence = requestSequence;
            OwnRevision = ownRevision;
            PartnerRevision = partnerRevision;
            OwnReady = ownReady;
            PartnerReady = partnerReady;
        }

        internal static bool EnsureRecordTypeCoverage() =>
            PlayerTradeReadinessWireVocabulary.EnsureStateRecordCoverage();

        public static bool TryCreate(
            ulong sessionId, ulong stateVersion, int requestSequence,
            int ownRevision, int partnerRevision, bool ownReady, bool partnerReady,
            out PlayerTradeReadyState state)
        {
            state = null;
            if (!EnsureRecordTypeCoverage())
                return false;
            if (sessionId == 0 || stateVersion == 0 || requestSequence < 0 ||
                ownRevision < 0 || partnerRevision < 0 ||
                ((ownReady || partnerReady) && (ownRevision == 0 || partnerRevision == 0)) ||
                (ownReady && requestSequence == 0))
                return false;

            state = new PlayerTradeReadyState(
                sessionId, stateVersion, requestSequence,
                ownRevision, partnerRevision, ownReady, partnerReady);
            return true;
        }
    }
}
