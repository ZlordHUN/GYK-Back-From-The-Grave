using HarmonyLib;
using DungeonGenerator;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class DungeonSyncPatches
    {
        // Covers ordinary and custom teleports when their actual generation
        // completes, including the native delayed transition callback.
        [HarmonyPatch(typeof(TextureDrawer), "DrawTexture")]
        [HarmonyPostfix]
        internal static void DrawTexture_Postfix()
        {
            if (!IsSyncEnabled()) return;
            var sync = GraveyardKeeperCoop.Multiplayer.DungeonSync.Instance;
            if (sync == null) return;
            sync.MarkRegistryDirty();
        }

        [HarmonyPatch(typeof(TextureDrawer), "DestroyTiles")]
        [HarmonyPostfix]
        internal static void DestroyTiles_Postfix()
        {
            if (IsSyncEnabled())
                GraveyardKeeperCoop.Multiplayer.DungeonSync.Instance?.MarkRegistryDirty();
        }

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "PrepareScene")]
        [HarmonyPrefix]
        internal static void PrepareScene_Prefix()
        {
            GraveyardKeeperCoop.Multiplayer.DungeonSync.Instance?.InvalidateWorld();
        }

        // Every save of a floor (the picker, the stairs in MainGame.TeleportToDungeonLevel, the
        // save-and-exit flow and the you-lost path) reaches TrySaveDungeon. A guest's leave goes out
        // before the save runs. A leave the picker already sent is not sent again.
        [HarmonyPatch(typeof(TextureDrawer), "TrySaveDungeon")]
        [HarmonyPrefix]
        internal static void TrySaveDungeon_Prefix(TextureDrawer __instance)
        {
            if (!IsSyncEnabled()) return;
            if (__instance?.cur_dungeon_preset == null) return;
            GraveyardKeeperCoop.Multiplayer.DungeonEntryRelay.NoteSaving(__instance.cur_dungeon_preset.dungeon_level);
        }

        [HarmonyPatch(typeof(TextureDrawer), "TrySaveDungeon")]
        [HarmonyPostfix]
        internal static void TrySaveDungeon_Postfix(TextureDrawer __instance, bool __result)
        {
            if (!IsSyncEnabled()) return;
            if (!__result) return;
            if (__instance?.cur_dungeon_preset == null) return;
            // A holder's saved row goes to the host. Only a pending leave sends it.
            GraveyardKeeperCoop.Multiplayer.DungeonEntryRelay.NoteSaved(__instance.cur_dungeon_preset.dungeon_level);
            var sync = GraveyardKeeperCoop.Multiplayer.DungeonSync.Instance;
            if (sync == null) return;
            sync.SendDungeonLevelState(__instance.cur_dungeon_preset.dungeon_level);
        }

        [HarmonyPatch(typeof(TextureDrawer), "UpdateDungeonState")]
        [HarmonyPostfix]
        internal static void UpdateDungeonState_Postfix(TextureDrawer __instance)
        {
            if (!IsSyncEnabled()) return;
            if (__instance?.cur_saved_dungeon == null || __instance?.cur_dungeon_preset == null) return;
            if (!__instance.cur_saved_dungeon.is_completed) return;
            var sync = GraveyardKeeperCoop.Multiplayer.DungeonSync.Instance;
            if (sync == null) return;
            sync.SendDungeonLevelCompleted(__instance.cur_dungeon_preset.dungeon_level);
        }

        private static bool IsSyncEnabled()
        {
            var onlineCoop = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled;
        }
    }
}
