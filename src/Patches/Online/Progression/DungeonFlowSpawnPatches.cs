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
    internal static class DungeonFlowSpawnRegistrationPatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return DungeonFlowSpawnPatchShape.Register(typeof(Flow_SpawnWGO));
            yield return DungeonFlowSpawnPatchShape.Register(typeof(Flow_SpawnWSO));
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool wgo = DungeonFlowSpawnPatchShape.IsWGO(__originalMethod, false);
            Type node = wgo ? typeof(Flow_SpawnWGO) : typeof(Flow_SpawnWSO);
            var callback = DungeonFlowSpawnPatchShape.Callback(node);
            var constructor = typeof(FlowHandler).GetConstructor(new[] { typeof(object), typeof(IntPtr) });
            var add = DungeonFlowSpawnPatchShape.Method(typeof(FlowNode), "AddFlowInput", typeof(FlowInput), false,
                typeof(string), typeof(FlowHandler), typeof(string));
            var helper = DungeonFlowSpawnPatchShape.Helper(wgo ? "BindWGO" : "BindWSO", typeof(FlowHandler), typeof(FlowHandler), node);
            var code = DungeonFlowSpawnPatchShape.Read(instructions, out var significant);
            DungeonFlowSpawnPatchShape.ValidateCapturedPorts(code, significant, callback.DeclaringType, wgo);
            int match = -1, constructors = 0, callbacks = 0, adds = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (Equals(item.operand, callback)) callbacks++;
                if (Equals(item.operand, add)) adds++;
                if (!Equals(item.operand, constructor)) continue;
                constructors++;
                if (p < 4 || p + 2 >= significant.Count || item.opcode != OpCodes.Newobj ||
                    code[significant[p - 4]].opcode != OpCodes.Ldarg_0 ||
                    !DungeonFlowSpawnPatchShape.Is(code[significant[p - 3]], OpCodes.Ldstr, "In") ||
                    code[significant[p - 2]].opcode != OpCodes.Ldloc_0 ||
                    !DungeonFlowSpawnPatchShape.Is(code[significant[p - 1]], OpCodes.Ldftn, callback) ||
                    !DungeonFlowSpawnPatchShape.Is(code[significant[p + 1]], OpCodes.Ldstr, "") ||
                    !DungeonFlowSpawnPatchShape.Is(code[significant[p + 2]], OpCodes.Call, add))
                    throw DungeonFlowSpawnPatchShape.Unsupported("input-handler construction changed");
                DungeonFlowSpawnPatchShape.NoInterior(code, significant[p - 4], significant[p + 2], significant[p]);
                match = significant[p];
            }
            if (constructor == null || constructors != 1 || callbacks != 1 || adds != 1 || match < 0)
                throw DungeonFlowSpawnPatchShape.Unsupported("expected one bound In handler");
            var result = new List<CodeInstruction>(code.Count + 2);
            for (int i = 0; i < code.Count; i++)
            {
                if (i != match) { result.Add(code[i]); continue; }
                DungeonFlowSpawnPatchShape.After(result, code[i], new[] {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Call, helper) });
            }
            return result;
        }
    }

    [HarmonyPatch]
    internal static class DungeonFlowSpawnCallbackPatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            yield return DungeonFlowSpawnPatchShape.Callback(typeof(Flow_SpawnWGO));
            yield return DungeonFlowSpawnPatchShape.Callback(typeof(Flow_SpawnWSO));
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            bool wgo = DungeonFlowSpawnPatchShape.IsWGO(__originalMethod, true);
            Type node = wgo ? typeof(Flow_SpawnWGO) : typeof(Flow_SpawnWSO);
            Type closure = __originalMethod.DeclaringType;
            var flags = DungeonFlowSpawnPatchShape.Members;
            var owner = closure.GetField("<>4__this", flags);
            var point = closure.GetField("par_go", flags);
            var id = closure.GetField("par_obj_id", flags);
            var output = closure.GetField("flow_out", flags);
            var resultField = node.GetField(wgo ? "o_wgo" : "o_wso", flags);
            var getString = DungeonFlowSpawnPatchShape.Value(typeof(string));
            var getObject = DungeonFlowSpawnPatchShape.Value(typeof(GameObject));
            var getBool = DungeonFlowSpawnPatchShape.Value(typeof(bool));
            var flowCall = DungeonFlowSpawnPatchShape.Method(typeof(FlowOutput), "Call", typeof(void), false, typeof(Flow));
            var validate = DungeonFlowSpawnPatchShape.Helper("Validate", typeof(void), typeof(FlowNode));
            var code = DungeonFlowSpawnPatchShape.Read(instructions, out var significant);
            var replace = new Dictionary<int, MethodInfo>();
            var after = new HashSet<int>();
            var before = new HashSet<int>();
            int idReads = 0, pointReads = 0, tagReads = 0, boolReads = 0, flowCalls = 0, mutations = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (Equals(item.operand, getString) || Equals(item.operand, getObject) || Equals(item.operand, getBool))
                {
                    if (p < 2 || !DungeonFlowSpawnPatchShape.IsCall(item, (MethodInfo)item.operand) ||
                        code[significant[p - 2]].opcode != OpCodes.Ldarg_0 || code[significant[p - 1]].opcode != OpCodes.Ldfld)
                        throw DungeonFlowSpawnPatchShape.Unsupported("captured input evaluation changed");
                    object field = code[significant[p - 1]].operand;
                    if (Equals(field, id) && Equals(item.operand, getString)) idReads++;
                    else if (Equals(field, point) && Equals(item.operand, getObject)) pointReads++;
                    else if (wgo && Equals(field, closure.GetField("par_custom_tag", flags)) && Equals(item.operand, getString)) tagReads++;
                    else if (wgo && Equals(field, closure.GetField("par_do_on_came", flags)) && Equals(item.operand, getBool)) boolReads++;
                    else throw DungeonFlowSpawnPatchShape.Unsupported("unknown captured input");
                    DungeonFlowSpawnPatchShape.NoInterior(code, significant[p - 2], significant[p] - 1);
                    after.Add(significant[p]);
                }
                if (Equals(item.operand, resultField) && item.opcode == OpCodes.Stfld) mutations++;
                if (!Equals(item.operand, flowCall)) continue;
                flowCalls++;
                RequireArguments(code, significant, p, new[] {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, output), new CodeInstruction(OpCodes.Ldarg_1) });
                if (item.opcode != OpCodes.Callvirt) throw DungeonFlowSpawnPatchShape.Unsupported("Out invocation changed");
                before.Add(significant[p]);
            }
            if (idReads != (wgo ? 2 : 3) || pointReads != (wgo ? 3 : 2) || tagReads != (wgo ? 1 : 0) ||
                boolReads != (wgo ? 1 : 0) || flowCalls != 1 || mutations != 1)
                throw DungeonFlowSpawnPatchShape.Unsupported("input/output invocation counts changed");
            int catchEntry = -1;
            if (wgo)
            {
                var spawn = DungeonFlowSpawnPatchShape.Method(typeof(GS), "Spawn", typeof(WorldGameObject), true, typeof(string), typeof(Transform), typeof(string));
                var came = DungeonFlowSpawnPatchShape.Method(typeof(WorldGameObject), "OnCameToGDPoint", typeof(void), false, typeof(GDPoint));
                int spawnIndex = Unique(code, spawn, OpCodes.Call), cameIndex = Unique(code, came, OpCodes.Callvirt);
                int p = significant.IndexOf(spawnIndex);
                RequireArguments(code, significant, p, new[] {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, id), new CodeInstruction(OpCodes.Callvirt, getString),
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, point), new CodeInstruction(OpCodes.Callvirt, getObject),
                    new CodeInstruction(OpCodes.Callvirt, typeof(GameObject).GetProperty("transform").GetGetMethod()),
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, closure.GetField("par_custom_tag", flags)),
                    new CodeInstruction(OpCodes.Callvirt, getString) });
                RequireArguments(code, significant, significant.IndexOf(cameIndex), new[] {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, owner),
                    new CodeInstruction(OpCodes.Ldfld, resultField), new CodeInstruction(OpCodes.Ldloc_0) });
                replace.Add(spawnIndex, DungeonFlowSpawnPatchShape.Helper("SpawnWGO", typeof(WorldGameObject), typeof(string), typeof(Transform), typeof(string), node));
                replace.Add(cameIndex, DungeonFlowSpawnPatchShape.Helper("OnCameToPoint", typeof(void), typeof(WorldGameObject), typeof(GDPoint), node));
                if (__originalMethod.GetMethodBody().ExceptionHandlingClauses.Count != 0 || code.Exists(item => item.blocks.Count != 0))
                    throw DungeonFlowSpawnPatchShape.Unsupported("WGO callback exception layout changed");
            }
            else
            {
                var instantiate = DungeonFlowSpawnPatchShape.Instantiate();
                var setter = DungeonFlowSpawnPatchShape.Method(typeof(Transform), "set_position", typeof(void), false, typeof(Vector3));
                var load = DungeonFlowSpawnPatchShape.Load();
                int instantiateIndex = Unique(code, instantiate, OpCodes.Call), setterIndex = Unique(code, setter, OpCodes.Callvirt);
                int loadIndex = Unique(code, load, OpCodes.Call);
                RequireArguments(code, significant, significant.IndexOf(instantiateIndex), new[] {
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, owner), new CodeInstruction(OpCodes.Ldfld, resultField),
                    new CodeInstruction(OpCodes.Ldsfld, typeof(MainGame).GetField("me", flags)),
                    new CodeInstruction(OpCodes.Ldfld, typeof(MainGame).GetField("world_root", flags)), new CodeInstruction(OpCodes.Ldc_I4_0) });
                RequireArguments(code, significant, significant.IndexOf(setterIndex), new[] {
                    new CodeInstruction(OpCodes.Ldloc_0), new CodeInstruction(OpCodes.Callvirt, typeof(Component).GetProperty("transform").GetGetMethod()),
                    new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, point), new CodeInstruction(OpCodes.Callvirt, getObject),
                    new CodeInstruction(OpCodes.Callvirt, typeof(GameObject).GetProperty("transform").GetGetMethod()),
                    new CodeInstruction(OpCodes.Callvirt, typeof(Transform).GetProperty("position").GetGetMethod()) });
                replace.Add(instantiateIndex, DungeonFlowSpawnPatchShape.Helper("InstantiateWSO", typeof(WorldSimpleObject),
                    typeof(WorldSimpleObject), typeof(Transform), typeof(bool), node));
                replace.Add(setterIndex, DungeonFlowSpawnPatchShape.Helper("SetWSOPosition", typeof(void), typeof(Transform), typeof(Vector3), node));
                after.Add(loadIndex);
                var clauses = __originalMethod.GetMethodBody().ExceptionHandlingClauses;
                if (clauses.Count != 1 || clauses[0].Flags != ExceptionHandlingClauseOptions.Clause || clauses[0].CatchType != typeof(Exception))
                    throw DungeonFlowSpawnPatchShape.Unsupported("WSO native catch layout changed");
                int catches = 0, starts = 0, ends = 0;
                for (int i = 0; i < code.Count; i++)
                    foreach (var block in code[i].blocks)
                    {
                        if (block.blockType == ExceptionBlockType.BeginExceptionBlock) starts++;
                        else if (block.blockType == ExceptionBlockType.EndExceptionBlock) ends++;
                        else if (block.blockType == ExceptionBlockType.BeginCatchBlock && block.catchType == typeof(Exception)) { catches++; catchEntry = i; }
                        else throw DungeonFlowSpawnPatchShape.Unsupported("unknown WSO exception region");
                    }
                if (catches != 1 || starts != 1 || ends != 1 || catchEntry < 0 || code[catchEntry].opcode != OpCodes.Stloc_1 ||
                    catchEntry <= instantiateIndex || catchEntry >= setterIndex)
                    throw DungeonFlowSpawnPatchShape.Unsupported("WSO exception handler entry changed");
            }
            var result = new List<CodeInstruction>();
            for (int i = 0; i < code.Count; i++)
            {
                if (i == catchEntry)
                {
                    DungeonFlowSpawnPatchShape.Before(result, code[i], new[] { new CodeInstruction(OpCodes.Dup),
                        new CodeInstruction(OpCodes.Call, DungeonFlowSpawnPatchShape.Helper("RethrowCancellation", typeof(void), typeof(Exception))) });
                }
                else if (replace.TryGetValue(i, out var helper))
                {
                    var call = new CodeInstruction(OpCodes.Call, helper);
                    var first = new CodeInstruction(OpCodes.Ldarg_0);
                    first.labels.AddRange(code[i].labels);
                    foreach (var block in code[i].blocks)
                        if (block.blockType == ExceptionBlockType.EndExceptionBlock) call.blocks.Add(block); else first.blocks.Add(block);
                    result.Add(first); result.Add(new CodeInstruction(OpCodes.Ldfld, owner)); result.Add(call);
                }
                else if (before.Contains(i)) DungeonFlowSpawnPatchShape.Before(result, code[i], Guard(owner, validate));
                else if (after.Contains(i)) DungeonFlowSpawnPatchShape.After(result, code[i], Guard(owner, validate));
                else result.Add(code[i]);
            }
            return result;
        }

        private static CodeInstruction[] Guard(FieldInfo owner, MethodInfo validate) => new[] {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, owner), new CodeInstruction(OpCodes.Call, validate) };

        private static int Unique(List<CodeInstruction> code, MethodInfo method, OpCode opcode)
        {
            int index = -1, count = 0;
            for (int i = 0; i < code.Count; i++)
                if (Equals(code[i].operand, method))
                {
                    if (code[i].opcode != opcode) throw DungeonFlowSpawnPatchShape.Unsupported("native call opcode changed");
                    index = i; count++;
                }
            if (count != 1) throw DungeonFlowSpawnPatchShape.Unsupported("expected one native effect call");
            return index;
        }

        private static void RequireArguments(List<CodeInstruction> code, List<int> significant, int p, CodeInstruction[] expected)
        {
            if (p < expected.Length) throw DungeonFlowSpawnPatchShape.Unsupported("missing native effect arguments");
            for (int j = 0; j < expected.Length; j++)
            {
                var actual = code[significant[p - expected.Length + j]];
                if (!DungeonFlowSpawnPatchShape.Is(actual, expected[j].opcode, expected[j].operand))
                    throw DungeonFlowSpawnPatchShape.Unsupported("native effect argument evaluation changed");
            }
            DungeonFlowSpawnPatchShape.NoInterior(code, significant[p - expected.Length], significant[p] - 1);
        }
    }

    internal static class DungeonFlowSpawnPatchShape
    {
        internal const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        internal static MethodInfo Register(Type type) => Method(type, "RegisterPorts", typeof(void), false);
        internal static bool IsWGO(MethodBase method, bool callback)
        {
            if (Equals(method, callback ? Callback(typeof(Flow_SpawnWGO)) : Register(typeof(Flow_SpawnWGO)))) return true;
            if (Equals(method, callback ? Callback(typeof(Flow_SpawnWSO)) : Register(typeof(Flow_SpawnWSO)))) return false;
            throw Unsupported("unexpected spawn node method");
        }
        internal static MethodInfo Callback(Type node)
        {
            bool wgo = node == typeof(Flow_SpawnWGO);
            if (!wgo && node != typeof(Flow_SpawnWSO)) throw Unsupported("unexpected spawn node");
            MethodInfo found = null;
            foreach (Type closure in node.GetNestedTypes(Members))
            {
                if (!closure.IsDefined(typeof(CompilerGeneratedAttribute), false)) continue;
                foreach (MethodInfo method in closure.GetMethods(Members | BindingFlags.DeclaredOnly))
                {
                    if (!method.Name.StartsWith("<RegisterPorts>b__", StringComparison.Ordinal) || method.ReturnType != typeof(void)) continue;
                    var parameters = method.GetParameters();
                    if (found != null || method.IsStatic || method.IsGenericMethod || parameters.Length != 1 || parameters[0].ParameterType != typeof(Flow))
                        throw Unsupported("spawn input callback changed");
                    var fields = new Dictionary<string, Type> { { "<>4__this", node }, { "par_go", typeof(ValueInput<GameObject>) },
                        { "par_obj_id", typeof(ValueInput<string>) }, { "flow_out", typeof(FlowOutput) } };
                    if (wgo) { fields.Add("par_custom_tag", typeof(ValueInput<string>)); fields.Add("par_do_on_came", typeof(ValueInput<bool>)); }
                    foreach (var field in closure.GetFields(Members | BindingFlags.DeclaredOnly))
                        if (field.IsStatic || !fields.TryGetValue(field.Name, out var type) || type != field.FieldType || !fields.Remove(field.Name))
                            throw Unsupported("spawn captured field changed");
                    if (fields.Count != 0) throw Unsupported("spawn captured field missing");
                    found = method;
                }
            }
            if (found == null) throw Unsupported("missing spawn input callback");
            return found;
        }
        internal static MethodInfo Value(Type type) => typeof(ValueInput<>).MakeGenericType(type).GetProperty("value", Members | BindingFlags.DeclaredOnly).GetGetMethod();
        internal static void ValidateCapturedPorts(List<CodeInstruction> code, List<int> significant, Type closure, bool wgo)
        {
            var names = new Dictionary<string, string> { { "par_go", "Point" }, { "par_obj_id", wgo ? "Object id" : "WSO id" }, { "flow_out", "Out" } };
            if (wgo) { names.Add("par_custom_tag", "Custom tag"); names.Add("par_do_on_came", "Do OnCame to GDPoint"); }
            int assigns = 0;
            for (int p = 0; p < significant.Count; p++)
            {
                var item = code[significant[p]];
                if (!(item.operand is FieldInfo field) || field.DeclaringType != closure || item.opcode != OpCodes.Stfld) continue;
                if (field.Name == "<>4__this")
                {
                    if (p < 2 || code[significant[p - 2]].opcode != OpCodes.Ldloc_0 || code[significant[p - 1]].opcode != OpCodes.Ldarg_0)
                        throw Unsupported("captured spawn node assignment changed");
                    NoInterior(code, significant[p - 2], significant[p]); assigns++; continue;
                }
                if (!names.TryGetValue(field.Name, out var name) || p < 5 ||
                    code[significant[p - 5]].opcode != OpCodes.Ldloc_0 || code[significant[p - 4]].opcode != OpCodes.Ldarg_0 ||
                    !Is(code[significant[p - 3]], OpCodes.Ldstr, name) || !Is(code[significant[p - 2]], OpCodes.Ldstr, "") ||
                    code[significant[p - 1]].opcode != OpCodes.Call || !(code[significant[p - 1]].operand is MethodInfo add) ||
                    add.DeclaringType != typeof(FlowNode) || add.IsStatic || add.ReturnType != field.FieldType ||
                    add.Name != (field.Name == "flow_out" ? "AddFlowOutput" : "AddValueInput"))
                    throw Unsupported("captured input/output registration changed");
                var parameters = add.GetParameters();
                if (parameters.Length != 2 || parameters[0].ParameterType != typeof(string) || parameters[1].ParameterType != typeof(string) ||
                    (field.Name == "flow_out" ? add.IsGenericMethod : !add.IsGenericMethod || add.GetGenericArguments().Length != 1 ||
                        add.GetGenericArguments()[0] != field.FieldType.GetGenericArguments()[0]))
                    throw Unsupported("captured port factory signature changed");
                NoInterior(code, significant[p - 5], significant[p]); names.Remove(field.Name);
            }
            if (assigns != 1 || names.Count != 0) throw Unsupported("missing or repeated captured node/ports");
        }
        internal static MethodInfo Helper(string name, Type result, params Type[] parameters) => Method(typeof(DungeonFlowSpawnScope), name, result, true, parameters);
        internal static MethodInfo Method(Type type, string name, Type result, bool isStatic, params Type[] parameters)
        {
            var method = type.GetMethod(name, Members, null, parameters, null);
            if (method == null || method.IsStatic != isStatic || method.ReturnType != result || method.IsGenericMethod)
                throw Unsupported("native/helper method signature changed: " + name);
            return method;
        }
        internal static MethodInfo Instantiate() => Generic(typeof(UnityEngine.Object), "Instantiate", typeof(WorldSimpleObject),
            typeof(WorldSimpleObject), typeof(Transform), typeof(bool));
        internal static MethodInfo Load() => Generic(typeof(Resources), "Load", typeof(WorldSimpleObject), typeof(string));
        private static MethodInfo Generic(Type owner, string name, Type result, params Type[] parameters)
        {
            MethodInfo found = null;
            foreach (var method in owner.GetMethods(Members))
            {
                if (method.Name != name || !method.IsStatic || !method.IsGenericMethodDefinition || method.GetGenericArguments().Length != 1) continue;
                var concrete = method.MakeGenericMethod(typeof(WorldSimpleObject)); var args = concrete.GetParameters();
                if (args.Length != parameters.Length || concrete.ReturnType != result) continue;
                bool matches = true; for (int i = 0; i < args.Length; i++) if (args[i].ParameterType != parameters[i]) matches = false;
                if (!matches) continue;
                if (found != null) throw Unsupported("ambiguous native generic call"); found = concrete;
            }
            if (found == null) throw Unsupported("missing native generic call"); return found;
        }
        internal static bool Is(CodeInstruction instruction, OpCode opcode, object operand) => instruction.opcode == opcode && Equals(instruction.operand, operand);
        internal static bool IsCall(CodeInstruction instruction, MethodInfo method) => Equals(instruction.operand, method) &&
            (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt);
        internal static List<CodeInstruction> Read(IEnumerable<CodeInstruction> instructions, out List<int> significant)
        {
            if (instructions == null) throw Unsupported("missing instructions");
            var result = new List<CodeInstruction>(instructions); significant = new List<int>();
            for (int i = 0; i < result.Count; i++)
            {
                if (result[i] == null || (result[i].opcode == OpCodes.Nop && result[i].operand != null)) throw Unsupported("invalid instruction");
                if (result[i].opcode != OpCodes.Nop) significant.Add(i);
            }
            return result;
        }
        internal static void NoInterior(List<CodeInstruction> code, int first, int last, int allowBlocks = -1)
        {
            for (int i = first + 1; i <= last; i++)
                if (code[i].labels.Count != 0 || (i != allowBlocks && code[i].blocks.Count != 0)) throw Unsupported("interior entry into native expression");
        }
        internal static void Before(List<CodeInstruction> result, CodeInstruction original, CodeInstruction[] added)
        {
            var retained = new CodeInstruction(original.opcode, original.operand);
            added[0].labels.AddRange(original.labels);
            foreach (var block in original.blocks)
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) retained.blocks.Add(block); else added[0].blocks.Add(block);
            result.AddRange(added); result.Add(retained);
        }
        internal static void After(List<CodeInstruction> result, CodeInstruction original, CodeInstruction[] added)
        {
            var retained = new CodeInstruction(original.opcode, original.operand);
            retained.labels.AddRange(original.labels);
            foreach (var block in original.blocks)
                if (block.blockType == ExceptionBlockType.EndExceptionBlock) added[added.Length - 1].blocks.Add(block); else retained.blocks.Add(block);
            result.Add(retained); result.AddRange(added);
        }
        internal static InvalidOperationException Unsupported(string message) => new InvalidOperationException("Unsupported native dungeon Flow spawn IL: " + message);
    }
}
