using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Exact-local synchronous online activity guards for the small set of
    /// LocalCoopDialogue observers that also run after another Harmony prefix
    /// returns false. These scopes do not authorize asynchronous work.
    /// </summary>
    public partial class LocalCoopDialoguePatches
    {
        internal static bool TrySetCurrentInteractingPlayer(
            WorldGameObject player,
            InteractionComponent interaction,
            BaseCharacterComponent character,
            OnlineLocalActivityLease lease)
        {
            if (lease == null ||
                !lease.IsCurrent(player, interaction, character))
            {
                return false;
            }

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            var manager = LocalCoopManager.Instance;
            string playerName = player == manager?.Player1?.wgo
                ? "P1"
                : (player == manager?.Player2?.wgo ? "P2" : "unknown");
            CoopMod.Logger.LogInfo($"[LocalCoopDialogue] SetCurrentInteractingPlayer: {playerName}");
            if (!lease.IsCurrent(player, interaction, character) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            CurrentInteractingPlayer = player;
            _interactionStartTime = Time.time;
            return true;
        }

        internal static bool CanContinueUnleasedPlayerActivity(
            WorldGameObject actor,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry)
        {
            if (ReferenceEquals(actor, null))
                return true;

            // Do not confuse a destroyed Unity wrapper with a managed absence.
            if (actor == null)
                return false;

            if (!actor.is_player)
                return true;

            if (onlineEnabledAtEntry)
                return false;

            OnlineCoopManager currentManager = OnlineCoopManager.Instance;
            if (!ReferenceEquals(currentManager, onlineManagerAtEntry))
                return false;

            return ReferenceEquals(onlineManagerAtEntry, null) ||
                (onlineManagerAtEntry != null &&
                 !onlineManagerAtEntry.IsOnlineCoopEnabled);
        }

        internal static bool TrySetOfflineCurrentInteractingPlayer(
            LocalCoopManager manager,
            WorldGameObject player,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry)
        {
            if (manager == null || !manager.IsLocalCoopEnabled ||
                !CanContinueUnleasedPlayerActivity(
                    player, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager))
            {
                return false;
            }

            WorldGameObject player1 = manager.Player1?.wgo;
            WorldGameObject player2 = manager.Player2?.wgo;
            if (!ReferenceEquals(player, player1) && !ReferenceEquals(player, player2))
                return false;

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            string playerName = ReferenceEquals(player, player1) ? "P1" : "P2";
            CoopMod.Logger.LogInfo(
                $"[LocalCoopDialogue] SetCurrentInteractingPlayer: {playerName}");

            if (!CanContinueUnleasedPlayerActivity(
                    player, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !manager.IsLocalCoopEnabled ||
                !ReferenceEquals(manager.Player1?.wgo, player1) ||
                !ReferenceEquals(manager.Player2?.wgo, player2) ||
                (!ReferenceEquals(player, player1) && !ReferenceEquals(player, player2)) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            CurrentInteractingPlayer = player;
            _interactionStartTime = Time.time;
            return true;
        }

        internal static bool TryClearOfflineCurrentInteractingPlayer(
            WorldGameObject actor,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry)
        {
            if (!CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry))
            {
                return false;
            }

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            if (previousInteractingPlayer != null || previousLastDialoguePlayer != null)
            {
                CoopMod.Logger.LogInfo(
                    $"[LocalCoopDialogue] ClearCurrentInteractingPlayer: was CurrentInteracting={previousInteractingPlayer != null}, wasLastDialogue={previousLastDialoguePlayer != null}");
            }

            if (!CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            CurrentInteractingPlayer = null;
            Player2InputPatches.LastDialogueInputPlayer = null;
            _interactionStartTime = 0f;
            return true;
        }

        internal static bool CheckInteractionTimeout(
            OnlineLocalActivityLease lease,
            WorldGameObject actor,
            BaseCharacterComponent character,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry)
        {
            if (lease == null)
            {
                if (!ReferenceEquals(actor, null) && actor == null)
                    return false;

                if (actor != null && actor.is_player)
                    return TryCheckOfflineInteractionTimeout(
                        actor, onlineManagerAtEntry, onlineEnabledAtEntry);

                CheckInteractionTimeout();
                return true;
            }

            if (!lease.IsCurrent(actor, null, character) ||
                CurrentInteractingPlayer == null ||
                Time.time - _interactionStartTime <= INTERACTION_TIMEOUT_SECONDS)
            {
                return lease.IsCurrent(actor, null, character);
            }

            TryClearCurrentInteractingPlayer(
                lease,
                actor,
                null,
                character,
                $"[LocalCoopDialogue] Interaction timeout - clearing CurrentInteractingPlayer after {INTERACTION_TIMEOUT_SECONDS}s");
            return lease.IsCurrent(actor, null, character);
        }

        private static bool TryCheckOfflineInteractionTimeout(
            WorldGameObject actor,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry)
        {
            if (!CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry))
            {
                return false;
            }

            if (CurrentInteractingPlayer == null ||
                Time.time - _interactionStartTime <= INTERACTION_TIMEOUT_SECONDS)
            {
                return true;
            }

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            CoopMod.Logger.LogInfo(
                $"[LocalCoopDialogue] Interaction timeout - clearing CurrentInteractingPlayer after {INTERACTION_TIMEOUT_SECONDS}s");

            if (!CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            CurrentInteractingPlayer = null;
            Player2InputPatches.LastDialogueInputPlayer = null;
            _interactionStartTime = 0f;
            return true;
        }

        internal static bool TryClearCurrentInteractingPlayer(
            OnlineLocalActivityLease lease,
            WorldGameObject actor,
            InteractionComponent interaction,
            BaseCharacterComponent character,
            string message)
        {
            if (lease == null ||
                !lease.IsCurrent(actor, interaction, character))
            {
                return false;
            }

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            if (previousInteractingPlayer != null || previousLastDialoguePlayer != null)
                CoopMod.Logger.LogInfo(message);

            if (!lease.IsCurrent(actor, interaction, character) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            CurrentInteractingPlayer = null;
            Player2InputPatches.LastDialogueInputPlayer = null;
            _interactionStartTime = 0f;
            return true;
        }

        internal static bool TryGetOnlineLocalActivity(
            WorldGameObject actor,
            InteractionComponent interaction,
            BaseCharacterComponent character,
            out OnlineLocalActivityLease lease)
        {
            lease = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            if (hasInvocation)
            {
                return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled &&
                    actor != null && actor.is_player &&
                    OnlineLocalActivityLease.TryGetCurrentInvocation(
                        actor, interaction, character, out lease);
            }

            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (actor == null)
                return false;
            if (!actor.is_player)
                return true;

            return OnlineLocalActivityLease.TryCapture(
                onlineCoop, actor, interaction, character, out lease);
        }

        internal static bool TryRecordOnlineZonePlayer(
            LocalCoopManager manager,
            WorldGameObject player,
            Collider2D collision,
            GameObject collisionObject,
            OnlineLocalActivityLease lease,
            string message)
        {
            if (manager == null || !manager.IsLocalCoopEnabled ||
                lease == null || !lease.IsCurrent(player) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !IsCurrentZoneCollision(collision, collisionObject, player))
            {
                return false;
            }

            WorldGameObject player1 = manager.Player1?.wgo;
            WorldGameObject player2 = manager.Player2?.wgo;
            if (!ReferenceEquals(player, player1) && !ReferenceEquals(player, player2))
                return false;

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            CoopMod.Logger.LogInfo(message);

            if (!lease.IsCurrent(player) ||
                !manager.IsLocalCoopEnabled ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !ReferenceEquals(manager.Player1?.wgo, player1) ||
                !ReferenceEquals(manager.Player2?.wgo, player2) ||
                (!ReferenceEquals(player, player1) &&
                 !ReferenceEquals(player, player2)) ||
                !IsCurrentZoneCollision(collision, collisionObject, player) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime ||
                !lease.IsCurrent(player))
            {
                return false;
            }

            CurrentInteractingPlayer = player;
            Player2InputPatches.LastDialogueInputPlayer = player;
            _interactionStartTime = Time.time;
            return true;
        }

        internal static bool TryRecordOfflineZonePlayer(
            LocalCoopManager manager,
            WorldGameObject player,
            Collider2D collision,
            GameObject collisionObject,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry,
            string zoneMessage)
        {
            if (manager == null || !manager.IsLocalCoopEnabled ||
                !CanContinueUnleasedPlayerActivity(
                    player, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !IsCurrentZoneCollision(collision, collisionObject, player))
            {
                return false;
            }

            WorldGameObject player1 = manager.Player1?.wgo;
            WorldGameObject player2 = manager.Player2?.wgo;
            if (!ReferenceEquals(player, player1) && !ReferenceEquals(player, player2))
                return false;

            WorldGameObject previousInteractingPlayer = CurrentInteractingPlayer;
            WorldGameObject previousLastDialoguePlayer =
                Player2InputPatches.LastDialogueInputPlayer;
            float previousStartTime = _interactionStartTime;
            string playerName = ReferenceEquals(player, player1) ? "P1" : "P2";
            CoopMod.Logger.LogInfo(
                $"[LocalCoopDialogue] SetCurrentInteractingPlayer: {playerName}");

            if (!IsCurrentOfflineZoneRecord(
                    manager, player, player1, player2, collision, collisionObject,
                    onlineManagerAtEntry, onlineEnabledAtEntry,
                    previousInteractingPlayer, previousLastDialoguePlayer,
                    previousStartTime))
            {
                return false;
            }

            CoopMod.Logger.LogInfo(zoneMessage);
            if (!IsCurrentOfflineZoneRecord(
                    manager, player, player1, player2, collision, collisionObject,
                    onlineManagerAtEntry, onlineEnabledAtEntry,
                    previousInteractingPlayer, previousLastDialoguePlayer,
                    previousStartTime))
            {
                return false;
            }

            CurrentInteractingPlayer = player;
            Player2InputPatches.LastDialogueInputPlayer = player;
            _interactionStartTime = Time.time;
            return true;
        }

        private static bool IsCurrentOfflineZoneRecord(
            LocalCoopManager manager,
            WorldGameObject player,
            WorldGameObject player1,
            WorldGameObject player2,
            Collider2D collision,
            GameObject collisionObject,
            OnlineCoopManager onlineManagerAtEntry,
            bool onlineEnabledAtEntry,
            WorldGameObject previousInteractingPlayer,
            WorldGameObject previousLastDialoguePlayer,
            float previousStartTime)
        {
            if (!CanContinueUnleasedPlayerActivity(
                    player, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !manager.IsLocalCoopEnabled ||
                !ReferenceEquals(manager.Player1?.wgo, player1) ||
                !ReferenceEquals(manager.Player2?.wgo, player2) ||
                (!ReferenceEquals(player, player1) && !ReferenceEquals(player, player2)) ||
                !IsCurrentZoneCollision(collision, collisionObject, player) ||
                !CanContinueUnleasedPlayerActivity(
                    player, onlineManagerAtEntry, onlineEnabledAtEntry) ||
                !ReferenceEquals(LocalCoopManager.Instance, manager) ||
                !manager.IsLocalCoopEnabled ||
                !ReferenceEquals(manager.Player1?.wgo, player1) ||
                !ReferenceEquals(manager.Player2?.wgo, player2) ||
                !ReferenceEquals(CurrentInteractingPlayer, previousInteractingPlayer) ||
                !ReferenceEquals(
                    Player2InputPatches.LastDialogueInputPlayer,
                    previousLastDialoguePlayer) ||
                _interactionStartTime != previousStartTime)
            {
                return false;
            }

            return true;
        }

        private static bool IsCurrentZoneCollision(
            Collider2D collision,
            GameObject collisionObject,
            WorldGameObject player)
        {
            return collision != null && collisionObject != null &&
                ReferenceEquals(collision.gameObject, collisionObject) &&
                ReferenceEquals(
                    collisionObject.GetComponentInParent<WorldGameObject>(), player);
        }
    }

    /// <summary>
    /// Local-co-op dialogue ownership observer for BaseCharacterComponent.ProcessInteraction.
    /// </summary>
    [HarmonyPatch(typeof(BaseCharacterComponent), "ProcessInteraction")]
    public class ProcessInteraction_Patch
    {
        private static float lastBlockedLogTime = 0f;
        private const float LOG_DEBOUNCE_SECONDS = 5f;

        [HarmonyPrefix]
        internal static bool Prefix(
            BaseCharacterComponent __instance,
            ref bool __result,
            out OnlineLocalActivityInvocation __state,
            bool __runOriginal)
        {
            __state = null;
            if (!__runOriginal)
                return true;

            WorldGameObject actor = __instance?.wgo;
            OnlineCoopManager onlineManagerAtEntry = OnlineCoopManager.Instance;
            bool onlineEnabledAtEntry = onlineManagerAtEntry != null &&
                onlineManagerAtEntry.IsOnlineCoopEnabled;
            if (!LocalCoopDialoguePatches.TryGetOnlineLocalActivity(
                    actor, null, __instance,
                    out OnlineLocalActivityLease onlineLease))
            {
                __result = false;
                return false;
            }

            if (onlineLease != null &&
                !onlineLease.IsCurrent(actor, null, __instance))
            {
                __result = false;
                return false;
            }

            if (onlineLease != null)
                __state = OnlineLocalActivityLease.BeginInvocation(onlineLease);

            var manager = LocalCoopManager.Instance;
            if (manager == null || !manager.IsLocalCoopEnabled)
            {
                if (onlineLease == null &&
                    !LocalCoopDialoguePatches.CanContinueUnleasedPlayerActivity(
                        actor, onlineManagerAtEntry, onlineEnabledAtEntry))
                {
                    __result = false;
                    return false;
                }

                return true;
            }

            if (!LocalCoopDialoguePatches.CheckInteractionTimeout(
                    onlineLease, actor, __instance,
                    onlineManagerAtEntry, onlineEnabledAtEntry))
            {
                __result = false;
                return false;
            }

            if (onlineLease != null &&
                !onlineLease.IsCurrent(actor, null, __instance))
            {
                __result = false;
                return false;
            }

            if (LocalCoopDialoguePatches.IsAnyPlayerInDialogue())
            {
                if (LocalCoopDialoguePatches.CurrentInteractingPlayer != null)
                {
                    if (__instance.wgo != LocalCoopDialoguePatches.CurrentInteractingPlayer)
                    {
                        if (UnityEngine.Time.time - lastBlockedLogTime > LOG_DEBOUNCE_SECONDS)
                        {
                            CoopMod.Logger.LogInfo($"[LocalCoopDialogue] ProcessInteraction blocked for {__instance.wgo?.obj_id} - another player is in dialogue");
                            lastBlockedLogTime = UnityEngine.Time.time;
                        }
                        __result = false;
                        return false;
                    }
                }
                else if (__instance.wgo == manager.Player2?.wgo)
                {
                    if (UnityEngine.Time.time - lastBlockedLogTime > LOG_DEBOUNCE_SECONDS)
                    {
                        CoopMod.Logger.LogInfo("[LocalCoopDialogue] ProcessInteraction blocked for Player 2 - dialogue/cutscene active");
                        lastBlockedLogTime = UnityEngine.Time.time;
                    }
                    __result = false;
                    return false;
                }
            }

            if (onlineLease == null &&
                !LocalCoopDialoguePatches.CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry))
            {
                __result = false;
                return false;
            }

            return true;
        }

        [HarmonyFinalizer]
        internal static System.Exception Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }
    }

    /// <summary>
    /// Local-co-op dialogue routing observer for InteractionComponent.Interact.
    /// </summary>
    [HarmonyPatch(typeof(InteractionComponent), "Interact")]
    public class InteractionComponent_Interact_Patch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Normal)]
        internal static bool Prefix(
            InteractionComponent __instance,
            ref bool __result,
            out OnlineLocalActivityInvocation __state,
            bool __runOriginal)
        {
            __state = null;
            if (!__runOriginal)
                return true;

            WorldGameObject actor = __instance?.wgo;
            OnlineCoopManager onlineManagerAtEntry = OnlineCoopManager.Instance;
            bool onlineEnabledAtEntry = onlineManagerAtEntry != null &&
                onlineManagerAtEntry.IsOnlineCoopEnabled;
            if (!LocalCoopDialoguePatches.TryGetOnlineLocalActivity(
                    actor, __instance, null,
                    out OnlineLocalActivityLease onlineLease))
            {
                __result = false;
                return false;
            }

            if (onlineLease != null &&
                !onlineLease.IsCurrent(actor, __instance, null))
            {
                __result = false;
                return false;
            }

            if (onlineLease != null)
                __state = OnlineLocalActivityLease.BeginInvocation(onlineLease);

            var manager = LocalCoopManager.Instance;
            if (manager == null || !manager.IsLocalCoopEnabled)
            {
                if (onlineLease != null &&
                    !LocalCoopDialoguePatches.TryClearCurrentInteractingPlayer(
                        onlineLease,
                        actor,
                        __instance,
                        onlineLease.Character,
                        $"[LocalCoopDialogue] ClearCurrentInteractingPlayer: was CurrentInteracting={LocalCoopDialoguePatches.CurrentInteractingPlayer != null}, wasLastDialogue={Player2InputPatches.LastDialogueInputPlayer != null}"))
                {
                    __result = false;
                    return false;
                }
                if (onlineLease == null && actor != null && actor.is_player &&
                    !LocalCoopDialoguePatches.TryClearOfflineCurrentInteractingPlayer(
                        actor, onlineManagerAtEntry, onlineEnabledAtEntry))
                {
                    __result = false;
                    return false;
                }
                if (onlineLease == null && (actor == null || !actor.is_player))
                    LocalCoopDialoguePatches.ClearCurrentInteractingPlayer();

                if (onlineLease == null &&
                    !LocalCoopDialoguePatches.CanContinueUnleasedPlayerActivity(
                        actor, onlineManagerAtEntry, onlineEnabledAtEntry))
                {
                    __result = false;
                    return false;
                }

                return true;
            }

            if (SpeechBubbleGUI.all != null && SpeechBubbleGUI.all.Count > 0)
            {
                CoopMod.Logger.LogInfo("[LocalCoopDialogue] Blocked interaction - speech bubble active (cutscene)");
                __result = false;
                return false;
            }

            if (LocalCoopDialoguePatches.IsAnyPlayerInDialogue() &&
                LocalCoopDialoguePatches.CurrentInteractingPlayer != null &&
                LocalCoopDialoguePatches.CurrentInteractingPlayer != __instance.wgo)
            {
                CoopMod.Logger.LogInfo("[LocalCoopDialogue] Blocked interaction - another player is in dialogue");
                __result = false;
                return false;
            }

            WorldGameObject interactingWgo = actor;
            if (onlineLease != null &&
                !onlineLease.IsCurrent(interactingWgo, __instance, null))
            {
                __result = false;
                return false;
            }

            if (interactingWgo == manager.Player1?.wgo)
            {
                if (onlineLease != null)
                {
                    if (!LocalCoopDialoguePatches.TrySetCurrentInteractingPlayer(
                            manager.Player1.wgo, __instance,
                            onlineLease.Character, onlineLease))
                    {
                        __result = false;
                        return false;
                    }
                }
                else
                {
                    if (!LocalCoopDialoguePatches.TrySetOfflineCurrentInteractingPlayer(
                            manager, manager.Player1.wgo,
                            onlineManagerAtEntry, onlineEnabledAtEntry))
                    {
                        __result = false;
                        return false;
                    }
                }
                CoopMod.Logger.LogInfo("[LocalCoopDialogue] Player 1 initiated interaction");
            }
            else if (interactingWgo == manager.Player2?.wgo)
            {
                if (onlineLease != null)
                {
                    if (!LocalCoopDialoguePatches.TrySetCurrentInteractingPlayer(
                            manager.Player2.wgo, __instance,
                            onlineLease.Character, onlineLease))
                    {
                        __result = false;
                        return false;
                    }
                }
                else
                {
                    if (!LocalCoopDialoguePatches.TrySetOfflineCurrentInteractingPlayer(
                            manager, manager.Player2.wgo,
                            onlineManagerAtEntry, onlineEnabledAtEntry))
                    {
                        __result = false;
                        return false;
                    }
                }
                CoopMod.Logger.LogInfo("[LocalCoopDialogue] Player 2 initiated interaction");
            }

            // SetCurrentInteractingPlayer and the diagnostic above may invoke
            // callbacks. Do not let native Interact continue under a lease that
            // was replaced while those callbacks ran.
            if (onlineLease != null &&
                !onlineLease.IsCurrent(interactingWgo, __instance, null))
            {
                __result = false;
                return false;
            }

            if (onlineLease == null &&
                !LocalCoopDialoguePatches.CanContinueUnleasedPlayerActivity(
                    actor, onlineManagerAtEntry, onlineEnabledAtEntry))
            {
                __result = false;
                return false;
            }

            return true;
        }

        [HarmonyFinalizer]
        internal static System.Exception Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }
    }

    /// <summary>
    /// Tracks which player's InteractionComponent is updating, restoring any
    /// outer tracker marker on ordinary or exceptional return.
    /// </summary>
    [HarmonyPatch(typeof(InteractionComponent), "UpdateComponent")]
    public class InteractionComponent_UpdateComponent_Tracker
    {
        internal struct InvocationState
        {
            internal WorldGameObject Player;
            internal WorldGameObject PreviousPlayer;
            internal bool Entered;
        }

        [HarmonyPrefix]
        internal static void Prefix(
            InteractionComponent __instance,
            out InvocationState __state,
            bool __runOriginal)
        {
            __state = default(InvocationState);
            if (!__runOriginal)
                return;

            WorldGameObject player = __instance?.wgo;
            if (player == null || !player.is_player)
                return;

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            if (hasInvocation ||
                (onlineCoop != null && onlineCoop.IsOnlineCoopEnabled))
            {
                OnlineLocalActivityLease lease = null;
                bool authorized = onlineCoop != null &&
                    onlineCoop.IsOnlineCoopEnabled &&
                    (hasInvocation
                        ? OnlineLocalActivityLease.TryGetCurrentInvocation(
                            player, __instance, null, out lease)
                        : OnlineLocalActivityLease.TryCapture(
                            onlineCoop, player, __instance, null, out lease));
                if (!authorized || lease == null ||
                    !lease.IsCurrent(player, __instance, null))
                {
                    return;
                }
            }

            __state = new InvocationState
            {
                Player = player,
                PreviousPlayer = DropInteractionFix.CurrentUpdatingPlayer,
                Entered = true
            };
            DropInteractionFix.CurrentUpdatingPlayer = player;
        }

        [HarmonyFinalizer]
        internal static System.Exception Finalizer(
            System.Exception __exception,
            InvocationState __state)
        {
            if (__state.Entered &&
                ReferenceEquals(
                    DropInteractionFix.CurrentUpdatingPlayer,
                    __state.Player))
            {
                DropInteractionFix.CurrentUpdatingPlayer = __state.PreviousPlayer;
            }

            return __exception;
        }
    }

    /// <summary>
    /// Records local-co-op zone entry only after OnlineZonePatches admitted the
    /// exact local online actor. Harmony invokes this observer even after another
    /// prefix returns false, so it must verify the inherited invocation itself.
    /// </summary>
    [HarmonyPatch(typeof(GDZone), "OnTriggerEnter2D")]
    public class GDZone_OnTriggerEnter2D_Patch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Normal)]
        internal static void Prefix(Collider2D collision, bool __runOriginal)
        {
            if (!__runOriginal)
                return;

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool onlineEnabledAtEntry = onlineCoop != null &&
                onlineCoop.IsOnlineCoopEnabled;
            OnlineLocalActivityLease onlineLease = null;
            WorldGameObject wgo = null;
            GameObject collisionObject = null;
            if (OnlineLocalActivityLease.HasCurrentInvocation)
            {
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                    collision == null || collision.gameObject == null)
                {
                    return;
                }

                collisionObject = collision.gameObject;
                wgo = collisionObject.GetComponentInParent<WorldGameObject>();
                if (wgo == null || !wgo.is_player ||
                    !OnlineLocalActivityLease.TryGetCurrentInvocation(
                        wgo, null, null, out onlineLease) ||
                    !ReferenceEquals(collision.gameObject, collisionObject) ||
                    !ReferenceEquals(
                        collisionObject.GetComponentInParent<WorldGameObject>(), wgo) ||
                    !onlineLease.IsCurrent(wgo))
                {
                    return;
                }
            }
            else if (onlineCoop != null && onlineCoop.IsOnlineCoopEnabled)
            {
                // This observer runs after false Harmony prefixes as well. An
                // online player without an inherited owner lease must not update
                // local-co-op dialogue markers.
                return;
            }

            var manager = LocalCoopManager.Instance;
            if (manager == null || !manager.IsLocalCoopEnabled || collision == null)
                return;

            if (collisionObject == null)
            {
                collisionObject = collision.gameObject;
                if (collisionObject == null)
                    return;
                wgo = collisionObject.GetComponentInParent<WorldGameObject>();
            }

            if (wgo == null || !wgo.is_player)
                return;

            if (wgo == manager.Player1?.wgo)
            {
                if (onlineLease != null)
                {
                    LocalCoopDialoguePatches.TryRecordOnlineZonePlayer(
                        manager, manager.Player1.wgo, collision, collisionObject,
                        onlineLease,
                        "[LocalCoopDialogue] GDZone: Player 1 entered zone - tracking as interacting player");
                }
                else
                {
                    LocalCoopDialoguePatches.TryRecordOfflineZonePlayer(
                        manager, manager.Player1.wgo, collision, collisionObject,
                        onlineCoop, onlineEnabledAtEntry,
                        "[LocalCoopDialogue] GDZone: Player 1 entered zone - tracking as interacting player");
                }
            }
            else if (wgo == manager.Player2?.wgo)
            {
                if (onlineLease != null)
                {
                    LocalCoopDialoguePatches.TryRecordOnlineZonePlayer(
                        manager, manager.Player2.wgo, collision, collisionObject,
                        onlineLease,
                        "[LocalCoopDialogue] GDZone: Player 2 entered zone - tracking as interacting player");
                }
                else
                {
                    LocalCoopDialoguePatches.TryRecordOfflineZonePlayer(
                        manager, manager.Player2.wgo, collision, collisionObject,
                        onlineCoop, onlineEnabledAtEntry,
                        "[LocalCoopDialogue] GDZone: Player 2 entered zone - tracking as interacting player");
                }
            }
        }
    }
}
