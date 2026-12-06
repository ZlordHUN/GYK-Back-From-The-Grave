using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Recovery for a failed native load on the host, which has no other owner.
    // Kept out of the harness-linked GameLoadSync.WorldGeneration.cs.
    public partial class GameLoadSync
    {
        partial void OnNativeWorldGenerationActivationFailed(object cycle,
            WorldEntryLoadAttempt attempt)
        {
            // If the callback never reaches the intro, FailWorldEntry's
            // pre-ready wait would leave both players on a loading screen
            // forever.
            if (IsLocalLobbyHost())
                ScheduleAbortAfterFailedLocalHostLoad(cycle, attempt);
        }

        /// <summary>
        /// A failed host native load never reaches NotifyReadyForIntro, so the
        /// pre-ready failure path would wait for a callback that cannot come.
        /// Let the native callback unwind for one frame, then return both
        /// players to the menu with the failure reason.
        /// </summary>
        private void ScheduleAbortAfterFailedLocalHostLoad(object cycle,
            WorldEntryLoadAttempt attempt)
        {
            if (cycle == null || attempt == null) return;
            try
            {
                GJTimer.AddTimer(0f, () =>
                {
                    if (!ReferenceEquals(GameLoadSync.Instance, this) ||
                        !worldEntryFailed || localPlayerReady || !isWaitingForSync ||
                        !ReferenceEquals(worldEntryCycle, cycle) ||
                        !ReferenceEquals(worldEntryAttempt, attempt) ||
                        IsReleasedNativeFailureCycleClaimed(attempt, cycle))
                        return;
                    AbortFailedWorldEntry(pendingWorldEntryFailure ??
                        "The shared game could not be started.");
                });
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning(
                    "[GameLoadSync] Could not schedule failed-load recovery: " +
                    exception.Message);
            }
        }
    }
}
