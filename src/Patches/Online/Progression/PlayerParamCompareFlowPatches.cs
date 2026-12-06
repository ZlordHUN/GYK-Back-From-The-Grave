using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using NodeCanvas.Framework;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Keep the native player-parameter compare nodes from reading a null or
    /// missing key in an admitted online flow. The registered callback retains
    /// the exact ports created by RegisterPorts and reads the connected key
    /// once before using the native WorldGameObject reader.
    /// </summary>
    internal static class PlayerParamCompareFlowPatches
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Type[] CompareTypes =
        {
            typeof(Flow_PlayerParamCompare),
            typeof(Flow_PlayerParamCompareInt)
        };

        private static readonly Dictionary<ushort, OpCode> OpCodesByValue = BuildOpCodeMap();
        private static readonly ConditionalWeakTable<MyFlowNode, CompareBinding> Bindings =
            new ConditionalWeakTable<MyFlowNode, CompareBinding>();
        private static readonly object BindingsGate = new object();
        private static readonly object FlowInputMetadataGate = new object();
        private static FlowInputMetadata flowInputMetadata;
        private static string flowInputMetadataError;
        private static bool flowInputMetadataResolved;

        internal static bool TryInstall(Harmony harmony, out string error)
        {
            error = "native compare reader protection could not be installed";
            if (harmony == null)
            {
                error = "native compare reader protection has no Harmony instance";
                return false;
            }
            if (!TryGetFlowInputMetadata(out _, out error)) return false;

            try
            {
                MethodInfo transpiler = typeof(PlayerParamCompareFlowPatches).GetMethod(
                    nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic);
                if (transpiler == null)
                {
                    error = "native compare reader transpiler is unavailable";
                    return false;
                }

                foreach (Type type in CompareTypes)
                {
                    MethodInfo target = type.GetMethod("RegisterPorts", Members, null,
                        Type.EmptyTypes, null);
                    if (target == null)
                    {
                        error = "native compare RegisterPorts is unavailable for " + type.FullName;
                        return false;
                    }
                    harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                }
                return ValidateInstalled(out error);
            }
            catch (Exception exception)
            {
                error = "native compare reader protection installation failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        private static void ReplaceBinding(CompareBinding binding)
        {
            lock (BindingsGate)
            {
                Bindings.Remove(binding.node);
                Bindings.Add(binding.node, binding);
            }
        }

        private static bool IsCurrentBinding(CompareBinding binding)
        {
            lock (BindingsGate)
                return Bindings.TryGetValue(binding.node, out CompareBinding current) &&
                    ReferenceEquals(current, binding);
        }

        internal static void CaptureRegisteredInput(FlowInput input, MyFlowNode node)
        {
            if (ReferenceEquals(node, null))
                throw Unsupported("registered compare node is missing");
            if (!Bindings.TryGetValue(node, out CompareBinding binding))
                throw Unsupported("registered compare handler has no current binding");
            binding.CaptureRegisteredInput(input);
        }

        internal static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in CompareTypes)
            {
                MethodInfo method = type.GetMethod("RegisterPorts", Members, null,
                    Type.EmptyTypes, null);
                if (method == null)
                    throw Unsupported("a native compare RegisterPorts method is missing");
                yield return method;
            }
        }

        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            MethodInfo actual = __originalMethod as MethodInfo;
            Type nodeType = actual?.DeclaringType;
            bool integer = nodeType == typeof(Flow_PlayerParamCompareInt);
            if (actual == null || (!integer && nodeType != typeof(Flow_PlayerParamCompare)) ||
                !IsMethod(actual, nodeType, "RegisterPorts", typeof(void), false, Type.EmptyTypes) ||
                instructions == null)
                throw Unsupported("unexpected native compare registration target");

            ConstructorInfo handlerConstructor = typeof(FlowHandler).GetConstructor(
                new[] { typeof(object), typeof(IntPtr) });
            MethodInfo addInput = typeof(FlowNode).GetMethod("AddFlowInput", Members, null,
                new[] { typeof(string), typeof(FlowHandler), typeof(string) }, null);
            MethodInfo addOutput = typeof(FlowNode).GetMethod("AddFlowOutput", Members, null,
                new[] { typeof(string), typeof(string) }, null);
            MethodInfo addValueInput = FindAddValueInput();
            MethodInfo bind = typeof(PlayerParamCompareFlowPatches).GetMethod(
                integer ? nameof(BindInt) : nameof(BindFloat), BindingFlags.Static | BindingFlags.NonPublic,
                null, integer
                    ? new[] { typeof(FlowHandler), typeof(Flow_PlayerParamCompareInt) }
                        : new[] { typeof(FlowHandler), typeof(Flow_PlayerParamCompare) }, null);
            MethodInfo captureInput = typeof(PlayerParamCompareFlowPatches).GetMethod(
                nameof(CaptureRegisteredInput), BindingFlags.Static | BindingFlags.NonPublic,
                null, new[] { typeof(FlowInput), typeof(MyFlowNode) }, null);
            if (handlerConstructor == null ||
                !IsMethod(addInput, typeof(FlowNode), "AddFlowInput", typeof(FlowInput), false,
                    new[] { typeof(string), typeof(FlowHandler), typeof(string) }) ||
                !IsMethod(addOutput, typeof(FlowNode), "AddFlowOutput", typeof(FlowOutput), false,
                    new[] { typeof(string), typeof(string) }) || addValueInput == null ||
                !IsMethod(bind, typeof(PlayerParamCompareFlowPatches),
                    integer ? nameof(BindInt) : nameof(BindFloat),
                    typeof(FlowHandler), true, integer
                        ? new[] { typeof(FlowHandler), typeof(Flow_PlayerParamCompareInt) }
                        : new[] { typeof(FlowHandler), typeof(Flow_PlayerParamCompare) }) ||
                !IsMethod(captureInput, typeof(PlayerParamCompareFlowPatches),
                    nameof(CaptureRegisteredInput), typeof(void), true,
                    new[] { typeof(FlowInput), typeof(MyFlowNode) }))
                throw Unsupported("native compare registration members changed");

            var code = new List<CodeInstruction>();
            var significant = new List<int>();
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction == null)
                    throw Unsupported("native compare registration contains a null instruction");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                copy.blocks.AddRange(instruction.blocks);
                if (copy.opcode != OpCodes.Nop) significant.Add(code.Count);
                code.Add(copy);
            }
            int handlers = 0;
            int addInputs = 0;
            int inLabels = 0;
            int insertion = -1;
            int captureInsertion = -1;
            MethodInfo registeredCallback = null;
            for (int index = 0; index < significant.Count; index++)
            {
                CodeInstruction instruction = code[significant[index]];
                if (instruction.opcode == OpCodes.Ldstr &&
                    string.Equals(instruction.operand as string, "In", StringComparison.Ordinal))
                    inLabels++;
                if (Equals(instruction.operand, addInput))
                {
                    addInputs++;
                    if ((instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) ||
                        index + 1 >= significant.Count)
                        throw Unsupported("native compare In registration return changed");
                    captureInsertion = significant[index];
                    CodeInstruction continuation = code[significant[index + 1]];
                    if (continuation.labels.Count != 0 || continuation.blocks.Count != 0)
                        throw Unsupported("native compare In registration gained a bypass boundary");
                }
                if (!Equals(instruction.operand, handlerConstructor)) continue;
                handlers++;
                if (instruction.opcode != OpCodes.Newobj || index < 1 || index + 2 >= significant.Count ||
                    code[significant[index - 1]].opcode != OpCodes.Ldftn ||
                    !Equals(code[significant[index + 1]].operand, string.Empty) ||
                    !Equals(code[significant[index + 2]].operand, addInput))
                    throw Unsupported("native compare In callback binding shape changed");

                MethodInfo callback = code[significant[index - 1]].operand as MethodInfo;
                if (callback == null || callback.IsStatic || callback.ReturnType != typeof(void) ||
                    !Parameters(callback, new[] { typeof(Flow) }) ||
                    callback.DeclaringType == null ||
                    callback.DeclaringType.DeclaringType != nodeType ||
                    callback.Name.IndexOf("RegisterPorts", StringComparison.Ordinal) < 0)
                    throw Unsupported("native compare callback target changed");
                ValidateCallbackBody(callback, integer);
                registeredCallback = callback;
                insertion = significant[index];
            }

            if (handlers != 1 || addInputs != 1 || inLabels != 1 || insertion < 0 ||
                captureInsertion < 0)
                throw Unsupported("expected exactly one registered native In callback");
            ValidateRegistrationInstructions(actual, code, integer, addValueInput,
                addOutput, addInput, handlerConstructor, registeredCallback);

            // The native method currently has no branch or EH entries in the
            // stack sequence surrounding delegate construction. Refuse if an
            // edit introduces one, since insertion must stay on the delegate
            // value's path and inside the same registration scope.
            int significantConstructor = significant.IndexOf(insertion);
            if (significantConstructor < 1 || significantConstructor + 2 >= significant.Count)
                throw Unsupported("native compare callback sequence is incomplete");
            for (int i = significantConstructor; i <= significantConstructor + 2; i++)
            {
                CodeInstruction current = code[significant[i]];
                if (current.labels.Count != 0 || current.blocks.Count != 0)
                    throw Unsupported("native compare callback sequence gained a branch or EH boundary");
            }

            var result = new List<CodeInstruction>(code.Count + 5);
            for (int index = 0; index < code.Count; index++)
            {
                result.Add(code[index]);
                if (index == insertion)
                {
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    result.Add(new CodeInstruction(OpCodes.Call, bind));
                }
                if (index == captureInsertion)
                {
                    result.Add(new CodeInstruction(OpCodes.Dup));
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    result.Add(new CodeInstruction(OpCodes.Call, captureInput));
                }
            }
            return result;
        }

        /// <summary>
        /// Startup calls this after Harmony.PatchAll and before online systems
        /// are created. A Harmony version that skipped either transpiler must
        /// not leave online play enabled without this reader guard.
        /// </summary>
        internal static bool ValidateInstalled(out string error)
        {
            return ValidateInstalled(Harmony.GetPatchInfo, out error);
        }

        internal static bool ValidateInstalled(
            Func<MethodBase, object> patchInfoReader, out string error)
        {
            error = "native compare reader protection is not installed";
            if (patchInfoReader == null)
            {
                error = "native compare reader readiness could not inspect Harmony patches";
                return false;
            }
            if (!TryGetFlowInputMetadata(out _, out error)) return false;
            try
            {
                MethodInfo transpiler = typeof(PlayerParamCompareFlowPatches).GetMethod(
                    nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic);
                if (transpiler == null)
                {
                    error = "native compare reader transpiler is unavailable";
                    return false;
                }
                foreach (Type type in CompareTypes)
                {
                    MethodInfo target = type.GetMethod("RegisterPorts", Members, null,
                        Type.EmptyTypes, null);
                    if (target == null ||
                        !HasInstalledTranspiler(patchInfoReader(target), transpiler))
                    {
                        error = "native compare reader protection is missing for " + type.FullName;
                        return false;
                    }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "native compare reader readiness inspection failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        private static bool HasInstalledTranspiler(object patchInfo, MethodInfo expected)
        {
            if (patchInfo == null) return false;
            FieldInfo field = patchInfo.GetType().GetField("Transpilers", Members);
            PropertyInfo property = patchInfo.GetType().GetProperty("Transpilers", Members);
            object collection = field != null ? field.GetValue(patchInfo) : property?.GetValue(patchInfo, null);
            if (!(collection is IEnumerable patches)) return false;
            foreach (object patch in patches)
            {
                if (patch == null) continue;
                Type patchType = patch.GetType();
                FieldInfo methodField = patchType.GetField("PatchMethod", Members);
                PropertyInfo methodProperty = patchType.GetProperty("PatchMethod", Members);
                MethodInfo patchMethod = methodField != null
                    ? methodField.GetValue(patch) as MethodInfo
                    : methodProperty?.GetValue(patch, null) as MethodInfo;
                FieldInfo ownerField = patchType.GetField("owner", Members);
                PropertyInfo ownerProperty = patchType.GetProperty("owner", Members);
                string owner = ownerField != null
                    ? ownerField.GetValue(patch) as string
                    : ownerProperty?.GetValue(patch, null) as string;
                if (Equals(patchMethod, expected) &&
                    string.Equals(owner, PluginInfo.PLUGIN_GUID, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static bool TryGetFlowInputMetadata(
            out FlowInputMetadata metadata, out string error)
        {
            lock (FlowInputMetadataGate)
            {
                if (!flowInputMetadataResolved)
                {
                    flowInputMetadataResolved = true;
                    try
                    {
                        if (FlowInputMetadata.TryCreate(typeof(FlowInput),
                            out flowInputMetadata, out flowInputMetadataError))
                            flowInputMetadataError = string.Empty;
                    }
                    catch (Exception exception)
                    {
                        flowInputMetadata = null;
                        flowInputMetadataError = "native FlowInput metadata inspection failed: " +
                            exception.GetType().Name + ": " + exception.Message;
                    }
                }
                metadata = flowInputMetadata;
                error = flowInputMetadataError;
                return metadata != null;
            }
        }

        internal static bool ValidateFlowInputMetadataForTest(Type inputType, out string error)
        {
            try
            {
                return FlowInputMetadata.TryCreate(inputType, out _, out error);
            }
            catch (Exception exception)
            {
                error = "native FlowInput metadata inspection failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        internal static bool ReadFlowInputMetadataForTest(Type inputType, object input,
            out object parent, out object handler, out string error)
        {
            parent = null;
            handler = null;
            try
            {
                if (!FlowInputMetadata.TryCreate(inputType, out FlowInputMetadata metadata,
                    out error)) return false;
                if (!metadata.IsSupportedObject(input))
                {
                    error = "native FlowInput runtime schema type changed";
                    return false;
                }
                parent = metadata.ReadParent(input);
                handler = metadata.ReadHandler(input);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "native FlowInput metadata inspection failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        private sealed class FlowInputMetadata
        {
            private readonly Type inputType;
            private readonly FieldInfo parentField;
            private readonly FieldInfo handlerField;

            private FlowInputMetadata(Type inputType, FieldInfo parentField,
                FieldInfo handlerField)
            {
                this.inputType = inputType;
                this.parentField = parentField;
                this.handlerField = handlerField;
            }

            internal static bool TryCreate(
                Type inputType, out FlowInputMetadata metadata, out string error)
            {
                metadata = null;
                error = "native FlowInput metadata is unsupported";
                if (inputType == null || inputType.IsValueType || inputType.IsInterface ||
                    inputType.IsPointer || inputType.IsByRef)
                {
                    error = "native FlowInput metadata has an incompatible schema type";
                    return false;
                }
                if (!TryFindPassiveField(inputType, "parent", out FieldInfo parent,
                    out Type parentType, out error)) return false;
                if (!TryFindPassiveField(inputType, "pointer", out FieldInfo handler,
                    out Type handlerType, out error)) return false;
                bool parentCompatible = !parentType.IsValueType &&
                    (parentType.IsAssignableFrom(typeof(FlowNode)) ||
                     typeof(FlowNode).IsAssignableFrom(parentType));
                if (!parentCompatible || handlerType != typeof(FlowHandler))
                {
                    error = "native FlowInput parent or handler member has an incompatible type";
                    return false;
                }
                metadata = new FlowInputMetadata(inputType, parent, handler);
                error = string.Empty;
                return true;
            }

            private static bool TryFindPassiveField(Type inputType, string name,
                out FieldInfo field, out Type memberType, out string error)
            {
                field = null;
                memberType = null;
                error = "native FlowInput " + name + " field is missing or ambiguous";
                var fields = new List<FieldInfo>();
                var properties = new List<PropertyInfo>();
                for (Type cursor = inputType; cursor != null; cursor = cursor.BaseType)
                {
                    const BindingFlags declared = BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    fields.AddRange(cursor.GetFields(declared).Where(candidate =>
                        string.Equals(candidate.Name, name, StringComparison.Ordinal)));
                    properties.AddRange(cursor.GetProperties(declared).Where(property =>
                        string.Equals(property.Name, name, StringComparison.Ordinal)));
                }
                if (fields.Count + properties.Count != 1) return false;
                if (fields.Count == 1)
                {
                    FieldInfo candidate = fields[0];
                    if (!candidate.IsPublic || candidate.IsStatic || candidate.IsLiteral ||
                        candidate.FieldType.IsByRef)
                    {
                        error = "native FlowInput " + name + " field is not a readable instance field";
                        return false;
                    }
                    field = candidate;
                    memberType = candidate.FieldType;
                    error = string.Empty;
                    return true;
                }
                if (properties.Count == 1)
                {
                    PropertyInfo property = properties[0];
                    MethodInfo getter = property.GetGetMethod(true);
                    if (!TryFindPassiveAutoPropertyBackingField(property, getter,
                        out FieldInfo backingField))
                    {
                        error = getter != null && getter.IsStatic
                            ? "native FlowInput " + name + " property getter is static and unsupported"
                            : "native FlowInput " + name + " property getter is unsupported by passive metadata";
                        return false;
                    }
                    field = backingField;
                    memberType = property.PropertyType;
                    error = string.Empty;
                    return true;
                }
                return false;
            }

            private static bool TryFindPassiveAutoPropertyBackingField(
                PropertyInfo property, MethodInfo getter, out FieldInfo field)
            {
                field = null;
                Type declaringType = property?.DeclaringType;
                if (property == null || getter == null || declaringType == null ||
                    property.GetIndexParameters().Length != 0 || !getter.IsPublic ||
                    getter.IsStatic || getter.IsAbstract || getter.IsGenericMethod ||
                    getter.ContainsGenericParameters || getter.GetParameters().Length != 0 ||
                    getter.DeclaringType != declaringType ||
                    getter.ReturnType != property.PropertyType || declaringType.IsGenericType ||
                    declaringType.ContainsGenericParameters || property.PropertyType.IsByRef ||
                    property.PropertyType.IsPointer)
                {
                    return false;
                }

                const BindingFlags backingFieldFlags = BindingFlags.Instance |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                string backingFieldName = "<" + property.Name + ">k__BackingField";
                FieldInfo[] candidates = declaringType.GetFields(backingFieldFlags).Where(candidate =>
                    string.Equals(candidate.Name, backingFieldName, StringComparison.Ordinal)).ToArray();
                if (candidates.Length != 1) return false;

                FieldInfo candidateField = candidates[0];
                if (candidateField.DeclaringType != declaringType || !candidateField.IsPrivate ||
                    candidateField.IsStatic || candidateField.IsLiteral ||
                    candidateField.FieldType != property.PropertyType || candidateField.FieldType.IsByRef)
                {
                    return false;
                }

                MethodBody body = getter.GetMethodBody();
                if (body == null || body.ExceptionHandlingClauses.Count != 0 ||
                    body.LocalVariables.Count != 0)
                {
                    return false;
                }

                byte[] instructions = body.GetILAsByteArray();
                if (instructions == null || instructions.Length != 7 ||
                    instructions[0] != 0x02 || // ldarg.0
                    instructions[1] != 0x7b || // ldfld
                    instructions[6] != 0x2a)   // ret
                {
                    return false;
                }

                int fieldToken = BitConverter.ToInt32(instructions, 2);
                if (fieldToken != candidateField.MetadataToken) return false;

                FieldInfo resolvedField;
                try
                {
                    resolvedField = getter.Module.ResolveField(fieldToken);
                }
                catch (ArgumentException)
                {
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
                catch (NotSupportedException)
                {
                    return false;
                }
                if (resolvedField == null || resolvedField.Module != candidateField.Module ||
                    resolvedField.MetadataToken != candidateField.MetadataToken ||
                    resolvedField.DeclaringType != declaringType ||
                    resolvedField.FieldType != property.PropertyType)
                {
                    return false;
                }
                field = candidateField;
                return true;
            }

            internal bool IsSupportedInput(FlowInput input) => IsSupportedObject(input);
            internal bool IsSupportedObject(object input) =>
                input != null && input.GetType() == inputType;

            internal object ReadParent(object input) => parentField.GetValue(input);
            internal object ReadHandler(object input) => handlerField.GetValue(input);
        }

        private static MethodInfo FindAddValueInput()
        {
            foreach (MethodInfo method in typeof(FlowNode).GetMethods(Members))
            {
                if (method.DeclaringType != typeof(FlowNode) || method.Name != "AddValueInput" ||
                    !method.IsGenericMethodDefinition || method.GetGenericArguments().Length != 1 ||
                    method.ReturnType != typeof(ValueInput<>).MakeGenericType(method.GetGenericArguments()) ||
                    !Parameters(method, new[] { typeof(string), typeof(string) })) continue;
                return method;
            }
            return null;
        }

        private static void ValidateRegistrationInstructions(
            MethodInfo registration, IList<CodeInstruction> instructions, bool integer,
            MethodInfo addValueInput, MethodInfo addOutput, MethodInfo addInput,
            ConstructorInfo handlerConstructor, MethodInfo callback)
        {
            var inputNames = new List<string>();
            var inputTypes = new List<Type>();
            var outputNames = new List<string>();
            var flowInputNames = new List<string>();
            MethodBody body = registration.GetMethodBody();
            Type closureType = callback.DeclaringType;
            Type nodeType = closureType?.DeclaringType;
            if (body == null || body.ExceptionHandlingClauses.Count != 0 ||
                closureType == null || nodeType == null)
                throw Unsupported("native compare registration body or closure changed");

            LocalVariableInfo[] methodLocals = body.LocalVariables.Cast<LocalVariableInfo>().ToArray();
            int closureLocal = -1;
            for (int index = 0; index < methodLocals.Length; index++)
            {
                if (methodLocals[index].LocalType != closureType) continue;
                if (closureLocal >= 0)
                    throw Unsupported("native compare registration has ambiguous closure locals");
                closureLocal = index;
            }
            if (closureLocal < 0)
                throw Unsupported("native compare registration closure local is missing");

            var stack = new List<RegistrationValue>();
            var locals = new Dictionary<int, RegistrationValue>();
            var closureStores = new HashSet<string>(StringComparer.Ordinal);
            var closureValues = new Dictionary<string, RegistrationValue>(StringComparer.Ordinal);
            RegistrationValue currentClosure = null;
            RegistrationValue node = new RegistrationValue(RegistrationValueKind.Node, nodeType);
            int closureAllocations = 0;
            int handlerAllocations = 0;
            int registeredInputs = 0;
            int returns = 0;
            for (int index = 0; index < instructions.Count; index++)
            {
                CodeInstruction instruction = instructions[index];
                OpCode opcode = instruction.opcode;
                if (instruction.labels.Count != 0 || instruction.blocks.Count != 0)
                    throw Unsupported("native compare registration gained control-flow or EH metadata");

                int? localIndex = RegistrationLocalIndex(instruction);
                if (IsRegistrationLocalLoad(opcode))
                {
                    if (!localIndex.HasValue || !locals.TryGetValue(localIndex.Value,
                        out RegistrationValue localValue))
                        throw Unsupported("native compare registration reads an uninitialized local");
                    stack.Add(localValue);
                    continue;
                }
                if (IsRegistrationLocalStore(opcode))
                {
                    if (!localIndex.HasValue || localIndex.Value < 0 ||
                        localIndex.Value >= methodLocals.Length)
                        throw Unsupported("native compare registration local store changed");
                    RegistrationValue localValue = PopRegistrationValue(stack);
                    Type localType = methodLocals[localIndex.Value].LocalType;
                    if (localType.IsValueType || !localType.IsAssignableFrom(localValue.type))
                        throw Unsupported("native compare registration local type changed");
                    locals[localIndex.Value] = localValue;
                    if (localIndex.Value == closureLocal)
                    {
                        if (localValue.kind != RegistrationValueKind.Closure)
                            throw Unsupported("native compare registration closure local was rebound");
                        currentClosure = localValue;
                    }
                    continue;
                }

                if (opcode == OpCodes.Nop) continue;
                if (opcode == OpCodes.Ldarg_0 ||
                    ((opcode == OpCodes.Ldarg || opcode == OpCodes.Ldarg_S) &&
                     RegistrationArgumentIndex(instruction) == 0))
                {
                    stack.Add(node);
                    continue;
                }
                if (opcode == OpCodes.Ldstr)
                {
                    if (!(instruction.operand is string literal))
                        throw Unsupported("native compare registration string operand changed");
                    stack.Add(new RegistrationValue(RegistrationValueKind.String,
                        typeof(string), literal));
                    continue;
                }
                if (opcode == OpCodes.Ldnull)
                {
                    stack.Add(new RegistrationValue(RegistrationValueKind.Null, typeof(object)));
                    continue;
                }
                if (opcode == OpCodes.Ldfld)
                {
                    FieldInfo field = instruction.operand as FieldInfo;
                    RegistrationValue receiver = PopRegistrationValue(stack);
                    if (field == null || field.DeclaringType != closureType ||
                        receiver.kind != RegistrationValueKind.Closure ||
                        !ReferenceEquals(receiver, currentClosure) ||
                        !closureValues.TryGetValue(field.Name, out RegistrationValue fieldValue))
                        throw Unsupported("native compare registration reads an uninitialized closure field");
                    stack.Add(fieldValue);
                    continue;
                }
                if (opcode == OpCodes.Ldftn)
                {
                    if (!Equals(instruction.operand, callback) || currentClosure == null)
                        throw Unsupported("native compare In delegate callback or receiver changed");
                    stack.Add(new RegistrationValue(RegistrationValueKind.MethodPointer,
                        typeof(IntPtr), null, callback, currentClosure));
                    continue;
                }
                if (opcode == OpCodes.Newobj)
                {
                    ConstructorInfo constructor = instruction.operand as ConstructorInfo;
                    if (constructor == null)
                        throw Unsupported("native compare registration constructor operand changed");
                    if (constructor.DeclaringType == closureType &&
                        constructor.GetParameters().Length == 0)
                    {
                        if (++closureAllocations != 1)
                            throw Unsupported("native compare registration creates multiple closures");
                        currentClosure = new RegistrationValue(RegistrationValueKind.Closure,
                            closureType);
                        stack.Add(currentClosure);
                        continue;
                    }
                    if (Equals(constructor, handlerConstructor))
                    {
                        RegistrationValue methodPointer = PopRegistrationValue(stack);
                        RegistrationValue receiver = PopRegistrationValue(stack);
                        if (methodPointer.kind != RegistrationValueKind.MethodPointer ||
                            receiver.kind != RegistrationValueKind.Closure ||
                            !ReferenceEquals(receiver, currentClosure) ||
                            !ReferenceEquals(methodPointer.receiver, receiver) ||
                            !Equals(methodPointer.method, callback) ||
                            ++handlerAllocations != 1)
                            throw Unsupported("native compare In delegate receiver changed");
                        RequireCompleteRegistrationPorts(integer, closureType, currentClosure,
                            closureStores, closureValues, inputNames, inputTypes, outputNames,
                            registeredInputs, flowInputNames, expectRegisteredInput: false);
                        stack.Add(new RegistrationValue(RegistrationValueKind.Handler,
                            typeof(FlowHandler), null, callback, receiver));
                        continue;
                    }
                    throw Unsupported("native compare registration gained an unrecognized constructor");
                }

                if (opcode == OpCodes.Call || opcode == OpCodes.Callvirt)
                {
                    MethodInfo target = instruction.operand as MethodInfo;
                    if (target == null || target.IsStatic)
                        throw Unsupported("native compare registration call target changed");
                    if (target.IsGenericMethod && target.GetGenericMethodDefinition() == addValueInput)
                    {
                        if (handlerAllocations != 0 || registeredInputs != 0)
                            throw Unsupported("native compare value input was registered after binding");
                        RegistrationValue description = PopRegistrationValue(stack);
                        RegistrationValue label = PopRegistrationValue(stack);
                        RegistrationValue receiver = PopRegistrationValue(stack);
                        if (receiver.kind != RegistrationValueKind.Node ||
                            label.kind != RegistrationValueKind.String ||
                            description.kind != RegistrationValueKind.String ||
                            description.text.Length != 0 || target.GetGenericArguments().Length != 1)
                            throw Unsupported("native compare value input registration changed");
                        Type valueType = target.GetGenericArguments()[0];
                        if (inputNames.Count == 0 && label.text != "param" ||
                            inputNames.Count == 1 && label.text != "value" ||
                            inputNames.Count >= 2 ||
                            (inputNames.Count == 0 && valueType != typeof(string)) ||
                            (inputNames.Count == 1 && valueType !=
                                (integer ? typeof(int) : typeof(float))))
                            throw Unsupported("native compare value input label or type changed");
                        inputNames.Add(label.text);
                        inputTypes.Add(valueType);
                        stack.Add(new RegistrationValue(RegistrationValueKind.ValueInput,
                            typeof(ValueInput<>).MakeGenericType(valueType), label.text));
                        continue;
                    }
                    if (Equals(target, addOutput))
                    {
                        if (handlerAllocations != 0 || registeredInputs != 0)
                            throw Unsupported("native compare output was registered after binding");
                        RegistrationValue description = PopRegistrationValue(stack);
                        RegistrationValue label = PopRegistrationValue(stack);
                        RegistrationValue receiver = PopRegistrationValue(stack);
                        string[] expectedNames = { "==", "!=", ">", "<" };
                        if (receiver.kind != RegistrationValueKind.Node ||
                            label.kind != RegistrationValueKind.String ||
                            description.kind != RegistrationValueKind.String ||
                            description.text.Length != 0 || outputNames.Count >= expectedNames.Length ||
                            label.text != expectedNames[outputNames.Count])
                            throw Unsupported("native compare output registration changed");
                        outputNames.Add(label.text);
                        stack.Add(new RegistrationValue(RegistrationValueKind.Output,
                            typeof(FlowOutput), label.text));
                        continue;
                    }
                    if (Equals(target, addInput))
                    {
                        RegistrationValue description = PopRegistrationValue(stack);
                        RegistrationValue handler = PopRegistrationValue(stack);
                        RegistrationValue label = PopRegistrationValue(stack);
                        RegistrationValue receiver = PopRegistrationValue(stack);
                        if (receiver.kind != RegistrationValueKind.Node ||
                            label.kind != RegistrationValueKind.String || label.text != "In" ||
                            description.kind != RegistrationValueKind.String ||
                            description.text.Length != 0 ||
                            handler.kind != RegistrationValueKind.Handler ||
                            !ReferenceEquals(handler.receiver, currentClosure) ||
                            !Equals(handler.method, callback) || registeredInputs != 0 ||
                            handlerAllocations != 1)
                            throw Unsupported("native compare In registration changed");
                        RequireCompleteRegistrationPorts(integer, closureType, currentClosure,
                            closureStores, closureValues, inputNames, inputTypes, outputNames,
                            registeredInputs, flowInputNames, expectRegisteredInput: false);
                        ++registeredInputs;
                        flowInputNames.Add(label.text);
                        stack.Add(new RegistrationValue(RegistrationValueKind.FlowInput,
                            typeof(FlowInput)));
                        continue;
                    }
                    throw Unsupported("native compare registration gained an unrecognized call");
                }
                if (opcode == OpCodes.Stfld)
                {
                    if (handlerAllocations != 0 || registeredInputs != 0)
                        throw Unsupported("native compare closure was changed after binding");
                    FieldInfo field = instruction.operand as FieldInfo;
                    RegistrationValue value = PopRegistrationValue(stack);
                    RegistrationValue receiver = PopRegistrationValue(stack);
                    if (field == null || field.DeclaringType != closureType ||
                        receiver.kind != RegistrationValueKind.Closure ||
                        !ReferenceEquals(receiver, currentClosure) ||
                        !closureStores.Add(field.Name))
                        throw Unsupported("native compare closure field was rebound or redirected");
                    if (field.Name == "<>4__this")
                    {
                        if (field.FieldType != nodeType || value.kind != RegistrationValueKind.Node)
                            throw Unsupported("native compare closure owner changed");
                    }
                    else
                    {
                        string expectedField;
                        Type expectedType;
                        if (value.kind == RegistrationValueKind.ValueInput)
                        {
                            expectedField = value.text == "param" ? "par_param" : "par_value";
                            expectedType = value.type;
                        }
                        else if (value.kind == RegistrationValueKind.Output)
                        {
                            expectedField = value.text == "==" ? "flow_eq" :
                                value.text == "!=" ? "flow_neq" :
                                value.text == ">" ? "flow_more" : "flow_less";
                            expectedType = typeof(FlowOutput);
                        }
                        else
                            throw Unsupported("native compare closure captured an unknown value");
                        if (field.Name != expectedField || field.FieldType != expectedType ||
                            value.type != expectedType)
                            throw Unsupported("native compare closure port role changed");
                    }
                    closureValues[field.Name] = value;
                    continue;
                }
                if (opcode == OpCodes.Pop)
                {
                    if (PopRegistrationValue(stack).kind != RegistrationValueKind.FlowInput)
                        throw Unsupported("native compare registration discards an unexpected value");
                    continue;
                }
                if (opcode == OpCodes.Dup)
                {
                    if (stack.Count == 0)
                        throw Unsupported("native compare registration duplicates an empty stack");
                    stack.Add(stack[stack.Count - 1]);
                    continue;
                }
                if (opcode == OpCodes.Ret)
                {
                    if (stack.Count != 0 || index != instructions.Count - 1 || ++returns != 1)
                        throw Unsupported("native compare registration control flow changed");
                    continue;
                }
                throw Unsupported("native compare registration contains an unrecognized instruction: " +
                    (opcode.Name ?? "unknown"));
            }

            string[] expectedClosureFields =
            {
                "<>4__this", "par_param", "par_value", "flow_eq", "flow_neq", "flow_more", "flow_less"
            };
            Type expectedValue = integer ? typeof(int) : typeof(float);
            if (returns != 1 || closureAllocations != 1 || handlerAllocations != 1 ||
                registeredInputs != 1 || currentClosure == null ||
                inputNames.Count != 2 || inputNames[0] != "param" || inputNames[1] != "value" ||
                inputTypes.Count != 2 || inputTypes[0] != typeof(string) ||
                inputTypes[1] != expectedValue || outputNames.Count != 4 ||
                outputNames[0] != "==" || outputNames[1] != "!=" || outputNames[2] != ">" ||
                outputNames[3] != "<" || flowInputNames.Count != 1 || flowInputNames[0] != "In" ||
                closureStores.Count != expectedClosureFields.Length ||
                expectedClosureFields.Any(field => !closureStores.Contains(field)))
                throw Unsupported("native compare registration dataflow or closure initialization changed");
        }

        private static void RequireCompleteRegistrationPorts(bool integer, Type closureType,
            RegistrationValue currentClosure, HashSet<string> closureStores,
            Dictionary<string, RegistrationValue> closureValues, List<string> inputNames,
            List<Type> inputTypes, List<string> outputNames, int registeredInputs,
            List<string> flowInputNames, bool expectRegisteredInput)
        {
            string[] expectedFields =
            {
                "<>4__this", "par_param", "par_value", "flow_eq", "flow_neq", "flow_more", "flow_less"
            };
            string[] expectedOutputs = { "==", "!=", ">", "<" };
            Type expectedValue = integer ? typeof(int) : typeof(float);
            Type nodeType = closureType.DeclaringType;
            bool capturedPortsComplete = currentClosure != null &&
                closureStores.Count == expectedFields.Length &&
                expectedFields.All(field => closureStores.Contains(field)) &&
                closureValues.TryGetValue("<>4__this", out RegistrationValue owner) &&
                owner.kind == RegistrationValueKind.Node && owner.type == nodeType &&
                closureValues.TryGetValue("par_param", out RegistrationValue parameter) &&
                parameter.kind == RegistrationValueKind.ValueInput && parameter.text == "param" &&
                parameter.type == typeof(ValueInput<string>) &&
                closureValues.TryGetValue("par_value", out RegistrationValue value) &&
                value.kind == RegistrationValueKind.ValueInput && value.text == "value" &&
                value.type == typeof(ValueInput<>).MakeGenericType(expectedValue) &&
                closureValues.TryGetValue("flow_eq", out RegistrationValue equal) &&
                equal.kind == RegistrationValueKind.Output && equal.text == "==" &&
                equal.type == typeof(FlowOutput) &&
                closureValues.TryGetValue("flow_neq", out RegistrationValue unequal) &&
                unequal.kind == RegistrationValueKind.Output && unequal.text == "!=" &&
                unequal.type == typeof(FlowOutput) &&
                closureValues.TryGetValue("flow_more", out RegistrationValue greater) &&
                greater.kind == RegistrationValueKind.Output && greater.text == ">" &&
                greater.type == typeof(FlowOutput) &&
                closureValues.TryGetValue("flow_less", out RegistrationValue less) &&
                less.kind == RegistrationValueKind.Output && less.text == "<" &&
                less.type == typeof(FlowOutput);
            bool inputPortsComplete = inputNames.Count == 2 && inputNames[0] == "param" &&
                inputNames[1] == "value" && inputTypes.Count == 2 &&
                inputTypes[0] == typeof(string) && inputTypes[1] == expectedValue;
            bool outputPortsComplete = outputNames.Count == expectedOutputs.Length &&
                expectedOutputs.Select((label, index) => outputNames[index] == label).All(matches => matches);
            bool inputRegistrationState = expectRegisteredInput
                ? registeredInputs == 1 && flowInputNames.Count == 1 && flowInputNames[0] == "In"
                : registeredInputs == 0 && flowInputNames.Count == 0;
            if (!capturedPortsComplete || !inputPortsComplete || !outputPortsComplete ||
                !inputRegistrationState)
                throw Unsupported("native compare binding precedes complete port and closure initialization");
        }

        private enum RegistrationValueKind
        {
            Node, Closure, String, Null, ValueInput, Output, MethodPointer, Handler, FlowInput
        }

        private sealed class RegistrationValue
        {
            internal readonly RegistrationValueKind kind;
            internal readonly Type type;
            internal readonly string text;
            internal readonly MethodInfo method;
            internal readonly RegistrationValue receiver;

            internal RegistrationValue(RegistrationValueKind kind, Type type,
                string text = null, MethodInfo method = null, RegistrationValue receiver = null)
            {
                this.kind = kind;
                this.type = type;
                this.text = text;
                this.method = method;
                this.receiver = receiver;
            }
        }

        private static RegistrationValue PopRegistrationValue(List<RegistrationValue> stack)
        {
            if (stack.Count == 0) throw Unsupported("native compare registration stack shape changed");
            int last = stack.Count - 1;
            RegistrationValue value = stack[last];
            stack.RemoveAt(last);
            return value;
        }

        private static bool IsRegistrationLocalLoad(OpCode opcode) =>
            opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1 ||
            opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3 ||
            opcode == OpCodes.Ldloc || opcode == OpCodes.Ldloc_S;

        private static bool IsRegistrationLocalStore(OpCode opcode) =>
            opcode == OpCodes.Stloc_0 || opcode == OpCodes.Stloc_1 ||
            opcode == OpCodes.Stloc_2 || opcode == OpCodes.Stloc_3 ||
            opcode == OpCodes.Stloc || opcode == OpCodes.Stloc_S;

        private static int? RegistrationLocalIndex(CodeInstruction instruction)
        {
            OpCode opcode = instruction.opcode;
            if (opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Stloc_0) return 0;
            if (opcode == OpCodes.Ldloc_1 || opcode == OpCodes.Stloc_1) return 1;
            if (opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Stloc_2) return 2;
            if (opcode == OpCodes.Ldloc_3 || opcode == OpCodes.Stloc_3) return 3;
            if (!(opcode == OpCodes.Ldloc || opcode == OpCodes.Ldloc_S ||
                opcode == OpCodes.Stloc || opcode == OpCodes.Stloc_S)) return null;
            if (instruction.operand is int index) return index;
            if (instruction.operand is LocalBuilder builder) return builder.LocalIndex;
            if (instruction.operand is LocalVariableInfo local) return local.LocalIndex;
            return null;
        }

        private static int? RegistrationArgumentIndex(CodeInstruction instruction)
        {
            if (instruction.operand is int index) return index;
            if (instruction.operand is byte byteIndex) return byteIndex;
            return null;
        }

        private static void ValidateCallbackBody(MethodInfo callback, bool integer)
        {
            MethodBody body = callback.GetMethodBody();
            if (body == null || body.ExceptionHandlingClauses.Count != 0)
                throw Unsupported("native compare callback body or EH shape changed");

            byte[] il = body.GetILAsByteArray();
            if (il == null) throw Unsupported("native compare callback has no IL body");
            var observed = new List<string>();
            var stringLiterals = new List<string>();
            var floatConstants = new List<float>();
            var valueGetterFields = new List<FieldInfo>();
            var outputFields = new List<FieldInfo>();
            var comparisons = new List<OpCode>();
            var valueGetterOffsets = new List<int>();
            var outputCallOffsets = new List<int>();
            var conditionalOffsets = new List<int>();
            var conditionalTargets = new List<int>();
            var branchOffsets = new List<int>();
            var branchTargets = new List<int>();
            var returnOffsets = new List<int>();
            var instructions = new List<CallbackInstruction>();
            var loadedFields = new Dictionary<int, FieldInfo>();
            var loadedFieldOffsets = new List<int>();
            var fieldLoadsInOrder = new List<FieldInfo>();
            var equalityCallOffsets = new List<int>();
            var concatCallOffsets = new List<int>();
            var relativeEqualityCallOffsets = new List<int>();
            var nativeReaderCallOffsets = new List<int>();
            var nodeWgoReceiverFields = new List<FieldInfo>();
            int conditionalBranches = 0;
            int returns = 0;
            int relativeSelectorLiterals = 0;
            int relativePrefixLiterals = 0;
            int relativeObjectIdFields = 0;
            int relativeEqualityCalls = 0;
            int relativeConcatCalls = 0;
            bool optimizedComparisons;
            FieldInfo lastLoadedField = null;
            int offset = 0;
            while (offset < il.Length)
            {
                int instructionStart = offset;
                OpCode opcode = ReadOpCode(il, ref offset);
                int operandOffset = offset;
                int? localIndex = ReadLocalIndex(il, opcode, operandOffset);
                int? argumentIndex = ReadArgumentIndex(il, opcode, operandOffset);
                if (opcode == OpCodes.Ceq || opcode == OpCodes.Cgt || opcode == OpCodes.Clt)
                    comparisons.Add(opcode);
                if (opcode.FlowControl == FlowControl.Cond_Branch) conditionalBranches++;
                if (opcode == OpCodes.Ret)
                {
                    returns++;
                    returnOffsets.Add(instructionStart);
                }
                if (opcode == OpCodes.Ldstr)
                {
                    if (offset + 4 > il.Length)
                        throw Unsupported("native compare callback string operand is truncated");
                    string literal = callback.Module.ResolveString(BitConverter.ToInt32(il, offset));
                    stringLiterals.Add(literal);
                    if (string.Equals(literal, "_rel", StringComparison.Ordinal)) relativeSelectorLiterals++;
                    if (string.Equals(literal, "_rel_", StringComparison.Ordinal)) relativePrefixLiterals++;
                }
                if (opcode == OpCodes.Ldc_R4)
                {
                    if (offset + 4 > il.Length)
                        throw Unsupported("native compare callback float operand is truncated");
                    floatConstants.Add(BitConverter.ToSingle(il, offset));
                }
                if ((opcode == OpCodes.Ldfld || opcode == OpCodes.Ldflda ||
                    opcode == OpCodes.Ldsfld || opcode == OpCodes.Ldsflda) &&
                    offset + 4 <= il.Length)
                {
                    FieldInfo field;
                    try { field = callback.Module.ResolveField(BitConverter.ToInt32(il, offset)); }
                    catch (Exception) { field = null; }
                    if (field != null)
                    {
                        loadedFields[instructionStart] = field;
                        loadedFieldOffsets.Add(instructionStart);
                        fieldLoadsInOrder.Add(field);
                    }
                    lastLoadedField = opcode == OpCodes.Ldfld ? field : null;
                    if (field?.DeclaringType == typeof(WorldGameObject) && field.Name == "obj_id")
                    {
                        relativeObjectIdFields++;
                        observed.Add("obj-id");
                    }
                }
                if (opcode == OpCodes.Call || opcode == OpCodes.Callvirt)
                {
                    if (opcode.OperandType != OperandType.InlineMethod || offset + 4 > il.Length)
                        throw Unsupported("native compare callback call operand changed");
                    int token = BitConverter.ToInt32(il, offset);
                    MethodBase target;
                    try
                    {
                        target = callback.Module.ResolveMethod(token,
                            callback.DeclaringType?.GetGenericArguments(), callback.GetGenericArguments());
                    }
                    catch (Exception)
                    {
                        throw Unsupported("native compare callback method token cannot be resolved");
                    }
                    int callOffset = instructionStart;
                    if (target is MethodInfo called && called.Name == "get_value" &&
                        called.DeclaringType != null && called.DeclaringType.IsGenericType &&
                        called.DeclaringType.GetGenericTypeDefinition() == typeof(ValueInput<>))
                    {
                        valueGetterOffsets.Add(callOffset);
                        valueGetterFields.Add(lastLoadedField);
                    }
                    if (target is MethodInfo nativeReader && nativeReader.DeclaringType == typeof(WorldGameObject) &&
                        (nativeReader.Name == "GetParam" || nativeReader.Name == "GetParamInt"))
                        nativeReaderCallOffsets.Add(callOffset);
                    if (target is MethodInfo wgoGetter && wgoGetter.DeclaringType == typeof(MyFlowNode) &&
                        wgoGetter.Name == "get_wgo")
                        nodeWgoReceiverFields.Add(lastLoadedField);
                    if (target is MethodInfo outputCall && outputCall.DeclaringType == typeof(FlowOutput) &&
                        outputCall.Name == "Call")
                    {
                        outputCallOffsets.Add(callOffset);
                        outputFields.Add(lastLoadedField);
                    }
                    ObserveNativeCallbackCall(target as MethodInfo, integer, observed,
                        lastLoadedField, ref relativeEqualityCalls, ref relativeConcatCalls);
                    if (target is MethodInfo calledMethod && calledMethod.DeclaringType == typeof(ExtentionTools) &&
                        calledMethod.Name == "EqualsTo")
                        equalityCallOffsets.Add(callOffset);
                    if (target is MethodInfo concatMethod && concatMethod.DeclaringType == typeof(string) &&
                        concatMethod.Name == "Concat")
                        concatCallOffsets.Add(callOffset);
                    if (target is MethodInfo relativeEquality && relativeEquality.DeclaringType == typeof(string) &&
                        relativeEquality.Name == "op_Equality")
                        relativeEqualityCallOffsets.Add(callOffset);
                }
                if (opcode.OperandType == OperandType.InlineBrTarget ||
                    opcode.OperandType == OperandType.ShortInlineBrTarget)
                {
                    bool shortBranch = opcode.OperandType == OperandType.ShortInlineBrTarget;
                    int width = shortBranch ? 1 : 4;
                    if (offset + width > il.Length)
                        throw Unsupported("native compare branch operand is truncated");
                    int displacement = shortBranch ? (sbyte)il[offset] : BitConverter.ToInt32(il, offset);
                    int destination = offset + width + displacement;
                    if (opcode.FlowControl == FlowControl.Cond_Branch)
                    {
                        conditionalOffsets.Add(instructionStart);
                        conditionalTargets.Add(destination);
                    }
                    else if (opcode.FlowControl == FlowControl.Branch)
                    {
                        branchOffsets.Add(instructionStart);
                        branchTargets.Add(destination);
                    }
                }
                SkipOperand(il, ref offset, opcode.OperandType);
                if (offset <= instructionStart || offset > il.Length)
                    throw Unsupported("native compare callback IL is malformed");
                instructions.Add(new CallbackInstruction(instructionStart, opcode, localIndex, argumentIndex));
            }

            string[] expected = integer
                ? new[] { "key", "rel-equality", "node-wgo", "obj-id", "rel-concat",
                    "read-int", "int", "out", "out", "int", "out", "int", "out" }
                : new[] { "key", "rel-equality", "node-wgo", "obj-id", "rel-concat",
                    "read-float", "float", "equals", "out", "out", "float", "out", "float", "out" };
            string[] expectedOutputFields = { "flow_eq", "flow_neq", "flow_more", "flow_less" };
            if (observed.Count != expected.Length || valueGetterOffsets.Count != 4 ||
                outputCallOffsets.Count != 4 || conditionalBranches != 4 ||
                returns < 1 || (integer && returns != 1) ||
                (!integer && returns > 2) || relativeSelectorLiterals != 1 ||
                relativePrefixLiterals != 1 || relativeObjectIdFields != 1)
                throw Unsupported("native compare callback reader or branch count changed (" +
                    string.Join(",", observed) + "; branches=" + conditionalBranches +
                    "; returns=" + returns + "; rel=" + relativeSelectorLiterals + "/" +
                    relativePrefixLiterals + "; objid=" + relativeObjectIdFields + ")");
            for (int index = 0; index < expected.Length; index++)
                if (!string.Equals(observed[index], expected[index], StringComparison.Ordinal))
                    throw Unsupported("native compare callback reader or branch order changed");

            if (stringLiterals.Count != 2 || stringLiterals[0] != "_rel" ||
                stringLiterals[1] != "_rel_" || relativeEqualityCalls != 1 || relativeConcatCalls != 1)
                throw Unsupported("native compare relative-key selection changed");
            optimizedComparisons = comparisons.Count == 0;
            ValidateCallbackDataflow(callback, instructions, loadedFields, loadedFieldOffsets,
                fieldLoadsInOrder, valueGetterOffsets, outputCallOffsets, equalityCallOffsets,
                concatCallOffsets, relativeEqualityCallOffsets, nativeReaderCallOffsets,
                nodeWgoReceiverFields, conditionalOffsets, conditionalTargets,
                branchOffsets, branchTargets, integer, optimizedComparisons);
            if (valueGetterFields.Count != 4 || valueGetterFields[0] == null ||
                valueGetterFields[1] == null || valueGetterFields[2] == null ||
                valueGetterFields[3] == null || valueGetterFields[0].Name != "par_param" ||
                valueGetterFields[0].FieldType != typeof(ValueInput<string>) ||
                valueGetterFields[1].Name != "par_value" ||
                valueGetterFields[2].Name != "par_value" ||
                valueGetterFields[3].Name != "par_value" ||
                valueGetterFields[1].FieldType != (integer ? typeof(ValueInput<int>) : typeof(ValueInput<float>)) ||
                !Equals(valueGetterFields[1], valueGetterFields[2]) ||
                !Equals(valueGetterFields[1], valueGetterFields[3]))
                throw Unsupported("native compare connected input roles changed");
            for (int index = 0; index < expectedOutputFields.Length; index++)
                if (outputFields[index] == null || outputFields[index].FieldType != typeof(FlowOutput) ||
                    outputFields[index].Name != expectedOutputFields[index])
                    throw Unsupported("native compare output routing changed");
            if (integer)
            {
                if (floatConstants.Count != 0 ||
                    (!optimizedComparisons && (comparisons.Count != 3 ||
                        comparisons[0] != OpCodes.Ceq || comparisons[1] != OpCodes.Cgt ||
                        comparisons[2] != OpCodes.Clt)))
                    throw Unsupported("native int comparison operators changed");
            }
            else if (floatConstants.Count != 2 || floatConstants[0] != 0f ||
                floatConstants[1] != 1E-05f ||
                (!optimizedComparisons && (comparisons.Count != 2 ||
                    comparisons[0] != OpCodes.Cgt || comparisons[1] != OpCodes.Clt)))
                throw Unsupported("native float default, tolerance, or comparison operators changed");

            int equalBranchTarget = FindConditionalTarget(
                valueGetterOffsets[1], outputCallOffsets[0], conditionalOffsets, conditionalTargets);
            int greaterBranchTarget = FindConditionalTarget(
                valueGetterOffsets[2], outputCallOffsets[2], conditionalOffsets, conditionalTargets);
            int lessBranchTarget = FindConditionalTarget(
                valueGetterOffsets[3], outputCallOffsets[3], conditionalOffsets, conditionalTargets);
            if (equalBranchTarget <= outputCallOffsets[0] || equalBranchTarget > outputCallOffsets[1] ||
                greaterBranchTarget <= outputCallOffsets[2] ||
                greaterBranchTarget > valueGetterOffsets[3] || lessBranchTarget <= outputCallOffsets[3])
                throw Unsupported("native compare conditional branch destinations changed");
            int equalityJoin = FindBranchTargetBetween(
                outputCallOffsets[0], outputCallOffsets[1], branchOffsets, branchTargets);
            if (integer)
            {
                if (equalityJoin <= outputCallOffsets[1] || equalityJoin > valueGetterOffsets[2])
                    throw Unsupported("native int equality continuation changed");
            }
            else
            {
                bool returnsAfterEqual = false;
                foreach (int returnOffset in returnOffsets)
                    if (returnOffset > outputCallOffsets[0] && returnOffset < outputCallOffsets[1])
                        returnsAfterEqual = true;
                if (!returnsAfterEqual && equalityJoin <= outputCallOffsets[3])
                    throw Unsupported("native float equality continuation changed");
            }
        }

        private sealed class CallbackInstruction
        {
            internal readonly int offset;
            internal readonly OpCode opcode;
            internal readonly int? localIndex;
            internal readonly int? argumentIndex;

            internal CallbackInstruction(int offset, OpCode opcode, int? localIndex, int? argumentIndex)
            {
                this.offset = offset;
                this.opcode = opcode;
                this.localIndex = localIndex;
                this.argumentIndex = argumentIndex;
            }
        }

        private static void ValidateCallbackDataflow(
            MethodInfo callback,
            List<CallbackInstruction> instructions,
            Dictionary<int, FieldInfo> loadedFields,
            List<int> loadedFieldOffsets,
            List<FieldInfo> fieldLoadsInOrder,
            List<int> valueGetterOffsets,
            List<int> outputCallOffsets,
            List<int> equalityCallOffsets,
            List<int> concatCallOffsets,
            List<int> relativeEqualityCallOffsets,
            List<int> nativeReaderCallOffsets,
            List<FieldInfo> nodeWgoReceiverFields,
            List<int> conditionalOffsets,
            List<int> conditionalTargets,
            List<int> branchOffsets,
            List<int> branchTargets,
            bool integer,
            bool optimizedComparisons)
        {
            Type nodeType = callback.DeclaringType?.DeclaringType;
            if (nodeType == null || (nodeType != typeof(Flow_PlayerParamCompare) &&
                nodeType != typeof(Flow_PlayerParamCompareInt)))
                throw Unsupported("native compare callback closure owner changed");

            string[] expectedFieldNames =
            {
                "me", "player", "par_param", "<>4__this", "obj_id", "par_value",
                "flow_eq", "flow_neq", "par_value", "flow_more", "par_value", "flow_less"
            };
            if (fieldLoadsInOrder.Count != expectedFieldNames.Length ||
                loadedFieldOffsets.Count != expectedFieldNames.Length)
                throw Unsupported("native compare callback field dataflow changed");
            for (int index = 0; index < expectedFieldNames.Length; index++)
                if (!string.Equals(fieldLoadsInOrder[index].Name, expectedFieldNames[index],
                    StringComparison.Ordinal))
                    throw Unsupported("native compare callback field order or dataflow changed");

            FieldInfo meField = fieldLoadsInOrder[0];
            FieldInfo playerField = fieldLoadsInOrder[1];
            FieldInfo parameterField = fieldLoadsInOrder[2];
            FieldInfo nodeField = fieldLoadsInOrder[3];
            FieldInfo objectIdField = fieldLoadsInOrder[4];
            Type expectedValueInput = integer ? typeof(ValueInput<int>) : typeof(ValueInput<float>);
            if (meField.DeclaringType != typeof(MainGame) || meField.FieldType != typeof(MainGame) ||
                !meField.IsStatic || playerField.DeclaringType != typeof(MainGame) ||
                playerField.FieldType != typeof(WorldGameObject) || playerField.IsStatic ||
                parameterField.DeclaringType != callback.DeclaringType ||
                parameterField.FieldType != typeof(ValueInput<string>) ||
                nodeField.DeclaringType != callback.DeclaringType || nodeField.FieldType != nodeType ||
                objectIdField.DeclaringType != typeof(WorldGameObject) ||
                objectIdField.FieldType != typeof(string) ||
                nodeWgoReceiverFields.Count != 1 || !Equals(nodeWgoReceiverFields[0], nodeField))
                throw Unsupported("native compare callback actor, key, or WGO field role changed");

            FieldInfo[] valueFields = { fieldLoadsInOrder[5], fieldLoadsInOrder[8], fieldLoadsInOrder[10] };
            foreach (FieldInfo field in valueFields)
                if (field.DeclaringType != callback.DeclaringType || field.FieldType != expectedValueInput)
                    throw Unsupported("native compare callback expected-value field role changed");
            FieldInfo[] outputFields =
            {
                fieldLoadsInOrder[6], fieldLoadsInOrder[7], fieldLoadsInOrder[9], fieldLoadsInOrder[11]
            };
            string[] outputNames = { "flow_eq", "flow_neq", "flow_more", "flow_less" };
            for (int index = 0; index < outputNames.Length; index++)
                if (outputFields[index].DeclaringType != callback.DeclaringType ||
                    outputFields[index].FieldType != typeof(FlowOutput) ||
                    outputFields[index].Name != outputNames[index])
                    throw Unsupported("native compare callback output field role changed");

            if (valueGetterOffsets.Count != 4 || concatCallOffsets.Count != 1 ||
                relativeEqualityCallOffsets.Count != 1 || nativeReaderCallOffsets.Count != 1 ||
                outputCallOffsets.Count != 4)
                throw Unsupported("native compare callback key/read dataflow count changed");

            int keyLocal = RequireStoredLocalAfter(instructions, valueGetterOffsets[0],
                "native compare connected key is not retained");
            int concatenatedKeyLocal = RequireStoredLocalAfter(instructions, concatCallOffsets[0],
                "native compare relative key is not retained");
            if (keyLocal != concatenatedKeyLocal)
                throw Unsupported("native compare relative key is not the consumed key");

            List<CallbackInstruction> equalityInputs = PreviousInstructions(
                instructions, relativeEqualityCallOffsets[0], 2);
            RequireLocalLoad(equalityInputs[0], keyLocal, "relative selector does not use the consumed key");
            RequireOpcode(equalityInputs[1], OpCodes.Ldstr, "relative selector literal changed");

            List<CallbackInstruction> concatInputs = PreviousInstructions(
                instructions, concatCallOffsets[0], 5);
            RequireOpcode(concatInputs[0], OpCodes.Ldstr, "relative prefix dataflow changed");
            RequireArgument(concatInputs[1], 0, "relative WGO receiver changed");
            RequireFieldLoad(concatInputs[2], nodeField, loadedFields,
                "relative WGO does not come from the captured compare node");
            RequireOpcode(concatInputs[3], OpCodes.Call, "relative WGO getter changed");
            RequireFieldLoad(concatInputs[4], objectIdField, loadedFields,
                "relative object identifier dataflow changed");

            int meOffset = loadedFieldOffsets[0];
            int playerOffset = loadedFieldOffsets[1];
            CallbackInstruction meLoad = InstructionAt(instructions, meOffset);
            CallbackInstruction playerLoad = InstructionAt(instructions, playerOffset);
            RequireOpcode(meLoad, OpCodes.Ldsfld, "native actor source changed");
            RequireOpcode(playerLoad, OpCodes.Ldfld, "native actor source changed");
            List<CallbackInstruction> beforePlayer = PreviousInstructions(instructions, playerOffset, 1);
            RequireStaticFieldLoad(beforePlayer[0], meField, loadedFields,
                "native player is not read from MainGame.me");
            CallbackInstruction afterPlayerLoad = NextInstruction(instructions, playerOffset);
            int playerLocal = IsStoreLocal(afterPlayerLoad.opcode)
                ? RequireStoredLocalAfter(instructions, playerOffset,
                    "native player actor is not retained")
                : -1;

            int readerOffset = nativeReaderCallOffsets[0];
            bool playerOnStack = playerLocal < 0;
            int readerArgumentCount = playerOnStack
                ? (integer ? 1 : 2)
                : (integer ? 2 : 3);
            List<CallbackInstruction> readerInputs = PreviousInstructions(
                instructions, readerOffset, readerArgumentCount);
            int keyInputIndex = playerOnStack ? 0 : 1;
            if (!playerOnStack)
                RequireLocalLoad(readerInputs[0], playerLocal, "native parameter reader actor changed");
            RequireLocalLoad(readerInputs[keyInputIndex], keyLocal, "native parameter reader key changed");
            if (!integer)
            {
                RequireOpcode(readerInputs[keyInputIndex + 1], OpCodes.Ldc_R4,
                    "native float default changed");
                byte[] il = callback.GetMethodBody().GetILAsByteArray();
                if (BitConverter.ToSingle(il, readerInputs[keyInputIndex + 1].offset + 1) != 0f)
                    throw Unsupported("native float parameter default changed");
            }
            bool actualOnStack = integer &&
                NextInstruction(instructions, readerOffset).opcode == OpCodes.Dup;
            int actualLocal = actualOnStack ? -1 : RequireStoredLocalAfter(instructions, readerOffset,
                "native parameter result is not retained");

            for (int index = 1; index < valueGetterOffsets.Count; index++)
            {
                List<CallbackInstruction> comparisonInputs = PreviousInstructions(
                    instructions, valueGetterOffsets[index], 3);
                if (actualOnStack && index <= 2)
                    RequireOpcode(comparisonInputs[0], OpCodes.Dup,
                        "native comparison does not duplicate the single read result");
                else if (actualOnStack && index == 3)
                {
                    if (comparisonInputs[0].offset != outputCallOffsets[2])
                        throw Unsupported("native int less comparison lost the retained read result");
                }
                else
                    RequireLocalLoad(comparisonInputs[0], actualLocal,
                        "native comparison does not use the single read result");
                RequireArgument(comparisonInputs[1], 0,
                    "native expected-value receiver changed");
                RequireFieldLoad(comparisonInputs[2], valueFields[index - 1], loadedFields,
                    "native comparison expected-value port changed");
                CallbackInstruction comparison = NextInstruction(instructions, valueGetterOffsets[index]);
                if (actualOnStack || (optimizedComparisons && index > 1))
                {
                    OpCode expectedBranch = index == 1 ? OpCodes.Bne_Un :
                        index == 2 ? (integer ? OpCodes.Ble : OpCodes.Ble_Un) :
                        (integer ? OpCodes.Bge : OpCodes.Bge_Un);
                    if (!IsOpcode(comparison.opcode, expectedBranch))
                        throw Unsupported("native comparison operator or branch changed");
                }
                else
                {
                    OpCode expectedOperator = index == 1 ?
                        (integer ? OpCodes.Ceq : OpCodes.Ldc_R4) :
                        index == 2 ? OpCodes.Cgt : OpCodes.Clt;
                    RequireOpcode(comparison, expectedOperator,
                        "native comparison operator or tolerance changed");
                }
            }

            if (!integer)
            {
                CallbackInstruction tolerance = NextInstruction(instructions, valueGetterOffsets[1]);
                CallbackInstruction equalsCall = NextInstruction(instructions, tolerance.offset);
                byte[] il = callback.GetMethodBody().GetILAsByteArray();
                if (equalityCallOffsets.Count != 1 || equalsCall.offset != equalityCallOffsets[0] ||
                    BitConverter.ToSingle(il, tolerance.offset + 1) != 1E-05f)
                    throw Unsupported("native float equality tolerance dataflow changed");
            }
            else if (equalityCallOffsets.Count != 0)
                throw Unsupported("native integer callback gained float equality behavior");

            for (int index = 0; index < outputCallOffsets.Count; index++)
            {
                List<CallbackInstruction> outputInputs = PreviousInstructions(
                    instructions, outputCallOffsets[index], 3);
                RequireArgument(outputInputs[0], 0, "native output receiver changed");
                RequireFieldLoad(outputInputs[1], outputFields[index], loadedFields,
                    "native output field routing changed");
                RequireArgument(outputInputs[2], 1, "native output flow argument changed");
            }

            int equalConditionOffset = integer && actualOnStack
                ? valueGetterOffsets[1]
                : integer ? NextInstruction(instructions, valueGetterOffsets[1]).offset
                : equalityCallOffsets[0];
            int greaterConditionOffset = valueGetterOffsets[2];
            int lessConditionOffset = valueGetterOffsets[3];
            int equalBranch = integer && actualOnStack
                ? RequireDirectBranchAfter(instructions, equalConditionOffset, OpCodes.Bne_Un)
                : RequireFalseBranchAfter(instructions, equalConditionOffset);
            int greaterBranch = actualOnStack
                ? RequireDirectBranchAfter(instructions, greaterConditionOffset,
                    integer ? OpCodes.Ble : OpCodes.Ble_Un)
                : optimizedComparisons
                    ? RequireDirectBranchAfter(instructions, greaterConditionOffset, OpCodes.Ble_Un)
                    : RequireFalseBranchAfter(instructions,
                        NextInstruction(instructions, greaterConditionOffset).offset);
            int lessBranch = actualOnStack
                ? RequireDirectBranchAfter(instructions, lessConditionOffset,
                    integer ? OpCodes.Bge : OpCodes.Bge_Un)
                : optimizedComparisons
                    ? RequireDirectBranchAfter(instructions, lessConditionOffset, OpCodes.Bge_Un)
                    : RequireFalseBranchAfter(instructions,
                        NextInstruction(instructions, lessConditionOffset).offset);
            int[] expectedConditionalOffsets =
            {
                RequireFalseBranchAfter(instructions, relativeEqualityCallOffsets[0]),
                equalBranch,
                greaterBranch,
                lessBranch
            };
            if (conditionalOffsets.Count != expectedConditionalOffsets.Length ||
                conditionalTargets.Count != expectedConditionalOffsets.Length)
                throw Unsupported("native compare callback branch dataflow changed");
            for (int index = 0; index < expectedConditionalOffsets.Length; index++)
                if (conditionalOffsets[index] != expectedConditionalOffsets[index])
                    throw Unsupported("native compare callback condition is routed to a different branch");
            int keyBranchTarget = conditionalTargets[0];
            int equalBranchTarget = conditionalTargets[1];
            int greaterBranchTarget = conditionalTargets[2];
            int lessBranchTarget = conditionalTargets[3];
            int readerEntry = readerInputs[0].offset;
            int unequalEntry = PreviousInstructions(instructions, outputCallOffsets[1], 3)[0].offset;
            List<CallbackInstruction> lessComparisonInputs = PreviousInstructions(
                instructions, valueGetterOffsets[3], 3);
            int lessEnd = NextInstruction(instructions, outputCallOffsets[3]).offset;
            if (FirstExecutableOffset(instructions, keyBranchTarget) != readerEntry ||
                FirstExecutableOffset(instructions, equalBranchTarget) != unequalEntry ||
                FirstExecutableOffset(instructions, lessBranchTarget) != lessEnd)
                throw Unsupported("native compare callback branch destinations changed");
            int resolvedGreaterTarget = FirstExecutableOffset(instructions, greaterBranchTarget);
            bool greaterTargetContinuesLessComparison = false;
            foreach (CallbackInstruction instruction in lessComparisonInputs)
                if (instruction.offset == resolvedGreaterTarget)
                    greaterTargetContinuesLessComparison = true;
            if (!greaterTargetContinuesLessComparison)
                throw Unsupported("native greater branch does not continue at the less comparison");

            ValidateLocalCustody(callback.GetMethodBody().LocalVariables, instructions,
                keyLocal, playerLocal, actualLocal, integer, actualOnStack);
            if ((integer && branchOffsets.Count != 1) || (!integer && branchOffsets.Count > 1))
                throw Unsupported("native compare callback equality control flow changed (" +
                    string.Join(",", branchOffsets) + ")");
            if (branchOffsets.Count == 1)
            {
                int equalityJoin = FindBranchTargetBetween(outputCallOffsets[0], outputCallOffsets[1],
                    branchOffsets, branchTargets);
                int equalityContinuation = integer
                    ? PreviousInstructions(instructions, valueGetterOffsets[2], 3)[0].offset : lessEnd;
                if (FirstExecutableOffset(instructions, equalityJoin) != equalityContinuation)
                    throw Unsupported("native compare equality continuation changed");
            }

            string[] allowedFields =
            {
                "me", "player", "par_param", "<>4__this", "obj_id", "par_value",
                "flow_eq", "flow_neq", "flow_more", "flow_less"
            };
            foreach (FieldInfo field in fieldLoadsInOrder)
                if (Array.IndexOf(allowedFields, field.Name) < 0)
                    throw Unsupported("native compare callback contains an unsupported field access");
        }

        private static int? ReadLocalIndex(byte[] il, OpCode opcode, int operandOffset)
        {
            if (opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Stloc_0) return 0;
            if (opcode == OpCodes.Ldloc_1 || opcode == OpCodes.Stloc_1) return 1;
            if (opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Stloc_2) return 2;
            if (opcode == OpCodes.Ldloc_3 || opcode == OpCodes.Stloc_3) return 3;
            if (opcode == OpCodes.Ldloc_S || opcode == OpCodes.Stloc_S || opcode == OpCodes.Ldloca_S)
            {
                if (operandOffset >= il.Length)
                    throw Unsupported("native compare callback local operand is truncated");
                return il[operandOffset];
            }
            if (opcode == OpCodes.Ldloc || opcode == OpCodes.Stloc || opcode == OpCodes.Ldloca)
            {
                if (operandOffset + 2 > il.Length)
                    throw Unsupported("native compare callback local operand is truncated");
                return BitConverter.ToUInt16(il, operandOffset);
            }
            return null;
        }

        private static int? ReadArgumentIndex(byte[] il, OpCode opcode, int operandOffset)
        {
            if (opcode == OpCodes.Ldarg_0) return 0;
            if (opcode == OpCodes.Ldarg_1) return 1;
            if (opcode == OpCodes.Ldarg_2) return 2;
            if (opcode == OpCodes.Ldarg_3) return 3;
            if (opcode == OpCodes.Ldarg_S || opcode == OpCodes.Ldarga_S)
            {
                if (operandOffset >= il.Length)
                    throw Unsupported("native compare callback argument operand is truncated");
                return il[operandOffset];
            }
            if (opcode == OpCodes.Ldarg || opcode == OpCodes.Ldarga)
            {
                if (operandOffset + 2 > il.Length)
                    throw Unsupported("native compare callback argument operand is truncated");
                return BitConverter.ToUInt16(il, operandOffset);
            }
            return null;
        }

        private static int RequireFalseBranchAfter(
            List<CallbackInstruction> instructions, int conditionOffset)
        {
            CallbackInstruction next = NextInstruction(instructions, conditionOffset);
            if (IsStoreLocal(next.opcode))
            {
                if (!next.localIndex.HasValue)
                    throw Unsupported("native compare branch condition local changed");
                int conditionLocal = next.localIndex.Value;
                next = NextInstruction(instructions, next.offset);
                if (!IsLoadLocal(next.opcode) || next.localIndex != conditionLocal)
                    throw Unsupported("native compare branch condition local changed");
                next = NextInstruction(instructions, next.offset);
            }
            if (next.opcode != OpCodes.Brfalse && next.opcode != OpCodes.Brfalse_S)
                throw Unsupported("native compare branch polarity changed");
            return next.offset;
        }

        private static void ValidateLocalCustody(
            IList<LocalVariableInfo> locals,
            List<CallbackInstruction> instructions,
            int keyLocal,
            int playerLocal,
            int actualLocal,
            bool integer,
            bool actualOnStack)
        {
            if (keyLocal < 0 || keyLocal >= locals.Count ||
                (playerLocal >= 0 && playerLocal >= locals.Count) ||
                (!actualOnStack && (actualLocal < 0 || actualLocal >= locals.Count)) ||
                (actualOnStack && actualLocal != -1) ||
                locals[keyLocal].LocalType != typeof(string) ||
                (playerLocal >= 0 && locals[playerLocal].LocalType != typeof(WorldGameObject)) ||
                (!actualOnStack && locals[actualLocal].LocalType != (integer ? typeof(int) : typeof(float))))
                throw Unsupported("native compare callback local value roles changed");

            int keyLoads = 0, keyStores = 0, playerLoads = 0, playerStores = 0;
            int actualLoads = 0, actualStores = 0;
            int duplicates = 0;
            var expectedLocalTypes = new HashSet<int> { keyLocal };
            if (playerLocal >= 0) expectedLocalTypes.Add(playerLocal);
            if (!actualOnStack) expectedLocalTypes.Add(actualLocal);
            foreach (CallbackInstruction instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Dup) duplicates++;
                if (!instruction.localIndex.HasValue) continue;
                int index = instruction.localIndex.Value;
                if (index < 0 || index >= locals.Count)
                    throw Unsupported("native compare callback local index changed");
                Type localType = locals[index].LocalType;
                if (!expectedLocalTypes.Contains(index) && localType != typeof(bool))
                    throw Unsupported("native compare callback contains an unsupported local value");
                if (index == keyLocal)
                {
                    if (IsLoadLocal(instruction.opcode)) keyLoads++;
                    if (IsStoreLocal(instruction.opcode)) keyStores++;
                }
                else if (playerLocal >= 0 && index == playerLocal)
                {
                    if (IsLoadLocal(instruction.opcode)) playerLoads++;
                    if (IsStoreLocal(instruction.opcode)) playerStores++;
                }
                else if (!actualOnStack && index == actualLocal)
                {
                    if (IsLoadLocal(instruction.opcode)) actualLoads++;
                    if (IsStoreLocal(instruction.opcode)) actualStores++;
                }
            }
            if (keyLoads != 2 || keyStores != 2 ||
                playerLoads != (playerLocal >= 0 ? 1 : 0) ||
                playerStores != (playerLocal >= 0 ? 1 : 0) ||
                actualLoads != (actualOnStack ? 0 : 3) ||
                actualStores != (actualOnStack ? 0 : 1) ||
                duplicates != (actualOnStack ? 2 : 0))
                throw Unsupported("native compare callback local custody or reevaluation count changed");

            foreach (CallbackInstruction instruction in instructions)
                if (!IsAllowedCallbackOpcode(instruction.opcode))
                    throw Unsupported("native compare callback contains unsupported control or dataflow");
                else if (IsLoadArgument(instruction.opcode) &&
                    instruction.argumentIndex != 0 && instruction.argumentIndex != 1)
                    throw Unsupported("native compare callback reads an unsupported argument");
        }

        private static bool IsAllowedCallbackOpcode(OpCode opcode) =>
            opcode == OpCodes.Nop || opcode == OpCodes.Ldsfld || opcode == OpCodes.Ldfld ||
            opcode == OpCodes.Ldarg_0 || opcode == OpCodes.Ldarg_1 ||
            opcode == OpCodes.Ldarg_S || opcode == OpCodes.Ldarg ||
            opcode == OpCodes.Ldstr || opcode == OpCodes.Ldc_R4 ||
            opcode == OpCodes.Call || opcode == OpCodes.Callvirt ||
            opcode == OpCodes.Ceq || opcode == OpCodes.Cgt || opcode == OpCodes.Clt ||
            opcode == OpCodes.Dup ||
            opcode == OpCodes.Brfalse || opcode == OpCodes.Brfalse_S ||
            opcode == OpCodes.Br || opcode == OpCodes.Br_S || opcode == OpCodes.Ret ||
            opcode == OpCodes.Bne_Un || opcode == OpCodes.Bne_Un_S ||
            opcode == OpCodes.Ble || opcode == OpCodes.Ble_S ||
            opcode == OpCodes.Ble_Un || opcode == OpCodes.Ble_Un_S ||
            opcode == OpCodes.Bge || opcode == OpCodes.Bge_S ||
            opcode == OpCodes.Bge_Un || opcode == OpCodes.Bge_Un_S ||
            IsLoadLocal(opcode) || IsStoreLocal(opcode);

        private static int RequireStoredLocalAfter(
            List<CallbackInstruction> instructions, int offset, string error)
        {
            CallbackInstruction next = NextInstruction(instructions, offset);
            if (!IsStoreLocal(next.opcode) || !next.localIndex.HasValue)
                throw Unsupported(error);
            return next.localIndex.Value;
        }

        private static List<CallbackInstruction> PreviousInstructions(
            List<CallbackInstruction> instructions, int offset, int count)
        {
            int index = instructions.FindIndex(instruction => instruction.offset == offset);
            if (index < 0) throw Unsupported("native compare callback instruction boundary changed");
            var result = new List<CallbackInstruction>();
            for (int cursor = index - 1; cursor >= 0 && result.Count < count; cursor--)
                if (instructions[cursor].opcode != OpCodes.Nop)
                    result.Add(instructions[cursor]);
            if (result.Count != count)
                throw Unsupported("native compare callback instruction sequence is truncated");
            result.Reverse();
            return result;
        }

        private static CallbackInstruction NextInstruction(
            List<CallbackInstruction> instructions, int offset)
        {
            int index = instructions.FindIndex(instruction => instruction.offset == offset);
            if (index < 0) throw Unsupported("native compare callback instruction boundary changed");
            for (int cursor = index + 1; cursor < instructions.Count; cursor++)
                if (instructions[cursor].opcode != OpCodes.Nop)
                    return instructions[cursor];
            throw Unsupported("native compare callback instruction sequence is truncated");
        }

        private static int FirstExecutableOffset(List<CallbackInstruction> instructions, int targetOffset)
        {
            foreach (CallbackInstruction instruction in instructions)
                if (instruction.offset >= targetOffset && instruction.opcode != OpCodes.Nop)
                    return instruction.offset;
            throw Unsupported("native compare branch target is outside the callback body");
        }

        private static CallbackInstruction InstructionAt(
            List<CallbackInstruction> instructions, int offset)
        {
            foreach (CallbackInstruction instruction in instructions)
                if (instruction.offset == offset) return instruction;
            throw Unsupported("native compare callback instruction boundary changed");
        }

        private static void RequireOpcode(CallbackInstruction instruction, OpCode expected, string error)
        {
            if (instruction.opcode != expected)
                throw Unsupported(error);
        }

        private static void RequireLocalLoad(CallbackInstruction instruction, int expected, string error)
        {
            if (!IsLoadLocal(instruction.opcode) || instruction.localIndex != expected)
                throw Unsupported(error);
        }

        private static void RequireArgument(CallbackInstruction instruction, int expected, string error)
        {
            if (!IsLoadArgument(instruction.opcode) || instruction.argumentIndex != expected)
                throw Unsupported(error);
        }

        private static int RequireDirectBranchAfter(
            List<CallbackInstruction> instructions, int conditionOffset, OpCode expected)
        {
            CallbackInstruction next = NextInstruction(instructions, conditionOffset);
            if (!IsOpcode(next.opcode, expected))
                throw Unsupported("native compare direct branch operator changed");
            return next.offset;
        }

        private static bool IsOpcode(OpCode actual, OpCode expected)
        {
            if (actual == expected) return true;
            if (expected == OpCodes.Bne_Un && actual == OpCodes.Bne_Un_S) return true;
            if (expected == OpCodes.Ble && actual == OpCodes.Ble_S) return true;
            if (expected == OpCodes.Ble_Un && actual == OpCodes.Ble_Un_S) return true;
            if (expected == OpCodes.Bge && actual == OpCodes.Bge_S) return true;
            if (expected == OpCodes.Bge_Un && actual == OpCodes.Bge_Un_S) return true;
            return false;
        }

        private static void RequireFieldLoad(
            CallbackInstruction instruction, FieldInfo expected, Dictionary<int, FieldInfo> loadedFields,
            string error)
        {
            if (instruction.opcode != OpCodes.Ldfld ||
                !loadedFields.TryGetValue(instruction.offset, out FieldInfo actual) ||
                !Equals(actual, expected))
                throw Unsupported(error);
        }

        private static void RequireStaticFieldLoad(
            CallbackInstruction instruction, FieldInfo expected, Dictionary<int, FieldInfo> loadedFields,
            string error)
        {
            if (instruction.opcode != OpCodes.Ldsfld ||
                !loadedFields.TryGetValue(instruction.offset, out FieldInfo actual) ||
                !Equals(actual, expected))
                throw Unsupported(error);
        }

        private static bool IsLoadLocal(OpCode opcode) =>
            opcode == OpCodes.Ldloc_0 || opcode == OpCodes.Ldloc_1 ||
            opcode == OpCodes.Ldloc_2 || opcode == OpCodes.Ldloc_3 ||
            opcode == OpCodes.Ldloc_S || opcode == OpCodes.Ldloc;

        private static bool IsLoadArgument(OpCode opcode) =>
            opcode == OpCodes.Ldarg_0 || opcode == OpCodes.Ldarg_1 ||
            opcode == OpCodes.Ldarg_S || opcode == OpCodes.Ldarg;

        private static bool IsStoreLocal(OpCode opcode) =>
            opcode == OpCodes.Stloc_0 || opcode == OpCodes.Stloc_1 ||
            opcode == OpCodes.Stloc_2 || opcode == OpCodes.Stloc_3 ||
            opcode == OpCodes.Stloc_S || opcode == OpCodes.Stloc;

        private static int FindConditionalTarget(
            int afterValueGetter,
            int beforeOutputCall,
            List<int> branchOffsets,
            List<int> branchTargets)
        {
            for (int index = 0; index < branchOffsets.Count; index++)
                if (branchOffsets[index] > afterValueGetter && branchOffsets[index] < beforeOutputCall)
                    return branchTargets[index];
            return -1;
        }

        private static int FindBranchTargetBetween(
            int afterFirstOutput,
            int beforeSecondOutput,
            List<int> branchOffsets,
            List<int> branchTargets)
        {
            for (int index = 0; index < branchOffsets.Count; index++)
                if (branchOffsets[index] > afterFirstOutput && branchOffsets[index] < beforeSecondOutput)
                    return branchTargets[index];
            return -1;
        }

        private static void ObserveNativeCallbackCall(
            MethodInfo method, bool integer, List<string> observed, FieldInfo receiverField,
            ref int relativeEqualityCalls, ref int relativeConcatCalls)
        {
            if (method == null) return;
            Type declaring = method.DeclaringType;
            if (method.Name == "get_value" && declaring != null && declaring.IsGenericType &&
                declaring.GetGenericTypeDefinition() == typeof(ValueInput<>))
            {
                Type valueType = declaring.GetGenericArguments()[0];
                if (valueType == typeof(string)) observed.Add("key");
                else if (valueType == (integer ? typeof(int) : typeof(float)))
                    observed.Add(integer ? "int" : "float");
                else observed.Add("unsupported-value");
                return;
            }
            if (declaring == typeof(WorldGameObject) &&
                (method.Name == "GetParam" || method.Name == "GetParamInt"))
            {
                bool expectedReader = integer
                    ? method.Name == "GetParamInt" && method.ReturnType == typeof(int) &&
                        Parameters(method, new[] { typeof(string) })
                    : method.Name == "GetParam" && method.ReturnType == typeof(float) &&
                        Parameters(method, new[] { typeof(string), typeof(float) });
                observed.Add(expectedReader ? integer ? "read-int" : "read-float" : "unsupported-reader");
                return;
            }
            if (declaring == typeof(FlowOutput) && method.Name == "Call" &&
                method.ReturnType == typeof(void) && Parameters(method, new[] { typeof(Flow) }))
            {
                observed.Add("out");
                return;
            }
            if (!integer && method.DeclaringType == typeof(ExtentionTools) &&
                method.Name == "EqualsTo" && method.ReturnType == typeof(bool) &&
                method.IsStatic && Parameters(method, new[] { typeof(float), typeof(float), typeof(float) }))
            {
                observed.Add("equals");
                return;
            }
            if (method.Name == "EqualsTo")
            {
                observed.Add("unsupported-equals");
                return;
            }
            if (declaring == typeof(MyFlowNode) && method.Name == "get_wgo" &&
                method.ReturnType == typeof(WorldGameObject) && !method.IsStatic &&
                Parameters(method, Type.EmptyTypes) && receiverField != null &&
                (receiverField.FieldType == typeof(Flow_PlayerParamCompare) ||
                    receiverField.FieldType == typeof(Flow_PlayerParamCompareInt)))
            {
                observed.Add("node-wgo");
                return;
            }
            if (declaring == typeof(string) && method.Name == "op_Equality" &&
                method.ReturnType == typeof(bool) && method.IsStatic &&
                Parameters(method, new[] { typeof(string), typeof(string) }))
            {
                relativeEqualityCalls++;
                observed.Add("rel-equality");
                return;
            }
            if (declaring == typeof(string) && method.Name == "Concat" &&
                method.ReturnType == typeof(string) && method.IsStatic &&
                Parameters(method, new[] { typeof(string), typeof(string) }))
            {
                relativeConcatCalls++;
                observed.Add("rel-concat");
                return;
            }
            observed.Add("unexpected-call");
        }

        private static Dictionary<ushort, OpCode> BuildOpCodeMap()
        {
            var result = new Dictionary<ushort, OpCode>();
            foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                if (field.GetValue(null) is OpCode opcode)
                    result[(ushort)opcode.Value] = opcode;
            return result;
        }

        private static OpCode ReadOpCode(byte[] il, ref int offset)
        {
            if (offset >= il.Length) throw Unsupported("native compare callback IL ended unexpectedly");
            ushort value = il[offset++];
            if (value == 0xFE)
            {
                if (offset >= il.Length) throw Unsupported("native compare callback IL ended unexpectedly");
                value = (ushort)(0xFE00 | il[offset++]);
            }
            if (!OpCodesByValue.TryGetValue(value, out OpCode opcode))
                throw Unsupported("native compare callback contains an unknown opcode");
            return opcode;
        }

        private static void SkipOperand(byte[] il, ref int offset, OperandType operandType)
        {
            int size;
            switch (operandType)
            {
                case OperandType.InlineNone: size = 0; break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: size = 1; break;
                case OperandType.InlineVar: size = 2; break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineI:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR: size = 4; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: size = 8; break;
                case OperandType.InlineSwitch:
                    if (offset + 4 > il.Length) throw Unsupported("native compare switch operand is truncated");
                    int count = BitConverter.ToInt32(il, offset);
                    if (count < 0 || count > (il.Length - offset - 4) / 4)
                        throw Unsupported("native compare switch operand is malformed");
                    size = 4 + count * 4;
                    break;
                default:
                    throw Unsupported("native compare callback operand type is unsupported");
            }
            if (size < 0 || offset + size > il.Length)
                throw Unsupported("native compare callback operand is truncated");
            offset += size;
        }

        internal static FlowHandler BindFloat(FlowHandler native, Flow_PlayerParamCompare node)
        {
            var binding = new CompareBinding(node, native, integer: false);
            ReplaceBinding(binding);
            return binding.Handler;
        }

        internal static FlowHandler BindInt(FlowHandler native, Flow_PlayerParamCompareInt node)
        {
            var binding = new CompareBinding(node, native, integer: true);
            ReplaceBinding(binding);
            return binding.Handler;
        }

        private sealed class CompareBinding
        {
            internal readonly MyFlowNode node;
            private readonly FlowHandler native;
            internal readonly bool integer;
            internal readonly ValueInput<string> parameter;
            internal readonly ValueInput<float> floatValue;
            internal readonly ValueInput<int> intValue;
            internal readonly FlowOutput equal;
            internal readonly FlowOutput unequal;
            internal readonly FlowOutput greater;
            internal readonly FlowOutput less;
            internal readonly FlowHandler Handler;
            private FlowInput registeredInput;
            private FlowHandler registeredHandler;

            internal CompareBinding(MyFlowNode node, FlowHandler native, bool integer)
            {
                this.node = node ?? throw Unsupported("native compare node is null");
                this.native = native ?? throw Unsupported("native compare In delegate is null");
                this.integer = integer;
                parameter = node.GetInputPort("param") as ValueInput<string>;
                floatValue = integer ? null : node.GetInputPort("value") as ValueInput<float>;
                intValue = integer ? node.GetInputPort("value") as ValueInput<int> : null;
                equal = node.GetOutputPort("==") as FlowOutput;
                unequal = node.GetOutputPort("!=") as FlowOutput;
                greater = node.GetOutputPort(">") as FlowOutput;
                less = node.GetOutputPort("<") as FlowOutput;
                if (parameter == null || (integer ? intValue == null : floatValue == null) ||
                    equal == null || unequal == null || greater == null || less == null)
                    throw Unsupported("native compare registered ports changed");
                Handler = Handle;
            }

            // The FlowInput is the one AddFlowInput built from Handler a moment
            // ago (the transpiler passes Handler straight into that call). This
            // mod's own AddFlowInput prefixes (scene-write context, observer
            // replay frames) wrap every handler as it is registered, so the
            // handler the input holds is Handler or a wrapper around it. That
            // stored handler is what is kept; a later replacement is refused.
            // Requiring Handler itself refused every online compare once those
            // prefixes existed, aborting scripts midway (live 12-04: a body went
            // into an empty grave that never became a filled grave).
            internal void CaptureRegisteredInput(FlowInput input)
            {
                registeredInput = null;
                registeredHandler = null;
                if (!TryGetFlowInputMetadata(out FlowInputMetadata metadata, out _) ||
                    !metadata.IsSupportedInput(input)) return;
                try
                {
                    FlowHandler stored = metadata.ReadHandler(input) as FlowHandler;
                    if (stored != null &&
                        ReferenceEquals(metadata.ReadParent(input), node) &&
                        ReferenceEquals(node.GetInputPort("In"), input))
                    {
                        registeredInput = input;
                        registeredHandler = stored;
                    }
                }
                catch (Exception)
                {
                    // Do not make an unsupported runtime FlowInput schema break
                    // offline graph registration. Online execution will refuse it.
                    registeredInput = null;
                    registeredHandler = null;
                }
            }

            internal bool IsRegisteredCurrent()
            {
                if (!IsCurrentBinding(this) || registeredInput == null || registeredHandler == null ||
                    !TryGetFlowInputMetadata(out FlowInputMetadata metadata, out _) ||
                    !metadata.IsSupportedInput(registeredInput)) return false;
                try
                {
                    return ReferenceEquals(metadata.ReadParent(registeredInput), node) &&
                        ReferenceEquals(metadata.ReadHandler(registeredInput), registeredHandler) &&
                        ReferenceEquals(node.GetInputPort("In"), registeredInput);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal void Handle(Flow flow)
            {
                OnlineCoopManager manager = OnlineCoopManager.Instance;
                if (manager?.IsOnlineCoopEnabled != true)
                {
                    native(flow);
                    return;
                }

                MainGame game = MainGame.me;
                GameSave save = game?.save;
                UnityEngine.Transform worldRoot = game == null ? null : game.world_root;
                WorldGameObject nodeWgo = node.wgo;
                Graph graph = node.graph;
                var controller = node.graphAgent as FlowScriptController;
                CustomFlowScript script = controller == null
                    ? null : controller.GetComponent<CustomFlowScript>();
                WorldGameObject player;
                SteamP2PManager transport = SteamP2PManager.Instance;
                // A global script (FlowScriptEngine's controllers, such as the
                // donkey's) has no CustomFlowScript and no object of its own;
                // the node object is only read for a relative ("_rel") key.
                // Requiring both refused every global compare online (live 12-04:
                // donkey_start).
                if (game == null || save == null || worldRoot == null ||
                    graph == null || controller == null ||
                    !controller.enabled || !controller.gameObject.activeInHierarchy ||
                    (script != null && !script.enabled) || !graph.isRunning || graph.isPaused ||
                    !ReferenceEquals(controller.graph, graph) ||
                    !ReferenceEquals(graph.agent, controller) ||
                    (script != null && !ReferenceEquals(script.gameObject, controller.gameObject)) ||
                    transport == null || !transport.TryGetStateReceiverSession(
                        out ActorOperationSessionBinding session))
                    throw Refused("the online compare graph or session is unavailable");

                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                        out LivePersonalMutationAuthority authority, out string authorityError);
                if (resolution != LivePersonalMutationResolution.Authorized || authority == null)
                    throw Refused(string.IsNullOrEmpty(authorityError)
                        ? "the online compare actor is not admitted" : authorityError);
                player = authority.Player;

                if (!ReferenceEquals(game.player, player))
                    throw Refused("the online compare actor changed before its read");
                if (!authority.TryEnterCallbackScope(
                        out LivePersonalMutationAuthority.CallbackScope callbackScope,
                        out string scopeError))
                    throw Refused(string.IsNullOrEmpty(scopeError)
                        ? "the online compare actor changed before its read" : scopeError);

                using (callbackScope)
                {
                    var pin = new RuntimePin(this, manager, game, save, worldRoot,
                        player, nodeWgo, graph, controller, script, transport, session, authority);
                    pin.RequireCurrent(requireRunning: true);

                    // This is the exact connected key port captured when the
                    // native In callback was registered. Consume it once, then
                    // keep that same key through native lookup and branch choice.
                    string key = parameter.value;
                    if (string.IsNullOrWhiteSpace(key))
                        throw Refused("the online compare parameter key is null or missing");
                    pin.RequireCurrent(requireRunning: true);

                    if (string.Equals(key, "_rel", StringComparison.Ordinal))
                    {
                        if (nodeWgo == null)
                            throw Refused("the online relative compare has no node object");
                        key = "_rel_" + nodeWgo.obj_id;
                    }
                    if (string.IsNullOrWhiteSpace(key))
                        throw Refused("the online relative compare parameter key is missing");
                    pin.RequireCurrent(requireRunning: true);

                    if (integer)
                    {
                        int actual = player.GetParamInt(key);
                        pin.RequireCurrent(requireRunning: true);
                        int expected = intValue.value;
                        pin.RequireCurrent(requireRunning: true);
                        if (actual == expected)
                        {
                            pin.RequireCurrent(requireRunning: true);
                            equal.Call(flow);
                        }
                        else
                        {
                            pin.RequireCurrent(requireRunning: true);
                            unequal.Call(flow);
                        }
                        if (!pin.ContinueAfterOutput()) return;
                        int intGreaterExpected = intValue.value;
                        pin.RequireCurrent(requireRunning: true);
                        if (actual > intGreaterExpected)
                        {
                            pin.RequireCurrent(requireRunning: true);
                            greater.Call(flow);
                            if (!pin.ContinueAfterOutput()) return;
                        }
                        else
                            pin.RequireCurrent(requireRunning: true);
                        int intLessExpected = intValue.value;
                        pin.RequireCurrent(requireRunning: true);
                        if (actual < intLessExpected)
                        {
                            pin.RequireCurrent(requireRunning: true);
                            less.Call(flow);
                        }
                        return;
                    }

                    float actualFloat = player.GetParam(key, 0f);
                    pin.RequireCurrent(requireRunning: true);
                    float equalExpected = floatValue.value;
                    pin.RequireCurrent(requireRunning: true);
                    if (actualFloat.EqualsTo(equalExpected, 1E-05f))
                    {
                        pin.RequireCurrent(requireRunning: true);
                        equal.Call(flow);
                        return;
                    }
                    pin.RequireCurrent(requireRunning: true);
                    unequal.Call(flow);
                    if (!pin.ContinueAfterOutput()) return;
                    float greaterExpected = floatValue.value;
                    pin.RequireCurrent(requireRunning: true);
                    if (actualFloat > greaterExpected)
                    {
                        pin.RequireCurrent(requireRunning: true);
                        greater.Call(flow);
                        if (!pin.ContinueAfterOutput()) return;
                    }
                    else
                        pin.RequireCurrent(requireRunning: true);
                    float lessExpected = floatValue.value;
                    pin.RequireCurrent(requireRunning: true);
                    if (actualFloat < lessExpected)
                    {
                        pin.RequireCurrent(requireRunning: true);
                        less.Call(flow);
                    }
                }
            }
        }

        private sealed class RuntimePin
        {
            private readonly CompareBinding binding;
            private readonly OnlineCoopManager manager;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly UnityEngine.Transform worldRoot;
            private readonly WorldGameObject player;
            private readonly WorldGameObject nodeWgo;
            private readonly Graph graph;
            private readonly FlowScriptController controller;
            private readonly CustomFlowScript script;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly LivePersonalMutationAuthority authority;
            private readonly bool hasScript;
            private readonly bool hasNodeWgo;

            internal RuntimePin(
                CompareBinding binding,
                OnlineCoopManager manager,
                MainGame game,
                GameSave save,
                UnityEngine.Transform worldRoot,
                WorldGameObject player,
                WorldGameObject nodeWgo,
                Graph graph,
                FlowScriptController controller,
                CustomFlowScript script,
                SteamP2PManager transport,
                ActorOperationSessionBinding session,
                LivePersonalMutationAuthority authority)
            {
                this.binding = binding;
                this.manager = manager;
                this.game = game;
                this.save = save;
                this.worldRoot = worldRoot;
                this.player = player;
                this.nodeWgo = nodeWgo;
                this.graph = graph;
                this.controller = controller;
                this.script = script;
                this.transport = transport;
                this.session = session;
                this.authority = authority;
                // A global script runs without a CustomFlowScript and without a
                // node object; what was absent at the start must stay absent.
                hasScript = !ReferenceEquals(script, null);
                hasNodeWgo = !ReferenceEquals(nodeWgo, null);
            }

            /// <summary>
            /// Called after an output's branch returns. A branch that ends its own
            /// script (EndScript: TerminateMe pauses the controller and clears its
            /// graph) or disables or destroys it is ordinary native flow, so this
            /// node runs no later output and returns without an exception that
            /// would unwind the native nodes above it. Any other change (session,
            /// actor, game, ports, binding) is still refused.
            /// </summary>
            internal bool ContinueAfterOutput()
            {
                bool retired;
                try
                {
                    retired = controller == null || controller.gameObject == null ||
                        !controller.enabled || !controller.gameObject.activeInHierarchy ||
                        (hasScript && (script == null || script.gameObject == null ||
                            !script.enabled || !script.gameObject.activeInHierarchy)) ||
                        graph == null || !ReferenceEquals(controller.graph, graph) ||
                        !ReferenceEquals(graph.agent, controller) ||
                        !graph.isRunning || graph.isPaused;
                }
                catch (Exception)
                {
                    retired = true;
                }
                if (retired) return false;
                RequireCurrent(requireRunning: true);
                return true;
            }

            internal void RequireCurrent(bool requireRunning)
            {
                try
                {
                    // Unity's overloaded null check also detects destroyed
                    // native objects; test it before touching component members.
                    if (controller == null || controller.gameObject == null ||
                        (hasScript && (script == null || script.gameObject == null)) ||
                        graph == null || (hasNodeWgo && nodeWgo == null) || player == null)
                        throw Refused("the online compare graph or actor was destroyed");

                    if (!ReferenceEquals(manager, OnlineCoopManager.Instance) ||
                        manager.IsOnlineCoopEnabled != true ||
                        !ReferenceEquals(game, MainGame.me) || !MainGame.game_started ||
                        !ReferenceEquals(game.save, save) || !ReferenceEquals(game.world_root, worldRoot) ||
                        !ReferenceEquals(game.player, player) || !authority.IsStillCurrentPassive() ||
                        !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                        !transport.IsStateReceiverSessionBound(session) ||
                        !binding.IsRegisteredCurrent() ||
                        !ReferenceEquals(binding.node.graph, graph) ||
                        !ReferenceEquals(binding.node.graphAgent, controller) ||
                        !controller.enabled || !controller.gameObject.activeInHierarchy ||
                        (hasScript && (!script.enabled || !script.gameObject.activeInHierarchy)) ||
                        !ReferenceEquals(controller.graph, graph) ||
                        !ReferenceEquals(graph.agent, controller) ||
                        (hasNodeWgo ? !ReferenceEquals(binding.node.wgo, nodeWgo)
                            : binding.node.wgo != null) ||
                        (hasScript ? !ReferenceEquals(controller.GetComponent<CustomFlowScript>(), script)
                            : controller.GetComponent<CustomFlowScript>() != null) ||
                        (hasScript && !ReferenceEquals(script.gameObject, controller.gameObject)) ||
                        !ReferenceEquals(binding.node.GetInputPort("param"), binding.parameter) ||
                        !ReferenceEquals(binding.node.GetInputPort("value"),
                            binding.integer ? (object)binding.intValue : binding.floatValue) ||
                        !ReferenceEquals(binding.node.GetOutputPort("=="), binding.equal) ||
                        !ReferenceEquals(binding.node.GetOutputPort("!="), binding.unequal) ||
                        !ReferenceEquals(binding.node.GetOutputPort(">"), binding.greater) ||
                        !ReferenceEquals(binding.node.GetOutputPort("<"), binding.less) ||
                        (requireRunning && (!graph.isRunning || graph.isPaused)))
                        throw Refused("the online compare actor, session, graph, or registered ports changed");
                }
                catch (InvalidOperationException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw Refused("the online compare runtime could not be revalidated: " +
                        exception.GetType().Name);
                }
            }
        }

        internal static bool IsMethod(
            MethodInfo method, Type owner, string name, Type result, bool isStatic, Type[] parameters) =>
            method != null && method.DeclaringType == owner && method.Name == name &&
            method.ReturnType == result && method.IsStatic == isStatic &&
            !method.ContainsGenericParameters && Parameters(method, parameters);

        private static bool Parameters(MethodBase method, Type[] expected)
        {
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static InvalidOperationException Unsupported(string detail) =>
            new InvalidOperationException("Unsupported native player-parameter compare registration: " + detail);

        private static InvalidOperationException Refused(string detail) =>
            new InvalidOperationException("Online player-parameter compare refused: " + detail);
    }
}
