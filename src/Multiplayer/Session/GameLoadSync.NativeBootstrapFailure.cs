using System;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        internal bool TryBeginNativeBootstrapFailure(object owner,
            SteamP2PManager transport,
            GraveyardKeeperCoop.Multiplayer.Operations.ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle, ulong generation,
            string reason)
        {
            if (owner == null || attempt == null || cycle == null ||
                generation == 0 || attempt.WorldGenerationId != generation ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                transport == null || session == null ||
                !attempt.MatchesSession(session) ||
                !IsCurrentNativeReadOwner(cycle, attempt) || !isWaitingForSync ||
                worldEntryFailed || NativeBootstrapFailureLease.HasBinding(this) ||
                !NativeBootstrapFailureLease.TryBind(this, owner, cycle, attempt,
                    generation))
                return false;

            worldEntryFailed = true;
            pendingWorldEntryFailure = reason;
            // LoadingGuiSyncPatch.HideImmediate_Prefix reads this exact flag.
            // Release it before any callback-capable UI teardown begins.
            AllowLoadingHide = true;
            return true;
        }

        internal bool IsNativeBootstrapFailureOwner(object owner,
            SteamP2PManager transport,
            GraveyardKeeperCoop.Multiplayer.Operations.ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle, ulong generation,
            SteamLobbyManager lobby, ulong lobbyId,
            bool allowOwnedSessionRetirement)
        {
            if (!NativeBootstrapFailureLease.IsExact(this, owner, cycle, attempt,
                    generation) || !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(worldEntryCycle, cycle) ||
                !ReferenceEquals(worldEntryAttempt, attempt) || !worldEntryFailed ||
                !isWaitingForSync || !AllowLoadingHide || attempt == null ||
                attempt.WorldGenerationId != generation || transport == null ||
                session == null || lobby == null)
                return false;
            return true;
        }

        internal bool FinishNativeBootstrapFailure(object owner,
            SteamP2PManager transport,
            GraveyardKeeperCoop.Multiplayer.Operations.ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle, ulong generation,
            SteamLobbyManager lobby, ulong lobbyId,
            bool allowOwnedSessionRetirement)
        {
            if (!NativeBootstrapFailureLease.IsExact(this, owner, cycle, attempt,
                    generation) || !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(worldEntryCycle, cycle) ||
                !ReferenceEquals(worldEntryAttempt, attempt) || !worldEntryFailed ||
                !isWaitingForSync || !AllowLoadingHide || attempt == null ||
                attempt.WorldGenerationId != generation)
                return false;

            warmupTimer?.Cancel();
            warmupTimer = null;
            readyWaitTimer?.Cancel();
            readyWaitTimer = null;
            releaseWaitTimer?.Cancel();
            releaseWaitTimer = null;
            worldEntryCycle = null;
            worldEntryAttempt = null;
            localWorldEntryPrepared = false;
            worldEntryFailed = false;
            worldEntryFinishStarted = false;
            pendingWorldEntryFailure = null;
            postLoadWarmupInProgress = false;
            worldEntryRoster.Clear();
            isWaitingForSync = false;
            localPlayerReady = false;
            introBlocked = false;
            isInIntroPhase = false;
            readyPlayers.Clear();
            preparedPlayers.Clear();
            worldEntryPrepareSent = false;
            worldEntryPrepareReceived = false;
            worldEntryReleaseSent = false;
            nextWorldEntryBarrierRetryAt = 0f;
            hasSyncedThisSession = false;
            pendingIntroCallback = null;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            saveTransferPresentationActive = false;
            saveTransferProgress = 0f;
            reuseTransferLoadingScreenForNextShow = false;
            pendingHideCallbacks.Clear();
            NativeBootstrapFailureLease.ClearExact(this, owner, cycle, attempt,
                generation);
            return true;
        }

        internal void ReleaseNativeBootstrapFailurePresentation()
        {
            RestoreNativeLoadingLabel();
            HideSyncOverlay();
        }

    }
}
