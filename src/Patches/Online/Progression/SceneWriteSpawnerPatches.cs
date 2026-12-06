using System;
using System.Collections.Generic;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Flow_ActivateSpawners looks its spawners up with WorldMap.GetMobSpawnersByCustomTag in its native callback, then schedules a timer for
    // each spawner. This postfix runs after the native lookup and sees its result. Only while the running node is Flow_ActivateSpawners on
    // a guest, under a live token, and when no spawner in the result is a tutorial spawner, it sends the activation to the host and returns
    // no spawners, so no timer is scheduled here. Every other lookup keeps its result. The lookup is not a node, so the node's own patch
    // file (StorySpawnerSyncPatch.cs, the tutorial lane) is unchanged (slice d-cov5j, note EM).
    [HarmonyPatch(typeof(WorldMap), nameof(WorldMap.GetMobSpawnersByCustomTag))]
    internal static class SceneWriteSpawnerLookupPatch
    {
        [HarmonyPostfix]
        internal static void GetMobSpawnersByCustomTag_Postfix(string c_tag, ref List<MobSpawner> __result)
        {
            if (TrySend(c_tag, __result))
                __result = new List<MobSpawner>();
        }

        // True when the request went to the host (or waits in an open start's queue): the native timers are then skipped on this guest.
        private static bool TrySend(string tag, List<MobSpawner> spawners)
        {
            try
            {
                SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
                if (frame.Kind != SceneWriteFamilyAppliers.ActivateSpawnersKind || !SceneWriteLive.IsGuestRun())
                    return false;
                if (spawners == null || spawners.Count == 0 || string.IsNullOrEmpty(tag))
                    return false;
                foreach (MobSpawner spawner in spawners)
                    if (spawner == null || CombatSync.IsTutorialSpawner(spawner))
                        return false;
                SceneWriteSendOutcome outcome = SceneWriteGuestLive.Write(SceneWriteFamilyAppliers.ActivateSpawnersKind, 0L,
                    new[] { new SceneWriteLiteral(SceneWriteFamilyAppliers.ActivateSpawnersTagName, tag) });
                return outcome == SceneWriteSendOutcome.Sent || outcome == SceneWriteSendOutcome.Queued;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
