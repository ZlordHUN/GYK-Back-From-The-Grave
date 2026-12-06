using HarmonyLib;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Exact-local admission and invocation fences for online interaction activity.
    /// Kept separate from unrelated sleep, quest and UI hooks for executable boundary tests.
    /// </summary>
    public static partial class OnlineInteractionPatches
    {
        private static readonly System.Reflection.FieldInfo NearestHasInteractionField =
            AccessTools.Field(typeof(InteractionComponent), "_nearest_has_interaction");

        [HarmonyPatch(typeof(InteractionComponent), "UpdateComponent")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool UpdateComponent_Prefix(
            InteractionComponent __instance,
            out OnlineLocalActivityInvocation __state)
        {
            __state = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            WorldGameObject actor = __instance?.wgo;
            if (OnlineLocalActivityLease.HasCurrentInvocation)
            {
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                    actor == null || !actor.is_player ||
                    !OnlineLocalActivityLease.TryGetCurrentInvocation(
                        actor, __instance, null, out OnlineLocalActivityLease nestedLease))
                {
                    return false;
                }

                __state = OnlineLocalActivityLease.BeginInvocation(nestedLease);
                return true;
            }

            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (actor != null && !actor.is_player)
                return true;

            if (!OnlineLocalActivityLease.TryCapture(
                    onlineCoop,
                    actor,
                    __instance,
                    null,
                    out OnlineLocalActivityLease lease))
            {
                // Refused proxy/unknown player state is intentionally frozen.
                // Clearing it could unprepare a local shared interaction target.
                return false;
            }

            __state = OnlineLocalActivityLease.BeginInvocation(lease);
            return true;
        }

        [HarmonyPatch(typeof(InteractionComponent), "UpdateComponent")]
        [HarmonyPostfix]
        internal static void UpdateComponent_Postfix(
            InteractionComponent __instance,
            OnlineLocalActivityInvocation __state,
            bool __runOriginal)
        {
            OnlineLocalActivityLease lease = __state?.Lease;
            if (!__runOriginal || lease == null ||
                !lease.IsCurrent(__instance?.wgo, __instance, null))
            {
                return;
            }

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            PlayerTradeManager trade = PlayerTradeManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled || trade == null)
                return;

            // Player avatars are not part of vanilla's interaction collision list.
            // Resolve them after every local interaction update, including the
            // vanilla early-return path when that collision list is empty. Any
            // ordinary world interaction wins; player trading is only a fallback.
            WorldGameObject ordinaryTarget = __instance.nearest;
            if (ordinaryTarget != null &&
                !trade.IsInteractionPromptTarget(ordinaryTarget))
            {
                if (lease.IsCurrent(__instance?.wgo, __instance, null))
                    trade.ClearInteractionPrompt();
                return;
            }

            if (!lease.IsCurrent(__instance?.wgo, __instance, null))
                return;

            if (trade.TrySelectInteractionTarget(
                    __instance,
                    out WorldGameObject tradeTarget,
                    out CSteamID tradeTargetSteamId))
            {
                if (!lease.IsCurrent(__instance?.wgo, __instance, null))
                    return;

                __instance.nearest = tradeTarget;
                NearestHasInteractionField?.SetValue(__instance, true);
                lease.Character.wgo_hilighted_for_work = null;
                trade.ShowInteractionPrompt(tradeTarget, tradeTargetSteamId);
                return;
            }

            if (lease.IsCurrent(__instance?.wgo, __instance, null))
                trade.ClearInteractionPrompt();
        }

        [HarmonyPatch(typeof(InteractionComponent), "UpdateComponent")]
        [HarmonyFinalizer]
        internal static System.Exception UpdateComponent_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }

        /// <summary>
        /// Admit only the exact local player to vanilla's native nearest search.
        /// The native method owns moving behavior, cleanup and target preparation.
        /// </summary>
        [HarmonyPatch(typeof(InteractionComponent), "UpdateInteractionNearest")]
        [HarmonyPrefix]
        internal static bool UpdateInteractionNearest_Prefix(
            InteractionComponent __instance,
            out OnlineLocalActivityInvocation __state)
        {
            __state = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            WorldGameObject actor = __instance?.wgo;
            if (OnlineLocalActivityLease.HasCurrentInvocation)
            {
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                    actor == null || !actor.is_player)
                {
                    return false;
                }

                if (!OnlineLocalActivityLease.TryGetCurrentInvocation(
                        actor, __instance, null,
                        out OnlineLocalActivityLease nestedLease))
                {
                    return false;
                }

                __state = OnlineLocalActivityLease.BeginInvocation(nestedLease);
                return true;
            }

            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (actor != null && !actor.is_player)
                return true;

            if (!OnlineLocalActivityLease.TryCapture(
                    onlineCoop,
                    actor,
                    __instance,
                    null,
                    out OnlineLocalActivityLease lease))
            {
                // Leave proxy nearest/collision state untouched. Native cleanup
                // would mutate shared interaction UI and drop targets.
                return false;
            }

            if (!lease.IsCurrent(actor, __instance, null))
                return false;

            __state = OnlineLocalActivityLease.BeginInvocation(lease);

            // Native owns the nearest search, moving behavior, target cleanup,
            // and the empty-collision early return.
            return true;
        }

        [HarmonyPatch(typeof(InteractionComponent), "UpdateInteractionNearest")]
        [HarmonyFinalizer]
        internal static System.Exception UpdateInteractionNearest_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }

        /// <summary>
        /// A remote avatar is not a vanilla interactable, and pickup handling runs
        /// before InteractionComponent.Interact. Consume the bound interaction key
        /// here when the current deterministic proximity target is another player.
        /// This also covers controller A through the game's GameKey binding.
        /// </summary>
        [HarmonyPatch(typeof(BaseCharacterComponent), "ProcessInteraction")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool ProcessInteraction_Prefix(
            BaseCharacterComponent __instance,
            ref bool __result,
            out OnlineLocalActivityInvocation __state)
        {
            __state = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            if (hasInvocation &&
                (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled))
            {
                __result = false;
                return false;
            }

            if (!hasInvocation &&
                (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled))
            {
                return true;
            }

            WorldGameObject actor = __instance?.wgo;
            if (hasInvocation && (actor == null || !actor.is_player))
            {
                __result = false;
                return false;
            }
            if (!hasInvocation && actor != null && !actor.is_player)
                return true;

            OnlineLocalActivityLease lease = null;
            if (hasInvocation)
            {
                if (!OnlineLocalActivityLease.TryGetCurrentInvocation(
                        actor, null, __instance, out lease))
                {
                    __result = false;
                    return false;
                }
            }
            else if (!OnlineLocalActivityLease.TryCapture(
                         onlineCoop,
                         actor,
                         null,
                         __instance,
                         out lease))
            {
                __result = false;
                return false;
            }

            __state = OnlineLocalActivityLease.BeginInvocation(lease);
            if (!LazyInput.GetKeyDown(GameKey.Interaction))
                return true;

            if (!lease.IsCurrent(actor, null, __instance))
            {
                __result = false;
                return false;
            }

            bool handled = PlayerTradeManager.Instance?.TryHandleInteraction(
                lease.Interaction) == true;
            if (!lease.IsCurrent(actor, null, __instance))
            {
                __result = false;
                return false;
            }

            if (!handled)
                return true;

            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), "ProcessInteraction")]
        [HarmonyFinalizer]
        internal static System.Exception ProcessInteraction_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }

        /// <summary>
        /// Admit the exact local caller before trade handlers or other Harmony
        /// observers can act on an online player interaction.
        /// </summary>
        [HarmonyPatch(typeof(InteractionComponent), "Interact")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        internal static bool Interact_Prefix(
            InteractionComponent __instance,
            ref bool __result,
            out OnlineLocalActivityInvocation __state)
        {
            __state = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            if (hasInvocation &&
                (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled))
            {
                __result = false;
                return false;
            }

            if (!hasInvocation &&
                (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled))
            {
                if (PlayerTradeManager.Instance?.TryHandleInteraction(__instance) == true)
                {
                    __result = true;
                    return false;
                }

                return true;
            }

            WorldGameObject actor = __instance?.wgo;
            if (hasInvocation && (actor == null || !actor.is_player))
            {
                __result = false;
                return false;
            }
            if (!hasInvocation && actor != null && !actor.is_player)
                return true;

            OnlineLocalActivityLease lease = null;
            if (hasInvocation)
            {
                if (!OnlineLocalActivityLease.TryGetCurrentInvocation(
                        actor, __instance, null, out lease))
                {
                    __result = false;
                    return false;
                }
            }
            else if (!OnlineLocalActivityLease.TryCapture(
                         onlineCoop,
                         actor,
                         __instance,
                         null,
                         out lease))
            {
                __result = false;
                return false;
            }

            __state = OnlineLocalActivityLease.BeginInvocation(lease);
            bool handled = PlayerTradeManager.Instance?.TryHandleInteraction(
                __instance) == true;
            if (!lease.IsCurrent(actor, __instance, null))
            {
                __result = false;
                return false;
            }

            if (!handled)
                return true;

            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(InteractionComponent), "Interact")]
        [HarmonyFinalizer]
        internal static System.Exception Interact_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }
    }
}
