using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class DungeonPointLookupRegistrationPatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return DungeonPointLookupPatchShape.Register(typeof(Flow_FindGDPoint));
            yield return DungeonPointLookupPatchShape.Register(typeof(Flow_FindGDPoints));
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool single = DungeonPointLookupPatchShape.IsSingle(__originalMethod, false);
            Type node = single ? typeof(Flow_FindGDPoint) : typeof(Flow_FindGDPoints);
            Type value = single ? typeof(GameObject) : typeof(List<GameObject>);
            Type handler = typeof(ValueHandler<>).MakeGenericType(value);
            MethodInfo callback = DungeonPointLookupPatchShape.Callback(node);
            ConstructorInfo constructor = handler.GetConstructor(new[] { typeof(object), typeof(IntPtr) });
            MethodInfo helper = typeof(DungeonPointLookupScope).GetMethod(single ? nameof(DungeonPointLookupScope.BindPoint) : nameof(DungeonPointLookupScope.BindPoints),
                DungeonPointLookupPatchShape.Members, null, new[] { handler, node }, null);
            MethodInfo add = DungeonPointLookupPatchShape.AddOutput(single, value);
            if (constructor == null || helper == null || !helper.IsStatic || helper.ReturnType != handler)
                throw DungeonPointLookupPatchShape.Unsupported("lookup handler binding signature changed");
            var code = DungeonPointLookupPatchShape.Read(instructions, out var significant);
            int match = -1, constructors = 0, callbacks = 0, adds = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (Equals(item.operand, callback)) callbacks++;
                if (Equals(item.operand, add)) adds++;
                if (!Equals(item.operand, constructor)) continue;
                constructors++;
                int next = p + (single ? 2 : 1);
                if (p < 2 || next >= significant.Count || item.opcode != OpCodes.Newobj ||
                    code[significant[p - 2]].opcode != OpCodes.Ldloc_0 ||
                    code[significant[p - 1]].opcode != OpCodes.Ldftn || !Equals(code[significant[p - 1]].operand, callback) ||
                    (single && (code[significant[p + 1]].opcode != OpCodes.Ldstr || !Equals(code[significant[p + 1]].operand, ""))) ||
                    code[significant[next]].opcode != OpCodes.Call || !Equals(code[significant[next]].operand, add))
                    throw DungeonPointLookupPatchShape.Unsupported("lookup value-handler construction changed");
                for (int i = significant[p - 2] + 1; i <= significant[next]; i++)
                    if (code[i].labels.Count != 0 || (i != significant[p] && code[i].blocks.Count != 0))
                        throw DungeonPointLookupPatchShape.Unsupported("interior entry into lookup handler binding");
                match = significant[p];
            }
            if (constructors != 1 || callbacks != 1 || adds != 1 || match < 0)
                throw DungeonPointLookupPatchShape.Unsupported("expected one bound lookup output");
            var result = new List<CodeInstruction>(code.Count + 2);
            for (int i = 0; i < code.Count; i++)
            {
                if (i != match) { result.Add(code[i]); continue; }
                var construct = new CodeInstruction(code[i].opcode, code[i].operand);
                construct.labels.AddRange(code[i].labels);
                var bind = new CodeInstruction(OpCodes.Call, helper);
                foreach (var block in code[i].blocks)
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock) bind.blocks.Add(block);
                    else construct.blocks.Add(block);
                result.Add(construct); result.Add(new CodeInstruction(OpCodes.Ldarg_0)); result.Add(bind);
            }
            return result;
        }
    }

    [HarmonyPatch]
    internal static class DungeonPointLookupQueryPatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return DungeonPointLookupPatchShape.Callback(typeof(Flow_FindGDPoint));
            yield return DungeonPointLookupPatchShape.Callback(typeof(Flow_FindGDPoints));
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool single = DungeonPointLookupPatchShape.IsSingle(__originalMethod, true);
            Type closure = __originalMethod.DeclaringType;
            var flags = DungeonPointLookupPatchShape.Members;
            FieldInfo name = closure.GetField("par_name", flags), tag = closure.GetField("par_ctag", flags);
            FieldInfo ignore = single ? closure.GetField("par_ignore_errors", flags) : null;
            MethodInfo stringValue = typeof(ValueInput<string>).GetProperty("value", flags | BindingFlags.DeclaredOnly)?.GetGetMethod();
            MethodInfo boolValue = typeof(ValueInput<bool>).GetProperty("value", flags | BindingFlags.DeclaredOnly)?.GetGetMethod();
            if (stringValue == null || boolValue == null) throw DungeonPointLookupPatchShape.Unsupported("lookup value-input getter changed");
            MethodInfo[] native = DungeonPointLookupPatchShape.Queries();
            var code = DungeonPointLookupPatchShape.Read(instructions, out var significant);
            var replacements = new Dictionary<int, Tuple<FieldInfo, MethodInfo>>();
            int names = 0, tags = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                int kind = -1;
                for (int q = 0; q < native.Length; q++) if (Equals(item.operand, native[q])) kind = q;
                if (kind < 0) continue;
                if ((single && kind >= 2) || (!single && kind < 2) || item.opcode != OpCodes.Call)
                    throw DungeonPointLookupPatchShape.Unsupported("unexpected native lookup call");
                bool byName = kind % 2 == 0;
                if (byName) names++; else tags++;
                FieldInfo selected = byName ? name : tag;
                int length = single ? (byName ? 8 : 9) : 3;
                if (p < length) throw DungeonPointLookupPatchShape.Unsupported("missing lookup arguments");
                Func<int, CodeInstruction> at = offset => code[significant[p - length + offset]];
                if (at(0).opcode != OpCodes.Ldarg_0 || !Is(at(1), OpCodes.Ldfld, selected) || !IsCall(at(2), stringValue) ||
                    (single && (at(3).opcode != OpCodes.Ldarg_0 || !Is(at(4), OpCodes.Ldfld, ignore) ||
                        !IsCall(at(5), boolValue) || at(6).opcode != OpCodes.Ldc_I4_0 || at(7).opcode != OpCodes.Ceq)) ||
                    (single && !byName && at(8).opcode != OpCodes.Ldc_I4_1))
                    throw DungeonPointLookupPatchShape.Unsupported("native lookup argument evaluation changed");
                for (int i = significant[p - length] + 1; i < significant[p]; i++)
                    if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                        throw DungeonPointLookupPatchShape.Unsupported("interior entry into lookup argument evaluation");
                string helperName = single ? (byName ? nameof(DungeonPointLookupScope.GetByName) : nameof(DungeonPointLookupScope.GetByTag)) :
                    (byName ? nameof(DungeonPointLookupScope.GetAllByName) : nameof(DungeonPointLookupScope.GetAllByTag));
                var args = new List<Type>();
                foreach (ParameterInfo parameter in native[kind].GetParameters()) args.Add(parameter.ParameterType);
                args.Add(typeof(ValueInput<string>));
                MethodInfo helper = typeof(DungeonPointLookupScope).GetMethod(helperName, flags, null, args.ToArray(), null);
                if (helper == null || !helper.IsStatic || helper.ReturnType != native[kind].ReturnType)
                    throw DungeonPointLookupPatchShape.Unsupported("lookup query helper changed");
                replacements.Add(significant[p], Tuple.Create(selected, helper));
            }
            if (names != 1 || tags != 1) throw DungeonPointLookupPatchShape.Unsupported("expected name and tag lookup branches");
            var result = new List<CodeInstruction>(code.Count + 4);
            for (int i = 0; i < code.Count; i++)
            {
                if (!replacements.TryGetValue(i, out var replacement)) { result.Add(code[i]); continue; }
                var owner = new CodeInstruction(OpCodes.Ldarg_0);
                owner.labels.AddRange(code[i].labels);
                var call = new CodeInstruction(OpCodes.Call, replacement.Item2);
                foreach (var block in code[i].blocks)
                    if (block.blockType == ExceptionBlockType.EndExceptionBlock) call.blocks.Add(block);
                    else owner.blocks.Add(block);
                result.Add(owner); result.Add(new CodeInstruction(OpCodes.Ldfld, replacement.Item1)); result.Add(call);
            }
            return result;
        }

        private static bool Is(CodeInstruction instruction, OpCode opcode, object operand) => instruction.opcode == opcode && Equals(instruction.operand, operand);
        private static bool IsCall(CodeInstruction instruction, MethodInfo method) =>
            (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) && Equals(instruction.operand, method);
    }

    internal static class DungeonPointLookupPatchShape
    {
        internal const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        internal static MethodInfo Register(Type type)
        {
            var method = type.GetMethod("RegisterPorts", Members | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                throw Unsupported("lookup registration signature changed");
            return method;
        }

        internal static bool IsSingle(MethodBase method, bool callback)
        {
            if (Equals(method, callback ? Callback(typeof(Flow_FindGDPoint)) : Register(typeof(Flow_FindGDPoint)))) return true;
            if (Equals(method, callback ? Callback(typeof(Flow_FindGDPoints)) : Register(typeof(Flow_FindGDPoints)))) return false;
            throw Unsupported("unexpected lookup node method");
        }

        internal static MethodInfo Callback(Type node)
        {
            bool single = node == typeof(Flow_FindGDPoint);
            if (!single && node != typeof(Flow_FindGDPoints)) throw Unsupported("unexpected lookup node type");
            MethodInfo result = null;
            foreach (Type closure in node.GetNestedTypes(Members))
            {
                if (!closure.IsDefined(typeof(CompilerGeneratedAttribute), false)) continue;
                foreach (MethodInfo method in closure.GetMethods(Members | BindingFlags.DeclaredOnly))
                {
                    if (!method.Name.StartsWith("<RegisterPorts>b__", StringComparison.Ordinal)) continue;
                    FieldInfo name = closure.GetField("par_name", Members), tag = closure.GetField("par_ctag", Members);
                    FieldInfo ignore = closure.GetField("par_ignore_errors", Members);
                    if (result != null || method.IsStatic || method.IsGenericMethod || method.GetParameters().Length != 0 ||
                        method.ReturnType != (single ? typeof(GameObject) : typeof(List<GameObject>)) ||
                        name == null || name.IsStatic || name.FieldType != typeof(ValueInput<string>) ||
                        tag == null || tag.IsStatic || tag.FieldType != typeof(ValueInput<string>) ||
                        (single && (ignore == null || ignore.IsStatic || ignore.FieldType != typeof(ValueInput<bool>))) ||
                        closure.GetFields(Members | BindingFlags.DeclaredOnly).Length != (single ? 3 : 2))
                        throw Unsupported("lookup callback closure changed");
                    result = method;
                }
            }
            if (result == null) throw Unsupported("missing lookup callback");
            return result;
        }

        internal static MethodInfo[] Queries() => new[]
        {
            Query("GetGDPointByName", typeof(GDPoint), typeof(string), typeof(bool)),
            Query("GetGDPointByGDTag", typeof(GDPoint), typeof(string), typeof(bool), typeof(bool)),
            Query("GetGDPointsByName", typeof(List<GameObject>), typeof(string)),
            Query("GetGDPointsByGDTag", typeof(List<GameObject>), typeof(string))
        };

        private static MethodInfo Query(string name, Type result, params Type[] parameters)
        {
            var method = typeof(WorldMap).GetMethod(name, Members, null, parameters, null);
            if (method == null || !method.IsStatic || method.ReturnType != result) throw Unsupported("native lookup API changed");
            return method;
        }

        internal static MethodInfo AddOutput(bool single, Type value)
        {
            MethodInfo result = null;
            foreach (var method in typeof(FlowNode).GetMethods(Members))
            {
                if (method.Name != "AddValueOutput" || !method.IsGenericMethodDefinition || method.GetGenericArguments().Length != 1) continue;
                var parameters = method.GetParameters();
                if (parameters.Length != 3 || parameters[0].ParameterType != typeof(string)) continue;
                int delegateIndex = single ? 1 : 2, textIndex = single ? 2 : 1;
                Type argument = parameters[delegateIndex].ParameterType;
                if (parameters[textIndex].ParameterType != typeof(string) || !argument.IsGenericType || argument.GetGenericTypeDefinition() != typeof(ValueHandler<>)) continue;
                if (result != null) throw Unsupported("ambiguous native output registration overload");
                result = method.MakeGenericMethod(value);
            }
            if (result == null || result.IsStatic || result.ReturnType != typeof(ValueOutput<>).MakeGenericType(value))
                throw Unsupported("native output registration signature changed");
            return result;
        }

        internal static List<CodeInstruction> Read(IEnumerable<CodeInstruction> instructions, out List<int> significant)
        {
            if (instructions == null) throw Unsupported("missing instructions");
            var result = new List<CodeInstruction>(instructions); significant = new List<int>();
            for (int i = 0; i < result.Count; i++)
            {
                var item = result[i];
                if (item == null || (item.opcode == OpCodes.Nop && item.operand != null)) throw Unsupported("invalid instruction");
                if (item.opcode != OpCodes.Nop) significant.Add(i);
            }
            return result;
        }

        internal static InvalidOperationException Unsupported(string message) => new InvalidOperationException("Unsupported native dungeon point lookup IL: " + message);
    }
}
