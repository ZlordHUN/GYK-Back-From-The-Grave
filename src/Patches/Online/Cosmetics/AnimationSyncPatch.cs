using HarmonyLib;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>Observe completed native transitions; publication owns retry and ordering.</summary>
    [HarmonyPatch]
    public static class AnimationSyncPatch
    {
        [HarmonyPatch(typeof(BaseCharacterComponent), "SetAnimationState")]
        [HarmonyPrefix]
        public static void SetAnimationState_Prefix(BaseCharacterComponent __instance, out object __state)
        {
            __state = OnlineCoopManager.Instance?.CaptureAnimationChange(__instance);
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), "SetAnimationState")]
        [HarmonyPostfix]
        public static void SetAnimationState_Postfix(BaseCharacterComponent __instance, CharAnimState state,
            ItemDefinition.ItemType item_type, object __state, bool __runOriginal)
        {
            OnlineCoopManager.Instance?.CompleteAnimationChange(__instance, (int)state, (int)item_type, __state, __runOriginal);
        }

        public static void Reset() { OnlineCoopManager.Instance?.ResetAnimationPublication(); }

        [HarmonyPatch(typeof(ToolComponent), "StopUsingTool")]
        [HarmonyPrefix]
        public static void StopUsingTool_Prefix(ToolComponent __instance, bool work_holded,
            bool stop_working_really, out object __state)
        {
            // Held animation loops are one action, not a stop/start per frame.
            __state = work_holded && !stop_working_really ? null :
                OnlineCoopManager.Instance?.CaptureAnimationToolStop(__instance);
        }

        [HarmonyPatch(typeof(ToolComponent), "StopUsingTool")]
        [HarmonyPostfix]
        public static void StopUsingTool_Postfix(ToolComponent __instance, object __state, bool __runOriginal)
        {
            OnlineCoopManager.Instance?.CompleteAnimationToolStop(__instance, __state, __runOriginal);
        }
    }
}
