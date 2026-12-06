using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Why typed publication of a complete checkpoint was refused before any head
    /// moved. The first group concerns the publication evidence (the sealed
    /// stopped-save cut and the live authority fence); the second concerns the
    /// staged bytes themselves. None of these names carries payload content.
    /// </summary>
    internal enum CompleteCheckpointAdmissionFailure : byte
    {
        None = 0,

        // The publication evidence.
        EvidenceMissing,
        UnsupportedLineage,
        LedgerTipUnbound,
        CutCampaignMismatch,
        CutHeadMismatch,
        CutRosterMismatch,
        CutRecordMismatch,
        AuthorityNotCurrent,

        /// <summary>The publisher was asked under another operation than the evidence names.</summary>
        OperationMismatch,

        /// <summary>The evidence's native target is not a target of this lineage.</summary>
        NativeTargetMismatch,

        // The staged bytes.
        InvalidInput,
        StagedPayloadInvalid,
        ObligationsRefused,
        ReceiptsRefused,
        PositionsRefused,
        CharacterRecordRefused,
        CharacterBindingMismatch,
        CharacterNotFormat18,
        CharacterOutcomeRefused,
        ArtifactClosureUnavailable,
        ArtifactClosureRefused,
        NativeInfoRefused,
        NativeSaveRefused,
        AdmissionFault
    }

    /// <summary>
    /// One typed refusal a caller can report. <see cref="Detail"/> is short
    /// code-owned diagnostic text from the refusing check, never a payload
    /// excerpt, and is bounded.
    /// </summary>
    internal sealed class CompleteCheckpointAdmissionRefusal
    {
        internal const int MaximumDetailCharacters = 512;

        internal CompleteCheckpointAdmissionRefusal(
            CompleteCheckpointAdmissionFailure failure, ulong characterSteamId = 0UL,
            string detail = null)
        {
            Failure = failure;
            CharacterSteamId = characterSteamId;
            Detail = detail == null ? string.Empty
                : detail.Length > MaximumDetailCharacters
                    ? detail.Substring(0, MaximumDetailCharacters) : detail;
        }

        internal CompleteCheckpointAdmissionFailure Failure { get; }

        /// <summary>
        /// The character whose record was refused; zero when the refusal is not
        /// about one record.
        /// </summary>
        internal ulong CharacterSteamId { get; }

        internal string Detail { get; }
    }

    /// <summary>
    /// The injected typed-admission seam of <see cref="CompleteCheckpointPublisher"/>.
    /// It judges the exact verified stage that is about to be promoted, never a
    /// rebuilt copy, and must have no effect on the store, the stage or any head.
    /// A false result, a null or empty refusal, or an exception all stop the
    /// publication before its durable intent exists.
    /// </summary>
    internal interface ICompleteCheckpointTypedAdmission
    {
        /// <param name="staged">The verified stage: the bytes a head would name.</param>
        /// <param name="exactParentManifest">The exact parent of a continuation.</param>
        /// <param name="isCurrent">
        /// The publication authority fence. It is passive: it must not take the
        /// publication lease or touch the store.
        /// </param>
        bool TryAdmit(CheckpointStagedCandidate staged,
            CheckpointManifest exactParentManifest, Func<bool> isCurrent,
            out CompleteCheckpointAdmissionRefusal refusal);
    }

    /// <summary>
    /// Native GameSave admission. The staged bytes are handed over exactly as
    /// stored; a production adapter runs the bounded binary preflight under the
    /// native decode permit (see <see cref="NativeSavePreflightAdmission"/>).
    /// </summary>
    internal interface ICompleteCheckpointNativeSaveAdmission
    {
        bool TryAdmit(byte[] exactNativeData, Func<bool> isCurrent, out string refusal);
    }

    /// <summary>
    /// Format-18 character-body admission, with the same shape as the typed
    /// capsule read that <c>TypedCheckpointReader</c> uses: it decodes the
    /// opaque frame, admits the profile body for the expected owner, reports the
    /// profile position the body carries, and reports whether the body carried
    /// exact mixed-stat residuals (format 18). The standard admission requires a
    /// position for every record and compares it to the staged positions row.
    /// </summary>
    internal interface ICompleteCheckpointCharacterAdmission
    {
        bool TryAdmit(byte[] exactRecord, ulong expectedSteamId, Func<bool> isCurrent,
            out CampaignCharacterRecordFrame frame, out CheckpointCharacterPosition position,
            out bool hasExactResiduals, out CampaignCharacterRecordFailure failure);
    }

    /// <summary>
    /// The standard typed admission of a staged complete checkpoint. It reads
    /// every judged component from the staged container itself, requires the
    /// bytes to match the manifest's content address, and admits, in order:
    /// the obligations component, the mutation receipts (through
    /// <see cref="TypedCheckpointReader.ValidateMutationReceipts"/>), the native
    /// positions (through <see cref="TypedCheckpointReader.ValidatePositionDescriptors"/>),
    /// every character record (through the injected body admission, then against
    /// its manifest descriptor, with a format-18 body required for an active
    /// member), each body's saved position against its staged positions row,
    /// each version-2 body's outcome sections (its grant receipts must resolve in
    /// the staged grant ledger and its artifact projection rows must match the
    /// staged artifact custody ledger), the native info descriptor's declared
    /// schema (one of the formats the typed reader supports) and the native
    /// GameSave (through the injected native admission).
    /// <para>
    /// The injected native artifact-evidence provider receives the staged
    /// manifest, the exact staged GameSave bytes, the saved host and one capsule
    /// snapshot per staged character; it must decode those exact bytes and supply
    /// the native world-item nodes and the saved-host shadow. The admission binds
    /// the evidence to the staged native descriptor and runs
    /// <see cref="ArtifactProjectionClosure.TryValidateContent"/> itself. When no
    /// provider is supplied, any checkpoint carrying artifact evidence is refused
    /// explicitly: publication never assumes the native world is empty.
    /// </para>
    /// <para>
    /// The native info content (its game-bound schema decode), the version-1
    /// capsule reentry rule and the cross-component checks that need a decoded
    /// GameSave are not judged here.
    /// </para>
    /// </summary>
    internal sealed class CompleteCheckpointTypedAdmission : ICompleteCheckpointTypedAdmission
    {
        private readonly ICompleteCheckpointNativeSaveAdmission nativeSave;
        private readonly ICompleteCheckpointCharacterAdmission records;
        private readonly ICompleteCheckpointNativeArtifactEvidenceProvider artifactEvidence;

        private CompleteCheckpointTypedAdmission(
            ICompleteCheckpointNativeSaveAdmission ownedNativeSave,
            ICompleteCheckpointCharacterAdmission ownedRecords,
            ICompleteCheckpointNativeArtifactEvidenceProvider ownedArtifactEvidence)
        {
            nativeSave = ownedNativeSave;
            records = ownedRecords;
            artifactEvidence = ownedArtifactEvidence;
        }

        internal static bool TryCreate(ICompleteCheckpointNativeSaveAdmission nativeSave,
            ICompleteCheckpointCharacterAdmission records,
            out CompleteCheckpointTypedAdmission admission)
            => TryCreate(nativeSave, records, null, out admission);

        internal static bool TryCreate(ICompleteCheckpointNativeSaveAdmission nativeSave,
            ICompleteCheckpointCharacterAdmission records,
            ICompleteCheckpointNativeArtifactEvidenceProvider artifactEvidence,
            out CompleteCheckpointTypedAdmission admission)
        {
            admission = null;
            if (nativeSave == null || records == null) return false;
            admission = new CompleteCheckpointTypedAdmission(nativeSave, records,
                artifactEvidence);
            return true;
        }

        public bool TryAdmit(CheckpointStagedCandidate staged,
            CheckpointManifest exactParentManifest, Func<bool> isCurrent,
            out CompleteCheckpointAdmissionRefusal refusal)
        {
            refusal = null;
            if (staged == null || isCurrent == null)
            {
                refusal = Refusal(CompleteCheckpointAdmissionFailure.InvalidInput);
                return false;
            }
            try
            {
                CheckpointManifest manifest = staged.Manifest;
                if (manifest == null || staged.Reference == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference reference, out _) ||
                    !reference.Equals(staged.Reference) ||
                    manifest.ComponentCount != 5 + manifest.CharacterCount)
                {
                    refusal = Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                        detail: "the staged manifest is not the staged reference");
                    return false;
                }

                // The declared native info schema is a manifest descriptor, not
                // native content: the reader refuses an unsupported format before
                // it decodes anything, so publication must refuse the same staged
                // manifest before a head exists. The game-bound metadata decode
                // stays outside this seam.
                if (manifest.NativeInfo == null ||
                    !CheckpointNativeMetadata.IsSupportedInfoFormatVersion(
                        manifest.NativeInfo.FormatVersion))
                {
                    refusal = Refusal(CompleteCheckpointAdmissionFailure.NativeInfoRefused,
                        detail: "unsupported native info format");
                    return false;
                }

                // Cheapest first: the native GameSave walk runs last. The positions
                // are decoded once and passed to the character admission so every
                // body's own saved position is compared to its staged row, and the
                // character admission also freezes the artifact-capsule snapshots
                // the native closure seam must judge.
                var capsules = new ArtifactProjectionCapsuleSnapshot[0];
                var frames = new CampaignCharacterRecordFrame[0];
                bool hasArtifactRows = false;
                refusal = AdmitObligations(staged, manifest,
                    out CampaignObligationsBundle obligations);
                if (refusal == null)
                    refusal = AdmitReceipts(staged, manifest, exactParentManifest);
                CheckpointCharacterPositions positions = null;
                if (refusal == null)
                    refusal = TryReadPositions(staged, manifest, out positions);
                if (refusal == null)
                    refusal = AdmitCharacters(staged, manifest, obligations, positions,
                        exactParentManifest, isCurrent, out capsules, out frames,
                        out hasArtifactRows);
                byte[] nativeData = null;
                if (refusal == null)
                    refusal = AdmitNativeSave(staged, manifest, isCurrent, out nativeData);
                if (refusal == null)
                    refusal = AdmitArtifactClosure(manifest, obligations, positions, capsules,
                        hasArtifactRows, nativeData, frames, isCurrent);
                return refusal == null;
            }
            catch (Exception)
            {
                refusal = Refusal(CompleteCheckpointAdmissionFailure.AdmissionFault);
                return false;
            }
        }

        private static CompleteCheckpointAdmissionRefusal AdmitObligations(
            CheckpointStagedCandidate staged, CheckpointManifest manifest,
            out CampaignObligationsBundle obligations)
        {
            obligations = null;
            CheckpointComponentReference component =
                manifest.GetComponent((int)CheckpointComponentKind.GrantLedger);
            if (component == null || component.Kind != CheckpointComponentKind.GrantLedger ||
                !TryReadExact(staged, component, CheckpointManifest.MaxGrantLedgerBytes,
                    out byte[] bytes))
                return Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                    detail: "the obligations component is unreadable");
            if (component.Blob.FormatVersion != CampaignObligationsCodec.Version)
                return Refusal(CompleteCheckpointAdmissionFailure.ObligationsRefused,
                    detail: "unsupported obligations format");
            if (!CampaignObligationsCodec.TryDecode(bytes,
                    out obligations,
                    out CampaignObligationsFailure failure) || obligations == null)
                return Refusal(CompleteCheckpointAdmissionFailure.ObligationsRefused,
                    detail: "obligations " + failure);
            if (obligations.CampaignId != manifest.Lineage.CampaignId)
                return Refusal(CompleteCheckpointAdmissionFailure.ObligationsRefused,
                    detail: "obligations belong to another campaign");
            return null;
        }

        private static CompleteCheckpointAdmissionRefusal AdmitReceipts(
            CheckpointStagedCandidate staged, CheckpointManifest manifest,
            CheckpointManifest exactParentManifest)
        {
            CheckpointComponentReference component =
                manifest.GetComponent((int)CheckpointComponentKind.MutationReceipts);
            if (component == null ||
                component.Kind != CheckpointComponentKind.MutationReceipts ||
                !TryReadExact(staged, component, CheckpointManifest.MaxMutationReceiptsBytes,
                    out byte[] bytes))
                return Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                    detail: "the mutation receipts component is unreadable");
            if (!MutationReceiptsCodec.TryDecode(bytes, out MutationReceipts receipts,
                    out MutationReceiptsFailure failure) || receipts == null)
                return Refusal(CompleteCheckpointAdmissionFailure.ReceiptsRefused,
                    detail: "mutation receipts " + failure);
            if (receipts.EncodingVersion != component.Blob.FormatVersion ||
                !receipts.TryValidateOuterLineage(manifest.Lineage, out _) ||
                !TypedCheckpointReader.ValidateMutationReceipts(manifest,
                    exactParentManifest, receipts))
                return Refusal(CompleteCheckpointAdmissionFailure.ReceiptsRefused,
                    detail: "mutation receipts do not describe this checkpoint");
            return null;
        }

        /// <summary>
        /// Judges the staged native positions component against the manifest it is
        /// bound to. The component's own format must be the positions codec's, its
        /// bytes must decode canonically, and the decoded roster must be exactly the
        /// manifest's character set with one saved host. The reader applies this same
        /// rule before it mints typed custody, so a head is refused here instead of
        /// failing the next load.
        /// </summary>
        private static CompleteCheckpointAdmissionRefusal TryReadPositions(
            CheckpointStagedCandidate staged, CheckpointManifest manifest,
            out CheckpointCharacterPositions positions)
        {
            positions = null;
            CheckpointComponentReference component =
                manifest.GetComponent((int)CheckpointComponentKind.NativePositions);
            if (component == null ||
                component.Kind != CheckpointComponentKind.NativePositions ||
                component.Blob == null ||
                !TryReadExact(staged, component, CheckpointManifest.MaxNativePositionsBytes,
                    out byte[] bytes))
                return Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                    detail: "the native positions component is unreadable");
            if (component.Blob.FormatVersion != CheckpointCharacterPositionsCodec.Version)
                return Refusal(CompleteCheckpointAdmissionFailure.PositionsRefused,
                    detail: "unsupported positions format");
            if (!CheckpointCharacterPositionsCodec.TryDecode(bytes,
                    out positions,
                    out CheckpointCharacterPositionsFailure failure) || positions == null)
            {
                positions = null;
                return Refusal(CompleteCheckpointAdmissionFailure.PositionsRefused,
                    detail: "positions " + failure);
            }
            if (!TypedCheckpointReader.ValidatePositionDescriptors(manifest, positions))
            {
                positions = null;
                return Refusal(CompleteCheckpointAdmissionFailure.PositionsRefused,
                    detail: "the positions do not describe the manifest's characters");
            }
            return null;
        }

        private CompleteCheckpointAdmissionRefusal AdmitCharacters(
            CheckpointStagedCandidate staged, CheckpointManifest manifest,
            CampaignObligationsBundle obligations, CheckpointCharacterPositions positions,
            CheckpointManifest exactParentManifest, Func<bool> isCurrent,
            out ArtifactProjectionCapsuleSnapshot[] capsules,
            out CampaignCharacterRecordFrame[] frames, out bool hasArtifactRows)
        {
            capsules = new ArtifactProjectionCapsuleSnapshot[manifest.CharacterCount];
            frames = new CampaignCharacterRecordFrame[manifest.CharacterCount];
            hasArtifactRows = false;
            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection = null;
            Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection = null;
            if (artifactEvidence != null &&
                !TryBuildArtifactLookup(obligations.ArtifactCustody,
                    out currentByProjection, out retiredByProjection))
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "the artifact custody ledger is unreadable");
            for (int i = 0; i < manifest.CharacterCount; i++)
            {
                CheckpointCharacterReference descriptor = manifest.GetCharacter(i);
                CheckpointComponentReference component = manifest.GetComponent(5 + i);
                if (descriptor == null || component == null ||
                    component.Kind != CheckpointComponentKind.CharacterState ||
                    component.SteamId != descriptor.SteamId ||
                    !component.Blob.Equals(descriptor.State) ||
                    !TryReadExact(staged, component, CheckpointManifest.MaxCharacterBytes,
                        out byte[] bytes))
                    return Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                        descriptor == null ? 0UL : descriptor.SteamId,
                        "a character component is unreadable");

                if (!records.TryAdmit(bytes, descriptor.SteamId, isCurrent,
                        out CampaignCharacterRecordFrame frame,
                        out CheckpointCharacterPosition position,
                        out bool hasExactResiduals,
                        out CampaignCharacterRecordFailure bodyFailure))
                    return Refusal(CompleteCheckpointAdmissionFailure.CharacterRecordRefused,
                        descriptor.SteamId, "character body " + bodyFailure);

                // The admitted body must be the record the manifest names.
                if (frame == null || frame.SteamId != descriptor.SteamId ||
                    frame.CharacterRevision != descriptor.Revision ||
                    frame.EncodingVersion != descriptor.State.FormatVersion ||
                    (ulong)frame.EncodedLength != descriptor.State.ByteLength)
                    return Refusal(CompleteCheckpointAdmissionFailure.CharacterBindingMismatch,
                        descriptor.SteamId, "the admitted body is not the manifest descriptor");

                // A retained owner-history section can only enter the chain in
                // the admitted legacy-import genesis. Once a parent manifest
                // exists, existing members must preserve whether history is
                // present and a newcomer cannot introduce it. The byte-level
                // exact-parent recapture paths preserve v3 history itself; this
                // descriptor guard closes ordinary publication paths that could
                // otherwise add or strip the section.
                if (exactParentManifest != null)
                {
                    bool hasHistory = frame.OwnerHistory != null;
                    bool hadParentRecord = exactParentManifest.TryGetCharacter(
                        descriptor.SteamId, out CheckpointCharacterReference parentCharacter) &&
                        parentCharacter != null;
                    bool parentHadHistory = hadParentRecord && parentCharacter.State != null &&
                        parentCharacter.State.FormatVersion == CampaignCharacterRecordCodec.CapsuleV3Version;
                    if ((hadParentRecord && hasHistory != parentHadHistory) ||
                        (!hadParentRecord && hasHistory))
                        return Refusal(CompleteCheckpointAdmissionFailure.CharacterOutcomeRefused,
                            descriptor.SteamId,
                            hadParentRecord
                                ? "the member's owner history was introduced or stripped across its exact parent"
                                : "a new member cannot introduce legacy owner history");
                }

                // The body's own saved position must be the row the staged
                // positions component carries. The reader applies the same
                // comparison before it mints typed custody, so a head is refused
                // here instead of failing the next load.
                if (!TypedCheckpointReader.TryGetMatchingPosition(positions,
                        descriptor.SteamId, position, out _))
                    return Refusal(CompleteCheckpointAdmissionFailure.PositionsRefused,
                        descriptor.SteamId,
                        "the character's saved position is not its positions row");

                // An active member is saved from a live profile, so it must carry
                // the exact residuals only a format-18 body has. A carried absent
                // record may keep its older admitted format.
                if (TypedCheckpointReader.IsActiveCharacter(manifest, descriptor.SteamId) &&
                    (!hasExactResiduals ||
                     !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(frame.ProfileFormatVersion)))
                    return Refusal(CompleteCheckpointAdmissionFailure.CharacterNotFormat18,
                        descriptor.SteamId, "an active member needs a format-18 body");

                // A version-2 or version-3 body carries the grant receipts and artifact
                // projections it was saved with. The typed reader requires every
                // receipt to resolve in the exact staged obligations ledger and
                // every artifact row to be the ledger's current owner-profile
                // projection for this body, so the publisher refuses the same bytes
                // here instead of failing the next load. A version-1 body has
                // neither section and keeps its separate reentry rule.
                if (CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion))
                {
                    if (frame.GrantReceipts == null ||
                        !frame.GrantReceipts.TryValidateAgainstLedger(obligations.GrantEvents,
                            out _, out _))
                        return Refusal(CompleteCheckpointAdmissionFailure.CharacterOutcomeRefused,
                            descriptor.SteamId,
                            "the character grant receipts do not resolve in the staged obligations");
                    if (frame.ArtifactProjections == null)
                        return Refusal(CompleteCheckpointAdmissionFailure.CharacterOutcomeRefused,
                            descriptor.SteamId,
                            "the character record carries no artifact projection section");
                    hasArtifactRows |= frame.ArtifactProjections.Count > 0;

                    // Without a native closure seam the portable sidecar rule is
                    // the only artifact check available. With a seam, the seam owns
                    // the full ledger/world closure rule (retired projections and
                    // world records included), so the partial sidecar rule is not
                    // applied a second time.
                    if (artifactEvidence == null &&
                        !frame.ArtifactProjections.TryValidateAgainstLedger(
                            obligations.ArtifactCustody,
                            out CampaignCharacterCapsuleSidecarFailure artifactFailure))
                        return Refusal(CompleteCheckpointAdmissionFailure.CharacterOutcomeRefused,
                            descriptor.SteamId,
                            "character artifact projections " + artifactFailure);
                }
                frames[i] = frame;
                if (artifactEvidence != null &&
                    !TryBuildCapsuleSnapshot(bytes, descriptor, frame,
                        currentByProjection, retiredByProjection, out capsules[i]))
                    return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                        descriptor.SteamId,
                        "the character's artifact projection is not in the staged ledger");
            }
            return null;
        }

        private CompleteCheckpointAdmissionRefusal AdmitArtifactClosure(
            CheckpointManifest manifest, CampaignObligationsBundle obligations,
            CheckpointCharacterPositions positions, ArtifactProjectionCapsuleSnapshot[] capsules,
            bool hasArtifactRows, byte[] nativeData, CampaignCharacterRecordFrame[] frames,
            Func<bool> isCurrent)
        {
            ArtifactCustodyLedger ledger = obligations == null ? null : obligations.ArtifactCustody;
            bool ledgerEvidence = ledger != null &&
                (ledger.ArtifactCount > 0 || ledger.RetiredProjectionCount > 0);
            if (!ledgerEvidence && !hasArtifactRows) return null;
            if (ledger == null || ledger.EncodingVersion != 2)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "unsupported artifact custody encoding");
            if (artifactEvidence == null)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureUnavailable,
                    detail: "native artifact world evidence is unavailable");
            if (nativeData == null || nativeData.Length == 0)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureUnavailable,
                    detail: "the staged native data is unavailable for artifact evidence");
            ulong savedHost = 0UL;
            for (int i = 0; i < positions.PlayerCount; i++)
            {
                CheckpointCharacterPosition row = positions.GetPlayer(i);
                if (row != null && row.IsHost) { savedHost = row.SteamId; break; }
            }
            if (savedHost == 0UL)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "the staged positions have no saved host");
            if (!artifactEvidence.TryGetEvidence(manifest, ledger, nativeData, savedHost,
                    capsules, frames, isCurrent,
                    out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
                    out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
                    out string evidenceRefusal))
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureUnavailable,
                    detail: string.IsNullOrEmpty(evidenceRefusal)
                        ? "the native artifact evidence is unavailable" : evidenceRefusal);
            if (worldNodes == null || savedHostShadow == null)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "the native artifact evidence is incomplete");
            if (manifest.NativeData == null ||
                !ArtifactProjectionNativeSaveContentDescriptor.TryCreatePassive(
                    manifest.NativeData.FormatVersion, manifest.NativeData.ByteLength,
                    manifest.NativeData.GetHash(),
                    out ArtifactProjectionNativeSaveContentDescriptor nativeSave) ||
                nativeSave == null)
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "the staged native descriptor is unavailable");
            if (!ArtifactProjectionClosure.TryValidateContent(ledger,
                    capsules ?? new ArtifactProjectionCapsuleSnapshot[0], worldNodes, nativeSave,
                    savedHostShadow, out _, out CampaignObligationsFailure closureFailure))
                return Refusal(CompleteCheckpointAdmissionFailure.ArtifactClosureRefused,
                    detail: "artifact closure " + closureFailure);
            return null;
        }

        private static bool TryBuildCapsuleSnapshot(byte[] encoded,
            CheckpointCharacterReference descriptor, CampaignCharacterRecordFrame frame,
            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
            Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection,
            out ArtifactProjectionCapsuleSnapshot snapshot)
        {
            snapshot = null;
            if (encoded == null || descriptor == null || frame == null) return false;
            ArtifactProjectionContentRow[] rows = null;
            if (CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion))
            {
                CampaignCharacterArtifactProjectionSection section = frame.ArtifactProjections;
                if (section == null) return false;
                rows = new ArtifactProjectionContentRow[section.Count];
                for (int i = 0; i < rows.Length; i++)
                {
                    CampaignCharacterArtifactProjectionRow row = section.GetRow(i);
                    ArtifactCustodyRecord current = null;
                    RetiredArtifactProjectionRecord retired = null;
                    if (row == null || row.ProjectionId == Guid.Empty ||
                        (!currentByProjection.TryGetValue(row.ProjectionId, out current) &&
                         !retiredByProjection.TryGetValue(row.ProjectionId, out retired)) ||
                        (current == null && retired == null)) return false;
                    string adapterId = current != null
                        ? current.ItemAdapterId : retired.ItemAdapterId;
                    uint adapterVersion = current != null
                        ? current.ItemAdapterVersion : retired.ItemAdapterVersion;
                    if (!ArtifactProjectionContentRow.TryCreate(row.Key, row.CustodyRevision,
                            row.ProjectionId, row.GetItemPayloadDigest(), row.ExactNodeLocator,
                            adapterId, adapterVersion, out rows[i])) return false;
                }
            }
            else if (frame.EncodingVersion != CampaignCharacterRecordCodec.Version)
            {
                return false;
            }
            byte[] body = frame.GetProfileBody();
            if (body == null || body.Length == 0) return false;
            return ArtifactProjectionCapsuleSnapshot.TryCreatePassive(frame.EncodingVersion,
                (ulong)encoded.Length, TypedCheckpointReader.Hash(encoded),
                descriptor.SteamId, descriptor.Revision,
                TypedCheckpointReader.Hash(body), rows, out snapshot);
        }

        private static bool TryBuildArtifactLookup(ArtifactCustodyLedger ledger,
            out Dictionary<Guid, ArtifactCustodyRecord> current,
            out Dictionary<Guid, RetiredArtifactProjectionRecord> retired)
        {
            current = new Dictionary<Guid, ArtifactCustodyRecord>();
            retired = new Dictionary<Guid, RetiredArtifactProjectionRecord>();
            if (ledger == null) return false;
            try
            {
                for (int i = 0; i < ledger.ArtifactCount; i++)
                {
                    ArtifactCustodyRecord record = ledger.GetArtifact(i);
                    if (record != null && record.Projection != null)
                        current[record.Projection.ProjectionId] = record;
                }
                for (int i = 0; i < ledger.RetiredProjectionCount; i++)
                {
                    RetiredArtifactProjectionRecord record = ledger.GetRetiredProjection(i);
                    if (record != null) retired[record.ProjectionId] = record;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private CompleteCheckpointAdmissionRefusal AdmitNativeSave(
            CheckpointStagedCandidate staged, CheckpointManifest manifest,
            Func<bool> isCurrent, out byte[] nativeData)
        {
            nativeData = null;
            CheckpointComponentReference component =
                manifest.GetComponent((int)CheckpointComponentKind.NativeData);
            if (component == null || component.Kind != CheckpointComponentKind.NativeData ||
                !TryReadExact(staged, component, CheckpointManifest.MaxNativeDataBytes,
                    out byte[] bytes))
                return Refusal(CompleteCheckpointAdmissionFailure.StagedPayloadInvalid,
                    detail: "the native data component is unreadable");
            if (component.Blob.FormatVersion != 1)
                return Refusal(CompleteCheckpointAdmissionFailure.NativeSaveRefused,
                    detail: "unsupported native data format");
            if (!nativeSave.TryAdmit(bytes, isCurrent, out string nativeRefusal))
                return Refusal(CompleteCheckpointAdmissionFailure.NativeSaveRefused,
                    detail: nativeRefusal);
            nativeData = bytes;
            return null;
        }

        /// <summary>
        /// Reads one component through the staged handle and proves the bytes
        /// match the manifest's content address before anything judges them.
        /// </summary>
        private static bool TryReadExact(CheckpointStagedCandidate staged,
            CheckpointComponentReference component, ulong maximumBytes, out byte[] bytes)
        {
            bytes = null;
            if (staged == null || component == null || component.Blob == null) return false;
            ulong length = component.Blob.ByteLength;
            if (length == 0UL || length > maximumBytes || length > int.MaxValue) return false;
            try
            {
                using (Stream input = staged.OpenComponentRead(component))
                {
                    var owned = new byte[(int)length];
                    int offset = 0;
                    while (offset < owned.Length)
                    {
                        int read = input.Read(owned, offset, owned.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (input.ReadByte() != -1) return false;
                    if (!TypedCheckpointReader.BytesEqual(TypedCheckpointReader.Hash(owned),
                            component.Blob.GetHash())) return false;
                    bytes = owned;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static CompleteCheckpointAdmissionRefusal Refusal(
            CompleteCheckpointAdmissionFailure failure, ulong characterSteamId = 0UL,
            string detail = null)
            => new CompleteCheckpointAdmissionRefusal(failure, characterSteamId, detail);
    }

    /// <summary>
    /// Supplies the native binary grammar the preflight judges a GameSave
    /// against. Production wires the code-owned ingress profile; this seam keeps
    /// the admission free of game types.
    /// </summary>
    internal delegate bool NativeSaveProfileProvider(
        out NativeSaveBinaryPreflight.Profile profile, out string error);

    /// <summary>
    /// Native GameSave admission over the existing ingress machinery: the bounded
    /// binary preflight runs under the process-wide native decode permit, bound to
    /// the exact input and to the supplied currentness fence. The permit is
    /// released unconsumed, because publication admits bytes and never decodes
    /// them. By default the permit announces a loading hold (see
    /// <see cref="NativeSaveDecodePermit.BeforeNativeDecode"/>) exactly as an
    /// ingress decode does. A host saving its own world passes
    /// <c>announceLoadingHold: false</c>: no decode follows the preflight, so
    /// there is nothing to announce, and the admission is otherwise unchanged.
    /// </summary>
    internal sealed class NativeSavePreflightAdmission : ICompleteCheckpointNativeSaveAdmission
    {
        private readonly NativeSaveProfileProvider profileProvider;
        private readonly bool announceLoadingHold;

        internal NativeSavePreflightAdmission(NativeSaveProfileProvider profileProvider,
            bool announceLoadingHold = true)
        {
            if (profileProvider == null)
                throw new ArgumentNullException(nameof(profileProvider));
            this.profileProvider = profileProvider;
            this.announceLoadingHold = announceLoadingHold;
        }

        public bool TryAdmit(byte[] exactNativeData, Func<bool> isCurrent, out string refusal)
        {
            refusal = "native GameSave admission has no exact input or currentness fence";
            if (exactNativeData == null || exactNativeData.Length == 0 || isCurrent == null)
                return false;

            NativeSaveDecodePermit permit = null;
            try
            {
                NativeSaveBinaryPreflight.Profile profile = null;
                string preflightError = null;
                string failedCheck = null;
                if (!NativeSaveDecodePermit.TryBegin(exactNativeData, isCurrent,
                        () =>
                        {
                            if (!profileProvider(out profile, out preflightError))
                            {
                                failedCheck = "native save profile unavailable";
                                return false;
                            }
                            if (!NativeSaveBinaryPreflight.TryValidate(exactNativeData, profile,
                                    out preflightError))
                            {
                                failedCheck = "native save preflight refused";
                                return false;
                            }
                            return true;
                        },
                        announceLoadingHold, out permit, out string permitError))
                {
                    // Name the check that failed: the profile, the preflight over the
                    // bytes, or the permit itself (busy, a stale fence, a thrown preflight).
                    refusal = failedCheck != null
                        ? failedCheck + ": " + (string.IsNullOrEmpty(preflightError)
                            ? "no reason given" : preflightError)
                        : "native save decode permit refused: " + permitError;
                    return false;
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                refusal = "native GameSave admission threw before a verdict (" +
                    exception.GetType().Name + ")";
                return false;
            }
            finally
            {
                if (permit != null) permit.Dispose();
            }
        }
    }

    /// <summary>Which managed native slot a typed publication is prepared to materialize.</summary>
    internal enum CompleteCheckpointNativeTargetKind : byte
    {
        Continue = 1,
        Fork = 2
    }

    /// <summary>
    /// The managed native-slot target a typed publication was prepared for: the
    /// catalog root, the store identity and its selection generation, the native
    /// save folder, and whether the operation continues a campaign or installs a
    /// fork. It is evidence only: it carries no selection or materialization
    /// authority, and a caller must revalidate it through the evidence's target
    /// fence under the publication lease before the journal exists.
    /// </summary>
    internal sealed class CompleteCheckpointNativeTarget
    {
        private CompleteCheckpointNativeTarget(string catalogRoot, Guid storeId,
            ulong selectionGeneration, string nativeFolder,
            CompleteCheckpointNativeTargetKind kind)
        {
            CatalogRoot = catalogRoot;
            StoreId = storeId;
            SelectionGeneration = selectionGeneration;
            NativeFolder = nativeFolder;
            Kind = kind;
        }

        internal string CatalogRoot { get; }
        internal Guid StoreId { get; }
        internal ulong SelectionGeneration { get; }
        internal string NativeFolder { get; }
        internal CompleteCheckpointNativeTargetKind Kind { get; }

        internal static bool TryCreate(string catalogRoot, Guid storeId,
            ulong selectionGeneration, string nativeFolder,
            CompleteCheckpointNativeTargetKind kind,
            out CompleteCheckpointNativeTarget target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(catalogRoot) || storeId == Guid.Empty ||
                selectionGeneration == 0UL || string.IsNullOrWhiteSpace(nativeFolder) ||
                (kind != CompleteCheckpointNativeTargetKind.Continue &&
                 kind != CompleteCheckpointNativeTargetKind.Fork)) return false;
            target = new CompleteCheckpointNativeTarget(catalogRoot, storeId,
                selectionGeneration, nativeFolder, kind);
            return true;
        }
    }

    /// <summary>
    /// Everything a typed publication needs besides the candidate: the sealed
    /// stopped-save cut whose census and records it must equal, the typed
    /// admission that judges the staged bytes, the live authority fence for the
    /// cut's accepted session and host, the operation the attempt reserved, and
    /// the managed native target it was prepared for. The authority fence runs
    /// before any durable work and again under the publication lease, so it must
    /// be passive: it must not take the lease, read the store or change session
    /// state. The target fence is asked under the publication lease, immediately
    /// before the journal, and is passive in the same way: it may read only the
    /// exact selected record under that lease and must not change it.
    /// </summary>
    internal sealed class CompleteCheckpointPublicationEvidence
    {
        private CompleteCheckpointPublicationEvidence(StoppedSaveCutSealed ownedCut,
            ICompleteCheckpointTypedAdmission ownedAdmission, Func<bool> ownedFence,
            Guid operationId, CompleteCheckpointNativeTarget nativeTarget,
            Func<bool> nativeTargetIsCurrent)
        {
            Cut = ownedCut;
            Admission = ownedAdmission;
            AuthorityIsCurrent = ownedFence;
            OperationId = operationId;
            NativeTarget = nativeTarget;
            NativeTargetIsCurrent = nativeTargetIsCurrent;
        }

        internal StoppedSaveCutSealed Cut { get; }
        internal ICompleteCheckpointTypedAdmission Admission { get; }
        internal Func<bool> AuthorityIsCurrent { get; }

        /// <summary>The operation this evidence is bound to; empty for a legacy caller.</summary>
        internal Guid OperationId { get; }

        /// <summary>The managed native target; null when the caller cannot state one.</summary>
        internal CompleteCheckpointNativeTarget NativeTarget { get; }

        /// <summary>
        /// The under-lease native-target fence. Null exactly when
        /// <see cref="NativeTarget"/> is null.
        /// </summary>
        internal Func<bool> NativeTargetIsCurrent { get; }

        internal static bool TryCreate(StoppedSaveCutSealed cut,
            ICompleteCheckpointTypedAdmission admission, Func<bool> authorityIsCurrent,
            out CompleteCheckpointPublicationEvidence evidence)
            => TryCreate(cut, admission, authorityIsCurrent, Guid.Empty, null, null,
                out evidence);

        internal static bool TryCreate(StoppedSaveCutSealed cut,
            ICompleteCheckpointTypedAdmission admission, Func<bool> authorityIsCurrent,
            Guid operationId, CompleteCheckpointNativeTarget nativeTarget,
            Func<bool> nativeTargetIsCurrent,
            out CompleteCheckpointPublicationEvidence evidence)
        {
            evidence = null;
            if (cut == null || admission == null || authorityIsCurrent == null) return false;
            if ((nativeTarget == null) != (nativeTargetIsCurrent == null)) return false;
            evidence = new CompleteCheckpointPublicationEvidence(cut, admission,
                authorityIsCurrent, operationId, nativeTarget, nativeTargetIsCurrent);
            return true;
        }
    }
}
