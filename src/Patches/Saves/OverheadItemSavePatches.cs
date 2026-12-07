using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Fixes the vanilla game limitation where carried/overhead items (bodies, logs, etc.)
    /// are NOT saved by GameSave.PrepareForSave.
    /// 
    /// The problem:
    /// - When the player carries a body overhead, it's stored in BaseCharacterComponent.overhead_item
    /// - GameSave.PrepareForSave only saves MainGame.me.player.data (the player's WGO Item/inventory)
    /// - overhead_item is a completely separate field — it's NOT part of player.data
    /// - On load, BaseCharacterComponent.InitComponents() sets overhead_item = null
    /// - Result: any carried body/item vanishes after save/reload
    /// 
    /// The fix:
    /// - Before serialization (ToBinary prefix): inject the overhead item into player.data.inventory
    ///   with a marker param so we can identify it later
    /// - After serialization (ToBinary postfix): remove it from player.data.inventory
    /// - After load (OnGameStartedPlaying postfix): scan player inventory for the marker,
    ///   carry the item first and only then remove it from the inventory and clear its
    ///   marker, so a refused or failed restore never leaves it in neither place
    /// </summary>
    [HarmonyPatch]
    public static class OverheadItemSavePatches
    {
        private const string OVERHEAD_MARKER_PARAM = OverheadItemSaveMutation.Marker;
        private static readonly FieldInfo ItemParametersField =
            typeof(Item).GetField("_params", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ParameterNamesField =
            typeof(GameRes).GetField("_res_type", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ParameterValuesField =
            typeof(GameRes).GetField("_res_v", BindingFlags.Instance | BindingFlags.NonPublic);
        // GetSavedPlayerInventory() logs before returning and can reenter game
        // code. Cache the exact private field once so later custody checks read
        // the actual serialization target without invoking that getter again.
        private static readonly FieldInfo SavedInventoryField =
            ResolveSavedInventoryField();

        private sealed class SaveCallState
        {
            internal OverheadItemSaveMutation Mutation;
            internal MainGame Game;
            internal GameSave Save;
            internal Item SavedInventory;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal List<Item> Inventory;
            internal BaseCharacterComponent Character;
            internal Item Overhead;
            internal bool OverheadCaptured;
            internal GameRes Parameters;
            internal List<string> ParameterNames;
            internal List<float> ParameterValues;
            internal IDisposable ActorScope;
            internal OnlineCoopManager Online;
            internal SteamLobbyManager Lobby;
            internal SteamP2PManager Transport;
            internal GameLoadSync LoadSync;
            internal ActorOperationSessionBinding ActorSession;
            internal SteamIdCharacterHandle ActorHandle;
            internal CharacterHandleContinuation Continuation;
            internal CharacterActorContext ActorContext;
            internal object NativeReadinessProof;
            internal bool OnlineAuthority;
            internal bool OnlineEnabledAtCapture;
            internal bool OnlineHostAtCapture;
            internal bool ParametersCaptured;
            internal bool SavedBeforePlayerExists;
        }
        
        /// <summary>
        /// Before ToBinary serializes the GameSave, inject the player's overhead item
        /// into the player's inventory so it gets included in the save data.
        /// 
        /// Flow: PrepareForSave sets _inventory = player.data (reference).
        /// So adding to player.data.inventory here means it's also in _inventory.inventory
        /// when SmartSerializer.Serialize runs inside ToBinary.
        /// </summary>
        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPriority(Priority.High)]
        [HarmonyPrefix]
        public static bool ToBinary_InjectOverhead_Prefix(
            GameSave __instance,
            ref object __state)
        {
            __state = null;
            if (!OverheadItemSaveMutation.TryBegin(out OverheadItemSaveMutation mutation))
                throw new InvalidOperationException(
                    "A carried-item save invocation is already active; nested or concurrent serialization was refused.");

            var state = new SaveCallState { Mutation = mutation };
            __state = state;
            try
            {
                // Vanilla OnNewGame clears MainGame.me.player and saves the new
                // campaign before the keeper exists. Offline there is then no
                // character and so no carried item: the save runs unchanged, as
                // in 1.2.0, instead of being refused (live 2026-12-07: every
                // single-player New Game stopped at this first save). The
                // reservation is still held until the finalizer.
                MainGame game = MainGame.me;
                if (IsOfflineSaveBeforePlayerExists(game, __instance))
                {
                    state.Game = game;
                    state.Save = __instance;
                    state.SavedBeforePlayerExists = true;
                    return true;
                }

                if (!TryCaptureNativeRoots(__instance, state))
                    return RefuseBeforeSerialization(state);

                // This native getter logs and can reenter. The exact captured
                // Item and actor/session roots are rechecked after it returns.
                Item savedInventory = __instance.GetSavedPlayerInventory();
                if (!ReferenceEquals(savedInventory, state.SavedInventory) ||
                    !AreCapturedRootsCurrent(state))
                {
                    return RefuseBeforeSerialization(state);
                }

                if (state.Character == null)
                    return RefuseBeforeSerialization(state);
                state.Overhead = state.Character.GetOverheadItem();
                state.OverheadCaptured = true;
                if (!AreCapturedNativeReferencesCurrent(state) || !AreCapturedAuthorityCurrent(state))
                    return RefuseBeforeSerialization(state);
                if (state.Overhead == null)
                {
                    return true;
                }

                state.Parameters = GetParameters(state.Overhead);
                state.ParameterNames = GetParameterNames(state.Parameters);
                state.ParameterValues = GetParameterValues(state.Parameters);
                if (state.Parameters == null || state.ParameterNames == null ||
                    state.ParameterValues == null ||
                    !AreCapturedNativeReferencesCurrent(state) || !AreCapturedAuthorityCurrent(state))
                {
                    return RefuseBeforeSerialization(state);
                }
                state.ParametersCaptured = true;

                // A restore that stopped after its native carry leaves the
                // carried item also as its marked inventory row. Finish that
                // restore here, under this save's own captured authority,
                // instead of refusing every save until the item is dropped:
                // the row goes, the item stays carried. The check just above
                // is the proof that the character still carries this exact
                // item: it ends with a recheck of the native references (the
                // offline authority check reads only fields), and nothing
                // between it and the removal can run a callback.
                bool finishedRestore = false;
                if (TryFindInterruptedRestoreRow(state, out int restoreRow, out int restoreMarker))
                {
                    state.Inventory.RemoveAt(restoreRow);
                    state.ParameterValues[restoreMarker] = 0f;
                    finishedRestore = true;
                }

                if (!mutation.TryApply(
                        state.Inventory,
                        state.Overhead,
                        state.ParameterNames,
                        state.ParameterValues,
                        out string mutationFailure))
                {
                    LogWarningSafely("[OverheadSave] Serialization refused: " + mutationFailure);
                    return RefuseBeforeSerialization(state);
                }

                if (!AreCapturedRootsCurrent(state))
                    return RefuseBeforeSerialization(state);

                if (finishedRestore)
                {
                    LogWarningSafely("[OverheadSave] Finished an interrupted restore before saving: " +
                        "removed the leftover inventory row of the carried item '" + state.Overhead.id + "'");
                }
                CoopMod.Logger.LogInfo($"[OverheadSave] Injected overhead item '{state.Overhead.id}' for serialization");
                if (!AreCapturedRootsCurrent(state))
                    return RefuseBeforeSerialization(state);
                return true;
            }
            catch (Exception)
            {
                // Keep the original prefix exception. Rollback is best-effort
                // here; the finalizer repeats it idempotently and prevents a
                // successful serialization if ownership is ambiguous.
                TryRollback(state, "prefix failure");
                throw;
            }
        }
        
        /// <summary>
        /// After ToBinary finishes or throws, remove the injected overhead item
        /// from the player's live inventory to avoid gameplay side effects.
        /// </summary>
        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPriority(Priority.High)]
        [HarmonyFinalizer]
        public static Exception ToBinary_RemoveOverhead_Finalizer(
            Exception __exception,
            object __state)
        {
            SaveCallState state = __state as SaveCallState;
            if (state == null) return __exception;

            bool rootsCurrent = false;
            try
            {
                rootsCurrent = state.SavedBeforePlayerExists
                    ? ReferenceEquals(MainGame.me, state.Game) &&
                      IsOfflineSaveBeforePlayerExists(state.Game, state.Save)
                    : AreCapturedRootsCurrent(state);
            }
            catch (Exception exception)
            {
                LogErrorSafely("[OverheadSave] Could not revalidate captured save roots: " + exception.Message);
            }

            bool cleaned = TryRollback(state, "ToBinary finalizer");
            try { state.ActorScope?.Dispose(); }
            catch (Exception exception)
            {
                cleaned = false;
                LogErrorSafely("[OverheadSave] Actor scope cleanup failed: " + exception.Message);
            }

            return OverheadItemSaveMutation.FinalizerResult(__exception, rootsCurrent, cleaned);
        }

        /// <summary>
        /// The native new-game save of a single-player game: the campaign is the
        /// current one, the game has not started, no player exists yet, and no
        /// lobby, online session, character session or load wait is active.
        /// </summary>
        private static bool IsOfflineSaveBeforePlayerExists(MainGame game, GameSave save) =>
            game != null && save != null && game.player == null &&
            !MainGame.game_started &&
            ReferenceEquals(game.save, save) &&
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true &&
            SteamLobbyManager.Instance?.IsInLobby != true &&
            !SteamIdCharacterResolver.IsSessionActive &&
            GameLoadSync.Instance?.IsWaitingForSync != true;

        private static bool TryCaptureNativeRoots(GameSave instance, SaveCallState state)
        {
            state.Game = MainGame.me;
            state.Save = instance;
            state.Player = state.Game?.player;
            state.PlayerData = state.Player?.data;
            state.Inventory = state.PlayerData?.inventory;
            state.Character = state.Player?.components?.character;
            if (state.Game == null || state.Save == null || state.Player == null ||
                state.PlayerData == null || state.Inventory == null ||
                !ReferenceEquals(state.Game.save, instance))
            {
                return false;
            }
            if (!TryReadSavedInventory(state.Save, out state.SavedInventory) ||
                !ReferenceEquals(state.SavedInventory, state.PlayerData))
            {
                return false;
            }

            state.Online = OnlineCoopManager.Instance;
            state.Lobby = SteamLobbyManager.Instance;
            state.Transport = SteamP2PManager.Instance;
            state.OnlineEnabledAtCapture = state.Online?.IsOnlineCoopEnabled == true;
            state.OnlineHostAtCapture = state.Online?.IsHost == true;
            bool inLobby = state.Lobby?.IsInLobby == true;
            state.LoadSync = GameLoadSync.Instance;
            if (state.LoadSync?.IsWaitingForSync == true)
                return false;
            if (!state.OnlineEnabledAtCapture && !inLobby && !SteamIdCharacterResolver.IsSessionActive)
            {
                state.OnlineAuthority = false;
                return AreCapturedRootsCurrent(state);
            }

            // A lobby host can save before the co-op runtime is enabled (host1).
            // Freeze its admitted host epoch before Steam/account/owner queries;
            // enabled sessions additionally require native receiver readiness.
            if (!inLobby || state.Lobby == null || state.Transport == null ||
                !MainGame.game_started ||
                (state.OnlineEnabledAtCapture && !state.OnlineHostAtCapture))
            {
                return false;
            }

            ulong lobbyId = state.Lobby.CurrentLobbyID.m_SteamID;
            if (lobbyId == 0UL ||
                !ActorOperationSession.TryGetLobbyBinding(lobbyId, out state.ActorSession))
            {
                return false;
            }

            ulong actorId = state.ActorSession.LocalActorSteamId;
            if (actorId == 0UL ||
                state.ActorSession.Role != ActorOperationSessionRole.Host ||
                state.ActorSession.LocalActorSteamId != actorId ||
                state.ActorSession.HostSteamId != actorId)
            {
                return false;
            }

            // Freeze the current host epoch before native account, owner, or
            // character-resolution calls can reenter session setup.
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out state.ActorHandle, out _) ||
                state.ActorHandle.SteamId != actorId)
            {
                return false;
            }

            ulong ownerId = state.Lobby.GetLobbyOwner().m_SteamID;
            if (actorId != ownerId ||
                !ActorOperationSession.TryGetCurrent(lobbyId, actorId, ownerId,
                    out ActorOperationSessionBinding verifiedSession, out _) ||
                !ReferenceEquals(verifiedSession, state.ActorSession) ||
                !ReferenceEquals(state.Transport.WorldEntryAdmissionSession, state.ActorSession) ||
                !state.Transport.IsCurrentWorldEntryAdmissionSession(state.ActorSession) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    state.ActorHandle, out WorldGameObject resolvedPlayer, out _) ||
                !ReferenceEquals(resolvedPlayer, state.Player) ||
                !SteamIdCharacterResolver.TryCapture(state.ActorHandle,
                    out state.Continuation, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(state.ActorHandle,
                    out state.ActorContext, out _) ||
                !state.ActorContext.TryEnter(out CharacterActorScope scope, out _))
            {
                return false;
            }

            state.ActorScope = scope;
            if (!ReferenceEquals(scope.Handle, state.ActorHandle) ||
                !state.ActorContext.TryResume(out SteamIdCharacterHandle resumed, out _) ||
                !ReferenceEquals(resumed, state.ActorHandle) ||
                !ReferenceEquals(state.Continuation.Handle, state.ActorHandle) ||
                state.Continuation.SteamId != state.ActorHandle.SteamId ||
                state.Continuation.SessionGeneration != state.ActorContext.SessionGeneration ||
                state.Continuation.AdmissionGeneration != state.ActorContext.AdmissionGeneration)
            {
                return false;
            }

            state.OnlineAuthority = true;
            if (state.OnlineEnabledAtCapture &&
                !state.Online.TryCaptureCurrentNativeHostReadinessProof(
                    state.ActorSession, out state.NativeReadinessProof))
            {
                return false;
            }
            return AreCapturedNativeReferencesCurrent(state) && AreCapturedAuthorityCurrent(state);
        }

        private static bool AreCapturedRootsCurrent(SaveCallState state) =>
            AreCapturedNativeReferencesCurrent(state) && AreCapturedAuthorityCurrent(state);

        private static bool AreCapturedNativeReferencesCurrent(SaveCallState state)
        {
            if (state == null || state.Game == null || state.Save == null || state.Player == null ||
                state.PlayerData == null || state.Inventory == null ||
                !ReferenceEquals(MainGame.me, state.Game) ||
                !ReferenceEquals(state.Game.save, state.Save) ||
                !ReferenceEquals(state.Game.player, state.Player) ||
                !ReferenceEquals(state.Player.data, state.PlayerData) ||
                !ReferenceEquals(state.SavedInventory, state.PlayerData) ||
                !TryReadSavedInventory(state.Save, out Item currentSavedInventory) ||
                !ReferenceEquals(currentSavedInventory, state.SavedInventory) ||
                !ReferenceEquals(state.PlayerData.inventory, state.Inventory) ||
                !ReferenceEquals(state.Player.components?.character, state.Character))
            {
                return false;
            }
            return (!state.OverheadCaptured ||
                    ReferenceEquals(state.Character?.GetOverheadItem(), state.Overhead)) &&
                (!state.ParametersCaptured || state.Overhead == null ||
                 (ReferenceEquals(GetParameters(state.Overhead), state.Parameters) &&
                  ReferenceEquals(GetParameterNames(state.Parameters), state.ParameterNames) &&
                  ReferenceEquals(GetParameterValues(state.Parameters), state.ParameterValues)));
        }

        private static bool AreCapturedAuthorityCurrent(SaveCallState state)
        {
            if (!state.OnlineAuthority)
            {
                return ReferenceEquals(OnlineCoopManager.Instance, state.Online) &&
                    ReferenceEquals(SteamLobbyManager.Instance, state.Lobby) &&
                    ReferenceEquals(GameLoadSync.Instance, state.LoadSync) &&
                    state.LoadSync?.IsWaitingForSync != true &&
                    state.Online?.IsOnlineCoopEnabled != true && state.Lobby?.IsInLobby != true &&
                    !SteamIdCharacterResolver.IsSessionActive;
            }

            if (!ReferenceEquals(OnlineCoopManager.Instance, state.Online) ||
                !ReferenceEquals(SteamLobbyManager.Instance, state.Lobby) ||
                !ReferenceEquals(SteamP2PManager.Instance, state.Transport) ||
                !ReferenceEquals(GameLoadSync.Instance, state.LoadSync) ||
                state.Lobby?.IsInLobby != true ||
                !OverheadItemSaveMutation.HasCurrentAuthorityBoundary(
                    true, state.OnlineEnabledAtCapture,
                    state.Online?.IsOnlineCoopEnabled == true,
                    state.OnlineHostAtCapture, state.Online?.IsHost == true,
                    MainGame.game_started,
                    state.LoadSync?.IsWaitingForSync == true,
                    state.ActorHandle.SteamId,
                    state.Lobby.GetLobbyOwner().m_SteamID,
                    state.ActorSession, state.Transport.WorldEntryAdmissionSession,
                    state.Transport, SteamP2PManager.Instance) ||
                state.Lobby.CurrentLobbyID.m_SteamID != state.ActorSession.LobbyId ||
                !ReferenceEquals(state.Transport.WorldEntryAdmissionSession, state.ActorSession) ||
                !state.Transport.IsCurrentWorldEntryAdmissionSession(state.ActorSession) ||
                !ActorOperationSession.TryGetCurrent(state.ActorSession.LobbyId,
                    state.ActorSession.LocalActorSteamId, state.ActorSession.HostSteamId,
                    out ActorOperationSessionBinding currentSession, out _) ||
                !ReferenceEquals(currentSession, state.ActorSession) ||
                (state.OnlineEnabledAtCapture &&
                 !state.Online.IsCurrentNativeHostReadinessProof(
                     state.ActorSession, state.NativeReadinessProof)) ||
                !state.ActorContext.TryEnter(out CharacterActorScope scope, out _))
            {
                return false;
            }

            using (scope)
            {
                bool currentActor = ReferenceEquals(scope.Handle, state.ActorHandle) &&
                    CharacterActorScope.IsCurrentActor(state.ActorHandle) &&
                    state.ActorContext.TryResume(out SteamIdCharacterHandle resumed, out _) &&
                    ReferenceEquals(resumed, state.ActorHandle) &&
                    ReferenceEquals(state.Continuation.Handle, state.ActorHandle) &&
                    state.Continuation.SteamId == state.ActorHandle.SteamId &&
                    state.Continuation.SessionGeneration == state.ActorContext.SessionGeneration &&
                    state.Continuation.AdmissionGeneration == state.ActorContext.AdmissionGeneration &&
                    SteamIdCharacterResolver.TryResolveLocalWorldObject(
                        state.ActorHandle, out WorldGameObject resolved, out _) &&
                    ReferenceEquals(resolved, state.Player) &&
                    ReferenceEquals(GameLoadSync.Instance, state.LoadSync) &&
                    state.LoadSync?.IsWaitingForSync != true &&
                    OverheadItemSaveMutation.HasCurrentAuthorityBoundary(
                        state.Lobby.IsInLobby,
                        state.OnlineEnabledAtCapture,
                        state.Online?.IsOnlineCoopEnabled == true,
                        state.OnlineHostAtCapture,
                        state.Online?.IsHost == true,
                        MainGame.game_started,
                        state.LoadSync?.IsWaitingForSync == true,
                        state.ActorHandle.SteamId,
                        state.Lobby.GetLobbyOwner().m_SteamID,
                        state.ActorSession,
                        state.Transport.WorldEntryAdmissionSession,
                        state.Transport,
                        SteamP2PManager.Instance) &&
                    ReferenceEquals(state.Transport.WorldEntryAdmissionSession, state.ActorSession) &&
                    state.Transport.IsCurrentWorldEntryAdmissionSession(state.ActorSession) &&
                    ActorOperationSession.TryGetCurrent(state.ActorSession.LobbyId,
                        state.ActorSession.LocalActorSteamId, state.ActorSession.HostSteamId,
                        out ActorOperationSessionBinding tailSession, out _) &&
                    ReferenceEquals(tailSession, state.ActorSession) &&
                    (!state.OnlineEnabledAtCapture ||
                     state.Online.IsCurrentNativeHostReadinessProof(
                         state.ActorSession, state.NativeReadinessProof));
                return currentActor && AreCapturedNativeReferencesCurrent(state) &&
                    ReferenceEquals(OnlineCoopManager.Instance, state.Online) &&
                    ReferenceEquals(SteamLobbyManager.Instance, state.Lobby) &&
                    ReferenceEquals(SteamP2PManager.Instance, state.Transport);
            }
        }

        /// <summary>
        /// The one shape a restore leaves behind when it stops after the native
        /// carry: the carried item, by exact reference, is exactly one row of
        /// the captured inventory and its single marker entry is set. An
        /// unmarked row, a second row or an ambiguous marker is not that
        /// shape; it is left alone and the save is refused as before.
        /// </summary>
        private static bool TryFindInterruptedRestoreRow(
            SaveCallState state, out int row, out int marker)
        {
            row = -1;
            marker = -1;
            if (state.ParameterNames.Count != state.ParameterValues.Count)
                return false;
            for (int i = 0; i < state.Inventory.Count; i++)
            {
                if (!ReferenceEquals(state.Inventory[i], state.Overhead)) continue;
                if (row >= 0) return false;
                row = i;
            }
            if (row < 0) return false;
            for (int i = 0; i < state.ParameterNames.Count; i++)
            {
                if (state.ParameterNames[i] != OVERHEAD_MARKER_PARAM) continue;
                if (marker >= 0) return false;
                marker = i;
            }
            return marker >= 0 && state.ParameterValues[marker] > 0.5f;
        }

        private static bool RefuseBeforeSerialization(SaveCallState state)
        {
            bool cleanupSucceeded = TryRollback(state, "refused serialization");
            try { state.ActorScope?.Dispose(); }
            catch (Exception exception)
            {
                cleanupSucceeded = false;
                LogErrorSafely("[OverheadSave] Actor scope cleanup failed: " + exception.Message);
            }
            throw new InvalidOperationException(cleanupSucceeded
                ? "The captured save, actor, or carried item changed; serialization was refused."
                : "Carried-item serialization was refused because rollback was ambiguous.");
        }

        private static bool TryRollback(SaveCallState state, string phase)
        {
            if (state?.Mutation == null) return true;
            bool result;
            try
            {
                result = state.Mutation.TryRollback(out string failure);
                if (!result)
                    LogErrorSafely("[OverheadSave] " + phase + " rollback failed: " + failure);
            }
            catch (Exception exception)
            {
                result = false;
                LogErrorSafely("[OverheadSave] " + phase + " rollback threw: " + exception.Message);
            }
            return result;
        }

        private static GameRes GetParameters(Item item) =>
            ItemParametersField?.GetValue(item) as GameRes;

        private static FieldInfo ResolveSavedInventoryField()
        {
            FieldInfo field = typeof(GameSave).GetField(
                "_inventory", BindingFlags.Instance | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly);
            if (field == null || field.DeclaringType != typeof(GameSave) ||
                field.FieldType != typeof(Item) || !field.IsPrivate ||
                field.IsStatic || field.IsLiteral || field.IsInitOnly)
            {
                return null;
            }
            return field;
        }

        private static bool TryReadSavedInventory(GameSave save, out Item savedInventory)
        {
            savedInventory = null;
            if (save == null || SavedInventoryField == null ||
                SavedInventoryField.DeclaringType != typeof(GameSave) ||
                SavedInventoryField.FieldType != typeof(Item) ||
                !SavedInventoryField.IsPrivate || SavedInventoryField.IsStatic)
            {
                return false;
            }
            savedInventory = SavedInventoryField.GetValue(save) as Item;
            return true;
        }

        private static List<string> GetParameterNames(GameRes parameters) =>
            ParameterNamesField?.GetValue(parameters) as List<string>;

        private static List<float> GetParameterValues(GameRes parameters) =>
            ParameterValuesField?.GetValue(parameters) as List<float>;

        private static void LogWarningSafely(string message)
        {
            try { CoopMod.Logger.LogWarning(message); }
            catch (Exception) { }
        }

        private static void LogErrorSafely(string message)
        {
            try { CoopMod.Logger.LogError(message); }
            catch (Exception) { }
        }
        
        /// <summary>
        /// Everything one post-start restore pins before it writes. The item is
        /// moved by a carry-first transaction: it stays in the inventory with
        /// its marker until the native setter has put exactly that item on the
        /// character, so a refusal, a throw or a replaced root before that
        /// point can never leave the item in neither place. A failure after the
        /// carry and before the inventory removal leaves the item carried and
        /// still a marked row. The next admitted save removes that row; if the
        /// item is dropped first, the row is a duplicate, which is the accepted
        /// failure for an unknown outcome.
        /// </summary>
        private sealed class RestoreState
        {
            internal MainGame Game;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal List<Item> Inventory;
            internal BaseCharacterComponent Character;
            internal Item Marked;
            internal OnlineCoopManager Online;
            internal SteamLobbyManager Lobby;
            internal bool OnlineEnabledAtCapture;
            internal bool InLobbyAtCapture;
            internal bool SessionActiveAtCapture;
            internal bool OnlineAuthority;
            internal ulong LobbyId;
            internal ActorOperationSessionBinding ActorSession;
            internal SteamIdCharacterHandle ActorHandle;
            internal CharacterHandleContinuation Continuation;
            internal CharacterActorContext ActorContext;
            internal PlayerComponent RegisteredLocalPlayerComponent;
            internal WorldGameObject RegisteredLocalPlayer;
        }

        /// <summary>
        /// After the game finishes loading and is fully initialized, check if the player's
        /// inventory contains a marked overhead item and restore it to the carried position.
        /// 
        /// OnGameStartedPlaying fires after:
        /// - Scene restored
        /// - Player spawned with inventory
        /// - All WGOs initialized
        /// - HUD opened
        /// - Player teleported to spawn point
        /// This is the safest point to call SetOverheadItem.
        ///
        /// The native drop and the native setter run quest and presentation
        /// callbacks, so the pinned game, save, player, inventory, character,
        /// item and (online) local actor are rechecked before every native call
        /// and after each one, and the inventory removal comes last.
        /// </summary>
        [HarmonyPatch(typeof(MainGame), "OnGameStartedPlaying")]
        [HarmonyPostfix]
        public static void RestoreOverheadItem_Postfix()
        {
            try
            {
                if (NativeStartupRuntimeCoordinator.HasActiveFrame)
                {
                    if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                            out JoinerProfileManager profiles,
                            out object receipt, out _))
                        return;
                    if (profiles.IsTypedNativeStartupReceipt(receipt))
                        return;
                }

                var state = new RestoreState();
                if (!TryCaptureRestoreRoots(state)) return;

                // Find any item marked as overhead
                state.Marked = FindMarkedOverheadItem(state.Inventory);
                if (state.Marked == null) return;

                if (!TryCaptureRestoreAuthority(state))
                {
                    RestoreRefused(state, "the local actor or session binding is unavailable");
                    return;
                }
                if (!IsRestoreCurrent(state))
                {
                    RestoreRefused(state, "the captured save, player or carried item changed");
                    return;
                }

                // Drop any existing overhead item first (shouldn't happen, but be safe).
                // The log line and the drop can both run callbacks, so the pinned
                // roots are rechecked after each and again right before the carry.
                if (state.Character.has_overhead)
                {
                    CoopMod.Logger.LogWarning("[OverheadSave] Player already has overhead item during restore — dropping it first");
                    if (!IsRestoreCurrent(state))
                    {
                        RestoreRefused(state, "the captured roots changed before the native drop");
                        return;
                    }
                    state.Character.DropOverheadItem(false);
                    if (state.Character.has_overhead)
                    {
                        RestoreRefused(state, "the character still carries an item after the native drop");
                        return;
                    }
                }
                if (!IsRestoreCurrent(state))
                {
                    RestoreRefused(state, "the captured roots changed before the native carry");
                    return;
                }

                // Restore the carried item. The inventory row and its marker stay
                // untouched until the carry is confirmed below.
                Exception setFailure = null;
                try
                {
                    state.Character.SetOverheadItem(state.Marked);
                }
                catch (Exception ex)
                {
                    setFailure = ex;
                }

                if (!IsRestoreCurrent(state))
                {
                    RestoreStoppedAfterCarry(state, "the captured roots changed during the native carry");
                    return;
                }
                if (!ReferenceEquals(state.Character.GetOverheadItem(), state.Marked))
                {
                    RestoreRefused(state, setFailure == null
                        ? "the native carry did not take this item"
                        : "the native carry threw before taking this item: " + setFailure.Message);
                    return;
                }
                if (setFailure != null)
                {
                    CoopMod.Logger.LogWarning(
                        "[OverheadSave] The native carry threw after taking the item; completing the move: " +
                        setFailure.Message);
                }

                // Warning sinks can run callbacks too. Revalidate the captured
                // save/session roots and the exact held item after the log, so a
                // logger that replaces or clears the carry cannot make us remove
                // the only live inventory row for it.
                if (!IsRestoreCurrent(state))
                {
                    RestoreStoppedAfterCarry(state,
                        "the captured roots changed while reporting the native carry failure");
                    return;
                }
                if (!ReferenceEquals(state.Character.GetOverheadItem(), state.Marked))
                {
                    RestoreStoppedAfterCarry(state,
                        "the character no longer carries this exact item after reporting the native carry failure");
                    return;
                }

                // The carry is confirmed: now the inventory row can go, then the marker.
                if (!TryRemoveExact(state))
                {
                    CoopMod.Logger.LogWarning(
                        "[OverheadSave] Restored item is carried but its inventory row could not be removed; keeping both");
                    return;
                }
                state.Marked.SetParam(OVERHEAD_MARKER_PARAM, 0f);

                var overheadItem = state.Marked;
                CoopMod.Logger.LogInfo($"[OverheadSave] Restored overhead item '{overheadItem.id}' after load");
                
                if (overheadItem.id == "body" && overheadItem.inventory != null)
                {
                    var parts = overheadItem.inventory
                        .Where(p => p != null)
                        .Select(p => p.id);
                    CoopMod.Logger.LogInfo($"[OverheadSave] Body parts: [{string.Join(",", parts)}]");
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[OverheadSave] Error restoring overhead item (the item stays in the inventory; if it was already carried, the next save removes the leftover row): {ex.Message}\n{ex.StackTrace}");
            }
        }

        private static bool TryCaptureRestoreRoots(RestoreState state)
        {
            state.Game = MainGame.me;
            state.Save = state.Game?.save;
            state.Player = state.Game?.player;
            state.PlayerData = state.Player?.data;
            state.Inventory = state.PlayerData?.inventory;
            state.Character = state.Player?.components?.character;
            return state.Game != null && state.Save != null && state.Player != null &&
                state.PlayerData != null && state.Inventory != null && state.Character != null;
        }

        private static Item FindMarkedOverheadItem(List<Item> inventory)
        {
            for (int i = 0; i < inventory.Count; i++)
            {
                Item item = inventory[i];
                if (item != null && item.GetParam(OVERHEAD_MARKER_PARAM, 0f) > 0.5f)
                    return item;
            }
            return null;
        }

        // An online restore pins the local actor's admission and, in a lobby,
        // the exact local actor-operation binding. An offline restore pins that
        // no online session or lobby has begun since capture.
        private static bool TryCaptureRestoreAuthority(RestoreState state)
        {
            state.Online = OnlineCoopManager.Instance;
            state.Lobby = SteamLobbyManager.Instance;
            state.OnlineEnabledAtCapture = state.Online?.IsOnlineCoopEnabled == true;
            state.InLobbyAtCapture = state.Lobby?.IsInLobby == true;
            state.SessionActiveAtCapture = SteamIdCharacterResolver.IsSessionActive;
            state.OnlineAuthority = state.OnlineEnabledAtCapture ||
                state.InLobbyAtCapture || state.SessionActiveAtCapture;
            if (!state.OnlineAuthority) return true;

            state.RegisteredLocalPlayerComponent = state.Online?.LocalPlayerComponent;
            state.RegisteredLocalPlayer = state.RegisteredLocalPlayerComponent?.wgo;

            if (!SteamIdCharacterResolver.TryResolveLocal(out state.ActorHandle, out _) ||
                !SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    state.ActorHandle, out WorldGameObject resolvedPlayer, out _) ||
                !ReferenceEquals(resolvedPlayer, state.Player) ||
                !SteamIdCharacterResolver.TryCapture(state.ActorHandle,
                    out state.Continuation, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(state.ActorHandle,
                    out state.ActorContext, out _))
            {
                return false;
            }

            if (state.InLobbyAtCapture)
            {
                state.LobbyId = state.Lobby.CurrentLobbyID.m_SteamID;
                if (state.LobbyId == 0UL ||
                    !ActorOperationSession.TryGetLobbyBinding(state.LobbyId, out state.ActorSession) ||
                    state.ActorSession == null ||
                    state.ActorSession.LocalActorSteamId != state.ActorHandle.SteamId)
                {
                    return false;
                }
            }
            return IsRestoreAuthorityCurrent(state);
        }

        private static bool IsRestoreCurrent(RestoreState state)
        {
            if (state == null) return false;
            MainGame game = MainGame.me;
            // The Unity null comparisons reject a destroyed object whose managed
            // reference is still held.
            if (state.Game == null || state.Player == null || state.Character == null ||
                state.Save == null || state.PlayerData == null || state.Inventory == null ||
                state.Marked == null ||
                !ReferenceEquals(game, state.Game) ||
                !ReferenceEquals(game.save, state.Save) ||
                !ReferenceEquals(game.player, state.Player) ||
                !ReferenceEquals(state.Player.data, state.PlayerData) ||
                !ReferenceEquals(state.PlayerData.inventory, state.Inventory) ||
                !ReferenceEquals(state.Player.components?.character, state.Character) ||
                state.Marked.GetParam(OVERHEAD_MARKER_PARAM, 0f) <= 0.5f ||
                IndexOfExact(state.Inventory, state.Marked) < 0)
            {
                return false;
            }
            return IsRestoreAuthorityCurrent(state);
        }

        private static bool IsRestoreAuthorityCurrent(RestoreState state)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (!ReferenceEquals(online, state.Online) ||
                !ReferenceEquals(lobby, state.Lobby) ||
                (online?.IsOnlineCoopEnabled == true) != state.OnlineEnabledAtCapture ||
                (lobby?.IsInLobby == true) != state.InLobbyAtCapture ||
                SteamIdCharacterResolver.IsSessionActive != state.SessionActiveAtCapture)
            {
                return false;
            }
            if (!state.OnlineAuthority) return true;

            if (state.ActorHandle == null || state.Continuation == null ||
                state.ActorContext == null ||
                !state.ActorContext.TryResume(out SteamIdCharacterHandle resumed, out _) ||
                !ReferenceEquals(resumed, state.ActorHandle) ||
                !ReferenceEquals(state.Continuation.Handle, state.ActorHandle) ||
                state.Continuation.SessionGeneration != state.ActorContext.SessionGeneration ||
                state.Continuation.AdmissionGeneration != state.ActorContext.AdmissionGeneration ||
                !SteamIdCharacterResolver.IsPassivelyCurrent(
                    state.ActorHandle, state.Continuation,
                    state.Continuation.SessionGeneration) ||
                !ReferenceEquals(online?.LocalPlayerComponent,
                    state.RegisteredLocalPlayerComponent) ||
                !ReferenceEquals(state.RegisteredLocalPlayerComponent?.wgo,
                    state.RegisteredLocalPlayer) ||
                (state.OnlineEnabledAtCapture &&
                    !ReferenceEquals(state.RegisteredLocalPlayer, state.Player)))
            {
                return false;
            }
            if (!state.InLobbyAtCapture) return true;

            return lobby.CurrentLobbyID.m_SteamID == state.LobbyId &&
                ActorOperationSession.TryGetLobbyBinding(state.LobbyId,
                    out ActorOperationSessionBinding currentSession) &&
                ReferenceEquals(currentSession, state.ActorSession);
        }

        // Exact reference lookup: Item equality can match a different row.
        private static int IndexOfExact(List<Item> inventory, Item item)
        {
            for (int i = 0; i < inventory.Count; i++)
            {
                if (ReferenceEquals(inventory[i], item)) return i;
            }
            return -1;
        }

        private static bool TryRemoveExact(RestoreState state)
        {
            if (!IsRestoreCurrent(state))
                return false;
            int index = IndexOfExact(state.Inventory, state.Marked);
            if (index < 0) return false;
            state.Inventory.RemoveAt(index);
            return true;
        }

        private static void RestoreRefused(RestoreState state, string reason)
        {
            LogWarningSafely("[OverheadSave] Restore of '" + (state?.Marked?.id ?? "<unknown>") +
                "' refused: " + reason +
                ". The item stays in the inventory with its marker; the next load retries.");
        }

        // After the native carry the item can be on the character while its
        // marked row is still in the inventory. Nothing is lost; the save
        // prefix removes that row from the live inventory at the next save.
        private static void RestoreStoppedAfterCarry(RestoreState state, string reason)
        {
            LogWarningSafely("[OverheadSave] Restore of '" + (state?.Marked?.id ?? "<unknown>") +
                "' stopped after the native carry: " + reason +
                ". Its inventory row and marker were left in place. If the character now carries " +
                "the item, the next save removes that row; dropping the item before then leaves a duplicate.");
        }
    }
}
