using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Flow_DoDamageToWGO takes hit points with HPActionComponent.DecHP in its native callback. The transpiler swaps that call for a
    // helper with the same stack shape (HPActionComponent, float) -> void. Under a live token on a guest, for a fed shared object, the
    // helper sends the damage to the host and skips the native call, so the damage lands once (slice d-cov5j, note EM). Otherwise the
    // native call runs as before, including for the player's own character (personal). A callback with another shape is left unchanged.
    [HarmonyPatch]
    internal static class SceneWriteDamagePatch
    {
        private const BindingFlags Helper = BindingFlags.Static | BindingFlags.NonPublic;
        private const string DecHpName = "DecHP";
        private const string TargetPort = "WGO";

        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_DoDamageToWGO));
            if (callback != null) yield return callback;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            MethodInfo helper = typeof(SceneWriteDamagePatch).GetMethod(nameof(DecHp), Helper);
            var calls = new List<int>();
            for (int i = 0; i < original.Count; i++)
                if (original[i].operand is MethodInfo method && method.Name == DecHpName && method.DeclaringType == typeof(HPActionComponent))
                    calls.Add(i);
            if (calls.Count != 1 || helper == null)
            {
                Warn("Expected one native HPActionComponent.DecHP call; leaving the damage flow callback unchanged.");
                return original;
            }

            // The call and the helper take the same two values (the component and the amount), and the call's labels and blocks stay on it.
            int call = calls[0];
            var replacement = new CodeInstruction(OpCodes.Call, helper);
            replacement.labels.AddRange(original[call].labels);
            replacement.blocks.AddRange(original[call].blocks);
            original[call] = replacement;
            return original;
        }

        // Same stack as the native call: (HPActionComponent, float) -> void.
        private static void DecHp(HPActionComponent hp, float amount)
        {
            // Inside a marked replay, damage to a remote player's projection is refused (note FD).
            if (ReplayRefusesDamage(hp == null ? null : hp.wgo)) return;
            if (TrySend(amount)) return;
            hp.DecHP(amount);
        }

        // Inside a marked replay, damage that a replayed Flow_DoDamageToWGO would take from a remote player's projection is refused
        // (note FD). The remote check is the one the decision 7 SmartRes guard uses (PlayerParamSyncPatches.IsRemotePlayerProjection).
        private static bool ReplayRefusesDamage(WorldGameObject target)
        {
            bool replayCaused = ObserverReplayMarks.TopNodeIs(typeof(Flow_DoDamageToWGO)) && ObserverReplayMarks.ReplayCausedNow();
            bool refused = ObserverReplayPolicy.DamageRefused(replayCaused, PlayerParamSyncPatches.IsRemotePlayerProjection(target));
            if (refused)
                ObserverReplayFlowPatches.LogSkipOnce("damage to a remote player projection");
            return refused;
        }

        // True when the write went to the host (or waits in an open start's queue): the native damage is then skipped on this guest.
        private static bool TrySend(float amount)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.DoDamageToWGOKind || frame.Node == null || !SceneWriteLive.IsGuestRun())
                    return false;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, TargetPort, out WorldGameObject target) ||
                    !SceneWriteFamilyPatches.IsSharedObject(target))
                    return false;
                if (!SceneWriteGuestLive.TryReadPort(frame.Node, SceneWriteFamilyAppliers.DamageDirectionName, out Direction direction))
                    return false;
                var written = new[]
                {
                    new SceneWriteLiteral(SceneWriteFamilyAppliers.DamageName, amount.ToString("R", CultureInfo.InvariantCulture)),
                    new SceneWriteLiteral(SceneWriteFamilyAppliers.DamageDirectionName, direction.ToString()),
                };
                if (!SceneWriteGuestLive.WouldTake(SceneWriteFamilyAppliers.DoDamageToWGOKind, target.unique_id, written))
                    return false;
                SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.DoDamageToWGOKind, target.unique_id, written);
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
