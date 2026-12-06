using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(EventDelegate), "Cache")]
    internal static class ItemCellHoverBindingPatches
    {
        // A logged item-cell event names a nonexistent method.
        // Repair that binding only; do not introduce Unity's every-frame
        // OnMouseOver message or alter another component's legitimate handler.
        [HarmonyPrefix]
        internal static void Prefix(EventDelegate __instance, bool ___mRawDelegate,
            EventDelegate.Callback ___mCachedCallback, EventDelegate.Parameter[] ___mParameters)
        {
            if (__instance == null || ___mRawDelegate || ___mCachedCallback != null ||
                (___mParameters != null && ___mParameters.Length != 0)) return;
            var target = __instance.target;
            if (target != null && target.GetType() == typeof(BaseItemCellGUI) &&
                __instance.methodName == "OnMouseOver")
                __instance.methodName = nameof(BaseItemCellGUI.OnMouseOvered);
        }
    }
}
