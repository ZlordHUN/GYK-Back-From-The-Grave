using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Why an ordinary-return admission did not produce installed evidence.</summary>
    internal enum ReturningCharacterReturnFailure : byte
    {
        None,
        InvalidInput,
        NoRecordedClaim,
        StoreUnavailable,
        HeadUnavailable,
        PreparationRefused,
        AdmissionRefused
    }

    /// <summary>
    /// The ordinary-return caller seam. It composes the existing selector,
    /// preparer and install admission for one authenticated actor at one exact
    /// committed head, using only a publication store the caller already holds.
    /// <para>
    /// It performs no network access, authenticates nothing by itself and
    /// installs no profile. A caller must supply its own authenticated actor and
    /// an opaque accepted-session token it rechecks, and must recheck <see cref="ReturningCharacterInstallAdmission.IsCurrent"/>
    /// at the actual install boundary. A claim recorded at an older head is
    /// refused by the preparer exactly as before: a client that has not observed
    /// the newer head cannot prepare against it.
    /// </para>
    /// </summary>
    internal static class ReturningCharacterOrdinaryReturn
    {
        /// <summary>
        /// Selects, prepares and admits the exact committed record for one
        /// returning character at the store's current head. The returned
        /// preparation and admission are owned by the caller.
        /// </summary>
        internal static bool TryAdmit(string publicationRoot, Guid campaignId,
            CampaignRevisionReference expectedHead, ulong steamId,
            CharacterRecordLineage recordedClaim, object exactOwner,
            object sessionToken, object nativeTarget, Func<bool> callerIsStillLive,
            ReturningProfileBodyAdmission admitProfileBody,
            out ReturningCharacterRecordPreparation preparation,
            out ReturningCharacterInstallAdmission admission,
            out ReturningCharacterReturnFailure failure,
            out ReturningCharacterCandidateFailure candidateFailure,
            out ReturningCharacterInstallFailure installFailure)
        {
            preparation = null;
            admission = null;
            failure = ReturningCharacterReturnFailure.InvalidInput;
            candidateFailure = ReturningCharacterCandidateFailure.InvalidInput;
            installFailure = ReturningCharacterInstallFailure.InvalidInput;
            if (string.IsNullOrEmpty(publicationRoot) || campaignId == Guid.Empty ||
                expectedHead == null || expectedHead.CampaignId != campaignId ||
                steamId == 0UL || recordedClaim == null || exactOwner == null ||
                sessionToken == null || nativeTarget == null ||
                callerIsStillLive == null || admitProfileBody == null)
                return false;

            if (!ReturningCharacterRecordPreparer.TryPrepare(publicationRoot,
                    campaignId, steamId, recordedClaim, exactOwner,
                    callerIsStillLive, out preparation, out candidateFailure) ||
                preparation == null)
            {
                preparation = null;
                failure = ReturningCharacterReturnFailure.PreparationRefused;
                return false;
            }

            // The store's selected head must be the exact head the caller's
            // load context named (the selection anchor), not a head derived
            // from the claim or from a save hash.
            if (!CharacterRecordCarryForward.SameExactReference(preparation.Head,
                    expectedHead))
            {
                preparation.Dispose();
                preparation = null;
                failure = ReturningCharacterReturnFailure.HeadUnavailable;
                return false;
            }

            if (!ReturningCharacterInstallAdmission.TryAdmit(preparation, exactOwner,
                    campaignId, preparation.Head, steamId, sessionToken,
                    nativeTarget, callerIsStillLive, admitProfileBody,
                    out admission, out installFailure) || admission == null)
            {
                admission = null;
                failure = ReturningCharacterReturnFailure.AdmissionRefused;
                return false;
            }

            failure = ReturningCharacterReturnFailure.None;
            return true;
        }

        internal static string Describe(ReturningCharacterReturnFailure failure)
        {
            switch (failure)
            {
                case ReturningCharacterReturnFailure.None: return "none";
                case ReturningCharacterReturnFailure.InvalidInput: return "invalid_input";
                case ReturningCharacterReturnFailure.NoRecordedClaim: return "no_recorded_claim";
                case ReturningCharacterReturnFailure.StoreUnavailable: return "store_unavailable";
                case ReturningCharacterReturnFailure.HeadUnavailable: return "head_unavailable";
                case ReturningCharacterReturnFailure.PreparationRefused: return "preparation_refused";
                case ReturningCharacterReturnFailure.AdmissionRefused: return "admission_refused";
                default: return "unknown";
            }
        }
    }
}
