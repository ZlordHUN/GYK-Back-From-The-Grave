using System;
using System.Threading;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum ReleasedNativeFailureStage
    {
        Pending,
        FailureLatched,
        ProfileCancelled,
        SyncReset,
        MultiplayerSessionCleared,
        OnlineCoopDisabled,
        LobbyLeft,
        GameStopped,
        LoadingHidden,
        BackgroundHidden,
        TimeResumed,
        CosmeticsFinished,
        PresentationReleased,
        MainMenuOpened,
        DialogShown
    }

    internal enum ReleasedNativeFailureStep
    {
        CancelPreparedCharacter,
        ResetSync,
        ClearMultiplayerSession,
        DisableOnlineCoop,
        LeaveLobby,
        StopGame,
        HideLoading,
        HideBackground,
        ResumeTime,
        FinishCosmetics,
        ReleasePresentation,
        OpenMainMenu,
        ShowFailure
    }

    /// <summary>
    /// Captured production cleanup target for one released native load. The
    /// owner separates callback-bearing checks from the passive comparison
    /// immediately after each one, and recognizes only the cleanup transitions
    /// performed by this runner.
    /// </summary>
    internal interface IReleasedNativeWorldEntryFailureOwner
    {
        bool Matches(GameLoadSync sync, WorldEntryLoadAttempt attempt,
            object cycle);
        bool OwnsActivatedRoots(
            Network.IWorldGenerationNativeRootProof roots);
        bool IsCurrent(ReleasedNativeFailureStage stage);
        bool IsPassivelyCurrent(ReleasedNativeFailureStage stage);
        bool Run(ReleasedNativeFailureStep step, string reason);
        void Finish();
    }

    public partial class GameLoadSync
    {
        internal bool IsReleasedNativeFailureStageCurrent(object cycle,
            WorldEntryLoadAttempt attempt, ReleasedNativeFailureStage stage)
        {
            if (!ReferenceEquals(GameLoadSync.Instance, this) ||
                NativeBootstrapFailureLease.HasBinding(this))
                return false;

            if (stage == ReleasedNativeFailureStage.Pending)
                return cycle != null && attempt != null &&
                    ReferenceEquals(CurrentWorldEntryCycle, cycle) &&
                    ReferenceEquals(CurrentWorldEntryAttempt, attempt) &&
                    isWaitingForSync && !worldEntryFailed && !localPlayerReady;
            if (stage == ReleasedNativeFailureStage.FailureLatched ||
                stage == ReleasedNativeFailureStage.ProfileCancelled)
                return cycle != null && attempt != null &&
                    ReferenceEquals(CurrentWorldEntryCycle, cycle) &&
                    ReferenceEquals(CurrentWorldEntryAttempt, attempt) &&
                    isWaitingForSync && worldEntryFailed;

            // ResetSync is the one expected transition that retires this
            // failure-latched cycle. Any non-null cycle after it is a successor.
            return stage >= ReleasedNativeFailureStage.SyncReset &&
                CurrentWorldEntryCycle == null && CurrentWorldEntryAttempt == null &&
                !isWaitingForSync && !worldEntryFailed;
        }

        /// <summary>
        /// Failure-scoped reset for a released native world. It keeps the
        /// captured CosmeticsSync target and stops immediately if any
        /// callback-bearing timer/enrollment/UI transition installs a successor.
        /// </summary>
        internal bool ResetSyncStateForReleasedNativeFailure(
            object expectedCycle, WorldEntryLoadAttempt expectedAttempt,
            CosmeticsSync expectedCosmetics,
            Func<bool> isExternalOwnerCurrent = null)
        {
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;

            WorldEntryWarmupTimer capturedWarmup = warmupTimer;
            warmupTimer = null;
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;
            capturedWarmup?.Cancel();
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;

            WorldEntryWarmupTimer capturedReadyWait = readyWaitTimer;
            readyWaitTimer = null;
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;
            capturedReadyWait?.Cancel();
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;

            WorldEntryWarmupTimer capturedReleaseWait = releaseWaitTimer;
            releaseWaitTimer = null;
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;
            capturedReleaseWait?.Cancel();
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;

            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;
            NativeBootstrapFailureLease.RetireForCycle(this, expectedCycle,
                expectedAttempt);
            if (!IsReleasedFailureBoundaryCurrent(expectedCycle, expectedAttempt,
                    expectedCosmetics, isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.FailureLatched))
                return false;

            worldEntryCycle = null;
            worldEntryAttempt = null;
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.CycleRetired))
                return false;
            RetireNativeStartupEnrollmentForLifecycleTeardown();
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.CycleRetired))
                return false;

            localWorldEntryPrepared = false;
            worldEntryFailed = false;
            worldEntryFinishStarted = false;
            pendingWorldEntryFailure = null;
            postLoadWarmupInProgress = false;
            worldEntryRoster.Clear();
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.OwnerReset))
                return false;
            Patches.IntroSyncPatch.ResetState();
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.OwnerReset))
                return false;

            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.OwnerReset))
                return false;
            expectedCosmetics?.CompleteLoadingSynchronization();
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.OwnerReset))
                return false;

            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.OwnerReset))
                return false;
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
            AllowLoadingHide = true;
            ownsLoadingBar = false;
            currentProgressBarValue = -1f;
            syncBarStartedAt = -1f;
            saveTransferPresentationActive = false;
            saveTransferProgress = 0f;
            reuseTransferLoadingScreenForNextShow = false;
            pendingHideCallbacks.Clear();
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.ResetComplete))
                return false;
            if (!RestoreNativeLoadingLabelForReleasedNativeFailure(
                    expectedCosmetics, isExternalOwnerCurrent))
                return false;
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.ResetComplete))
                return false;
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.ResetComplete))
                return false;
            HideSyncOverlay();
            return IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                isExternalOwnerCurrent,
                ReleasedFailureResetBoundary.ResetComplete);
        }

        /// <summary>
        /// Restores only the label captured by this released-failure reset.
        /// Localization and component lookup can reenter game/session code, so
        /// each callback is closed by the exact reset owner before proceeding.
        /// The field is cleared before Localize and is never written afterward,
        /// so a successor label installed by a callback remains untouched.
        /// </summary>
        internal bool RestoreNativeLoadingLabelForReleasedNativeFailure(
            CosmeticsSync expectedCosmetics,
            Func<bool> isExternalOwnerCurrent)
        {
            UILabel capturedLabel = nativeLoadingLabel;
            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.ResetComplete) ||
                !ReferenceEquals(nativeLoadingLabel, capturedLabel))
                return false;
            if (ReferenceEquals(capturedLabel, null)) return true;

            LocalizedLabel localized = null;
            Exception lookupFailure = null;
            try
            {
                localized = capturedLabel.GetComponent<LocalizedLabel>();
            }
            catch (Exception exception)
            {
                lookupFailure = exception;
            }

            if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                    isExternalOwnerCurrent,
                    ReleasedFailureResetBoundary.ResetComplete) ||
                !ReferenceEquals(nativeLoadingLabel, capturedLabel))
                return false;

            nativeLoadingLabel = null;
            if (lookupFailure != null)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Failed to restore native loading label: " +
                        lookupFailure.Message);
                }
                catch (Exception) { }
                if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                        isExternalOwnerCurrent,
                        ReleasedFailureResetBoundary.ResetComplete) ||
                    !ReferenceEquals(nativeLoadingLabel, null))
                    return false;
            }

            if (localized != null)
            {
                if (!IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                        isExternalOwnerCurrent,
                        ReleasedFailureResetBoundary.ResetComplete) ||
                    !ReferenceEquals(nativeLoadingLabel, null))
                    return false;
                try
                {
                    localized.Localize();
                }
                catch (Exception exception)
                {
                    try
                    {
                        CoopMod.Logger.LogWarning(
                            "[GameLoadSync] Failed to restore native loading label: " +
                            exception.Message);
                    }
                    catch (Exception) { }
                }
            }

            return IsReleasedFailureBoundaryCurrent(null, null, expectedCosmetics,
                       isExternalOwnerCurrent,
                       ReleasedFailureResetBoundary.ResetComplete) &&
                   ReferenceEquals(nativeLoadingLabel, null);
        }

        private enum ReleasedFailureResetBoundary
        {
            FailureLatched,
            CycleRetired,
            OwnerReset,
            ResetComplete
        }

        private bool IsReleasedFailureBoundaryCurrent(object expectedCycle,
            WorldEntryLoadAttempt expectedAttempt, CosmeticsSync expectedCosmetics,
            Func<bool> isExternalOwnerCurrent,
            ReleasedFailureResetBoundary boundary)
        {
            // External owner checks may synchronously call back into the load
            // system. Always close them with passive exact local comparisons;
            // no callback-capable check follows this predicate before effects.
            if (!IsReleasedFailureExternalOwnerCurrent(isExternalOwnerCurrent) ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                NativeBootstrapFailureLease.HasBinding(this) ||
                !ReferenceEquals(CosmeticsSync.Instance, expectedCosmetics))
                return false;
            switch (boundary)
            {
                case ReleasedFailureResetBoundary.FailureLatched:
                    return IsReleasedNativeFailureStageCurrent(expectedCycle,
                        expectedAttempt,
                        ReleasedNativeFailureStage.FailureLatched);
                case ReleasedFailureResetBoundary.CycleRetired:
                    return IsReleasedFailureResetTransitionCurrent();
                case ReleasedFailureResetBoundary.OwnerReset:
                    return IsReleasedFailureResetOwnerCurrent();
                case ReleasedFailureResetBoundary.ResetComplete:
                    return IsReleasedNativeFailureStageCurrent(null, null,
                        ReleasedNativeFailureStage.SyncReset);
                default:
                    throw new ArgumentOutOfRangeException(nameof(boundary),
                        boundary, null);
            }
        }

        private static bool IsReleasedFailureExternalOwnerCurrent(
            Func<bool> isExternalOwnerCurrent)
        {
            if (isExternalOwnerCurrent == null) return true;
            try { return isExternalOwnerCurrent(); }
            catch (Exception) { return false; }
        }

        private bool IsReleasedFailureResetTransitionCurrent() =>
            ReferenceEquals(GameLoadSync.Instance, this) &&
            worldEntryCycle == null && worldEntryAttempt == null &&
            isWaitingForSync && worldEntryFailed;

        private bool IsReleasedFailureResetOwnerCurrent() =>
            ReferenceEquals(GameLoadSync.Instance, this) &&
            worldEntryCycle == null && worldEntryAttempt == null &&
            isWaitingForSync && !worldEntryFailed;

        private sealed class ReleasedNativeFailureClaim
        {
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Cycle;

            internal ReleasedNativeFailureClaim(WorldEntryLoadAttempt attempt,
                object cycle)
            {
                Attempt = attempt;
                Cycle = cycle;
            }
        }

        private ReleasedNativeFailureClaim releasedNativeFailureClaim;

        internal bool AbortReleasedNativeWorldEntry(
            WorldEntryLoadAttempt attempt, object cycle, string reason,
            IReleasedNativeWorldEntryFailureOwner owner,
            Network.IWorldGenerationNativeRootProof activatedRoots = null)
        {
            if (owner == null || attempt == null || cycle == null ||
                !owner.Matches(this, attempt, cycle))
                return false;

            ReleasedNativeFailureStage startingStage;
            bool pending = IsReleasedNativeFailureStageCurrent(cycle, attempt,
                ReleasedNativeFailureStage.Pending);
            bool failed = IsReleasedNativeFailureStageCurrent(cycle, attempt,
                ReleasedNativeFailureStage.FailureLatched);
            if (!pending && !failed) return false;
            startingStage = failed
                ? ReleasedNativeFailureStage.FailureLatched
                : ReleasedNativeFailureStage.Pending;
            if (!CheckReleasedNativeFailureOwner(owner, startingStage))
                return false;

            // A proof passed by the continuation must be the same proof
            // already bound to the released owner. It is never reconstructed
            // from whatever roots happen to exist now.
            if (activatedRoots != null &&
                !owner.OwnsActivatedRoots(activatedRoots))
                return false;

            if (!TryClaimReleasedNativeFailure(attempt, cycle))
                return false;

            if (!failed)
                FailWorldEntry(reason, cycle);

            if (!IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    ReleasedNativeFailureStage.FailureLatched) ||
                !CheckReleasedNativeFailureOwner(owner,
                    ReleasedNativeFailureStage.FailureLatched))
                return false;

            return RunReleasedNativeFailureCleanup(owner, reason, cycle,
                attempt);
        }

        private bool TryClaimReleasedNativeFailure(
            WorldEntryLoadAttempt attempt, object cycle)
        {
            while (true)
            {
                ReleasedNativeFailureClaim current =
                    Volatile.Read(ref releasedNativeFailureClaim);
                if (current != null && ReferenceEquals(current.Attempt, attempt) &&
                    ReferenceEquals(current.Cycle, cycle))
                    return false;
                var candidate = new ReleasedNativeFailureClaim(attempt, cycle);
                if (ReferenceEquals(Interlocked.CompareExchange(
                        ref releasedNativeFailureClaim, candidate, current),
                        current))
                    return true;
            }
        }

        private bool CheckReleasedNativeFailureOwner(
            IReleasedNativeWorldEntryFailureOwner owner,
            ReleasedNativeFailureStage stage)
        {
            bool current = owner.IsCurrent(stage);
            bool passive = owner.IsPassivelyCurrent(stage);
            return current && passive;
        }

        private bool RunReleasedNativeFailureCleanup(
            IReleasedNativeWorldEntryFailureOwner owner, string reason,
            object cycle, WorldEntryLoadAttempt attempt)
        {
            ReleasedNativeFailureStage stage =
                ReleasedNativeFailureStage.FailureLatched;
            return RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.CancelPreparedCharacter,
                       ReleasedNativeFailureStage.ProfileCancelled, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.ResetSync,
                       ReleasedNativeFailureStage.SyncReset, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.ClearMultiplayerSession,
                       ReleasedNativeFailureStage.MultiplayerSessionCleared,
                       reason, cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.DisableOnlineCoop,
                       ReleasedNativeFailureStage.OnlineCoopDisabled, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.LeaveLobby,
                       ReleasedNativeFailureStage.LobbyLeft, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.StopGame,
                       ReleasedNativeFailureStage.GameStopped, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.HideLoading,
                       ReleasedNativeFailureStage.LoadingHidden, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.HideBackground,
                       ReleasedNativeFailureStage.BackgroundHidden, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.ResumeTime,
                       ReleasedNativeFailureStage.TimeResumed, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.FinishCosmetics,
                       ReleasedNativeFailureStage.CosmeticsFinished, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.ReleasePresentation,
                       ReleasedNativeFailureStage.PresentationReleased, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.OpenMainMenu,
                       ReleasedNativeFailureStage.MainMenuOpened, reason,
                       cycle, attempt, ref stage) &&
                   RunReleasedNativeFailureStep(owner,
                       ReleasedNativeFailureStep.ShowFailure,
                       ReleasedNativeFailureStage.DialogShown, reason,
                       cycle, attempt, ref stage) &&
                   FinishReleasedNativeFailureCleanup(owner, stage);
        }

        private bool RunReleasedNativeFailureStep(
            IReleasedNativeWorldEntryFailureOwner owner,
            ReleasedNativeFailureStep step,
            ReleasedNativeFailureStage nextStage, string reason,
            object cycle, WorldEntryLoadAttempt attempt,
            ref ReleasedNativeFailureStage currentStage)
        {
            if (!IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    currentStage) ||
                !CheckReleasedNativeFailureOwner(owner, currentStage))
                return false;

            try
            {
                if (!owner.Run(step, reason)) return false;
            }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Could not complete released native failure step " +
                        step + ": " + exception.Message);
                }
                catch (Exception) { }
            }

            if (!IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    nextStage) ||
                !CheckReleasedNativeFailureOwner(owner, nextStage))
                return false;
            currentStage = nextStage;
            return true;
        }

        private bool FinishReleasedNativeFailureCleanup(
            IReleasedNativeWorldEntryFailureOwner owner,
            ReleasedNativeFailureStage stage)
        {
            bool resetState = IsReleasedNativeFailureStageCurrent(
                null, null, stage);
            bool current = owner.IsCurrent(stage);
            bool passive = owner.IsPassivelyCurrent(stage);
            if (!resetState || !current || !passive) return false;
            owner.Finish();
            return true;
        }
    }
}
