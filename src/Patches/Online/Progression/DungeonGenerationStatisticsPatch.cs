using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Only the audited diagnostics expressions are redirected. Native generation,
    // retry decisions and the following counter increments remain unchanged.
    [HarmonyPatch]
    internal static class DungeonGenerationStatisticsPatch
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;
        private static readonly Target[] Targets =
        {
            new Target(typeof(Dungeon), "TryGenerateDungeon", typeof(bool), 4),
            new Target(typeof(Dungeon), "TrySetCellType", typeof(bool), 1, typeof(int), typeof(int), typeof(Dungeon.CellType)),
            new Target(typeof(Dungeon), "TryGetCellType", typeof(bool), 1, typeof(int), typeof(int), typeof(Dungeon.CellType).MakeByRefType()),
            new Target(typeof(Dungeon), "IsEmptyCell", typeof(bool), 1, typeof(int), typeof(int)),
            new Target(typeof(DungeonWalker), "CalculateTick", typeof(void), 4),
            new Target(typeof(DungeonWalker), "TryPlaceRoom", typeof(bool), 8, typeof(bool)),
            new Target(typeof(DungeonWalker), "CheckBorders", typeof(bool), 1, typeof(int), typeof(int), typeof(IntVector2), typeof(DungeonWalker.Direction)),
            new Target(typeof(DungeonWalker), "IsDeadlock", typeof(bool), 1),
            new Target(typeof(DungeonWalker), "TryDoStep", typeof(bool), 1),
            new Target(typeof(DungeonWalker), "IsWrongPosition", typeof(bool), 1),
            new Target(typeof(DungeonWalker), "IsWrongDirection", typeof(bool), 4)
        };

        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Target target in Targets) yield return target.Resolve();
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            int expected = 0;
            foreach (Target target in Targets)
                if (Equals(target.Resolve(), __originalMethod)) { expected = target.Count; break; }
            if (expected == 0) throw Unsupported("unexpected statistics method");
            if (instructions == null) throw Unsupported("missing instructions");

            FieldInfo game = typeof(MainGame).GetField("me", Members);
            MethodInfo root = typeof(MainGame).GetProperty("dungeon_root", Members)?.GetGetMethod(true);
            FieldInfo statistics = typeof(TextureDrawer).GetField("statistics", Members);
            MethodInfo helper = typeof(DungeonGenerationScope).GetMethod(nameof(DungeonGenerationScope.ResolveStatistics),
                Members, null, Type.EmptyTypes, null);
            if (game == null || !game.IsStatic || game.FieldType != typeof(MainGame) ||
                root == null || root.IsStatic || root.ReturnType != typeof(TextureDrawer) || root.GetParameters().Length != 0 ||
                statistics == null || statistics.IsStatic || statistics.FieldType != typeof(DungeonStatistics) ||
                helper == null || !helper.IsStatic || helper.ReturnType != typeof(DungeonStatistics))
                throw Unsupported("statistics ownership signature changed");

            var code = new List<CodeInstruction>(instructions);
            var significant = new List<int>();
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i] == null) throw Unsupported("null instruction");
                if (code[i].opcode != OpCodes.Nop) significant.Add(i);
            }
            var starts = new List<int>();
            var getters = new List<int>();
            var fields = new List<int>();
            int roots = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (Equals(item.operand, root)) roots++;
                if (!Equals(item.operand, statistics)) continue;
                if (item.opcode != OpCodes.Ldfld || p < 2 ||
                    code[significant[p - 2]].opcode != OpCodes.Ldsfld ||
                    !Equals(code[significant[p - 2]].operand, game) ||
                    (code[significant[p - 1]].opcode != OpCodes.Callvirt && code[significant[p - 1]].opcode != OpCodes.Call) ||
                    !Equals(code[significant[p - 1]].operand, root))
                    throw Unsupported("statistics expression changed");
                int start = significant[p - 2], end = significant[p];
                for (int i = start + 1; i <= end; i++)
                    if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                        throw Unsupported("branch or exception boundary inside statistics expression");
                starts.Add(start); getters.Add(significant[p - 1]); fields.Add(end);
            }
            if (starts.Count != expected || roots != expected)
                throw Unsupported("statistics expression count changed");
            for (int i = 0; i < starts.Count; i++)
            {
                code[starts[i]] = Replace(code[starts[i]], OpCodes.Call, helper);
                code[getters[i]] = Replace(code[getters[i]], OpCodes.Nop, null);
                code[fields[i]] = Replace(code[fields[i]], OpCodes.Nop, null);
            }
            return code;
        }

        private static CodeInstruction Replace(CodeInstruction source, OpCode opcode, object operand)
        {
            var result = new CodeInstruction(opcode, operand);
            result.labels.AddRange(source.labels);
            result.blocks.AddRange(source.blocks);
            return result;
        }

        private static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("Unsupported native dungeon statistics IL: " + reason);

        private sealed class Target
        {
            private readonly Type type, result;
            private readonly string name;
            private readonly Type[] parameters;
            internal readonly int Count;

            internal Target(Type type, string name, Type result, int count, params Type[] parameters)
            { this.type = type; this.name = name; this.result = result; Count = count; this.parameters = parameters; }

            internal MethodInfo Resolve()
            {
                MethodInfo method = type.GetMethod(name, Members, null, parameters, null);
                if (method == null || method.IsStatic || method.ReturnType != result || method.DeclaringType != type)
                    throw Unsupported("expected generation method signature changed: " + type.FullName + "." + name);
                return method;
            }
        }
    }
}
