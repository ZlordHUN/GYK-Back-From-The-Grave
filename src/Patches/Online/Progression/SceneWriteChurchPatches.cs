using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Flow_TryRemoveStackedChurchVisitors calls WorldMap.TryRemoveStackedChurchVisitors in its native callback. The removal depends on
    // each machine's own visitor positions and movement, so the host decides it. The transpiler swaps that call for a helper with the
    // same empty signature. Under a live token on a guest, the helper sends the request and skips the native removal; otherwise the native
    // removal runs as before (slice d-cov5j, note EM). A callback with another shape is left unchanged.
    [HarmonyPatch]
    internal static class SceneWriteChurchVisitorsPatch
    {
        private const BindingFlags Helper = BindingFlags.Static | BindingFlags.NonPublic;
        private const string RemoveName = "TryRemoveStackedChurchVisitors";

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_TryRemoveStackedChurchVisitors));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo helper = typeof(SceneWriteChurchVisitorsPatch).GetMethod(nameof(RemoveOrSend), Helper);
            var calls = new List<int>();
            for (int i = 0; i < original.Count; i++)
                if (original[i].operand is MethodInfo method && method.Name == RemoveName && method.DeclaringType == typeof(WorldMap))
                    calls.Add(i);
            if (calls.Count != 1 || helper == null)
            {
                Warn("Expected one native WorldMap.TryRemoveStackedChurchVisitors call; leaving the church visitor flow callback unchanged.");
                return original;
            }

            // The call and the helper take no values and return nothing, so the stack is the same. The call's labels and blocks stay on it.
            int call = calls[0];
            var replacement = new CodeInstruction(OpCodes.Call, helper);
            replacement.labels.AddRange(original[call].labels);
            replacement.blocks.AddRange(original[call].blocks);
            original[call] = replacement;
            return original;
        }

        private static void RemoveOrSend()
        {
            if (TrySend()) return;
            WorldMap.TryRemoveStackedChurchVisitors();
        }

        // True when the request went to the host (or waits in an open start's queue): the native removal is then skipped on this guest.
        private static bool TrySend()
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.RemoveStackedChurchVisitorsKind || !SceneWriteLive.IsGuestRun())
                    return false;
                SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.RemoveStackedChurchVisitorsKind, 0L,
                    new SceneWriteLiteral[0]);
                return outcome == SceneWriteSendOutcome.Sent || outcome == SceneWriteSendOutcome.Queued;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void Warn(string message)
        {
            try { CoopMod.Logger.LogWarning("[SceneWrite] " + message); }
            catch (Exception) { }
        }
    }
}
