using System;
using System.IO;
using BepInEx;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Shipped typed-entry ordinary-return hook. It runs the same
        /// prepare/admit chain against the selected replica store the received
        /// materialization names, requires the exact received record bytes, and
        /// hands the admitted profile to the typed native install. Any refusal
        /// falls back to the received checkpoint's own exact capsule.
        /// </summary>
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
        internal static int TypedReturnAttemptsForTest;
        // Installing admits only. A phase-A probe counts in TypedReturnProbesForTest.
        internal static int TypedReturnAdmissionsForTest;
        internal static int TypedReturnProbesForTest;
        internal static string TypedReturnLastRefusalForTest = string.Empty;
#endif

        partial void TryAdmitTypedReturningEntry(
            SaveTransferManager.ReceivedTypedEntryMaterialization materialization,
            SteamIdCharacterHandle handle, CharacterHandleContinuation continuation,
            int destinationWorldSeed, byte[] exactCapsuleBytes,
            CampaignRevisionReference exactReference,
            Func<bool> isCurrent, ref bool admitted,
            ref JoinerProfile admittedProfile, ref string refusal)
        {
            admitted = false;
            admittedProfile = null;
            refusal = string.Empty;
            try
            {
                if (materialization == null || handle == null ||
                    continuation == null || exactCapsuleBytes == null ||
                    exactReference == null || destinationWorldSeed < 0 ||
                    isCurrent == null || !isCurrent() ||
                    !SteamIdCharacterResolver.TryResume(continuation,
                        out SteamIdCharacterHandle resumed, out _) ||
                    !ReferenceEquals(resumed, handle))
                {
                    refusal = "the typed entry source, actor or native target is no longer current";
                    return;
                }
                if (materialization.Selection == null ||
                    materialization.SelectedStoreId == Guid.Empty ||
                    materialization.Session == null ||
                    materialization.Reference == null ||
                    !exactReference.Equals(materialization.Reference))
                {
                    refusal = "the typed entry has no exact selected store or session";
                    return;
                }
                // The live native save may still carry the prior world's seed
                // until handoff. Resolve from the incoming typed custody seed,
                // and keep the claim lookup read-only when the config directory
                // does not already exist.
                if (!Directory.Exists(Paths.ConfigPath) || !isCurrent())
                {
                    refusal = "the returning-claim profile directory is unavailable";
                    return;
                }
                string profilePrefix = ResolveProfilePrefix(destinationWorldSeed,
                    handle, isCurrent);
                if (string.IsNullOrEmpty(profilePrefix) || !isCurrent() ||
                    !TryGetRecordedReturningClaim(profilePrefix, handle, isCurrent,
                        out CharacterRecordLineage claim) || claim == null)
                {
                    refusal = "no recorded campaign-head claim exists for this character";
                    return;
                }
                if (!materialization.Reference.Equals(
                        materialization.Selection.AnchorReference) ||
                    !CharacterRecordCarryForward.SameExactReference(claim.Head,
                        materialization.Selection.AnchorReference))
                {
                    refusal = "the recorded claim does not name the typed entry's selected anchor";
                    return;
                }
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        materialization.NativeSaveFolder, out string catalogRoot))
                {
                    refusal = "the typed entry checkpoint catalog is unavailable";
                    return;
                }
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                    catalogRoot, materialization.SelectedStoreId);
                if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                        materialization.Selection.CampaignId,
                        out CampaignRevisionReference storeHead, out _) ||
                    storeHead == null ||
                    !storeHead.Equals(materialization.Selection.AnchorReference))
                {
                    refusal = "the typed entry replica store is not at the received head";
                    return;
                }

                object owner = new object();
                ReturningProfileBodyAdmission admitBody = (actor, revision, format, body) =>
                    actor == handle.SteamId && revision == claim.CharacterRevision &&
                    CampaignCharacterRecordCodec.IsSupportedProfileFormatVersion(format) && body != null &&
                    body.Length > 0 && isCurrent();

                ReturningCharacterRecordPreparation preparation = null;
                ReturningCharacterInstallAdmission admission = null;
                try
                {
                    if (!ReturningCharacterOrdinaryReturn.TryAdmit(storeRoot,
                            materialization.Selection.CampaignId,
                            materialization.Selection.AnchorReference,
                            handle.SteamId, claim, owner, materialization.Session,
                            continuation, isCurrent, admitBody,
                            out preparation, out admission,
                            out ReturningCharacterReturnFailure failure,
                            out ReturningCharacterCandidateFailure candidateFailure,
                            out ReturningCharacterInstallFailure installFailure) ||
                        admission == null)
                    {
                        refusal = "the typed entry committed record was not admitted (" +
                            ReturningCharacterOrdinaryReturn.Describe(failure) + ":" +
                            candidateFailure + "/" + installFailure + ")";
                        return;
                    }
                    if (!admission.IsCurrent() ||
                        !admission.IsBoundTo(owner,
                            materialization.Selection.CampaignId, preparation.Head,
                            materialization.Session, continuation))
                    {
                        refusal = "the typed entry admission lost its exact session or target";
                        return;
                    }
                    byte[] admittedFrame = admission.GetFrameBytes();
                    if (!TypedCheckpointBytesEqual(admittedFrame, exactCapsuleBytes))
                    {
                        refusal = "the typed entry store record differs from the received record";
                        return;
                    }
                    if (!JoinerProfile.TryDeserializeCheckpointCharacter(admittedFrame,
                            handle.SteamId, isCurrent,
                            out JoinerProfile parsed, out _) || parsed == null ||
                        !parsed.IsBoundToCharacter(handle) || !isCurrent())
                    {
                        refusal = "the typed entry admitted frame could not be parsed for this character";
                        return;
                    }
                    ReturningEntryMode mode = returningEntryMode;
                    ReturningEntryProbe probe = returningEntryProbe;
                    if (mode == ReturningEntryMode.LocalInstall)
                    {
                        // Phase B re-runs the admit on fresh state. The local record
                        // installs only if it still builds the claim the host verified.
                        if (probe?.ExpectedClaimPayload == null ||
                            !TryBuildReturningClaimPayload(claim, handle,
                                materialization.Selection.CampaignId, out byte[] rerun) ||
                            rerun == null ||
                            !TypedCheckpointBytesEqual(rerun, probe.ExpectedClaimPayload))
                        {
                            refusal = "the re-run claim no longer matches the host-verified claim";
                            return;
                        }
                    }
                    if (mode == ReturningEntryMode.Probe)
                    {
                        // Phase A records the candidate and nothing else: no head memo,
                        // no install. The caller decides the outcome after the decision.
                        if (probe == null ||
                            !TryBuildReturningClaimPayload(claim, handle,
                                materialization.Selection.CampaignId, out byte[] candidate) ||
                            candidate == null ||
                            !TryDescribeVerifiedSource(parsed.SourceCapsuleCustody,
                                out ulong servedRevision, out byte[] servedDigest) ||
                            servedDigest == null)
                        {
                            refusal = "the candidate has no claim or verified served source";
                            return;
                        }
                        probe.ClaimPayload = candidate;
                        probe.ServedRevision = servedRevision;
                        probe.ServedDigest = servedDigest;
                        probe.Candidate = true;
                    }
                    admittedProfile = parsed;
                    admitted = true;
                    if (mode != ReturningEntryMode.Probe)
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
                refusal = "the typed entry return admission failed safely (" +
                    ex.GetType().Name + ")";
            }
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            finally
            {
                TypedReturnAttemptsForTest++;
                if (admitted && returningEntryMode == ReturningEntryMode.Probe)
                    TypedReturnProbesForTest++;
                else if (admitted) TypedReturnAdmissionsForTest++;
                TypedReturnLastRefusalForTest = refusal ?? string.Empty;
            }
#endif
        }

        /// <summary>
        /// The 105-byte claim this client's own record makes for the agreed
        /// campaign. It is the only claim the phase-A probe builds and the
        /// phase-B re-run checks against; it never reads the loaded world.
        /// </summary>
        private static bool TryBuildReturningClaimPayload(CharacterRecordLineage claim,
            SteamIdCharacterHandle handle, Guid agreedCampaign, out byte[] payload)
        {
            payload = null;
            if (claim == null || handle == null || agreedCampaign == Guid.Empty ||
                !ReturningPeerClaim.TryCreateForIncoming(claim, handle.SteamId,
                    agreedCampaign, out byte[] built) || built == null)
                return false;
            payload = built;
            return true;
        }
    }
}
