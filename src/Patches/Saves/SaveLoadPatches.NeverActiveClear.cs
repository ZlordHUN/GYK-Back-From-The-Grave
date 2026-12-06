using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from SaveLoadPatches.cs so the source-linked harnesses that
    // compile that file with a WorldGameObject stand-in need none of this.
    public partial class SaveLoadPatches
    {
        // Unity sends OnDestroy only to objects that were active at least once,
        // so native WorldGameObject.DestroyMe calls OnDestroy itself for a WGO
        // that never was. RescanWGOsList registers inactive objects too: a world
        // with areas this player never visited holds thousands of never-active
        // WGOs. A plain DestroyImmediate left every one of them in WorldMap's
        // list, and the restore refused the scene (a mid-game join failed with
        // 3380 registered rows for 1 survivor). The clear does what DestroyMe
        // does before destroying anything, so nested WGOs are covered too.
        private static System.Reflection.FieldInfo wasEverActiveField;
        private static bool wasEverActiveFieldResolved;

        private static bool WasEverActive(WorldGameObject wgo)
        {
            if (!wasEverActiveFieldResolved)
            {
                wasEverActiveFieldResolved = true;
                try
                {
                    wasEverActiveField = typeof(WorldGameObject).GetField("_was_ever_active",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.NonPublic);
                    if (wasEverActiveField == null || wasEverActiveField.FieldType != typeof(bool))
                        throw new System.MissingFieldException(
                            nameof(WorldGameObject), "_was_ever_active");
                }
                catch (System.Exception ex)
                {
                    wasEverActiveField = null;
                    CoopMod.Logger.LogWarning(
                        "[SaveLoadPatch] WorldGameObject._was_ever_active is unavailable; " +
                        "the immediate clear unregisters every WGO itself: " + ex.Message);
                }
            }
            // OnDestroy runs once per object (native guard), so unregistering
            // an object that was active is harmless when the flag cannot be read.
            return wasEverActiveField != null && (bool)wasEverActiveField.GetValue(wgo);
        }

        static partial void UnregisterNeverActiveWgos(
            SerializableGameMap map, WorldGameObject[] wgos)
        {
            int unregistered = 0;
            for (int i = 0; i < wgos.Length; i++)
            {
                WorldGameObject wgo = wgos[i];
                if (wgo == null || wgo.GetComponent<PlayerComponent>() != null ||
                    WasEverActive(wgo))
                    continue;

                CampaignMapManifestPatches.RequireCurrentRestore(map);
                CampaignMapManifestPatches.RequireFirstClearMutation(map);
                wgo.OnDestroy();
                CampaignMapManifestPatches.MarkFirstClearMutationStarted(map);
                unregistered++;
            }
            if (unregistered > 0)
            {
                CoopMod.Logger.LogInfo(
                    "[SaveLoadPatch] Immediate clear unregistered " + unregistered +
                    " never-active WGO(s), as native DestroyMe does");
            }
        }
    }
}
