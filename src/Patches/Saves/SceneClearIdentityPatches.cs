using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Native teardown assigns a fresh unique ID to every destroyed
    /// <see cref="WorldGameObject"/> that still carries the -1 sentinel. The
    /// immediate scene clear destroys unregistered world-root rows before a
    /// campaign restore, so those allocations would advance the campaign ID
    /// iterator and make the admitted restore identity plan obsolete. While
    /// that clear owns the teardown, pin such a row outside the admitted ID
    /// domain: it was never registered, so there is no list entry to remove,
    /// and the row is destroyed immediately afterwards.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneClearIdentityPatches
    {
        // No saved or allocated campaign ID can reach long.MinValue (the
        // restore plan bounds every admitted ID), so the sentinel cannot
        // alias a live row's registry entry during teardown.
        private const long NeutralizedIdentity = long.MinValue;

        [HarmonyPatch(typeof(WorldMap), "OnDestroyWGO")]
        [HarmonyPrefix]
        private static void OnDestroyWGO_Prefix(WorldGameObject wgo)
        {
            if (!SaveLoadPatches.IsSynchronousSceneClearInProgress ||
                wgo == null || wgo.unique_id != -1L)
                return;

            wgo.unique_id = NeutralizedIdentity;
            SaveLoadPatches.NoteNeutralizedUnregisteredIdentity();
        }
    }
}
