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
    /// <summary>
    /// Notes FU, GD (decision 111): a guest's Flow_RemoveZombieWorkerToStock node (worker_zombie interaction, the
    /// on_exit_refugee_s28_trigger_zone graph) sends the removal to the host instead of running it, whether or not a bench
    /// links the worker. The hook is on the node's own RegisterPorts callback, the same way GDPointStateFlowPatch finds its
    /// callback. A held call still continues the flow out. Host-local calls and replays retain the native callback under a
    /// session worker lease. A tagged host removal keeps its GD point unchanged and uses the same gate (no reviewed game graph
    /// passes a tag, note GD).
    /// </summary>
    [HarmonyPatch]
    internal static class ZombieWorkerFlowRemovalPatches
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly MethodInfo NativeRemove = AccessTools.Method(typeof(WorldMap), "RemoveZombieWorkerToStock",
            new[] { typeof(WorldGameObject), typeof(string) });
        private static readonly MethodInfo ShimRemove = AccessTools.Method(typeof(ZombieWorkerRemovalShims),
            nameof(ZombieWorkerRemovalShims.RemoveWorkerToStock));

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = FindCallback(typeof(Flow_RemoveZombieWorkerToStock));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Callback_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            if (NativeRemove == null || ShimRemove == null)
                throw new InvalidOperationException("[ZombieWorker] The flow removal stock-call targets did not resolve.");
            var body = new List<CodeInstruction>(instructions);
            int replaced = 0;
            foreach (CodeInstruction instruction in body)
            {
                if (!instruction.Calls(NativeRemove)) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = ShimRemove;
                replaced++;
            }
            if (replaced != 1)
                throw new InvalidOperationException("[ZombieWorker] The flow removal callback has " + replaced +
                    " native stock calls; expected exactly one.");
            return body;
        }

        /// <summary>
        /// The one RegisterPorts callback of the node whose closure holds the WGO input, the tag input and the flow output. Null
        /// when the native shape is missing or ambiguous: the hook then does not install, and the native callback runs.
        /// </summary>
        internal static MethodInfo FindCallback(Type flowType)
        {
            try
            {
                var callbacks = new List<MethodInfo>();
                FindCallbacks(flowType, callbacks);
                if (callbacks.Count == 1)
                {
                    Type closure = callbacks[0].DeclaringType;
                    int wgos = 0, tags = 0, outputs = 0;
                    foreach (FieldInfo field in closure.GetFields(DeclaredInstance))
                    {
                        if (field.FieldType == typeof(ValueInput<WorldGameObject>)) wgos++;
                        if (field.FieldType == typeof(ValueInput<string>)) tags++;
                        if (field.FieldType == typeof(FlowOutput)) outputs++;
                    }
                    if (wgos == 1 && tags == 1 && outputs == 1)
                        return callbacks[0];
                }
                CoopMod.Logger.LogWarning("[ZombieWorker] The removal node's RegisterPorts callback shape is missing or ambiguous; " +
                    "its removal is not held.");
            }
            catch (Exception)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] Could not inspect the removal node's RegisterPorts callback; its removal is not held.");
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

        /// <summary>
        /// Holds a guest's removal. The callback's captured node, WGO input, tag input and flow output are read by type. A held
        /// call sends the removal and continues the flow out; anything else returns true and the native callback runs.
        /// </summary>
        [HarmonyPrefix]
        private static bool RemoveZombieWorkerToStock_CallbackPrefix(object __instance, Flow f,
            out ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            __state = null;
            if (__instance == null)
                return true;

            Type closure = __instance.GetType();
            Flow_RemoveZombieWorkerToStock node = null;
            ValueInput<WorldGameObject> wgoInput = null;
            ValueInput<string> tagInput = null;
            FlowOutput flowOut = null;
            foreach (FieldInfo field in closure.GetFields(DeclaredInstance))
            {
                object value = field.GetValue(__instance);
                if (field.FieldType == typeof(Flow_RemoveZombieWorkerToStock)) node = value as Flow_RemoveZombieWorkerToStock;
                if (field.FieldType == typeof(ValueInput<WorldGameObject>)) wgoInput = value as ValueInput<WorldGameObject>;
                if (field.FieldType == typeof(ValueInput<string>)) tagInput = value as ValueInput<string>;
                if (field.FieldType == typeof(FlowOutput)) flowOut = value as FlowOutput;
            }

            if (node == null || wgoInput == null || tagInput == null || flowOut == null)
                return true;

            WorldGameObject worker = node.WGOParamOrSelf(wgoInput);
            string pointTag = tagInput.value ?? string.Empty;
            if (ZombieWorkerRemovalHold.IsHeld())
            {
                // The existing worker wire does not carry a custom GD point. Keep the reviewed guest behavior for a tagged
                // graph; host-local tagged calls are still gated below and retain the tag unchanged.
                if (!string.IsNullOrEmpty(pointTag) || !ZombieWorkerRemovalHold.TryHoldFlowRemoval(worker))
                    return true;
                flowOut.Call(f);
                return false;
            }

            if (!ZombieWorkerRemovalHold.TryBeginNativeStockMutation(worker, pointTag, out __state))
            {
                flowOut.Call(f);
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        private static void RemoveZombieWorkerToStock_CallbackPostfix(
            ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            __state?.CompleteFromNativeEntry(false);
        }

        [HarmonyFinalizer]
        private static Exception RemoveZombieWorkerToStock_CallbackFinalizer(Exception __exception,
            ZombieWorkerRemovalHold.NativeStockMutationCall __state)
        {
            if (__exception != null)
                __state?.CompleteFromNativeEntry(true);
            return __exception;
        }
    }
}
