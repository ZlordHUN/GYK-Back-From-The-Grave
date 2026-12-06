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
    // Thin glue for three native Flow nodes whose list write skips the native
    // method the sync hooks watch. Each transpiler swaps one native list call for
    // a helper with the same stack shape; the decisions live in
    // StoryFlowSharedWrites. A callback whose shape is not the expected one is
    // left unchanged and diagnosed, so the native node keeps its behaviour.
    internal static class StoryFlowSharedWritePatches
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Field = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Helper = BindingFlags.Static | BindingFlags.NonPublic;

        private static void MarkTechDirty() => TechSync.Instance?.MarkDirty();

        // Same stack as List<string>.Remove(string): (list, id) -> bool.
        // A removed phrase is captured for the scene write lane (decision CS) after the native Remove has run.
        internal static bool RemoveBlacklistedPhrase(List<string> blacklist, string phraseId)
        {
            bool removed = StoryFlowSharedWrites.RemoveBlacklistedPhrase(blacklist, phraseId, MarkTechDirty);
            if (removed) SceneWriteFamilyPatches.BlacklistRemoved(phraseId);
            return removed;
        }

        // Same stack as the field load it replaces: (GameSave) -> List<string>. Each load is inside the native Add's guard,
        // so the capture runs exactly when the native callback adds the craft.
        internal static List<string> CompletedCraftsForWrite(GameSave save)
        {
            SceneWriteFamilyPatches.RevealCraftAdding();
            return StoryFlowSharedWrites.OneTimeCraftsForWrite(save.completed_one_time_crafts, MarkTechDirty);
        }

        // Same stack as List<string>.Remove(string) with the object's local
        // pushed last: (list, id, wgo) -> bool.
        internal static bool RemoveInteractionEvent(List<string> events, string eventId, WorldGameObject target) =>
            StoryFlowSharedWrites.RemoveInteractionEvent(events, eventId, removed =>
            {
                SpawnSync.Instance?.NotifyInteractionEventRemoved(target, removed);
                // A guest's removal that took effect goes to the host through the scene write lane (decision CS).
                if (removed) SceneWriteFamilyPatches.InteractionEventRemoved(target, eventId);
            });

        internal static MethodInfo FindRegisterPortsCallback(Type flowType)
        {
            try
            {
                var callbacks = new List<MethodInfo>();
                CollectCallbacks(flowType, callbacks);
                if (callbacks.Count == 1) return callbacks[0];
                Warn("Native RegisterPorts callback of " + flowType.Name + " is missing or ambiguous; its shared-write follow-up is disabled.");
            }
            catch (Exception)
            {
                Warn("Could not inspect the native RegisterPorts callback of " + flowType.Name + "; its shared-write follow-up is disabled.");
            }
            return null;
        }

        private static void CollectCallbacks(Type type, List<MethodInfo> callbacks)
        {
            foreach (MethodInfo method in type.GetMethods(DeclaredInstance))
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (method.Name.StartsWith("<RegisterPorts>", StringComparison.Ordinal) &&
                    method.ReturnType == typeof(void) && !method.ContainsGenericParameters &&
                    parameters.Length == 1 && parameters[0].ParameterType == typeof(Flow))
                    callbacks.Add(method);
            }
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                CollectCallbacks(nested, callbacks);
        }

        // Replace the one call to List<string>.Remove in the native callback.
        internal static IEnumerable<CodeInstruction> RewriteBlacklistRemove(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo remove = typeof(List<string>).GetMethod("Remove", new[] { typeof(string) });
            MethodInfo helper = typeof(StoryFlowSharedWritePatches).GetMethod(nameof(RemoveBlacklistedPhrase), Helper);
            List<int> calls = CallSites(original, remove);
            if (calls.Count != 1 || helper == null)
            {
                Warn("Expected one native List<string>.Remove call; leaving the blacklist flow callback unchanged.");
                return original;
            }
            original[calls[0]] = Replace(original[calls[0]], OpCodes.Call, helper);
            return original;
        }

        // Replace the two loads of GameSave.completed_one_time_crafts, which are
        // the two writes of the native callback.
        internal static IEnumerable<CodeInstruction> RewriteCompletedCrafts(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            FieldInfo field = typeof(GameSave).GetField("completed_one_time_crafts", Field);
            MethodInfo helper = typeof(StoryFlowSharedWritePatches).GetMethod(nameof(CompletedCraftsForWrite), Helper);
            List<int> loads = FieldSites(original, field);
            if (loads.Count != 2 || helper == null)
            {
                Warn("Expected two native completed_one_time_crafts writes; leaving the reveal flow callback unchanged.");
                return original;
            }
            foreach (int load in loads) original[load] = Replace(original[load], OpCodes.Call, helper);
            return original;
        }

        // Replace the one List<string>.Remove on a world object's events. The
        // object is pushed from the same local the native code reads it from.
        internal static IEnumerable<CodeInstruction> RewriteInteractionRemove(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo remove = typeof(List<string>).GetMethod("Remove", new[] { typeof(string) });
            FieldInfo events = typeof(WorldGameObject).GetField("custom_interaction_events", Field);
            MethodInfo helper = typeof(StoryFlowSharedWritePatches).GetMethod(nameof(RemoveInteractionEvent), Helper);
            List<int> calls = CallSites(original, remove);
            List<int> loads = FieldSites(original, events);
            if (calls.Count != 1 || loads.Count != 2 || helper == null)
            {
                Warn("Expected one native event Remove and two event reads; leaving the interaction flow callback unchanged.");
                return original;
            }
            int call = calls[0];
            int contains = loads[0];
            int read = loads[1];
            if (!(contains > 0 && read > 0 && read < call) || !IsLocalLoad(original[contains - 1]) ||
                !IsLocalLoad(original[read - 1]) || original[contains - 1].opcode != original[read - 1].opcode ||
                !Equals(original[contains - 1].operand, original[read - 1].operand))
            {
                Warn("The native event read does not come from one object local; leaving the interaction flow callback unchanged.");
                return original;
            }

            CodeInstruction source = original[read - 1];
            var result = new List<CodeInstruction>(original.Count + 1);
            for (int i = 0; i < original.Count; i++)
            {
                if (i != call)
                {
                    result.Add(original[i]);
                    continue;
                }
                // The inserted local load takes the callvirt's labels and exception
                // blocks, so a branch to the Remove still pushes the object first.
                var load = new CodeInstruction(source.opcode, source.operand);
                load.labels.AddRange(original[i].labels);
                load.blocks.AddRange(original[i].blocks);
                result.Add(load);
                result.Add(new CodeInstruction(OpCodes.Call, helper));
            }
            return result;
        }

        private static bool IsLocalLoad(CodeInstruction instruction) =>
            instruction.opcode == OpCodes.Ldloc || instruction.opcode == OpCodes.Ldloc_S ||
            instruction.opcode == OpCodes.Ldloc_0 || instruction.opcode == OpCodes.Ldloc_1 ||
            instruction.opcode == OpCodes.Ldloc_2 || instruction.opcode == OpCodes.Ldloc_3;

        private static List<int> CallSites(List<CodeInstruction> instructions, MethodInfo method)
        {
            var sites = new List<int>();
            if (method == null) return sites;
            for (int i = 0; i < instructions.Count; i++)
                if ((instructions[i].opcode == OpCodes.Callvirt || instructions[i].opcode == OpCodes.Call) &&
                    Equals(instructions[i].operand, method))
                    sites.Add(i);
            return sites;
        }

        private static List<int> FieldSites(List<CodeInstruction> instructions, FieldInfo field)
        {
            var sites = new List<int>();
            if (field == null) return sites;
            for (int i = 0; i < instructions.Count; i++)
                if (instructions[i].opcode == OpCodes.Ldfld && Equals(instructions[i].operand, field))
                    sites.Add(i);
            return sites;
        }

        // Same evaluation stack and branch boundaries as the replaced instruction.
        private static CodeInstruction Replace(CodeInstruction original, OpCode opcode, MethodInfo helper)
        {
            var replacement = new CodeInstruction(opcode, helper);
            replacement.labels.AddRange(original.labels);
            replacement.blocks.AddRange(original.blocks);
            return replacement;
        }

        private static void Warn(string message)
        {
            try { CoopMod.Logger.LogWarning("[StoryFlowSharedWrites] " + message); }
            catch (Exception) { }
        }
    }

    [HarmonyPatch]
    internal static class StoryFlowBlacklistRemovePatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_AddPhraseToBlacklist));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            StoryFlowSharedWritePatches.RewriteBlacklistRemove(instructions);
    }

    [HarmonyPatch]
    internal static class StoryFlowRevealCraftPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_RevealCrafth));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            StoryFlowSharedWritePatches.RewriteCompletedCrafts(instructions);
    }

    [HarmonyPatch]
    internal static class StoryFlowRemoveInteractionEventPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_RemoveInteractionEvent));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            StoryFlowSharedWritePatches.RewriteInteractionRemove(instructions);
    }

    // Enable Global Craft Control writes save.has_global_craft_control in the
    // native callback. A postfix runs after that write, so no IL is rewritten.
    // The mark is host-only (TechSync.MarkDirty checks the host) and is
    // best-effort: a failure here never changes the native node's effect.
    [HarmonyPatch]
    internal static class StoryFlowEnableCraftControlPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_EnableGlobalCraftControl));
            if (callback != null) yield return callback;
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            try { TechSync.Instance?.MarkDirty(); }
            catch (Exception) { }
            // The node's own store has run, so the flag holds the value the node wrote. The capture reads it; it sends
            // only while this node is the running frame on a guest (note d-cov5i).
            GameSave save = MainGame.me?.save;
            if (save != null) SceneWriteFamilyPatches.GlobalCraftControlWritten(save.has_global_craft_control);
        }
    }
}
