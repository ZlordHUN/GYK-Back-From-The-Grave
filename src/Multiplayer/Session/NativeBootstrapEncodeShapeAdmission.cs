using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Inspects the native GameSave encode and early null-player guard needed
    /// by a later capture-only bootstrap adapter. Evidence describes method
    /// shape only; it grants no permission to invoke either native method.
    /// </summary>
    internal static class NativeBootstrapEncodeShapeAdmission
    {
        private const BindingFlags DeclaredMembers = BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;
        private const MethodImplAttributes SupportedEntryPointImplementationFlags =
            MethodImplAttributes.NoInlining | MethodImplAttributes.NoOptimization |
            MethodImplAttributes.PreserveSig | MethodImplAttributes.AggressiveInlining;

        private static readonly Dictionary<ushort, OpCode> OpCodesByValue =
            CreateOpCodeMap();

        /// <summary>
        /// Immutable references established by inspection. This is not a
        /// capture permit, actor proof, or invocation authorization.
        /// </summary>
        internal sealed class NativeBootstrapEncodeShapeEvidence
        {
            internal MethodInfo ToBinary { get; }
            internal MethodInfo PrepareForSave { get; }
            internal MethodInfo SaveSceneToMe { get; }
            internal MethodInfo Serializer { get; }
            internal MethodInfo Log { get; }
            internal MethodInfo Collect { get; }
            internal MethodInfo PlayerNullComparison { get; }

            internal NativeBootstrapEncodeShapeEvidence(MethodInfo toBinary,
                MethodInfo prepareForSave, MethodInfo saveSceneToMe,
                MethodInfo serializer, MethodInfo log, MethodInfo collect,
                MethodInfo playerNullComparison)
            {
                ToBinary = toBinary;
                PrepareForSave = prepareForSave;
                SaveSceneToMe = saveSceneToMe;
                Serializer = serializer;
                Log = log;
                Collect = collect;
                PlayerNullComparison = playerNullComparison;
            }
        }

        internal static bool TryInspectSupportedNativeMethods(
            out NativeBootstrapEncodeShapeEvidence evidence, out string error)
        {
            return TryInspectTypes(typeof(GameSave), typeof(MainGame),
                typeof(WorldGameObject), typeof(SerializableGameMap),
                typeof(SmartSerializer), typeof(UnityEngine.Debug),
                typeof(UnityEngine.Object), null, null, out evidence,
                out error);
        }

#if NATIVE_BOOTSTRAP_ENCODE_SHAPE_TEST
        // Arbitrary types and candidate methods are accepted only by the
        // source-linked boundary harness, to run compiler-emitted mutants
        // through this same closed parser. Shipping code exposes no such seam.
        internal static bool TryInspectTestShapes(Type saveType,
            Type mainGameType, Type playerType, Type mapType,
            Type serializerType, Type debugType, Type unityObjectType,
            MethodInfo candidateToBinary, MethodInfo candidatePrepareForSave,
            out NativeBootstrapEncodeShapeEvidence evidence, out string error)
        {
            return TryInspectTypes(saveType, mainGameType, playerType, mapType,
                serializerType, debugType, unityObjectType, candidateToBinary,
                candidatePrepareForSave, out evidence, out error);
        }
#endif

        private static bool TryInspectTypes(Type saveType, Type mainGameType,
            Type playerType, Type mapType, Type serializerType, Type debugType,
            Type unityObjectType, MethodInfo candidateToBinary,
            MethodInfo candidatePrepareForSave,
            out NativeBootstrapEncodeShapeEvidence evidence, out string error)
        {
            evidence = null;
            error = "native encode shape references are unavailable";
            try
            {
                if (saveType == null || mainGameType == null || playerType == null ||
                    mapType == null || serializerType == null || debugType == null ||
                    unityObjectType == null ||
                    !unityObjectType.IsAssignableFrom(playerType))
                    return false;

                MethodInfo toBinary = candidateToBinary ?? FindMethod(saveType,
                    "ToBinary", typeof(byte[]), false, Type.EmptyTypes);
                MethodInfo prepareForSave = candidatePrepareForSave ?? FindMethod(
                    saveType, "PrepareForSave", typeof(void), false, Type.EmptyTypes);
                FieldInfo mapField = saveType.GetField("map", DeclaredMembers);
                MethodInfo saveSceneToMe = FindMethod(mapType, "SaveSceneToMe",
                    typeof(void), false, new[] { typeof(bool) });
                MethodInfo serializerDefinition = FindGenericSerializer(serializerType);
                MethodInfo serializer = serializerDefinition == null ? null :
                    serializerDefinition.MakeGenericMethod(saveType);
                MethodInfo log = FindMethod(debugType, "Log", typeof(void), true,
                    new[] { typeof(object) });
                MethodInfo collect = FindMethod(typeof(GC), "Collect", typeof(void),
                    true, Type.EmptyTypes);
                FieldInfo mainGame = mainGameType.GetField("me", DeclaredMembers);
                FieldInfo player = mainGameType.GetField("player", DeclaredMembers);
                MethodInfo playerNullComparison = FindMethod(unityObjectType,
                    "op_Equality", typeof(bool), true,
                    new[] { unityObjectType, unityObjectType });

                if (!IsSupportedSaveEntryPoint(toBinary, saveType, "ToBinary",
                        typeof(byte[]),
                        false, Type.EmptyTypes) ||
                    !IsSupportedSaveEntryPoint(prepareForSave, saveType,
                        "PrepareForSave",
                        typeof(void), false, Type.EmptyTypes) ||
                    mapField == null || mapField.IsStatic || mapField.FieldType != mapType ||
                    !IsExactMethod(saveSceneToMe, mapType, "SaveSceneToMe", typeof(void),
                        false, new[] { typeof(bool) }) ||
                    !IsClosedSaveSerializer(serializer, serializerType, saveType) ||
                    !IsExactMethod(log, debugType, "Log", typeof(void), true,
                        new[] { typeof(object) }) ||
                    !IsExactMethod(collect, typeof(GC), "Collect", typeof(void), true,
                        Type.EmptyTypes) ||
                    mainGame == null || !mainGame.IsStatic ||
                    mainGame.FieldType != mainGameType ||
                    player == null || player.IsStatic || player.FieldType != playerType ||
                    !IsExactMethod(playerNullComparison, unityObjectType,
                        "op_Equality", typeof(bool), true,
                        new[] { unityObjectType, unityObjectType }))
                    return false;

                if (!TryInspectToBinary(toBinary, mapField, saveSceneToMe,
                        serializer, log, collect, out error) ||
                    !TryInspectPrepareForSave(prepareForSave, mainGame, player,
                        playerNullComparison, out error))
                    return false;

                evidence = new NativeBootstrapEncodeShapeEvidence(toBinary,
                    prepareForSave, saveSceneToMe, serializer, log, collect,
                    playerNullComparison);
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                evidence = null;
                error = "native encode shape inspection failed: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool TryInspectToBinary(MethodInfo method, FieldInfo mapField,
            MethodInfo saveSceneToMe, MethodInfo serializer, MethodInfo log,
            MethodInfo collect, out string error)
        {
            error = "GameSave.ToBinary body does not match the supported native encode shape";
            if (!TryGetBody(method, out MethodBody body, out byte[] il) ||
                body.ExceptionHandlingClauses.Count != 0)
                return false;

            int offset = 0;
            if (!TryConsumeString(method, il, ref offset, OpCodes.Ldstr,
                    "GameSave.ToBinary") ||
                !TryConsumeMember(method, il, ref offset, OpCodes.Call, log) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ldarg_0) ||
                !TryConsumeMember(method, il, ref offset, OpCodes.Ldfld, mapField) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ldc_I4_0) ||
                !TryConsumeMember(method, il, ref offset, OpCodes.Callvirt,
                    saveSceneToMe) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ldarg_0))
                return false;

            if (!TryConsumeMember(method, il, ref offset, OpCodes.Call, serializer))
            {
                error = "GameSave.ToBinary serializer operand is not the exact closed GameSave target";
                return false;
            }

            bool hasLocal = body.LocalVariables.Count == 1;
            int resultLocal = -1;
            if (body.LocalVariables.Count > 1 ||
                (hasLocal && body.LocalVariables[0].LocalType != typeof(byte[])))
                return false;
            if (hasLocal && (!TryConsumeLocal(il, ref offset, true,
                    out resultLocal) || resultLocal != 0))
                return false;

            if (!TryConsumeMember(method, il, ref offset, OpCodes.Call, collect) ||
                (hasLocal && (!TryConsumeLocal(il, ref offset, false,
                    out int loadedLocal) || loadedLocal != resultLocal)) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ret))
                return false;

            SkipNops(il, ref offset);
            if (offset != il.Length) return false;
            error = null;
            return true;
        }

        private static bool TryInspectPrepareForSave(MethodInfo method,
            FieldInfo mainGameField, FieldInfo playerField,
            MethodInfo playerNullComparison, out string error)
        {
            error = "GameSave.PrepareForSave lacks the supported initial null-player early return";
            if (!TryGetBody(method, out MethodBody body, out byte[] il)) return false;

            int offset = 0;
            if (!TryConsumeMember(method, il, ref offset, OpCodes.Ldsfld,
                    mainGameField) ||
                !TryConsumeMember(method, il, ref offset, OpCodes.Ldfld,
                    playerField) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ldnull) ||
                !TryConsumeMember(method, il, ref offset, OpCodes.Call,
                    playerNullComparison) ||
                !TryConsumeBranchFalse(il, ref offset, out int nonNullOffset) ||
                !TryConsumeOpcode(il, ref offset, OpCodes.Ret))
                return false;

            int returnEnd = offset;
            if (nonNullOffset != returnEnd || returnEnd >= il.Length)
                return false;

            // The null edge returns outside every protected region. EH in the
            // non-null tail is valid; a region spanning this guard could run
            // cleanup while the method exits on a null player and is refused.
            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                if (clause.TryOffset < returnEnd || clause.HandlerOffset < returnEnd ||
                    (clause.Flags == ExceptionHandlingClauseOptions.Filter &&
                     clause.FilterOffset < returnEnd))
                    return false;
            }

            error = null;
            return true;
        }

        private static bool TryGetBody(MethodInfo method, out MethodBody body,
            out byte[] il)
        {
            body = null;
            il = null;
            try
            {
                body = method?.GetMethodBody();
                il = body?.GetILAsByteArray();
                return body != null && il != null && il.Length != 0;
            }
            catch (Exception)
            {
                body = null;
                il = null;
                return false;
            }
        }

        private static bool TryConsumeOpcode(byte[] il, ref int offset,
            OpCode expected)
        {
            SkipNops(il, ref offset);
            return TryReadOpcode(il, ref offset, out OpCode actual) &&
                actual == expected;
        }

        private static bool TryConsumeMember(MethodInfo owner, byte[] il,
            ref int offset, OpCode expectedOpcode, MemberInfo expectedMember)
        {
            SkipNops(il, ref offset);
            if (!TryReadOpcode(il, ref offset, out OpCode actual) ||
                actual != expectedOpcode || !TryReadToken(il, ref offset,
                    out int token))
                return false;
            try
            {
                MemberInfo member = owner.Module.ResolveMember(token,
                    owner.DeclaringType?.GetGenericArguments(),
                    owner.IsGenericMethod ? owner.GetGenericArguments() : null);
                return Equals(member, expectedMember);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryConsumeString(MethodInfo owner, byte[] il,
            ref int offset, OpCode expectedOpcode, string expectedValue)
        {
            SkipNops(il, ref offset);
            if (!TryReadOpcode(il, ref offset, out OpCode actual) ||
                actual != expectedOpcode || !TryReadToken(il, ref offset,
                    out int token))
                return false;
            try { return owner.Module.ResolveString(token) == expectedValue; }
            catch (Exception) { return false; }
        }

        private static bool TryConsumeLocal(byte[] il, ref int offset,
            bool store, out int index)
        {
            index = -1;
            SkipNops(il, ref offset);
            if (!TryReadOpcode(il, ref offset, out OpCode opcode)) return false;

            if (store)
            {
                if (opcode == OpCodes.Stloc_0) index = 0;
                else if (opcode == OpCodes.Stloc_1) index = 1;
                else if (opcode == OpCodes.Stloc_2) index = 2;
                else if (opcode == OpCodes.Stloc_3) index = 3;
                else if (opcode == OpCodes.Stloc_S || opcode == OpCodes.Stloc)
                    return TryReadLocalIndex(il, ref offset, opcode, out index);
            }
            else
            {
                if (opcode == OpCodes.Ldloc_0) index = 0;
                else if (opcode == OpCodes.Ldloc_1) index = 1;
                else if (opcode == OpCodes.Ldloc_2) index = 2;
                else if (opcode == OpCodes.Ldloc_3) index = 3;
                else if (opcode == OpCodes.Ldloc_S || opcode == OpCodes.Ldloc)
                    return TryReadLocalIndex(il, ref offset, opcode, out index);
            }
            return index >= 0;
        }

        private static bool TryConsumeBranchFalse(byte[] il, ref int offset,
            out int target)
        {
            target = -1;
            SkipNops(il, ref offset);
            if (!TryReadOpcode(il, ref offset, out OpCode opcode) ||
                (opcode != OpCodes.Brfalse && opcode != OpCodes.Brfalse_S))
                return false;

            int delta;
            if (opcode == OpCodes.Brfalse_S)
            {
                if (offset >= il.Length) return false;
                delta = unchecked((sbyte)il[offset++]);
            }
            else
            {
                if (offset > il.Length - 4) return false;
                delta = BitConverter.ToInt32(il, offset);
                offset += 4;
            }
            target = offset + delta;
            return true;
        }

        private static bool TryReadLocalIndex(byte[] il, ref int offset,
            OpCode opcode, out int index)
        {
            index = -1;
            if (opcode == OpCodes.Stloc_S || opcode == OpCodes.Ldloc_S)
            {
                if (offset >= il.Length) return false;
                index = il[offset++];
                return true;
            }
            if (opcode == OpCodes.Stloc || opcode == OpCodes.Ldloc)
            {
                if (offset > il.Length - 2) return false;
                index = BitConverter.ToUInt16(il, offset);
                offset += 2;
                return true;
            }
            return false;
        }

        private static bool TryReadOpcode(byte[] il, ref int offset,
            out OpCode opcode)
        {
            opcode = default(OpCode);
            if (offset >= il.Length) return false;
            ushort value = il[offset++];
            if (value == 0xfe)
            {
                if (offset >= il.Length) return false;
                value = (ushort)(0xfe00 | il[offset++]);
            }
            return OpCodesByValue.TryGetValue(value, out opcode);
        }

        private static bool TryReadToken(byte[] il, ref int offset,
            out int token)
        {
            token = 0;
            if (offset > il.Length - 4) return false;
            token = BitConverter.ToInt32(il, offset);
            offset += 4;
            return true;
        }

        private static void SkipNops(byte[] il, ref int offset)
        {
            while (offset < il.Length && il[offset] == 0) offset++;
        }

        private static MethodInfo FindMethod(Type declaringType, string name,
            Type returnType, bool isStatic, Type[] parameterTypes)
        {
            return declaringType?.GetMethods(DeclaredMembers).SingleOrDefault(method =>
                method.Name == name && method.ReturnType == returnType &&
                method.IsStatic == isStatic &&
                method.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(parameterTypes));
        }

        private static MethodInfo FindGenericSerializer(Type serializerType)
        {
            return serializerType?.GetMethods(DeclaredMembers).SingleOrDefault(method =>
            {
                if (method.Name != "Serialize" || !method.IsStatic ||
                    !method.IsGenericMethodDefinition ||
                    method.GetGenericArguments().Length != 1 ||
                    method.ReturnType != typeof(byte[]) ||
                    method.CallingConvention != CallingConventions.Standard)
                    return false;
                ParameterInfo[] parameters = method.GetParameters();
                return parameters.Length == 1 &&
                    parameters[0].ParameterType == method.GetGenericArguments()[0];
            });
        }

        private static bool IsExactMethod(MethodInfo method, Type declaringType,
            string name, Type returnType, bool isStatic, Type[] parameterTypes) =>
            method != null && method.DeclaringType == declaringType &&
            method.Name == name && method.ReturnType == returnType &&
            method.IsStatic == isStatic &&
            IsOrdinaryClosedSignature(method, isStatic) &&
            method.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(parameterTypes);

        private static bool IsSupportedSaveEntryPoint(MethodInfo method,
            Type declaringType, string name, Type returnType, bool isStatic,
            Type[] parameterTypes)
        {
            if (!IsExactMethod(method, declaringType, name, returnType, isStatic,
                    parameterTypes))
                return false;

            MethodImplAttributes implementation =
                method.GetMethodImplementationFlags();
            return (implementation & MethodImplAttributes.CodeTypeMask) ==
                    MethodImplAttributes.IL &&
                (implementation & MethodImplAttributes.ManagedMask) ==
                    MethodImplAttributes.Managed &&
                (implementation & (MethodImplAttributes.Synchronized |
                    MethodImplAttributes.InternalCall |
                    MethodImplAttributes.ForwardRef)) == 0 &&
                (implementation & ~SupportedEntryPointImplementationFlags) == 0;
        }

        private static bool IsOrdinaryClosedSignature(MethodInfo method,
            bool isStatic)
        {
            CallingConventions expected = isStatic
                ? CallingConventions.Standard
                : CallingConventions.Standard | CallingConventions.HasThis;
            return !method.IsGenericMethod && !method.ContainsGenericParameters &&
                method.DeclaringType != null &&
                !method.DeclaringType.ContainsGenericParameters &&
                method.CallingConvention == expected;
        }

        private static bool IsClosedSaveSerializer(MethodInfo method,
            Type serializerType, Type saveType)
        {
            if (method == null || method.DeclaringType != serializerType ||
                method.Name != "Serialize" || !method.IsStatic ||
                !method.IsGenericMethod || method.IsGenericMethodDefinition ||
                method.ContainsGenericParameters ||
                method.CallingConvention != CallingConventions.Standard ||
                method.ReturnType != typeof(byte[]))
                return false;
            Type[] arguments = method.GetGenericArguments();
            ParameterInfo[] parameters = method.GetParameters();
            return arguments.Length == 1 && arguments[0] == saveType &&
                parameters.Length == 1 && parameters[0].ParameterType == saveType;
        }

        private static Dictionary<ushort, OpCode> CreateOpCodeMap()
        {
            return typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.FieldType == typeof(OpCode))
                .Select(field => (OpCode)field.GetValue(null))
                .ToDictionary(opcode => unchecked((ushort)opcode.Value));
        }
    }
}
