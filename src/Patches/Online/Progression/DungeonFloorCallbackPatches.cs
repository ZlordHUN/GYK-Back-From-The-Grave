using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>Keep native generation/timing; bind the one delayed import to its floor.</summary>
    [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
    internal static class DungeonImportTimerPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (__originalMethod == null || __originalMethod.DeclaringType != typeof(TextureDrawer) ||
                __originalMethod.Name != "DrawTexture" || __originalMethod.IsStatic)
                throw DungeonFloorPatchShape.Unsupported("unexpected generation method");
            var code = DungeonFloorPatchShape.Read(instructions, out var significant);
            MethodInfo timer = typeof(GJTimer).GetMethod("AddTimer", new[] { typeof(float), typeof(GJTimer.VoidDelegate) });
            MethodInfo import = typeof(TextureDrawer).GetMethod("ImportGDPoints", DungeonFloorPatchShape.Members);
            ConstructorInfo constructor = typeof(GJTimer.VoidDelegate).GetConstructor(new[] { typeof(object), typeof(IntPtr) });
            MethodInfo helper = typeof(DungeonFloorCallbacks).GetMethod(nameof(DungeonFloorCallbacks.ScheduleImport),
                DungeonFloorPatchShape.Members);
            if (timer == null || !timer.IsStatic || timer.ReturnType != typeof(GJTimer) ||
                import == null || import.IsStatic || import.ReturnType != typeof(void) ||
                import.GetParameters().Length != 0 || constructor == null || helper == null ||
                !helper.IsStatic || helper.ReturnType != typeof(GJTimer))
                throw DungeonFloorPatchShape.Unsupported("timer/import signature changed");

            int match = -1, calls = 0, imports = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                CodeInstruction item = code[significant[p]];
                if (Equals(item.operand, import)) imports++;
                if (!Equals(item.operand, timer)) continue;
                calls++;
                if (item.opcode != OpCodes.Call || p < 3 ||
                    code[significant[p - 3]].opcode != OpCodes.Ldarg_0 ||
                    code[significant[p - 2]].opcode != OpCodes.Ldftn ||
                    !Equals(code[significant[p - 2]].operand, import) ||
                    code[significant[p - 1]].opcode != OpCodes.Newobj ||
                    !Equals(code[significant[p - 1]].operand, constructor))
                    throw DungeonFloorPatchShape.Unsupported("import timer delegate shape changed");
                DungeonFloorPatchShape.NoInteriorEntry(code, significant[p - 3], significant[p]);
                match = significant[p];
            }
            if (calls != 1 || imports != 1 || match < 0)
                throw DungeonFloorPatchShape.Unsupported("expected one bound import timer");
            code[match] = DungeonFloorPatchShape.Replace(code[match], OpCodes.Call, helper);
            return code;
        }
    }

    /// <summary>The room's supplied parent owns its entrance, not the camera's current root.</summary>
    [HarmonyPatch(typeof(DungeonRoomInterior), "DrawRoom")]
    internal static class DungeonRoomRootPatch
    {
        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (__originalMethod == null || __originalMethod.DeclaringType != typeof(DungeonRoomInterior) ||
                __originalMethod.Name != "DrawRoom" || __originalMethod.IsStatic ||
                __originalMethod.GetParameters().Length == 0 ||
                __originalMethod.GetParameters()[0].ParameterType != typeof(Transform))
                throw DungeonFloorPatchShape.Unsupported("unexpected room method/parent");
            var code = DungeonFloorPatchShape.Read(instructions, out var significant);
            FieldInfo game = typeof(MainGame).GetField("me", DungeonFloorPatchShape.Members);
            MethodInfo root = typeof(MainGame).GetProperty("dungeon_root", DungeonFloorPatchShape.Members)?.GetGetMethod(true);
            FieldInfo entrance = typeof(TextureDrawer).GetField("enter_to_dunge", DungeonFloorPatchShape.Members);
            MethodInfo helper = typeof(DungeonFloorCallbacks).GetMethod(nameof(DungeonFloorCallbacks.ResolveRoomRoot),
                DungeonFloorPatchShape.Members);
            if (game == null || !game.IsStatic || game.FieldType != typeof(MainGame) ||
                root == null || root.IsStatic || root.ReturnType != typeof(TextureDrawer) || root.GetParameters().Length != 0 ||
                entrance == null || entrance.IsStatic || entrance.FieldType != typeof(GameObject) ||
                helper == null || !helper.IsStatic || helper.ReturnType != typeof(TextureDrawer))
                throw DungeonFloorPatchShape.Unsupported("room ownership signature changed");

            int gameIndex = -1, rootIndex = -1, roots = 0, entrances = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                CodeInstruction item = code[significant[p]];
                if (Equals(item.operand, entrance)) entrances++;
                if (!Equals(item.operand, root)) continue;
                roots++;
                if ((item.opcode != OpCodes.Call && item.opcode != OpCodes.Callvirt) || p < 1 || p + 1 >= significant.Count ||
                    code[significant[p - 1]].opcode != OpCodes.Ldsfld ||
                    !Equals(code[significant[p - 1]].operand, game) ||
                    code[significant[p + 1]].opcode != OpCodes.Ldfld ||
                    !Equals(code[significant[p + 1]].operand, entrance))
                    throw DungeonFloorPatchShape.Unsupported("room entrance root shape changed");
                gameIndex = significant[p - 1];
                rootIndex = significant[p];
                DungeonFloorPatchShape.NoInteriorEntry(code, gameIndex, significant[p + 1]);
            }
            if (roots != 1 || entrances != 1 || gameIndex < 0)
                throw DungeonFloorPatchShape.Unsupported("expected one room entrance root");
            code[gameIndex] = DungeonFloorPatchShape.Replace(code[gameIndex], OpCodes.Ldarg_1, null);
            code[rootIndex] = DungeonFloorPatchShape.Replace(code[rootIndex], OpCodes.Call, helper);
            return code;
        }
    }

    [HarmonyPatch]
    internal static class DungeonFloorLifetimePatches
    {
        [HarmonyPatch(typeof(TextureDrawer), "DestroyTiles")]
        [HarmonyPrefix]
        internal static void DestroyTiles_Prefix(TextureDrawer __instance) =>
            DungeonFloorCallbacks.InvalidateFloor(__instance);

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "PrepareScene")]
        [HarmonyPrefix]
        internal static void PrepareScene_Prefix() => DungeonFloorCallbacks.InvalidateWorld();

        [HarmonyPatch(typeof(GraveyardKeeperCoop.Network.OnlineCoopManager), "DisableOnlineCoop")]
        [HarmonyPrefix]
        internal static void DisableOnlineCoop_Prefix() => DungeonFloorCallbacks.InvalidateWorld();

        [HarmonyPatch(typeof(TextureDrawer), "ImportGDPoints")]
        [HarmonyPrefix]
        internal static bool ImportGDPoints_Prefix(TextureDrawer __instance) =>
            DungeonFloorCallbacks.ImportPoints(__instance);

        [HarmonyPatch(typeof(TextureDrawer), "ExportGDPoints")]
        [HarmonyPrefix]
        internal static bool ExportGDPoints_Prefix(TextureDrawer __instance) =>
            DungeonFloorCallbacks.ExportPoints(__instance);
    }

    internal static class DungeonFloorPatchShape
    {
        internal const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance;

        internal static List<CodeInstruction> Read(IEnumerable<CodeInstruction> instructions,
            out List<int> significant)
        {
            if (instructions == null) throw Unsupported("missing instructions");
            var result = new List<CodeInstruction>(instructions);
            significant = new List<int>();
            for (int i = 0; i < result.Count; i++)
            {
                if (result[i] == null) throw Unsupported("null instruction");
                if (result[i].opcode != OpCodes.Nop) significant.Add(i);
            }
            return result;
        }

        internal static void NoInteriorEntry(List<CodeInstruction> code, int start, int end)
        {
            // A label or EH boundary inside this expression could bypass the owner load.
            for (int i = start + 1; i <= end; i++)
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                    throw Unsupported("branch or exception boundary inside ownership expression");
        }

        internal static CodeInstruction Replace(CodeInstruction original, OpCode opcode, object operand)
        {
            var result = new CodeInstruction(opcode, operand);
            result.labels.AddRange(original.labels);
            result.blocks.AddRange(original.blocks);
            return result;
        }

        internal static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("Unsupported native dungeon callback IL: " + reason);
    }
}
