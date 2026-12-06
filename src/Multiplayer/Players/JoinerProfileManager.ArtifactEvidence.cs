using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Passive native artifact evidence builders: the ledger-driven world-node snapshots and the
    /// saved-host shadow. Moved verbatim from the install partial so the load path and the
    /// publication evidence provider share one body.
    /// </summary>
    public partial class JoinerProfileManager
    {
        internal static bool TryBuildWorldSnapshots(ArtifactCustodyLedger ledger,
            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            byte[] nativeDigest, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] snapshots,
            out List<NativeArtifactItemLocator.Location> locations,
            out CampaignObligationsFailure failure)
        {
            snapshots = null;
            locations = null;
            failure = CampaignObligationsFailure.InvalidProjection;
            var result = new List<ArtifactProjectionWorldNodeSnapshot>();
            var resolved = new List<NativeArtifactItemLocator.Location>();
            var locationIndex = new ArtifactLocationIndex();
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord record = ledger.GetArtifact(i);
                if (record.Custody != ArtifactCustodyKind.World) continue;
                ArtifactProjectionBinding projection = record.Projection;
                if (!string.Equals(record.ItemAdapterId,
                        NativeArtifactItemLocator.ItemAdapterId, StringComparison.Ordinal) ||
                    record.ItemAdapterVersion != NativeArtifactItemLocator.ItemAdapterVersion ||
                    projection == null || projection.Domain != ArtifactProjectionDomain.WorldSnapshot ||
                    !BytesEqual(projection.GetContainerDigest(), nativeDigest) ||
                    !nativeRoots.TryResolveWorld(projection.Locator,
                        out NativeArtifactItemLocator.Location location, out _) ||
                    location.Item == null || string.IsNullOrEmpty(location.Item.id) ||
                    !PersistentNativeIdMatches(projection.PersistentNativeId,
                        location.PersistentNativeId)) return false;
                bool campaignChestItem = nativeRoots.IsCampaignChestItemLocation(
                    location, out _);
                if (campaignChestItem
                        ? !nativeRoots.TryPinCampaignChestLocation(location)
                        : !nativeRoots.TryPinLocation(location)) return false;
                Func<bool> current = () => IsArtifactPreparationCurrent(isCurrent) &&
                    nativeRoots.IsStillCurrent();
                byte[] payload;
                bool serialized = campaignChestItem
                    ? TrySerializeCampaignChestArtifactItem(location.Item,
                        current,
                        nativeRoots.SemanticPins, out payload, out _)
                    : TrySerializeArtifactItem(location.Item,
                        ItemOwnershipContext.CampaignWorldState,
                        out payload, out _, nativeRoots.SemanticPins);
                if (!serialized ||
                    !IsArtifactPreparationCurrent(isCurrent) ||
                    !nativeRoots.IsRootShellCurrent() ||
                    !nativeRoots.IsLocationCurrent(location) ||
                    !BytesEqual(payload, record.GetCanonicalItemPayload())) return false;

                if (!ArtifactProjectionWorldNodeSnapshot.TryCreatePassive(
                        record.Key, record.CustodyRevision, projection.ProjectionId,
                        projection.WorldBindingId, projection.WorldSnapshotRevision,
                        nativeDigest, projection.Locator, projection.PersistentNativeId,
                        HashArtifactBytes(payload), record.ItemAdapterId,
                        record.ItemAdapterVersion,
                        out ArtifactProjectionWorldNodeSnapshot snapshot)) return false;
                if (!locationIndex.TryAdd(location))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
                result.Add(snapshot);
                resolved.Add(location);
            }
            if (result.Count > ArtifactCustodyLedger.MaximumArtifacts)
            {
                failure = CampaignObligationsFailure.TooManyRecords;
                return false;
            }
            snapshots = result.ToArray();
            locations = resolved;
            failure = CampaignObligationsFailure.None;
            return true;
        }

        internal static bool TryBuildSavedHostShadow(ulong hostOwner,
            CampaignCharacterRecordFrame hostFrame,
            CampaignCharacterArtifactProjectionSection hostSection,
            ArtifactProjectionCapsuleSnapshot[] capsules,
            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
            Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection,
            List<NativeArtifactItemLocator.Location> worldLocations,
            ArtifactProjectionNativeSaveContentDescriptor nativeDescriptor,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet detachedProfilePins,
            bool supportsNestedPersonalItems,
            out ArtifactProjectionSavedHostShadowSnapshot snapshot,
            out CampaignObligationsFailure failure)
        {
            snapshot = null;
            failure = CampaignObligationsFailure.ProjectionMismatch;
            int capsuleIndex = -1;
            for (int i = 0; i < capsules.Length; i++)
                if (capsules[i].OwnerActorSteamId == hostOwner)
                {
                    if (capsuleIndex >= 0) return false;
                    capsuleIndex = i;
                }
            if (capsuleIndex < 0 || hostSection.Count > ArtifactCustodyLedger.MaximumArtifacts ||
                !IsArtifactPreparationCurrent(isCurrent)) return false;

            byte[] hostEncoded = hostFrame.GetEncodedBytes();
            if (!JoinerProfile.TryDeserializeCheckpointCharacter(hostEncoded,
                    hostOwner, isCurrent, out JoinerProfile hostProfile, out _) ||
                hostProfile == null ||
                !hostProfile.TryGetPreparedArtifactRoots(
                    out NativeArtifactItemLocator.ProfileRoots profileRoots) ||
                !TryPinDetachedProfileRoots(profileRoots, detachedProfilePins,
                    supportsNestedPersonalItems) ||
                !nativeRoots.IsStillCurrent()) return false;
            if (!TryValidateSavedHostRootProjection(hostProfile, profileRoots,
                    nativeRoots, isCurrent, detachedProfilePins,
                    supportsNestedPersonalItems)) return false;

            var shadowRows = new List<ArtifactProjectionNativeShadowRow>();
            var locationIndex = new ArtifactLocationIndex();
            for (int i = 0; i < worldLocations.Count; i++)
                if (!locationIndex.TryAdd(worldLocations[i]))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
            for (int i = 0; i < hostSection.Count; i++)
            {
                CampaignCharacterArtifactProjectionRow ownerRow = hostSection.GetRow(i);
                if (!currentByProjection.TryGetValue(ownerRow.ProjectionId,
                        out ArtifactCustodyRecord record))
                {
                    if (retiredByProjection.ContainsKey(ownerRow.ProjectionId)) continue;
                    failure = CampaignObligationsFailure.UnexpectedProjection;
                    return false;
                }
                ArtifactProjectionBinding binding = record.Projection;
                if (record.Custody != ArtifactCustodyKind.Carried || binding == null ||
                    !string.Equals(record.ItemAdapterId,
                        NativeArtifactItemLocator.ItemAdapterId, StringComparison.Ordinal) ||
                    record.ItemAdapterVersion != NativeArtifactItemLocator.ItemAdapterVersion ||
                    binding.Domain != ArtifactProjectionDomain.OwnerProfile ||
                    binding.OwnerActorSteamId != hostOwner ||
                    !record.Key.Equals(ownerRow.Key) ||
                    record.CustodyRevision != ownerRow.CustodyRevision ||
                    binding.ProjectionId != ownerRow.ProjectionId ||
                    !string.Equals(binding.Locator, ownerRow.ExactNodeLocator,
                        StringComparison.Ordinal) ||
                    !BytesEqual(record.GetItemPayloadDigest(),
                        ownerRow.GetItemPayloadDigest()))
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }
                if (!NativeArtifactItemLocator.TryResolveProfile(ownerRow.ExactNodeLocator,
                        profileRoots, out NativeArtifactItemLocator.Location profileLocation, out _) ||
                    !nativeRoots.TryResolveSavedHostShadow(ownerRow.ExactNodeLocator,
                        profileRoots, IsArtifactItemPresent(profileRoots.Overhead),
                        out NativeArtifactItemLocator.Location nativeLocation,
                        out string nativeLocator, out _) ||
                    profileLocation == null || nativeLocation == null ||
                    !nativeRoots.TryPinLocation(nativeLocation,
                        supportsNestedPersonalItems)) return false;

                if (!TrySerializeArtifactItem(nativeLocation.Item,
                        ItemOwnershipContext.SteamIdCharacterState,
                        out byte[] nativePayload, out _, nativeRoots.SemanticPins) ||
                    !IsArtifactPreparationCurrent(isCurrent) ||
                    !nativeRoots.IsRootShellCurrent() ||
                    !nativeRoots.IsLocationCurrent(nativeLocation) ||
                    !ProfileRootsStillCurrent(hostProfile, profileRoots)) return false;
                if (IsOverheadRootLocator(ownerRow.ExactNodeLocator))
                {
                    if (!TryCreateMarkedOverheadPayload(profileRoots.Overhead,
                            nativeRoots, isCurrent, detachedProfilePins,
                            out byte[] expectedNativePayload) ||
                        !BytesEqual(nativePayload, expectedNativePayload)) return false;
                }
                else if (!BytesEqual(nativePayload, record.GetCanonicalItemPayload()))
                    return false;
                if (!locationIndex.TryAdd(nativeLocation))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
                if (!ArtifactProjectionNativeShadowRow.TryCreate(ownerRow.Key,
                        ownerRow.CustodyRevision, ownerRow.ProjectionId,
                        ownerRow.GetItemPayloadDigest(), nativeLocator,
                        record.ItemAdapterId, record.ItemAdapterVersion,
                        out ArtifactProjectionNativeShadowRow shadowRow)) return false;
                shadowRows.Add(shadowRow);
            }

            byte[] capsuleBytes = hostFrame.GetEncodedBytes();
            byte[] capsuleDigest = HashArtifactBytes(capsuleBytes);
            if (!ArtifactProjectionSavedHostShadowSnapshot.TryCreatePassive(hostOwner,
                    hostFrame.EncodingVersion, (ulong)capsuleBytes.Length, capsuleDigest,
                    nativeDescriptor.FormatVersion, nativeDescriptor.ByteLength,
                    nativeDescriptor.GetDigest(), shadowRows,
                    out snapshot)) return false;
            failure = CampaignObligationsFailure.None;
            return nativeRoots.IsStillCurrent() && detachedProfilePins.IsStillCurrent() &&
                IsArtifactPreparationCurrent(isCurrent);
        }
    }
}
