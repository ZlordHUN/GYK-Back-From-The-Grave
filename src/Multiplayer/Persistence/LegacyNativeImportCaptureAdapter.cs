using System;
using System.Collections.Generic;
using System.Linq;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The game-bound stages of a native-import capture. The scanner walks the
    /// full SmartSerializer frame under the installed profile, including its
    /// signed little-endian header version 1. That serializer version is not
    /// evidence of save age or legacy provenance. The exact decoded GameSave
    /// is independently checked by LegacySaveOwnershipMapper before a witness
    /// can be built. Production conversion admission remains closed.
    /// </summary>
    internal sealed class LegacyNativeImportCaptureAdapter : ILegacyNativeImportCaptureStages
    {
        private sealed class Session
        {
            internal NativeSaveDecodePermit Permit;
            internal NativeSaveBinaryPreflight.Profile Profile;
            internal byte[] Input;
            internal int SerializerHeaderVersion;
            internal IReadOnlyList<KeyValuePair<string, byte[]>> RootMembers;
        }

        internal static LegacyNativeImportCaptureCore CreateCore() =>
            new LegacyNativeImportCaptureCore(new LegacyNativeImportCaptureAdapter());

        public bool TryBegin(byte[] exactDatBytes, Func<bool> isCurrent, out object session, out string refusal)
        {
            session = null;
            refusal = null;
            NativeSaveBinaryPreflight.Profile profile = null;
            string preflightError = null;
            int headerVersion = 0;
            IReadOnlyList<KeyValuePair<string, byte[]>> physicalMembers = null;
            if (!NativeSaveDecodePermit.TryBegin(exactDatBytes, isCurrent,
                    () => NativeSaveIngressProfile.TryGetBinaryProfile(out profile, out preflightError) &&
                        NativeSaveBinaryPreflight.TryReadVerifiedHeaderVersionAndRootMemberDigests(
                            exactDatBytes, profile, out headerVersion, out physicalMembers,
                            out preflightError),
                    false, out NativeSaveDecodePermit permit, out string permitError))
            {
                refusal = string.IsNullOrEmpty(preflightError) ? permitError : preflightError;
                return false;
            }
            session = new Session
            {
                Permit = permit,
                Profile = profile,
                Input = exactDatBytes,
                SerializerHeaderVersion = headerVersion,
                RootMembers = physicalMembers
            };
            return true;
        }

        public bool TryReadRootMembers(object session, byte[] exactDatBytes,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members, out string refusal)
        {
            members = null;
            refusal = null;
            var stage = session as Session;
            if (stage == null || !ReferenceEquals(stage.Input, exactDatBytes) || stage.RootMembers == null)
            {
                refusal = "the capture did not retain its exact input object";
                return false;
            }
            if (stage.SerializerHeaderVersion != 1)
            {
                refusal = "the verified native serializer header version is not 1";
                return false;
            }
            members = stage.RootMembers;
            return true;
        }

        public bool TryReadFormat(object session, byte[] exactDatBytes,
            out ushort formatVersion, out string refusal)
        {
            formatVersion = 0;
            refusal = null;
            var stage = session as Session;
            if (stage == null || !ReferenceEquals(stage.Input, exactDatBytes) ||
                stage.RootMembers == null || stage.SerializerHeaderVersion != 1)
            {
                refusal = "a complete verified native frame is required before its serializer version is used";
                return false;
            }
            // GKNW v2 records the serializer's verified frame version, not a
            // guessed Joiner/save-age version. Legacy eligibility is separate.
            formatVersion = (ushort)stage.SerializerHeaderVersion;
            return true;
        }

        public bool TryDecodeAndValidate(object session, byte[] exactDatBytes,
            LegacyConversionClaim claim,
            IReadOnlyList<KeyValuePair<string, byte[]>> physicalRootMembers,
            Func<bool> isCurrent,
            out LegacyNativeImportOwnershipProof ownershipProof, out string refusal)
        {
            ownershipProof = null;
            refusal = null;
            var stage = session as Session;
            if (stage == null || !ReferenceEquals(stage.Input, exactDatBytes) ||
                !SameMembers(stage.RootMembers, physicalRootMembers) || claim == null || isCurrent == null)
            {
                refusal = "the decoded save is not bound to the admitted frame and claim";
                return false;
            }

            GameSave decoded = GameSave.FromBinary(exactDatBytes);
            string completionError = null;
            if (decoded == null || !stage.Permit.TryComplete(decoded, out completionError))
            {
                refusal = string.IsNullOrEmpty(completionError)
                    ? "native save decoder returned no admitted result" : completionError;
                return false;
            }
            if (decoded.dungeon_seed < 0 || decoded.dungeon_seed != claim.WorldSeed)
            {
                refusal = "the decoded native dungeon_seed does not match the selected claim";
                return false;
            }
            if (!CampaignSaveFieldBoundary.EnsureCoverage(decoded) ||
                !CampaignMapStateBoundary.TryValidate(decoded.map, out _) ||
                !CampaignNestedStateBoundary.TryValidate(decoded, out _) ||
                !NativeFullSaveGraphBoundary.TryValidate(decoded, out _) ||
                !CampaignSaveManifestPatches.CanUseSave(decoded))
            {
                refusal = "decoded native save failed its boundary validation";
                return false;
            }

            var physicalNames = new string[physicalRootMembers.Count];
            for (int index = 0; index < physicalRootMembers.Count; index++)
                physicalNames[index] = physicalRootMembers[index].Key;
            if (!LegacySaveOwnershipMapper.TryMap(decoded, physicalNames, isCurrent,
                    out LegacySaveOwnershipMap map,
                    out LegacySaveOwnershipRefusal mapRefusal, out string mapDetail) || map == null)
            {
                refusal = string.IsNullOrEmpty(mapDetail)
                    ? "the exact decoded save has no ownership map (" + mapRefusal + ")" : mapDetail;
                return false;
            }

            string[] mappedPhysicalNames = map.Entries
                .Where(entry => entry.Kind == LegacySaveEntryKind.Member)
                .Select(entry => entry.Name)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            string[] scannedPhysicalNames = physicalNames
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            if (mappedPhysicalNames.Length != scannedPhysicalNames.Length ||
                !mappedPhysicalNames.SequenceEqual(scannedPhysicalNames, StringComparer.Ordinal))
            {
                refusal = "the ownership map's decoded root names differ from the exact physical root names";
                return false;
            }
            if (!map.IsProven || map.ResidualFields != 0 || map.CampaignFields < 1 ||
                map.PersonalFields < 1 || map.GetDigest() == null || map.GetDigest().Length != 32 ||
                !map.IsStillCurrent(false) || !isCurrent())
            {
                refusal = "the exact decoded save has no current zero-residual GKOM ownership proof";
                return false;
            }
            if (!LegacyNativeImportFieldOwnership.TryCreate(map.CampaignFields,
                    map.PersonalFields, map.ResidualFields, map.GetDigest(),
                    out LegacyNativeImportFieldOwnership ownership, out _))
            {
                refusal = "the mapper ownership summary is outside the witness bounds";
                return false;
            }

            Func<bool> mapCurrent = () =>
            {
                bool selected;
                try { selected = isCurrent(); }
                catch (Exception) { selected = false; }
                // The mapper must see a false selection too, so its own load
                // window becomes permanently stale before the permit is released.
                bool mapped = map.IsStillCurrent(false);
                return selected && mapped;
            };
            ownershipProof = new LegacyNativeImportOwnershipProof(map.IsProven,
                ownership, physicalNames, mapCurrent);
            if (!ownershipProof.IsProven || !ownershipProof.IsStillCurrent())
            {
                ownershipProof = null;
                refusal = "the mapped ownership proof changed before capture";
                return false;
            }
            return true;
        }

        public void End(object session)
        {
            var stage = session as Session;
            if (stage == null) return;
            try { stage.Permit?.Dispose(); }
            catch (Exception) { }
        }

        private static bool SameMembers(
            IReadOnlyList<KeyValuePair<string, byte[]>> expected,
            IReadOnlyList<KeyValuePair<string, byte[]>> actual)
        {
            if (expected == null || actual == null || expected.Count != actual.Count) return false;
            for (int index = 0; index < expected.Count; index++)
            {
                if (!string.Equals(expected[index].Key, actual[index].Key, StringComparison.Ordinal) ||
                    !LegacyNativeImportWitness.BytesEqual(expected[index].Value, actual[index].Value))
                    return false;
            }
            return true;
        }
    }
}
