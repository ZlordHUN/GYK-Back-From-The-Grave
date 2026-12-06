using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Builds the native positions component from an exact sorted retained
        /// capsule set. The caller must supply capsules already frozen from the
        /// intended source and a continuing preparation predicate; this method
        /// neither proves committed campaign membership nor acquires authority.
        /// </summary>
        internal static bool TryBuildCheckpointCharacterPositions(
            string diagnosticSlot, string pinnedSavedAtUtc,
            IList<CheckpointCharacterReference> expectedCharacters,
            IList<byte[]> frozenCapsules,
            IList<ulong> activeRoster, ulong hostSteamId,
            Func<bool> isCurrent,
            out CheckpointCharacterPositions positions,
            out CheckpointCharacterPositionsFailure failure)
        {
            return CheckpointCharacterPositionsBuilder.TryBuild(
                diagnosticSlot, pinnedSavedAtUtc, expectedCharacters,
                frozenCapsules, activeRoster, hostSteamId, isCurrent,
                ReadAdmittedCheckpointPosition, out positions, out failure);
        }

        private static bool ReadAdmittedCheckpointPosition(
            byte[] frozenCapsule, ulong expectedSteamId, Func<bool> isCurrent,
            out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (!JoinerProfile.TryDeserializeCheckpointCharacter(
                    frozenCapsule, expectedSteamId, isCurrent,
                    out JoinerProfile admitted, out _))
                return false;
            return admitted.TryGetCheckpointPosition(out x, out y, out z);
        }
    }
}
