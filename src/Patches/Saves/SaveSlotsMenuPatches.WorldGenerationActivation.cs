using System;
using System.Threading;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Binds a native new-game completion to the accepted load attempt. The
    /// attempt remains pending until the generated save and native world roots
    /// are installed; merely receiving GameStart never activates it.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnNewGame")]
    internal static class SaveSlotsMenuWorldGenerationActivationPatch
    {
        private sealed class NewGameContinuation
        {
            private readonly GameLoadSync loadSync;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly object cycle;
            private readonly MainGame game;
            private readonly GameSave priorSave;
            private readonly SaveSlotData priorSlot;
            private int terminal;

            private NewGameContinuation(GameLoadSync loadSync,
                SteamP2PManager transport, ActorOperationSessionBinding session,
                WorldEntryLoadAttempt attempt, object cycle, MainGame game)
            {
                this.loadSync = loadSync;
                this.transport = transport;
                this.session = session;
                this.attempt = attempt;
                this.cycle = cycle;
                this.game = game;
                priorSave = game.save;
                priorSlot = game.save_slot;
            }

            internal static bool TryCreate(out NewGameContinuation continuation)
            {
                continuation = null;
                GameLoadSync loadSync = GameLoadSync.Instance;
                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding session =
                    transport?.WorldEntryAdmissionSession;
                WorldEntryLoadAttempt attempt = transport?.ActiveWorldEntryAttempt;
                object cycle = loadSync?.CurrentWorldEntryCycle;
                MainGame game = MainGame.me;
                if (loadSync == null || transport == null || session == null ||
                    attempt == null || !attempt.IsNewGame || cycle == null || game == null ||
                    !attempt.MatchesSession(session) ||
                    !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                    !loadSync.IsCurrentNativeReadOwner(cycle, attempt) ||
                    !transport.IsCurrentWorldEntryAttempt(attempt))
                    return false;

                var candidate = new NewGameContinuation(loadSync, transport,
                    session, attempt, cycle, game);
                if (!candidate.IsCurrentBeforeNativeTransition()) return false;
                continuation = candidate;
                return true;
            }

            private bool IsCurrentBeforeNativeTransition() =>
                IsAttemptOwnerCurrent() &&
                ReferenceEquals(game.save, priorSave) &&
                ReferenceEquals(game.save_slot, priorSlot);

            internal bool IsCurrentPretransitionBinding(GameLoadSync expectedLoadSync,
                SteamP2PManager expectedTransport,
                ActorOperationSessionBinding expectedSession,
                WorldEntryLoadAttempt expectedAttempt, object expectedCycle,
                MainGame expectedGame, GameSave expectedPriorSave,
                SaveSlotData expectedPriorSlot) =>
                ReferenceEquals(loadSync, expectedLoadSync) &&
                ReferenceEquals(transport, expectedTransport) &&
                ReferenceEquals(session, expectedSession) &&
                ReferenceEquals(attempt, expectedAttempt) &&
                ReferenceEquals(cycle, expectedCycle) &&
                ReferenceEquals(game, expectedGame) &&
                ReferenceEquals(priorSave, expectedPriorSave) &&
                ReferenceEquals(priorSlot, expectedPriorSlot) &&
                IsCurrentBeforeNativeTransition();

            private bool IsAttemptOwnerCurrent() =>
                Volatile.Read(ref terminal) == 0 &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                attempt.IsNewGame && attempt.MatchesSession(session) &&
                ReferenceEquals(MainGame.me, game) && !MainGame.game_started &&
                loadSync.IsCurrentNativeReadOwner(cycle, attempt);

            internal void Invoke(GJCommons.VoidDelegate nativeCompletion)
            {
                if (nativeCompletion == null || !IsAttemptOwnerCurrent())
                {
                    Interlocked.Exchange(ref terminal, 1);
                    return;
                }

                GameSave save = game.save;
                SaveSlotData slot = game.save_slot;
                // The exact OnNewGame continuation is the only producer for
                // this source: CreateNewSave must have replaced the pre-load
                // save and SaveGame must have installed its returned slot.
                if (save == null || slot == null ||
                    ReferenceEquals(save, priorSave) ||
                    ReferenceEquals(slot, priorSlot) ||
                    !ReferenceEquals(slot.linked_save, save) ||
                    !ReferenceEquals(MainGame.me, game) ||
                    !loadSync.TryActivateWorldGenerationForNativeLoad(
                        attempt, cycle, game, save, slot,
                        out WorldGenerationNativeRoots roots) ||
                    !IsActivatedRootsCurrent(save, slot, roots))
                {
                    Interlocked.Exchange(ref terminal, 1);
                    loadSync.FailNativeWorldGenerationActivation(attempt, cycle,
                        "The native new-game save did not install its staged world generation.");
                    return;
                }

                if (Interlocked.CompareExchange(ref terminal, 1, 0) != 0 ||
                    !IsActivatedRootsCurrent(save, slot, roots))
                    return;
                try { nativeCompletion(); }
                catch
                {
                    // Keep the accepted native attempt as the only recovery
                    // target through the final callback. A callback may have
                    // installed a successor before it throws; in that case
                    // the exact-root fence deliberately leaves it untouched.
                    if (IsActivatedRootsCurrent(save, slot, roots))
                        loadSync.FailNativeWorldGenerationActivation(attempt,
                            cycle, "The native new-game completion callback failed.");
                    throw;
                }
            }

            private bool IsActivatedRootsCurrent(GameSave save, SaveSlotData slot,
                WorldGenerationNativeRoots roots) => roots != null &&
                roots.IsCurrent() && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.save_slot, slot) &&
                ReferenceEquals(slot.linked_save, save) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                loadSync.IsCurrentNativeReadOwner(cycle, attempt) &&
                transport.IsActiveWorldGenerationCurrent(session,
                    attempt.WorldGenerationId, roots);
        }

        private sealed class NativeCompletionBinding
        {
            private readonly NewGameContinuation continuation;
            private readonly GJCommons.VoidDelegate originalCompletion;
            private int invoked;

            internal readonly GJCommons.VoidDelegate Callback;

            internal NativeCompletionBinding(NewGameContinuation ownedContinuation,
                GJCommons.VoidDelegate nativeCompletion)
            {
                continuation = ownedContinuation;
                originalCompletion = nativeCompletion;
                Callback = Invoke;
            }

            private void Invoke()
            {
                if (Interlocked.CompareExchange(ref invoked, 1, 0) != 0)
                    return;
                continuation.Invoke(originalCompletion);
            }

            internal bool IsExactCurrentBinding(GJCommons.VoidDelegate candidate,
                GJCommons.VoidDelegate expectedOriginal,
                GameLoadSync expectedLoadSync, SteamP2PManager expectedTransport,
                ActorOperationSessionBinding expectedSession,
                WorldEntryLoadAttempt expectedAttempt, object expectedCycle,
                MainGame expectedGame, GameSave expectedPriorSave,
                SaveSlotData expectedPriorSlot)
            {
                if (Volatile.Read(ref invoked) != 0 || candidate == null ||
                    candidate.GetInvocationList().Length != 1 ||
                    !ReferenceEquals(originalCompletion, expectedOriginal) ||
                    !ReferenceEquals(candidate.Target, this) ||
                    !Equals(candidate.Method, Callback.Method) ||
                    !ReferenceEquals(candidate, Callback))
                    return false;
                return continuation.IsCurrentPretransitionBinding(expectedLoadSync,
                    expectedTransport, expectedSession, expectedAttempt,
                    expectedCycle, expectedGame, expectedPriorSave,
                    expectedPriorSlot);
            }
        }

        internal static bool IsExactBootstrapContinuationCallback(
            GJCommons.VoidDelegate candidate,
            GJCommons.VoidDelegate expectedOriginal,
            GameLoadSync expectedLoadSync, SteamP2PManager expectedTransport,
            ActorOperationSessionBinding expectedSession,
            WorldEntryLoadAttempt expectedAttempt, object expectedCycle,
            MainGame expectedGame, GameSave expectedPriorSave,
            SaveSlotData expectedPriorSlot)
        {
            if (candidate == null || candidate.GetInvocationList().Length != 1 ||
                !(candidate.Target is NativeCompletionBinding))
                return false;
            return ((NativeCompletionBinding)candidate.Target).IsExactCurrentBinding(
                candidate, expectedOriginal, expectedLoadSync, expectedTransport,
                expectedSession, expectedAttempt, expectedCycle, expectedGame,
                expectedPriorSave, expectedPriorSlot);
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        private static void OnNewGame_Prefix(
            ref GJCommons.VoidDelegate on_loaded, out NewGameContinuation __state)
        {
            __state = null;
            if (on_loaded == null)
            {
                NativeCampaignBootstrapCoordinator.CaptureWorldGenerationCompletionBinding(
                    null, null);
                return;
            }
            if (!NewGameContinuation.TryCreate(out NewGameContinuation continuation))
            {
                NativeCampaignBootstrapCoordinator.CaptureWorldGenerationCompletionBinding(
                    on_loaded, on_loaded);
                return;
            }
            GJCommons.VoidDelegate nativeCompletion = on_loaded;
            __state = continuation;
            var binding = new NativeCompletionBinding(continuation,
                nativeCompletion);
            on_loaded = binding.Callback;
            NativeCampaignBootstrapCoordinator.CaptureWorldGenerationCompletionBinding(
                on_loaded, nativeCompletion);
        }
    }
}
