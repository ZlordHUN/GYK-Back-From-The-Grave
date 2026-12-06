using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Flow_SetCustomTag stores WorldGameObject.custom_tag in its native callback, a field store with no method to postfix. The
    // transpiler swaps that one store for a helper with the same stack shape (WorldGameObject, string) -> void. The helper stores
    // the same value, then hands the object and the tag to the scene write capture (decision CS, note d-cov5i). A callback whose
    // shape is not the expected one is left unchanged and diagnosed, so the native node keeps its behaviour.
    [HarmonyPatch]
    internal static class SceneWriteCustomTagPatch
    {
        private const BindingFlags Helper = BindingFlags.Static | BindingFlags.NonPublic;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_SetCustomTag));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            FieldInfo field = typeof(WorldGameObject).GetField("custom_tag", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo helper = typeof(SceneWriteCustomTagPatch).GetMethod(nameof(SetCustomTag), Helper);
            var stores = new List<int>();
            for (int i = 0; i < original.Count; i++)
                if (original[i].opcode == OpCodes.Stfld && field != null && Equals(original[i].operand, field))
                    stores.Add(i);
            if (stores.Count != 1 || helper == null)
            {
                Warn("Expected one native WorldGameObject.custom_tag store; leaving the custom tag flow callback unchanged.");
                return original;
            }

            // The store and the helper take the same two values, and the store's labels and exception blocks stay on the call.
            int store = stores[0];
            var replacement = new CodeInstruction(OpCodes.Call, helper);
            replacement.labels.AddRange(original[store].labels);
            replacement.blocks.AddRange(original[store].blocks);
            original[store] = replacement;
            return original;
        }

        // Same stack as the native store: (WorldGameObject, string) -> void. The store is the native one; the capture follows it.
        private static void SetCustomTag(WorldGameObject target, string tag)
        {
            NativeWgoIdResolver.AssignCustomTag(target, tag);
            SceneWriteFamilyPatches.CustomTagWritten(target, tag);
        }

        private static void Warn(string message)
        {
            try { CoopMod.Logger.LogWarning("[SceneWrite] " + message); }
            catch (System.Exception) { }
        }
    }
}
