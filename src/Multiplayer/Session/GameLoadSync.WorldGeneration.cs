using System;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        /// <summary>
        /// Activates a staged generation only at a native continuation that
        /// already owns this exact load cycle and installed save/slot pair.
        /// Intro flags and whatever roots happen to be current are insufficient.
        /// </summary>
        internal bool TryActivateWorldGenerationForNativeLoad(
            WorldEntryLoadAttempt attempt, object cycle, MainGame game,
            GameSave save, SaveSlotData slot,
            out WorldGenerationNativeRoots roots)
        {
            roots = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            WorldGenerationNativeRoots candidate = null;
            if (attempt == null || cycle == null || game == null || save == null ||
                slot == null || !IsCurrentNativeReadOwner(cycle, attempt) ||
                transport == null || session == null ||
                !attempt.MatchesSession(session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !transport.IsCurrentWorldEntryAttempt(attempt) ||
                !WorldGenerationNativeRoots.TryCapture(game, save, slot,
                    out candidate) ||
                !IsCurrentNativeReadOwner(cycle, attempt) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !transport.TryActivateWorldGeneration(attempt, session, candidate) ||
                !transport.IsActiveWorldGenerationCurrent(session,
                    attempt.WorldGenerationId, candidate) ||
                !candidate.IsCurrent() ||
                !IsCurrentNativeReadOwner(cycle, attempt))
                return false;

            roots = candidate;
            return true;
        }

        internal bool FailNativeWorldGenerationActivation(
            WorldEntryLoadAttempt attempt, object cycle, string reason)
        {
            if (!IsCurrentNativeReadOwner(cycle, attempt))
                return false;
            FailWorldEntry(reason, cycle);
            // The host's own native load has no other owner to recover it
            // (GameLoadSync.FailedHostLoad.cs).
            OnNativeWorldGenerationActivationFailed(cycle, attempt);
            return true;
        }

        // Implemented outside the harness-linked sources.
        partial void OnNativeWorldGenerationActivationFailed(object cycle,
            WorldEntryLoadAttempt attempt);
    }
}
