using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Observe the native activation, not the flow input. The flow values can be
    // callback-backed, so reading them again would not necessarily observe the
    // object/value that native SetActive actually consumed.
    [HarmonyPatch]
    internal static class GDPointStateFlowPatch
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = FindCallback(typeof(Flow_DisableGDPoint));
            if (callback != null) yield return callback;
        }

        internal static MethodInfo FindCallback(Type flowType)
        {
            try
            {
                var callbacks = new List<MethodInfo>();
                FindCallbacks(flowType, callbacks);
                if (callbacks.Count == 1)
                {
                    Type closure = callbacks[0].DeclaringType;
                    int points = 0, enabled = 0, outputs = 0;
                    foreach (FieldInfo field in closure.GetFields(DeclaredInstance))
                    {
                        if (field.FieldType == typeof(ValueInput<GDPoint>)) points++;
                        if (field.FieldType == typeof(ValueInput<bool>)) enabled++;
                        if (field.FieldType == typeof(FlowOutput)) outputs++;
                    }
                    if (points == 1 && enabled == 1 && outputs == 1) return callbacks[0];
                }
                Warn("Native RegisterPorts callback shape is missing or ambiguous; GDPoint flow observation is disabled.");
            }
            catch (Exception)
            {
                Warn("Could not inspect the native RegisterPorts callback; GDPoint flow observation is disabled.");
            }
            return null;
        }

        private static void FindCallbacks(Type type, List<MethodInfo> callbacks)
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
                FindCallbacks(nested, callbacks);
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            TranspileSetActive(instructions, "GDPoint flow callback");

        // Both the story Flow and refugee-camp helper enable the exact object
        // selected by native code. Share the same stack-compatible observation
        // instead of repeating lookups or wrapping their entire story operation.
        internal static IEnumerable<CodeInstruction> TranspileSetActive(IEnumerable<CodeInstruction> instructions, string origin,
            string observerName = nameof(ObserveSetActive))
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo setActive = typeof(GameObject).GetMethod("SetActive", new[] { typeof(bool) });
            MethodInfo observe = typeof(GDPointStateFlowPatch).GetMethod(observerName,
                BindingFlags.Static | BindingFlags.NonPublic);
            int match = -1, count = 0;
            for (int i = 0; i < original.Count; i++)
                if ((original[i].opcode == OpCodes.Callvirt || original[i].opcode == OpCodes.Call) &&
                    setActive != null && Equals(original[i].operand, setActive))
                {
                    match = i;
                    count++;
                }
            if (count != 1 || observe == null)
            {
                Warn("Expected one native GameObject.SetActive(bool) call; leaving " + origin + " unchanged.");
                return original;
            }

            // Same evaluation stack: (GameObject, bool) -> void. Keep branch and
            // exception boundaries attached to the replaced call, and do not
            // mutate the instruction supplied by another Harmony transpiler.
            var replacement = new CodeInstruction(OpCodes.Call, observe);
            replacement.labels.AddRange(original[match].labels);
            replacement.blocks.AddRange(original[match].blocks);
            original[match] = replacement;
            return original;
        }

        // Request kinds of a member's point change. They equal ZoneNavEventCodec.SubGDPointRequestKind and
        // SubGDPointRequestCampKind; this file stays free of the navigation codec so its suite compiles alone.
        private const byte StoryRequestKind = 1, CampRequestKind = 2;

        // The story Flow change (request kind 1).
        internal static void ObserveSetActive(GameObject target, bool enabled) => ObserveSetActiveOf(target, enabled,
            StoryRequestKind);

        // The refugee camp change (request kind 2, enable only).
        internal static void ObserveRefugeeSetActive(GameObject target, bool enabled) => ObserveSetActiveOf(target, enabled,
            CampRequestKind);

        private static void ObserveSetActiveOf(GameObject target, bool enabled, byte kind)
        {
            // Under a live token the scene lane carries this change (decision CS), so the member event is not captured.
            bool laneOwns = false;
            try { laneOwns = SceneWriteFamilyPatches.GDPointLaneOwns(target); }
            catch (Exception) { }
            ZoneNavSync.LocalGDPointChange change = null;
            if (!laneOwns)
            {
                try { change = ZoneNavSync.CaptureLocalGDPointChange(target, enabled, kind); }
                catch (Exception) { }
            }

            // Deliberately outside observation catches/finally: native executes
            // exactly once, and its exception must still abort the native flow.
            target.SetActive(enabled);

            // The scene write capture (decision CS) runs after the native call, and only on a guest's Flow_DisableGDPoint node.
            if (laneOwns) SceneWriteFamilyPatches.GDPointActivated(target, enabled);

            if (change == null) return;
            try { ZoneNavSync.CompleteLocalGDPointChange(change); }
            catch (Exception) { }
        }

        private static void Warn(string message)
        {
            try { CoopMod.Logger.LogWarning("[ZoneNavSync] " + message); }
            catch (Exception) { }
        }
    }
}
