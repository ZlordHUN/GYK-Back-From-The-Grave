using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        // Optional hooks keep ordinary source-linked world-entry harnesses
        // independent of the released H2 bootstrap owner. The product build
        // supplies the fresh-host implementation in its dedicated partial.
        partial void TryStageFreshHostWorldEntryForCompletedBarrier(
            object cycle, ref bool handled, ref bool prepared);
        partial void TryStageExistingTypedWorldEntryForCompletedBarrier(
            object cycle, ref bool hasTypedRegistration, ref bool prepared);
        partial void IsFreshHostWorldEntryStageCurrentForIntroRelease(
            object cycle, bool freshHostStageRequired, ref bool current);
        partial void TryEnterFreshHostNativeIntroCallbackContinuationCore(
            object exactIntroHold, Action exactNativeCallback,
            ref bool entered,
            ref NativeStartupRuntimeSchedulerContract
                .FreshHostNativeCallbackContinuation continuation);
        partial void MarkFreshNativeWorldEntryIntroCallbackCompletedCore(
            object exactIntroHold, ref bool completed);
        partial void TryWrapFreshNativeWorldEntryTailCore(
            MethodBase callsite, float seconds, GJTimer.VoidDelegate callback,
            ref bool handled, ref GJTimer.VoidDelegate wrapped);
        partial void CancelFreshNativeWorldEntryTailScheduleCore(
            GJTimer.VoidDelegate wrappedCallback);
        partial void CancelFreshNativeWorldEntryAfterIntroFailureCore(
            object exactIntroHold, ref bool cancelled);
        partial void RetireFreshHostWorldEntryStageForCycleResetCore();
        partial void IsFreshHostWorldEntryStageCurrentForTransportCore(
            object opaqueStage, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle,
            bool requireCompletedIntro, bool invokeNativeCallbacks,
            ref bool current);

        /// <summary>
        /// The exact barrier callback consumed by this cycle. IntroSyncPatch
        /// uses this reference to retain the underlying untyped native Intro.
        /// </summary>
        internal Action PendingIntroCallbackForFreshHost => pendingIntroCallback;

        /// <summary>
        /// Bounded, code-owned facts for a refused typed presentation stage. It
        /// re-reads the same registration, stage, attempt, session, and native
        /// barrier predicates the staging path requires, with no roster or save
        /// payloads.
        /// </summary>
        private string DescribeWorldEntryPresentationFacts(object cycle)
        {
            NativeStartupIntroRegistration registration = nativeStartupIntroRegistration;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            bool registrationCurrent = false;
            bool barrierCurrent = false;
            bool stageCurrent = false;
            bool attemptCurrent = false;
            try
            {
                barrierCurrent = HasCompletedNativeReadyPreparedBarrier(cycle);
                registrationCurrent = registration != null &&
                    ReferenceEquals(registration.Cycle, cycle) &&
                    ReferenceEquals(registration.Attempt, attempt) &&
                    ReferenceEquals(pendingIntroCallback, registration.Callback) &&
                    introBlocked && registration.IsCurrent(this);
                stageCurrent = typedNativeWorldEntryPromotionStage != null &&
                    registration != null && session != null && attempt != null &&
                    IsTypedNativeWorldEntryStageCurrentForTransport(
                        typedNativeWorldEntryPromotionStage, session, attempt,
                        cycle, requireReleasedIntro: false,
                        invokeNativeCallbacks: false);
                attemptCurrent = attempt != null && transport != null &&
                    transport.IsCurrentWorldEntryAttempt(attempt);
            }
            catch (Exception)
            {
                // Facts must never replace the staging refusal being reported.
            }
            return " facts: registration=" + (registration != null) +
                " registrationCurrent=" + registrationCurrent +
                " hold=" + (registration?.IntroHold != null) +
                " callbackHold=" + (registration?.NativeIntroCallback != null) +
                " barrier=" + barrierCurrent +
                " stage=" + (typedNativeWorldEntryPromotionStage != null) +
                " stageCurrent=" + stageCurrent +
                " attemptCurrent=" + attemptCurrent +
                " cycleCurrent=" + IsCurrentWorldEntryCycle(cycle) +
                " attemptWired=" + (attempt != null && transport != null &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt)) +
                " sessionWired=" + (session != null && transport != null &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session)) +
                " containsLocal=" + (attempt != null && session != null &&
                    attempt.Contains(session.LocalActorSteamId)) +
                " matchesSession=" + (attempt != null && session != null &&
                    attempt.MatchesSession(session)) +
                " blocked=" + introBlocked +
                " gameStarted=" + MainGame.game_started;
        }

        private void CompleteWorldEntryAfterLoadingFade(object cycle)
        {
            if (!IsCurrentWorldEntryCycle(cycle) || !isWaitingForSync)
                return;
            if (!IsPostLoadWarmupReady(out string waitingFor) ||
                !IsWorldEntryRosterCurrent())
            {
                FailWorldEntry("Player setup changed before world entry completed.", cycle);
                return;
            }

            bool hasTypedRegistration = false;
            bool typedPresentationPrepared = false;
            TryStageExistingTypedWorldEntryForCompletedBarrier(cycle,
                ref hasTypedRegistration, ref typedPresentationPrepared);
            bool freshHostStageHandled = false;
            bool freshHostPresentationPrepared = false;
            TryStageFreshHostWorldEntryForCompletedBarrier(cycle,
                ref freshHostStageHandled, ref freshHostPresentationPrepared);
            bool presentationPrepared = hasTypedRegistration
                ? typedPresentationPrepared
                : freshHostStageHandled
                    ? freshHostPresentationPrepared
                    : SteamP2PManager.Instance?.PromoteWorldEntryToPresentation(
                        worldEntryAttempt) == true;
            if (!presentationPrepared)
            {
                CoopMod.Logger.LogWarning(
                    "[GameLoadSync] Typed presentation could not be prepared." +
                    DescribeWorldEntryPresentationFacts(cycle));
                FailWorldEntry(
                    "World entry could not be prepared. Please recreate the lobby and try again.",
                    cycle);
                return;
            }
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
            {
                FailWorldEntry(
                    "The typed local character installation changed before world entry completed.",
                    cycle);
                return;
            }
            isWaitingForSync = false;
            hasSyncedThisSession = true;
            // Native Hide callbacks run after their fade, not immediately after
            // requesting Hide. A callback may synchronously abandon this cycle.
            FlushPendingHideCallbacks(cycle);
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return;

            // Typed startup resumes through the pinned enrollment path. Legacy
            // and offline loads keep their existing resume semantics.
            if (HasNativeStartupEnrollmentForCycle(cycle))
            {
                if (!TryResumeEnrolledWorldEntry(cycle)) return;
            }
            else
            {
                ResumeGameTime();
            }
            if (!IsCurrentWorldEntryCycle(cycle)) return;
            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return;

            // NOTE: Remote player is now spawned immediately when local player spawns
            // (in LocalCoopActivationPatch), just like local coop. No need to spawn here.

            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return;
            OnAllPlayersReady?.Invoke();
            if (!IsCurrentWorldEntryCycle(cycle) ||
                !IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return;

            ChatManager.AddMessage("[System] All players ready! Starting game...");
            if (!IsCurrentWorldEntryCycle(cycle) ||
                !IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return;

            bool freshHostStageCurrent = true;
            IsFreshHostWorldEntryStageCurrentForIntroRelease(cycle,
                freshHostStageHandled && freshHostPresentationPrepared,
                ref freshHostStageCurrent);
            if (!freshHostStageCurrent) return;
            bool introDeferred = false;
            DeferIntroReleaseForPartyLoadingHold(cycle,
                freshHostStageHandled && freshHostPresentationPrepared,
                ref introDeferred);
            if (introDeferred) return;
            if (!ReleasePendingIntroAfterWorldEntryFade(cycle)) return;
        }

        // Implemented in GameLoadSync.PartyLoadingHold.cs; absent in harnesses.
        partial void DeferIntroReleaseForPartyLoadingHold(object cycle,
            bool freshHostStagePrepared, ref bool deferred);

        internal bool IsFreshHostWorldEntryStageCurrentForTransport(
            object opaqueStage, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle,
            bool requireCompletedIntro, bool invokeNativeCallbacks)
        {
            bool current = false;
            IsFreshHostWorldEntryStageCurrentForTransportCore(opaqueStage,
                session, attempt, cycle, requireCompletedIntro,
                invokeNativeCallbacks, ref current);
            return current;
        }

        internal bool MarkFreshNativeWorldEntryIntroCallbackCompleted(
            object exactIntroHold)
        {
            bool completed = false;
            MarkFreshNativeWorldEntryIntroCallbackCompletedCore(exactIntroHold,
                ref completed);
            return completed;
        }

        internal bool TryEnterFreshHostNativeIntroCallbackContinuation(
            object exactIntroHold, Action exactNativeCallback,
            out NativeStartupRuntimeSchedulerContract
                .FreshHostNativeCallbackContinuation continuation)
        {
            continuation = null;
            bool entered = false;
            TryEnterFreshHostNativeIntroCallbackContinuationCore(
                exactIntroHold, exactNativeCallback, ref entered,
                ref continuation);
            return entered && continuation != null;
        }

        internal bool TryWrapFreshNativeWorldEntryTail(MethodBase callsite,
            float seconds, GJTimer.VoidDelegate callback,
            out GJTimer.VoidDelegate wrapped)
        {
            wrapped = callback;
            bool handled = false;
            TryWrapFreshNativeWorldEntryTailCore(callsite, seconds, callback,
                ref handled, ref wrapped);
            return handled;
        }

        internal void CancelFreshNativeWorldEntryTailSchedule(
            GJTimer.VoidDelegate wrappedCallback) =>
            CancelFreshNativeWorldEntryTailScheduleCore(wrappedCallback);

        internal bool CancelFreshNativeWorldEntryAfterIntroFailure(
            object exactIntroHold)
        {
            bool cancelled = false;
            CancelFreshNativeWorldEntryAfterIntroFailureCore(exactIntroHold,
                ref cancelled);
            return cancelled;
        }

        internal void RetireFreshHostWorldEntryStageForCycleReset() =>
            RetireFreshHostWorldEntryStageForCycleResetCore();
    }
}
