using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One immutable retained character admitted from an exact committed
    /// checkpoint. The frame keeps the actual wire version and exact encoded
    /// bytes; position and mixed residuals are parsed semantic values. This
    /// object never retains a mutable JoinerProfile candidate.
    /// </summary>
    internal sealed class TypedCheckpointCharacter
    {
        private readonly PersonalMixedStatResiduals mixedResiduals;

        internal TypedCheckpointCharacter(CheckpointCharacterReference descriptor,
            CampaignCharacterRecordFrame frame,
            CheckpointCharacterPosition position,
            PersonalMixedStatResiduals ownedMixedResiduals,
            bool hasExactMixedResiduals)
        {
            Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
            Frame = frame ?? throw new ArgumentNullException(nameof(frame));
            Position = position ?? throw new ArgumentNullException(nameof(position));
            if (hasExactMixedResiduals && ownedMixedResiduals == null)
                throw new ArgumentNullException(nameof(ownedMixedResiduals));
            mixedResiduals = ownedMixedResiduals;
            HasExactMixedResiduals = hasExactMixedResiduals;
        }

        internal CheckpointCharacterReference Descriptor { get; }
        internal CampaignCharacterRecordFrame Frame { get; }
        internal CheckpointCharacterPosition Position { get; }
        internal bool HasExactMixedResiduals { get; }
        internal bool HasExactFormat18Body =>
            CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(Frame.ProfileFormatVersion) &&
            HasExactMixedResiduals;

        // PersonalMixedStatResiduals is immutable and exposes no mutable array.
        internal PersonalMixedStatResiduals MixedResiduals => mixedResiduals;
        internal byte[] GetEncodedBytes() => Frame.GetEncodedBytes();
        internal byte[] GetProfileBody() => Frame.GetProfileBody();
    }

    /// <summary>
    /// Exact selected-head custody after a whole checkpoint's persisted
    /// components and retained capsule bodies have passed typed validation.
    /// This pins content, source freshness and the exact post-decode native
    /// save object. It does not itself grant mutation or artifact-node
    /// authority; those operations require their separate sealed runtime
    /// preparations.
    /// </summary>
    internal sealed class TypedCheckpointCustody
    {
        private readonly CheckpointCommittedSnapshot source;
        private readonly CheckpointManifest selectedManifest;
        private readonly CampaignRevisionReference selectedReference;
        private readonly GameSave decodedSave;
        private readonly object decodedMap;
        private readonly object postDecodeSourceIdentity;
        private readonly object receivedEntryOwner;
        private readonly byte[] nativeDataDigest;
        private readonly TypedCheckpointCharacter[] characters;

        internal TypedCheckpointCustody(CheckpointCommittedSnapshot ownedSource,
            GameSave exactDecodedSave, object ownedPostDecodeSourceIdentity,
            CampaignObligationsBundle obligations,
            MutationReceipts mutationReceipts,
            CheckpointCharacterPositions positions,
            CheckpointNativeMetadata nativeMetadata,
            CheckpointNativeMetadataEvidence nativeMetadataEvidence,
            int nativeWorldSeed,
            ArtifactProjectionClosureResult artifactClosure,
            byte[] ownedNativeDataDigest,
            TypedCheckpointCharacter[] ownedCharacters)
        {
            source = ownedSource ?? throw new ArgumentNullException(nameof(ownedSource));
            selectedManifest = ownedSource.Manifest ??
                throw new ArgumentException("selected snapshot has no manifest", nameof(ownedSource));
            selectedReference = ownedSource.Reference ??
                throw new ArgumentException("selected snapshot has no reference", nameof(ownedSource));
            decodedSave = exactDecodedSave ??
                throw new ArgumentNullException(nameof(exactDecodedSave));
            decodedMap = exactDecodedSave.map;
            postDecodeSourceIdentity = ownedPostDecodeSourceIdentity ??
                throw new ArgumentNullException(nameof(ownedPostDecodeSourceIdentity));
            receivedEntryOwner = null;
            Obligations = obligations ?? throw new ArgumentNullException(nameof(obligations));
            MutationReceipts = mutationReceipts ??
                throw new ArgumentNullException(nameof(mutationReceipts));
            Positions = positions ?? throw new ArgumentNullException(nameof(positions));
            NativeMetadata = nativeMetadata ?? throw new ArgumentNullException(nameof(nativeMetadata));
            NativeMetadataEvidence = nativeMetadataEvidence ??
                throw new ArgumentNullException(nameof(nativeMetadataEvidence));
            NativeWorldSeed = nativeWorldSeed;
            ArtifactProjectionClosure = artifactClosure ?? throw new ArgumentNullException(nameof(artifactClosure));
            if (!ArtifactProjectionClosure.IsContentOnly ||
                ArtifactProjectionClosure.IsNativeNodeAuthority ||
                ArtifactProjectionClosure.IsMutationAuthority)
                throw new ArgumentException("artifact closure must remain passive content", nameof(artifactClosure));
            if (ownedNativeDataDigest == null || ownedNativeDataDigest.Length != 32)
                throw new ArgumentException("native data digest is invalid", nameof(ownedNativeDataDigest));
            nativeDataDigest = (byte[])ownedNativeDataDigest.Clone();
            characters = ownedCharacters == null
                ? throw new ArgumentNullException(nameof(ownedCharacters))
                : (TypedCheckpointCharacter[])ownedCharacters.Clone();
            if (characters.Length != selectedManifest.CharacterCount)
                throw new ArgumentException("typed character set differs from the manifest", nameof(ownedCharacters));
        }

        /// <summary>
        /// Closed received-entry variant. The opaque owner is accepted only
        /// when SaveTransferManager recognizes its exact private row/source and
        /// already admitted native result. LocalHost construction remains on
        /// the original snapshot-bound constructor above.
        /// </summary>
        internal TypedCheckpointCustody(object exactReceivedOwner,
            CheckpointManifest ownedManifest,
            CampaignRevisionReference ownedReference,
            GameSave exactDecodedSave, object exactDecodedMap,
            CampaignObligationsBundle obligations,
            MutationReceipts mutationReceipts,
            CheckpointCharacterPositions positions,
            CheckpointNativeMetadata nativeMetadata,
            CheckpointNativeMetadataEvidence nativeMetadataEvidence,
            int nativeWorldSeed,
            ArtifactProjectionClosureResult artifactClosure,
            byte[] ownedNativeDataDigest,
            TypedCheckpointCharacter[] ownedCharacters)
        {
            if (exactReceivedOwner == null || ownedManifest == null ||
                ownedReference == null || exactDecodedSave == null ||
                exactDecodedMap == null ||
                !ReferenceEquals(exactDecodedSave.map, exactDecodedMap) ||
                ownedNativeDataDigest == null || ownedNativeDataDigest.Length != 32 ||
                !SaveTransferManager.IsReceivedEntryOwnerCurrentForTypedCustody(
                    exactReceivedOwner, ownedManifest, ownedReference,
                    exactDecodedSave, exactDecodedMap, ownedNativeDataDigest))
                throw new ArgumentException("received typed custody is not bound to its exact owner/source",
                    nameof(exactReceivedOwner));

            receivedEntryOwner = exactReceivedOwner;
            source = null;
            selectedManifest = ownedManifest;
            selectedReference = ownedReference;
            decodedSave = exactDecodedSave;
            decodedMap = exactDecodedMap;
            postDecodeSourceIdentity = exactReceivedOwner;
            Obligations = obligations ?? throw new ArgumentNullException(nameof(obligations));
            MutationReceipts = mutationReceipts ??
                throw new ArgumentNullException(nameof(mutationReceipts));
            Positions = positions ?? throw new ArgumentNullException(nameof(positions));
            NativeMetadata = nativeMetadata ?? throw new ArgumentNullException(nameof(nativeMetadata));
            NativeMetadataEvidence = nativeMetadataEvidence ??
                throw new ArgumentNullException(nameof(nativeMetadataEvidence));
            NativeWorldSeed = nativeWorldSeed;
            ArtifactProjectionClosure = artifactClosure ??
                throw new ArgumentNullException(nameof(artifactClosure));
            if (!ArtifactProjectionClosure.IsContentOnly ||
                ArtifactProjectionClosure.IsNativeNodeAuthority ||
                ArtifactProjectionClosure.IsMutationAuthority)
                throw new ArgumentException("artifact closure must remain passive content", nameof(artifactClosure));
            nativeDataDigest = (byte[])ownedNativeDataDigest.Clone();
            characters = ownedCharacters == null
                ? throw new ArgumentNullException(nameof(ownedCharacters))
                : (TypedCheckpointCharacter[])ownedCharacters.Clone();
            if (characters.Length != selectedManifest.CharacterCount)
                throw new ArgumentException("typed character set differs from the manifest", nameof(ownedCharacters));
        }

        internal CampaignRevisionReference SelectedReference => selectedReference;
        internal CheckpointManifest SelectedManifest => selectedManifest;
        internal GameSave DecodedSave => decodedSave;
        internal object DecodedMap => decodedMap;
        internal CampaignObligationsBundle Obligations { get; }
        internal MutationReceipts MutationReceipts { get; }
        internal CheckpointCharacterPositions Positions { get; }
        internal CheckpointNativeMetadata NativeMetadata { get; }
        /// <summary>Content-only main-thread native metadata admission evidence.</summary>
        internal CheckpointNativeMetadataEvidence NativeMetadataEvidence { get; }
        internal int NativeWorldSeed { get; }
        /// <summary>Joint exact ledger/content closure; passive and non-authorizing.</summary>
        internal ArtifactProjectionClosureResult ArtifactProjectionClosure { get; }
        internal int NativeDataByteLength => checked((int)selectedManifest.NativeData.ByteLength);
        internal int CharacterCount => characters.Length;
        internal ulong SavedHostActorSteamId
        {
            get
            {
                for (int i = 0; i < Positions.PlayerCount; i++)
                    if (Positions.GetPlayer(i).IsHost)
                        return Positions.GetPlayer(i).SteamId;
                return 0UL;
            }
        }

        internal byte[] GetNativeDataDigest() => (byte[])nativeDataDigest.Clone();

        internal bool TryGetCharacter(ulong steamId,
            out TypedCheckpointCharacter character)
        {
            int low = 0;
            int high = characters.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                TypedCheckpointCharacter candidate = characters[middle];
                if (candidate.Descriptor.SteamId == steamId)
                {
                    character = candidate;
                    return true;
                }
                if (candidate.Descriptor.SteamId < steamId) low = middle + 1;
                else high = middle - 1;
            }
            character = null;
            return false;
        }

        /// <summary>
        /// Freshness of the exact selected checkpoint and its owned immutable
        /// manifest identity. This remains usable after the one-shot load token
        /// retires, so an active-world promotion can separately retain the
        /// selected-head pin.
        /// </summary>
        internal bool IsCurrent()
        {
            try
            {
                if (receivedEntryOwner != null)
                    return IsSourceLifetimeCurrent();
                return IsSourceLifetimeCurrent() &&
                    source.IsCurrentCommittedHead();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Diagnostics only: hands the received-entry pins that
        /// <see cref="IsSourceLifetimeCurrent"/> compares to a describer, which
        /// names the first one that no longer holds. Null for a local store.
        /// </summary>
        internal string DescribeReceivedSourceLifetime(
            Func<object, CheckpointManifest, CampaignRevisionReference, GameSave, object, byte[], string> describe)
        {
            try
            {
                return receivedEntryOwner == null || describe == null ? null :
                    describe(receivedEntryOwner, selectedManifest, selectedReference,
                        decodedSave, decodedMap, nativeDataDigest);
            }
            catch (Exception ex) { return "the description failed: " + ex.GetType().Name; }
        }

        /// <summary>
        /// Callback-free pin that the exact immutable snapshot remains open.
        /// Use this on hot live-state paths after a code-owned active-world
        /// generation has pinned the selected head; it deliberately does not
        /// acquire the publication root lease or reread the head file.
        /// </summary>
        internal bool IsSourceLifetimeCurrent()
        {
            try
            {
                if (receivedEntryOwner != null)
                    return SaveTransferManager.IsReceivedEntryOwnerCurrentForTypedCustody(
                        receivedEntryOwner, selectedManifest, selectedReference,
                        decodedSave, decodedMap, nativeDataDigest);
                return source != null && source.IsOpen &&
                    ReferenceEquals(source.Manifest, selectedManifest) &&
                    ReferenceEquals(source.Reference, selectedReference) &&
                    ReferenceEquals(decodedSave, DecodedSave);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Callback-free publication fence for the exact reader result and
        /// native snapshot that were admitted together. This checks retained
        /// object identity and lifetime only; moving-head freshness is checked
        /// separately before this fence.
        /// </summary>
        internal bool IsBoundToSourceLifetime(
            CheckpointCommittedSnapshot expectedSource,
            GameSave expectedDecodedSave,
            object expectedPostDecodeSourceIdentity) =>
            expectedSource != null &&
            receivedEntryOwner == null &&
            ReferenceEquals(source, expectedSource) &&
            ReferenceEquals(decodedSave, expectedDecodedSave) &&
            ReferenceEquals(postDecodeSourceIdentity,
                expectedPostDecodeSourceIdentity) &&
            IsSourceLifetimeCurrent();

        internal bool IsCurrentForDecodedSave(GameSave expectedSave) =>
            expectedSave != null && ReferenceEquals(decodedSave, expectedSave) && IsCurrent();

        internal bool IsPostDecodeSourceCurrent(GameSave expectedSave)
        {
            if (receivedEntryOwner != null)
                return ReferenceEquals(decodedSave, expectedSave) && IsCurrent();
            return IsCurrentForDecodedSave(expectedSave) &&
                LocalHostNativeReadCoordinator.IsPostDecodeSourceCurrent(
                    postDecodeSourceIdentity, expectedSave);
        }

        internal bool IsPostDecodeSourceExact(GameSave expectedSave)
        {
            if (receivedEntryOwner != null)
                return ReferenceEquals(decodedSave, expectedSave) &&
                    ReferenceEquals(decodedMap, expectedSave?.map) && IsCurrent();
            return IsCurrentForDecodedSave(expectedSave) &&
                LocalHostNativeReadCoordinator.IsPostDecodeSourceExact(
                    postDecodeSourceIdentity, expectedSave,
                    nativeDataDigest, NativeDataByteLength);
        }

        internal object PostDecodeSourceIdentity => postDecodeSourceIdentity;
        internal bool IsReceivedEntrySource => receivedEntryOwner != null;

        /// <summary>
        /// Re-reads the campaign's current committed head from the same store that
        /// produced this admission snapshot. The custody's selected reference is
        /// admission evidence only; a later selection or publication change is
        /// observed here rather than assumed away.
        /// </summary>
        internal bool TryReadCurrentHead(out CampaignRevisionReference head)
        {
            head = null;
            // Received-entry custody has no local publication store. Its exact
            // native source is fenced by the received owner, so this local-store
            // helper must refuse it instead of dereferencing the absent source.
            if (receivedEntryOwner != null || source == null) return false;
            return source.TryReadCurrentHead(out head, out _);
        }
    }
}
