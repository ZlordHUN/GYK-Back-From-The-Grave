using System;
using BepInEx;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Shipped-manager ordinary-return admission and serialization seam. It
        /// admits the exact committed record for this character at the head the
        /// client's selected replica store names, then parses its exact frame
        /// into a profile for the existing preparation path. This proves
        /// admission and serialization only; it does not perform a native
        /// character install.
        /// <para>
        /// The campaign and expected head come from the selected store
        /// (<see cref="ActiveCampaignSelectionRecord.AnchorReference"/>), never
        /// from the recorded claim; the claim must name that exact anchor. The
        /// selected store and its head are rechecked after the admission. The
        /// session token is the pinned <c>ProfileCommitScope</c> of this load
        /// (host, lobby, session generation and world/save/player roots) and the
        /// admission is bound to the prepared character continuation; the
        /// caller's <paramref name="isCurrent"/> predicate is the authentication
        /// authority, and the admission only rechecks those exact objects. The
        /// continuation binding does not authorize installation by this helper.
        /// </para>
        /// </summary>
        partial void TryAdmitReturningCharacterAtLocalReplica(string prefix,
            string normalizedHash, SteamIdCharacterHandle handle,
            CharacterHandleContinuation characterContinuation, object sessionToken,
            Func<bool> isCurrent, ref bool admitted, ref JoinerProfile admittedProfile,
            ref string refusal)
        {
            admitted = false;
            admittedProfile = null;
            refusal = string.Empty;
            try
            {
                if (handle == null || handle.SteamId == 0UL ||
                    characterContinuation == null || sessionToken == null ||
                    isCurrent == null || !isCurrent())
                {
                    refusal = "the character preparation is no longer current";
                    return;
                }
                if (!TryGetRecordedReturningClaim(prefix, handle, isCurrent,
                        out CharacterRecordLineage claim) || claim == null)
                {
                    refusal = "no recorded campaign-head claim exists for this character";
                    return;
                }

                string saveFolder;
                try { saveFolder = PlatformSpecific.GetSaveFolder(); }
                catch (Exception)
                {
                    refusal = "the native save folder is unavailable";
                    return;
                }
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(saveFolder,
                        out string catalogRoot))
                {
                    refusal = "the checkpoint catalog root is unavailable";
                    return;
                }
                if (!ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                        claim.Head.CampaignId,
                        CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                        out ActiveCampaignSelectionRecord selection, out _) ||
                    selection == null)
                {
                    refusal = "the recorded campaign has no selected local store";
                    return;
                }
                // The load context is the selected store, not the claim. The
                // claim may only name that exact anchor; its campaign is used
                // solely to locate the selection, never as authority.
                if (!CharacterRecordCarryForward.SameExactReference(claim.Head,
                        selection.AnchorReference))
                {
                    refusal = "the recorded claim does not name the selected campaign anchor";
                    return;
                }
                // The pinned ProfileCommitScope is the real accepted load
                // session (host, lobby, session generation, world/save/player
                // roots); it is the token this admission rechecks.
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                    catalogRoot, selection.StoreId);
                if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                        selection.CampaignId, out CampaignRevisionReference storeHead,
                        out _) || storeHead == null ||
                    !storeHead.Equals(selection.AnchorReference))
                {
                    refusal = "the selected store head differs from its anchor";
                    return;
                }

                object owner = new object();
                ReturningProfileBodyAdmission admitBody = (actor, revision, format, body) =>
                    actor == handle.SteamId && revision == claim.CharacterRevision &&
                    CampaignCharacterRecordCodec.IsSupportedProfileFormatVersion(format) && body != null &&
                    body.Length > 0 && isCurrent != null && isCurrent();

                ReturningCharacterRecordPreparation preparation = null;
                ReturningCharacterInstallAdmission admission = null;
                try
                {
                    if (!ReturningCharacterOrdinaryReturn.TryAdmit(storeRoot,
                            selection.CampaignId, selection.AnchorReference,
                            handle.SteamId, claim, owner, sessionToken,
                            characterContinuation, isCurrent, admitBody,
                            out preparation, out admission,
                            out ReturningCharacterReturnFailure failure,
                            out ReturningCharacterCandidateFailure candidateFailure,
                            out ReturningCharacterInstallFailure installFailure) ||
                        admission == null)
                    {
                        refusal = "the committed record could not be admitted (" +
                            ReturningCharacterOrdinaryReturn.Describe(failure) + ":" +
                            candidateFailure + "/" + installFailure + ")";
                        return;
                    }
                    // Recheck the exact selection and its head after the
                    // admission callbacks; a changed selection invalidates the
                    // admission and the prepared bytes.
                    if (!ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                            selection.CampaignId,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                            out ActiveCampaignSelectionRecord recheck, out _) ||
                        recheck == null || !selection.ExactlyEquals(recheck) ||
                        !CheckpointPublicationStore.TryReadHead(storeRoot,
                            selection.CampaignId, out CampaignRevisionReference recheckHead,
                            out _) || recheckHead == null ||
                        !recheckHead.Equals(selection.AnchorReference))
                    {
                        refusal = "the selected store or its head changed during return admission";
                        return;
                    }
                    if (!admission.IsCurrent() ||
                        !admission.IsBoundTo(owner, selection.CampaignId,
                            preparation.Head, sessionToken, characterContinuation))
                    {
                        refusal = "the admitted record lost its exact owner/head/session binding";
                        return;
                    }
                    if (!isCurrent())
                    {
                        refusal = "the character preparation changed during return admission";
                        return;
                    }
                    // Parse the exact admitted frame (v1 or v2) so grant receipts
                    // and artifact projections are not re-encoded away. The
                    // profile's own format is preserved by BindToRevision.
                    if (!JoinerProfile.TryDeserializeCheckpointCharacter(
                            admission.GetFrameBytes(), handle.SteamId, isCurrent,
                            out JoinerProfile parsed, out _) || parsed == null ||
                        !parsed.IsBoundToCharacter(handle))
                    {
                        refusal = "the exact admitted frame could not be parsed as this character's profile";
                        return;
                    }
                    parsed.BindToRevision(normalizedHash, null, true);
                    if (!parsed.IsBoundToRevision(normalizedHash))
                    {
                        refusal = "the admitted record could not be bound to the received save revision";
                        return;
                    }
                    admittedProfile = parsed;
                    admitted = true;
                    // The admitted checkpoint body is lineage-free by design.
                    // Carry the verified return head forward with the exact
                    // claimed revision and digest so the next profile commit
                    // writes a recorded claim for the next ordinary return.
                    RememberVerifiedCampaignHead(preparation.Head,
                        claim.CharacterRevision, claim.GetCharacterDigest());
                }
                finally
                {
                    try { admission?.Dispose(); } catch (Exception) { }
                    try { preparation?.Dispose(); } catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                admitted = false;
                admittedProfile = null;
                refusal = "the return admission failed safely (" +
                    ex.GetType().Name + ")";
            }
        }
    }
}
