using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Narrow decoder seam for portable boundary tests. Production checkpoint
    /// capture binds this to JoinerProfile's actual capsule reader; a substitute
    /// reader proves only the descriptor/roster builder boundary.
    /// </summary>
    internal delegate bool CheckpointCharacterPositionReader(
        byte[] frozenCapsule, ulong expectedSteamId, Func<bool> isCurrent,
        out float x, out float y, out float z);

    /// <summary>
    /// Validates the exact retained descriptor/capsule set and builds the native
    /// positions component from profile-owned position fields. This builder does
    /// not prove committed membership or session authority; its caller supplies
    /// the exact retained set, source bytes and continuing admission predicate.
    /// </summary>
    internal static class CheckpointCharacterPositionsBuilder
    {
        internal static bool TryBuild(string diagnosticSlot,
            string pinnedSavedAtUtc,
            IList<CheckpointCharacterReference> expectedCharacters,
            IList<byte[]> frozenCapsules,
            IList<ulong> activeRoster, ulong hostSteamId,
            Func<bool> isCurrent,
            CheckpointCharacterPositionReader readAdmittedProfilePosition,
            out CheckpointCharacterPositions positions,
            out CheckpointCharacterPositionsFailure failure)
        {
            positions = null;
            if (!CheckpointCharacterPositionsCodec.ValidateMetadata(
                    diagnosticSlot, pinnedSavedAtUtc, out failure))
                return false;
            if (!IsCurrent(isCurrent))
            {
                failure = CheckpointCharacterPositionsFailure.Superseded;
                return false;
            }
            if (expectedCharacters == null || frozenCapsules == null ||
                activeRoster == null || readAdmittedProfilePosition == null)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }

            int descriptorCount;
            int capsuleCount;
            int activeCount;
            try
            {
                descriptorCount = expectedCharacters.Count;
                capsuleCount = frozenCapsules.Count;
                activeCount = activeRoster.Count;
            }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }
            if (descriptorCount < 1 ||
                descriptorCount > CheckpointManifest.MaxCharacters)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidCharacterSet;
                return false;
            }
            if (capsuleCount < descriptorCount)
            {
                failure = CheckpointCharacterPositionsFailure.MissingCharacter;
                return false;
            }
            if (capsuleCount > descriptorCount)
            {
                failure = CheckpointCharacterPositionsFailure.ExtraCharacter;
                return false;
            }
            if (activeCount < 1 ||
                activeCount > CheckpointManifest.MaxActivePlayers ||
                hostSteamId == 0UL)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidActiveRoster;
                return false;
            }

            CheckpointCharacterReference[] descriptors;
            byte[][] capsuleInputs;
            ulong[] activePlayers;
            try
            {
                // Each caller count is captured once, bounded before allocation,
                // then used as the exact size for its one-time element freeze.
                descriptors = new CheckpointCharacterReference[descriptorCount];
                capsuleInputs = new byte[capsuleCount][];
                activePlayers = new ulong[activeCount];
                for (int i = 0; i < descriptors.Length; i++)
                {
                    descriptors[i] = expectedCharacters[i];
                    capsuleInputs[i] = frozenCapsules[i];
                }
                for (int i = 0; i < activePlayers.Length; i++)
                    activePlayers[i] = activeRoster[i];
            }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }

            ulong priorId = 0UL;
            for (int i = 0; i < descriptors.Length; i++)
            {
                CheckpointCharacterReference descriptor = descriptors[i];
                if (descriptor == null || descriptor.SteamId == 0UL ||
                    descriptor.Revision == 0UL || descriptor.State == null)
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidCharacterSet;
                    return false;
                }
                if (i > 0 && descriptor.SteamId == priorId)
                {
                    failure = CheckpointCharacterPositionsFailure.DuplicateSteamId;
                    return false;
                }
                if (i > 0 && descriptor.SteamId < priorId)
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidCharacterSet;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsSupportedEncodingVersion(
                        descriptor.State.FormatVersion) ||
                    descriptor.State.ByteLength == 0UL ||
                    descriptor.State.ByteLength > CheckpointManifest.MaxCharacterBytes)
                {
                    failure = CheckpointCharacterPositionsFailure.DescriptorMismatch;
                    return false;
                }
                priorId = descriptor.SteamId;
            }

            bool hostIsActive = false;
            priorId = 0UL;
            for (int i = 0; i < activePlayers.Length; i++)
            {
                ulong activeId = activePlayers[i];
                if (activeId == 0UL || (i > 0 && activeId <= priorId) ||
                    !ContainsCharacter(descriptors, activeId))
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidActiveRoster;
                    return false;
                }
                if (activeId == hostSteamId) hostIsActive = true;
                priorId = activeId;
            }
            if (!hostIsActive || !ContainsCharacter(descriptors, hostSteamId))
            {
                failure = CheckpointCharacterPositionsFailure.InvalidActiveRoster;
                return false;
            }

            var positionsToEncode = new CheckpointCharacterPosition[descriptors.Length];
            for (int i = 0; i < descriptors.Length; i++)
            {
                if (!IsCurrent(isCurrent))
                {
                    failure = CheckpointCharacterPositionsFailure.Superseded;
                    return false;
                }
                byte[] capsuleBytes = capsuleInputs[i];
                if (capsuleBytes == null || capsuleBytes.Length == 0 ||
                    (ulong)capsuleBytes.Length > CheckpointManifest.MaxCharacterBytes ||
                    (ulong)capsuleBytes.Length != descriptors[i].State.ByteLength)
                {
                    failure = CheckpointCharacterPositionsFailure.ContentMismatch;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsuleBytes,
                        out CampaignCharacterRecordFrame frame, out _))
                {
                    failure = CheckpointCharacterPositionsFailure.ContentMismatch;
                    return false;
                }
                CheckpointCharacterReference descriptor = descriptors[i];
                if (frame.EncodingVersion != descriptor.State.FormatVersion)
                {
                    failure = CheckpointCharacterPositionsFailure.ContentMismatch;
                    return false;
                }
                if (frame.SteamId != descriptor.SteamId)
                {
                    failure = CheckpointCharacterPositionsFailure.OwnerMismatch;
                    return false;
                }
                if (frame.CharacterRevision != descriptor.Revision)
                {
                    failure = CheckpointCharacterPositionsFailure.RevisionMismatch;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.TryGetBlobReference(frame,
                        out CheckpointBlobReference actualState, out _) ||
                    !descriptor.State.Equals(actualState))
                {
                    failure = CheckpointCharacterPositionsFailure.ContentMismatch;
                    return false;
                }
                if (!IsCurrent(isCurrent))
                {
                    failure = CheckpointCharacterPositionsFailure.Superseded;
                    return false;
                }

                byte[] detachedCapsule = frame.GetEncodedBytes();
                if (!readAdmittedProfilePosition(detachedCapsule,
                        descriptor.SteamId, isCurrent,
                        out float x, out float y, out float z))
                {
                    failure = IsCurrent(isCurrent)
                        ? CheckpointCharacterPositionsFailure.ProfileNotAdmitted
                        : CheckpointCharacterPositionsFailure.Superseded;
                    return false;
                }
                if (!IsCurrent(isCurrent))
                {
                    failure = CheckpointCharacterPositionsFailure.Superseded;
                    return false;
                }
                positionsToEncode[i] = new CheckpointCharacterPosition(
                    descriptor.SteamId, descriptor.SteamId == hostSteamId,
                    x, y, z);
            }

            if (!CheckpointCharacterPositionsCodec.TryEncode(diagnosticSlot,
                    pinnedSavedAtUtc, positionsToEncode,
                    out CheckpointCharacterPositions candidate, out failure))
                return false;
            if (!IsCurrent(isCurrent))
            {
                failure = CheckpointCharacterPositionsFailure.Superseded;
                return false;
            }
            positions = candidate;
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        private static bool ContainsCharacter(
            CheckpointCharacterReference[] sortedCharacters, ulong steamId)
        {
            int low = 0;
            int high = sortedCharacters.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                ulong current = sortedCharacters[middle].SteamId;
                if (current == steamId) return true;
                if (current < steamId) low = middle + 1;
                else high = middle - 1;
            }
            return false;
        }

        private static bool IsCurrent(Func<bool> current)
        {
            try { return current != null && current(); }
            catch { return false; }
        }
    }
}
