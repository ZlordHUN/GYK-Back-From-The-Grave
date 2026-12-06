using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Equip/hover callbacks can redraw or retire the selected cell. Only the
    // optional highlight/sound reads are null-safe; native callbacks still run
    // in order and their exceptions are not swallowed.
    [HarmonyPatch]
    internal static class InventoryCellSafetyPatches
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(BaseItemCellGUI), "OnOver");
            yield return AccessTools.Method(typeof(BaseItemCellGUI), "OnPressed");
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var selection = AccessTools.Field(typeof(BaseItemCellElements), "selection");
            var gamepad = AccessTools.Field(typeof(BaseItemCellElements), "gamepad_frame");
            var gameObject = AccessTools.PropertyGetter(typeof(Component), "gameObject");
            var active = AccessTools.PropertyGetter(typeof(GameObject), "activeSelf");
            foreach (var instruction in instructions)
            {
                string replacement = null;
                if (instruction.opcode == OpCodes.Ldfld && Equals(instruction.operand, selection))
                    replacement = nameof(GetSelection);
                else if (instruction.opcode == OpCodes.Ldfld && Equals(instruction.operand, gamepad))
                    replacement = nameof(GetGamepadFrame);
                else if (instruction.Calls(gameObject))
                    replacement = nameof(GetGameObject);
                else if (instruction.Calls(active))
                    replacement = nameof(IsActive);
                if (replacement != null)
                {
                    // Retain the original labels and exception-block markers.
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(InventoryCellSafetyPatches), replacement);
                }
                yield return instruction;
            }
        }

        internal static UI2DSprite GetSelection(BaseItemCellElements elements) => elements?.selection;
        internal static UI2DSprite GetGamepadFrame(BaseItemCellElements elements) => elements?.gamepad_frame;
        internal static GameObject GetGameObject(Component component) => component != null ? component.gameObject : null;
        internal static bool IsActive(GameObject value) => value != null && value.activeSelf;
    }
}
