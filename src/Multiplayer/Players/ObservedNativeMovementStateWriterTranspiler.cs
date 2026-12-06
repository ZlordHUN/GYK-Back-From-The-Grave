using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    // ProcessDash writes MovementComponent.state directly instead of calling
    // ChangeMovementState. Keep this rewrite bound to the two installed stores
    // that represent dash start/end; no method-entry hook is used, so early
    // returns and failed-energy paths do not revoke an observer lease.
    internal static class ObservedNativeMovementStateWriterTranspiler
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        internal static MethodInfo ResolveTarget() => typeof(BaseCharacterComponent).GetMethod(
            "ProcessDash", InstanceMembers, null, Type.EmptyTypes, null);

        internal static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo target = ResolveTarget();
            if (!CanPrepareTarget(target))
                return new MethodBase[0];
            return new MethodBase[] { target };
        }

        // Harmony calls Prepare before resolving a patch class's target list.
        // Reject an unavailable native target here so an empty TargetMethods
        // result cannot fall through to PatchWithAttributes and abort PatchAll.
        internal static bool CanPrepareTarget(MethodInfo target)
        {
            if (IsExactTarget(target)) return true;
            ObservedNativeMovementCommandFence.ReportNativeStateWriterPatchValidation(false);
            return false;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase __originalMethod) => Rewrite(instructions, generator, __originalMethod);

        internal static IList<CodeInstruction> Rewrite(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase originalMethod)
        {
            List<CodeInstruction> source = instructions?.ToList() ?? new List<CodeInstruction>();
            if (!IsExactTarget(originalMethod as MethodInfo) || generator == null)
                return Refuse(source);

            FieldInfo stateField = typeof(MovementComponent).GetField(
                "state", InstanceMembers);
            if (stateField == null || stateField.DeclaringType != typeof(MovementComponent) ||
                !stateField.IsFamily || stateField.IsStatic ||
                stateField.FieldType != typeof(MovementComponent.MovementState))
                return Refuse(source);

            int noneValue;
            int dashValue;
            try
            {
                noneValue = Convert.ToInt32(Enum.Parse(stateField.FieldType, "None"));
                dashValue = Convert.ToInt32(Enum.Parse(stateField.FieldType, "Dash"));
            }
            catch
            {
                return Refuse(source);
            }
            if (noneValue == dashValue)
                return Refuse(source);

            int[] stores = source.Select((instruction, index) => new { instruction, index })
                .Where(item => item.instruction.opcode == OpCodes.Stfld &&
                    item.instruction.operand is FieldInfo field && field.Equals(stateField))
                .Select(item => item.index)
                .ToArray();
            if (stores.Length != 2)
                return Refuse(source);

            bool sawNone = false;
            bool sawDash = false;
            foreach (int storeIndex in stores)
            {
                if (storeIndex < 2 || source[storeIndex].blocks.Count != 0 ||
                    !IsLoadArgumentZero(source[storeIndex - 2]) ||
                    !TryReadInt32(source[storeIndex - 1], out int value))
                    return Refuse(source);

                if (value == noneValue && !sawNone)
                    sawNone = true;
                else if (value == dashValue && !sawDash)
                    sawDash = true;
                else
                    return Refuse(source);
            }
            if (!sawNone || !sawDash)
                return Refuse(source);

            MethodInfo observe = typeof(ObservedNativeMovementCommandFence).GetMethod(
                nameof(ObservedNativeMovementCommandFence.ObserveNativeMovementStateWriter),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (observe == null || observe.ReturnType != typeof(void) ||
                !observe.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[] { typeof(MovementComponent) }))
                return Refuse(source);

            LocalBuilder receiver = generator.DeclareLocal(stateField.DeclaringType);
            LocalBuilder valueLocal = generator.DeclareLocal(stateField.FieldType);
            var rewritten = new List<CodeInstruction>(source.Count + stores.Length * 6);
            for (int index = 0; index < source.Count; index++)
            {
                CodeInstruction original = source[index];
                if (original.opcode != OpCodes.Stfld ||
                    !(original.operand is FieldInfo field) || !field.Equals(stateField))
                {
                    rewritten.Add(new CodeInstruction(original));
                    continue;
                }

                var spillValue = new CodeInstruction(OpCodes.Stloc, valueLocal);
                spillValue.labels.AddRange(original.labels);
                var storeReceiver = new CodeInstruction(OpCodes.Stloc, receiver);
                var loadReceiverForObserver = new CodeInstruction(OpCodes.Ldloc, receiver);
                var notify = new CodeInstruction(OpCodes.Call, observe);
                var restoreReceiver = new CodeInstruction(OpCodes.Ldloc, receiver);
                var restoreValue = new CodeInstruction(OpCodes.Ldloc, valueLocal);
                rewritten.Add(spillValue);
                rewritten.Add(storeReceiver);
                rewritten.Add(loadReceiverForObserver);
                rewritten.Add(notify);
                rewritten.Add(restoreReceiver);
                rewritten.Add(restoreValue);
                rewritten.Add(new CodeInstruction(original.opcode, original.operand));
            }

            ObservedNativeMovementCommandFence.ReportNativeStateWriterPatchValidation(true);
            return rewritten;
        }

        private static IList<CodeInstruction> Refuse(IList<CodeInstruction> source)
        {
            ObservedNativeMovementCommandFence.ReportNativeStateWriterPatchValidation(false);
            return source;
        }

        private static bool IsExactTarget(MethodInfo method) => method != null &&
            method.DeclaringType == typeof(BaseCharacterComponent) &&
            method.Name == "ProcessDash" && method.IsPrivate && !method.IsStatic &&
            method.ReturnType == typeof(bool) && method.GetParameters().Length == 0;

        private static bool IsLoadArgumentZero(CodeInstruction instruction) =>
            instruction != null && (instruction.opcode == OpCodes.Ldarg_0 ||
                (instruction.opcode == OpCodes.Ldarg || instruction.opcode == OpCodes.Ldarg_S) &&
                (instruction.operand is int index && index == 0 ||
                 instruction.operand is byte shortIndex && shortIndex == 0));

        private static bool TryReadInt32(CodeInstruction instruction, out int value)
        {
            value = 0;
            if (instruction == null) return false;
            if (instruction.opcode == OpCodes.Ldc_I4_M1) value = -1;
            else if (instruction.opcode == OpCodes.Ldc_I4_0) value = 0;
            else if (instruction.opcode == OpCodes.Ldc_I4_1) value = 1;
            else if (instruction.opcode == OpCodes.Ldc_I4_2) value = 2;
            else if (instruction.opcode == OpCodes.Ldc_I4_3) value = 3;
            else if (instruction.opcode == OpCodes.Ldc_I4_4) value = 4;
            else if (instruction.opcode == OpCodes.Ldc_I4_5) value = 5;
            else if (instruction.opcode == OpCodes.Ldc_I4_6) value = 6;
            else if (instruction.opcode == OpCodes.Ldc_I4_7) value = 7;
            else if (instruction.opcode == OpCodes.Ldc_I4_8) value = 8;
            else if (instruction.opcode == OpCodes.Ldc_I4 && instruction.operand is int integer)
                value = integer;
            else if (instruction.opcode == OpCodes.Ldc_I4_S && instruction.operand is sbyte shortValue)
                value = shortValue;
            else if (instruction.opcode == OpCodes.Ldc_I4_S && instruction.operand is int shortInteger)
                value = unchecked((sbyte)shortInteger);
            else
                return false;
            return true;
        }
    }

    [HarmonyPatch]
    internal static class ObservedNativeMovementStateWriterPatch
    {
        [HarmonyPrepare]
        internal static bool Prepare() =>
            ObservedNativeMovementStateWriterTranspiler.CanPrepareTarget(
                ObservedNativeMovementStateWriterTranspiler.ResolveTarget());

        internal static IEnumerable<MethodBase> TargetMethods() =>
            ObservedNativeMovementStateWriterTranspiler.TargetMethods();

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase __originalMethod) =>
            ObservedNativeMovementStateWriterTranspiler.Rewrite(
                instructions, generator, __originalMethod);
    }
}
