namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Per-character outcome of one host reconcile tick.
    /// </summary>
    internal enum PlayerIdentificationAllocationDecision
    {
        /// <summary>A recorded colour already owns this character; leave it.</summary>
        Skip,

        /// <summary>Adopt the stored claim the character reported.</summary>
        UseStoredClaim,

        /// <summary>No colour this tick; the bounded claim grace period runs.</summary>
        Defer,

        /// <summary>Choose a random free palette entry now.</summary>
        AssignRandom
    }

    /// <summary>
    /// Dependency-free allocation-input rule for
    /// <see cref="PlayerIdentificationColorSync"/>. The host is its own
    /// authority: it never receives a claim negotiation for its own character, so
    /// only remote peers may wait for a stored claim. Keeping the decision free of
    /// Unity and Steam types lets the executable test suite cover every branch.
    /// </summary>
    internal static class PlayerIdentificationAllocationPolicy
    {
        public static PlayerIdentificationAllocationDecision Decide(
            bool hasCampaignEntry,
            bool isLocalPlayer,
            bool hasNegotiation,
            bool claimReceived,
            bool hasClaim,
            float secondsSinceFirstSeen,
            float claimGraceSeconds)
        {
            if (hasCampaignEntry)
                return PlayerIdentificationAllocationDecision.Skip;

            // Deferring the local character would starve it forever: no path
            // creates a negotiation record for the host itself.
            if (isLocalPlayer)
                return PlayerIdentificationAllocationDecision.AssignRandom;

            if (!hasNegotiation)
                return PlayerIdentificationAllocationDecision.Defer;

            if (claimReceived)
            {
                return hasClaim
                    ? PlayerIdentificationAllocationDecision.UseStoredClaim
                    : PlayerIdentificationAllocationDecision.AssignRandom;
            }

            // A silent peer is assigned after the grace period instead of
            // stalling the lobby; a late stored claim may still upgrade it.
            return secondsSinceFirstSeen < claimGraceSeconds
                ? PlayerIdentificationAllocationDecision.Defer
                : PlayerIdentificationAllocationDecision.AssignRandom;
        }
    }
}
