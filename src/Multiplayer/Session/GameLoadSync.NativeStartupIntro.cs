using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        private sealed class NativeStartupIntroRegistration
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly object Cycle;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly Action Callback;
            internal readonly object Enrollment;
            internal readonly object IntroHold;
            internal readonly Action NativeIntroCallback;
            private int consumptionState;
            private int retired;

            internal NativeStartupIntroRegistration(JoinerProfileManager owner,
                object receipt, object cycle, WorldEntryLoadAttempt attempt,
                Action callback, object enrollment, object introHold,
                Action nativeIntroCallback)
            {
                Owner = owner;
                Receipt = receipt;
                Cycle = cycle;
                Attempt = attempt;
                Callback = callback;
                Enrollment = enrollment;
                IntroHold = introHold;
                NativeIntroCallback = nativeIntroCallback;
            }

            internal bool IsCurrent(GameLoadSync loadSync) =>
                IsCurrentAfterCallbacks(loadSync);

            private bool IsCurrentAfterCallbacks(GameLoadSync loadSync)
            {
                if (Volatile.Read(ref retired) != 0 || Owner == null ||
                    Callback == null || Enrollment == null ||
                    !Owner.IsCurrentNativeStartupIntroBinding(Receipt,
                        loadSync, Cycle, Attempt) ||
                    !ActiveCampaignEnrollmentCoordinator.IsCurrent(Enrollment,
                        Owner, Receipt))
                    return false;

                // Both validations above can cross Steam/session callbacks.
                // Close over the original registration after those callbacks
                // so a reentrant successor cannot inherit the old Intro.
                return Volatile.Read(ref retired) == 0 &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    loadSync.IsCurrentWorldEntryCycle(Cycle) &&
                    loadSync.OwnsNativeWorldEntryCycle(Cycle, Attempt) &&
                    ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                        Enrollment, Owner, Receipt,
                        allowCompletedReceipt: false) &&
                    (IntroHold == null ||
                     GraveyardKeeperCoop.Patches.IntroSyncPatch
                        .IsCurrentOwnedNativeIntroHold(IntroHold, Owner,
                            Receipt, loadSync, Cycle, Attempt,
                            NativeIntroCallback)) &&
                    (loadSync.nativeStartupIntroRegistration == null ||
                     ReferenceEquals(loadSync.nativeStartupIntroRegistration,
                         this));
            }

            internal bool TryBeginConsumption() =>
                Volatile.Read(ref retired) == 0 &&
                Interlocked.CompareExchange(ref consumptionState, 1, 0) == 0;

            internal void Retire() => Interlocked.Exchange(ref retired, 1);

            internal void FinishConsumption(bool accepted)
            {
                Interlocked.CompareExchange(ref consumptionState,
                    accepted ? 2 : 3, 1);
            }

            internal bool WasSuccessfullyConsumed =>
                Volatile.Read(ref consumptionState) == 2;

            internal bool IsBeingConsumed =>
                Volatile.Read(ref consumptionState) == 1;

            internal bool IsRetired => Volatile.Read(ref retired) != 0;
        }

        private sealed class TypedNativeWorldEntryPromotionStage
        {
            internal readonly NativeStartupIntroRegistration Registration;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly object Cycle;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object IntroHold;
            internal readonly Action NativeIntroCallback;
            internal readonly Action ReleaseCallback;
            internal WorldPresentationMembership.TypedWorldEntryPromotion
                MembershipPromotion;
            internal bool IntroReleaseAccepted;

            internal TypedNativeWorldEntryPromotionStage(
                NativeStartupIntroRegistration registration,
                ActorOperationSessionBinding session, object cycle,
                WorldEntryLoadAttempt attempt)
            {
                Registration = registration;
                Session = session;
                Cycle = cycle;
                Attempt = attempt;
                IntroHold = registration.IntroHold;
                NativeIntroCallback = registration.NativeIntroCallback;
                ReleaseCallback = registration.Callback;
            }
        }

        private sealed class NativeStartupEnrollmentBinding
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal object Cycle;
            internal WorldEntryLoadAttempt Attempt;
            internal readonly object Enrollment;

            internal NativeStartupEnrollmentBinding(JoinerProfileManager owner,
                object receipt, object cycle, WorldEntryLoadAttempt attempt,
                object enrollment)
            {
                Owner = owner;
                Receipt = receipt;
                Cycle = cycle;
                Attempt = attempt;
                Enrollment = enrollment;
            }

            internal bool IsCurrent(GameLoadSync loadSync,
                object expectedCycle)
            {
                object observedCycle = Cycle;
                WorldEntryLoadAttempt observedAttempt = Attempt;
                if (!ReferenceEquals(observedCycle, expectedCycle) ||
                    !ActiveCampaignEnrollmentCoordinator.IsCurrentForAttempt(
                        Enrollment, Owner, Receipt, loadSync, observedCycle,
                        observedAttempt))
                    return false;

                // The coordinator check may re-enter world-entry setup.
                return ReferenceEquals(Cycle, observedCycle) &&
                    ReferenceEquals(Attempt, observedAttempt) &&
                    ReferenceEquals(loadSync.activeNativeStartupEnrollment,
                        this) &&
                    loadSync.IsCurrentWorldEntryCycle(observedCycle) &&
                    loadSync.OwnsNativeWorldEntryCycle(observedCycle,
                        observedAttempt);
            }

            internal void AdoptPair(object expectedCycle, object nextCycle,
                WorldEntryLoadAttempt nextAttempt)
            {
                Cycle = nextCycle;
                Attempt = nextAttempt;
            }
        }

        private NativeStartupIntroRegistration nativeStartupIntroRegistration;
        private NativeStartupEnrollmentBinding activeNativeStartupEnrollment;
        private TypedNativeWorldEntryPromotionStage
            typedNativeWorldEntryPromotionStage;

        partial void TryStageExistingTypedWorldEntryForCompletedBarrier(
            object cycle, ref bool hasTypedRegistration, ref bool prepared)
        {
            hasTypedRegistration = nativeStartupIntroRegistration != null;
            if (hasTypedRegistration)
                prepared = TryStageTypedNativeWorldEntryForCompletedBarrier(cycle);
        }

        /// <summary>
        /// Registers the exact held native Intro against the original load
        /// cycle. Each logger and readiness callback is a re-entry boundary;
        /// an old callback exits without touching a successor's pending state.
        /// </summary>
        internal bool NotifyReadyForNativeStartupIntro(
            JoinerProfileManager owner, object receipt, object cycle,
            WorldEntryLoadAttempt attempt, Action callback) =>
            NotifyReadyForNativeStartupIntro(owner, receipt, cycle, attempt,
                callback, null, null, out _);

        internal bool NotifyReadyForNativeStartupIntro(
            JoinerProfileManager owner, object receipt, object cycle,
            WorldEntryLoadAttempt attempt, Action callback,
            out bool synchronouslyConsumed)
            => NotifyReadyForNativeStartupIntro(owner, receipt, cycle,
                attempt, callback, null, null, out synchronouslyConsumed);

        internal bool NotifyReadyForNativeStartupIntro(
            JoinerProfileManager owner, object receipt, object cycle,
            WorldEntryLoadAttempt attempt, Action callback,
            object introHold, Action nativeIntroCallback) =>
            NotifyReadyForNativeStartupIntro(owner, receipt, cycle, attempt,
                callback, introHold, nativeIntroCallback, out _);

        internal bool NotifyReadyForNativeStartupIntro(
            JoinerProfileManager owner, object receipt, object cycle,
            WorldEntryLoadAttempt attempt, Action callback,
            object introHold, Action nativeIntroCallback,
            out bool synchronouslyConsumed)
        {
            synchronouslyConsumed = false;
            if (callback == null || owner == null ||
                (introHold == null) != (nativeIntroCallback == null) ||
                !owner.IsCurrentNativeStartupIntroBinding(receipt, this,
                    cycle, attempt))
                return false;

            if (worldEntryFailed || !OwnsNativeWorldEntryCycle(cycle, attempt))
                return false;

            if (!ActiveCampaignEnrollmentCoordinator.TryRegisterOwnInstall(
                    owner, receipt, out object enrollment))
                return false;

            var registration = new NativeStartupIntroRegistration(owner,
                receipt, cycle, attempt, callback, enrollment, introHold,
                nativeIntroCallback);
            if (isWaitingForSync && introBlocked)
            {
                NativeStartupIntroRegistration existing =
                    nativeStartupIntroRegistration;
                return existing != null && existing.IsCurrent(this) &&
                    ReferenceEquals(existing.Owner, owner) &&
                    ReferenceEquals(existing.Receipt, receipt) &&
                    ReferenceEquals(existing.Cycle, cycle) &&
                    ReferenceEquals(existing.Attempt, attempt) &&
                    ReferenceEquals(existing.Callback, callback) &&
                    ReferenceEquals(existing.IntroHold, introHold) &&
                    ReferenceEquals(existing.NativeIntroCallback,
                        nativeIntroCallback) &&
                    ReferenceEquals(pendingIntroCallback, callback);
            }
            if (!registration.IsCurrent(this) ||
                !OwnsNativeWorldEntryCycle(cycle, attempt))
            {
                registration.Retire();
                return false;
            }
            activeNativeStartupEnrollment =
                new NativeStartupEnrollmentBinding(owner, receipt, cycle,
                    attempt, enrollment);

            CoopMod.Logger.LogInfo(
                "[GameLoadSync] Native startup Intro registration entered.");
            if (!registration.IsCurrent(this) ||
                !OwnsNativeWorldEntryCycle(cycle, attempt))
            {
                registration.Retire();
                return false;
            }

            // A player joining a new game loads the host's fresh world through the
            // native load path, which clears need_show_first_intro. That world is
            // still in its first intro: the intro formation, follow positioning and
            // intro dialogue rules must apply to this player too.
            isInIntroPhase = Intro.need_show_first_intro || attempt?.IsNewGame == true;
            // That load path also skips the intro video itself; play it for this
            // joiner as presentation once the startup below has finished.
            var joinerLobby = GraveyardKeeperCoop.Network.SteamLobbyManager.Instance;
            if (attempt?.IsNewGame == true && !Intro.need_show_first_intro &&
                joinerLobby != null && joinerLobby.IsInLobby && !joinerLobby.IsHost)
                GraveyardKeeperCoop.Patches.IntroSyncPatch.QueueJoinerIntroPresentation();

            if (!isWaitingForSync)
            {
                CoopMod.Logger.LogInfo(
                    "[GameLoadSync] Native startup Intro sync is already complete.");
                if (!registration.IsCurrent(this) ||
                    !OwnsNativeWorldEntryCycle(cycle, attempt))
                {
                    registration.Retire();
                    return false;
                }
                if (!registration.TryBeginConsumption()) return false;
                try
                {
                    if (!InvokeNativeStartupIntroRegistration(registration))
                    {
                        registration.FinishConsumption(false);
                        registration.Retire();
                        return false;
                    }
                }
                catch
                {
                    registration.FinishConsumption(false);
                    throw;
                }
                bool accepted = IsSuccessfulNativeIntroConsumption(registration);
                registration.FinishConsumption(accepted);
                registration.Retire();
                synchronouslyConsumed = accepted;
                return accepted;
            }

            CoopMod.Logger.LogInfo(
                "[GameLoadSync] Native startup player reached the Intro barrier.");
            if (!registration.IsCurrent(this) ||
                !OwnsNativeWorldEntryCycle(cycle, attempt) ||
                !isWaitingForSync || introBlocked)
            {
                registration.Retire();
                return false;
            }

            // Publish the complete registration before notifying peers. That
            // call can synchronously re-enter load setup or complete a fade.
            introBlocked = true;
            pendingIntroCallback = callback;
            nativeStartupIntroRegistration = registration;
            if (!registration.IsCurrent(this) ||
                !ReferenceEquals(nativeStartupIntroRegistration, registration) ||
                !ReferenceEquals(pendingIntroCallback, callback) || !introBlocked)
            {
                registration.Retire();
                return false;
            }

            NotifyLocalPlayerReady();
            if (registration.WasSuccessfullyConsumed &&
                IsSuccessfulNativeIntroConsumption(registration))
            {
                synchronouslyConsumed = true;
                return true;
            }
            return registration.IsCurrent(this) &&
                ReferenceEquals(nativeStartupIntroRegistration, registration) &&
                ReferenceEquals(pendingIntroCallback, callback) && introBlocked;
        }

        /// <summary>
        /// Called by the successful loading-fade path after its original cycle
        /// is revalidated. The captured callback and closed startup receipt are
        /// checked again after logging and before consuming pending state.
        /// </summary>
        internal bool ReleasePendingIntroAfterWorldEntryFade(object cycle)
        {
            if (!IsCurrentWorldEntryCycle(cycle)) return false;
            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle))
                return false;
            Action callback = pendingIntroCallback;
            if (callback == null || !introBlocked) return true;

            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            if (registration != null &&
                (!ReferenceEquals(registration.Callback, callback) ||
                 !ReferenceEquals(registration.Cycle, cycle) ||
                 !registration.IsCurrent(this)))
            {
                registration.Retire();
                return false;
            }
            if (!IsCurrentWorldEntryCycle(cycle) ||
                !ReferenceEquals(pendingIntroCallback, callback) ||
                !introBlocked ||
                !ReferenceEquals(nativeStartupIntroRegistration, registration))
                return false;

            CoopMod.Logger.LogInfo(
                "[GameLoadSync] Executing the captured pending Intro callback after fade.");
            if (!IsCurrentWorldEntryCycle(cycle) ||
                !ReferenceEquals(pendingIntroCallback, callback) || !introBlocked ||
                !ReferenceEquals(nativeStartupIntroRegistration, registration))
            {
                // The logger may synchronously replace the pending callback
                // or cycle. Dispose the exact parked receipt while preserving
                // all replacement state.
                registration?.Retire();
                registration?.Owner.RetireNativeStartupReceipt(
                    registration.Receipt);
                return false;
            }
            if (registration != null && !registration.IsCurrent(this))
            {
                registration.Retire();
                registration.Owner.RetireNativeStartupReceipt(
                    registration.Receipt);
                return false;
            }
            // IsCurrent performs callback-capable enrollment validation, so
            // repeat only the captured references after it returns.
            if (!IsCurrentWorldEntryCycle(cycle) ||
                !ReferenceEquals(pendingIntroCallback, callback) || !introBlocked ||
                !ReferenceEquals(nativeStartupIntroRegistration, registration))
            {
                // A callback may have installed a successor while this
                // release was validating the captured enrollment. Retire only
                // the old registration and its exact receipt; leave every
                // successor field untouched.
                registration?.Retire();
                registration?.Owner.RetireNativeStartupReceipt(
                    registration.Receipt);
                return false;
            }

            if (registration != null && !registration.TryBeginConsumption())
                return false;

            pendingIntroCallback = null;
            introBlocked = false;
            if (ReferenceEquals(nativeStartupIntroRegistration, registration))
                nativeStartupIntroRegistration = null;
            GraveyardKeeperCoop.Patches.IntroSyncPatch.ArmLoadedWorldOpeningFadeHold();
            try
            {
                if (registration == null)
                    callback();
                else if (!InvokeNativeStartupIntroRegistration(registration))
                {
                    registration.FinishConsumption(false);
                    registration.Retire();
                    return false;
                }
            }
            catch
            {
                registration?.FinishConsumption(false);
                registration?.Retire();
                throw;
            }
            bool accepted = registration == null
                ? IsCurrentWorldEntryCycle(cycle)
                : IsSuccessfulNativeIntroConsumption(registration);
            registration?.FinishConsumption(accepted);
            registration?.Retire();
            TypedNativeWorldEntryPromotionStage stagedPromotion =
                typedNativeWorldEntryPromotionStage;
            if (accepted && registration != null && stagedPromotion != null &&
                ReferenceEquals(stagedPromotion.Registration, registration))
                stagedPromotion.IntroReleaseAccepted = true;
            return accepted;
        }

        private static bool InvokeNativeStartupIntroRegistration(
            NativeStartupIntroRegistration registration)
        {
            if (registration == null || registration.Callback == null ||
                registration.Owner == null || registration.Receipt == null)
                return false;
            if (registration.IntroHold != null)
            {
                registration.Callback();
                return true;
            }

            MethodBase scopeMethod = registration.Owner
                .NativeStartupScopeMethod(registration.Receipt);
            return scopeMethod != null && NativeStartupRuntimeCoordinator
                .InvokeOwned(registration.Owner, registration.Receipt,
                    scopeMethod, registration.Callback, once: false,
                    onceGate: null, completeTail: false);
        }

        /// <summary>
        /// The loading-fade path calls this before releasing ordinary world
        /// time/input. For a typed route it requires the exact local own-install
        /// enrollment retained by this cycle; it does not certify a full
        /// campaign census or a checkpoint cut.
        /// </summary>
        internal bool IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(
            object cycle)
        {
            if (!IsCurrentWorldEntryCycle(cycle)) return false;
            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            if (registration != null)
            {
                if (!ReferenceEquals(registration.Cycle, cycle) ||
                    !registration.IsCurrent(this)) return false;
                return IsCurrentWorldEntryCycle(cycle) &&
                    ReferenceEquals(nativeStartupIntroRegistration,
                        registration) &&
                    ReferenceEquals(registration.Cycle, cycle);
            }

            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            if (enrollment != null &&
                ReferenceEquals(enrollment.Cycle, cycle))
            {
                if (!enrollment.IsCurrent(this, cycle)) return false;
                return IsCurrentWorldEntryCycle(cycle) &&
                    ReferenceEquals(activeNativeStartupEnrollment,
                        enrollment) &&
                    ReferenceEquals(enrollment.Cycle, cycle);
            }

            return !LocalHostNativeReadCoordinator
                .IsTypedCheckpointRequiredForExactSave(MainGame.me?.save);
        }

        internal bool HasNativeStartupEnrollmentForCycle(object cycle)
        {
            if (cycle == null) return false;
            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            if (registration != null)
                return ReferenceEquals(registration.Cycle, cycle);

            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            return enrollment != null &&
                ReferenceEquals(enrollment.Cycle, cycle);
        }

        internal void RetireNativeStartupEnrollmentBinding(
            object exactEnrollment)
        {
            if (exactEnrollment == null) return;

            if (typedNativeWorldEntryPromotionStage != null &&
                ReferenceEquals(typedNativeWorldEntryPromotionStage
                    .Registration.Enrollment, exactEnrollment))
                RetireTypedNativeWorldEntryPromotionStage();

            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            if (registration != null &&
                ReferenceEquals(registration.Enrollment, exactEnrollment))
            {
                registration.Retire();
                if (ReferenceEquals(nativeStartupIntroRegistration,
                        registration))
                    nativeStartupIntroRegistration = null;
                if (ReferenceEquals(pendingIntroCallback,
                        registration.Callback))
                {
                    pendingIntroCallback = null;
                    introBlocked = false;
                }
                registration.Owner.RetireNativeStartupReceipt(
                    registration.Receipt);
            }

            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            if (enrollment != null &&
                ReferenceEquals(enrollment.Enrollment, exactEnrollment))
            {
                activeNativeStartupEnrollment = null;
                enrollment.Owner.RetireNativeStartupReceipt(
                    enrollment.Receipt);
            }
        }

        internal void RetireNativeStartupEnrollmentForLifecycleTeardown()
        {
            RetireFreshHostWorldEntryStageForCycleReset();
            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            if (registration != null)
                ActiveCampaignEnrollmentCoordinator.RetireExactEnrollment(
                    registration.Enrollment);
            if (enrollment != null && (registration == null ||
                    !ReferenceEquals(registration.Enrollment,
                        enrollment.Enrollment)))
                ActiveCampaignEnrollmentCoordinator.RetireExactEnrollment(
                    enrollment.Enrollment);

            if (registration != null)
                RetireNativeStartupEnrollmentBinding(registration.Enrollment);
            if (enrollment != null)
                RetireNativeStartupEnrollmentBinding(enrollment.Enrollment);
        }

        private bool TryGetNativeStartupEnrollmentControlTarget(
            out BaseCharacterComponent controlTarget)
        {
            controlTarget = null;
            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            if (registration != null)
                return ActiveCampaignEnrollmentCoordinator
                    .TryGetCurrentControlTarget(registration.Enrollment,
                        registration.Owner, registration.Receipt,
                        allowCompletedReceipt: false, out controlTarget);

            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            return enrollment != null &&
                ActiveCampaignEnrollmentCoordinator.TryGetCurrentControlTarget(
                    enrollment.Enrollment, enrollment.Owner,
                    enrollment.Receipt, allowCompletedReceipt: true,
                    out controlTarget);
        }

        /// <summary>
        /// A successful same-world late-join pair gets a new short cycle. The
        /// old held Intro stays retired; only the independent enrollment row
        /// may be rebound after exact new-roster validation.
        /// </summary>
        internal bool TryCarryNativeStartupEnrollmentToPreparedPair(
            object previousCycle, object nextCycle,
            WorldEntryLoadAttempt nextAttempt)
        {
            NativeStartupEnrollmentBinding enrollment =
                activeNativeStartupEnrollment;
            if (enrollment == null || previousCycle == null || nextCycle == null ||
                ReferenceEquals(previousCycle, nextCycle) ||
                !ReferenceEquals(enrollment.Cycle, previousCycle) ||
                nextAttempt == null || nextAttempt.IsNewGame ||
                !IsCurrentWorldEntryCycle(nextCycle) ||
                !ActiveCampaignEnrollmentCoordinator.IsCurrentForAttempt(
                    enrollment.Enrollment, enrollment.Owner,
                    enrollment.Receipt, this, nextCycle, nextAttempt))
                return false;

            // The coordinator crossed session callbacks. Do not let a
            // reentrant pair reset receive this enrollment.
            if (!ReferenceEquals(activeNativeStartupEnrollment, enrollment) ||
                !ReferenceEquals(CurrentWorldEntryCycle, nextCycle) ||
                !ReferenceEquals(CurrentWorldEntryAttempt, nextAttempt) ||
                !OwnsNativeWorldEntryCycle(nextCycle, nextAttempt))
                return false;

            enrollment.AdoptPair(previousCycle, nextCycle, nextAttempt);
            return ReferenceEquals(activeNativeStartupEnrollment, enrollment) &&
                ReferenceEquals(CurrentWorldEntryCycle, nextCycle) &&
                ReferenceEquals(CurrentWorldEntryAttempt, nextAttempt) &&
                OwnsNativeWorldEntryCycle(nextCycle, nextAttempt);
        }

        /// <summary>
        /// The legacy pair-reset partial calls this helper so its linked test
        /// boundary has the same registration-retirement surface.
        /// </summary>
        internal void RetireNativeStartupIntroRegistrationForCycleReset()
        {
            RetireFreshHostWorldEntryStageForCycleReset();
            RetireTypedNativeWorldEntryPromotionStage();
            nativeStartupIntroRegistration?.Retire();
            nativeStartupIntroRegistration = null;
        }

        /// <summary>
        /// Production typed release path. It pins the exact time engine,
        /// player object, and control receiver before enrollment validation;
        /// callbacks cannot make a replacement receiver inherit this release.
        /// </summary>
        internal bool TryResumeEnrolledWorldEntry(object cycle)
        {
            EnvironmentEngine engine = EnvironmentEngine.me;
            MainGame game = MainGame.me;
            var player = game?.player;
            var playerCharacter = game?.player_char;
            bool gameStarted = MainGame.game_started;

            if (!HasNativeStartupEnrollmentForCycle(cycle) ||
                !TryGetNativeStartupEnrollmentControlTarget(
                    out BaseCharacterComponent controlTarget) ||
                !ReferenceEquals(playerCharacter, controlTarget) ||
                !IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle) ||
                !ReferenceEquals(EnvironmentEngine.me, engine) ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game?.player, player) ||
                !ReferenceEquals(game?.player_char, playerCharacter))
                return false;

            try
            {
                if (engine != null)
                {
                    engine.EnableTime(true);
                    CoopMod.Logger.LogInfo(
                        "[GameLoadSync] Game time resumed");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[GameLoadSync] Could not resume game time: {ex.Message}");
            }

            // EnableTime and logging may synchronously retire the enrollment
            // while leaving the world-entry cycle unchanged.
            if (!IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle) ||
                !ReferenceEquals(EnvironmentEngine.me, engine) ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game?.player, player) ||
                !ReferenceEquals(game?.player_char, playerCharacter))
                return false;

            if (gameStarted && playerCharacter != null && player != null)
            {
                controlTarget.control_enabled = true;
                CoopMod.Logger.LogInfo(
                    "[GameLoadSync] Player control re-enabled");
            }
            else
            {
                CoopMod.Logger.LogInfo(
                    "[GameLoadSync] Skipping player control re-enable (game not started or player not spawned)");
            }

            return IsNativeStartupEnrollmentCurrentBeforeWorldEntryRelease(cycle) &&
                ReferenceEquals(EnvironmentEngine.me, engine) &&
                ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game?.player, player) &&
                ReferenceEquals(game?.player_char, playerCharacter);
        }

        private bool IsSuccessfulNativeIntroConsumption(
            NativeStartupIntroRegistration registration)
        {
            if (registration == null ||
                !IsCurrentWorldEntryCycle(registration.Cycle) ||
                !OwnsNativeWorldEntryCycle(registration.Cycle,
                    registration.Attempt) ||
                pendingIntroCallback != null || introBlocked ||
                nativeStartupIntroRegistration != null ||
                !ActiveCampaignEnrollmentCoordinator.IsCurrent(
                    registration.Enrollment, registration.Owner,
                    registration.Receipt) ||
                !(registration.Owner.IsCurrentNativeStartupIntroBinding(
                      registration.Receipt, this, registration.Cycle,
                      registration.Attempt) ||
                  registration.Owner.IsCompletedNativeStartupReceipt(
                      registration.Receipt)))
                return false;

            // The enrollment and receipt checks may re-enter pair teardown.
            bool successfulConsumption =
                registration.WasSuccessfullyConsumed;
            return (registration.IsBeingConsumed || successfulConsumption) &&
                (successfulConsumption || !registration.IsRetired) &&
                ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                    registration.Enrollment, registration.Owner,
                    registration.Receipt, allowCompletedReceipt: true) &&
                IsCurrentWorldEntryCycle(registration.Cycle) &&
                OwnsNativeWorldEntryCycle(registration.Cycle,
                    registration.Attempt) &&
                pendingIntroCallback == null && !introBlocked &&
                nativeStartupIntroRegistration == null &&
                (successfulConsumption ||
                 !registration.IsRetired);
        }

        private bool HasCompletedNativeReadyPreparedBarrier(
            object cycle)
        {
            if (!IsCurrentWorldEntryCycle(cycle) || !isWaitingForSync ||
                worldEntryFailed || !worldEntryFinishStarted ||
                !localPlayerReady || !localWorldEntryPrepared ||
                expectedPlayerCount < 1 ||
                GetReadyCount() != expectedPlayerCount)
                return false;

            ActorOperationSessionBinding session =
                SteamP2PManager.Instance?.WorldEntryAdmissionSession;
            if (session?.Role == ActorOperationSessionRole.Host)
                return worldEntryPrepareSent && worldEntryReleaseSent &&
                    preparedPlayers.Count + 1 == expectedPlayerCount;

            // A client reaches this point only after the production Release
            // barrier handler accepted the host's release.
            return session?.Role == ActorOperationSessionRole.Client &&
                worldEntryPrepareReceived;
        }

        /// <summary>
        /// Drives the joiner's presentation-only new-game intro. It may start only
        /// after this startup has consumed its intro registration and released
        /// its promotion stage, so raising the native intro flag cannot change
        /// any of the startup's own checks.
        /// </summary>
        internal void TickJoinerIntroPresentation() =>
            GraveyardKeeperCoop.Patches.IntroSyncPatch.TickJoinerIntroPresentation(
                nativeStartupIntroRegistration == null &&
                typedNativeWorldEntryPromotionStage == null && !introBlocked);

        /// <summary>
        /// Typed native startup stages its exact attempt while the actual
        /// Intro is still held. This is not presentation membership: the
        /// membership remains invisible until the exact native tail completes.
        /// </summary>
        internal bool TryStageTypedNativeWorldEntryForCompletedBarrier(
            object cycle)
        {
            NativeStartupIntroRegistration registration =
                nativeStartupIntroRegistration;
            bool hasIntroHold = registration != null &&
                registration.IntroHold != null &&
                registration.NativeIntroCallback != null;
            if (registration == null || typedNativeWorldEntryPromotionStage != null ||
                !HasCompletedNativeReadyPreparedBarrier(cycle) ||
                (registration.IntroHold == null) !=
                    (registration.NativeIntroCallback == null) ||
                (registration.IntroHold == null && Intro.need_show_first_intro) ||
                !ReferenceEquals(registration.Cycle, cycle) ||
                !ReferenceEquals(registration.Attempt, worldEntryAttempt) ||
                !ReferenceEquals(pendingIntroCallback, registration.Callback) ||
                !introBlocked || !registration.IsCurrent(this) ||
                (hasIntroHold && !GraveyardKeeperCoop.Patches.IntroSyncPatch
                    .IsCurrentOwnedNativeIntroHold(registration.IntroHold,
                        registration.Owner, registration.Receipt, this,
                        registration.Cycle, registration.Attempt,
                        registration.NativeIntroCallback)))
                return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt attempt = worldEntryAttempt;
            if (transport == null || session == null || attempt == null ||
                !ReferenceEquals(attempt, registration.Attempt) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt))
                return false;

            var stage = new TypedNativeWorldEntryPromotionStage(registration,
                session, cycle, attempt);
            typedNativeWorldEntryPromotionStage = stage;
            if (!IsTypedNativeWorldEntryStageCurrentForTransport(stage,
                    session, attempt, cycle, requireReleasedIntro: false,
                    invokeNativeCallbacks: true) ||
                !transport.TryStageTypedNativeWorldEntry(session, attempt,
                    this, cycle, stage,
                    out WorldPresentationMembership.TypedWorldEntryPromotion
                        membershipPromotion))
            {
                if (ReferenceEquals(typedNativeWorldEntryPromotionStage, stage))
                    typedNativeWorldEntryPromotionStage = null;
                return false;
            }

            stage.MembershipPromotion = membershipPromotion;
            if (!IsTypedNativeWorldEntryPromotionCurrentPassive(stage,
                    requireReleasedIntro: false))
            {
                transport.TryCancelTypedNativeWorldEntryPromotion(
                    membershipPromotion, stage);
                if (ReferenceEquals(typedNativeWorldEntryPromotionStage, stage))
                    typedNativeWorldEntryPromotionStage = null;
                return false;
            }
            return true;
        }

        internal bool IsTypedNativeWorldEntryStageCurrentForTransport(
            object opaqueStage,
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            object cycle,
            bool requireReleasedIntro,
            bool invokeNativeCallbacks)
        {
            if (!(opaqueStage is TypedNativeWorldEntryPromotionStage stage) ||
                !ReferenceEquals(typedNativeWorldEntryPromotionStage, stage) ||
                !ReferenceEquals(stage.Session, session) ||
                !ReferenceEquals(stage.Attempt, attempt) ||
                !ReferenceEquals(stage.Cycle, cycle) ||
                !IsTypedNativeWorldEntryPromotionCurrentPassive(stage,
                    requireReleasedIntro))
                return false;

            if (!invokeNativeCallbacks) return true;
            if (requireReleasedIntro) return false;

            NativeStartupIntroRegistration registration = stage.Registration;
            bool hasIntroHold = stage.IntroHold != null ||
                stage.NativeIntroCallback != null;
            return registration.IsCurrent(this) &&
                (hasIntroHold
                    ? GraveyardKeeperCoop.Patches.IntroSyncPatch
                        .IsCurrentOwnedNativeIntroHold(stage.IntroHold,
                            registration.Owner, registration.Receipt, this,
                            stage.Cycle, stage.Attempt,
                            stage.NativeIntroCallback)
                    : !Intro.need_show_first_intro) &&
                IsTypedNativeWorldEntryPromotionCurrentPassive(stage,
                    requireReleasedIntro: false);
        }

        private bool IsTypedNativeWorldEntryPromotionCurrentPassive(
            TypedNativeWorldEntryPromotionStage stage,
            bool requireReleasedIntro)
        {
            if (stage == null ||
                !ReferenceEquals(typedNativeWorldEntryPromotionStage, stage) ||
                !ReferenceEquals(GameLoadSync.Instance, this) ||
                !ReferenceEquals(stage.Cycle, worldEntryCycle) ||
                !ReferenceEquals(stage.Attempt, worldEntryAttempt) ||
                !ReferenceEquals(stage.Registration.Cycle, stage.Cycle) ||
                !ReferenceEquals(stage.Registration.Attempt, stage.Attempt) ||
                !ReferenceEquals(stage.Registration.Owner,
                    JoinerProfileManager.Instance) ||
                !ReferenceEquals(stage.Registration.IntroHold, stage.IntroHold) ||
                !ReferenceEquals(stage.Registration.NativeIntroCallback,
                    stage.NativeIntroCallback) ||
                !ReferenceEquals(stage.Registration.Callback,
                    stage.ReleaseCallback) ||
                !ReferenceEquals(activeNativeStartupEnrollment?.Owner,
                    stage.Registration.Owner) ||
                !ReferenceEquals(activeNativeStartupEnrollment?.Receipt,
                    stage.Registration.Receipt) ||
                !ReferenceEquals(activeNativeStartupEnrollment?.Enrollment,
                    stage.Registration.Enrollment) ||
                !ActiveCampaignEnrollmentCoordinator.IsCurrentPassive(
                    stage.Registration.Enrollment, stage.Registration.Owner,
                    stage.Registration.Receipt,
                    allowCompletedReceipt: requireReleasedIntro) ||
                !ReferenceEquals(stage.Session,
                    SteamP2PManager.Instance?.WorldEntryAdmissionSession) ||
                !ReferenceEquals(stage.Attempt,
                    SteamP2PManager.Instance?.ActiveWorldEntryAttempt) ||
                worldEntryFailed || !worldEntryFinishStarted ||
                (!stage.IntroReleaseAccepted &&
                 !HasCompletedNativeReadyPreparedBarrier(stage.Cycle)))
                return false;

            if (requireReleasedIntro)
            {
                return stage.IntroReleaseAccepted &&
                    stage.Registration.WasSuccessfullyConsumed &&
                    stage.Registration.IsRetired &&
                    nativeStartupIntroRegistration == null &&
                    pendingIntroCallback == null && !introBlocked &&
                    MainGame.game_started &&
                    stage.Registration.Owner
                        .IsNativeStartupReceiptPhasePassive(
                            stage.Registration.Receipt, completed: true) &&
                    (stage.IntroHold == null && stage.NativeIntroCallback == null
                        ? !Intro.need_show_first_intro
                        : GraveyardKeeperCoop.Patches.IntroSyncPatch
                            .WasExactOwnedNativeIntroHoldReleased(stage.IntroHold,
                                stage.Registration.Owner,
                                stage.Registration.Receipt, this, stage.Cycle,
                                stage.Attempt, stage.NativeIntroCallback));
            }

            return !stage.IntroReleaseAccepted &&
                !stage.Registration.IsRetired &&
                !stage.Registration.WasSuccessfullyConsumed &&
                !stage.Registration.IsBeingConsumed &&
                ReferenceEquals(nativeStartupIntroRegistration,
                    stage.Registration) &&
                ReferenceEquals(pendingIntroCallback, stage.ReleaseCallback) &&
                introBlocked && !MainGame.game_started &&
                stage.Registration.Owner
                    .IsNativeStartupReceiptPhasePassive(
                        stage.Registration.Receipt, completed: false) &&
                (stage.IntroHold == null && stage.NativeIntroCallback == null
                    ? !Intro.need_show_first_intro
                    : GraveyardKeeperCoop.Patches.IntroSyncPatch
                        .IsPendingOwnedNativeIntroHoldPassive(stage.IntroHold,
                            stage.NativeIntroCallback));
        }

        /// <summary>
        /// Called only after the exact wrapped native tail returns and marks
        /// its receipt TailCompleted. Membership commit and host publication
        /// are therefore downstream of the real Intro callback and tail.
        /// </summary>
        internal bool CompleteTypedNativeWorldEntryAfterTail(
            JoinerProfileManager owner, object receipt)
        {
            TypedNativeWorldEntryPromotionStage stage =
                typedNativeWorldEntryPromotionStage;
            if (stage == null) return true;
            if (owner == null || !ReferenceEquals(stage.Registration.Owner, owner) ||
                !ReferenceEquals(stage.Registration.Receipt, receipt) ||
                !owner.IsCompletingNativeStartupReceipt(receipt))
                return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || stage.Session == null ||
                stage.MembershipPromotion == null ||
                !IsTypedNativeWorldEntryPromotionCurrentPassive(stage,
                    requireReleasedIntro: true) ||
                !transport.TryCompleteTypedNativeWorldEntry(stage.Session,
                    stage.Attempt, this, stage.Cycle, stage,
                    stage.MembershipPromotion))
                return false;

            if (!ReferenceEquals(typedNativeWorldEntryPromotionStage, stage))
                return false;
            typedNativeWorldEntryPromotionStage = null;
            return true;
        }

        private void RetireTypedNativeWorldEntryPromotionStage()
        {
            TypedNativeWorldEntryPromotionStage stage =
                typedNativeWorldEntryPromotionStage;
            typedNativeWorldEntryPromotionStage = null;
            if (stage?.MembershipPromotion != null && stage.Session != null)
                SteamP2PManager.Instance?.TryCancelTypedNativeWorldEntryPromotion(
                    stage.MembershipPromotion, stage);
        }
    }
}
