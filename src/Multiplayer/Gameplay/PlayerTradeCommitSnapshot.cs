using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable, same-session trade delivery. This freezes the already accepted
    /// offers; it does not prove escrow ownership or provide durable settlement.
    /// </summary>
    internal sealed class PlayerTradeCommitSnapshot
    {
        private const int MaximumOfferSlots = 6;
        private const int MaximumItemJsonLength = 128 * 1024;
        private const int MaximumOfferJsonLength = 384 * 1024;
        private const int MaximumMoneyBronze = 999999999;
        private readonly ulong inviter;
        private readonly ulong invitee;
        private readonly int inviterRevision;
        private readonly int inviteeRevision;
        private readonly string[] inviterOffer;
        private readonly string[] inviteeOffer;
        private readonly int inviterMoneyBronze;
        private readonly int inviteeMoneyBronze;

        public ulong SessionId { get; }

        private PlayerTradeCommitSnapshot(
            ulong sessionId, ulong inviter, ulong invitee,
            int inviterRevision, int inviteeRevision,
            string[] inviterOffer, string[] inviteeOffer,
            int inviterMoneyBronze, int inviteeMoneyBronze)
        {
            SessionId = sessionId;
            this.inviter = inviter;
            this.invitee = invitee;
            this.inviterRevision = inviterRevision;
            this.inviteeRevision = inviteeRevision;
            this.inviterOffer = inviterOffer;
            this.inviteeOffer = inviteeOffer;
            this.inviterMoneyBronze = inviterMoneyBronze;
            this.inviteeMoneyBronze = inviteeMoneyBronze;
        }

        public static bool TryCreate(
            ulong sessionId, ulong inviter, ulong invitee,
            int inviterRevision, int inviteeRevision,
            IList<string> inviterOffer, IList<string> inviteeOffer,
            int inviterMoneyBronze, int inviteeMoneyBronze,
            out PlayerTradeCommitSnapshot snapshot)
        {
            snapshot = null;
            if (sessionId == 0 || inviter == 0 || invitee == 0 || inviter == invitee ||
                inviterRevision < 0 || inviteeRevision < 0 ||
                inviterMoneyBronze < 0 || inviterMoneyBronze > MaximumMoneyBronze ||
                inviteeMoneyBronze < 0 || inviteeMoneyBronze > MaximumMoneyBronze ||
                !TryCopyOffer(inviterOffer, out string[] frozenInviterOffer) ||
                !TryCopyOffer(inviteeOffer, out string[] frozenInviteeOffer))
            {
                return false;
            }

            snapshot = new PlayerTradeCommitSnapshot(
                sessionId, inviter, invitee, inviterRevision, inviteeRevision,
                frozenInviterOffer, frozenInviteeOffer,
                inviterMoneyBronze, inviteeMoneyBronze);
            return true;
        }

        public bool TryGetDelivery(
            ulong recipient, out int expectedRevision,
            out List<string> incoming, out int incomingMoneyBronze)
        {
            expectedRevision = 0;
            incoming = null;
            incomingMoneyBronze = 0;
            if (recipient == inviter)
            {
                expectedRevision = inviterRevision;
                incoming = new List<string>(inviteeOffer);
                incomingMoneyBronze = inviteeMoneyBronze;
                return true;
            }
            if (recipient == invitee)
            {
                expectedRevision = inviteeRevision;
                incoming = new List<string>(inviterOffer);
                incomingMoneyBronze = inviterMoneyBronze;
                return true;
            }
            return false;
        }

        internal bool MatchesSource(
            ulong sessionId, ulong currentInviter, ulong currentInvitee,
            int currentInviterRevision, int currentInviteeRevision,
            IList<string> currentInviterOffer, IList<string> currentInviteeOffer,
            int currentInviterMoneyBronze, int currentInviteeMoneyBronze)
        {
            return sessionId == SessionId && currentInviter == inviter && currentInvitee == invitee &&
                currentInviterRevision == inviterRevision && currentInviteeRevision == inviteeRevision &&
                currentInviterMoneyBronze == inviterMoneyBronze && currentInviteeMoneyBronze == inviteeMoneyBronze &&
                MatchesOffer(inviterOffer, currentInviterOffer) && MatchesOffer(inviteeOffer, currentInviteeOffer);
        }

        private static bool MatchesOffer(string[] expected, IList<string> actual)
        {
            if (expected == null || actual == null || expected.Length != actual.Count)
                return false;
            for (int i = 0; i < expected.Length; i++)
                if (!string.Equals(expected[i], actual[i], StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static bool TryCopyOffer(
            IList<string> offer, out string[] frozen)
        {
            frozen = null;
            if (offer == null || offer.Count > MaximumOfferSlots)
                return false;

            var copy = new string[offer.Count];
            int total = 0;
            for (int i = 0; i < copy.Length; i++)
            {
                string json = offer[i];
                if (string.IsNullOrEmpty(json) || json.Length > MaximumItemJsonLength)
                    return false;
                total += json.Length;
                if (total > MaximumOfferJsonLength)
                    return false;
                copy[i] = json;
            }
            frozen = copy;
            return true;
        }
    }
}
