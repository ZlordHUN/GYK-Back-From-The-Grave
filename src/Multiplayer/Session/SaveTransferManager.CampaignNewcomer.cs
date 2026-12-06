using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        /// <summary>
        /// Newcomer: after exact typed admission and before any preparation,
        /// the received checkpoint must contain this player's new keeper exactly
        /// as it was produced for this attempt. A player that was not prepared as
        /// a newcomer for this attempt passes unchanged.
        /// </summary>
        private static bool TryVerifyCampaignNewcomer(PendingCheckpointTransferRequest row,
            TypedCheckpointCustody custody, out string refusal) =>
            CampaignNewcomerEntrantRecords.TryVerifyReceived(row?.Attempt, custody,
                out refusal);

        /// <summary>
        /// True while this client's exact modern checkpoint request for
        /// <paramref name="attempt"/> is current and has accepted no offer yet:
        /// the only window in which a running joiner may still be prepared as a
        /// newcomer. An entrant's bootstrap request, which expects its H2, never
        /// qualifies.
        /// </summary>
        internal static bool IsAwaitingCheckpointOfferFor(WorldEntryLoadAttempt attempt)
        {
            PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
            return attempt != null && row != null && ReferenceEquals(row.Attempt, attempt) &&
                row.Request?.Bootstrap == null && row.ExpectedReference == null &&
                row.Admission == null && !row.OfferAccepted && row.IsPassiveCurrent();
        }
    }
}
