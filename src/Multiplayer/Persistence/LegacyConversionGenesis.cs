using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The two publications of a legacy conversion, composed by the same composer a
    /// typed save uses (<c>TryComposeGenesisWithHistory</c> and <c>TryComposeWithHistory</c>)
    /// and published through the publication store's own primitives (a reservation,
    /// the staged and verified candidate, its binding, the journaled publish), never
    /// through the new-game H1 and H2 routes and never through the content-only entry
    /// points of the complete-checkpoint publisher, which production does not reach.
    /// <para>
    /// The first (r1) is a new campaign, revision one, in the conversion's own
    /// fresh store: the verbatim legacy <c>.dat</c> and <c>.info</c> as the native
    /// components, the host's captured record at character revision one, an empty
    /// grant ledger and bootstrap receipts, the host as the whole roster, and the
    /// host's captured position as the one positions row. The second (r2) is its
    /// continuation, derived from the committed r1 alone: the host's record is
    /// re-framed at revision two with its body unchanged (the shape H2 gives a
    /// fresh host), the receipts close the interval from revision one to two, and
    /// the native components, the positions and the grant ledger carry over
    /// byte for byte. Both are pure functions of durable bytes, so a retry after a
    /// crash replays the same candidate under the same operation identity and
    /// adopts or completes whatever the first attempt left.
    /// </para>
    /// Before each publication is bound, the typed admission (the same ports a
    /// typed host checkpoint is judged by) judges the exact staged candidate, so a
    /// legacy save or a captured record the typed load would later refuse is
    /// quarantined here and never published. The typed load judges the bytes once
    /// more when the converted slot is opened.
    /// Nothing here reads the legacy save folder, selects, materializes or marks
    /// anything done.
    /// </summary>
    internal static class LegacyConversionGenesis
    {
        /// <summary>Publishes r1. Idempotent: an already committed identical r1 is adopted.</summary>
        internal static bool TryPublishFirst(string storeRoot, LegacyConversionClaim claim,
            string typedBasename, byte[] datBytes, byte[] infoBytes, LegacyConversionCapture capture,
            CheckpointRootDigestSet rootDigests,
            LegacyConversionAdmissionGate admission, out CampaignRevisionReference first, out string refusal)
        {
            first = null;
            refusal = "the first publication was refused";
            if (string.IsNullOrEmpty(storeRoot) || claim == null || datBytes == null ||
                datBytes.Length == 0 || infoBytes == null || infoBytes.Length == 0 ||
                capture == null || capture.HostSteamId != claim.HostSteamId ||
                !LegacySlotNames.IsClaimSafe(typedBasename))
                return false;
            try
            {
                Guid campaign = claim.CampaignId;
                ulong host = claim.HostSteamId;
                CampaignLineage lineage = null;
                CampaignObligationsBundle obligations = null;
                MutationReceipts receipts = null;
                CompleteCheckpointCharacterRecord record = null;
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capture.GetCapsule(),
                        out CampaignCharacterRecordFrame capturedHostFrame, out _) ||
                    capturedHostFrame == null || capturedHostFrame.SteamId != host ||
                    (capture.GetNativeWitness() != null &&
                     (capturedHostFrame.OwnerHistory == null ||
                      capturedHostFrame.OwnerHistory.OwnerSteamId != host ||
                      !capturedHostFrame.OwnerHistory.MatchesOriginClaim(claim))) ||
                    (capturedHostFrame.OwnerHistory != null &&
                     (capture.GetNativeWitness() == null ||
                      capturedHostFrame.OwnerHistory.OwnerSteamId != host ||
                      !capturedHostFrame.OwnerHistory.MatchesOriginClaim(claim))) ||
                    !CampaignLineage.TryBegin(campaign, out lineage, out _) ||
                    !CampaignObligationsBundle.TryCreate(campaign,
                        GrantEventLedger.CreateEmpty(campaign), ArtifactCustodyLedger.CreateEmptyV2(campaign),
                        out obligations, out _) ||
                    !MutationReceipts.TryCreateBootstrap(lineage, out receipts, out _) ||
                    !CompleteCheckpointCharacterRecord.TryCreate(capture.GetCapsule(),
                        out record, out _) ||
                    record.SteamId != host || record.Revision != 1UL)
                    return Refuse("the first publication's inputs were not admitted", out refusal);

                var rows = new List<CheckpointCharacterPosition>
                {
                    new CheckpointCharacterPosition(host, true, capture.X, capture.Y, capture.Z)
                };
                if (!CheckpointCharacterPositionsCodec.TryEncode(typedBasename, capture.SavedAtUtc, rows,
                        out CheckpointCharacterPositions positions, out _) || positions == null)
                    return Refuse("the host's captured position was not admitted", out refusal);

                if (!CompleteCheckpointBlob.TryCreate(1, datBytes, out CompleteCheckpointBlob dat, out _) ||
                    !CompleteCheckpointBlob.TryCreate(CheckpointNativeMetadata.InfoFormatVersion1,
                        infoBytes, out CompleteCheckpointBlob info, out _) ||
                    !CompleteCheckpointBlob.TryCreate(CheckpointCharacterPositionsCodec.Version,
                        positions.GetEncodedBytes(), out CompleteCheckpointBlob positionsBlob, out _))
                    return Refuse("a native component was not admitted", out refusal);

                if (!CompleteCheckpointComposer.TryComposeGenesisWithHistory(lineage, obligations, dat, info,
                        positionsBlob, receipts, new[] { record }, new[] { host }, rootDigests,
                        out CompleteCheckpointCandidate candidate, out CompleteCheckpointFailure composeFailure))
                    return Refuse("the first publication was not composed (" + composeFailure + ")", out refusal);

                using (candidate)
                {
                    if (!TryPublishCandidate(storeRoot, candidate, null, claim.OperationId, admission,
                            out CampaignRevisionReference committed, out string why))
                        return Refuse("the first publication was not committed (" + why + ")", out refusal);
                    first = committed;
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                first = null;
                return Refuse("the first publication failed safely: " + ex.GetType().Name, out refusal);
            }
        }

        /// <summary>
        /// Publishes r2 from the committed r1: the host's record re-framed at
        /// revision two with nothing changed. Idempotent: an already committed
        /// identical r2 is adopted.
        /// </summary>
        internal static bool TryPublishSecond(string storeRoot, LegacyConversionClaim claim,
            CampaignRevisionReference first, LegacyConversionAdmissionGate admission,
            out CampaignRevisionReference second, out string refusal)
        {
            second = null;
            refusal = "the second publication was refused";
            if (string.IsNullOrEmpty(storeRoot) || claim == null || first == null ||
                first.CampaignId != claim.CampaignId || first.Revision != 1UL)
                return false;
            CheckpointCommittedSnapshot snapshot = null;
            try
            {
                ulong host = claim.HostSteamId;
                if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, first, out snapshot,
                        out CheckpointPublicationFailure openFailure) || snapshot == null ||
                    !snapshot.Reference.Equals(first))
                    return Refuse("the committed first publication could not be reopened (" +
                        openFailure + ")", out refusal);
                CheckpointManifest manifest = snapshot.Manifest;
                if (!TryVerifyFirst(manifest, claim, out refusal)) return false;

                byte[] datBytes = ReadComponent(snapshot, CheckpointComponentKind.NativeData);
                byte[] infoBytes = ReadComponent(snapshot, CheckpointComponentKind.NativeInfo);
                byte[] positionsBytes = ReadComponent(snapshot, CheckpointComponentKind.NativePositions);
                byte[] firstCapsule = ReadCharacter(snapshot, host);
                if (datBytes == null || infoBytes == null || positionsBytes == null || firstCapsule == null)
                    return Refuse("the committed first publication's components could not be read", out refusal);

                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(firstCapsule,
                        out CampaignCharacterRecordFrame firstFrame, out _) || firstFrame == null)
                    return Refuse("the committed host record could not be read", out refusal);
                byte[] body = firstFrame.GetProfileBody();
                if (body == null || body.Length == 0)
                    return Refuse("the committed host record has no body", out refusal);
                if (firstFrame.OwnerHistory != null &&
                    (firstFrame.OwnerHistory.OwnerSteamId != host ||
                     !firstFrame.OwnerHistory.MatchesOriginClaim(claim)))
                    return Refuse("the retained owner history is not bound to this origin claim", out refusal);

                // The host's record advances one revision without new content,
                // exactly as H2 does for a fresh host: same body, empty sidecars.
                if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(host, 2UL, Sha256(body),
                        out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                    !CampaignCharacterRecordCodec.TryEncodeCapsuleAdvancingExactParent(host,
                        firstCapsule, 2UL, CampaignCharacterRecordCodec.FormatOfProfileBody(body),
                        body, CampaignCharacterCapsuleGrantReceipts.CreateEmpty(host, 2UL), artifacts,
                        out CampaignCharacterRecordFrame secondFrame, out _) || secondFrame == null ||
                    !CompleteCheckpointCharacterRecord.TryCreate(secondFrame.GetEncodedBytes(),
                        out CompleteCheckpointCharacterRecord record, out _))
                    return Refuse("the host's record could not be re-framed", out refusal);

                if (!CampaignLineage.TryContinue(first, out CampaignLineage lineage, out _) ||
                    !MutationReceiptParticipantRevision.TryCreate(host, 1UL, 2UL,
                        out MutationReceiptParticipantRevision participant) ||
                    !MutationReceipts.TryCreateClosedInterval(first, lineage,
                        new List<MutationReceiptParticipantRevision> { participant },
                        ActorOperationJournal.CreateEmpty(), ActorOperationTerminalReceiptSet.CreateEmpty(),
                        out MutationReceipts receipts, out _) ||
                    !CampaignGrantAppendStore.TryReadTip(storeRoot, first, out CampaignGrantTip tip, out _) ||
                    tip == null)
                    return Refuse("the second publication's interval could not be closed", out refusal);

                if (!CompleteCheckpointBlob.TryCreate(manifest.NativeData.FormatVersion, datBytes,
                        out CompleteCheckpointBlob dat, out _) ||
                    !CompleteCheckpointBlob.TryCreate(manifest.NativeInfo.FormatVersion, infoBytes,
                        out CompleteCheckpointBlob info, out _) ||
                    !CompleteCheckpointBlob.TryCreate(manifest.NativePositions.FormatVersion, positionsBytes,
                        out CompleteCheckpointBlob positions, out _))
                    return Refuse("a carried component was not admitted", out refusal);

                // The carried native bytes are the parent's, so the parent's digest set describes them.
                if (!CompleteCheckpointComposer.TryComposeWithHistory(lineage, manifest, tip, dat, info,
                        positions, receipts, new[] { record }, new[] { host }, manifest.RootMemberDigests,
                        out CompleteCheckpointCandidate candidate, out CompleteCheckpointFailure composeFailure))
                    return Refuse("the second publication was not composed (" + composeFailure + ")", out refusal);

                using (candidate)
                {
                    // The claim's stage identity is reserved for this publication.
                    if (!TryPublishCandidate(storeRoot, candidate, manifest, claim.StageId, admission,
                            out CampaignRevisionReference committed, out string why))
                        return Refuse("the second publication was not committed (" + why + ")", out refusal);
                    second = committed;
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                second = null;
                return Refuse("the second publication failed safely: " + ex.GetType().Name, out refusal);
            }
            finally
            {
                try { snapshot?.Dispose(); }
                catch (Exception)
                {
                    // Closing a read-only snapshot is never part of the outcome.
                }
            }
        }

        /// <summary>
        /// Proves a committed revision one is this claim's first publication and
        /// nothing else: its campaign, lineage, the exact claimed legacy bytes as
        /// the native components, the host as the one character at revision one
        /// and the one active player. Read-only.
        /// </summary>
        internal static bool TryVerifyFirst(CheckpointManifest manifest, LegacyConversionClaim claim,
            out string refusal)
        {
            refusal = "the stored first publication is not this conversion's";
            if (manifest == null || claim == null || manifest.Lineage == null ||
                manifest.Lineage.Kind != CampaignLineageKind.NewCampaign ||
                manifest.Lineage.Revision != 1UL || manifest.Lineage.Parent != null ||
                manifest.Lineage.CampaignId != claim.CampaignId ||
                manifest.IsFreshEnrollmentBase || manifest.BootstrapPurpose != null ||
                !manifest.HasHistory || !HasClaimedNative(manifest, claim) ||
                manifest.CharacterCount != 1 || manifest.ActivePlayerCount != 1 ||
                manifest.GetActivePlayer(0) != claim.HostSteamId ||
                !manifest.TryGetCharacter(claim.HostSteamId, out CheckpointCharacterReference host) ||
                host == null || host.Revision != 1UL)
                return false;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Proves a committed revision two is this claim's second publication: the
        /// continuation of its exact first, with the same native components, the
        /// host at revision two and the one active player. Read-only.
        /// </summary>
        internal static bool TryVerifySecond(CheckpointManifest manifest, LegacyConversionClaim claim,
            CampaignRevisionReference first, out string refusal)
        {
            refusal = "the stored second publication is not this conversion's";
            if (manifest == null || claim == null || first == null || manifest.Lineage == null ||
                manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                manifest.Lineage.Revision != 2UL || manifest.Lineage.Parent == null ||
                !manifest.Lineage.Parent.Equals(first) ||
                manifest.Lineage.CampaignId != claim.CampaignId ||
                manifest.IsFreshEnrollmentBase || manifest.BootstrapPurpose != null ||
                !manifest.HasHistory || !HasClaimedNative(manifest, claim) ||
                manifest.CharacterCount != 1 || manifest.ActivePlayerCount != 1 ||
                manifest.GetActivePlayer(0) != claim.HostSteamId ||
                !manifest.TryGetCharacter(claim.HostSteamId, out CheckpointCharacterReference host) ||
                host == null || host.Revision != 2UL)
                return false;
            refusal = string.Empty;
            return true;
        }

        private static bool HasClaimedNative(CheckpointManifest manifest, LegacyConversionClaim claim) =>
            manifest.NativeData != null && manifest.NativeInfo != null &&
            manifest.NativeData.FormatVersion == 1 &&
            manifest.NativeInfo.FormatVersion == CheckpointNativeMetadata.InfoFormatVersion1 &&
            LegacyConversionRecordBytes.SameBytes(manifest.NativeData.GetHash(), claim.GetDatSha256()) &&
            LegacyConversionRecordBytes.SameBytes(manifest.NativeInfo.GetHash(), claim.GetInfoSha256());

        internal static byte[] ReadComponent(CheckpointCommittedSnapshot snapshot,
            CheckpointComponentKind kind)
        {
            CheckpointManifest manifest = snapshot.Manifest;
            for (int i = 0; i < manifest.ComponentCount; i++)
            {
                CheckpointComponentReference component = manifest.GetComponent(i);
                if (component.Kind != kind) continue;
                using (Stream source = snapshot.OpenComponentRead(component))
                    return ReadBounded(source, component.Blob.ByteLength);
            }
            return null;
        }

        internal static byte[] ReadCharacter(CheckpointCommittedSnapshot snapshot, ulong steamId)
        {
            if (!snapshot.Manifest.TryGetCharacter(steamId, out CheckpointCharacterReference character) ||
                character == null)
                return null;
            using (Stream source = snapshot.OpenCharacterRead(steamId))
                return ReadBounded(source, character.State.ByteLength);
        }

        private static byte[] ReadBounded(Stream source, ulong declaredLength)
        {
            if (source == null || declaredLength == 0UL || declaredLength > CheckpointManifest.MaxNativeDataBytes)
                return null;
            var bytes = new byte[(int)declaredLength];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = source.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0) return null;
                offset += read;
            }
            return source.ReadByte() < 0 ? bytes : null;
        }

        /// <summary>
        /// Reserves, stages, binds and publishes one composed candidate under one operation
        /// identity, or adopts the exact candidate an earlier attempt already committed. A
        /// head that is neither the candidate nor its exact parent is a conflict, never
        /// overwritten. The stage identity is the operation identity, so a retry reopens
        /// its own surviving stage after the full container verifier accepts it.
        /// </summary>
        private static bool TryPublishCandidate(string storeRoot, CompleteCheckpointCandidate candidate,
            CheckpointManifest exactParentManifest, Guid operationId, LegacyConversionAdmissionGate admission,
            out CampaignRevisionReference committed, out string why)
        {
            committed = null;
            why = "the candidate was refused";
            if (candidate == null || candidate.Manifest == null || candidate.Lineage == null ||
                candidate.Reference == null || operationId == Guid.Empty ||
                !CheckpointManifestCodec.TryGetReference(candidate.Manifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !manifestReference.Equals(candidate.Reference))
                return false;
            bool genesis = candidate.Lineage.Kind == CampaignLineageKind.NewCampaign;
            bool continuation = candidate.Lineage.Kind == CampaignLineageKind.Continue;
            if (!(genesis && candidate.Parent == null && exactParentManifest == null) &&
                !(continuation && candidate.Parent != null && exactParentManifest != null &&
                  CheckpointManifestCodec.TryGetReference(exactParentManifest,
                      out CampaignRevisionReference parentReference, out _) &&
                  parentReference.Equals(candidate.Parent)))
            {
                why = "the candidate's lineage is not a new campaign or the continuation of its exact parent";
                return false;
            }
            if (!candidate.TryMeasureContainer(out long containerBytes) ||
                containerBytes > CompleteCheckpointBudgetPolicy.Default.MaximumContainerBytes)
            {
                why = "the candidate exceeds the checkpoint budget";
                return false;
            }

            Guid campaign = candidate.Reference.CampaignId;
            bool headPresent = CheckpointPublicationStore.TryReadHead(storeRoot, campaign,
                out CampaignRevisionReference existing, out CheckpointPublicationFailure headFailure);
            if (headPresent && existing != null)
            {
                if (existing.Equals(candidate.Reference))
                {
                    // Committed by an earlier attempt: adopt it once its bytes reopen and verify.
                    if (!CheckpointPublicationStore.TryRecoverAndOpenIndexedCurrent(storeRoot, campaign,
                            out CheckpointCommittedSnapshot snapshot, out _, out CheckpointPublicationFailure openFailure) ||
                        snapshot == null)
                    {
                        why = "the committed revision could not be reopened (" + openFailure + ")";
                        return false;
                    }
                    using (snapshot)
                    {
                        if (!snapshot.Reference.Equals(candidate.Reference) || !snapshot.IsOpen ||
                            !snapshot.IsCurrentCommittedHead())
                        {
                            why = "the committed revision is not the current head";
                            return false;
                        }
                    }
                    committed = existing;
                    return true;
                }
                if (!(continuation && existing.Equals(candidate.Parent)))
                {
                    why = "the store's head is neither this candidate nor its parent";
                    return false;
                }
            }
            else if (!headPresent && headFailure != CheckpointPublicationFailure.HeadMissing)
            {
                why = "the store's head could not be read (" + headFailure + ")";
                return false;
            }

            if (!CheckpointPublicationStore.TryReserveBeforeCapture(storeRoot, campaign, operationId, operationId,
                    candidate.Lineage.Kind, candidate.Parent, null,
                    out CheckpointPublicationReservation reservation,
                    out CheckpointPublicationFailure reservationFailure) || reservation == null)
            {
                why = "the operation could not be reserved (" + reservationFailure + ")";
                return false;
            }
            if (!candidate.TryStage(storeRoot, operationId, out CheckpointStagedCandidate staged,
                    out CheckpointStagingFailure stagingFailure) || staged == null)
            {
                why = "the candidate could not be staged (" + stagingFailure + ")";
                return false;
            }
            using (staged)
            {
                // The typed admission judges the exact verified stage a head would name, before the
                // stage is bound or promoted: a refusal leaves no intent and no head behind.
                if (admission != null && !admission.TryAdmit(staged, exactParentManifest, out why))
                    return false;
                if (!CheckpointPublicationStore.TryBindCandidate(storeRoot, reservation, staged,
                        out CheckpointPublicationFailure bindFailure))
                {
                    why = "the staged candidate could not be bound (" + bindFailure + ")";
                    return false;
                }
                if (!CheckpointPublicationStore.TryPublish(storeRoot, staged, exactParentManifest, candidate.Parent,
                        candidate.CopyActiveRoster(), candidate.CopyPreparedActiveCharacters(), operationId,
                        out CampaignRevisionReference published, out CheckpointPublicationFailure publishFailure) ||
                    published == null || !published.Equals(candidate.Reference))
                {
                    why = "the publication was refused (" + publishFailure + ")";
                    return false;
                }
                committed = published;
            }
            why = string.Empty;
            return true;
        }

        private static byte[] Sha256(byte[] value) => LegacySlotEvidence.Sha256(value);

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }
    }
}
