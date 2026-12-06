using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The tavern event craft end scripts (decision 113, notes FW and FX). Each one is the plain end_script of a repeatable
    /// tavern craft on players_tavern_builddesk (StoryInventory/graph-manifest.json, craft_obj_data end_script rows). A
    /// guest's own completion of one of these crafts holds the native start, and asks the host for the run with a
    /// scene.start:v1 request of kind <see cref="SceneStartWire.CraftEndKind"/>. The host grants it only when the craft
    /// completion is proven (<see cref="ZombieWorkerAuthority.ProvesCraftEnd"/>). The guest then starts the script natively.
    /// </summary>
    internal static class SceneStartCraftEnd
    {
        /// <summary>The four reviewed craft end scripts. Each is also the scene ID of its catalog record.</summary>
        public static readonly string[] Scripts =
        {
            "tavern_alcofest",
            "tavern_rat_race",
            "tavern_sharmel_song",
            "tavern_stand_up",
        };

        public static bool IsCraftEndScene(string sceneId)
        {
            if (string.IsNullOrEmpty(sceneId))
                return false;
            for (int i = 0; i < Scripts.Length; i++)
            {
                if (string.Equals(Scripts[i], sceneId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when the guest holds a native start: inside an active native craft completion on a member's game, the start
        /// is the completion's own end script in its plain form, and the script is one of the reviewed craft end scripts.
        /// The host's own completions and every other start stay native.
        /// </summary>
        public static bool ShouldHold(bool memberSession, bool completionActive, string currentEndScript, string writtenEndScript,
            string scriptName)
        {
            if (!memberSession || !completionActive || string.IsNullOrEmpty(currentEndScript) ||
                string.IsNullOrEmpty(writtenEndScript) || string.IsNullOrEmpty(scriptName))
                return false;
            if (currentEndScript != writtenEndScript || scriptName != writtenEndScript)
                return false;
            return IsCraftEndScene(scriptName);
        }
    }
}
