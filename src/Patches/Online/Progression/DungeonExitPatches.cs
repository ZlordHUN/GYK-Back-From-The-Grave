using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(Flow_SaveAndExitDungeon), "RegisterPorts", new Type[0])]
    internal static class DungeonExitPatches
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static;

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            if (instructions == null || !IsMethod(__originalMethod as MethodInfo,
                typeof(Flow_SaveAndExitDungeon), "RegisterPorts", typeof(void), false, Type.EmptyTypes))
                throw Unsupported("unexpected registration target");
            var code = new List<CodeInstruction>();
            var significant = new List<int>();
            foreach (var instruction in instructions)
            {
                if (instruction == null) throw Unsupported("null instruction");
                if (instruction.opcode == OpCodes.Nop && instruction.operand != null)
                    throw Unsupported("NOP has an operand");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                copy.blocks.AddRange(instruction.blocks);
                if (copy.opcode != OpCodes.Nop) significant.Add(code.Count);
                code.Add(copy);
            }
            // The complete installed registration is only 23 significant
            // instructions. Audit its stores, not compiler-generated names.
            if (significant.Count != 23) throw Unsupported("registration instruction count changed");
            var body = new CodeInstruction[significant.Count];
            for (int i = 0; i < body.Length; i++) body[i] = code[significant[i]];
            var closureConstructor = body[0].operand as ConstructorInfo;
            Type closure = closureConstructor?.DeclaringType;
            if (body[0].opcode != OpCodes.Newobj || closureConstructor == null ||
                closureConstructor.IsStatic || closureConstructor.GetParameters().Length != 0 ||
                closure == null || !closure.IsClass || closure.ContainsGenericParameters ||
                closure.DeclaringType != typeof(Flow_SaveAndExitDungeon))
                throw Unsupported("captured input/output closure changed");
            FieldInfo destination = body[7].operand as FieldInfo, output = body[13].operand as FieldInfo;
            var fields = closure.GetFields(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            int destinations = 0, outputs = 0, caches = 0;
            foreach (var field in fields)
            {
                if (Equals(field, destination) && IsField(field, closure, typeof(ValueInput<WorldGameObject>))) destinations++;
                else if (Equals(field, output) && IsField(field, closure, typeof(FlowOutput))) outputs++;
                else if (IsField(field, closure, typeof(GJTimer.VoidDelegate))) caches++;
                else throw Unsupported("unexpected captured closure field");
            }
            if (fields.Length != 3 || destinations != 1 || outputs != 1 || caches != 1)
                throw Unsupported("expected destination, output and native timer cache");
            var callback = body[17].operand as MethodInfo;
            if (callback == null || callback.DeclaringType != closure || callback.IsStatic ||
                callback.ContainsGenericParameters || callback.ReturnType != typeof(void) ||
                !Parameters(callback, new[] { typeof(Flow) }))
                throw Unsupported("captured In callback changed");

            MethodInfo addValue = null;
            foreach (var method in typeof(FlowNode).GetMethods(Members))
                if (method.Name == "AddValueInput" && method.IsGenericMethodDefinition &&
                    method.GetGenericArguments().Length == 1 && Parameters(method, new[] { typeof(string), typeof(string) }))
                {
                    if (addValue != null) throw Unsupported("ambiguous destination input factory");
                    addValue = method.MakeGenericMethod(typeof(WorldGameObject));
                }
            var addOutput = typeof(FlowNode).GetMethod("AddFlowOutput", Members, null,
                new[] { typeof(string), typeof(string) }, null);
            var addInput = typeof(FlowNode).GetMethod("AddFlowInput", Members, null,
                new[] { typeof(string), typeof(FlowHandler), typeof(string) }, null);
            var delegateConstructor = typeof(FlowHandler).GetConstructor(new[] { typeof(object), typeof(IntPtr) });
            var bind = typeof(DungeonExitSource).GetMethod(nameof(DungeonExitSource.Bind), Members, null,
                new[] { typeof(FlowHandler), typeof(Flow_SaveAndExitDungeon) }, null);
            if (!IsMethod(addValue, typeof(FlowNode), "AddValueInput", typeof(ValueInput<WorldGameObject>), false,
                    new[] { typeof(string), typeof(string) }) ||
                !IsMethod(addOutput, typeof(FlowNode), "AddFlowOutput", typeof(FlowOutput), false,
                    new[] { typeof(string), typeof(string) }) ||
                !IsMethod(addInput, typeof(FlowNode), "AddFlowInput", typeof(FlowInput), false,
                    new[] { typeof(string), typeof(FlowHandler), typeof(string) }) || delegateConstructor == null ||
                !IsMethod(bind, typeof(DungeonExitSource), nameof(DungeonExitSource.Bind), typeof(FlowHandler), true,
                    new[] { typeof(FlowHandler), typeof(Flow_SaveAndExitDungeon) }))
                throw Unsupported("registration or binding signature changed");

            Require(body, 1, OpCodes.Stloc_0);
            Require(body, 2, OpCodes.Ldloc_0);
            Require(body, 3, OpCodes.Ldarg_0);
            Require(body, 4, OpCodes.Ldstr, "Destination WGO");
            Require(body, 5, OpCodes.Ldstr, "");
            Require(body, 6, OpCodes.Call, addValue);
            Require(body, 7, OpCodes.Stfld, destination);
            Require(body, 8, OpCodes.Ldloc_0);
            Require(body, 9, OpCodes.Ldarg_0);
            Require(body, 10, OpCodes.Ldstr, "Out");
            Require(body, 11, OpCodes.Ldstr, "");
            Require(body, 12, OpCodes.Call, addOutput);
            Require(body, 13, OpCodes.Stfld, output);
            Require(body, 14, OpCodes.Ldarg_0);
            Require(body, 15, OpCodes.Ldstr, "In");
            Require(body, 16, OpCodes.Ldloc_0);
            Require(body, 17, OpCodes.Ldftn, callback);
            Require(body, 18, OpCodes.Newobj, delegateConstructor);
            Require(body, 19, OpCodes.Ldstr, "");
            Require(body, 20, OpCodes.Call, addInput);
            Require(body, 21, OpCodes.Pop);
            Require(body, 22, OpCodes.Ret);

            // No branch/exception entry may bypass a captured input/output store or
            // enter after delegate construction without passing the binder.
            for (int i = significant[0] + 1; i <= significant[20]; i++)
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                    throw Unsupported("interior branch or exception boundary");
            int insertion = significant[18];
            var result = new List<CodeInstruction>(code.Count + 2);
            for (int i = 0; i < code.Count; i++)
            {
                result.Add(code[i]);
                if (i != insertion) continue;
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, bind));
            }
            return result;
        }

        private static bool IsField(FieldInfo field, Type closure, Type fieldType) =>
            field != null && !field.IsStatic && field.DeclaringType == closure && field.FieldType == fieldType;

        private static bool IsMethod(MethodInfo method, Type owner, string name, Type result, bool isStatic, Type[] parameters) =>
            method != null && method.DeclaringType == owner && method.Name == name && method.ReturnType == result &&
            method.IsStatic == isStatic && !method.ContainsGenericParameters && Parameters(method, parameters);

        private static bool Parameters(MethodBase method, Type[] expected)
        {
            var actual = method.GetParameters();
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++) if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static void Require(CodeInstruction[] body, int index, OpCode opcode, object operand = null)
        {
            if (body[index].opcode != opcode || !Equals(body[index].operand, operand))
                throw Unsupported("native input/output stores or In registration changed");
        }

        private static InvalidOperationException Unsupported(string reason) =>
            new InvalidOperationException("Unsupported native dungeon-exit registration IL: " + reason);
    }
}
