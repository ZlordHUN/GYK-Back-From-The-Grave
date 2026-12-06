using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using System.Reflection;
using System;
using System.Threading;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches the intro animation to synchronize game start between multiplayer players.
    /// This prevents the intro cutscene from STARTING until all players are loaded.
    /// Players stay on loading screen until sync is complete, then intro plays for everyone.
    /// 
    /// The remote player is teleported alongside the local player via TeleportToGDPoint patch
    /// when the "in the dark" scene starts - no need to freeze/sync walking.
    /// </summary>
    [HarmonyPatch]
    public partial class IntroSyncPatch
    {
        private sealed class NativeIntroHold
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly GameLoadSync LoadSync;
            internal readonly object WorldEntryCycle;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly Action Callback;
            internal readonly MethodInfo NativeCallback;
            internal readonly bool NoWords;
            internal readonly bool StopPlaylist;
            internal bool ReleaseStarted { get; private set; }

            internal NativeIntroHold(JoinerProfileManager owner, object receipt,
                GameLoadSync loadSync, object worldEntryCycle,
                WorldEntryLoadAttempt attempt, Action callback,
                MethodInfo nativeCallback, bool noWords, bool stopPlaylist)
            {
                Owner = owner;
                Receipt = receipt;
                LoadSync = loadSync;
                WorldEntryCycle = worldEntryCycle;
                Attempt = attempt;
                Callback = callback;
                NativeCallback = nativeCallback;
                NoWords = noWords;
                StopPlaylist = stopPlaylist;
            }

            internal bool IsCurrent() =>
                Owner.IsCurrentNativeStartupIntroBinding(Receipt, LoadSync,
                    WorldEntryCycle, Attempt) &&
                NativeStartupRuntimeSchedulerContract.TryGetOwnedIntroCallback(
                    Callback, out JoinerProfileManager owner, out object receipt,
                    out MethodInfo nativeCallback) &&
                ReferenceEquals(owner, Owner) && ReferenceEquals(receipt, Receipt) &&
                ReferenceEquals(nativeCallback, NativeCallback);

            internal void MarkReleaseStarted() => ReleaseStarted = true;
        }

        /// <summary>
        /// Retains the actual untyped Intro continuation only for the exact
        /// published fresh-bootstrap host cycle. This carries no character or
        /// campaign authority; GameLoadSync binds it to the released owner and
        /// successful local install before staging presentation membership.
        /// </summary>
        private sealed class FreshHostNativeIntroHold
        {
            internal readonly GameLoadSync LoadSync;
            internal readonly object Cycle;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly Action Callback;
            internal readonly long Generation;
            private int releaseStarted;
            private int callbackState;
            private int retired;

            internal FreshHostNativeIntroHold(GameLoadSync loadSync,
                object cycle, WorldEntryLoadAttempt attempt, Action callback,
                long generation)
            {
                LoadSync = loadSync;
                Cycle = cycle;
                Attempt = attempt;
                Callback = callback;
                Generation = generation;
            }

            internal bool IsPendingPassive() =>
                Volatile.Read(ref retired) == 0 &&
                Volatile.Read(ref releaseStarted) == 0 &&
                ReferenceEquals(pendingFreshHostNativeIntro, this) &&
                ReferenceEquals(pendingIntroCallback, Callback) &&
                introDelayed && pendingIntroGeneration == Generation;

            internal bool IsReleasedPassive() =>
                Volatile.Read(ref retired) == 0 &&
                Volatile.Read(ref releaseStarted) == 1 &&
                ReferenceEquals(pendingFreshHostNativeIntro, this) &&
                pendingIntroCallback == null && !introDelayed &&
                pendingIntroGeneration == Generation;

            internal bool TryBeginRelease() =>
                IsPendingPassive() &&
                Interlocked.CompareExchange(ref releaseStarted, 1, 0) == 0;

            internal bool TryBeginNativeCallback() =>
                IsReleasedPassive() &&
                Interlocked.CompareExchange(ref callbackState, 1, 0) == 0 &&
                IsReleasedPassive();

            internal bool MarkNativeCallbackCompleted() =>
                Interlocked.CompareExchange(ref callbackState, 2, 1) == 1;

            internal void MarkNativeCallbackFailed() =>
                Interlocked.CompareExchange(ref callbackState, 3, 1);

            internal bool WasNativeCallbackCompletedPassive() =>
                IsReleasedPassive() && Volatile.Read(ref callbackState) == 2;

            internal bool IsNativeCallbackInProgressPassive() =>
                IsReleasedPassive() && Volatile.Read(ref callbackState) == 1;

            internal void Retire() => Interlocked.Exchange(ref retired, 1);
        }

        // Store the pending intro callback when we need to delay
        private static Action pendingIntroCallback;
        private static bool pendingNoWords;
        private static bool pendingStopAllPlaylist;
        private static bool introDelayed;
        private static bool newGameIntroActive;
        private static bool introDisabledHud;
        private static NativeIntroHold pendingNativeIntro;
        private static FreshHostNativeIntroHold pendingFreshHostNativeIntro;
        [ThreadStatic]
        private static NativeIntroHold forwardingNativeIntro;
        private static long pendingIntroGeneration;
        
        // Re-entry guard to prevent infinite recursion when we call Intro.ShowIntro ourselves
        private static bool isCallingOriginal;
        
        /// <summary>
        /// Prefix patch on Intro.ShowIntro - this is where we sync both players
        /// When ShowIntro is called, it means the player has finished loading and is ready to see the intro
        /// </summary>
        [HarmonyPatch(typeof(Intro), "ShowIntro")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Normal)]
        public static bool ShowIntro_Prefix(Action on_finished, bool no_words, bool stop_all_playlist)
        {
            // The native startup callback has a closed manager-issued
            // receipt. Keep its hold/release path separate from the legacy
            // unowned Intro synchronization state, which cannot carry that
            // receipt across a deferred callback.
            if (NativeStartupRuntimeSchedulerContract.TryGetOwnedIntroCallback(
                    on_finished, out JoinerProfileManager startupOwner,
                    out object startupReceipt, out MethodInfo nativeCallback))
            {
                if (forwardingNativeIntro != null &&
                    ReferenceEquals(forwardingNativeIntro.Callback, on_finished) &&
                    ReferenceEquals(forwardingNativeIntro.Owner, startupOwner) &&
                    ReferenceEquals(forwardingNativeIntro.Receipt, startupReceipt))
                    return true;
                return HandleOwnedNativeIntro(on_finished, no_words,
                    stop_all_playlist, startupOwner, startupReceipt,
                    nativeCallback);
            }

            // This recursion guard belongs only to the legacy wrapper below.
            // Owned typed callbacks are checked above even during a nested call.
            if (isCallingOriginal)
                return true;
            
            CoopMod.Logger.LogInfo("[IntroSyncPatch] ShowIntro_Prefix called!");
            
            // Check if we're in a multiplayer session
            bool isInLobby = SteamLobbyManager.Instance?.IsInLobby == true;
            CoopMod.Logger.LogInfo($"[IntroSyncPatch] IsInLobby: {isInLobby}");

            if (isInLobby && Intro.need_show_first_intro)
                newGameIntroActive = true;
            
            if (!isInLobby)
            {
                // Not in multiplayer, allow normal flow
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Not in lobby, allowing normal intro");
                return true;
            }
            
            // Check if GameLoadSync exists
            if (GameLoadSync.Instance == null)
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] GameLoadSync.Instance is null, allowing normal intro");
                return true;
            }

            // Existing saves do not play the first Intro. Bind their exact
            // native continuation while ShowIntro is still on the exact
            // startup call stack; never recover authority from the newest
            // globally visible typed receipt after this edge has returned.
            if (!Intro.need_show_first_intro &&
                TryRegisterTypedNoFirstIntro(on_finished,
                    GameLoadSync.Instance))
                return false;
            
            // Check if sync is still in progress
            if (!GameLoadSync.Instance.IsWaitingForSync)
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Sync already complete, allowing intro with wrapped callback");
                
                Action wrappedCallback = () =>
                {
                    CoopMod.Logger.LogInfo("[IntroSyncPatch] Intro animation finished (sync path) - cutscene continues");
                    on_finished?.Invoke();
                };
                
                // Set re-entry guard and call original
                isCallingOriginal = true;
                try
                {
                    Intro.ShowIntro(wrappedCallback, no_words, stop_all_playlist);
                }
                finally
                {
                    isCallingOriginal = false;
                }
                return false; // We handled it
            }
            
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Reached ShowIntro - marking player ready and waiting for others!");

            // One load owns one native continuation. A duplicate presentation
            // request must not replace the callback already held by the barrier.
            if (introDelayed)
                return false;
            
            // Store the callback and parameters for later
            pendingIntroCallback = on_finished;
            pendingNoWords = no_words;
            pendingStopAllPlaylist = stop_all_playlist;
            introDelayed = true;
            pendingIntroGeneration++;

            FreshHostNativeIntroHold oldFreshHold = pendingFreshHostNativeIntro;
            pendingFreshHostNativeIntro = null;
            if (oldFreshHold != null)
            {
                oldFreshHold.Retire();
                oldFreshHold.LoadSync?.CancelFreshNativeWorldEntryAfterIntroFailure(
                    oldFreshHold);
            }
            GameLoadSync heldLoadSync = GameLoadSync.Instance;
            object heldCycle = heldLoadSync?.CurrentWorldEntryCycle;
            WorldEntryLoadAttempt heldAttempt =
                heldLoadSync?.CurrentWorldEntryAttempt;
            NativeBootstrapReleasedHostWorld releasedWorld =
                NativeCampaignBootstrapCoordinator.PublishedReleasedHostWorld;
            if (on_finished != null && heldLoadSync != null && heldCycle != null &&
                heldAttempt?.IsNewGame == true &&
                releasedWorld != null && releasedWorld.MatchesFailureScope(
                    heldLoadSync, heldAttempt, heldCycle))
            {
                pendingFreshHostNativeIntro = new FreshHostNativeIntroHold(
                    heldLoadSync, heldCycle, heldAttempt, on_finished,
                    pendingIntroGeneration);
            }
            
            // Mark this player as ready (they've reached the intro point)
            // The remote player will be teleported alongside when TeleportToGDPoint is called
            GameLoadSync.Instance.NotifyReadyForIntro(ExecutePendingIntro);
            
            // Skip the original ShowIntro - we'll call it later when all players are ready
            return false;
        }

        private static bool TryRegisterTypedNoFirstIntro(Action nativeCallback,
            GameLoadSync loadSync)
        {
            JoinerProfileManager owner = JoinerProfileManager.Instance;
            if (owner == null || loadSync == null ||
                !owner.HasCurrentTypedStartupReceipt())
                return false;

            object cycle = loadSync.CurrentWorldEntryCycle;
            WorldEntryLoadAttempt attempt = loadSync.CurrentWorldEntryAttempt;
            if (nativeCallback == null ||
                nativeCallback.GetInvocationList().Length != 1 ||
                cycle == null || attempt == null ||
                !owner.TryGetCurrentNativeStartupIntroReceipt(cycle, attempt,
                    out object receipt))
                return true;

            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager frameOwner,
                    out object frameReceipt, out MethodBase scopeMethod) ||
                !ReferenceEquals(frameOwner, owner) ||
                !ReferenceEquals(frameReceipt, receipt) ||
                !NativeStartupRuntimeSchedulerContract
                    .IsNativeStartupContinuationMethod(scopeMethod) ||
                !NativeStartupRuntimeSchedulerContract.IsNativeStartupCallback(
                    nativeCallback.Method))
                return true;

            if (!loadSync.NotifyReadyForNativeStartupIntro(owner, receipt,
                    cycle, attempt, nativeCallback))
            {
                // An unowned or duplicate callback that arrives while the
                // exact startup frame is active cannot replace an already
                // registered native continuation. Rejection of that callback
                // carries no authority to retire the current receipt.
                return true;
            }
            return true;
        }

        /// <summary>
        /// IntroSyncPatch is the sole Harmony owner of Intro.ShowIntro. The skip
        /// handler is UI/input behavior only; its per-playback state is reset here.
        /// </summary>
        [HarmonyPatch(typeof(Intro), "ShowIntro")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        public static void ShowIntro_Postfix()
        {
            SkipIntroCutscene.ResetSkipStateForCurrentIntro();
        }

        [HarmonyPatch(typeof(GUIElements), nameof(GUIElements.EnableHUD))]
        [HarmonyPostfix]
        public static void EnableHUD_Postfix(bool enable)
        {
            if (!enable && newGameIntroActive)
            {
                introDisabledHud = true;
                CoopMod.Logger.LogInfo("[IntroSyncPatch] New-game intro disabled the HUD");
            }
        }

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyPostfix]
        public static void RestoreHudAfterIntro_Postfix(bool player_enabled, bool affect_cinematic)
        {
            if (!player_enabled || !affect_cinematic || !newGameIntroActive || !introDisabledHud)
                return;

            newGameIntroActive = false;
            introDisabledHud = false;

            var gui = GUIElements.me;
            if (gui?.hud == null)
                return;

            if (!gui.hud_enabled || !gui.hud.gameObject.activeSelf)
                gui.EnableHUD(true);

            GUIElements.ChangeHUDAlpha(true, false);
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Restored HUD after new-game intro completed");
        }
        
        /// <summary>
        /// Called by GameLoadSync when all players are ready - starts the delayed intro
        /// </summary>
        public static void ExecutePendingIntro()
        {
            if (!introDelayed || pendingIntroCallback == null)
            {
                CoopMod.Logger.LogWarning("[IntroSyncPatch] ExecutePendingIntro called but no pending intro!");
                return;
            }
            
            // Capture before logging: log sinks can re-enter and replace the
            // pending intro while the old release is on the stack.
            Action originalCallback = pendingIntroCallback;
            bool noWords = pendingNoWords;
            bool stopPlaylist = pendingStopAllPlaylist;
            long generation = pendingIntroGeneration;
            FreshHostNativeIntroHold freshHold = pendingFreshHostNativeIntro;
            CoopMod.Logger.LogInfo("[IntroSyncPatch] All players ready - executing delayed intro now!");
            if (!introDelayed || generation != pendingIntroGeneration ||
                !ReferenceEquals(pendingIntroCallback, originalCallback) ||
                freshHold != null &&
                (!ReferenceEquals(freshHold.Callback, originalCallback) ||
                 !freshHold.IsPendingPassive()))
                return;
            
            if (freshHold != null && !freshHold.TryBeginRelease())
                return;
            pendingIntroCallback = null;
            introDelayed = false;
            
            Action wrappedCallback = () =>
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Intro animation finished - cutscene continues with dark scene");
                if (freshHold == null)
                {
                    originalCallback?.Invoke();
                    return;
                }
                if (!freshHold.TryBeginNativeCallback()) return;
                if (!freshHold.LoadSync
                        .TryEnterFreshHostNativeIntroCallbackContinuation(
                            freshHold, originalCallback,
                            out NativeStartupRuntimeSchedulerContract
                                .FreshHostNativeCallbackContinuation continuation))
                {
                    freshHold.MarkNativeCallbackFailed();
                    freshHold.LoadSync.CancelFreshNativeWorldEntryAfterIntroFailure(
                        freshHold);
                    return;
                }
                try
                {
                    using (continuation)
                        originalCallback?.Invoke();
                }
                catch
                {
                    freshHold.MarkNativeCallbackFailed();
                    freshHold.LoadSync?.CancelFreshNativeWorldEntryAfterIntroFailure(
                        freshHold);
                    throw;
                }
                if (continuation.WasInvalidated)
                {
                    freshHold.MarkNativeCallbackFailed();
                    freshHold.LoadSync.CancelFreshNativeWorldEntryAfterIntroFailure(
                        freshHold);
                    return;
                }
                freshHold.MarkNativeCallbackCompleted();
                freshHold.LoadSync?.MarkFreshNativeWorldEntryIntroCallbackCompleted(
                    freshHold);
            };
            
            // Now call the original ShowIntro with our wrapped callback
            isCallingOriginal = true;
            try
            {
                Intro.ShowIntro(wrappedCallback, noWords, stopPlaylist);
            }
            catch
            {
                if (freshHold != null)
                {
                    freshHold.MarkNativeCallbackFailed();
                    freshHold.LoadSync?.CancelFreshNativeWorldEntryAfterIntroFailure(
                        freshHold);
                }
                throw;
            }
            finally
            {
                isCallingOriginal = false;
            }
        }

        internal static bool TryCaptureFreshHostNativeIntroHold(
            GameLoadSync loadSync, object cycle, WorldEntryLoadAttempt attempt,
            Action barrierCallback, out object exactHold)
        {
            exactHold = null;
            FreshHostNativeIntroHold hold = pendingFreshHostNativeIntro;
            if (loadSync == null || cycle == null || attempt == null ||
                barrierCallback == null || hold == null ||
                !ReferenceEquals(hold.LoadSync, loadSync) ||
                !ReferenceEquals(hold.Cycle, cycle) ||
                !ReferenceEquals(hold.Attempt, attempt) ||
                barrierCallback != (Action)ExecutePendingIntro ||
                !ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) ||
                !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, attempt) ||
                !ReferenceEquals(loadSync.PendingIntroCallbackForFreshHost,
                    barrierCallback) ||
                !hold.IsPendingPassive())
                return false;

            exactHold = hold;
            return ReferenceEquals(pendingFreshHostNativeIntro, hold) &&
                ReferenceEquals(pendingIntroCallback, hold.Callback) &&
                hold.IsPendingPassive();
        }

        internal static bool IsPendingFreshHostNativeIntroHoldPassive(
            object expectedHold) =>
            expectedHold is FreshHostNativeIntroHold hold &&
            hold.IsPendingPassive();

        internal static bool WasFreshHostNativeIntroCallbackCompletedPassive(
            object expectedHold) =>
            expectedHold is FreshHostNativeIntroHold hold &&
            hold.WasNativeCallbackCompletedPassive();

        internal static bool IsFreshHostNativeIntroCallbackInProgressPassive(
            object expectedHold, MethodBase expectedCallsite) =>
            expectedHold is FreshHostNativeIntroHold hold &&
            expectedCallsite != null &&
            hold.Callback.Method.Equals(expectedCallsite) &&
            hold.IsNativeCallbackInProgressPassive();

        internal static bool IsFreshHostNativeIntroCallbackInProgressPassive(
            object expectedHold, Action expectedCallback) =>
            expectedHold is FreshHostNativeIntroHold hold &&
            ReferenceEquals(hold.Callback, expectedCallback) &&
            hold.IsNativeCallbackInProgressPassive();

        internal static void RetireFreshHostNativeIntroHold(object expectedHold)
        {
            if (!(expectedHold is FreshHostNativeIntroHold hold)) return;
            hold.Retire();
        }

        private static bool HandleOwnedNativeIntro(Action callback,
            bool noWords, bool stopPlaylist, JoinerProfileManager owner,
            object receipt, MethodInfo nativeCallback)
        {
            GameLoadSync loadSync = GameLoadSync.Instance;
            if (loadSync == null || owner == null || receipt == null ||
                nativeCallback == null ||
                !owner.TryCaptureNativeStartupIntroBinding(receipt, loadSync,
                    out object cycle, out WorldEntryLoadAttempt attempt))
            {
                owner?.RetireNativeStartupReceipt(receipt);
                return false;
            }

            var hold = new NativeIntroHold(owner, receipt, loadSync, cycle,
                attempt, callback, nativeCallback, noWords, stopPlaylist);
            if (!hold.IsCurrent())
            {
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }

            CoopMod.Logger.LogInfo("[IntroSyncPatch] Native startup reached the exact local intro continuation.");
            if (!hold.IsCurrent())
            {
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }

            bool isInLobby = SteamLobbyManager.Instance?.IsInLobby == true;
            if (!isInLobby)
            {
                owner.RetireNativeStartupReceipt(receipt);
                CoopMod.Logger.LogError("[NativeStartup] Refused the owned Intro continuation after its multiplayer lobby ended.");
                return false;
            }

            if (pendingNativeIntro != null)
            {
                if (pendingNativeIntro.IsCurrent())
                {
                    if (ReferenceEquals(pendingNativeIntro.Callback, callback) &&
                        ReferenceEquals(pendingNativeIntro.Receipt, receipt))
                        return false;
                    owner.RetireNativeStartupReceipt(receipt);
                    return false;
                }
                NativeIntroHold stale = pendingNativeIntro;
                pendingNativeIntro = null;
                stale.Owner.RetireNativeStartupReceipt(stale.Receipt);
            }

            pendingNativeIntro = hold;
            Action release = () => ExecutePendingNativeIntro(hold);
            if (!loadSync.NotifyReadyForNativeStartupIntro(owner, receipt,
                    cycle, attempt, release, hold, hold.Callback,
                    out bool synchronouslyConsumed))
            {
                if (ReferenceEquals(pendingNativeIntro, hold))
                    pendingNativeIntro = null;
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }
            if (!synchronouslyConsumed && !hold.IsCurrent())
            {
                if (ReferenceEquals(pendingNativeIntro, hold))
                    pendingNativeIntro = null;
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }
            return false;
        }

        /// <summary>
        /// Validates the exact owned native hold before typed presentation is
        /// staged. IsCurrent may re-enter startup/session code, so the exact
        /// static hold and captured callback identities are checked again
        /// afterward.
        /// </summary>
        internal static bool IsCurrentOwnedNativeIntroHold(
            object expectedHold, JoinerProfileManager owner, object receipt,
            GameLoadSync loadSync, object cycle, WorldEntryLoadAttempt attempt,
            Action expectedNativeCallback)
        {
            NativeIntroHold hold = expectedHold as NativeIntroHold;
            if (hold == null || owner == null || receipt == null ||
                loadSync == null || cycle == null || attempt == null ||
                expectedNativeCallback == null ||
                !ReferenceEquals(pendingNativeIntro, hold) ||
                !ReferenceEquals(hold.Owner, owner) ||
                !ReferenceEquals(hold.Receipt, receipt) ||
                !ReferenceEquals(hold.LoadSync, loadSync) ||
                !ReferenceEquals(hold.WorldEntryCycle, cycle) ||
                !ReferenceEquals(hold.Attempt, attempt) || hold.ReleaseStarted ||
                !ReferenceEquals(hold.Callback, expectedNativeCallback) ||
                !NativeStartupRuntimeSchedulerContract.TryGetOwnedIntroCallback(
                    hold.Callback, out JoinerProfileManager callbackOwner,
                    out object callbackReceipt, out MethodInfo nativeCallback) ||
                !ReferenceEquals(callbackOwner, owner) ||
                !ReferenceEquals(callbackReceipt, receipt) ||
                !ReferenceEquals(nativeCallback, hold.NativeCallback))
                return false;

            if (!hold.IsCurrent()) return false;
            return ReferenceEquals(pendingNativeIntro, hold) &&
                ReferenceEquals(hold.Owner, owner) &&
                ReferenceEquals(hold.Receipt, receipt) &&
                ReferenceEquals(hold.LoadSync, loadSync) &&
                ReferenceEquals(hold.WorldEntryCycle, cycle) &&
                ReferenceEquals(hold.Attempt, attempt) &&
                ReferenceEquals(hold.Callback, expectedNativeCallback) &&
                !hold.ReleaseStarted;
        }

        internal static bool IsPendingOwnedNativeIntroHoldPassive(
            object expectedHold, Action expectedNativeCallback) =>
            expectedHold is NativeIntroHold hold &&
            ReferenceEquals(pendingNativeIntro, hold) &&
            ReferenceEquals(hold.Callback, expectedNativeCallback) &&
            !hold.ReleaseStarted;

        /// <summary>
        /// Confirms that this exact hold was forwarded by the production
        /// release path and is no longer the current pending hold. The caller
        /// separately proves native callback completion with TailCompleted.
        /// </summary>
        internal static bool WasExactOwnedNativeIntroHoldReleased(
            object expectedHold, JoinerProfileManager owner, object receipt,
            GameLoadSync loadSync, object cycle, WorldEntryLoadAttempt attempt,
            Action expectedNativeCallback)
        {
            NativeIntroHold hold = expectedHold as NativeIntroHold;
            if (hold == null || owner == null || receipt == null ||
                loadSync == null || cycle == null || attempt == null ||
                !ReferenceEquals(hold.Owner, owner) ||
                !ReferenceEquals(hold.Receipt, receipt) ||
                !ReferenceEquals(hold.LoadSync, loadSync) ||
                !ReferenceEquals(hold.WorldEntryCycle, cycle) ||
                !ReferenceEquals(hold.Attempt, attempt) ||
                !ReferenceEquals(hold.Callback, expectedNativeCallback))
                return false;
            return hold.ReleaseStarted && pendingNativeIntro == null;
        }

        private static void ExecutePendingNativeIntro(NativeIntroHold hold)
        {
            if (hold == null || !ReferenceEquals(pendingNativeIntro, hold))
                return;
            if (!hold.IsCurrent())
            {
                if (ReferenceEquals(pendingNativeIntro, hold))
                    pendingNativeIntro = null;
                hold.Owner.RetireNativeStartupReceipt(hold.Receipt);
                return;
            }

            try
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] All players ready - releasing the owned native intro.");
            }
            catch
            {
                if (ReferenceEquals(pendingNativeIntro, hold))
                    pendingNativeIntro = null;
                hold.Owner.RetireNativeStartupReceipt(hold.Receipt);
                throw;
            }
            if (!hold.IsCurrent() || !ReferenceEquals(pendingNativeIntro, hold))
            {
                if (ReferenceEquals(pendingNativeIntro, hold))
                    pendingNativeIntro = null;
                hold.Owner.RetireNativeStartupReceipt(hold.Receipt);
                return;
            }

            pendingNativeIntro = null;
            hold.MarkReleaseStarted();
            NativeIntroHold priorForwarding = forwardingNativeIntro;
            forwardingNativeIntro = hold;
            try
            {
                Intro.ShowIntro(hold.Callback, hold.NoWords, hold.StopPlaylist);
            }
            catch
            {
                hold.Owner.RetireNativeStartupReceipt(hold.Receipt);
                throw;
            }
            finally
            {
                forwardingNativeIntro = priorForwarding;
            }
        }
        
        // A player who joins a new game never plays the intro through the native
        // load path; IntroSyncPatch.JoinerIntro.cs replays it for them as
        // presentation. These entry points call that part when it is compiled in.
        static partial void QueueJoinerIntroCore();
        static partial void TickJoinerIntroCore(bool startupSettled);
        static partial void ResetJoinerIntroCore();
        static partial void ArmLoadedWorldOpeningFadeHoldCore();

        internal static void QueueJoinerIntroPresentation()
        {
            QueueJoinerIntroCore();
        }

        /// <summary>
        /// Called just before the world entry runs the native startup's intro
        /// callback: the black fade that follows it may wait for the host's
        /// opening scene on a world that has not played it yet.
        /// </summary>
        internal static void ArmLoadedWorldOpeningFadeHold()
        {
            ArmLoadedWorldOpeningFadeHoldCore();
        }

        /// <summary>
        /// Per-frame step. <paramref name="startupSettled"/> is true once the
        /// joiner's typed startup has consumed its intro registration, so raising
        /// the intro flag can no longer affect that startup's own checks.
        /// </summary>
        internal static void TickJoinerIntroPresentation(bool startupSettled)
        {
            TickJoinerIntroCore(startupSettled);
        }

        /// <summary>
        /// Reset state when returning to main menu
        /// </summary>
        public static void ResetState()
        {
            NativeIntroHold oldNativeIntro = pendingNativeIntro;
            pendingNativeIntro = null;
            forwardingNativeIntro = null;
            oldNativeIntro?.Owner.RetireNativeStartupReceipt(oldNativeIntro.Receipt);
            FreshHostNativeIntroHold oldFreshHold = pendingFreshHostNativeIntro;
            pendingFreshHostNativeIntro = null;
            oldFreshHold?.Retire();
            oldFreshHold?.LoadSync?.CancelFreshNativeWorldEntryAfterIntroFailure(
                oldFreshHold);
            pendingIntroCallback = null;
            introDelayed = false;
            pendingIntroGeneration++;
            newGameIntroActive = false;
            introDisabledHud = false;
            ResetJoinerIntroCore();
            CoopMod.Logger.LogInfo("[IntroSyncPatch] State reset");
        }
    }
}
