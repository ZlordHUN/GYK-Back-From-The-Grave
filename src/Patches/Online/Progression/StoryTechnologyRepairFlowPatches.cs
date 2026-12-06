using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Binds historical NPC-flow suppression to the exact GS.RunFlowScript call made by TechDefinition.ApplyTech.
    /// A direct story start with the same name cannot consume a catalogue repair's one-shot allowance.
    /// </summary>
    [HarmonyPatch]
    internal static class StoryTechnologyRepairFlowPatches
    {
        private static bool unsupportedShapeLogged;

        private static readonly MethodInfo NativeRunFlowScript = GetNativeRunFlowScript();

        private static readonly MethodInfo ApplyTechFlowWrapper = AccessTools.Method(
            typeof(StoryTechnologyRepairFlowPatches), nameof(RunApplyTechFlow),
            new[] { typeof(string), typeof(CustomFlowScript.OnFinishedDelegate), typeof(TechDefinition) });

        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            StoryTechnologyRepairFlow.SetApplyTechFlowSuppressionReady(false);
            MethodInfo target = null;
            try { target = AccessTools.Method(typeof(TechDefinition), "ApplyTech", Type.EmptyTypes); }
            catch (Exception exception) { LogUnsupported("could not resolve ApplyTech: " + exception.GetType().Name); }

            if (!IsExpectedApplyTech(target))
            {
                LogUnsupported("the exact instance ApplyTech() target is unavailable");
                yield break;
            }
            yield return target;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            StoryTechnologyRepairFlow.SetApplyTechFlowSuppressionReady(false);
            MethodInfo expectedApplyTech = null;
            try { expectedApplyTech = AccessTools.Method(typeof(TechDefinition), "ApplyTech", Type.EmptyTypes); }
            catch (Exception exception) { LogUnsupported("could not validate ApplyTech: " + exception.GetType().Name); }

            MethodInfo actualApplyTech = __originalMethod as MethodInfo;
            if (instructions == null || NativeRunFlowScript == null || ApplyTechFlowWrapper == null ||
                !IsExpectedApplyTech(expectedApplyTech) || actualApplyTech == null ||
                !actualApplyTech.Equals(expectedApplyTech))
            {
                LogUnsupported("unexpected transpiler target or missing native/wrapper method");
                return CopyInstructions(instructions);
            }

            List<CodeInstruction> code = CopyInstructions(instructions);
            int matchingCalls = 0;
            foreach (CodeInstruction instruction in code)
                if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, NativeRunFlowScript))
                    matchingCalls++;

            if (matchingCalls != 1)
            {
                LogUnsupported(
                    "ApplyTech contains " + matchingCalls + " exact RunFlowScript calls; expected one");
                return code;
            }

            var result = new List<CodeInstruction>(code.Count + 1);
            foreach (CodeInstruction instruction in code)
            {
                if (instruction.opcode == OpCodes.Call && Equals(instruction.operand, NativeRunFlowScript))
                {
                    var receiver = new CodeInstruction(OpCodes.Ldarg_0);
                    receiver.labels.AddRange(instruction.labels);
                    receiver.blocks.AddRange(instruction.blocks);
                    instruction.labels.Clear();
                    instruction.blocks.Clear();
                    result.Add(receiver);
                    instruction.operand = ApplyTechFlowWrapper;
                }
                result.Add(instruction);
            }

            StoryTechnologyRepairFlow.SetApplyTechFlowSuppressionReady(true);
            return result;
        }

        private static List<CodeInstruction> CopyInstructions(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>();
            if (instructions == null) return code;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction == null)
                {
                    LogUnsupported("ApplyTech contains a null instruction");
                    continue;
                }
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                copy.blocks.AddRange(instruction.blocks);
                code.Add(copy);
            }
            return code;
        }

        private static bool IsExpectedApplyTech(MethodInfo method)
        {
            return method != null && method.DeclaringType == typeof(TechDefinition) &&
                string.Equals(method.Name, "ApplyTech", StringComparison.Ordinal) && !method.IsStatic &&
                method.GetParameters().Length == 0 && method.ReturnType == typeof(void) &&
                !method.ContainsGenericParameters;
        }

        private static MethodInfo GetNativeRunFlowScript()
        {
            return AccessTools.Method(typeof(GS), "RunFlowScript",
                new[] { typeof(string), typeof(CustomFlowScript.OnFinishedDelegate) });
        }

        private static void LogUnsupported(string reason)
        {
            if (unsupportedShapeLogged) return;
            unsupportedShapeLogged = true;
            if (CoopMod.Logger != null)
                CoopMod.Logger.LogWarning(
                    "[QuestSideEffectSync] Missing-NPC catalogue repairs are disabled because the native " +
                    "TechDefinition.ApplyTech flow boundary is unsupported: " + reason);
        }

        private static CustomFlowScript RunApplyTechFlow(
            string uscript_name,
            CustomFlowScript.OnFinishedDelegate on_finished,
            TechDefinition technology)
        {
            if (StoryTechnologyRepairFlow.ShouldSuppressApplyTechFlow(technology, uscript_name))
            {
                CoopMod.Logger.LogInfo(
                    "[QuestSideEffectSync] Suppressed the retired-NPC flow during a catalogue technology repair: " +
                    uscript_name);
                return null;
            }

            return GS.RunFlowScript(uscript_name, on_finished);
        }
    }
}
