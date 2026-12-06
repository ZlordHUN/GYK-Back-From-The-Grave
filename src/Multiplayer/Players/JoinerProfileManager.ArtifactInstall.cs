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
    public partial class JoinerProfileManager
    {
        private const int MaximumArtifactCapsules = 64;
        private static readonly UTF8Encoding ArtifactUtf8 =
            new UTF8Encoding(false, true);

        /// <summary>
        /// Joint passive artifact closure for an exact decoded native save and
        /// selected typed capsule set. This runs before TypedCheckpointCustody
        /// is minted, so the passive closure result cannot be mistaken for live
        /// authority. <paramref name="isCurrent"/> is cancellation/currentness
        /// only; it never authorizes a projection or a mutation.
        /// </summary>
        internal static bool TryValidateTypedArtifactContent(
            CheckpointManifest manifest,
            CampaignObligationsBundle obligations,
            IReadOnlyList<TypedCheckpointCharacter> typedCharacters,
            GameSave exactDecodedSave,
            byte[] verifiedNativeDataDigest,
            Func<bool> isCurrent,
            out ArtifactProjectionClosureResult passiveClosure,
            out CampaignObligationsFailure failure)
        {
            passiveClosure = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (manifest == null || obligations == null || typedCharacters == null ||
                exactDecodedSave == null || isCurrent == null ||
                manifest.Lineage == null || obligations.CampaignId != manifest.Lineage.CampaignId ||
                manifest.NativeData == null || manifest.CharacterCount < 1 ||
                manifest.CharacterCount > MaximumArtifactCapsules ||
                verifiedNativeDataDigest == null || verifiedNativeDataDigest.Length != 32)
                return false;

            byte[] ownedNativeDigest;
            try { ownedNativeDigest = (byte[])verifiedNativeDataDigest.Clone(); }
            catch (Exception) { return false; }

            // Pin native roots before consulting caller-owned list interfaces
            // or the cancellation/currentness callback. Those callbacks may
            // reenter game code, so capturing afterward could silently adopt
            // replacement roots as the selected decoded save.
            if (!NativeArtifactItemLocator.NativeSaveRoots.TryCapture(exactDecodedSave,
                    allowNullPlayerSecondarySlots: true,
                    out NativeArtifactItemLocator.NativeSaveRoots nativeRoots) ||
                !IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent())
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }

            int characterCount;
            TypedCheckpointCharacter[] frozenCharacters;
            try
            {
                characterCount = typedCharacters.Count;
                if (characterCount != manifest.CharacterCount ||
                    characterCount < 1 || characterCount > MaximumArtifactCapsules) return false;
                frozenCharacters = new TypedCheckpointCharacter[characterCount];
                for (int i = 0; i < characterCount; i++)
                    frozenCharacters[i] = typedCharacters[i];
            }
            catch (Exception) { return false; }
            if (!nativeRoots.IsStillCurrent())
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }
            if (!TryCreateNativeDescriptor(manifest.NativeData, ownedNativeDigest,
                    out ArtifactProjectionNativeSaveContentDescriptor nativeDescriptor)) return false;

            ArtifactCustodyLedger ledger = obligations.ArtifactCustody;
            if (ledger == null || ledger.CampaignId != obligations.CampaignId ||
                ledger.EncodingVersion != 2 ||
                ledger.ArtifactCount > ArtifactCustodyLedger.MaximumArtifacts ||
                ledger.RetiredProjectionCount > ArtifactCustodyLedger.MaximumRetiredProjections)
            {
                failure = CampaignObligationsFailure.ProjectionHistoryUnknown;
                return false;
            }

            // Freeze the exact decoded roots before any boundary checker or
            // cancellation callback can reenter native code.
            if (!IsArtifactPreparationCurrent(isCurrent) ||
                !CampaignSaveFieldBoundary.EnsureCoverage(exactDecodedSave) ||
                !nativeRoots.IsStillCurrent() ||
                !CampaignMapStateBoundary.TryValidate(exactDecodedSave.map, out _) ||
                !nativeRoots.IsStillCurrent() ||
                !CampaignNestedStateBoundary.TryValidate(exactDecodedSave, out _) ||
                !nativeRoots.IsStillCurrent() ||
                !NativeFullSaveGraphBoundary.TryValidate(exactDecodedSave, out _) ||
                !nativeRoots.IsStillCurrent() ||
                !IsArtifactPreparationCurrent(isCurrent))
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }

            if (!TryBuildArtifactProjectionLookup(ledger,
                    out Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
                    out Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection))
                return false;

            var detachedProfilePins = new NativeArtifactItemLocator.ItemContentPinSet();
            var capsules = new ArtifactProjectionCapsuleSnapshot[characterCount];
            ulong hostOwner = 0UL;
            CampaignCharacterRecordFrame hostFrame = null;
            CampaignCharacterArtifactProjectionSection hostSection = null;
            for (int i = 0; i < characterCount; i++)
            {
                TypedCheckpointCharacter character = frozenCharacters[i];
                if (character == null || character.Frame == null ||
                    character.Descriptor == null || character.Position == null ||
                    character.Descriptor.SteamId != character.Frame.SteamId ||
                    character.Descriptor.Revision != character.Frame.CharacterRevision ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(character.Frame.EncodingVersion) ||
                    character.Frame.ArtifactProjections == null)
                {
                    failure = CampaignObligationsFailure.ProjectionHistoryUnknown;
                    return false;
                }
                if (!manifest.TryGetCharacter(character.Descriptor.SteamId,
                        out CheckpointCharacterReference selectedDescriptor) ||
                    !selectedDescriptor.Equals(character.Descriptor) ||
                    selectedDescriptor.State == null ||
                    selectedDescriptor.State.FormatVersion != character.Frame.EncodingVersion)
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }

                byte[] encoded = character.GetEncodedBytes();
                byte[] body = character.GetProfileBody();
                byte[] encodedDigest = HashArtifactBytes(encoded);
                byte[] bodyDigest = HashArtifactBytes(body);
                if (encoded == null || body == null ||
                    (ulong)encoded.Length != selectedDescriptor.State.ByteLength ||
                    !BytesEqual(encodedDigest, selectedDescriptor.State.GetHash()) ||
                    character.Frame.ArtifactProjections.OwnerSteamId != character.Descriptor.SteamId ||
                    character.Frame.ArtifactProjections.CharacterRevision != character.Descriptor.Revision ||
                    !BytesEqual(character.Frame.ArtifactProjections.GetProfileBodyDigest(), bodyDigest))
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }

                CampaignCharacterArtifactProjectionSection section =
                    character.Frame.ArtifactProjections;
                if (section.Count > ArtifactCustodyLedger.MaximumArtifacts)
                {
                    failure = CampaignObligationsFailure.TooManyRecords;
                    return false;
                }
                var contentRows = new ArtifactProjectionContentRow[section.Count];
                for (int rowIndex = 0; rowIndex < contentRows.Length; rowIndex++)
                {
                    CampaignCharacterArtifactProjectionRow sourceRow = section.GetRow(rowIndex);
                    ArtifactCustodyRecord current = null;
                    RetiredArtifactProjectionRecord retired = null;
                    bool foundCurrent = sourceRow != null &&
                        currentByProjection.TryGetValue(sourceRow.ProjectionId,
                            out current);
                    bool foundRetired = sourceRow != null && !foundCurrent &&
                        retiredByProjection.TryGetValue(sourceRow.ProjectionId,
                            out retired);
                    if (sourceRow == null || sourceRow.ProjectionId == Guid.Empty ||
                        (!foundCurrent && !foundRetired))
                    {
                        failure = CampaignObligationsFailure.UnexpectedProjection;
                        return false;
                    }
                    string adapterId = current != null ? current.ItemAdapterId : retired.ItemAdapterId;
                    uint adapterVersion = current != null ? current.ItemAdapterVersion : retired.ItemAdapterVersion;
                    if (!ArtifactProjectionContentRow.TryCreate(sourceRow.Key,
                            sourceRow.CustodyRevision, sourceRow.ProjectionId,
                            sourceRow.GetItemPayloadDigest(), sourceRow.ExactNodeLocator,
                            adapterId, adapterVersion, out contentRows[rowIndex]))
                    {
                        failure = CampaignObligationsFailure.InvalidProjection;
                        return false;
                    }
                }
                if (!ArtifactProjectionCapsuleSnapshot.TryCreatePassive(
                        character.Frame.EncodingVersion, (ulong)encoded.Length,
                        encodedDigest, character.Descriptor.SteamId,
                        character.Descriptor.Revision, bodyDigest, contentRows,
                        out capsules[i]))
                {
                    failure = CampaignObligationsFailure.InvalidProjection;
                    return false;
                }
                if (character.Position.IsHost)
                {
                    if (hostOwner != 0UL)
                    {
                        failure = CampaignObligationsFailure.ProjectionOverlap;
                        return false;
                    }
                    hostOwner = character.Descriptor.SteamId;
                    hostFrame = character.Frame;
                    hostSection = section;
                }

                if (section.Count > 0)
                {
                    bool supportsNestedPersonalItems = character.Frame.ProfileFormatVersion ==
                        CampaignCharacterRecordCodec.ProfileFormatVersion;
                    if (!TryValidateDetachedCapsuleRows(character, contentRows,
                            currentByProjection, retiredByProjection,
                            isCurrent, nativeRoots, detachedProfilePins,
                            supportsNestedPersonalItems, out failure)) return false;
                }
                if (!IsArtifactPreparationCurrent(isCurrent) ||
                    !nativeRoots.IsStillCurrent())
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }
            }

            if (hostOwner == 0UL || hostFrame == null || hostSection == null)
            {
                failure = CampaignObligationsFailure.MissingProjection;
                return false;
            }
            bool supportsNestedHostItems = hostFrame.ProfileFormatVersion ==
                CampaignCharacterRecordCodec.ProfileFormatVersion;
            if (nativeRoots.PlayerContainsNullSecondarySlots &&
                !supportsNestedHostItems)
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }

            if (!TryBuildWorldSnapshots(ledger, currentByProjection,
                    nativeRoots, ownedNativeDigest, isCurrent,
                    out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
                    out List<NativeArtifactItemLocator.Location> worldLocations,
                    out failure) ||
                !TryBuildSavedHostShadow(hostOwner, hostFrame, hostSection,
                    capsules, currentByProjection, retiredByProjection,
                    worldLocations, nativeDescriptor, nativeRoots,
                    isCurrent, detachedProfilePins, supportsNestedHostItems,
                    out ArtifactProjectionSavedHostShadowSnapshot hostShadow,
                    out failure)) return false;

            if (!IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent() ||
                !detachedProfilePins.IsStillCurrent())
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }
            if (!ArtifactProjectionClosure.TryValidateContent(ledger, capsules,
                    worldNodes, nativeDescriptor, hostShadow,
                    out passiveClosure, out failure))
            {
                passiveClosure = null;
                return false;
            }
            if (!IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent() ||
                !detachedProfilePins.IsStillCurrent())
            {
                passiveClosure = null;
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }
            return true;
        }

        private static bool TryCreateNativeDescriptor(CheckpointBlobReference nativeData,
            byte[] verifiedDigest,
            out ArtifactProjectionNativeSaveContentDescriptor descriptor)
        {
            descriptor = null;
            if (nativeData == null || nativeData.FormatVersion != 1 ||
                nativeData.ByteLength == 0UL ||
                !BytesEqual(nativeData.GetHash(), verifiedDigest)) return false;
            return ArtifactProjectionNativeSaveContentDescriptor.TryCreatePassive(
                nativeData.FormatVersion, nativeData.ByteLength, verifiedDigest,
                out descriptor);
        }

        internal static bool TryBuildArtifactProjectionLookup(ArtifactCustodyLedger ledger,
            out Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
            out Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection)
        {
            currentByProjection = new Dictionary<Guid, ArtifactCustodyRecord>();
            retiredByProjection = new Dictionary<Guid, RetiredArtifactProjectionRecord>();
            try
            {
                for (int i = 0; i < ledger.ArtifactCount; i++)
                {
                    ArtifactCustodyRecord record = ledger.GetArtifact(i);
                    if (record.Projection != null)
                    {
                        Guid projectionId = record.Projection.ProjectionId;
                        if (currentByProjection.ContainsKey(projectionId)) return false;
                        currentByProjection.Add(projectionId, record);
                    }
                }
                for (int i = 0; i < ledger.RetiredProjectionCount; i++)
                {
                    RetiredArtifactProjectionRecord record = ledger.GetRetiredProjection(i);
                    if (record == null || retiredByProjection.ContainsKey(record.ProjectionId))
                        return false;
                    retiredByProjection.Add(record.ProjectionId, record);
                }
                foreach (Guid projectionId in currentByProjection.Keys)
                    if (retiredByProjection.ContainsKey(projectionId)) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateDetachedCapsuleRows(
            TypedCheckpointCharacter character,
            ArtifactProjectionContentRow[] contentRows,
            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection,
            Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            NativeArtifactItemLocator.ItemContentPinSet detachedProfilePins,
            bool supportsNestedPersonalItems,
            out CampaignObligationsFailure failure)
        {
            failure = CampaignObligationsFailure.ProjectionMismatch;
            if (!IsArtifactPreparationCurrent(isCurrent)) return false;
            byte[] encoded = character.GetEncodedBytes();
            if (!JoinerProfile.TryDeserializeCheckpointCharacter(encoded,
                    character.Descriptor.SteamId, isCurrent,
                    out JoinerProfile profile, out _)) return false;
            if (profile == null || profile.RecordedSteamId != character.Descriptor.SteamId ||
                profile.SourceCapsuleCustody == null ||
                !BytesEqual(profile.SourceCapsuleCustody.GetEncodedBytes(), encoded) ||
                !profile.TryGetPreparedArtifactRoots(
                    out NativeArtifactItemLocator.ProfileRoots profileRoots) ||
                !TryPinDetachedProfileRoots(profileRoots, detachedProfilePins,
                    supportsNestedPersonalItems) ||
                !IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent()) return false;

            var locationIndex = new ArtifactLocationIndex();
            for (int i = 0; i < contentRows.Length; i++)
            {
                ArtifactProjectionContentRow row = contentRows[i];
                if (row.ItemAdapterId != NativeArtifactItemLocator.ItemAdapterId ||
                    row.ItemAdapterVersion != NativeArtifactItemLocator.ItemAdapterVersion ||
                    !NativeArtifactItemLocator.TryResolveProfile(row.ExactNodeLocator,
                        profileRoots, out NativeArtifactItemLocator.Location location, out _) ||
                    location.Item == null || string.IsNullOrEmpty(location.Item.id) ||
                    !location.IsStillCurrent()) return false;
                if (!locationIndex.TryAdd(location))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }

                if (!TrySerializeArtifactItem(location.Item,
                        ItemOwnershipContext.SteamIdCharacterState,
                        out byte[] payload, out _, detachedProfilePins) ||
                    !IsArtifactPreparationCurrent(isCurrent) ||
                    !profile.AreArtifactRootsCurrent(profileRoots) ||
                    !location.IsStillCurrent() || !nativeRoots.IsRootShellCurrent() ||
                    !BytesEqual(HashArtifactBytes(payload), row.GetItemPayloadDigest())) return false;
                if (currentByProjection.TryGetValue(row.ProjectionId,
                        out ArtifactCustodyRecord current))
                {
                    if (current.Custody != ArtifactCustodyKind.Carried ||
                        !BytesEqual(payload, current.GetCanonicalItemPayload())) return false;
                }
                else if (!retiredByProjection.TryGetValue(row.ProjectionId,
                             out RetiredArtifactProjectionRecord retired) ||
                         !BytesEqual(HashArtifactBytes(payload), retired.GetItemPayloadDigest()))
                    return false;
                if ((location.Item.inventory != null && location.Item.inventory.Count != 0 ||
                     location.Item.secondary_inventory != null &&
                     location.Item.secondary_inventory.Count != 0) &&
                    retiredByProjection.ContainsKey(row.ProjectionId))
                {
                    // Retired-node recovery may not sweep personal children. A
                    // current node can retain its own nested contents.
                    return false;
                }
            }
            return IsArtifactPreparationCurrent(isCurrent) && nativeRoots.IsRootShellCurrent() &&
                detachedProfilePins.IsStillCurrent();
        }

        private static bool TryPinDetachedProfileRoots(
            NativeArtifactItemLocator.ProfileRoots roots,
            NativeArtifactItemLocator.ItemContentPinSet pins,
            bool supportsNestedPersonalItems)
        {
            if (roots == null || roots.Inventory == null || roots.Toolbelt == null ||
                pins == null || roots.Inventory.Count > 1024 || roots.Toolbelt.Count > 1024)
                return false;
            for (int i = 0; i < roots.Inventory.Count; i++)
                if (!TryCaptureDetachedProfileItem(roots.Inventory[i],
                        supportsNestedPersonalItems,
                        out NativeArtifactItemLocator.ItemContentPin pin) || !pins.TryAdd(pin))
                    return false;
            for (int i = 0; i < roots.Toolbelt.Count; i++)
                if (!TryCaptureDetachedProfileItem(roots.Toolbelt[i],
                        supportsNestedPersonalItems,
                        out NativeArtifactItemLocator.ItemContentPin pin) || !pins.TryAdd(pin))
                    return false;
            if (roots.Overhead != null &&
                (!TryCaptureDetachedProfileItem(roots.Overhead,
                        supportsNestedPersonalItems,
                        out NativeArtifactItemLocator.ItemContentPin overheadPin) ||
                 !pins.TryAdd(overheadPin))) return false;
            return true;
        }

        private static bool TryCaptureDetachedProfileItem(Item item,
            bool supportsNestedPersonalItems,
            out NativeArtifactItemLocator.ItemContentPin pin)
        {
            return supportsNestedPersonalItems
                ? NativeArtifactItemLocator.ItemContentPin.TryCapture(item,
                    requireLosslessJson: false, allowNullSecondarySlots: true,
                    out pin)
                : NativeArtifactItemLocator.ItemContentPin.TryCapture(item, out pin);
        }

        private static bool TryValidateSavedHostRootProjection(JoinerProfile hostProfile,
            NativeArtifactItemLocator.ProfileRoots profileRoots,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet profilePins,
            bool supportsNestedPersonalItems)
        {
            if (hostProfile == null || profileRoots == null ||
                profileRoots.Inventory == null || profileRoots.Toolbelt == null ||
                nativeRoots == null || !ProfileRootsStillCurrent(hostProfile, profileRoots))
                return false;
            bool hasOverhead = IsArtifactItemPresent(profileRoots.Overhead);
            int expectedInventoryCount = profileRoots.Inventory.Count + (hasOverhead ? 1 : 0);
            if (nativeRoots.PlayerInventory.Count != expectedInventoryCount ||
                nativeRoots.PlayerToolbelt.Count != profileRoots.Toolbelt.Count) return false;
            Item[] profileInventory = profileRoots.Inventory.ToArray();
            Item[] profileToolbelt = profileRoots.Toolbelt.ToArray();
            for (int i = 0; i < profileInventory.Length; i++)
            {
                if (!TryItemsHaveExactPayload(profileInventory[i],
                        nativeRoots.PlayerInventory[i],
                        ItemOwnershipContext.SteamIdCharacterState, isCurrent,
                        profilePins, nativeRoots.SemanticPins,
                        supportsNestedPersonalItems) ||
                    !nativeRoots.IsRootShellCurrent() ||
                    !ProfileRootsStillCurrent(hostProfile, profileRoots)) return false;
            }
            for (int i = 0; i < profileToolbelt.Length; i++)
            {
                if (!TryItemsHaveExactPayload(profileToolbelt[i],
                        nativeRoots.PlayerToolbelt[i],
                        ItemOwnershipContext.SteamIdCharacterState, isCurrent,
                        profilePins, nativeRoots.SemanticPins,
                        supportsNestedPersonalItems) ||
                    !nativeRoots.IsRootShellCurrent() ||
                    !ProfileRootsStillCurrent(hostProfile, profileRoots)) return false;
            }
            if (hasOverhead)
            {
                Item nativeOverhead =
                    nativeRoots.PlayerInventory[profileInventory.Length];
                if (!nativeRoots.TryPinItem(nativeOverhead,
                        supportsNestedPersonalItems)) return false;
                if (supportsNestedPersonalItems)
                {
                    if (!TryValidateMarkedOverheadAgainstNative(
                            profileRoots.Overhead, nativeOverhead, nativeRoots,
                            isCurrent, profilePins, null,
                            supportsNestedPersonalItems)) return false;
                }
                else if (!TryCreateMarkedOverheadPayload(profileRoots.Overhead,
                             nativeRoots, isCurrent, profilePins,
                             out byte[] expectedPayload) ||
                         !TrySerializeArtifactItem(nativeOverhead,
                             ItemOwnershipContext.SteamIdCharacterState,
                             out byte[] actualPayload, out _,
                             nativeRoots.SemanticPins) ||
                         !BytesEqual(expectedPayload, actualPayload)) return false;
                if (!nativeRoots.IsRootShellCurrent() ||
                    !ProfileRootsStillCurrent(hostProfile, profileRoots)) return false;
            }
            return IsArtifactPreparationCurrent(isCurrent) && nativeRoots.IsRootShellCurrent() &&
                ProfileRootsStillCurrent(hostProfile, profileRoots) && profilePins.IsStillCurrent();
        }

        private static bool TryItemsHaveExactPayload(Item expected, Item actual,
            ItemOwnershipContext context, Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet profilePins,
            NativeArtifactItemLocator.ItemContentPinSet nativePins,
            bool supportsNestedPersonalItems)
        {
            if (expected == null || actual == null)
                return expected == null && actual == null &&
                    IsArtifactPreparationCurrent(isCurrent);
            return TrySerializeComparableItem(expected, context,
                       out string expectedJson, profilePins,
                       supportsNestedPersonalItems, isCurrent) &&
                   IsArtifactPreparationCurrent(isCurrent) &&
                   TrySerializeComparableItem(actual, context,
                       out string actualJson, nativePins,
                       supportsNestedPersonalItems, isCurrent) &&
                   IsArtifactPreparationCurrent(isCurrent) &&
                   profilePins.IsStillCurrent() &&
                   string.Equals(expectedJson, actualJson, StringComparison.Ordinal);
        }

        private static bool TryCreateMarkedOverheadPayload(Item capsuleOverhead,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet profilePins,
            out byte[] payload)
        {
            payload = null;
            if (!IsArtifactItemPresent(capsuleOverhead) || nativeRoots == null ||
                !TrySerializeComparableItem(capsuleOverhead,
                    ItemOwnershipContext.SteamIdCharacterState,
                    out string capsuleJson, profilePins) ||
                !IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent() ||
                !BoundedItemJson.TryDeserialize(capsuleJson, false,
                    ItemOwnershipContext.SteamIdCharacterState,
                    out Item detachedExpected, out _) || detachedExpected == null ||
                !IsArtifactPreparationCurrent(isCurrent) || !nativeRoots.IsStillCurrent())
                return false;
            try { detachedExpected.SetParam(OverheadItemSaveMutation.Marker, 1f); }
            catch (Exception) { return false; }
            return TrySerializeArtifactItem(detachedExpected,
                ItemOwnershipContext.SteamIdCharacterState, out payload, out _) &&
                IsArtifactPreparationCurrent(isCurrent) && nativeRoots.IsStillCurrent();
        }

        private static bool TryValidateMarkedOverheadAgainstNative(Item capsuleOverhead,
            Item nativeOverhead,
            NativeArtifactItemLocator.NativeSaveRoots nativeRoots,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet profilePins,
            byte[] strictExpectedPayload,
            bool supportsNestedPersonalItems)
        {
            if (!supportsNestedPersonalItems)
            {
                return TrySerializeArtifactItem(nativeOverhead,
                           ItemOwnershipContext.SteamIdCharacterState,
                           out byte[] actualPayload, out _, nativeRoots.SemanticPins) &&
                       BytesEqual(strictExpectedPayload, actualPayload);
            }

            if (!IsArtifactPreparationCurrent(isCurrent) ||
                !TrySerializeComparableItem(capsuleOverhead,
                    ItemOwnershipContext.SteamIdCharacterState,
                    out string capsuleJson, profilePins, true, isCurrent)) return false;
            int encodedItems = 0;
            int jsonTokens = 0;
            int encodedBytes = 0;
            if (!BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(
                    capsuleJson, true, ItemOwnershipContext.SteamIdCharacterState,
                    ref encodedItems, ref jsonTokens, ref encodedBytes,
                    () => IsArtifactPreparationCurrent(isCurrent),
                    out Item detachedExpected, out _, out _) ||
                detachedExpected == null || !IsArtifactPreparationCurrent(isCurrent))
                return false;
            try { detachedExpected.SetParam(OverheadItemSaveMutation.Marker, 1f); }
            catch (Exception) { return false; }
            var expectedPinSet = new NativeArtifactItemLocator.ItemContentPinSet();
            var nativePinSet = new NativeArtifactItemLocator.ItemContentPinSet();
            return TrySerializeComparableItem(detachedExpected,
                       ItemOwnershipContext.SteamIdCharacterState,
                       out string expectedJson, expectedPinSet, true, isCurrent) &&
                   IsArtifactPreparationCurrent(isCurrent) &&
                   TrySerializeComparableItem(nativeOverhead,
                       ItemOwnershipContext.SteamIdCharacterState,
                       out string nativeJson, nativePinSet, true, isCurrent) &&
                   IsArtifactPreparationCurrent(isCurrent) &&
                   expectedPinSet.IsStillCurrent() && nativePinSet.IsStillCurrent() &&
                   nativeRoots.IsRootShellCurrent() &&
                   string.Equals(expectedJson, nativeJson, StringComparison.Ordinal);
        }

        private static bool IsArtifactItemPresent(Item item) =>
            item != null && item.value > 0 && !string.IsNullOrEmpty(item.id) &&
            !string.Equals(item.id, "empty", StringComparison.Ordinal);

        private static bool IsOverheadRootLocator(string locator) =>
            string.Equals(locator, "profile/overhead", StringComparison.Ordinal);

        private static bool ProfileRootsStillCurrent(JoinerProfile profile,
            NativeArtifactItemLocator.ProfileRoots roots)
        {
            return profile != null && profile.AreArtifactRootsCurrent(roots);
        }

            private static bool TryCaptureProfileItemSemantics(
                NativeArtifactItemLocator.ProfileRoots roots,
                Func<bool> isCurrent,
                NativeArtifactItemLocator.ItemContentPinSet semanticPins,
                bool supportsNestedPersonalItems,
                out Item[] inventoryItems,
                out Item[] toolbeltItems,
                out Item overheadItem,
                out string[] inventoryPayloads,
                out string[] toolbeltPayloads,
                out string overheadPayload)
            {
                inventoryItems = null;
                toolbeltItems = null;
                overheadItem = null;
                inventoryPayloads = null;
                toolbeltPayloads = null;
                overheadPayload = null;
                if (roots == null || roots.Inventory == null || roots.Toolbelt == null)
                    return false;
                try
                {
                    inventoryItems = roots.Inventory.ToArray();
                    toolbeltItems = roots.Toolbelt.ToArray();
                    overheadItem = roots.Overhead;
                    inventoryPayloads = new string[inventoryItems.Length];
                    toolbeltPayloads = new string[toolbeltItems.Length];
                    for (int i = 0; i < inventoryItems.Length; i++)
                    {
                        if (!TrySerializeComparableItem(inventoryItems[i],
                                ItemOwnershipContext.SteamIdCharacterState,
                                out inventoryPayloads[i], semanticPins,
                                supportsNestedPersonalItems, isCurrent) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !ProfileRootReferencesMatch(roots, inventoryItems,
                                toolbeltItems, overheadItem)) return false;
                    }
                    for (int i = 0; i < toolbeltItems.Length; i++)
                    {
                        if (!TrySerializeComparableItem(toolbeltItems[i],
                                ItemOwnershipContext.SteamIdCharacterState,
                                out toolbeltPayloads[i], semanticPins,
                                supportsNestedPersonalItems, isCurrent) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !ProfileRootReferencesMatch(roots, inventoryItems,
                                toolbeltItems, overheadItem)) return false;
                    }
                    if (!TrySerializeComparableItem(overheadItem,
                            ItemOwnershipContext.SteamIdCharacterState,
                            out overheadPayload, semanticPins,
                            supportsNestedPersonalItems, isCurrent) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !ProfileRootReferencesMatch(roots, inventoryItems,
                            toolbeltItems, overheadItem)) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            private static bool TrySerializeComparableItem(Item item,
                ItemOwnershipContext context, out string json,
                NativeArtifactItemLocator.ItemContentPinSet semanticPins = null,
                bool supportsNestedPersonalItems = false,
                Func<bool> isCurrent = null)
            {
                if (item == null)
                {
                    json = null;
                    return true;
                }
                json = null;
                NativeArtifactItemLocator.ItemContentPin pin = null;
                bool pinCaptured = supportsNestedPersonalItems
                    ? context == ItemOwnershipContext.SteamIdCharacterState &&
                      NativeArtifactItemLocator.ItemContentPin.TryCapture(item,
                          requireLosslessJson: false, allowNullSecondarySlots: true,
                          out pin)
                    : NativeArtifactItemLocator.ItemContentPin.TryCapture(item,
                          out pin);
                if (!pinCaptured) return false;
                bool serialized = supportsNestedPersonalItems
                    ? isCurrent != null && BoundedNestedSecondaryItemJson.TrySerialize(
                        item, context,
                        () => IsArtifactPreparationCurrent(isCurrent),
                        out json, out _)
                    : NativeItemStateBoundary.TrySerialize(item, context,
                        out json, out _);
                if (!serialized || !pin.IsStillCurrent() ||
                    semanticPins != null && !semanticPins.TryAdd(pin))
                {
                    json = null;
                    return false;
                }
                return true;
            }

            private static bool ProfileRootReferencesMatch(
                NativeArtifactItemLocator.ProfileRoots roots,
                Item[] inventory, Item[] toolbelt, Item overhead)
            {
                if (roots == null || roots.Inventory == null || roots.Toolbelt == null ||
                    roots.Inventory.Count != inventory.Length ||
                    roots.Toolbelt.Count != toolbelt.Length ||
                    !ReferenceEquals(roots.Overhead, overhead)) return false;
                for (int i = 0; i < inventory.Length; i++)
                    if (!ReferenceEquals(roots.Inventory[i], inventory[i])) return false;
                for (int i = 0; i < toolbelt.Length; i++)
                    if (!ReferenceEquals(roots.Toolbelt[i], toolbelt[i])) return false;
                return true;
            }

            private static bool ProfileItemSemanticsStillMatch(
                NativeArtifactItemLocator.ProfileRoots roots,
                Item[] inventory, Item[] toolbelt, Item overhead,
                string[] inventoryPayloads, string[] toolbeltPayloads,
                string overheadPayload, Func<bool> isCurrent,
                NativeArtifactItemLocator.ItemContentPinSet semanticPins,
                bool supportsNestedPersonalItems)
            {
                if (!ProfileRootReferencesMatch(roots, inventory, toolbelt, overhead) ||
                    inventoryPayloads == null || toolbeltPayloads == null ||
                    inventoryPayloads.Length != inventory.Length ||
                    toolbeltPayloads.Length != toolbelt.Length) return false;
                for (int i = 0; i < inventory.Length; i++)
                    if (!TrySerializeComparableItem(inventory[i],
                            ItemOwnershipContext.SteamIdCharacterState,
                            out string currentInventory, semanticPins,
                            supportsNestedPersonalItems, isCurrent) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !string.Equals(currentInventory, inventoryPayloads[i], StringComparison.Ordinal) ||
                        !ProfileRootReferencesMatch(roots, inventory, toolbelt, overhead))
                        return false;
                for (int i = 0; i < toolbelt.Length; i++)
                    if (!TrySerializeComparableItem(toolbelt[i],
                            ItemOwnershipContext.SteamIdCharacterState,
                            out string currentToolbelt, semanticPins,
                            supportsNestedPersonalItems, isCurrent) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !string.Equals(currentToolbelt, toolbeltPayloads[i], StringComparison.Ordinal) ||
                        !ProfileRootReferencesMatch(roots, inventory, toolbelt, overhead))
                        return false;
                return TrySerializeComparableItem(overhead,
                           ItemOwnershipContext.SteamIdCharacterState,
                           out string currentOverhead, semanticPins,
                           supportsNestedPersonalItems, isCurrent) &&
                       IsArtifactPreparationCurrent(isCurrent) &&
                       string.Equals(currentOverhead, overheadPayload, StringComparison.Ordinal) &&
                       ProfileRootReferencesMatch(roots, inventory, toolbelt, overhead);
            }

        /// <summary>
        /// Bounded overlap detection for exact node paths. The locator grammar
        /// has at most sixteen segments, so registration is O(depth), even when
        /// a capsule set carries the full retained-row budget.
        /// </summary>
        private sealed class ArtifactLocationIndex
        {
            private readonly HashSet<Item> selectedItems =
                new HashSet<Item>(ArtifactItemReferenceComparer.Instance);
            private readonly HashSet<Item> ancestorItems =
                new HashSet<Item>(ArtifactItemReferenceComparer.Instance);
            private readonly HashSet<string> exactLocators =
                new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> ancestorLocators =
                new HashSet<string>(StringComparer.Ordinal);

            internal bool TryAdd(NativeArtifactItemLocator.Location location)
            {
                if (location == null || !location.IsStillCurrent() ||
                    string.IsNullOrEmpty(location.Locator) ||
                    !NativeArtifactItemLocator.IsCanonical(location.Locator, out _))
                    return false;
                Item[] path = location.GetPathItems();
                if (path == null || path.Length == 0) return false;
                for (int i = 0; i < path.Length; i++)
                {
                    Item node = path[i];
                    if (node == null) return false;
                    if (i == path.Length - 1)
                    {
                        if (selectedItems.Contains(node) || ancestorItems.Contains(node))
                            return false;
                    }
                    else if (selectedItems.Contains(node)) return false;
                    for (int prior = 0; prior < i; prior++)
                        if (ReferenceEquals(node, path[prior])) return false;
                }

                string locator = location.Locator;
                if (exactLocators.Contains(locator) || ancestorLocators.Contains(locator))
                    return false;
                for (int slash = locator.IndexOf('/'); slash >= 0;
                     slash = locator.IndexOf('/', slash + 1))
                    if (exactLocators.Contains(locator.Substring(0, slash))) return false;

                selectedItems.Add(path[path.Length - 1]);
                for (int i = 0; i < path.Length - 1; i++) ancestorItems.Add(path[i]);
                exactLocators.Add(locator);
                for (int slash = locator.IndexOf('/'); slash >= 0;
                     slash = locator.IndexOf('/', slash + 1))
                    ancestorLocators.Add(locator.Substring(0, slash));
                return true;
            }
        }

        private static bool PersistentNativeIdMatches(string expected, string actual)
        {
            if (expected == null) return true;
            if (string.IsNullOrEmpty(actual) || actual == "0" ||
                expected != actual ||
                !ulong.TryParse(actual, NumberStyles.None, CultureInfo.InvariantCulture,
                    out ulong value) || value == 0UL)
                return false;
            return string.Equals(value.ToString(CultureInfo.InvariantCulture), actual,
                StringComparison.Ordinal);
        }

        private static bool TrySerializeArtifactItem(Item item,
            ItemOwnershipContext context, out byte[] payload, out string error,
            NativeArtifactItemLocator.ItemContentPinSet semanticPins = null)
        {
            payload = null;
            error = "artifact Item payload is invalid";
            if (item == null || string.IsNullOrEmpty(item.id) ||
                !NativeArtifactItemLocator.ItemAdapterId.Equals("native.item-json",
                    StringComparison.Ordinal)) return false;
            if (!NativeArtifactItemLocator.ItemContentPin.TryCapture(item,
                    out NativeArtifactItemLocator.ItemContentPin pin) ||
                !NativeItemStateBoundary.TrySerialize(item, context,
                    out string json, out error) || string.IsNullOrEmpty(json) ||
                !pin.IsStillCurrent() || semanticPins != null &&
                !semanticPins.TryAdd(pin)) return false;
            if (!BoundedItemJson.TryValidate(json, context, out error)) return false;
            try
            {
                byte[] encoded = ArtifactUtf8.GetBytes(json);
                if (encoded.Length == 0 ||
                    encoded.Length > ArtifactCustodyRecord.MaximumItemPayloadBytes) return false;
                payload = encoded;
                error = string.Empty;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TrySerializeCampaignChestArtifactItem(Item item,
            Func<bool> isCurrent,
            NativeArtifactItemLocator.ItemContentPinSet semanticPins,
            out byte[] payload, out string error)
        {
            payload = null;
            error = "campaign chest Item payload is invalid";
            if (item == null || string.IsNullOrEmpty(item.id) || isCurrent == null ||
                !isCurrent() ||
                !NativeArtifactItemLocator.ItemContentPin.TryCapture(item,
                    requireLosslessJson: false, allowNullSecondarySlots: true,
                    out NativeArtifactItemLocator.ItemContentPin pin)) return false;

            string json;
            // Artifact closure binds the complete detached Item subtree. The
            // live chest snapshot path carries the root's secondary list in a
            // separate field, but this artifact row has no such companion, so
            // encode the root with the ordinary item variant and retain every
            // root secondary slot here.
            bool serialized = BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                item, isCurrent, out json, out error);
            if (!serialized || string.IsNullOrEmpty(json) || !isCurrent() ||
                !pin.IsStillCurrent() || semanticPins != null &&
                !semanticPins.TryAdd(pin)) return false;
            bool validated = BoundedNestedSecondaryItemJson.TryValidateCampaignChestItem(
                json, out ItemProducerClaim _, out error);
            if (!validated || !isCurrent() || !pin.IsStillCurrent()) return false;
            try
            {
                byte[] encoded = ArtifactUtf8.GetBytes(json);
                if (encoded.Length == 0 ||
                    encoded.Length > ArtifactCustodyRecord.MaximumItemPayloadBytes)
                    return false;
                payload = encoded;
                error = string.Empty;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsArtifactPreparationCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent != null && isCurrent(); }
            catch (Exception) { return false; }
        }

        private static byte[] HashArtifactBytes(byte[] value)
        {
            if (value == null) return null;
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private sealed class ArtifactItemReferenceComparer : IEqualityComparer<Item>
        {
            internal static readonly ArtifactItemReferenceComparer Instance =
                new ArtifactItemReferenceComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => RuntimeHelpers.GetHashCode(value);
        }

        private sealed partial class JoinerProfile
        {
            internal bool TryGetPreparedArtifactRoots(
                out NativeArtifactItemLocator.ProfileRoots roots)
            {
                roots = null;
                if (!TryPrepareItemCandidates(out _) || !hasPreparedItemCandidates ||
                    preparedInventoryItems == null || preparedToolbeltItems == null ||
                    preparedOverheadItem == null) return false;
                roots = new NativeArtifactItemLocator.ProfileRoots(
                    preparedInventoryItems, preparedToolbeltItems, preparedOverheadItem);
                return true;
            }

            internal bool AreArtifactRootsCurrent(
                NativeArtifactItemLocator.ProfileRoots roots)
            {
                return roots != null && hasPreparedItemCandidates &&
                    ReferenceEquals(preparedInventoryItems, roots.Inventory) &&
                    ReferenceEquals(preparedToolbeltItems, roots.Toolbelt) &&
                    ReferenceEquals(preparedOverheadItem, roots.Overhead);
            }

            internal sealed class ClassifiedProfileArtifact
            {
                internal ClassifiedProfileArtifact(ArtifactProjectionContentRow row,
                    ArtifactProjectionClosureKind kind,
                    NativeArtifactItemLocator.Location location,
                    NativeArtifactItemLocator.ItemContentPin contentPin = null)
                {
                    Row = row;
                    Kind = kind;
                    Location = location;
                    ContentPin = contentPin;
                    PayloadDigest = row.GetItemPayloadDigest();
                }

                internal ArtifactProjectionContentRow Row { get; }
                internal ArtifactProjectionClosureKind Kind { get; }
                internal NativeArtifactItemLocator.Location Location { get; }
                internal NativeArtifactItemLocator.ItemContentPin ContentPin { get; }
                internal byte[] PayloadDigest { get; }
            }

            private static bool TryCreateSelectedCapsuleSnapshot(
                TypedCheckpointCharacter character,
                Dictionary<Guid, ArtifactProjectionClosureEntry> ownerEntries,
                out ArtifactProjectionCapsuleSnapshot snapshot)
            {
                snapshot = null;
                if (character == null || character.Frame == null ||
                    !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(character.Frame.EncodingVersion) ||
                    character.Frame.ArtifactProjections == null) return false;
                byte[] encoded = character.GetEncodedBytes();
                byte[] body = character.GetProfileBody();
                if (encoded == null || body == null) return false;
                byte[] encodedDigest = HashArtifactBytes(encoded);
                byte[] bodyDigest = HashArtifactBytes(body);
                if (ownerEntries.Count != character.Frame.ArtifactProjections.Count) return false;
                var rows = new ArtifactProjectionContentRow[character.Frame.ArtifactProjections.Count];
                for (int i = 0; i < rows.Length; i++)
                {
                    CampaignCharacterArtifactProjectionRow capsuleRow =
                        character.Frame.ArtifactProjections.GetRow(i);
                    if (capsuleRow == null ||
                        !ownerEntries.TryGetValue(capsuleRow.ProjectionId,
                            out ArtifactProjectionClosureEntry entry) ||
                        !ContentRowMatchesCapsuleRow(entry.Row, capsuleRow)) return false;
                    rows[i] = entry.Row;
                }
                return ArtifactProjectionCapsuleSnapshot.TryCreatePassive(
                    character.Frame.EncodingVersion, (ulong)encoded.Length,
                    encodedDigest, character.Descriptor.SteamId,
                    character.Descriptor.Revision, bodyDigest, rows, out snapshot);
            }

            private static bool ContentRowMatchesCapsuleRow(
                ArtifactProjectionContentRow row,
                CampaignCharacterArtifactProjectionRow capsuleRow)
            {
                return row != null && capsuleRow != null &&
                    row.Key.Equals(capsuleRow.Key) &&
                    row.CustodyRevision == capsuleRow.CustodyRevision &&
                    row.ProjectionId == capsuleRow.ProjectionId &&
                    string.Equals(row.ExactNodeLocator, capsuleRow.ExactNodeLocator,
                        StringComparison.Ordinal) &&
                    BytesEqual(row.GetItemPayloadDigest(),
                        capsuleRow.GetItemPayloadDigest());
            }

            private static bool CapsuleSnapshotsEqual(
                ArtifactProjectionCapsuleSnapshot left,
                ArtifactProjectionCapsuleSnapshot right)
            {
                if (left == null || right == null ||
                    left.EncodingVersion != right.EncodingVersion ||
                    left.CapsuleByteLength != right.CapsuleByteLength ||
                    left.OwnerActorSteamId != right.OwnerActorSteamId ||
                    left.CharacterRevision != right.CharacterRevision ||
                    left.ArtifactRowCount != right.ArtifactRowCount ||
                    !BytesEqual(left.GetCapsuleContentDigest(),
                        right.GetCapsuleContentDigest()) ||
                    !BytesEqual(left.GetProfileBodyDigest(), right.GetProfileBodyDigest()))
                    return false;
                for (int i = 0; i < left.ArtifactRowCount; i++)
                {
                    ArtifactProjectionContentRow a = left.GetArtifactRow(i);
                    ArtifactProjectionContentRow b = right.GetArtifactRow(i);
                    if (a == null || b == null || !a.Key.Equals(b.Key) ||
                        a.CustodyRevision != b.CustodyRevision ||
                        a.ProjectionId != b.ProjectionId ||
                        !string.Equals(a.ExactNodeLocator, b.ExactNodeLocator,
                            StringComparison.Ordinal) ||
                        !string.Equals(a.ItemAdapterId, b.ItemAdapterId,
                            StringComparison.Ordinal) ||
                        a.ItemAdapterVersion != b.ItemAdapterVersion ||
                        !BytesEqual(a.GetItemPayloadDigest(), b.GetItemPayloadDigest()))
                        return false;
                }
                return true;
            }

            internal bool TryPrepareTypedArtifactInstallImage(
                TypedCheckpointCustody custody,
                TypedCheckpointCharacter character,
                GameSave exactSave,
                object activeWorldCustody,
                out PreparedArtifactInstallImage image,
                out CampaignObligationsFailure failure)
            {
                image = null;
                failure = CampaignObligationsFailure.InvalidContainer;
                if (custody == null || character == null || exactSave == null ||
                    activeWorldCustody == null || !hasPreparedItemCandidates ||
                    characterSteamId == 0UL || character.Descriptor.SteamId != characterSteamId ||
                    character.Frame == null || sourceCapsuleCustody == null ||
                    sourceFormatVersion != character.Frame.ProfileFormatVersion ||
                    sourceCapsuleCustody.OwnerSteamId != character.Descriptor.SteamId ||
                    sourceCapsuleCustody.CharacterRevision != character.Descriptor.Revision ||
                    !BytesEqual(sourceCapsuleCustody.GetEncodedBytes(), character.GetEncodedBytes()) ||
                    custody.DecodedSave != exactSave ||
                    !custody.TryGetCharacter(characterSteamId,
                        out TypedCheckpointCharacter selectedCharacter) ||
                    !ReferenceEquals(selectedCharacter, character) ||
                    !custody.SelectedManifest.TryGetCharacter(characterSteamId,
                        out CheckpointCharacterReference selectedDescriptor) ||
                    !selectedDescriptor.Equals(character.Descriptor) ||
                    selectedDescriptor.State == null ||
                    selectedDescriptor.State.FormatVersion != character.Frame.EncodingVersion ||
                    custody.ArtifactProjectionClosure == null ||
                    !custody.ArtifactProjectionClosure.IsContentOnly ||
                    custody.ArtifactProjectionClosure.IsMutationAuthority ||
                    !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        activeWorldCustody, exactSave, custody) ||
                    !custody.IsSourceLifetimeCurrent()) return false;

                byte[] selectedCapsuleBytes = character.GetEncodedBytes();
                if (selectedCapsuleBytes == null ||
                    (ulong)selectedCapsuleBytes.Length != selectedDescriptor.State.ByteLength ||
                    !BytesEqual(HashArtifactBytes(selectedCapsuleBytes),
                        selectedDescriptor.State.GetHash())) return false;

                if (!TryPrepareItemCandidates(out _) || !hasPreparedItemCandidates ||
                    !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        activeWorldCustody, exactSave, custody) ||
                    !custody.IsSourceLifetimeCurrent()) return false;

                List<Item> originalInventory = preparedInventoryItems;
                List<Item> originalToolbelt = preparedToolbeltItems;
                Item originalOverhead = preparedOverheadItem;
                string[] originalInventoryJson = inventoryItems.ToArray();
                string[] originalToolbeltJson = toolbeltItems.ToArray();
                string originalOverheadJson = overheadItemJson;
                var originalRoots = new NativeArtifactItemLocator.ProfileRoots(
                    originalInventory, originalToolbelt, originalOverhead);
                Func<bool> isCurrent = () => custody.IsSourceLifetimeCurrent() &&
                    LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        activeWorldCustody, exactSave, custody);
                bool supportsNestedPersonalItems = sourceFormatVersion ==
                    CampaignCharacterRecordCodec.ProfileFormatVersion &&
                    character.Frame.ProfileFormatVersion ==
                    CampaignCharacterRecordCodec.ProfileFormatVersion;
                var semanticPins = new NativeArtifactItemLocator.ItemContentPinSet();
                if (!TryCaptureProfileItemSemantics(originalRoots, isCurrent,
                        semanticPins, supportsNestedPersonalItems,
                        out Item[] originalInventoryRows,
                        out Item[] originalToolbeltRows, out Item originalOverheadItem,
                        out string[] originalInventoryPayloads,
                        out string[] originalToolbeltPayloads,
                        out string originalOverheadPayload)) return false;
                ArtifactProjectionClosureResult closure = custody.ArtifactProjectionClosure;
                var ownerEntries = new Dictionary<Guid, ArtifactProjectionClosureEntry>();
                ArtifactProjectionCapsuleSnapshot closureCapsule = null;
                bool hasClosureCapsule = false;
                for (int i = 0; i < closure.Count; i++)
                {
                    ArtifactProjectionClosureEntry entry = closure.GetEntry(i);
                    if (entry.Capsule == null ||
                        entry.Capsule.OwnerActorSteamId != characterSteamId) continue;
                    if (hasClosureCapsule && !ReferenceEquals(closureCapsule, entry.Capsule))
                        return false;
                    hasClosureCapsule = true;
                    closureCapsule = entry.Capsule;
                    if (entry.Kind != ArtifactProjectionClosureKind.CurrentOwnerProfile &&
                        entry.Kind != ArtifactProjectionClosureKind.RetiredOwnerProfile) continue;
                    if (entry.Row == null || ownerEntries.ContainsKey(entry.ProjectionId))
                        return false;
                    ownerEntries.Add(entry.ProjectionId, entry);
                }

                if (!TryCreateSelectedCapsuleSnapshot(character, ownerEntries,
                        out ArtifactProjectionCapsuleSnapshot selectedCapsule) ||
                    hasClosureCapsule && !CapsuleSnapshotsEqual(closureCapsule,
                        selectedCapsule) ||
                    ownerEntries.Count != character.Frame.ArtifactProjections.Count)
                    return false;

                var currentByProjection = new Dictionary<Guid, ArtifactCustodyRecord>();
                var retiredByProjection = new Dictionary<Guid, RetiredArtifactProjectionRecord>();
                if (!TryBuildArtifactProjectionLookup(custody.Obligations.ArtifactCustody,
                        out currentByProjection, out retiredByProjection)) return false;

                var artifacts = new List<ClassifiedProfileArtifact>(ownerEntries.Count);
                var locationIndex = new ArtifactLocationIndex();
                CampaignCharacterArtifactProjectionSection section =
                    character.Frame.ArtifactProjections;
                for (int i = 0; i < section.Count; i++)
                {
                    CampaignCharacterArtifactProjectionRow capsuleRow = section.GetRow(i);
                    if (capsuleRow == null ||
                        !ownerEntries.TryGetValue(capsuleRow.ProjectionId,
                            out ArtifactProjectionClosureEntry entry) ||
                        !ContentRowMatchesCapsuleRow(entry.Row, capsuleRow)) return false;
                    ArtifactProjectionContentRow row = entry.Row;
                    if (!NativeArtifactItemLocator.TryResolveProfile(row.ExactNodeLocator,
                            originalRoots, out NativeArtifactItemLocator.Location location, out _) ||
                        location == null || !location.IsStillCurrent() ||
                        !locationIndex.TryAdd(location))
                    {
                        failure = CampaignObligationsFailure.ProjectionMismatch;
                        return false;
                    }
                    if (!TrySerializeArtifactItem(location.Item,
                            ItemOwnershipContext.SteamIdCharacterState,
                            out byte[] payload, out _, semanticPins) ||
                        !BytesEqual(HashArtifactBytes(payload), row.GetItemPayloadDigest()) ||
                        !ReferenceEquals(preparedInventoryItems, originalInventory) ||
                        !ReferenceEquals(preparedToolbeltItems, originalToolbelt) ||
                        !ReferenceEquals(preparedOverheadItem, originalOverhead) ||
                        !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                            activeWorldCustody, exactSave, custody) ||
                        !custody.IsSourceLifetimeCurrent())
                    {
                        failure = CampaignObligationsFailure.ProjectionMismatch;
                        return false;
                    }
                    artifacts.Add(new ClassifiedProfileArtifact(row, entry.Kind, location));
                }

                if (!TryBuildFilteredCandidate(artifacts,
                        originalInventoryJson, originalToolbeltJson,
                        originalOverheadJson, isCurrent,
                        supportsNestedPersonalItems,
                        out List<Item> filteredInventory,
                        out List<Item> filteredToolbelt, out Item filteredOverhead,
                        out List<string> filteredInventoryJson,
                        out List<string> filteredToolbeltJson,
                        out string filteredOverheadJson,
                        out PreparedArtifactCandidatePin filteredCandidatePin,
                        out failure)) return false;

                if (!ReferenceEquals(preparedInventoryItems, originalInventory) ||
                    !ReferenceEquals(preparedToolbeltItems, originalToolbelt) ||
                    !ReferenceEquals(preparedOverheadItem, originalOverhead) ||
                    !SameStrings(inventoryItems, originalInventoryJson) ||
                    !SameStrings(toolbeltItems, originalToolbeltJson) ||
                    !string.Equals(overheadItemJson, originalOverheadJson, StringComparison.Ordinal) ||
                    !ProfileItemSemanticsStillMatch(originalRoots, originalInventoryRows,
                        originalToolbeltRows, originalOverheadItem,
                        originalInventoryPayloads, originalToolbeltPayloads,
                        originalOverheadPayload, isCurrent, semanticPins,
                        supportsNestedPersonalItems) ||
                    !semanticPins.IsStillCurrent() ||
                    !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        activeWorldCustody, exactSave, custody) ||
                    !custody.IsSourceLifetimeCurrent())
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }

                image = new PreparedArtifactInstallImage(this, custody, character,
                    exactSave, activeWorldCustody, originalRoots, originalInventoryJson,
                    originalToolbeltJson, originalOverheadJson,
                    filteredInventory, filteredToolbelt, filteredOverhead,
                    filteredInventoryJson, filteredToolbeltJson, filteredOverheadJson,
                    artifacts, originalInventoryRows, originalToolbeltRows,
                    originalOverheadItem, originalInventoryPayloads,
                    originalToolbeltPayloads, originalOverheadPayload,
                    filteredCandidatePin, semanticPins,
                    supportsNestedPersonalItems);
                failure = CampaignObligationsFailure.None;
                return true;
            }

            internal sealed class PreparedArtifactCandidatePin
            {
                private readonly List<Item> inventory;
                private readonly List<Item> toolbelt;
                private readonly Item overhead;
                private readonly Item[] inventoryRows;
                private readonly Item[] toolbeltRows;
                private readonly NativeArtifactItemLocator.ItemContentPinSet contentPins;

                private PreparedArtifactCandidatePin(List<Item> exactInventory,
                    List<Item> exactToolbelt, Item exactOverhead,
                    Item[] exactInventoryRows, Item[] exactToolbeltRows,
                    NativeArtifactItemLocator.ItemContentPinSet exactContentPins)
                {
                    inventory = exactInventory;
                    toolbelt = exactToolbelt;
                    overhead = exactOverhead;
                    inventoryRows = exactInventoryRows;
                    toolbeltRows = exactToolbeltRows;
                    contentPins = exactContentPins;
                }

                internal static bool TryCapture(List<Item> inventory,
                    List<Item> toolbelt, Item overhead,
                    bool supportsNestedPersonalItems,
                    out PreparedArtifactCandidatePin pin)
                {
                    pin = null;
                    if (inventory == null || toolbelt == null ||
                        inventory.Count > 1024 || toolbelt.Count > 1024) return false;
                    try
                    {
                        Item[] inventoryRows = inventory.ToArray();
                        Item[] toolbeltRows = toolbelt.ToArray();
                        var contentPins =
                            new NativeArtifactItemLocator.ItemContentPinSet();
                        for (int i = 0; i < inventoryRows.Length; i++)
                            if (!TryPin(inventoryRows[i], contentPins,
                                    supportsNestedPersonalItems)) return false;
                        for (int i = 0; i < toolbeltRows.Length; i++)
                            if (!TryPin(toolbeltRows[i], contentPins,
                                    supportsNestedPersonalItems)) return false;
                        if (!TryPin(overhead, contentPins,
                                supportsNestedPersonalItems)) return false;
                        pin = new PreparedArtifactCandidatePin(inventory,
                            toolbelt, overhead, inventoryRows, toolbeltRows,
                            contentPins);
                        return pin.IsStillCurrentFor(inventory, toolbelt, overhead);
                    }
                    catch (Exception) { pin = null; return false; }
                }

                internal bool IsStillCurrentFor(List<Item> exactInventory,
                    List<Item> exactToolbelt, Item exactOverhead)
                {
                    return ReferenceEquals(inventory, exactInventory) &&
                        ReferenceEquals(toolbelt, exactToolbelt) &&
                        ReferenceEquals(overhead, exactOverhead) &&
                        SameRows(inventory, inventoryRows) &&
                        SameRows(toolbelt, toolbeltRows) && contentPins != null &&
                        contentPins.IsStillCurrent();
                }

                private static bool TryPin(Item item,
                    NativeArtifactItemLocator.ItemContentPinSet pins,
                    bool supportsNestedPersonalItems)
                {
                    if (item == null) return true;
                    return TryCaptureDetachedProfileItem(item,
                            supportsNestedPersonalItems,
                            out NativeArtifactItemLocator.ItemContentPin pin) &&
                        pins.TryAdd(pin);
                }

                private static bool SameRows(List<Item> values, Item[] expected)
                {
                    if (values == null || expected == null ||
                        values.Count != expected.Length) return false;
                    for (int i = 0; i < expected.Length; i++)
                        if (!ReferenceEquals(values[i], expected[i])) return false;
                    return true;
                }
            }

            private sealed class FilteredCandidateDecodeFence
            {
                private readonly List<Item> inventory;
                private readonly List<Item> toolbelt;
                private readonly NativeArtifactItemLocator.ItemContentPinSet contentPins =
                    new NativeArtifactItemLocator.ItemContentPinSet();
                private Item[] inventoryRows;
                private Item[] toolbeltRows;
                private Item overhead;
                private bool overheadCaptured;
                private readonly bool supportsNestedPersonalItems;

                internal FilteredCandidateDecodeFence(List<Item> exactInventory,
                    List<Item> exactToolbelt, bool allowNestedSecondary)
                {
                    inventory = exactInventory;
                    toolbelt = exactToolbelt;
                    supportsNestedPersonalItems = allowNestedSecondary;
                    inventoryRows = exactInventory.ToArray();
                    toolbeltRows = exactToolbelt.ToArray();
                }

                internal Item Overhead => overhead;

                internal bool IsStillCurrent()
                {
                    return inventory != null && toolbelt != null &&
                        SameRows(inventory, inventoryRows) &&
                        SameRows(toolbelt, toolbeltRows) && contentPins.IsStillCurrent() &&
                        (!overheadCaptured || overhead != null);
                }

                internal bool TryAppendInventory(Item decoded)
                {
                    if (decoded == null || !IsStillCurrent() || !TryPin(decoded)) return false;
                    inventory.Add(decoded);
                    inventoryRows = inventory.ToArray();
                    return IsStillCurrent();
                }

                internal bool TryAppendToolbelt(Item decoded)
                {
                    if (decoded == null || !IsStillCurrent() || !TryPin(decoded)) return false;
                    toolbelt.Add(decoded);
                    toolbeltRows = toolbelt.ToArray();
                    return IsStillCurrent();
                }

                internal bool TryCaptureOverhead(Item decoded)
                {
                    if (decoded == null || overheadCaptured || !IsStillCurrent() ||
                        !TryPin(decoded)) return false;
                    overhead = decoded;
                    overheadCaptured = true;
                    return IsStillCurrent();
                }

                private bool TryPin(Item item)
                {
                    return TryCaptureDetachedProfileItem(item,
                            supportsNestedPersonalItems,
                            out NativeArtifactItemLocator.ItemContentPin pin) &&
                        contentPins.TryAdd(pin);
                }

                private static bool SameRows(List<Item> values, Item[] expected)
                {
                    if (values == null || expected == null || values.Count != expected.Length)
                        return false;
                    for (int i = 0; i < expected.Length; i++)
                        if (!ReferenceEquals(values[i], expected[i])) return false;
                    return true;
                }
            }

            private static bool TryBuildFilteredCandidate(
                List<ClassifiedProfileArtifact> artifacts,
                string[] originalInventoryJson, string[] originalToolbeltJson,
                string originalOverheadJson, Func<bool> isCurrent,
                bool supportsNestedPersonalItems,
                out List<Item> inventory, out List<Item> toolbelt, out Item overhead,
                out List<string> inventoryJson, out List<string> toolbeltJson,
                out string overheadJson,
                out PreparedArtifactCandidatePin filteredCandidatePin,
                out CampaignObligationsFailure failure)
            {
                inventory = null;
                toolbelt = null;
                overhead = null;
                inventoryJson = null;
                toolbeltJson = null;
                overheadJson = null;
                filteredCandidatePin = null;
                failure = CampaignObligationsFailure.InvalidContainer;
                try
                {
                    if (originalInventoryJson == null || originalToolbeltJson == null ||
                        originalInventoryJson.Length > 1024 ||
                        originalToolbeltJson.Length > 1024) return false;
                    int itemNodeCount = 0;
                    int encodedItemCount = 0;
                    int jsonTokenCount = 0;
                    int encodedItemByteCount = 0;
                    var sourceInventory = new List<string>(originalInventoryJson);
                    var sourceToolbelt = new List<string>(originalToolbeltJson);
                    string[] decodedInventoryJsonRows = sourceInventory.ToArray();
                    string[] decodedToolbeltJsonRows = sourceToolbelt.ToArray();
                    inventory = new List<Item>(decodedInventoryJsonRows.Length);
                    toolbelt = new List<Item>(decodedToolbeltJsonRows.Length);
                    var decodeFence = new FilteredCandidateDecodeFence(inventory,
                        toolbelt, supportsNestedPersonalItems);
                    for (int i = 0; i < decodedInventoryJsonRows.Length; i++)
                    {
                        if (!decodeFence.IsStillCurrent() ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !decodeFence.IsStillCurrent()) return false;
                        Item decoded = supportsNestedPersonalItems
                            ? DeserializeItem(decodedInventoryJsonRows[i],
                                ref itemNodeCount, ref encodedItemCount,
                                ref jsonTokenCount, ref encodedItemByteCount,
                                supportsNestedSecondary: true, isCurrent)
                            : DeserializeItem(decodedInventoryJsonRows[i],
                                ref itemNodeCount, ref encodedItemCount,
                                ref jsonTokenCount);
                        if (!decodeFence.TryAppendInventory(decoded) ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !decodeFence.IsStillCurrent()) return false;
                    }
                    for (int i = 0; i < decodedToolbeltJsonRows.Length; i++)
                    {
                        if (!decodeFence.IsStillCurrent() ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !decodeFence.IsStillCurrent()) return false;
                        Item decoded = supportsNestedPersonalItems
                            ? DeserializeItem(decodedToolbeltJsonRows[i],
                                ref itemNodeCount, ref encodedItemCount,
                                ref jsonTokenCount, ref encodedItemByteCount,
                                supportsNestedSecondary: true, isCurrent)
                            : DeserializeItem(decodedToolbeltJsonRows[i],
                                ref itemNodeCount, ref encodedItemCount,
                                ref jsonTokenCount);
                        if (!decodeFence.TryAppendToolbelt(decoded) ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !decodeFence.IsStillCurrent()) return false;
                    }
                    if (!decodeFence.IsStillCurrent() ||
                        !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                        !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !decodeFence.IsStillCurrent()) return false;
                    Item decodedOverhead = supportsNestedPersonalItems
                        ? DeserializeItem(originalOverheadJson,
                            ref itemNodeCount, ref encodedItemCount,
                            ref jsonTokenCount, ref encodedItemByteCount,
                            supportsNestedSecondary: true, isCurrent)
                        : DeserializeItem(originalOverheadJson,
                            ref itemNodeCount, ref encodedItemCount,
                            ref jsonTokenCount);
                    if (!decodeFence.TryCaptureOverhead(decodedOverhead) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !decodeFence.IsStillCurrent() ||
                        !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                        !SameStrings(sourceToolbelt, decodedToolbeltJsonRows)) return false;
                    overhead = decodeFence.Overhead;
                    if (!PreparedArtifactCandidatePin.TryCapture(inventory, toolbelt,
                            overhead, supportsNestedPersonalItems,
                            out PreparedArtifactCandidatePin decodedCandidatePin) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !TryValidatePreparedItemSet(inventory, toolbelt, overhead,
                            supportsNestedPersonalItems, out _) ||
                        !IsArtifactPreparationCurrent(isCurrent) ||
                        !decodedCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                        !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                        !SameStrings(sourceToolbelt, decodedToolbeltJsonRows))
                        return false;

                    var filteredRoots = new NativeArtifactItemLocator.ProfileRoots(
                        inventory, toolbelt, overhead);
                    var resolvedRetired = new List<ClassifiedProfileArtifact>();
                    for (int i = 0; i < artifacts.Count; i++)
                    {
                        ClassifiedProfileArtifact artifact = artifacts[i];
                        if (artifact.Kind != ArtifactProjectionClosureKind.RetiredOwnerProfile)
                            continue;
                        if (!decodedCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                            !NativeArtifactItemLocator.TryResolveProfile(
                                artifact.Row.ExactNodeLocator, filteredRoots,
                                out NativeArtifactItemLocator.Location location, out _) ||
                            !location.IsStillCurrent() ||
                            !NativeArtifactItemLocator.ItemContentPin.TryCapture(location.Item,
                                out NativeArtifactItemLocator.ItemContentPin targetPin) ||
                            !TrySerializeArtifactItem(location.Item,
                                ItemOwnershipContext.SteamIdCharacterState,
                                out byte[] payload, out _) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !decodedCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !location.IsStillCurrent() || !targetPin.IsStillCurrent() ||
                            !BytesEqual(HashArtifactBytes(payload), artifact.PayloadDigest) ||
                            location.Item.inventory != null && location.Item.inventory.Count != 0 ||
                            location.Item.secondary_inventory != null &&
                            location.Item.secondary_inventory.Count != 0)
                        {
                            failure = CampaignObligationsFailure.ProjectionOverlap;
                            return false;
                        }
                        resolvedRetired.Add(new ClassifiedProfileArtifact(
                            artifact.Row, artifact.Kind, location, targetPin));
                    }

                    // Every callback has completed before this callback-free
                    // exact-target check and removal batch. Later serialization
                    // callbacks cannot retarget an earlier saved index.
                    for (int i = 0; i < resolvedRetired.Count; i++)
                        if (resolvedRetired[i].Location == null ||
                            !decodedCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                            !SameStrings(sourceInventory, decodedInventoryJsonRows) ||
                            !SameStrings(sourceToolbelt, decodedToolbeltJsonRows) ||
                            !resolvedRetired[i].Location.IsStillCurrent() ||
                            resolvedRetired[i].ContentPin == null ||
                            !resolvedRetired[i].ContentPin.IsStillCurrent())
                        {
                            failure = CampaignObligationsFailure.ProjectionMismatch;
                            return false;
                        }

                    bool overheadRemoved = false;
                    var topInventoryRemovals = new List<int>();
                    var topToolbeltRemovals = new List<int>();
                    var nestedRemovals = new List<NativeArtifactItemLocator.Location>();
                    for (int i = 0; i < resolvedRetired.Count; i++)
                    {
                        NativeArtifactItemLocator.Location location = resolvedRetired[i].Location;
                        if (location.IsOverheadRoot)
                        {
                            overheadRemoved = true;
                            continue;
                        }
                        string locator = location.Locator;
                        string[] parts;
                        if (!NativeArtifactItemLocator.IsCanonical(locator, out parts)) return false;
                        if (parts.Length == 3 && parts[1] == "inventory" &&
                            ReferenceEquals(location.RootList, inventory) &&
                            location.RootIndex == location.LeafIndex)
                        {
                            topInventoryRemovals.Add(location.RootIndex);
                            continue;
                        }
                        if (parts.Length == 3 && parts[1] == "toolbelt" &&
                            ReferenceEquals(location.RootList, toolbelt) &&
                            location.RootIndex == location.LeafIndex)
                        {
                            topToolbeltRemovals.Add(location.RootIndex);
                            continue;
                        }
                        nestedRemovals.Add(location);
                        if (parts[1] != "inventory" && parts[1] != "toolbelt" &&
                            parts[1] != "overhead")
                            return false;
                    }

                    // Edit nested lists first using their original identities and
                    // descending indices. Root indices remain stable until every
                    // modified root has been serialized back to its same slot.
                    var grouped = new Dictionary<List<Item>, List<int>>(
                        ArtifactItemListReferenceComparer.Instance);
                    for (int i = 0; i < nestedRemovals.Count; i++)
                    {
                        List<Item> list = nestedRemovals[i].LeafList;
                        if (list == null) return false;
                        if (!grouped.TryGetValue(list, out List<int> indices))
                        {
                            indices = new List<int>();
                            grouped.Add(list, indices);
                        }
                        indices.Add(nestedRemovals[i].LeafIndex);
                    }
                    foreach (KeyValuePair<List<Item>, List<int>> entry in grouped)
                    {
                        entry.Value.Sort((left, right) => right.CompareTo(left));
                        for (int i = 0; i < entry.Value.Count; i++)
                        {
                            int index = entry.Value[i];
                            if (index < 0 || index >= entry.Key.Count) return false;
                            entry.Key.RemoveAt(index);
                        }
                    }

                    if (overheadRemoved) overhead = new Item();
                    RemoveIndicesDescending(inventory, sourceInventory, topInventoryRemovals);
                    RemoveIndicesDescending(toolbelt, sourceToolbelt, topToolbeltRemovals);
                    // Freeze every survivor and ordered root slot before the
                    // first remaining native validator or survivor serializer
                    // can call back into mutable game state.
                    if (!PreparedArtifactCandidatePin.TryCapture(inventory, toolbelt,
                            overhead, supportsNestedPersonalItems,
                            out filteredCandidatePin) ||
                        !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                        !TryValidatePreparedItemSet(inventory, toolbelt, overhead,
                            supportsNestedPersonalItems, out _) ||
                        !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                        return false;
                    for (int i = 0; i < inventory.Count; i++)
                    {
                        if (!filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                            !TrySerializeComparableItem(inventory[i],
                                ItemOwnershipContext.SteamIdCharacterState,
                                out string inventoryItemJson, null,
                                supportsNestedPersonalItems, isCurrent) ||
                            !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                            return false;
                        sourceInventory[i] = inventoryItemJson;
                    }
                    for (int i = 0; i < toolbelt.Count; i++)
                    {
                        if (!filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                            !TrySerializeComparableItem(toolbelt[i],
                                ItemOwnershipContext.SteamIdCharacterState,
                                out string toolbeltItemJson, null,
                                supportsNestedPersonalItems, isCurrent) ||
                            !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                            return false;
                        sourceToolbelt[i] = toolbeltItemJson;
                    }
                    if (overheadRemoved || !IsArtifactItemPresent(overhead))
                        originalOverheadJson = string.Empty;
                    else if (!filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead) ||
                             !TrySerializeComparableItem(overhead,
                                 ItemOwnershipContext.SteamIdCharacterState,
                                 out originalOverheadJson, null,
                                 supportsNestedPersonalItems, isCurrent) ||
                             !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                        return false;
                    if (!filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                        return false;

                    inventoryJson = sourceInventory;
                    toolbeltJson = sourceToolbelt;
                    overheadJson = originalOverheadJson;
                    failure = CampaignObligationsFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    failure = CampaignObligationsFailure.InvalidProjection;
                    inventory = null;
                    toolbelt = null;
                    overhead = null;
                    inventoryJson = null;
                    toolbeltJson = null;
                    overheadJson = null;
                    filteredCandidatePin = null;
                    return false;
                }
            }

            private static void RemoveIndicesDescending(List<Item> items,
                List<string> encoded, List<int> indices)
            {
                if (items == null || encoded == null || indices == null ||
                    items.Count != encoded.Count) throw new InvalidDataException(
                    "artifact root projection changed while applying exact removals");
                indices.Sort((left, right) => right.CompareTo(left));
                int previous = -1;
                for (int i = 0; i < indices.Count; i++)
                {
                    int index = indices[i];
                    if (index < 0 || index >= items.Count || index >= encoded.Count ||
                        index == previous) throw new InvalidDataException(
                        "artifact root removal index is duplicated or stale");
                    items.RemoveAt(index);
                    encoded.RemoveAt(index);
                    previous = index;
                }
            }

            private static bool SameStrings(List<string> values, string[] expected)
            {
                if (values == null || expected == null || values.Count != expected.Length) return false;
                for (int i = 0; i < expected.Length; i++)
                    if (!string.Equals(values[i], expected[i], StringComparison.Ordinal)) return false;
                return true;
            }

            internal sealed class PreparedArtifactInstallImage : IDisposable
            {
                private readonly JoinerProfile profile;
                private readonly TypedCheckpointCustody custody;
                private readonly TypedCheckpointCharacter character;
                private readonly GameSave save;
                private readonly object activeWorldCustody;
                private readonly NativeArtifactItemLocator.ProfileRoots originalRoots;
                private readonly string[] originalInventoryJson;
                private readonly string[] originalToolbeltJson;
                private readonly string originalOverheadJson;
                private readonly List<Item> inventory;
                private readonly List<Item> toolbelt;
                private readonly Item overhead;
                private readonly List<string> inventoryJson;
                private readonly List<string> toolbeltJson;
                private readonly string overheadJson;
                private readonly ClassifiedProfileArtifact[] profileArtifacts;
                private readonly Item[] originalInventoryRows;
                private readonly Item[] originalToolbeltRows;
                private readonly Item originalOverheadItem;
                private readonly string[] originalInventoryPayloads;
                private readonly string[] originalToolbeltPayloads;
                private readonly string originalOverheadPayload;
                private readonly PreparedArtifactCandidatePin filteredCandidatePin;
                private readonly string[] filteredInventoryJsonRows;
                private readonly string[] filteredToolbeltJsonRows;
                private readonly NativeArtifactItemLocator.ItemContentPinSet originalContentPins;
                private readonly bool supportsNestedPersonalItems;
                private bool consumed;
                private bool disposed;

                internal PreparedArtifactInstallImage(JoinerProfile exactProfile,
                    TypedCheckpointCustody exactCustody,
                    TypedCheckpointCharacter exactCharacter, GameSave exactSave,
                    object exactActiveWorldCustody,
                    NativeArtifactItemLocator.ProfileRoots ownedOriginalRoots,
                    string[] ownedOriginalInventoryJson,
                    string[] ownedOriginalToolbeltJson, string ownedOriginalOverheadJson,
                    List<Item> filteredInventory, List<Item> filteredToolbelt,
                    Item filteredOverhead, List<string> filteredInventoryJson,
                    List<string> filteredToolbeltJson, string filteredOverheadJson,
                    List<ClassifiedProfileArtifact> ownedProfileArtifacts,
                    Item[] ownedOriginalInventoryRows, Item[] ownedOriginalToolbeltRows,
                    Item ownedOriginalOverheadItem,
                    string[] ownedOriginalInventoryPayloads,
                    string[] ownedOriginalToolbeltPayloads,
                    string ownedOriginalOverheadPayload,
                    PreparedArtifactCandidatePin ownedFilteredCandidatePin,
                    NativeArtifactItemLocator.ItemContentPinSet ownedOriginalContentPins,
                    bool allowNestedPersonalItems)
                {
                    profile = exactProfile;
                    custody = exactCustody;
                    character = exactCharacter;
                    save = exactSave;
                    activeWorldCustody = exactActiveWorldCustody;
                    originalRoots = ownedOriginalRoots;
                    originalInventoryJson = (string[])ownedOriginalInventoryJson.Clone();
                    originalToolbeltJson = (string[])ownedOriginalToolbeltJson.Clone();
                    originalOverheadJson = ownedOriginalOverheadJson;
                    inventory = filteredInventory;
                    toolbelt = filteredToolbelt;
                    overhead = filteredOverhead;
                    inventoryJson = filteredInventoryJson;
                    toolbeltJson = filteredToolbeltJson;
                    overheadJson = filteredOverheadJson;
                    profileArtifacts = ownedProfileArtifacts.ToArray();
                    originalInventoryRows = (Item[])ownedOriginalInventoryRows.Clone();
                    originalToolbeltRows = (Item[])ownedOriginalToolbeltRows.Clone();
                    originalOverheadItem = ownedOriginalOverheadItem;
                    originalInventoryPayloads = (string[])ownedOriginalInventoryPayloads.Clone();
                    originalToolbeltPayloads = (string[])ownedOriginalToolbeltPayloads.Clone();
                    originalOverheadPayload = ownedOriginalOverheadPayload;
                    filteredCandidatePin = ownedFilteredCandidatePin;
                    filteredInventoryJsonRows = filteredInventoryJson == null ? null :
                        filteredInventoryJson.ToArray();
                    filteredToolbeltJsonRows = filteredToolbeltJson == null ? null :
                        filteredToolbeltJson.ToArray();
                    originalContentPins = ownedOriginalContentPins;
                    supportsNestedPersonalItems = allowNestedPersonalItems;
                }

                internal bool TryConsume(CharacterProfileInstallContext context,
                    out string error)
                {
                    error = "prepared artifact installation is absent, stale or already consumed";
                    if (disposed || consumed || context == null ||
                        !ReferenceEquals(context.Save, save) ||
                        context.Handle == null || context.Handle.SteamId != character.Descriptor.SteamId ||
                        profile.characterSteamId != character.Descriptor.SteamId ||
                        profile.sourceCapsuleCustody == null ||
                        profile.sourceCapsuleCustody.OwnerSteamId != character.Descriptor.SteamId ||
                        profile.sourceCapsuleCustody.CharacterRevision != character.Descriptor.Revision ||
                        !BytesEqual(profile.sourceCapsuleCustody.GetEncodedBytes(),
                            character.GetEncodedBytes()) ||
                        !ReferenceEquals(profile.preparedInventoryItems, originalRoots.Inventory) ||
                        !ReferenceEquals(profile.preparedToolbeltItems, originalRoots.Toolbelt) ||
                        !ReferenceEquals(profile.preparedOverheadItem, originalRoots.Overhead) ||
                        !SameStrings(profile.inventoryItems, originalInventoryJson) ||
                        !SameStrings(profile.toolbeltItems, originalToolbeltJson) ||
                        !string.Equals(profile.overheadItemJson, originalOverheadJson,
                            StringComparison.Ordinal) ||
                        !profile.hasPreparedItemCandidates ||
                        !custody.IsSourceLifetimeCurrent() ||
                        !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                            activeWorldCustody, save, custody) ||
                        !context.IsCurrentAfterScopePassive)
                    {
                        disposed = true;
                        return false;
                    }

                    Func<bool> isCurrent = () => custody.IsSourceLifetimeCurrent() &&
                        LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                            activeWorldCustody, save, custody) &&
                        context.IsCurrentAfterScopePassive;
                    var verifiedOriginalPins = new NativeArtifactItemLocator.ItemContentPinSet();
                    if (!ProfileItemSemanticsStillMatch(originalRoots,
                            originalInventoryRows, originalToolbeltRows,
                            originalOverheadItem, originalInventoryPayloads,
                            originalToolbeltPayloads, originalOverheadPayload, isCurrent,
                            verifiedOriginalPins,
                            supportsNestedPersonalItems) ||
                        !verifiedOriginalPins.IsStillCurrent())
                    {
                        disposed = true;
                        return false;
                    }
                    for (int i = 0; i < profileArtifacts.Length; i++)
                    {
                        ClassifiedProfileArtifact artifact = profileArtifacts[i];
                        if (artifact == null || artifact.Location == null ||
                            !artifact.Location.IsStillCurrent() ||
                            !TrySerializeArtifactItem(artifact.Location.Item,
                                ItemOwnershipContext.SteamIdCharacterState,
                                out byte[] payload, out _) ||
                            !IsArtifactPreparationCurrent(isCurrent) ||
                            !artifact.Location.IsStillCurrent() ||
                            !BytesEqual(HashArtifactBytes(payload), artifact.PayloadDigest))
                        {
                            disposed = true;
                            return false;
                        }
                        if (artifact.Kind == ArtifactProjectionClosureKind.RetiredOwnerProfile &&
                            (artifact.Location.Item.inventory != null &&
                                artifact.Location.Item.inventory.Count != 0 ||
                             artifact.Location.Item.secondary_inventory != null &&
                                artifact.Location.Item.secondary_inventory.Count != 0))
                        {
                            disposed = true;
                            return false;
                        }
                    }
                    if (!FilteredImageIsCurrent())
                    {
                        disposed = true;
                        return false;
                    }

                    // All callbacks and expensive parsing happened while this
                    // detached image was prepared. This last gate is passive;
                    // the following assignments do not execute native code.
                    if (!custody.IsSourceLifetimeCurrent() ||
                        !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                            activeWorldCustody, save, custody) ||
                        !context.IsCurrentAfterScopePassive ||
                        !ReferenceEquals(profile.preparedInventoryItems, originalRoots.Inventory) ||
                        !ReferenceEquals(profile.preparedToolbeltItems, originalRoots.Toolbelt) ||
                        !ReferenceEquals(profile.preparedOverheadItem, originalRoots.Overhead) ||
                        !SameStrings(profile.inventoryItems, originalInventoryJson) ||
                        !SameStrings(profile.toolbeltItems, originalToolbeltJson) ||
                        !string.Equals(profile.overheadItemJson, originalOverheadJson,
                            StringComparison.Ordinal) ||
                        !ProfileRootReferencesMatch(originalRoots, originalInventoryRows,
                            originalToolbeltRows, originalOverheadItem) ||
                        originalContentPins == null ||
                        !originalContentPins.IsStillCurrent() ||
                        !verifiedOriginalPins.IsStillCurrent() ||
                        !FilteredImageIsCurrent())
                    {
                        disposed = true;
                        return false;
                    }

                    consumed = true;
                    profile.preparedInventoryItems = inventory;
                    profile.preparedToolbeltItems = toolbelt;
                    profile.preparedOverheadItem = overhead;
                    profile.inventoryItems.Clear();
                    profile.inventoryItems.AddRange(inventoryJson);
                    profile.toolbeltItems.Clear();
                    profile.toolbeltItems.AddRange(toolbeltJson);
                    profile.overheadItemJson = overheadJson;
                    profile.overheadItemId = string.IsNullOrEmpty(overhead?.id)
                        ? "none" : overhead.id;
                    profile.hasPreparedItemCandidates = true;
                    error = string.Empty;
                    return true;
                }

                private bool FilteredImageIsCurrent()
                {
                    if (filteredCandidatePin == null || inventory == null || toolbelt == null ||
                        inventoryJson == null || toolbeltJson == null ||
                        filteredInventoryJsonRows == null || filteredToolbeltJsonRows == null ||
                        inventory.Count != inventoryJson.Count ||
                        toolbelt.Count != toolbeltJson.Count ||
                        filteredInventoryJsonRows.Length != inventory.Count ||
                        filteredToolbeltJsonRows.Length != toolbelt.Count ||
                        !SameStrings(inventoryJson, filteredInventoryJsonRows) ||
                        !SameStrings(toolbeltJson, filteredToolbeltJsonRows) ||
                        !filteredCandidatePin.IsStillCurrentFor(inventory, toolbelt, overhead))
                        return false;
                    return true;
                }

                public void Dispose()
                {
                    disposed = true;
                }
            }
        }

        private sealed class ArtifactItemListReferenceComparer : IEqualityComparer<List<Item>>
        {
            internal static readonly ArtifactItemListReferenceComparer Instance =
                new ArtifactItemListReferenceComparer();
            public bool Equals(List<Item> left, List<Item> right) => ReferenceEquals(left, right);
            public int GetHashCode(List<Item> value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
