using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The game-bound adapter behind the native artifact-evidence provider. It decodes
    /// the exact staged GameSave bytes under the native decode permit, runs the same
    /// boundary validators the install path runs on a decoded save, and captures the
    /// pinned native roots. Every failure is a refusal; nothing is returned as proof
    /// unless every step succeeded. Compiled only by the game project: no portable
    /// suite compiles this file.
    /// </summary>
    internal static class NativeArtifactDecodeAdapter
    {
        internal static NativeArtifactEvidenceProvider CreateProvider() =>
            new NativeArtifactEvidenceProvider(Decode, CaptureRoots);

        // WP-11 S1: one walk under the decode permit. TryReadRootMemberDigests gives the same
        // verdict and message as TryValidate (RootMemberDigestTests observer parity) and also
        // the root-member digests. The root set is closed before GameSave.FromBinary runs.
        internal static bool Decode(byte[] exactBytes, Func<bool> isCurrent,
            out object decodedSave, out IReadOnlyList<KeyValuePair<string, byte[]>> rootMembers,
            out string refusal)
        {
            decodedSave = null;
            rootMembers = null;
            refusal = null;
            NativeSaveDecodePermit permit = null;
            try
            {
                NativeSaveBinaryPreflight.Profile profile = null;
                string preflightError = null;
                IReadOnlyList<KeyValuePair<string, byte[]>> members = null;
                if (!NativeSaveDecodePermit.TryBegin(exactBytes, isCurrent,
                        () => NativeSaveIngressProfile.TryGetBinaryProfile(
                                out profile, out preflightError) &&
                            NativeSaveBinaryPreflight.TryReadRootMemberDigests(exactBytes, profile,
                                out members, out preflightError),
                        false, out permit, out string permitError))
                {
                    refusal = string.IsNullOrEmpty(preflightError) ? permitError : preflightError;
                    return false;
                }
                string closureRefusal;
                if (!NativeArtifactRootClosure.TryValidate(members, out closureRefusal))
                {
                    refusal = "native root closure refused: " + closureRefusal;
                    return false;
                }
                GameSave decoded = GameSave.FromBinary(exactBytes);
                string completionError = null;
                if (decoded == null || !permit.TryComplete(decoded, out completionError))
                {
                    refusal = string.IsNullOrEmpty(completionError)
                        ? "native save decoder returned no admitted result" : completionError;
                    return false;
                }
                // The install path's validators on a decoded save
                // (JoinerProfileManager.ArtifactInstall.cs:96-102), plus the received path's
                // full graph admission (ReceivedSaveNativeReadCoordinator.cs:1293).
                if (!CampaignSaveFieldBoundary.EnsureCoverage(decoded) ||
                    !CampaignMapStateBoundary.TryValidate(decoded.map, out _) ||
                    !CampaignNestedStateBoundary.TryValidate(decoded, out _) ||
                    !NativeFullSaveGraphBoundary.TryValidate(decoded, out _) ||
                    !CampaignSaveManifestPatches.CanUseSave(decoded))
                {
                    refusal = "decoded native save failed its boundary validation";
                    return false;
                }
                decodedSave = decoded;
                rootMembers = members;
                return true;
            }
            catch (Exception ex)
            {
                refusal = "native decode faulted: " + ex.GetType().Name;
                return false;
            }
            finally
            {
                permit?.Dispose();
            }
        }

        internal static bool CaptureRoots(object decodedSave,
            bool allowNullPlayerSecondarySlots,
            out NativeArtifactItemLocator.NativeSaveRoots roots) =>
            NativeArtifactItemLocator.NativeSaveRoots.TryCapture((GameSave)decodedSave,
                allowNullPlayerSecondarySlots, out roots);
    }
}
