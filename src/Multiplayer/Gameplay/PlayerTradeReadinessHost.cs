using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pure same-session consent negotiation. Consent covers both offer revisions.
    /// The manager must stop mutations after a terminal decision and capture both
    /// immutable recipient snapshots before delivering either one.
    /// </summary>
    internal sealed class PlayerTradeReadinessHost
    {
        private readonly ulong sessionId;
        private ulong stateVersion = 1;
        private int inviterRevision;
        private int inviteeRevision;
        private int inviterSequence;
        private int inviteeSequence;
        private bool inviterReady;
        private bool inviteeReady;

        public bool BothReady => inviterReady && inviteeReady;

        public PlayerTradeReadinessHost(ulong sessionId)
        {
            if (sessionId == 0)
                throw new ArgumentOutOfRangeException(nameof(sessionId));
            this.sessionId = sessionId;
        }

        public bool TryUpdateOffer(bool inviter, int revision)
        {
            int currentRevision = inviter ? inviterRevision : inviteeRevision;
            bool senderReady = inviter ? inviterReady : inviteeReady;
            if (revision <= currentRevision || senderReady || stateVersion == ulong.MaxValue)
                return false;

            if (inviter)
                inviterRevision = revision;
            else
                inviteeRevision = revision;
            inviterReady = false;
            inviteeReady = false;
            stateVersion++;
            return true;
        }

        public bool TrySetReady(
            bool inviter, int sequence, int ownRevision, int partnerRevision, bool ready)
        {
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage())
                return false;
            int previousSequence = inviter ? inviterSequence : inviteeSequence;
            if (sequence <= previousSequence || ownRevision < 0 || partnerRevision < 0 ||
                stateVersion == ulong.MaxValue)
                return false;

            int currentOwn = inviter ? inviterRevision : inviteeRevision;
            int currentPartner = inviter ? inviteeRevision : inviterRevision;
            bool acceptedReady = ready && ownRevision > 0 && partnerRevision > 0 &&
                ownRevision == currentOwn && partnerRevision == currentPartner;

            // A new but stale-tuple request still revokes this sender's previous
            // consent and receives an explicit false acknowledgment. It cannot
            // consent to the unseen current partner offer.
            if (inviter)
            {
                inviterSequence = sequence;
                inviterReady = acceptedReady;
            }
            else
            {
                inviteeSequence = sequence;
                inviteeReady = acceptedReady;
            }
            stateVersion++;
            return true;
        }

        public bool ClearReady()
        {
            if ((!inviterReady && !inviteeReady) || stateVersion == ulong.MaxValue)
                return false;
            inviterReady = false;
            inviteeReady = false;
            stateVersion++;
            return true;
        }

        public PlayerTradeReadyState GetState(bool inviter)
        {
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage())
                return null;
            if (!PlayerTradeReadyState.TryCreate(
                    sessionId, stateVersion,
                    inviter ? inviterSequence : inviteeSequence,
                    inviter ? inviterRevision : inviteeRevision,
                    inviter ? inviteeRevision : inviterRevision,
                    inviter ? inviterReady : inviteeReady,
                    inviter ? inviteeReady : inviterReady,
                    out PlayerTradeReadyState state))
                throw new InvalidOperationException("Trade readiness state is inconsistent.");
            return state;
        }
    }
}
