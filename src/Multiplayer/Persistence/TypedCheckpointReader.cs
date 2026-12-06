using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum TypedCheckpointAdmissionFailure
    {
        None,
        MissingSource,
        Superseded,
        InvalidManifest,
        ParentUnavailable,
        ComponentLengthMismatch,
        ComponentDigestMismatch,
        InvalidNativeSave,
        InvalidNativeMetadata,
        InvalidPositions,
        InvalidObligations,
        InvalidMutationReceipts,
        InvalidCharacterCapsule,
        PositionMismatch,
        CrossComponentMismatch,
        OutcomeUnavailableRequiresReentry,
        InternalFailure,
        BootstrapIncomplete
    }

    /// <summary>
    /// Consumes an exact committed snapshot together with the opaque token for
    /// the native bytes that have just been decoded. The result is immutable
    /// selected content custody; it is not a live cut, session, artifact-node,
    /// or mutation proof.
    /// </summary>
    internal static class TypedCheckpointReader
    {
        internal static bool TryReadCurrentLocalHostCheckpoint(
            CheckpointCommittedSnapshot snapshot, GameSave exactDecodedSave,
            out TypedCheckpointCustody custody,
            out TypedCheckpointAdmissionFailure failure)
        {
            custody = null;
            failure = TypedCheckpointAdmissionFailure.MissingSource;
            object sourceIdentity;
            if (snapshot == null || exactDecodedSave == null ||
                !LocalHostNativeReadCoordinator.TryObservePostDecodeSource(
                    exactDecodedSave, out sourceIdentity)) return false;

            try
            {
                if (!IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                CheckpointManifest manifest = snapshot.Manifest;
                if (manifest?.IsFreshEnrollmentBase == true)
                {
                    failure = TypedCheckpointAdmissionFailure.BootstrapIncomplete;
                    return false;
                }
                if (manifest == null || snapshot.Reference == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference decodedReference, out _) ||
                    !decodedReference.Equals(snapshot.Reference) ||
                    manifest.NativeData.FormatVersion != 1 ||
                    !CheckpointNativeMetadata.IsSupportedInfoFormatVersion(
                        manifest.NativeInfo.FormatVersion) ||
                    manifest.NativePositions.FormatVersion != CheckpointCharacterPositionsCodec.Version ||
                    manifest.GrantLedger.FormatVersion != CampaignObligationsCodec.Version ||
                    manifest.TotalContentBytes > CheckpointManifest.MaxTotalContentBytes ||
                    !MeasureInventory(manifest, out ulong measuredTotal) ||
                    measuredTotal != manifest.TotalContentBytes)
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidManifest;
                    return false;
                }

                if (!TryReadExactComponent(snapshot, manifest.GetComponent(0),
                        (int)CheckpointManifest.MaxNativeDataBytes,
                        out byte[] nativeData, out failure) ||
                    !TryReadExactComponent(snapshot, manifest.GetComponent(1),
                        (int)CheckpointManifest.MaxNativeInfoBytes,
                        out byte[] nativeInfoBytes, out failure) ||
                    !TryReadExactComponent(snapshot, manifest.GetComponent(2),
                        (int)CheckpointManifest.MaxNativePositionsBytes,
                        out byte[] positionsBytes, out failure) ||
                    !TryReadExactComponent(snapshot, manifest.GetComponent(3),
                        (int)CheckpointManifest.MaxGrantLedgerBytes,
                        out byte[] obligationsBytes, out failure) ||
                    !TryReadExactComponent(snapshot, manifest.GetComponent(4),
                        (int)CheckpointManifest.MaxMutationReceiptsBytes,
                        out byte[] mutationBytes, out failure))
                    return false;

                byte[] nativeDigest = Hash(nativeData);
                if (!LocalHostNativeReadCoordinator.IsPostDecodeSourceExact(
                        sourceIdentity, exactDecodedSave, nativeDigest, nativeData.Length) ||
                    !CampaignSaveManifestPatches.CanUseSave(exactDecodedSave) ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }
                int nativeWorldSeed;
                bool nativeSaveAdmitted;
                if (manifest.HasRootMemberDigests)
                {
                    nativeSaveAdmitted =
                        NativeSaveIngressProfile.TryReadRootMemberDigestsAndWorldSeedFromOwnedBytes(
                            nativeData,
                            out IReadOnlyList<KeyValuePair<string, byte[]>> rootMembers,
                            out nativeWorldSeed, out _) &&
                        CheckpointRootDigestSet.TryMatchRecomputed(
                            manifest.RootMemberDigests, rootMembers, out _);
                }
                else
                {
                    // Legacy manifests do not carry root-member digests and
                    // retain their existing metadata-only admission path.
                    nativeSaveAdmitted =
                        NativeSaveIngressProfile.TryReadWorldSeedFromOwnedBytes(
                            nativeData, out nativeWorldSeed, out _);
                }
                if (!nativeSaveAdmitted ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }
                nativeData = null;

                if (!CheckpointNativeMetadata.TryDecodeWithEvidence(snapshot,
                        nativeInfoBytes, out CheckpointNativeMetadata nativeMetadata,
                        out CheckpointNativeMetadataEvidence nativeMetadataEvidence, out _) ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeMetadata;
                    return false;
                }
                nativeInfoBytes = null;
                if (!CheckpointCharacterPositionsCodec.TryDecode(positionsBytes,
                        out CheckpointCharacterPositions positions, out _) ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidPositions;
                    return false;
                }
                positionsBytes = null;
                if (!CampaignObligationsCodec.TryDecode(obligationsBytes,
                        out CampaignObligationsBundle obligations, out _) ||
                    obligations.CampaignId != manifest.Lineage.CampaignId ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidObligations;
                    return false;
                }
                obligationsBytes = null;
                if (!MutationReceiptsCodec.TryDecode(mutationBytes,
                        out MutationReceipts mutationReceipts, out _) ||
                    mutationReceipts.EncodingVersion != manifest.MutationReceipts.FormatVersion ||
                    !mutationReceipts.TryValidateOuterLineage(manifest.Lineage, out _) ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidMutationReceipts;
                    return false;
                }
                mutationBytes = null;

                CheckpointManifest parent = null;
                CampaignRevisionReference expectedParent = manifest.Lineage.Parent;
                if (manifest.Lineage.Kind != CampaignLineageKind.NewCampaign)
                {
                    if (expectedParent == null ||
                        !snapshot.TryReadExactParentManifest(expectedParent, out parent) ||
                        !CheckpointManifestCodec.TryGetReference(parent,
                            out CampaignRevisionReference actualParent, out _) ||
                        !actualParent.Equals(expectedParent) ||
                        !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                    {
                        failure = TypedCheckpointAdmissionFailure.ParentUnavailable;
                        return false;
                    }
                }

                var activeRoster = new ulong[manifest.ActivePlayerCount];
                var activeRecords = new CheckpointCharacterReference[manifest.ActivePlayerCount];
                for (int i = 0; i < activeRoster.Length; i++)
                {
                    activeRoster[i] = manifest.GetActivePlayer(i);
                    if (!manifest.TryGetCharacter(activeRoster[i], out activeRecords[i]))
                    {
                        failure = TypedCheckpointAdmissionFailure.InvalidManifest;
                        return false;
                    }
                }
                if (!CheckpointManifestSelection.TryValidate(manifest, parent,
                        expectedParent, expectedParent, activeRoster, activeRecords, out _) ||
                    !ValidateMutationReceipts(manifest, parent, mutationReceipts) ||
                    !ValidatePositionDescriptors(manifest, positions))
                {
                    failure = TypedCheckpointAdmissionFailure.CrossComponentMismatch;
                    return false;
                }

                var typedCharacters = new TypedCheckpointCharacter[manifest.CharacterCount];
                for (int i = 0; i < typedCharacters.Length; i++)
                {
                    if (!IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave))
                    {
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                    CheckpointCharacterReference descriptor = manifest.GetCharacter(i);
                    if (!TryReadExactComponent(snapshot, manifest.GetComponent(i + 5),
                            (int)CheckpointManifest.MaxCharacterBytes,
                            out byte[] capsuleBytes, out failure)) return false;
                    if (!JoinerProfileManager.TryReadTypedCapsule(capsuleBytes,
                            descriptor.SteamId,
                            () => IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave),
                            out CampaignCharacterRecordFrame frame,
                            out CheckpointCharacterPosition position,
                            out PersonalMixedStatResiduals residuals,
                            out bool hasExactResiduals, out _))
                    {
                        failure = IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave)
                            ? TypedCheckpointAdmissionFailure.InvalidCharacterCapsule
                            : TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                    if (frame == null || frame.SteamId != descriptor.SteamId ||
                        frame.CharacterRevision != descriptor.Revision ||
                        frame.EncodingVersion != descriptor.State.FormatVersion ||
                        (ulong)frame.EncodedLength != descriptor.State.ByteLength ||
                        !TryGetMatchingPosition(positions, descriptor.SteamId,
                            position, out CheckpointCharacterPosition manifestPosition))
                    {
                        failure = TypedCheckpointAdmissionFailure.PositionMismatch;
                        return false;
                    }
                    if (frame.EncodingVersion == CampaignCharacterRecordCodec.Version)
                    {
                        // The v1 capsule never recorded grant/artifact outcome
                        // history. An empty current ledger cannot prove that the
                        // selected historical interval was empty.
                        failure = TypedCheckpointAdmissionFailure.OutcomeUnavailableRequiresReentry;
                        return false;
                    }
                    else
                    {
                        CampaignCharacterCapsuleGrantReceipts receipts = frame.GrantReceipts;
                        if (receipts == null ||
                            !receipts.TryValidateAgainstLedger(obligations.GrantEvents,
                                out _, out _))
                        {
                            failure = TypedCheckpointAdmissionFailure.CrossComponentMismatch;
                            return false;
                        }
                        if (frame.ArtifactProjections == null)
                        {
                            failure = TypedCheckpointAdmissionFailure.OutcomeUnavailableRequiresReentry;
                            return false;
                        }
                    }
                    if (IsActiveCharacter(manifest, descriptor.SteamId) &&
                        !hasExactResiduals)
                    {
                        // A format-17 body has no owner R8. Active native
                        // values cannot be safely decomposed from campaign and
                        // buff state without that exact same-manifest source.
                        failure = TypedCheckpointAdmissionFailure.OutcomeUnavailableRequiresReentry;
                        return false;
                    }
                    typedCharacters[i] = new TypedCheckpointCharacter(
                        descriptor, frame, manifestPosition, residuals, hasExactResiduals);
                    if (!IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave))
                    {
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                }

                // Per-capsule parsing and native extraction above use only the
                // immutable source lifetime pin. Reopen the selected committed
                // head once after the detached component set is complete, rather
                // than once for every node inside passive closure validation.
                if (!IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                // Artifact closure must be joint across current and retired
                // ledger projections and exact native/profile nodes. The passive
                // adapter is invoked before this reader can mint final custody.
                if (!JoinerProfileManager.TryValidateTypedArtifactContent(
                        manifest, obligations, typedCharacters, exactDecodedSave,
                        nativeDigest,
                        () => IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave),
                        out ArtifactProjectionClosureResult artifactClosure, out _))
                {
                    failure = IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave)
                        ? TypedCheckpointAdmissionFailure.CrossComponentMismatch
                        : TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }
                if (!IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                if (!LocalHostNativeReadCoordinator.IsPostDecodeSourceExact(
                        sourceIdentity, exactDecodedSave, nativeDigest,
                        checked((int)manifest.NativeData.ByteLength)) ||
                    !IsCurrent(snapshot, sourceIdentity, exactDecodedSave))
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                custody = new TypedCheckpointCustody(snapshot, exactDecodedSave,
                    sourceIdentity, obligations, mutationReceipts, positions,
                    nativeMetadata, nativeMetadataEvidence, nativeWorldSeed, artifactClosure,
                    nativeDigest, typedCharacters);
                if (!custody.IsPostDecodeSourceExact(exactDecodedSave) ||
                    !custody.IsCurrent())
                {
                    custody = null;
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }
                failure = TypedCheckpointAdmissionFailure.None;
                return true;
            }
            catch (Exception)
            {
                custody = null;
                failure = TypedCheckpointAdmissionFailure.InternalFailure;
                return false;
            }
        }

        private static bool IsCurrent(CheckpointCommittedSnapshot snapshot,
            object sourceIdentity, GameSave exactDecodedSave)
        {
            try
            {
                return IsSourceLifetimeCurrent(snapshot, sourceIdentity, exactDecodedSave) &&
                    snapshot.IsCurrentCommittedHead();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Callback-free source identity/lifetime pin for detached parsing and
        /// per-node passive validation. It deliberately does not reread the
        /// publication head; admission and final custody mint still use
        /// <see cref="IsCurrent"/> to verify the committed selected head.
        /// </summary>
        private static bool IsSourceLifetimeCurrent(
            CheckpointCommittedSnapshot snapshot,
            object sourceIdentity, GameSave exactDecodedSave)
        {
            try
            {
                return snapshot != null && snapshot.IsOpen &&
                    LocalHostNativeReadCoordinator.IsPostDecodeSourceCurrent(
                        sourceIdentity, exactDecodedSave);
            }
            catch (Exception) { return false; }
        }

        internal static bool MeasureInventory(CheckpointManifest manifest,
            out ulong total)
        {
            total = 0UL;
            if (manifest == null || manifest.ComponentCount != 5 + manifest.CharacterCount)
                return false;
            try
            {
                for (int i = 0; i < manifest.ComponentCount; i++)
                {
                    CheckpointComponentReference component = manifest.GetComponent(i);
                    if (component == null || component.Blob == null ||
                        component.Blob.ByteLength == 0UL ||
                        total > CheckpointManifest.MaxTotalContentBytes - component.Blob.ByteLength)
                        return false;
                    total += component.Blob.ByteLength;
                }
                return total <= CheckpointManifest.MaxTotalContentBytes;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadExactComponent(CheckpointCommittedSnapshot snapshot,
            CheckpointComponentReference component, int maximumBytes,
            out byte[] bytes, out TypedCheckpointAdmissionFailure failure)
        {
            bytes = null;
            failure = TypedCheckpointAdmissionFailure.ComponentLengthMismatch;
            if (snapshot == null || component?.Blob == null || maximumBytes <= 0 ||
                component.Blob.ByteLength == 0UL ||
                component.Blob.ByteLength > (ulong)maximumBytes ||
                component.Blob.ByteLength > int.MaxValue || !snapshot.IsOpen)
                return false;
            int length = (int)component.Blob.ByteLength;
            try
            {
                using (Stream input = snapshot.OpenComponentRead(component))
                {
                    var owned = new byte[length];
                    int offset = 0;
                    while (offset < owned.Length)
                    {
                        int read = input.Read(owned, offset, owned.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (input.ReadByte() != -1) return false;
                    byte[] digest = Hash(owned);
                    if (!BytesEqual(digest, component.Blob.GetHash()))
                    {
                        failure = TypedCheckpointAdmissionFailure.ComponentDigestMismatch;
                        return false;
                    }
                    bytes = owned;
                    failure = TypedCheckpointAdmissionFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        internal static bool ValidateMutationReceipts(CheckpointManifest manifest,
            CheckpointManifest parent, MutationReceipts receipts)
        {
            if (manifest == null || receipts == null ||
                !receipts.TryValidateOuterLineage(manifest.Lineage, out _)) return false;
            if (receipts.Mode == MutationReceiptsMode.Bootstrap)
                return manifest.Lineage.Revision == 1UL &&
                    (manifest.Lineage.Kind == CampaignLineageKind.NewCampaign ||
                     manifest.Lineage.Kind == CampaignLineageKind.Fork) &&
                    receipts.ParticipantCount == 0 && receipts.Journal.Count == 0 &&
                    receipts.TerminalReceipts.Count == 0;

            if (manifest.Lineage.Kind != CampaignLineageKind.Continue || parent == null ||
                manifest.Lineage.Parent == null || receipts.BaseHead == null ||
                !receipts.BaseHead.Equals(manifest.Lineage.Parent) ||
                receipts.OuterRevision != manifest.Lineage.Revision ||
                receipts.ParticipantCount != manifest.ActivePlayerCount)
                return false;
            if (receipts.Mode == MutationReceiptsMode.ClosedInterval)
            {
                if (receipts.SupersededBy != null) return false;
            }
            else if (receipts.Mode == MutationReceiptsMode.RestoredInterval)
            {
                if (receipts.SupersededBy == null ||
                    !receipts.SupersededBy.Equals(manifest.Lineage.Parent)) return false;
            }
            else return false;

            for (int i = 0; i < manifest.ActivePlayerCount; i++)
            {
                ulong actor = manifest.GetActivePlayer(i);
                MutationReceiptParticipantRevision participant = receipts.GetParticipant(i);
                if (participant == null || participant.ActorSteamId != actor ||
                    !manifest.TryGetCharacter(actor, out CheckpointCharacterReference child))
                    return false;
                bool existed = parent.TryGetCharacter(actor,
                    out CheckpointCharacterReference baseCharacter);
                if (existed)
                {
                    if (participant.Kind != MutationReceiptParticipantKind.ExistingCharacter ||
                        participant.ExpectedCharacterRevision != baseCharacter.Revision ||
                        participant.ResultingCharacterRevision != child.Revision)
                        return false;
                }
                else if (participant.Kind != MutationReceiptParticipantKind.NewEnrollment ||
                    participant.ExpectedCharacterRevision != 0UL ||
                    participant.ResultingCharacterRevision != 1UL || child.Revision != 1UL)
                    return false;
            }
            return true;
        }

        internal static bool ValidatePositionDescriptors(CheckpointManifest manifest,
            CheckpointCharacterPositions positions)
        {
            if (manifest == null || positions == null ||
                positions.PlayerCount != manifest.CharacterCount) return false;
            int hostCount = 0;
            ulong savedHostSteamId = 0UL;
            for (int i = 0; i < positions.PlayerCount; i++)
            {
                CheckpointCharacterPosition position = positions.GetPlayer(i);
                if (position == null || !manifest.TryGetCharacter(position.SteamId, out _))
                    return false;
                if (position.IsHost)
                {
                    hostCount++;
                    savedHostSteamId = position.SteamId;
                    bool isActiveHost = false;
                    for (int activeIndex = 0; activeIndex < manifest.ActivePlayerCount; activeIndex++)
                        isActiveHost |= manifest.GetActivePlayer(activeIndex) == position.SteamId;
                    // The saved host is active in every capture, and a new campaign,
                    // a bootstrap and a fork keep it so. A newcomer enrollment
                    // published by a session whose host is another player carries it
                    // as an absent character in a Continue, whose record the
                    // selection rules keep verbatim.
                    if (!isActiveHost && (manifest.Lineage == null ||
                        manifest.Lineage.Kind != CampaignLineageKind.Continue))
                        return false;
                }
            }
            return hostCount == 1 && (manifest.BootstrapPurpose == null ||
                savedHostSteamId == manifest.BootstrapPurpose.HostSteamId);
        }

        internal static bool IsActiveCharacter(CheckpointManifest manifest,
            ulong steamId)
        {
            if (manifest == null || steamId == 0UL) return false;
            for (int i = 0; i < manifest.ActivePlayerCount; i++)
                if (manifest.GetActivePlayer(i) == steamId) return true;
            return false;
        }

        internal static bool TryGetMatchingPosition(CheckpointCharacterPositions positions,
            ulong steamId, CheckpointCharacterPosition profilePosition,
            out CheckpointCharacterPosition manifestPosition)
        {
            manifestPosition = null;
            if (positions == null || profilePosition == null) return false;
            for (int i = 0; i < positions.PlayerCount; i++)
            {
                CheckpointCharacterPosition row = positions.GetPlayer(i);
                if (row.SteamId != steamId) continue;
                if (!MixedCharacterStatComposition.SameFloatBits(row.X, profilePosition.X) ||
                    !MixedCharacterStatComposition.SameFloatBits(row.Y, profilePosition.Y) ||
                    !MixedCharacterStatComposition.SameFloatBits(row.Z, profilePosition.Z))
                    return false;
                manifestPosition = row;
                return true;
            }
            return false;
        }

        internal static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }
    }
}
