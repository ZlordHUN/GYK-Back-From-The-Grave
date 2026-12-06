using System;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        private object receivedSavePresentationAbortScope;

        /// <summary>
        /// Unwinds a received-save presentation only while the exact initial
        /// world-entry attempt still owns it. The generation remains stable across
        /// this cleanup's reset step, but any replacement attempt stops later UI
        /// mutations from the older failure callback.
        /// </summary>
        public void AbortClientLoadPresentation(
            WorldEntryLoadAttempt expectedAttempt,
            Func<bool> isStillOwner)
        {
            if (expectedAttempt == null || isStillOwner == null ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                !IsWaitingForAttempt(expectedAttempt))
                return;

            ulong generation = worldEntryAttemptGeneration;
            object scope = new object();
            receivedSavePresentationAbortScope = scope;
            bool IsScopeCurrent()
            {
                try
                {
                    if (!ReferenceEquals(receivedSavePresentationAbortScope, scope) ||
                        !ReferenceEquals(GameLoadSync.Instance, this) ||
                        worldEntryAttemptGeneration != generation)
                        return false;
                    bool stillOwned = isStillOwner();
                    return stillOwned &&
                        ReferenceEquals(receivedSavePresentationAbortScope, scope) &&
                        ReferenceEquals(GameLoadSync.Instance, this) &&
                        worldEntryAttemptGeneration == generation;
                }
                catch { return false; }
            }

            try
            {
                RunScopedAbortStep("reset synchronization state", ResetSyncState);
                if (!IsScopeCurrent()) return;
                RunScopedAbortStep("resume game time", ResumeGameTime);
                if (!IsScopeCurrent()) return;
                RunScopedAbortStep("hide the loading screen", LoadingGUI.HideImmediate);
                if (!IsScopeCurrent()) return;
                RunScopedAbortStep("hide the loading background",
                    () => LoadingGUI.ShowBlackBackground(false, false));
            }
            finally
            {
                if (ReferenceEquals(receivedSavePresentationAbortScope, scope))
                    receivedSavePresentationAbortScope = null;
            }

            void RunScopedAbortStep(string step, Action action)
            {
                if (!IsScopeCurrent()) return;
                TryAbortClientLoadStep(step, action);
            }
        }
    }
}
