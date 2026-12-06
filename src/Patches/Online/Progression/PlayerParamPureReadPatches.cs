using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Network;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Refuse an online null key at the two native pure-player-parameter reader
    /// entrypoints. The original reader remains responsible for every valid
    /// key and for all offline calls.
    /// </summary>
    internal static class PlayerParamPureReadPatches
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Type[] ReaderTypes =
        {
            typeof(Flow_GetPlayerParam),
            typeof(Flow_GetPlayerParamInt)
        };

        internal static bool TryInstall(Harmony harmony, out string error)
        {
            error = "native pure player-parameter reader protection could not be installed";
            if (harmony == null)
            {
                error = "native pure player-parameter reader protection has no Harmony instance";
                return false;
            }

            try
            {
                MethodInfo transpiler = typeof(PlayerParamPureReadPatches).GetMethod(
                    nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic);
                if (transpiler == null)
                {
                    error = "native pure player-parameter reader transpiler is unavailable";
                    return false;
                }

                foreach (Type type in ReaderTypes)
                {
                    if (!TryGetTarget(type, out MethodInfo target, out error)) return false;
                    harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
                }
                return ValidateInstalled(out error);
            }
            catch (Exception exception)
            {
                error = "native pure player-parameter reader protection installation failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        internal static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in ReaderTypes)
            {
                if (!TryGetTarget(type, out MethodInfo target, out string error))
                    throw Unsupported(error);
                yield return target;
            }
        }

        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            MethodInfo actual = __originalMethod as MethodInfo;
            bool integer = actual != null && actual.DeclaringType == typeof(Flow_GetPlayerParamInt);
            Type expectedType = integer
                ? typeof(Flow_GetPlayerParamInt)
                : typeof(Flow_GetPlayerParam);
            if (actual == null)
                throw Unsupported("native reader transpiler received a non-method target");
            if (!TryValidateTarget(actual, expectedType, integer, out string targetError))
                throw Unsupported(targetError);

            List<CodeInstruction> body = instructions == null
                ? null
                : instructions.ToList();
            if (body == null || !MatchesInstructionBody(body, integer))
                throw Unsupported("native pure reader body or entry boundary changed");

            MethodInfo guard = typeof(PlayerParamPureReadPatches).GetMethod(
                nameof(RequireOnlineKey), BindingFlags.Static | BindingFlags.NonPublic);
            if (guard == null || guard.ReturnType != typeof(void) || guard.IsStatic != true ||
                !Parameters(guard, new[] { typeof(string) }))
                throw Unsupported("native pure reader null-key guard is unavailable");

            var rewritten = new List<CodeInstruction>(body.Count + 2)
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, guard)
            };
            rewritten.AddRange(body);
            return rewritten;
        }

        /// <summary>
        /// Startup calls this after patch installation and before online systems
        /// are created. Both leaf readers must retain their exact supported body
        /// and carry this adapter's transpiler under the plugin owner.
        /// </summary>
        internal static bool ValidateInstalled(out string error)
        {
            return ValidateInstalled(Harmony.GetPatchInfo, out error);
        }

        internal static bool ValidateInstalled(
            Func<MethodBase, object> patchInfoReader, out string error)
        {
            error = "native pure player-parameter reader protection is not installed";
            if (patchInfoReader == null)
            {
                error = "native pure reader readiness could not inspect Harmony patches";
                return false;
            }

            MethodInfo transpiler = typeof(PlayerParamPureReadPatches).GetMethod(
                nameof(Transpiler), BindingFlags.Static | BindingFlags.NonPublic);
            if (transpiler == null)
            {
                error = "native pure player-parameter reader transpiler is unavailable";
                return false;
            }

            try
            {
                foreach (Type type in ReaderTypes)
                {
                    if (!TryGetTarget(type, out MethodInfo target, out error)) return false;
                    if (!HasInstalledTranspiler(patchInfoReader(target), transpiler))
                    {
                        error = "native pure player-parameter reader protection is missing for " +
                            type.FullName;
                        return false;
                    }
                }
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "native pure reader readiness inspection failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        private static bool TryGetTarget(Type type, out MethodInfo target, out string error)
        {
            target = type == null ? null : type.GetMethod(
                "Invoke", Members | BindingFlags.DeclaredOnly, null,
                new[] { typeof(string) }, null);
            bool integer = type == typeof(Flow_GetPlayerParamInt);
            if (!TryValidateTarget(target, type, integer, out error)) return false;
            return true;
        }

        private static bool TryValidateTarget(
            MethodInfo target, Type expectedType, bool integer, out string error)
        {
            error = "native pure player-parameter reader signature is missing or unsupported";
            Type expectedReturn = integer ? typeof(int) : typeof(float);
            Type expectedReader = integer
                ? typeof(Flow_GetPlayerParamInt)
                : typeof(Flow_GetPlayerParam);
            if (target == null || expectedType != expectedReader ||
                target.DeclaringType != expectedReader || target.Name != "Invoke" ||
                target.IsStatic || !target.IsPublic || !target.IsVirtual ||
                target.ContainsGenericParameters || target.ReturnType != expectedReturn ||
                !Parameters(target, new[] { typeof(string) }))
                return false;

            if (!MatchesNativeReaderBody(target, integer))
            {
                error = "native pure player-parameter reader body or native operands changed for " +
                    expectedReader.FullName;
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool MatchesNativeReaderBody(MethodInfo target, bool integer)
        {
            try
            {
                MethodBody methodBody = target.GetMethodBody();
                if (methodBody == null || methodBody.LocalVariables.Count != 0 ||
                    methodBody.ExceptionHandlingClauses.Count != 0)
                    return false;

                byte[] il = methodBody.GetILAsByteArray();
                if (il == null) return false;
                int offset = 0;
                if (!TryReadField(il, ref offset, OpCodes.Ldsfld, target.Module,
                        typeof(MainGame), "me", typeof(MainGame), true) ||
                    !TryReadField(il, ref offset, OpCodes.Ldfld, target.Module,
                        typeof(MainGame), "player", typeof(WorldGameObject), false) ||
                    !TryReadSingleByteOpcode(il, ref offset, OpCodes.Ldarg_1))
                    return false;

                if (!integer && (!TryReadSingleByteOpcode(il, ref offset, OpCodes.Ldc_R4) ||
                    !TryReadZeroFloat(il, ref offset)))
                    return false;

                Type[] parameters = integer
                    ? new[] { typeof(string) }
                    : new[] { typeof(string), typeof(float) };
                Type returnType = integer ? typeof(int) : typeof(float);
                string methodName = integer ? "GetParamInt" : "GetParam";
                if (!TryReadMethod(il, ref offset, OpCodes.Callvirt, target.Module,
                        typeof(WorldGameObject), methodName, returnType, parameters) ||
                    !TryReadSingleByteOpcode(il, ref offset, OpCodes.Ret))
                    return false;

                return offset == il.Length;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadField(
            byte[] il, ref int offset, OpCode opcode, Module module,
            Type declaringType, string name, Type fieldType, bool isStatic)
        {
            if (!TryReadSingleByteOpcode(il, ref offset, opcode) ||
                offset + sizeof(int) > il.Length)
                return false;
            int token = BitConverter.ToInt32(il, offset);
            offset += sizeof(int);
            FieldInfo field = module.ResolveField(token);
            return field != null && field.DeclaringType == declaringType &&
                field.Name == name && field.FieldType == fieldType &&
                field.IsStatic == isStatic && field.IsPublic &&
                !field.IsLiteral && !field.IsInitOnly;
        }

        private static bool TryReadMethod(
            byte[] il, ref int offset, OpCode opcode, Module module,
            Type declaringType, string name, Type returnType, Type[] parameters)
        {
            if (!TryReadSingleByteOpcode(il, ref offset, opcode) ||
                offset + sizeof(int) > il.Length)
                return false;
            int token = BitConverter.ToInt32(il, offset);
            offset += sizeof(int);
            MethodInfo method = module.ResolveMethod(token) as MethodInfo;
            return method != null && method.DeclaringType == declaringType &&
                method.Name == name && !method.IsStatic && !method.ContainsGenericParameters &&
                method.IsPublic && method.ReturnType == returnType &&
                Parameters(method, parameters);
        }

        private static bool TryReadZeroFloat(byte[] il, ref int offset)
        {
            if (offset + sizeof(int) > il.Length || BitConverter.ToInt32(il, offset) != 0)
                return false;
            offset += sizeof(int);
            return true;
        }

        private static bool TryReadSingleByteOpcode(byte[] il, ref int offset, OpCode opcode)
        {
            if (opcode.Size != 1 || offset >= il.Length ||
                il[offset] != unchecked((byte)opcode.Value))
                return false;
            offset++;
            return true;
        }

        private static bool MatchesInstructionBody(IList<CodeInstruction> body, bool integer)
        {
            int expectedCount = integer ? 5 : 6;
            if (body.Count != expectedCount) return false;

            FieldInfo game = typeof(MainGame).GetField("me", Members);
            FieldInfo player = typeof(MainGame).GetField("player", Members);
            MethodInfo reader = typeof(WorldGameObject).GetMethod(
                integer ? "GetParamInt" : "GetParam", Members, null,
                integer ? new[] { typeof(string) } : new[] { typeof(string), typeof(float) }, null);
            if (!IsInstruction(body[0], OpCodes.Ldsfld, game) ||
                !IsInstruction(body[1], OpCodes.Ldfld, player) ||
                !IsInstruction(body[2], OpCodes.Ldarg_1, null))
                return false;

            int readerIndex;
            if (integer)
            {
                readerIndex = 3;
            }
            else
            {
                if (!IsInstruction(body[3], OpCodes.Ldc_R4, 0f)) return false;
                readerIndex = 4;
            }

            return IsInstruction(body[readerIndex], OpCodes.Callvirt, reader) &&
                IsInstruction(body[readerIndex + 1], OpCodes.Ret, null) &&
                body.All(instruction => instruction != null &&
                    instruction.labels.Count == 0 && instruction.blocks.Count == 0);
        }

        private static bool IsInstruction(CodeInstruction instruction, OpCode opcode, object operand)
        {
            if (instruction == null || instruction.opcode != opcode) return false;
            if (operand is float expectedFloat)
                return instruction.operand is float actualFloat &&
                    BitConverter.ToInt32(BitConverter.GetBytes(actualFloat), 0) ==
                    BitConverter.ToInt32(BitConverter.GetBytes(expectedFloat), 0);
            return object.Equals(instruction.operand, operand);
        }

        private static bool HasInstalledTranspiler(object patchInfo, MethodInfo expected)
        {
            if (patchInfo == null) return false;
            Type infoType = patchInfo.GetType();
            FieldInfo field = infoType.GetField("Transpilers", Members);
            PropertyInfo property = infoType.GetProperty("Transpilers", Members);
            object collection = field != null
                ? field.GetValue(patchInfo)
                : property?.GetValue(patchInfo, null);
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

        private static void RequireOnlineKey(string param)
        {
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true && param == null)
                throw new InvalidOperationException(
                    "Online pure player-parameter reader refused a null key before native read.");
        }

        private static bool Parameters(MethodBase method, Type[] expected)
        {
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static InvalidOperationException Unsupported(string detail) =>
            new InvalidOperationException("Unsupported native pure player-parameter reader: " + detail);
    }
}
