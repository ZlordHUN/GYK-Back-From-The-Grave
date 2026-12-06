using System;
using System.Threading;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The pre-handoff owner of an existing-save client cycle. Besides the
    /// staged cleanup, it learns which character preparation the received
    /// load made, and it is told when that load's native read hands off to
    /// the native load, which ends its custody.
    /// </summary>
    internal interface IPreHandoffReceivedSaveOwner : IReleasedNativeWorldEntryFailureOwner
    {
        void TrackPreparedCharacterLoad(object profileAttempt, object preparation);
        void OnNativeReadHandedOff();
    }

    /// <summary>
    /// The owner of an existing-save client cycle once its received native
    /// read has handed off, until vanilla's own continuation carries the load:
    /// the span in which this client's wrappers hold the native map and
    /// startup callbacks, so a failure has no native intro to wait for. It is
    /// told when the held map callback is about to restore the scene, and when
    /// its custody ends because the held startup callback ran or because the
    /// lobby route took the failure.
    /// </summary>
    internal interface IMapRestoreReceivedSaveOwner : IReleasedNativeWorldEntryFailureOwner
    {
        void OnMapRestoreEntered();
        void OnMapRestoreEnded();
    }

    public partial class GameLoadSync
    {
        /// <summary>
        /// The one pre-handoff failure owner of an exact client cycle: a
        /// new-game entrant, or an existing-save client still receiving its
        /// save. Before native handoff such a client has started no native
        /// load, so no NotifyReadyForIntro can ever capture a deferred
        /// teardown; a failure must end through this owner's staged cleanup
        /// instead of the ordinary wait. The registration matches only the
        /// exact attempt and cycle objects it was created for.
        /// </summary>
        private sealed class PreHandoffEntrantRegistration
        {
            internal readonly IReleasedNativeWorldEntryFailureOwner Owner;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Cycle;
            internal readonly Action<string> OnWorldEntryFailed;
            // Set for an existing-save owner that took over at the native
            // handoff; the pre-handoff release never ends such a registration.
            internal readonly bool MapRestore;

            internal PreHandoffEntrantRegistration(
                IReleasedNativeWorldEntryFailureOwner owner,
                WorldEntryLoadAttempt attempt, object cycle,
                Action<string> onWorldEntryFailed, bool mapRestore)
            {
                Owner = owner;
                Attempt = attempt;
                Cycle = cycle;
                OnWorldEntryFailed = onWorldEntryFailed;
                MapRestore = mapRestore;
            }
        }

        private PreHandoffEntrantRegistration preHandoffEntrant;

        /// <summary>
        /// Registers the exact owner of a pending new-game entrant cycle. A
        /// registration left behind by an earlier cycle is inert and is
        /// replaced; a current cycle accepts only one owner.
        /// </summary>
        internal bool TryRegisterPreHandoffEntrant(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle,
            Action<string> onWorldEntryFailed) =>
            attempt != null && attempt.IsNewGame &&
            TryRegisterPreHandoffOwnerCore(owner, attempt, cycle, onWorldEntryFailed);

        /// <summary>
        /// Registers the exact owner of a pending existing-save client cycle
        /// in the same single slot. A host never registers: it starts its own
        /// native load synchronously, so its deferred wait is always captured.
        /// </summary>
        internal bool TryRegisterPreHandoffReceivedSave(
            IPreHandoffReceivedSaveOwner owner,
            WorldEntryLoadAttempt attempt, object cycle,
            Action<string> onWorldEntryFailed) =>
            attempt != null && !attempt.IsNewGame &&
            !string.IsNullOrEmpty(attempt.SaveSlotName) && !IsLocalLobbyHost() &&
            TryRegisterPreHandoffOwnerCore(owner, attempt, cycle, onWorldEntryFailed);

        /// <summary>
        /// Registers the exact map-restore owner of an existing-save client
        /// cycle in the same single slot, at the moment the pre-handoff owner's
        /// custody ends (the registration it left is gone by then). A host
        /// never registers, and a cycle that already failed or is ready has
        /// nothing for it to own.
        /// </summary>
        internal bool TryRegisterMapRestoreReceivedSave(
            IMapRestoreReceivedSaveOwner owner,
            WorldEntryLoadAttempt attempt, object cycle,
            Action<string> onWorldEntryFailed) =>
            attempt != null && !attempt.IsNewGame &&
            !string.IsNullOrEmpty(attempt.SaveSlotName) && !IsLocalLobbyHost() &&
            TryRegisterPreHandoffOwnerCore(owner, attempt, cycle, onWorldEntryFailed,
                mapRestore: true);

        private bool TryRegisterPreHandoffOwnerCore(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle,
            Action<string> onWorldEntryFailed, bool mapRestore = false)
        {
            if (owner == null || attempt == null || cycle == null ||
                onWorldEntryFailed == null ||
                !owner.Matches(this, attempt, cycle) ||
                !IsReleasedNativeFailureStageCurrent(cycle, attempt,
                    ReleasedNativeFailureStage.Pending))
                return false;
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing != null &&
                ReferenceEquals(existing.Cycle, worldEntryCycle) &&
                ReferenceEquals(existing.Attempt, worldEntryAttempt))
                return false;
            preHandoffEntrant = new PreHandoffEntrantRegistration(owner, attempt,
                cycle, onWorldEntryFailed, mapRestore);
            return true;
        }

        internal bool IsPreHandoffEntrantRegistered(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            return existing != null && owner != null &&
                ReferenceEquals(existing.Owner, owner) &&
                ReferenceEquals(existing.Attempt, attempt) &&
                ReferenceEquals(existing.Cycle, cycle);
        }

        /// <summary>
        /// Ends the exact owner's registration, at native handoff or when the
        /// owner retires. Another owner's registration is left untouched.
        /// </summary>
        internal bool ReleasePreHandoffEntrant(
            IReleasedNativeWorldEntryFailureOwner owner)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || owner == null ||
                !ReferenceEquals(existing.Owner, owner))
                return false;
            preHandoffEntrant = null;
            return true;
        }

        /// <summary>
        /// Records the character preparation the received-save load made for
        /// the exact registered existing-save cycle, so that owner's cleanup
        /// cancels exactly it.
        /// </summary>
        internal void TrackPreHandoffReceivedSavePreparation(
            WorldEntryLoadAttempt attempt, object profileAttempt, object preparation)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || attempt == null || attempt.IsNewGame ||
                profileAttempt == null || !ReferenceEquals(existing.Attempt, attempt) ||
                !ReferenceEquals(existing.Cycle, worldEntryCycle) ||
                !(existing.Owner is IPreHandoffReceivedSaveOwner owner))
                return;
            owner.TrackPreparedCharacterLoad(profileAttempt, preparation);
        }

        /// <summary>
        /// Ends the exact existing-save owner's custody when the received
        /// native read of that exact cycle and attempt hands off to the native
        /// load; from then on vanilla's continuation can carry this cycle's
        /// failures to their teardown. Any other registration is left
        /// untouched.
        /// </summary>
        internal bool ReleasePreHandoffReceivedSave(object cycle,
            WorldEntryLoadAttempt attempt)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || existing.MapRestore || cycle == null ||
                attempt == null || attempt.IsNewGame ||
                !ReferenceEquals(existing.Cycle, cycle) ||
                !ReferenceEquals(existing.Attempt, attempt) ||
                !(existing.Owner is IPreHandoffReceivedSaveOwner owner))
                return false;
            preHandoffEntrant = null;
            try { owner.OnNativeReadHandedOff(); }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Received-save owner handoff failed safely: " +
                        exception.Message);
                }
                catch (Exception) { }
            }
            return true;
        }

        /// <summary>
        /// Tells the exact map-restore owner that the held native map callback
        /// is about to restore the scene: a teardown from here on also stops
        /// the native game. Only the exact registered cycle and attempt hear it.
        /// </summary>
        internal bool NoteReceivedSaveMapRestoreEntered(object cycle,
            WorldEntryLoadAttempt attempt)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || !existing.MapRestore || cycle == null ||
                attempt == null || !ReferenceEquals(existing.Cycle, cycle) ||
                !ReferenceEquals(existing.Attempt, attempt) ||
                !(existing.Owner is IMapRestoreReceivedSaveOwner owner))
                return false;
            try { owner.OnMapRestoreEntered(); }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Map-restore owner entry note failed safely: " +
                        exception.Message);
                }
                catch (Exception) { }
            }
            return true;
        }

        /// <summary>
        /// Ends the exact map-restore owner's custody without a teardown: the
        /// held native startup callback ran, so vanilla's continuation can
        /// carry later failures to the intro, or the lobby route took the
        /// failure and reset the cycle. Any other registration is untouched.
        /// </summary>
        internal bool ReleaseReceivedSaveMapRestore(object cycle,
            WorldEntryLoadAttempt attempt)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || !existing.MapRestore || cycle == null ||
                attempt == null || !ReferenceEquals(existing.Cycle, cycle) ||
                !ReferenceEquals(existing.Attempt, attempt) ||
                !(existing.Owner is IMapRestoreReceivedSaveOwner owner))
                return false;
            preHandoffEntrant = null;
            try { owner.OnMapRestoreEnded(); }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Map-restore owner release failed safely: " +
                        exception.Message);
                }
                catch (Exception) { }
            }
            return true;
        }

        /// <summary>
        /// Shows an entrant phase on the loading screen, only while the exact
        /// registered cycle is still pending.
        /// </summary>
        internal bool TryUpdatePreHandoffEntrantStatus(
            IReleasedNativeWorldEntryFailureOwner owner, string text)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || owner == null || string.IsNullOrEmpty(text) ||
                !ReferenceEquals(existing.Owner, owner) ||
                !IsReleasedNativeFailureStageCurrent(existing.Cycle,
                    existing.Attempt, ReleasedNativeFailureStage.Pending))
                return false;
            UpdateStatusText(text);
            return true;
        }

        /// <summary>
        /// Runs the staged released-native cleanup for the exact registered
        /// pre-handoff cycle. <paramref name="claimed"/> reports whether this call
        /// took the cycle's one cleanup claim; once it has, a caller must
        /// never resume an older teardown over a possible successor.
        /// </summary>
        internal bool TryAbortPreHandoffEntrantWorldEntry(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle, string reason,
            out bool claimed)
        {
            claimed = false;
            if (!IsPreHandoffEntrantRegistered(owner, attempt, cycle) ||
                IsReleasedNativeFailureClaimHeld(attempt, cycle))
                return false;
            bool completed = AbortReleasedNativeWorldEntry(attempt, cycle,
                reason, owner);
            claimed = IsReleasedNativeFailureClaimHeld(attempt, cycle);
            return completed;
        }

        /// <summary>
        /// Fallback after the exact registered pre-handoff owner's staged
        /// cleanup was refused or stopped. While this exact pre-handoff cycle is still
        /// held, or after this cycle's own claimed cleanup retired it (even if
        /// it stopped partway through its reset) with no successor cycle
        /// installed, the loading presentation is unwound so no screen waits
        /// for a native intro that cannot come. Lobby and session state are
        /// left to their owners.
        /// </summary>
        internal bool TryUnwindPreHandoffEntrantPresentation(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle, bool ownerResetStarted = true) =>
            TryUnwindPreHandoffEntrantPresentation(owner, attempt, cycle,
                ownerResetStarted, null, out _);

        internal bool TryUnwindPreHandoffEntrantPresentation(
            IReleasedNativeWorldEntryFailureOwner owner,
            WorldEntryLoadAttempt attempt, object cycle, bool ownerResetStarted,
            Func<bool> isExternalSnapshotCurrent, out Func<bool> isFallbackScopeCurrent)
        {
            isFallbackScopeCurrent = null;
            if (!IsPreHandoffEntrantRegistered(owner, attempt, cycle) ||
                !ReferenceEquals(GameLoadSync.Instance, this) || localPlayerReady ||
                NativeBootstrapFailureLease.HasBinding(this))
                return false;
            bool exactCycle = ReferenceEquals(worldEntryCycle, cycle) &&
                ReferenceEquals(worldEntryAttempt, attempt) && isWaitingForSync;
            // A retired cycle counts as this owner's own only when its claimed
            // cleanup reached its reset; a claim alone does not prove who reset it.
            bool retiredByCleanup = ownerResetStarted &&
                IsReleasedNativeFailureClaimHeld(attempt, cycle) &&
                worldEntryCycle == null && worldEntryAttempt == null;
            if (!exactCycle && !retiredByCleanup) return false;

            var scope = new PreHandoffPresentationResetScope(this, owner, attempt,
                cycle, worldEntryAttemptGeneration, exactCycle, isWaitingForSync,
                worldEntryFailed, isExternalSnapshotCurrent);
            if (!scope.IsInitialCurrent() ||
                !TryResetSyncStateForPreHandoffFallback(scope))
                return false;

            bool IsScopeCurrent() => scope.IsResetCompleteCurrent();
            if (!IsScopeCurrent()) return false;

            // Resume and loading UI methods can synchronously replace the
            // current menu/session. Close each callback before invoking the
            // next one, and return the same predicate so menu/dialog callers
            // can fence their own native GUI callbacks too.
            RunPreHandoffFallbackStep(scope, "resume game time",
                () => ResumeGameTimeForPreHandoffFallback(scope));
            if (!IsScopeCurrent()) return false;
            RunPreHandoffFallbackStep(scope, "hide the loading screen",
                LoadingGUI.HideImmediate);
            if (!IsScopeCurrent()) return false;
            RunPreHandoffFallbackStep(scope, "hide the loading background",
                () => LoadingGUI.ShowBlackBackground(false, false));
            if (!IsScopeCurrent()) return false;

            isFallbackScopeCurrent = IsScopeCurrent;
            return true;
        }

        private enum PreHandoffPresentationResetBoundary
        {
            Initial,
            CycleRetired,
            OwnerReset,
            ResetComplete
        }

        private sealed class PreHandoffPresentationResetScope
        {
            private readonly GameLoadSync sync;
            private readonly IReleasedNativeWorldEntryFailureOwner owner;
            internal readonly WorldEntryLoadAttempt attempt;
            internal readonly object cycle;
            private readonly ulong generation;
            private readonly bool cycleWasCurrent;
            private readonly bool waitingAtEntry;
            private readonly bool failedAtEntry;
            internal readonly Func<bool> externalSnapshotCurrent;
            private PreHandoffPresentationResetBoundary boundary;
            private bool localPlayerReadyAtEntry;

            internal PreHandoffPresentationResetScope(GameLoadSync sync,
                IReleasedNativeWorldEntryFailureOwner owner,
                WorldEntryLoadAttempt attempt, object cycle, ulong generation,
                bool cycleWasCurrent, bool waitingAtEntry, bool failedAtEntry,
                Func<bool> externalSnapshotCurrent)
            {
                this.sync = sync;
                this.owner = owner;
                this.attempt = attempt;
                this.cycle = cycle;
                this.generation = generation;
                this.cycleWasCurrent = cycleWasCurrent;
                this.waitingAtEntry = waitingAtEntry;
                this.failedAtEntry = failedAtEntry;
                this.externalSnapshotCurrent = externalSnapshotCurrent;
                localPlayerReadyAtEntry = sync.localPlayerReady;
                boundary = PreHandoffPresentationResetBoundary.Initial;
            }

            internal bool IsInitialCurrent() => IsCurrent(
                PreHandoffPresentationResetBoundary.Initial);

            internal bool IsCurrent(PreHandoffPresentationResetBoundary expected)
            {
                if (externalSnapshotCurrent != null)
                {
                    try
                    {
                        if (!externalSnapshotCurrent()) return false;
                    }
                    catch (Exception) { return false; }
                }

                if (!ReferenceEquals(GameLoadSync.Instance, sync) ||
                    sync.worldEntryAttemptGeneration != generation ||
                    NativeBootstrapFailureLease.HasBinding(sync) ||
                    !sync.IsPreHandoffEntrantRegistered(owner, attempt, cycle) ||
                    sync.localPlayerReady != localPlayerReadyAtEntry)
                    return false;

                switch (expected)
                {
                    case PreHandoffPresentationResetBoundary.Initial:
                        return cycleWasCurrent
                            ? ReferenceEquals(sync.worldEntryCycle, cycle) &&
                              ReferenceEquals(sync.worldEntryAttempt, attempt) &&
                              sync.isWaitingForSync == waitingAtEntry &&
                              sync.worldEntryFailed == failedAtEntry
                            : sync.worldEntryCycle == null &&
                              sync.worldEntryAttempt == null &&
                              sync.isWaitingForSync == waitingAtEntry &&
                              sync.worldEntryFailed == failedAtEntry;
                    case PreHandoffPresentationResetBoundary.CycleRetired:
                        return sync.worldEntryCycle == null &&
                            sync.worldEntryAttempt == null &&
                            sync.isWaitingForSync == waitingAtEntry &&
                            sync.worldEntryFailed == failedAtEntry;
                    case PreHandoffPresentationResetBoundary.OwnerReset:
                        return sync.worldEntryCycle == null &&
                            sync.worldEntryAttempt == null &&
                            sync.isWaitingForSync == waitingAtEntry &&
                            !sync.worldEntryFailed;
                    case PreHandoffPresentationResetBoundary.ResetComplete:
                        return sync.worldEntryCycle == null &&
                            sync.worldEntryAttempt == null &&
                            !sync.isWaitingForSync && !sync.worldEntryFailed &&
                            !sync.localPlayerReady;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(expected),
                            expected, null);
                }
            }

            internal void MarkCycleRetired() =>
                boundary = PreHandoffPresentationResetBoundary.CycleRetired;

            internal void MarkOwnerReset() =>
                boundary = PreHandoffPresentationResetBoundary.OwnerReset;

            internal void MarkResetComplete() =>
                boundary = PreHandoffPresentationResetBoundary.ResetComplete;

            internal bool IsCurrent() => IsCurrent(boundary);
            internal bool IsResetCompleteCurrent() => IsCurrent(
                PreHandoffPresentationResetBoundary.ResetComplete);
        }

        private bool TryResetSyncStateForPreHandoffFallback(
            PreHandoffPresentationResetScope scope)
        {
            if (!scope.IsInitialCurrent()) return false;

            WorldEntryWarmupTimer capturedWarmup = warmupTimer;
            warmupTimer = null;
            if (!scope.IsInitialCurrent()) return false;
            capturedWarmup?.Cancel();
            if (!scope.IsInitialCurrent()) return false;

            WorldEntryWarmupTimer capturedReadyWait = readyWaitTimer;
            readyWaitTimer = null;
            if (!scope.IsInitialCurrent()) return false;
            capturedReadyWait?.Cancel();
            if (!scope.IsInitialCurrent()) return false;

            WorldEntryWarmupTimer capturedReleaseWait = releaseWaitTimer;
            releaseWaitTimer = null;
            if (!scope.IsInitialCurrent()) return false;
            capturedReleaseWait?.Cancel();
            if (!scope.IsInitialCurrent()) return false;

            if (ReferenceEquals(worldEntryCycle, scope.cycle))
            {
                NativeBootstrapFailureLease.RetireForCycle(this, scope.cycle,
                    scope.attempt);
                if (!scope.IsInitialCurrent()) return false;

                worldEntryCycle = null;
                worldEntryAttempt = null;
                scope.MarkCycleRetired();
                if (!scope.IsCurrent()) return false;
            }

            RetireNativeStartupEnrollmentForLifecycleTeardown();
            if (!scope.IsCurrent()) return false;

            localWorldEntryPrepared = false;
            worldEntryFailed = false;
            worldEntryFinishStarted = false;
            pendingWorldEntryFailure = null;
            postLoadWarmupInProgress = false;
            worldEntryRoster.Clear();
            scope.MarkOwnerReset();
            if (!scope.IsCurrent()) return false;

            GraveyardKeeperCoop.Patches.IntroSyncPatch.ResetState();
            if (!scope.IsCurrent()) return false;

            CosmeticsSync capturedCosmetics = CosmeticsSync.Instance;
            if (scope.externalSnapshotCurrent != null &&
                !scope.IsCurrent())
                return false;
            capturedCosmetics?.CompleteLoadingSynchronization();
            if (!scope.IsCurrent()) return false;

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
            scope.MarkResetComplete();
            if (!scope.IsCurrent()) return false;

            if (!RestoreNativeLoadingLabelForPreHandoffFallback(scope) ||
                !scope.IsCurrent())
                return false;

            HideSyncOverlay();
            return scope.IsCurrent();
        }

        private bool RestoreNativeLoadingLabelForPreHandoffFallback(
            PreHandoffPresentationResetScope scope)
        {
            UILabel capturedLabel = nativeLoadingLabel;
            if (!scope.IsCurrent() || !ReferenceEquals(nativeLoadingLabel, capturedLabel))
                return false;
            if (ReferenceEquals(capturedLabel, null)) return true;

            LocalizedLabel localized = null;
            Exception lookupFailure = null;
            try { localized = capturedLabel.GetComponent<LocalizedLabel>(); }
            catch (Exception exception) { lookupFailure = exception; }
            if (!scope.IsCurrent() || !ReferenceEquals(nativeLoadingLabel, capturedLabel))
                return false;

            nativeLoadingLabel = null;
            if (!scope.IsCurrent() || !ReferenceEquals(nativeLoadingLabel, null))
                return false;
            if (lookupFailure != null)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Failed to restore native loading label: " +
                        lookupFailure.Message);
                }
                catch (Exception) { }
                if (!scope.IsCurrent() || !ReferenceEquals(nativeLoadingLabel, null))
                    return false;
            }

            if (localized != null)
            {
                try { localized.Localize(); }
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
            return scope.IsCurrent() && ReferenceEquals(nativeLoadingLabel, null);
        }

        private void ResumeGameTimeForPreHandoffFallback(
            PreHandoffPresentationResetScope scope)
        {
            EnvironmentEngine capturedEnvironment = EnvironmentEngine.me;
            MainGame capturedGame = MainGame.me;
            object capturedPlayer = capturedGame?.player;
            object capturedPlayerCharacter = capturedGame?.player_char;
            bool gameWasStarted = MainGame.game_started;

            if (!IsFallbackResumeTargetCurrent(scope, capturedEnvironment,
                    capturedGame, capturedPlayer, capturedPlayerCharacter,
                    gameWasStarted))
                return;

            try { capturedEnvironment?.EnableTime(true); }
            catch (Exception exception)
            {
                if (!IsFallbackResumeTargetCurrent(scope, capturedEnvironment,
                        capturedGame, capturedPlayer, capturedPlayerCharacter,
                        gameWasStarted))
                    return;
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Could not resume game time: " +
                        exception.Message);
                }
                catch (Exception) { }
            }

            // EnableTime and logging may synchronously replace the player or
            // game. Never let this fallback's suffix enable control on the
            // successor's character; the captured target is also revalidated
            // at the native write boundary.
            if (!IsFallbackResumeTargetCurrent(scope, capturedEnvironment,
                    capturedGame, capturedPlayer, capturedPlayerCharacter,
                    gameWasStarted))
                return;
            if (gameWasStarted && capturedGame != null && capturedPlayer != null &&
                capturedPlayerCharacter != null)
            {
                if (!IsFallbackResumeTargetCurrent(scope, capturedEnvironment,
                        capturedGame, capturedPlayer, capturedPlayerCharacter,
                        gameWasStarted))
                    return;
                SetPreHandoffFallbackPlayerControlEnabled(capturedGame,
                    capturedPlayer, capturedPlayerCharacter);
            }
        }

        private static bool IsFallbackResumeTargetCurrent(
            PreHandoffPresentationResetScope scope,
            EnvironmentEngine capturedEnvironment, MainGame capturedGame,
            object capturedPlayer, object capturedPlayerCharacter,
            bool gameWasStarted) => scope != null && scope.IsResetCompleteCurrent() &&
                ReferenceEquals(EnvironmentEngine.me, capturedEnvironment) &&
                ReferenceEquals(MainGame.me, capturedGame) &&
                MainGame.game_started == gameWasStarted &&
                ReferenceEquals(capturedGame?.player, capturedPlayer) &&
                ReferenceEquals(capturedGame?.player_char, capturedPlayerCharacter);

        private partial void SetPreHandoffFallbackPlayerControlEnabled(
            MainGame expectedGame, object expectedPlayer, object expectedPlayerCharacter);

        private static void RunPreHandoffFallbackStep(
            PreHandoffPresentationResetScope scope, string step, Action action)
        {
            if (!scope.IsCurrent()) return;
            try { action?.Invoke(); }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning("[GameLoadSync] Could not " + step +
                        ": " + exception.Message);
                }
                catch (Exception) { }
            }
        }

        partial void IsReleasedNativeFailureCycleClaimedCore(
            WorldEntryLoadAttempt attempt, object cycle, ref bool claimed) =>
            claimed = IsReleasedNativeFailureClaimHeld(attempt, cycle);

        private bool IsReleasedNativeFailureClaimHeld(
            WorldEntryLoadAttempt attempt, object cycle)
        {
            ReleasedNativeFailureClaim claim =
                Volatile.Read(ref releasedNativeFailureClaim);
            return claim != null && attempt != null && cycle != null &&
                ReferenceEquals(claim.Attempt, attempt) &&
                ReferenceEquals(claim.Cycle, cycle);
        }

        partial void TryHandlePreHandoffEntrantWorldEntryFailure(string reason,
            object cycle, WorldEntryLoadAttempt attempt, ref bool ownerMatched)
        {
            PreHandoffEntrantRegistration existing = preHandoffEntrant;
            if (existing == null || cycle == null || attempt == null ||
                !ReferenceEquals(existing.Cycle, cycle) ||
                !ReferenceEquals(existing.Attempt, attempt) ||
                !existing.Owner.Matches(this, attempt, cycle))
                return;
            ownerMatched = true;
            // The owner's own cleanup latches this failure through
            // FailWorldEntry; it continues from there once this returns.
            if (IsReleasedNativeFailureClaimHeld(attempt, cycle)) return;
            try { existing.OnWorldEntryFailed(reason); }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning(
                        "[GameLoadSync] Pre-handoff world-entry failure owner failed safely: " +
                        exception.Message);
                }
                catch (Exception) { }
            }
        }
    }
}
