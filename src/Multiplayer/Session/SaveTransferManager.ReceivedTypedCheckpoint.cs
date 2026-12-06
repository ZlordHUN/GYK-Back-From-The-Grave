using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        /// <summary>
        /// Main-thread incremental semantic reader for one exact received H.
        /// The worker supplies only one component buffer at a time. Native
        /// metadata/profile interpretation stays on main; immutable frames and
        /// parsed cross-component records are retained under manifest bounds.
        /// This result remains content custody and does not itself authorize
        /// the moving selection CAS or gameplay release.
        /// </summary>
        private sealed class ReceivedTypedCheckpointAdmission
        {
            internal const ulong MaximumRetainedCapsuleFrameBytes =
                CheckpointManifest.MaxTotalContentBytes;

            private readonly ReceivedCheckpointEntryOwner owner;
            private readonly CheckpointManifest manifest;
            private readonly CampaignRevisionReference reference;
            private readonly CheckpointManifest parent;
            private readonly GameSave decodedSave;
            private readonly object decodedMap;
            private readonly byte[] nativeDataDigest;
            private readonly int nativeDataLength;
            private readonly int nativeWorldSeed;
            private readonly TypedCheckpointCharacter[] characters;
            private int nextComponentIndex = 1;
            private ulong retainedCapsuleFrameBytes;
            private CheckpointNativeMetadata nativeMetadata;
            private CheckpointNativeMetadataEvidence nativeMetadataEvidence;
            private CheckpointCharacterPositions positions;
            private CampaignObligationsBundle obligations;
            private MutationReceipts mutationReceipts;
            private TypedCheckpointCustody custody;
            private bool failed;

            private ReceivedTypedCheckpointAdmission(
                ReceivedCheckpointEntryOwner exactOwner,
                CheckpointManifest exactManifest,
                CampaignRevisionReference exactReference,
                CheckpointManifest exactParent,
                GameSave exactDecodedSave, object exactDecodedMap,
                byte[] exactNativeDataDigest, int exactNativeDataLength,
                int exactNativeWorldSeed)
            {
                owner = exactOwner;
                manifest = exactManifest;
                reference = exactReference;
                parent = exactParent;
                decodedSave = exactDecodedSave;
                decodedMap = exactDecodedMap;
                nativeDataDigest = (byte[])exactNativeDataDigest.Clone();
                nativeDataLength = exactNativeDataLength;
                nativeWorldSeed = exactNativeWorldSeed;
                characters = new TypedCheckpointCharacter[exactManifest.CharacterCount];
            }

            internal CheckpointManifest Manifest => manifest;
            internal CampaignRevisionReference Reference => reference;
            internal int NativeWorldSeed => nativeWorldSeed;
            internal int NextComponentIndex => nextComponentIndex;
            internal ulong RetainedCapsuleFrameBytes => retainedCapsuleFrameBytes;
            internal TypedCheckpointCustody Custody => custody;

            internal byte[] GetNativeDataDigest() =>
                (byte[])nativeDataDigest.Clone();

            internal static bool TryCreate(
                ReceivedCheckpointEntryOwner exactOwner,
                GameSave exactDecodedSave, object exactDecodedMap,
                byte[] exactNativeData,
                out ReceivedTypedCheckpointAdmission admission,
                out TypedCheckpointAdmissionFailure failure)
            {
                admission = null;
                failure = TypedCheckpointAdmissionFailure.MissingSource;
                if (exactOwner == null || exactDecodedSave == null ||
                    exactDecodedMap == null || exactNativeData == null ||
                    !ReferenceEquals(exactDecodedSave.map, exactDecodedMap) ||
                    !exactOwner.TryGetPinnedEntrySource(
                        out CheckpointManifest manifest,
                        out CampaignRevisionReference reference,
                        out CheckpointManifest parent) ||
                    !exactOwner.IsTransferPreparationCurrent())
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                if (!IsManifestWellFormed(manifest, reference, parent,
                        out failure)) return false;
                CheckpointBlobReference nativeDescriptor = manifest.NativeData;
                if (nativeDescriptor.FormatVersion != 1 ||
                    nativeDescriptor.ByteLength == 0UL ||
                    nativeDescriptor.ByteLength > CheckpointManifest.MaxNativeDataBytes ||
                    nativeDescriptor.ByteLength != (ulong)exactNativeData.LongLength ||
                    !TypedCheckpointReader.BytesEqual(
                        TypedCheckpointReader.Hash(exactNativeData),
                        nativeDescriptor.GetHash()))
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }

                byte[] nativeDigest = TypedCheckpointReader.Hash(exactNativeData);
                if (!exactOwner.IsNativeAdmissionCurrentForTypedCustody(
                        manifest, reference, exactDecodedSave, exactDecodedMap,
                        nativeDigest) ||
                    !exactOwner.IsPassiveTransferPreparationCurrent() ||
                    !NativeSaveIngressProfile.TryReadWorldSeedFromOwnedBytes(
                        exactNativeData, out int worldSeed, out _) ||
                    !exactOwner.IsPassiveTransferPreparationCurrent())
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidNativeSave;
                    return false;
                }

                try
                {
                    var created = new ReceivedTypedCheckpointAdmission(
                        exactOwner, manifest, reference, parent, exactDecodedSave,
                        exactDecodedMap, TypedCheckpointReader.Hash(exactNativeData),
                        exactNativeData.Length, worldSeed);
                    if (!exactOwner.IsPassiveTransferPreparationCurrent() ||
                        !ReferenceEquals(exactDecodedSave.map, exactDecodedMap) ||
                        !exactOwner.TryGetPinnedEntrySource(
                            out CheckpointManifest currentManifest,
                            out CampaignRevisionReference currentReference,
                            out CheckpointManifest currentParent) ||
                        !ReferenceEquals(currentManifest, manifest) ||
                        !ReferenceEquals(currentReference, reference) ||
                        !ReferenceEquals(currentParent, parent))
                    {
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }
                    admission = created;
                    failure = TypedCheckpointAdmissionFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    failure = TypedCheckpointAdmissionFailure.InternalFailure;
                    return false;
                }
            }

            internal bool TryConsumeComponent(int index, byte[] exactBytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.Superseded;
                if (failed || custody != null || index != nextComponentIndex ||
                    exactBytes == null || !IsOwnerCurrent()) return false;

                CheckpointComponentReference component = manifest.GetComponent(index);
                int maximumBytes = MaximumBytesForComponent(index);
                if (component == null || component.Blob == null || maximumBytes <= 0 ||
                    component.Blob.ByteLength > (ulong)maximumBytes ||
                    !ComponentBytesMatch(component.Blob, exactBytes))
                {
                    failed = true;
                    failure = TypedCheckpointAdmissionFailure.ComponentDigestMismatch;
                    return false;
                }

                try
                {
                    bool consumed;
                    if (index == 1)
                        consumed = TryReadNativeInfo(exactBytes, out failure);
                    else if (index == 2)
                        consumed = TryReadPositions(exactBytes, out failure);
                    else if (index == 3)
                        consumed = TryReadObligations(exactBytes, out failure);
                    else if (index == 4)
                        consumed = TryReadMutationReceipts(exactBytes, out failure);
                    else
                        consumed = TryReadCharacter(index - 5, exactBytes, out failure);

                    if (!consumed)
                    {
                        failed = true;
                        return false;
                    }
                    if (!IsOwnerCurrent())
                    {
                        failed = true;
                        failure = TypedCheckpointAdmissionFailure.Superseded;
                        return false;
                    }

                    nextComponentIndex++;
                    if (nextComponentIndex == manifest.ComponentCount)
                    {
                        if (!TryComplete(out failure))
                        {
                            failed = true;
                            return false;
                        }
                    }
                    failure = TypedCheckpointAdmissionFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    failed = true;
                    failure = TypedCheckpointAdmissionFailure.InternalFailure;
                    return false;
                }
            }

            private bool TryReadNativeInfo(byte[] bytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidNativeMetadata;
                if (!CheckpointNativeMetadata.TryDecodeReceivedWithEvidence(
                        manifest, bytes, out nativeMetadata,
                        out nativeMetadataEvidence, out _) ||
                    !IsOwnerCurrent()) return false;
                return true;
            }

            private bool TryReadPositions(byte[] bytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidPositions;
                if (!CheckpointCharacterPositionsCodec.TryDecode(bytes,
                        out positions, out _) || !IsOwnerCurrent()) return false;
                return true;
            }

            private bool TryReadObligations(byte[] bytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidObligations;
                if (!CampaignObligationsCodec.TryDecode(bytes,
                        out obligations, out _) || obligations == null ||
                    obligations.CampaignId != manifest.Lineage.CampaignId ||
                    !IsOwnerCurrent()) return false;
                return true;
            }

            private bool TryReadMutationReceipts(byte[] bytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidMutationReceipts;
                if (!MutationReceiptsCodec.TryDecode(bytes,
                        out mutationReceipts, out _) || mutationReceipts == null ||
                    mutationReceipts.EncodingVersion != manifest.MutationReceipts.FormatVersion ||
                    !mutationReceipts.TryValidateOuterLineage(manifest.Lineage, out _) ||
                    !IsOwnerCurrent()) return false;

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
                        manifest.Lineage.Parent, manifest.Lineage.Parent,
                        activeRoster, activeRecords, out _) ||
                    !TypedCheckpointReader.ValidateMutationReceipts(manifest,
                        parent, mutationReceipts) ||
                    !TypedCheckpointReader.ValidatePositionDescriptors(manifest,
                        positions))
                {
                    failure = TypedCheckpointAdmissionFailure.CrossComponentMismatch;
                    return false;
                }
                return IsOwnerCurrent();
            }

            private bool TryReadCharacter(int characterIndex, byte[] bytes,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidCharacterCapsule;
                if (characterIndex < 0 || characterIndex >= characters.Length ||
                    characters[characterIndex] != null || positions == null ||
                    obligations == null || mutationReceipts == null ||
                    !IsOwnerCurrent()) return false;

                CheckpointCharacterReference descriptor = manifest.GetCharacter(characterIndex);
                if (descriptor == null ||
                    !JoinerProfileManager.TryReadTypedCapsule(bytes,
                        descriptor.SteamId, IsOwnerCurrent,
                        out CampaignCharacterRecordFrame frame,
                        out CheckpointCharacterPosition parsedPosition,
                        out PersonalMixedStatResiduals residuals,
                        out bool hasExactResiduals, out _))
                {
                    failure = IsOwnerCurrent()
                        ? TypedCheckpointAdmissionFailure.InvalidCharacterCapsule
                        : TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                CheckpointComponentReference component = manifest.GetComponent(characterIndex + 5);
                if (frame == null || frame.SteamId != descriptor.SteamId ||
                    frame.CharacterRevision != descriptor.Revision ||
                    frame.EncodingVersion != descriptor.State.FormatVersion ||
                    (ulong)frame.EncodedLength != descriptor.State.ByteLength ||
                    component?.Blob == null ||
                    (ulong)frame.EncodedLength != component.Blob.ByteLength ||
                    !TypedCheckpointReader.TryGetMatchingPosition(positions,
                        descriptor.SteamId, parsedPosition,
                        out CheckpointCharacterPosition manifestPosition))
                {
                    failure = TypedCheckpointAdmissionFailure.PositionMismatch;
                    return false;
                }

                if (frame.EncodingVersion == CampaignCharacterRecordCodec.Version)
                {
                    failure = TypedCheckpointAdmissionFailure.OutcomeUnavailableRequiresReentry;
                    return false;
                }
                if (frame.GrantReceipts == null ||
                    !frame.GrantReceipts.TryValidateAgainstLedger(
                        obligations.GrantEvents, out _, out _))
                {
                    failure = TypedCheckpointAdmissionFailure.CrossComponentMismatch;
                    return false;
                }
                if (frame.ArtifactProjections == null ||
                    (TypedCheckpointReader.IsActiveCharacter(manifest,
                        descriptor.SteamId) && !hasExactResiduals))
                {
                    failure = TypedCheckpointAdmissionFailure.OutcomeUnavailableRequiresReentry;
                    return false;
                }

                ulong nextRetained;
                try { nextRetained = checked(retainedCapsuleFrameBytes + (ulong)frame.EncodedLength); }
                catch (OverflowException)
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidManifest;
                    return false;
                }
                if (nextRetained > MaximumRetainedCapsuleFrameBytes ||
                    nextRetained > manifest.TotalContentBytes)
                {
                    failure = TypedCheckpointAdmissionFailure.InvalidManifest;
                    return false;
                }

                characters[characterIndex] = new TypedCheckpointCharacter(
                    descriptor, frame, manifestPosition, residuals, hasExactResiduals);
                retainedCapsuleFrameBytes = nextRetained;
                failure = TypedCheckpointAdmissionFailure.None;
                return IsOwnerCurrent();
            }

            private bool TryComplete(out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.CrossComponentMismatch;
                for (int i = 0; i < characters.Length; i++)
                    if (characters[i] == null) return false;

                if (!IsOwnerCurrent() || nativeMetadata == null ||
                    nativeMetadataEvidence == null || positions == null ||
                    obligations == null || mutationReceipts == null)
                {
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                if (!JoinerProfileManager.TryValidateTypedArtifactContent(
                        manifest, obligations, characters, decodedSave,
                        nativeDataDigest, IsOwnerCurrent,
                        out ArtifactProjectionClosureResult artifactClosure, out _) ||
                    !IsOwnerCurrent())
                {
                    failure = IsOwnerCurrent()
                        ? TypedCheckpointAdmissionFailure.CrossComponentMismatch
                        : TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }

                var created = new TypedCheckpointCustody(owner, manifest, reference,
                    decodedSave, decodedMap, obligations, mutationReceipts, positions,
                    nativeMetadata, nativeMetadataEvidence, nativeWorldSeed,
                    artifactClosure, nativeDataDigest, characters);
                custody = created;
                if (!owner.TryPublishTypedCustody(this, created))
                {
                    custody = null;
                    failure = TypedCheckpointAdmissionFailure.Superseded;
                    return false;
                }
                failure = TypedCheckpointAdmissionFailure.None;
                return true;
            }

            private bool IsOwnerCurrent()
            {
                try
                {
                    if (failed || owner == null ||
                        !owner.IsTransferPreparationCurrent()) return false;
                    return owner.IsPassiveTransferPreparationCurrent();
                }
                catch (Exception) { return false; }
            }

            private static bool IsManifestWellFormed(CheckpointManifest manifest,
                CampaignRevisionReference expectedReference,
                CheckpointManifest parent,
                out TypedCheckpointAdmissionFailure failure)
            {
                failure = TypedCheckpointAdmissionFailure.InvalidManifest;
                if (manifest?.IsFreshEnrollmentBase == true)
                {
                    failure = TypedCheckpointAdmissionFailure.BootstrapIncomplete;
                    return false;
                }
                if (manifest == null || expectedReference == null || manifest.Lineage == null ||
                    manifest.NativeData == null || manifest.NativeInfo == null ||
                    manifest.NativePositions == null || manifest.GrantLedger == null ||
                    manifest.MutationReceipts == null || manifest.CharacterCount < 1 ||
                    manifest.CharacterCount > CheckpointManifest.MaxCharacters ||
                    manifest.ActivePlayerCount < 1 ||
                    manifest.ActivePlayerCount > CheckpointManifest.MaxActivePlayers ||
                    manifest.NativeData.FormatVersion != 1 ||
                    !CheckpointNativeMetadata.IsSupportedInfoFormatVersion(
                        manifest.NativeInfo.FormatVersion) ||
                    manifest.NativePositions.FormatVersion != CheckpointCharacterPositionsCodec.Version ||
                    manifest.GrantLedger.FormatVersion != CampaignObligationsCodec.Version ||
                    manifest.TotalContentBytes > CheckpointManifest.MaxTotalContentBytes ||
                    !TypedCheckpointReader.MeasureInventory(manifest,
                        out ulong measuredTotal) || measuredTotal != manifest.TotalContentBytes ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference actualReference, out _) ||
                    !actualReference.Equals(expectedReference)) return false;

                CampaignRevisionReference expectedParent = manifest.Lineage.Parent;
                if (manifest.Lineage.Kind == CampaignLineageKind.NewCampaign)
                {
                    if (expectedParent != null || parent != null) return false;
                }
                else
                {
                    if (expectedParent == null || parent == null ||
                        !CheckpointManifestCodec.TryGetReference(parent,
                            out CampaignRevisionReference parentReference, out _) ||
                        !parentReference.Equals(expectedParent))
                    {
                        failure = TypedCheckpointAdmissionFailure.ParentUnavailable;
                        return false;
                    }
                }

                failure = TypedCheckpointAdmissionFailure.None;
                return true;
            }

            private bool ComponentBytesMatch(CheckpointBlobReference descriptor,
                byte[] bytes)
            {
                if (descriptor == null || bytes == null || bytes.Length == 0 ||
                    (ulong)bytes.LongLength != descriptor.ByteLength) return false;
                int maximum = descriptor.ByteLength > int.MaxValue
                    ? 0 : (int)descriptor.ByteLength;
                if (maximum <= 0 || maximum > (int)CheckpointManifest.MaxTotalContentBytes)
                    return false;
                return TypedCheckpointReader.BytesEqual(
                    TypedCheckpointReader.Hash(bytes), descriptor.GetHash());
            }

            private static int MaximumBytesForComponent(int index)
            {
                if (index == 1) return (int)CheckpointManifest.MaxNativeInfoBytes;
                if (index == 2) return (int)CheckpointManifest.MaxNativePositionsBytes;
                if (index == 3) return (int)CheckpointManifest.MaxGrantLedgerBytes;
                if (index == 4) return (int)CheckpointManifest.MaxMutationReceiptsBytes;
                return index >= 5 ? (int)CheckpointManifest.MaxCharacterBytes : 0;
            }
        }
    }
}
