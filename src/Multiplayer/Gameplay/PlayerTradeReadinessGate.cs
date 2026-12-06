using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Local consent/edit lock for one trade session. This composes with the
    /// separate cancellation gate; it does not authorize item or money writes.
    /// </summary>
    internal sealed class PlayerTradeReadinessGate
    {
        private readonly ulong sessionId;
        private int ownRevision;
        private int partnerRevision;
        private int requestSequence;
        private int requestedOwnRevision;
        private int requestedPartnerRevision;
        private bool requestedReady;
        private bool readyMayStillBeAccepted;
        private bool canEdit = true;
        private bool awaitingResponse;
        private ulong stateVersion;
        private int hostOwnRevision;
        private int hostPartnerRevision;
        private PlayerTradeReadyState bufferedState;

        public bool CanEdit => canEdit;
        public bool CanRequest => !awaitingResponse && requestSequence < int.MaxValue;
        public bool IsReady { get; private set; }
        public bool PartnerReady { get; private set; }
        public bool IsAwaitingResponse => awaitingResponse;

        public PlayerTradeReadinessGate(ulong sessionId)
        {
            if (sessionId == 0)
                throw new ArgumentOutOfRangeException(nameof(sessionId));
            this.sessionId = sessionId;
        }

        public bool TryRequest(
            bool ready, int ownRevision, int partnerRevision, out int sequence)
        {
            sequence = 0;
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                !CanRequest || ownRevision < 0 || partnerRevision < 0 ||
                ownRevision != this.ownRevision || partnerRevision != this.partnerRevision ||
                (ready && (ownRevision == 0 || partnerRevision == 0)))
                return false;

            requestSequence++;
            requestedOwnRevision = ownRevision;
            requestedPartnerRevision = partnerRevision;
            requestedReady = ready;
            readyMayStillBeAccepted = ready;
            bufferedState = null;
            // Freeze before the caller can synchronously send or receive a reply.
            canEdit = false;
            awaitingResponse = true;
            sequence = requestSequence;
            return true;
        }

        public bool ObserveOffers(int ownRevision, int partnerRevision)
        {
            if (ownRevision < this.ownRevision || partnerRevision < this.partnerRevision)
                return false;

            bool changed = ownRevision != this.ownRevision ||
                partnerRevision != this.partnerRevision;
            this.ownRevision = ownRevision;
            this.partnerRevision = partnerRevision;
            if (changed)
            {
                // The displayed readiness no longer describes the displayed
                // offers. Hiding it is NOT authority to release the edit lock.
                IsReady = false;
                PartnerReady = false;
            }

            PlayerTradeReadyState pending = bufferedState;
            if (pending != null)
            {
                if (pending.RequestSequence != requestSequence ||
                    pending.OwnRevision < ownRevision ||
                    pending.PartnerRevision < partnerRevision)
                {
                    bufferedState = null;
                }
                else if (pending.OwnRevision == ownRevision &&
                    pending.PartnerRevision == partnerRevision &&
                    PlayerTradeReadinessCodec.EnsureWireFieldCoverage())
                {
                    bufferedState = null;
                    ApplyState(pending);
                }
                else if (pending.OwnRevision == ownRevision &&
                    pending.PartnerRevision == partnerRevision)
                {
                    // Keep the newest current reply until its full field
                    // contract is available again; no new packet is needed.
                }
            }
            return true;
        }

        public bool TryObserveState(PlayerTradeReadyState state)
        {
            if (!PlayerTradeReadinessCodec.EnsureWireFieldCoverage() ||
                state == null || state.SessionId != sessionId ||
                state.StateVersion <= stateVersion ||
                state.RequestSequence != requestSequence ||
                state.OwnRevision < ownRevision || state.PartnerRevision < partnerRevision ||
                state.OwnRevision < hostOwnRevision || state.PartnerRevision < hostPartnerRevision)
                return false;

            if (state.OwnReady &&
                (requestSequence == 0 || !requestedReady || !readyMayStillBeAccepted ||
                 state.OwnRevision != requestedOwnRevision ||
                 state.PartnerRevision != requestedPartnerRevision))
                return false;

            // Remember only the newest accepted immutable snapshot, including
            // when its offer frame has not arrived. Equal versions (even with a
            // changed payload) and older replies can never replace it.
            stateVersion = state.StateVersion;
            hostOwnRevision = state.OwnRevision;
            hostPartnerRevision = state.PartnerRevision;
            if (state.OwnRevision == ownRevision && state.PartnerRevision == partnerRevision)
            {
                bufferedState = null;
                ApplyState(state);
            }
            else
                bufferedState = state;
            return true;
        }

        private void ApplyState(PlayerTradeReadyState state)
        {
            IsReady = state.OwnReady;
            PartnerReady = state.PartnerReady;
            awaitingResponse = false;
            canEdit = !state.OwnReady;
            if (!state.OwnReady)
                readyMayStillBeAccepted = false;
        }
    }
}
