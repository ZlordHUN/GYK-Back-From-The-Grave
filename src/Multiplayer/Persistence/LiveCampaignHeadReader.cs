using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Closed reasons a live campaign-head read refused.</summary>
    internal enum LiveCampaignHeadFailure : byte
    {
        None,
        InvalidInput,
        EnrollmentNotCurrent,
        HeadUnavailable,
        HeadMismatch
    }

    /// <summary>
    /// Composes one active enrollment with the campaign's exact currently
    /// selected store and committed head.
    /// <para>
    /// The enrollment's admitted reference is admission evidence only. A later
    /// selection or publication may have advanced or replaced the head, so this
    /// reader re-reads the head under the publication store's catalog/store
    /// leases and refuses if the enrollment stops being current before or after
    /// the read. It returns a plain reference, not session authority: the caller
    /// must still authenticate the actor and recheck the head immediately before
    /// its mutation.
    /// </para>
    /// </summary>
    internal static class LiveCampaignHeadReader
    {
        /// <summary>
        /// Reads the current head for <paramref name="admittedHead"/>'s campaign
        /// while <paramref name="enrollmentCurrent"/> stays true. The fence is
        /// evaluated before and after the storage read; an exception from it is a
        /// refusal, never a success.
        /// </summary>
        internal static bool TryRead(TypedCheckpointCustody admittedHead,
            Func<bool> enrollmentCurrent, out CampaignRevisionReference head,
            out LiveCampaignHeadFailure failure)
        {
            head = null;
            failure = LiveCampaignHeadFailure.InvalidInput;
            if (admittedHead == null || enrollmentCurrent == null) return false;

            failure = LiveCampaignHeadFailure.EnrollmentNotCurrent;
            if (!IsCurrent(enrollmentCurrent)) return false;

            failure = LiveCampaignHeadFailure.HeadUnavailable;
            if (!admittedHead.TryReadCurrentHead(
                    out CampaignRevisionReference observed) || observed == null)
                return false;

            failure = LiveCampaignHeadFailure.HeadMismatch;
            if (observed.CampaignId != admittedHead.SelectedReference.CampaignId)
                return false;

            failure = LiveCampaignHeadFailure.EnrollmentNotCurrent;
            if (!IsCurrent(enrollmentCurrent)) return false;

            head = observed;
            failure = LiveCampaignHeadFailure.None;
            return true;
        }

        /// <summary>Short token for logs. Never includes caller-controlled text.</summary>
        internal static string Describe(LiveCampaignHeadFailure failure)
        {
            switch (failure)
            {
                case LiveCampaignHeadFailure.None: return "none";
                case LiveCampaignHeadFailure.InvalidInput: return "invalid_input";
                case LiveCampaignHeadFailure.EnrollmentNotCurrent:
                    return "enrollment_not_current";
                case LiveCampaignHeadFailure.HeadUnavailable:
                    return "head_unavailable";
                case LiveCampaignHeadFailure.HeadMismatch: return "head_mismatch";
                default: return "unknown";
            }
        }

        private static bool IsCurrent(Func<bool> enrollmentCurrent)
        {
            try { return enrollmentCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
