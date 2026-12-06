using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(WorldGameObject), "Interact")]
    internal static class StoryItemAccessPatches
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(WorldGameObject __instance, WorldGameObject other_obj, bool interaction_start)
        {
            if (!interaction_start || __instance?.obj_id != "npc_blacksmith" ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out _, out WorldGameObject local, out _) || !ReferenceEquals(other_obj, local))
                return;
            // Item conditions are evaluated synchronously when the NPC opens.
            // Ensure the interacting character's shared token is present first.
            QuestSideEffectSync.ReconcileStoryItemAccess(force: true);
        }
    }
}
