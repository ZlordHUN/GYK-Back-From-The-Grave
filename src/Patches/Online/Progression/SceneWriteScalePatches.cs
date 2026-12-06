using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Flow_SetWGOScale sets transform.localScale in its native callback. The transpiler swaps that one setter call for a helper with
    // the same stack shape (Transform, Vector3) -> void. The helper makes the same native write, then hands the object and the scale
    // to the scene write capture (slice d-cov5j, note EM). A callback with another shape is left unchanged and diagnosed.
    [HarmonyPatch]
    internal static class SceneWriteScalePatch
    {
        private const BindingFlags Helper = BindingFlags.Static | BindingFlags.NonPublic;
        private const string SetterName = "set_localScale";

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_SetWGOScale));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo helper = typeof(SceneWriteScalePatch).GetMethod(nameof(SetScale), Helper);
            var setters = new List<int>();
            for (int i = 0; i < original.Count; i++)
                if (original[i].operand is MethodInfo method && method.Name == SetterName && method.DeclaringType == typeof(Transform))
                    setters.Add(i);
            if (setters.Count != 1 || helper == null)
            {
                Warn("Expected one native Transform.localScale setter; leaving the scale flow callback unchanged.");
                return original;
            }

            // The setter and the helper take the same two values, and the setter's labels and exception blocks stay on the call.
            int setter = setters[0];
            var replacement = new CodeInstruction(OpCodes.Call, helper);
            replacement.labels.AddRange(original[setter].labels);
            replacement.blocks.AddRange(original[setter].blocks);
            original[setter] = replacement;
            return original;
        }

        // Same stack as the native setter: (Transform, Vector3) -> void.
        private static void SetScale(Transform transform, Vector3 scale)
        {
            transform.localScale = scale;
            Written(transform, scale);
        }

        // The native write has run. The capture sends only while the running node is Flow_SetWGOScale on a guest, for a shared object.
        private static void Written(Transform transform, Vector3 scale)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.SetWGOScaleKind || !SceneWriteLive.IsGuestRun())
                    return;
                WorldGameObject target = transform == null ? null : transform.GetComponent<WorldGameObject>();
                if (!SceneWriteFamilyPatches.IsSharedObject(target))
                    return;
                SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.SetWGOScaleKind, target.unique_id,
                    new[] { new SceneWriteLiteral(SceneWriteFamilyAppliers.ScaleVectorName,
                        SceneWriteFamilyAppliers.FormatScale(scale.x, scale.y, scale.z)) });
            }
            catch (Exception)
            {
            }
        }

        private static void Warn(string message)
        {
            try { CoopMod.Logger.LogWarning("[SceneWrite] " + message); }
            catch (Exception) { }
        }
    }
}
