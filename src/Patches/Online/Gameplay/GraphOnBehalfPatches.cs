using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Note GB (decisions 106, 111, 113): a member's start of one reviewed object graph is held, and the host runs that graph
    /// once on its own copy. Two native sites are held, and each is active only in its own case.
    /// <list type="bullet">
    /// <item>The zero-health start of grave_exhume and on_craft_finished_steep_yellow_bl_R: WorldGameObject.AttachFlowScript
    /// with no interactor, for an object whose script_after_hp_0 names that graph, on a member's game outside a replay.</item>
    /// <item>The default "interaction" event of a soul extractor: WorldGameObject.FireEvent(string, float) with delay 0, for an
    /// object whose attached script is soul_extractor and with no queued event waiting, on a member's game outside a replay.</item>
    /// </list>
    /// The member sends one graph.onbehalf:v1 request and starts nothing. Every other start and event runs natively.
    /// </summary>
    [HarmonyPatch(typeof(WorldGameObject))]
    internal static class GraphOnBehalfPatches
    {
        /// <summary>Holds the zero-health start on a member's game. True when the native start is held.</summary>
        internal static bool TryHoldZeroHp(WorldGameObject obj, string scriptName, WorldGameObject interactor)
        {
            if (obj == null || obj.obj_def == null || interactor != null)
                return false;
            bool memberSession = GraphOnBehalfLive.IsMemberSession();
            bool replay = ObserverReplayMarks.ReplayCausedNow();
            if (!GraphOnBehalfAuthority.ShouldHoldZeroHp(memberSession, replay, scriptName, obj.obj_def.script_after_hp_0))
                return false;

            Send(GraphOnBehalfWire.KindZeroHpStart, obj, scriptName);
            return true;
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.FireEvent), new[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        internal static bool FireEvent_Prefix(WorldGameObject __instance, string event_id, float delay)
        {
            if (__instance == null || __instance.obj_def == null)
                return true;
            bool memberSession = GraphOnBehalfLive.IsMemberSession();
            bool replay = ObserverReplayMarks.ReplayCausedNow();
            if (!GraphOnBehalfAuthority.ShouldHoldInteraction(memberSession, replay, event_id, delay,
                    __instance.obj_def.attached_script, __instance.custom_interaction_events.Count))
            {
                return true;
            }

            Send(GraphOnBehalfWire.KindInteractionEvent, __instance, GraphOnBehalfGraphs.SoulExtractor);
            return false;
        }

        private static void Send(byte kind, WorldGameObject obj, string scriptName)
        {
            ulong nonce = GraphOnBehalfSend.NewNonce();
            if (!GraphOnBehalfSend.TrySend(kind, obj.unique_id, obj.obj_id, scriptName, nonce, OnAnswer, out string reason))
                CoopMod.Logger.LogWarning("[GraphOnBehalf] The start of '" + scriptName + "' was not sent: " + reason);
        }

        private static void OnAnswer(byte code)
        {
            if (code != GraphOnBehalfWire.GrantedCode)
                CoopMod.Logger.LogWarning("[GraphOnBehalf] The host did not grant a run: code " + code);
        }
    }
}
