using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Extends only the native computed visibility value. Native iteration,
    /// can_go_inactive, offset calculation, comparison and changed-list delivery
    /// remain intact. Unknown/ambiguous IL fails patch installation explicitly.
    /// </summary>
    [HarmonyPatch(typeof(ChunkManager), "UpdateThreadFunction")]
    internal static class OnlineChunkInterestTranspiler
    {
        private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (instructions == null || __originalMethod == null)
                throw Unsupported("missing instructions or original method");
            var original = new List<CodeInstruction>(instructions);
            var significant = new List<int>();
            var labels = new Dictionary<Label, int>();
            for (int i = 0; i < original.Count; i++)
            {
                if (original[i] == null) throw Unsupported("null instruction");
                if (original[i].opcode != OpCodes.Nop) significant.Add(i);
                foreach (Label label in original[i].labels)
                {
                    if (labels.ContainsKey(label)) throw Unsupported("ambiguous branch label");
                    labels.Add(label, i);
                }
            }

            FieldInfo visible = typeof(ChunkedGameObject).GetField("obj_visible", Fields);
            MethodInfo helper = typeof(OnlineChunkInterestPatches).GetMethod(
                nameof(OnlineChunkInterestPatches.IncludeRemoteVisibility), Fields, null,
                new[] { typeof(bool), typeof(ChunkedGameObject) }, null);
            if (visible == null || visible.FieldType != typeof(bool) || visible.IsStatic ||
                helper == null || !helper.IsStatic || helper.ReturnType != typeof(bool))
                throw Unsupported("visibility field or helper signature changed");

            int readCount = 0, writeCount = 0, match = -1, chunkLoad = -1;
            for (int p = 0; p < significant.Count; p++)
            {
                CodeInstruction instruction = original[significant[p]];
                if (instruction.opcode == OpCodes.Stfld && Equals(instruction.operand, visible)) writeCount++;
                if (instruction.opcode != OpCodes.Ldfld || !Equals(instruction.operand, visible)) continue;
                readCount++;
                int candidate;
                if (!VerifySite(original, significant, labels, p, __originalMethod, visible, out candidate))
                    throw Unsupported("native visibility predicate/guard/writeback shape changed");
                match = significant[p - 2];
                chunkLoad = candidate;
            }
            if (readCount != 1 || writeCount != 1 || match < 0)
                throw Unsupported("expected exactly one verified visibility read and write");

            // The short-circuit true branch jumps directly to the bool store.
            // Move its labels to the first inserted instruction so BOTH outcomes
            // pass through the helper. Preserve caller-owned instructions, and
            // keep EH end markers after the store while moving begin markers to
            // the beginning of its replacement instruction sequence.
            var load = new CodeInstruction(original[chunkLoad].opcode, original[chunkLoad].operand);
            load.labels.AddRange(original[match].labels);
            var store = new CodeInstruction(original[match].opcode, original[match].operand);
            foreach (ExceptionBlock block in original[match].blocks)
            {
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) store.blocks.Add(block);
                else load.blocks.Add(block);
            }
            var result = new List<CodeInstruction>(original.Count + 2);
            for (int i = 0; i < original.Count; i++)
            {
                if (i == match)
                {
                    result.Add(load);
                    result.Add(new CodeInstruction(OpCodes.Call, helper));
                    result.Add(store);
                }
                else result.Add(original[i]);
            }
            return result;
        }

        private static bool VerifySite(List<CodeInstruction> code, List<int> sequence,
            Dictionary<Label, int> labels, int read, MethodBase method, FieldInfo visible, out int chunkLoad)
        {
            chunkLoad = -1;
            // [stloc bool] [ldloc chunk] [ldfld visible] [ldloc bool]
            // [beq unchanged] [ldloc chunk] [ldloc bool] [stfld visible]
            // [ldsfld changed] [ldloc chunk] [callvirt List<Chunk>.Add]
            if (read < 2 || read + 9 >= sequence.Count) return false;
            CodeInstruction store = code[sequence[read - 2]];
            CodeInstruction load = code[sequence[read - 1]];
            int flag = LocalIndex(store, true), chunk = LocalIndex(load, false);
            if (flag < 0 || chunk < 0 || flag == chunk ||
                LocalType(store, flag, method) != typeof(bool) ||
                LocalType(load, chunk, method) != typeof(ChunkedGameObject)) return false;
            if (!Loads(code, sequence, read + 1, flag) || !IsBranch(code[sequence[read + 2]], OpCodes.Beq, OpCodes.Beq_S) ||
                !Loads(code, sequence, read + 3, chunk) || !Loads(code, sequence, read + 4, flag) ||
                !Field(code, sequence, read + 5, OpCodes.Stfld, visible) ||
                !Field(code, sequence, read + 6, OpCodes.Ldsfld, typeof(ChunkManager).GetField("_changed_objs", Fields)) ||
                !Loads(code, sequence, read + 7, chunk)) return false;
            MethodInfo add = typeof(List<ChunkedGameObject>).GetMethod("Add", new[] { typeof(ChunkedGameObject) });
            if (!Call(code[sequence[read + 8]], add)) return false;
            int skip = sequence[read + 9];
            if (!Targets(code, labels, code[sequence[read + 2]], skip)) return false;

            // Discover the start by field identity rather than IL offsets or
            // compiler-selected local slots. Require the full four-term predicate.
            int predicate = -1;
            FieldInfo firstOffset = typeof(ChunkedGameObject).GetField("out_x_1", Fields);
            for (int p = 1; p < read - 2; p++)
            {
                if (!Field(code, sequence, p, OpCodes.Ldfld, firstOffset)) continue;
                if (VerifyPredicate(code, sequence, labels, p - 1, read - 2, chunk))
                {
                    if (predicate >= 0) return false;
                    predicate = p - 1;
                }
            }
            if (predicate < 0) return false;

            MethodInfo guard = typeof(ChunkedGameObject).GetProperty("can_go_inactive", Fields)?.GetGetMethod(true);
            int guardCount = 0;
            for (int p = 1; p + 1 < predicate; p++)
            {
                if (!Call(code[sequence[p]], guard) || !Loads(code, sequence, p - 1, chunk)) continue;
                if (!IsBranch(code[sequence[p + 1]], OpCodes.Brfalse, OpCodes.Brfalse_S) ||
                    !Targets(code, labels, code[sequence[p + 1]], skip)) return false;
                guardCount++;
            }
            if (guardCount != 1) return false;

            // No branch may enter the comparison/writeback after bypassing the
            // augmented bool store. The native unchanged/guard branches leave it.
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.operand is Label target && labels.TryGetValue(target, out int index))
                {
                    index = SkipNops(code, index);
                    if (index >= sequence[read - 1] && index <= sequence[read + 8]) return false;
                }
                else if (instruction.operand is Label[] targets)
                {
                    foreach (Label targetLabel in targets)
                        if (labels.TryGetValue(targetLabel, out int index2))
                        {
                            index2 = SkipNops(code, index2);
                            if (index2 >= sequence[read - 1] && index2 <= sequence[read + 8]) return false;
                        }
                }
            }
            chunkLoad = sequence[read - 1];
            return true;
        }

        private static bool VerifyPredicate(List<CodeInstruction> code, List<int> sequence,
            Dictionary<Label, int> labels, int start, int store, int chunk)
        {
            int p = start;
            var falseBranches = new List<CodeInstruction>(3);
            string[] offsets = { "out_x_1", "out_x_2", "out_y_1", "out_y_2" };
            for (int term = 0; term < offsets.Length; term++)
            {
                if (p + 5 >= store || !Loads(code, sequence, p++, chunk) ||
                    !Field(code, sequence, p++, OpCodes.Ldfld, typeof(ChunkedGameObject).GetField(offsets[term], Fields)) ||
                    code[sequence[p++]].opcode != OpCodes.Ldarg_0 ||
                    !Field(code, sequence, p++, OpCodes.Ldfld, typeof(ChunkManager).GetField(
                        term < 2 ? "visible_chunk_radius_x" : "visible_chunk_radius_y", Fields))) return false;
                if (term == 0 || term == 2)
                {
                    // The shipped Mono compiler negates the integer radius;
                    // Roslyn recompilation of the native decompile can retain
                    // an explicit conversion before negating the same radius.
                    if (p < store && code[sequence[p]].opcode == OpCodes.Conv_R4) p++;
                    if (p >= store || code[sequence[p++]].opcode != OpCodes.Neg) return false;
                }
                if (p >= store || code[sequence[p++]].opcode != OpCodes.Conv_R4 || p >= store) return false;
                CodeInstruction compare = code[sequence[p++]];
                if (term == 3)
                {
                    if (compare.opcode != OpCodes.Clt) return false;
                }
                else
                {
                    if (!IsBranch(compare, term == 1 ? OpCodes.Bge_Un : OpCodes.Ble_Un,
                            term == 1 ? OpCodes.Bge_Un_S : OpCodes.Ble_Un_S)) return false;
                    falseBranches.Add(compare);
                }
            }
            if (p + 2 != store || !IsBranch(code[sequence[p]], OpCodes.Br, OpCodes.Br_S) ||
                !Targets(code, labels, code[sequence[p]], sequence[store]) ||
                code[sequence[p + 1]].opcode != OpCodes.Ldc_I4_0) return false;
            foreach (CodeInstruction branch in falseBranches)
                if (!Targets(code, labels, branch, sequence[p + 1])) return false;
            return true;
        }

        private static bool Field(List<CodeInstruction> code, List<int> sequence, int p, OpCode opcode, FieldInfo field) =>
            field != null && p >= 0 && p < sequence.Count && code[sequence[p]].opcode == opcode && Equals(code[sequence[p]].operand, field);
        private static bool Loads(List<CodeInstruction> code, List<int> sequence, int p, int local) =>
            p >= 0 && p < sequence.Count && LocalIndex(code[sequence[p]], false) == local;
        private static bool Call(CodeInstruction instruction, MethodInfo method) =>
            method != null && (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) && Equals(instruction.operand, method);
        private static bool IsBranch(CodeInstruction instruction, OpCode full, OpCode shortForm) =>
            instruction.opcode == full || instruction.opcode == shortForm;
        private static int SkipNops(List<CodeInstruction> code, int index)
        {
            while (index < code.Count && code[index].opcode == OpCodes.Nop) index++;
            return index;
        }
        private static bool Targets(List<CodeInstruction> code, Dictionary<Label, int> labels, CodeInstruction branch, int index) =>
            branch.operand is Label label && labels.TryGetValue(label, out int target) && SkipNops(code, target) == index;

        private static int LocalIndex(CodeInstruction instruction, bool store)
        {
            OpCode op = instruction.opcode;
            if (op == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
            if (op == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
            if (op == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
            if (op == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
            if (op != (store ? OpCodes.Stloc : OpCodes.Ldloc) && op != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) return -1;
            if (instruction.operand is LocalVariableInfo variable) return variable.LocalIndex;
            if (instruction.operand is byte b) return b;
            if (instruction.operand is sbyte sb) return sb < 0 ? -1 : sb;
            if (instruction.operand is short s) return s < 0 ? -1 : s;
            if (instruction.operand is ushort us) return us;
            if (instruction.operand is int i) return i < 0 ? -1 : i;
            return -1;
        }

        private static Type LocalType(CodeInstruction instruction, int index, MethodBase method)
        {
            if (instruction.operand is LocalVariableInfo variable) return variable.LocalType;
            IList<LocalVariableInfo> locals = method.GetMethodBody()?.LocalVariables;
            return locals != null && index >= 0 && index < locals.Count ? locals[index].LocalType : null;
        }

        private static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("[OnlineChunkInterest] Unsupported ChunkManager.UpdateThreadFunction IL: " + reason + ". No partial patch was applied.");
    }
}
