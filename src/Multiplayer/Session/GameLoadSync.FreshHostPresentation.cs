using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        private sealed class FreshHostWorldEntryPromotionStage
        {
            internal readonly NativeBootstrapReleasedHostWorld ReleasedWorld;
            internal readonly SteamP2PManager Transport;
            internal readonly object CharacterInstallAdmission;
            internal ActorOperationSessionBinding Session => ReleasedWorld.Session;
            internal readonly object Cycle;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly IWorldGenerationNativeRootProof Roots;
            internal readonly PlayerComponent Player;
            internal readonly object PlayerCharacter;
            internal readonly object IntroHold;
            internal readonly Action BarrierCallback;
            internal WorldPresentationMembership.TypedWorldEntryPromotion
                MembershipPromotion;
            internal GJTimer.VoidDelegate NativeTailCallback;
            internal GJTimer.VoidDelegate NativeTailWrapper;
            internal MethodBase NativeTailCallsite;
            internal int NativeTailState;
            internal int NativeIntroGameStartedObserved;

            internal FreshHostWorldEntryPromotionStage(
                NativeBootstrapReleasedHostWorld releasedWorld,
                SteamP2PManager transport,
                object characterInstallAdmission, object cycle,
                WorldEntryLoadAttempt attempt,
                IWorldGenerationNativeRootProof roots,
                PlayerComponent player, object playerCharacter,
                object introHold, Action barrierCallback)
            {
                ReleasedWorld = releasedWorld;
                Transport = transport;
                CharacterInstallAdmission = characterInstallAdmission;
                Cycle = cycle;
                Attempt = attempt;
                Roots = roots;
                Player = player;
                PlayerCharacter = playerCharacter;
                IntroHold = introHold;
                BarrierCallback = barrierCallback;
            }
        }

        private FreshHostWorldEntryPromotionStage
            freshHostWorldEntryPromotionStage;

        partial void TryStageFreshHostWorldEntryForCompletedBarrier(
            object cycle, ref bool handled, ref bool prepared)
        {
            NativeBootstrapReleasedHostWorld releasedWorld =
                GetExactFreshHostWorldEntryOwner(cycle, worldEntryAttempt);
            if (releasedWorld == null) return;
            handled = true;
            prepared = TryStageFreshHostWorldEntryForCompletedBarrier(
                releasedWorld, cycle);
        }

        private NativeBootstrapReleasedHostWorld
            GetExactFreshHostWorldEntryOwner(object cycle,
                WorldEntryLoadAttempt attempt)
        {
            NativeBootstrapReleasedHostWorld owner =
                NativeCampaignBootstrapCoordinator.PublishedReleasedHostWorld;
            return owner != null && attempt?.IsNewGame == true && cycle != null &&
                owner.MatchesFailureScope(this, attempt, cycle)
                ? owner
                : null;
        }

        private bool HasCompletedFreshHostReadyPreparedBarrier(
            ActorOperationSessionBinding session, object cycle,
            WorldEntryLoadAttempt attempt) =>
            nativeStartupIntroRegistration == null &&
            activeNativeStartupEnrollment == null &&
            HasCompletedNativeReadyPreparedBarrier(cycle) &&
            session?.Role == ActorOperationSessionRole.Host &&
            session.LocalActorSteamId == session.HostSteamId &&
            attempt != null && attempt.IsNewGame &&
            attempt.MatchesSession(session) &&
            attempt.Contains(session.LocalActorSteamId);

        private bool TryStageFreshHostWorldEntryForCompletedBarrier(
            NativeBootstrapReleasedHostWorld releasedWorld, object cycle)
        {
            if (releasedWorld == null ||
                freshHostWorldEntryPromotionStage != null ||
                !ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, releasedWorld))
                return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (transport == null || session == null || attempt == null ||
                !HasCompletedFreshHostReadyPreparedBarrier(session, cycle,
                    attempt) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(releasedWorld.Session, session) ||
                !ReferenceEquals(releasedWorld.ReleasedGame, MainGame.me) ||
                !releasedWorld.MatchesFailureScope(this, attempt, cycle) ||
                MainGame.game_started)
                return false;

            Action barrierCallback = pendingIntroCallback;
            if (barrierCallback == null || !introBlocked ||
                !GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .TryCaptureFreshHostNativeIntroHold(this, cycle, attempt,
                        barrierCallback, out object introHold))
                return false;

            if (!releasedWorld.TryCaptureFreshCharacterInstallForPresentation(
                    this, cycle, attempt, session,
                    out object characterAdmission,
                    out IWorldGenerationNativeRootProof roots,
                    out PlayerComponent player, out object playerCharacter) ||
                !HasCompletedFreshHostReadyPreparedBarrier(session, cycle,
                    attempt) ||
                !ReferenceEquals(pendingIntroCallback, barrierCallback) ||
                !GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .IsPendingFreshHostNativeIntroHoldPassive(introHold))
                return false;

            var stage = new FreshHostWorldEntryPromotionStage(releasedWorld,
                transport, characterAdmission, cycle, attempt, roots, player,
                playerCharacter, introHold, barrierCallback);
            freshHostWorldEntryPromotionStage = stage;
            if (!IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: false, inspectNativeItem: true) ||
                !transport.TryStageFreshHostNativeWorldEntry(session, attempt,
                    this, cycle, stage,
                    out WorldPresentationMembership.TypedWorldEntryPromotion
                        promotion))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return false;
            }

            stage.MembershipPromotion = promotion;
            if (!IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: false, inspectNativeItem: false) ||
                !promotion.IsCurrentPassive(stage))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return false;
            }
            return true;
        }

        private bool IsFreshHostWorldEntryStageCurrent(
            FreshHostWorldEntryPromotionStage stage,
            bool requireCompletedIntro, bool inspectNativeItem,
            bool allowFadeCompleted = false,
            bool allowNativeIntroCompleted = false)
        {
            if (stage == null ||
                !ReferenceEquals(freshHostWorldEntryPromotionStage, stage) ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(SteamP2PManager.Instance, stage.Transport) ||
                !ReferenceEquals(worldEntryCycle, stage.Cycle) ||
                !ReferenceEquals(worldEntryAttempt, stage.Attempt) ||
                !ReferenceEquals(stage.ReleasedWorld.Session, stage.Session) ||
                !stage.ReleasedWorld.MatchesFailureScope(this, stage.Attempt,
                    stage.Cycle) ||
                !ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, stage.ReleasedWorld) ||
                !ReferenceEquals(SteamP2PManager.Instance
                    ?.WorldEntryAdmissionSession, stage.Session) ||
                !ReferenceEquals(SteamP2PManager.Instance
                    ?.ActiveWorldEntryAttempt, stage.Attempt) ||
                !stage.Attempt.IsNewGame ||
                stage.Session?.Role != ActorOperationSessionRole.Host ||
                stage.Session.LocalActorSteamId == 0UL ||
                stage.Session.LocalActorSteamId != stage.Session.HostSteamId ||
                !stage.Attempt.MatchesSession(stage.Session) ||
                worldEntryFailed || !worldEntryFinishStarted ||
                !ReferenceEquals(MainGame.me, stage.ReleasedWorld.ReleasedGame))
                return false;

            if (requireCompletedIntro)
            {
                if (isWaitingForSync || !hasSyncedThisSession ||
                    MainGame.game_started == false ||
                    !GraveyardKeeperCoop.Patches.IntroSyncPatch
                        .WasFreshHostNativeIntroCallbackCompletedPassive(
                            stage.IntroHold))
                    return false;
            }
            else
            {
                if (allowNativeIntroCompleted)
                {
                    if (isWaitingForSync || !hasSyncedThisSession ||
                        !MainGame.game_started ||
                        !GraveyardKeeperCoop.Patches.IntroSyncPatch
                            .WasFreshHostNativeIntroCallbackCompletedPassive(
                                stage.IntroHold))
                        return false;
                }
                else
                {
                    bool barrierStateCurrent = allowFadeCompleted
                        ? !isWaitingForSync && hasSyncedThisSession
                        : isWaitingForSync &&
                          HasCompletedFreshHostReadyPreparedBarrier(
                              stage.Session, stage.Cycle, stage.Attempt);
                    if (MainGame.game_started || !barrierStateCurrent ||
                        !ReferenceEquals(pendingIntroCallback,
                            stage.BarrierCallback) ||
                        !GraveyardKeeperCoop.Patches.IntroSyncPatch
                            .IsPendingFreshHostNativeIntroHoldPassive(
                                stage.IntroHold))
                        return false;
                }
            }

            if (!stage.ReleasedWorld.IsFreshCharacterInstallPresentationCurrent(
                    stage.CharacterInstallAdmission, stage.Roots, stage.Player,
                    stage.PlayerCharacter,
                    requireCompletedIntro || allowNativeIntroCompleted,
                    inspectNativeItem))
                return false;

            return ReferenceEquals(freshHostWorldEntryPromotionStage, stage) &&
                ReferenceEquals(worldEntryCycle, stage.Cycle) &&
                ReferenceEquals(worldEntryAttempt, stage.Attempt) &&
                ReferenceEquals(SteamP2PManager.Instance
                    ?.WorldEntryAdmissionSession, stage.Session) &&
                ReferenceEquals(SteamP2PManager.Instance
                    ?.ActiveWorldEntryAttempt, stage.Attempt) &&
                ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, stage.ReleasedWorld);
        }

        partial void IsFreshHostWorldEntryStageCurrentForTransportCore(
            object opaqueStage, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, object cycle,
            bool requireCompletedIntro, bool invokeNativeCallbacks,
            ref bool current)
        {
            if (!(opaqueStage is FreshHostWorldEntryPromotionStage stage) ||
                !ReferenceEquals(stage.Session, session) ||
                !ReferenceEquals(stage.Attempt, attempt) ||
                !ReferenceEquals(stage.Cycle, cycle) ||
                requireCompletedIntro &&
                    Volatile.Read(ref stage.NativeTailState) != 2 ||
                !IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro, inspectNativeItem: false))
                return;

            if (!invokeNativeCallbacks)
            {
                current = true;
                return;
            }
            bool currentSession = SteamP2PManager.Instance != null &&
                SteamP2PManager.Instance.IsCurrentWorldEntryAdmissionSession(session) &&
                SteamP2PManager.Instance.IsCurrentWorldEntryAttempt(attempt);
            current = currentSession &&
                IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro, inspectNativeItem: true);
        }

        partial void MarkFreshNativeWorldEntryIntroCallbackCompletedCore(
            object exactIntroHold, ref bool completed)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null || !ReferenceEquals(stage.IntroHold,
                    exactIntroHold) || stage.MembershipPromotion == null)
                return;

            if (!IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: false, inspectNativeItem: true,
                    allowNativeIntroCompleted: true))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            if (!GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .WasFreshHostNativeIntroCallbackCompletedPassive(
                        stage.IntroHold))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            completed = true;
        }

        partial void TryEnterFreshHostNativeIntroCallbackContinuationCore(
            object exactIntroHold, Action exactNativeCallback,
            ref bool entered,
            ref NativeStartupRuntimeSchedulerContract
                .FreshHostNativeCallbackContinuation continuation)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null || !ReferenceEquals(stage.IntroHold,
                    exactIntroHold))
                return;
            if (MainGame.game_started ||
                !IsFreshHostNativeIntroCallbackContinuationCurrent(stage,
                    exactNativeCallback))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }

            continuation = NativeStartupRuntimeSchedulerContract
                .EnterFreshHostNativeCallbackContinuation(this, stage,
                    exactNativeCallback, () =>
                        IsFreshHostNativeIntroCallbackContinuationCurrent(stage,
                            exactNativeCallback));
            if (continuation == null)
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            entered = true;
        }

        private bool IsFreshHostNativeIntroCallbackContinuationCurrent(
            FreshHostWorldEntryPromotionStage stage,
            Action exactNativeCallback)
        {
            if (stage == null || exactNativeCallback == null) return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            bool gameStarted = MainGame.game_started;
            if (gameStarted)
                Interlocked.Exchange(ref stage.NativeIntroGameStartedObserved, 1);
            else if (Volatile.Read(ref stage.NativeIntroGameStartedObserved) != 0)
                return false;
            return ReferenceEquals(freshHostWorldEntryPromotionStage, stage) &&
                stage.MembershipPromotion != null &&
                Volatile.Read(ref stage.NativeTailState) == 0 &&
                ReferenceEquals(GameLoadSync.Instance, this) &&
                ReferenceEquals(transport, stage.Transport) &&
                ReferenceEquals(worldEntryCycle, stage.Cycle) &&
                ReferenceEquals(worldEntryAttempt, stage.Attempt) &&
                !worldEntryFailed && worldEntryFinishStarted &&
                !isWaitingForSync && hasSyncedThisSession &&
                MainGame.game_started == gameStarted &&
                ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, stage.ReleasedWorld) &&
                ReferenceEquals(transport?.WorldEntryAdmissionSession,
                    stage.Session) &&
                ReferenceEquals(transport?.ActiveWorldEntryAttempt,
                    stage.Attempt) &&
                transport.IsCurrentWorldEntryAdmissionSession(stage.Session) &&
                transport.IsCurrentWorldEntryAttempt(stage.Attempt) &&
                stage.ReleasedWorld.MatchesFailureScope(this, stage.Attempt,
                    stage.Cycle) &&
                GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .IsFreshHostNativeIntroCallbackInProgressPassive(
                        stage.IntroHold, exactNativeCallback) &&
                stage.ReleasedWorld.IsFreshCharacterInstallPresentationCurrent(
                    stage.CharacterInstallAdmission, stage.Roots, stage.Player,
                    stage.PlayerCharacter, gameStarted,
                    inspectNativeItem: true) &&
                stage.MembershipPromotion.IsCurrentPassive(stage);
        }

        partial void TryWrapFreshNativeWorldEntryTailCore(
            MethodBase callsite, float seconds, GJTimer.VoidDelegate callback,
            ref bool handled, ref GJTimer.VoidDelegate wrapped)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null) return;
            handled = true;
            wrapped = null;
            if (callsite == null || callback == null ||
                !NativeStartupRuntimeSchedulerContract
                    .IsNativeStartupTailTimer(seconds, callback.Method) ||
                !IsFreshHostNativeTailScheduleCurrent(stage, callsite))
                return;

            if (Interlocked.CompareExchange(ref stage.NativeTailCallback,
                    callback, null) != null)
                return;
            stage.NativeTailCallsite = callsite;
            GJTimer.VoidDelegate wrapper = null;
            wrapper = () => RunFreshHostNativeTail(
                stage, callsite, callback, wrapper);
            stage.NativeTailWrapper = wrapper;
            if (!IsFreshHostNativeTailScheduleCurrent(stage, callsite) ||
                !ReferenceEquals(stage.NativeTailCallback, callback) ||
                !Equals(stage.NativeTailCallsite, callsite))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            wrapped = wrapper;
        }

        partial void CancelFreshNativeWorldEntryTailScheduleCore(
            GJTimer.VoidDelegate wrappedCallback)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null || wrappedCallback == null ||
                !ReferenceEquals(stage.NativeTailWrapper, wrappedCallback))
                return;
            RetireFreshHostWorldEntryPromotionStage(stage);
        }

        private bool IsFreshHostNativeTailScheduleCurrent(
            FreshHostWorldEntryPromotionStage stage, MethodBase callsite)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (stage == null || callsite == null ||
                !ReferenceEquals(freshHostWorldEntryPromotionStage, stage) ||
                stage.MembershipPromotion == null ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(SteamP2PManager.Instance, stage.Transport) ||
                !ReferenceEquals(worldEntryCycle, stage.Cycle) ||
                !ReferenceEquals(worldEntryAttempt, stage.Attempt) ||
                !ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, stage.ReleasedWorld) ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession,
                    stage.Session) ||
                !ReferenceEquals(transport?.ActiveWorldEntryAttempt,
                    stage.Attempt) ||
                MainGame.game_started == false || isWaitingForSync ||
                !hasSyncedThisSession || worldEntryFailed ||
                !worldEntryFinishStarted ||
                !stage.ReleasedWorld.MatchesFailureScope(this, stage.Attempt,
                    stage.Cycle) ||
                !GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .IsFreshHostNativeIntroCallbackInProgressPassive(
                        stage.IntroHold, callsite) ||
                !stage.ReleasedWorld.IsFreshCharacterInstallPresentationCurrent(
                    stage.CharacterInstallAdmission, stage.Roots, stage.Player,
                    stage.PlayerCharacter, expectedGameStarted: true,
                    inspectNativeItem: true))
                return false;

            if (!transport.IsCurrentWorldEntryAdmissionSession(stage.Session) ||
                !transport.IsCurrentWorldEntryAttempt(stage.Attempt))
                return false;
            return ReferenceEquals(freshHostWorldEntryPromotionStage, stage) &&
                ReferenceEquals(worldEntryCycle, stage.Cycle) &&
                ReferenceEquals(worldEntryAttempt, stage.Attempt) &&
                ReferenceEquals(NativeCampaignBootstrapCoordinator
                    .PublishedReleasedHostWorld, stage.ReleasedWorld) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession,
                    stage.Session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt,
                    stage.Attempt);
        }

        private void RunFreshHostNativeTail(
            FreshHostWorldEntryPromotionStage stage, MethodBase callsite,
            GJTimer.VoidDelegate callback,
            GJTimer.VoidDelegate wrapper)
        {
            if (stage == null || callback == null ||
                !ReferenceEquals(freshHostWorldEntryPromotionStage, stage) ||
                !ReferenceEquals(stage.NativeTailCallback, callback) ||
                !ReferenceEquals(stage.NativeTailWrapper, wrapper) ||
                !Equals(stage.NativeTailCallsite, callsite) ||
                !IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: true, inspectNativeItem: true) ||
                !GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .WasFreshHostNativeIntroCallbackCompletedPassive(
                        stage.IntroHold) ||
                Interlocked.CompareExchange(ref stage.NativeTailState, 1, 0) != 0)
            {
                if (ReferenceEquals(freshHostWorldEntryPromotionStage, stage))
                    RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }

            NativeStartupRuntimeSchedulerContract
                .FreshHostNativeCallbackContinuation continuation =
                    NativeStartupRuntimeSchedulerContract
                        .EnterFreshHostNativeCallbackContinuation(this, stage,
                            callback, () =>
                                IsFreshHostNativeTailContinuationCurrent(stage,
                                    callsite, callback, wrapper));
            if (continuation == null)
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            try
            {
                using (continuation)
                    callback();
            }
            catch
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                throw;
            }

            if (continuation.WasInvalidated)
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }

            Volatile.Write(ref stage.NativeTailState, 2);
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: true, inspectNativeItem: true) ||
                !ReferenceEquals(stage.NativeTailCallback, callback) ||
                !ReferenceEquals(stage.NativeTailWrapper, wrapper) ||
                !Equals(stage.NativeTailCallsite, callsite) ||
                transport == null ||
                !transport.TryCompleteFreshHostNativeWorldEntry(
                    stage.Session, stage.Attempt, this, stage.Cycle, stage,
                    stage.MembershipPromotion))
            {
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }

            if (ReferenceEquals(freshHostWorldEntryPromotionStage, stage))
                freshHostWorldEntryPromotionStage = null;
        }

        private bool IsFreshHostNativeTailContinuationCurrent(
            FreshHostWorldEntryPromotionStage stage, MethodBase callsite,
            GJTimer.VoidDelegate callback, GJTimer.VoidDelegate wrapper)
        {
            return stage != null && callback != null && wrapper != null &&
                Volatile.Read(ref stage.NativeTailState) == 1 &&
                ReferenceEquals(stage.NativeTailCallback, callback) &&
                ReferenceEquals(stage.NativeTailWrapper, wrapper) &&
                Equals(stage.NativeTailCallsite, callsite) &&
                IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: true, inspectNativeItem: true) &&
                GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .WasFreshHostNativeIntroCallbackCompletedPassive(
                        stage.IntroHold) &&
                stage.MembershipPromotion?.IsCurrentPassive(stage) == true;
        }

        partial void CancelFreshNativeWorldEntryAfterIntroFailureCore(
            object exactIntroHold, ref bool cancelled)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null || !ReferenceEquals(stage.IntroHold,
                    exactIntroHold))
                return;
            RetireFreshHostWorldEntryPromotionStage(stage);
            cancelled = true;
        }

        partial void RetireFreshHostWorldEntryStageForCycleResetCore()
        {
            RetireFreshHostWorldEntryPromotionStage(
                freshHostWorldEntryPromotionStage);
        }

        partial void IsFreshHostWorldEntryStageCurrentForIntroRelease(
            object cycle, bool freshHostStageRequired, ref bool current)
        {
            FreshHostWorldEntryPromotionStage stage =
                freshHostWorldEntryPromotionStage;
            if (stage == null)
            {
                current = !freshHostStageRequired;
                return;
            }
            if (!ReferenceEquals(stage.Cycle, cycle))
            {
                current = false;
                return;
            }
            if (!ReferenceEquals(stage.BarrierCallback, pendingIntroCallback) ||
                !IsFreshHostWorldEntryStageCurrent(stage,
                    requireCompletedIntro: false, inspectNativeItem: false,
                    allowFadeCompleted: true))
            {
                current = false;
                RetireFreshHostWorldEntryPromotionStage(stage);
                return;
            }
            current = true;
        }

        private void RetireFreshHostWorldEntryPromotionStage(
            FreshHostWorldEntryPromotionStage expectedStage)
        {
            if (expectedStage == null ||
                !ReferenceEquals(freshHostWorldEntryPromotionStage,
                    expectedStage))
                return;
            freshHostWorldEntryPromotionStage = null;
            GraveyardKeeperCoop.Patches.IntroSyncPatch
                .RetireFreshHostNativeIntroHold(expectedStage.IntroHold);
            if (expectedStage.MembershipPromotion != null &&
                expectedStage.Session != null)
                expectedStage.Transport?.TryCancelFreshHostNativeWorldEntry(
                    expectedStage.MembershipPromotion, expectedStage);
        }
    }
}
