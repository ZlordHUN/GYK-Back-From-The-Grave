using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Patches;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Routes native direct stores to WorldGameObject.custom_tag through the
    /// selective identity seam. Target discovery scans game IL once at patch
    /// startup and only yields methods containing this exact field store; it
    /// performs no runtime or per-frame scan.
    /// </summary>
    [HarmonyPatch]
    internal static class NativeWgoCustomTagMutationPatches
    {
        private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private static readonly FieldInfo CustomTagField = typeof(WorldGameObject).GetField(
            "custom_tag", BindingFlags.Instance | BindingFlags.Public);
        private static readonly MethodInfo AssignCustomTagMethod = typeof(NativeWgoIdResolver).GetMethod(
            nameof(NativeWgoIdResolver.AssignCustomTag), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly Dictionary<short, OpCode> OpCodeByValue = CreateOpCodeIndex();

        private static IEnumerable<MethodBase> TargetMethods()
        {
            if (CustomTagField == null || AssignCustomTagMethod == null)
                yield break;

            MethodInfo sceneWriteFlowCallback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(
                typeof(Flow_SetCustomTag));
            Type[] types;
            try
            {
                types = typeof(WorldGameObject).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                types = exception.Types;
            }

            for (int i = 0; i < types.Length; i++)
            {
                Type type = types[i];
                if (type == null)
                    continue;

                MethodInfo[] methods;
                try { methods = type.GetMethods(Methods); }
                catch (Exception) { continue; }

                for (int j = 0; j < methods.Length; j++)
                {
                    MethodInfo method = methods[j];
                    if (method == null || Equals(method, sceneWriteFlowCallback) ||
                        !HasCustomTagStore(method))
                    {
                        continue;
                    }

                    yield return method;
                }
            }
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Stfld &&
                    Equals(instruction.operand, CustomTagField))
                {
                    // Keep the native stack shape and metadata on this instruction.
                    // The replacement is the common (target, tag) -> void seam.
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AssignCustomTagMethod;
                }

                yield return instruction;
            }
        }

        private static bool HasCustomTagStore(MethodInfo method)
        {
            MethodBody body;
            byte[] il;
            try
            {
                body = method.GetMethodBody();
                il = body?.GetILAsByteArray();
            }
            catch (Exception)
            {
                return false;
            }

            if (il == null || il.Length == 0)
                return false;

            int position = 0;
            while (position < il.Length)
            {
                short value = il[position++] == 0xFE
                    ? (short)(0xFE00 | il[position++])
                    : (short)il[position - 1];
                if (!OpCodeByValue.TryGetValue(value, out OpCode opcode))
                    return false;

                if (opcode == OpCodes.Stfld)
                {
                    if (position + 4 > il.Length)
                        return false;
                    int token = BitConverter.ToInt32(il, position);
                    try
                    {
                        FieldInfo field = method.Module.ResolveField(token,
                            method.DeclaringType?.GetGenericArguments(),
                            method.IsGenericMethod ? method.GetGenericArguments() : null);
                        if (Equals(field, CustomTagField))
                            return true;
                    }
                    catch (Exception)
                    {
                        // Continue over unrelated field stores whose metadata cannot
                        // be resolved in this method's generic context.
                    }
                }

                int operandSize = GetOperandSize(opcode, il, position);
                if (operandSize < 0 || position + operandSize > il.Length)
                    return false;
                position += operandSize;
            }

            return false;
        }

        private static int GetOperandSize(OpCode opcode, byte[] il, int position)
        {
            switch (opcode.OperandType)
            {
                case OperandType.InlineNone: return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: return 1;
                case OperandType.InlineVar: return 2;
                case OperandType.InlineI:
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR: return 4;
                case OperandType.InlineI8:
                case OperandType.InlineR: return 8;
                case OperandType.InlineSwitch:
                    if (position + 4 > il.Length) return -1;
                    int count = BitConverter.ToInt32(il, position);
                    return count < 0 || count > (il.Length - position - 4) / 4
                        ? -1
                        : 4 + count * 4;
                default: return -1;
            }
        }

        private static Dictionary<short, OpCode> CreateOpCodeIndex()
        {
            var result = new Dictionary<short, OpCode>();
            FieldInfo[] fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(OpCode))
                {
                    OpCode opcode = (OpCode)fields[i].GetValue(null);
                    result[opcode.Value] = opcode;
                }
            }

            return result;
        }
    }
}
