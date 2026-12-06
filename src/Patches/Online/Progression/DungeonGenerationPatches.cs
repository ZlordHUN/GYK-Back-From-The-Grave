using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class DungeonGenerationPatches
    {
        [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void Draw_Prefix(TextureDrawer __instance, out DungeonGenerationScope.Scope __state)
        {
            __state = null;
            __state = DungeonGenerationScope.EnterDraw(__instance);
        }

        [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
        [HarmonyFinalizer]
        internal static Exception Draw_Finalizer(DungeonGenerationScope.Scope __state, Exception __exception) =>
            Finish(__state, __exception);

        [HarmonyPatch(typeof(DungeonPreset), "GenerateDungeon")]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void Generate_Prefix(DungeonPreset __instance, SavedDungeon dungeon_save,
            out DungeonGenerationScope.Scope __state)
        {
            __state = null;
            __state = DungeonGenerationScope.EnterGenerate(__instance, dungeon_save);
        }

        [HarmonyPatch(typeof(DungeonPreset), "GenerateDungeon")]
        [HarmonyPostfix]
        internal static void Generate_Postfix(DungeonGenerationScope.Scope __state, Dungeon __result, bool __runOriginal)
        {
            // A skipped producer has no proof that the current scratch matrix
            // belongs to its replacement result. Never cache that foreign view.
            if (__runOriginal) DungeonGenerationScope.CompleteGenerate(__state, __result);
        }

        [HarmonyPatch(typeof(DungeonPreset), "GenerateDungeon")]
        [HarmonyFinalizer]
        internal static Exception Generate_Finalizer(DungeonGenerationScope.Scope __state, Exception __exception) =>
            Finish(__state, __exception);

        [HarmonyPatch(typeof(Dungeon), "GetMatrix")]
        [HarmonyPrefix]
        internal static bool GetMatrix_Prefix(Dungeon __instance, ref int[,] __result)
        {
            if (!DungeonGenerationScope.TryGetMatrix(__instance, out var matrix)) return true;
            __result = matrix;
            return false;
        }

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "PrepareScene")]
        [HarmonyPrefix]
        internal static void PrepareScene_Prefix() => DungeonGenerationScope.InvalidateWorld();

        [HarmonyPatch(typeof(OnlineCoopManager), "DisableOnlineCoop")]
        [HarmonyPrefix]
        internal static void DisableOnlineCoop_Prefix() => DungeonGenerationScope.InvalidateWorld();

        private static Exception Finish(DungeonGenerationScope.Scope scope, Exception original)
        {
            try { DungeonGenerationScope.Exit(scope); }
            catch (Exception cleanup) { return original ?? cleanup; }
            return original;
        }
    }

    /// <summary>
    /// Identify the native draw's primary generator call explicitly. A callback
    /// which generates another dungeon cannot borrow its permit or RNG lifetime.
    /// </summary>
    [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
    internal static class DungeonPrimaryGenerationPatch
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance;

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (instructions == null || __originalMethod == null ||
                __originalMethod.DeclaringType != typeof(TextureDrawer) ||
                __originalMethod.Name != "DrawTexture" || __originalMethod.IsStatic ||
                __originalMethod.GetParameters().Length != 1 ||
                __originalMethod.GetParameters()[0].ParameterType != typeof(DungeonPreset))
                throw Unsupported("unexpected DrawTexture signature");
            var code = new List<CodeInstruction>(instructions);
            var significant = new List<int>();
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i] == null) throw Unsupported("null instruction");
                if (code[i].opcode != OpCodes.Nop) significant.Add(i);
            }
            MethodInfo generate = typeof(DungeonPreset).GetMethod("GenerateDungeon", Members, null,
                new[] { typeof(SavedDungeon), typeof(bool) }, null);
            MethodInfo helper = typeof(DungeonGenerationScope).GetMethod(nameof(DungeonGenerationScope.GenerateForDraw),
                Members, null, new[] { typeof(DungeonPreset), typeof(SavedDungeon), typeof(bool), typeof(TextureDrawer) }, null);
            FieldInfo preset = typeof(TextureDrawer).GetField("cur_dungeon_preset", Members);
            FieldInfo saved = typeof(TextureDrawer).GetField("cur_saved_dungeon", Members);
            if (generate == null || generate.IsStatic || generate.ReturnType != typeof(Dungeon) ||
                helper == null || !helper.IsStatic || helper.ReturnType != typeof(Dungeon) ||
                preset == null || preset.IsStatic || preset.FieldType != typeof(DungeonPreset) ||
                saved == null || saved.IsStatic || saved.FieldType != typeof(SavedDungeon))
                throw Unsupported("generator or owner fields changed");

            int calls = 0, match = -1;
            for (int p = 0; p < significant.Count; p++)
            {
                CodeInstruction item = code[significant[p]];
                if (!Equals(item.operand, generate)) continue;
                calls++;
                // Native receiver/arguments: this.cur_dungeon_preset,
                // this.cur_saved_dungeon, true. Do not bless an unrelated call.
                if ((item.opcode != OpCodes.Callvirt && item.opcode != OpCodes.Call) || p < 5 ||
                    code[significant[p - 5]].opcode != OpCodes.Ldarg_0 ||
                    code[significant[p - 4]].opcode != OpCodes.Ldfld || !Equals(code[significant[p - 4]].operand, preset) ||
                    code[significant[p - 3]].opcode != OpCodes.Ldarg_0 ||
                    code[significant[p - 2]].opcode != OpCodes.Ldfld || !Equals(code[significant[p - 2]].operand, saved) ||
                    code[significant[p - 1]].opcode != OpCodes.Ldc_I4_1)
                    throw Unsupported("primary generator argument expression changed");
                for (int i = significant[p - 5] + 1; i < significant[p]; i++)
                    if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                        throw Unsupported("interior branch/exception entry in primary arguments");
                match = significant[p];
            }
            if (calls != 1 || match < 0) throw Unsupported("expected one primary generator call");

            // The extra owner argument is consumed by the static helper. Any
            // incoming call label must enter before that load. EH end markers
            // stay after the call; begin markers move before the inserted load.
            var owner = new CodeInstruction(OpCodes.Ldarg_0);
            owner.labels.AddRange(code[match].labels);
            var call = new CodeInstruction(OpCodes.Call, helper);
            foreach (ExceptionBlock block in code[match].blocks)
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) call.blocks.Add(block);
                else owner.blocks.Add(block);
            var result = new List<CodeInstruction>(code.Count + 1);
            for (int i = 0; i < code.Count; i++)
            {
                if (i == match) { result.Add(owner); result.Add(call); }
                else result.Add(code[i]);
            }
            return result;
        }

        private static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("Unsupported native primary dungeon generation IL: " + reason);
    }
}
