using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Field admission is additional to the existing dungeon transition and
    // gameplay-authority patches. It cannot authorize a peer or a stale load.
    [HarmonyPatch]
    internal static class DungeonLogicManifestPatches
    {
        [HarmonyPatch(typeof(GameLogics), "Init")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void GameLogics_Init_Prefix(GameLogics __instance)
        {
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (!DungeonLogicStateBoundary.TryValidateLogics(__instance, out string error))
                throw new InvalidDataException("Refused native game-logic installation: " + error);
        }

        // DrawTexture destroys the existing tiles before reading the saved floor.
        // Admit the full registry before the first destructive native operation.
        [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void DrawTexture_Prefix()
        {
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (!DungeonLogicStateBoundary.TryValidateDungeons(MainGame.me?.save?.dungeons, out string error))
                throw new InvalidDataException("Refused native dungeon installation before clearing tiles: " + error);
        }

        [HarmonyPatch(typeof(TextureDrawer), "TrySaveDungeon")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void TrySaveDungeon_Prefix(TextureDrawer __instance)
        {
            if (!CampaignSaveManifestPatches.IsOnlineBoundary()) return;
            if (!DungeonLogicStateBoundary.TryValidateDungeons(MainGame.me?.save?.dungeons, out string error))
                throw new InvalidDataException("Refused native dungeon capture: " + error);
            // Vanilla fills an absent current-floor pointer from the registry.
            // An existing pointer, including a detached editor floor, is checked
            // before it overwrites its object list.
            if (__instance.cur_saved_dungeon != null &&
                !DungeonLogicStateBoundary.TryValidateFloor(__instance.cur_saved_dungeon, out error))
                throw new InvalidDataException("Refused native dungeon capture target: " + error);
        }
    }
}
