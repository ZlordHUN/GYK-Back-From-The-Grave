using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's hold of a creation graph started by a craft's end script (notes FI, FL, FM and its correction; decision
    /// 111). Inside an active native craft completion on a member's game, the native start of a creation graph is not run.
    /// The member applies that graph's personal part on its own player at once (Flow_PlayerEnable(true) for
    /// on_new_zombie_crafted), and sends one worker.zombie:v1 Create. The host runs the creation once, for everyone. The
    /// host's own crafts and every other script stay native.
    /// </summary>
    internal static class ZombieWorkerCreateHold
    {
        /// <summary>
        /// True when the native start is held. <paramref name="written"/> is the end script as the craft writes it (the plain
        /// name, or "g:" plus the name for a global start); <paramref name="scriptName"/> is the graph name the start names.
        /// <paramref name="station"/> is the object the start belongs to, or null for a global start.
        /// </summary>
        internal static bool TryHold(WorldGameObject station, string written, string scriptName)
        {
            if (!CraftSync.TryGetActiveNativeCraftStation(out CraftComponent active, out bool memberSession) ||
                active == null || active.wgo == null)
            {
                return false;
            }

            if (station != null && !ReferenceEquals(station, active.wgo))
                return false;

            string currentEndScript = active.current_craft == null ? null : active.current_craft.end_script;
            // Decision 113 (note FX): a tavern event craft end shares this site. The guest asks the host and runs it on a grant.
            if (SceneStartCraftEnd.ShouldHold(memberSession, true, currentEndScript, written, scriptName))
                return SceneStartSend.TryHoldCraftEnd(active.wgo, scriptName, Time.realtimeSinceStartup);
            if (!ZombieWorkerHoldPolicy.ShouldHold(memberSession, true, currentEndScript, written, scriptName))
                return false;

            if (ZombieWorkerCreationGraphs.HasPlayerEnable(scriptName))
                ApplyPlayerEnable();

            ulong nonce = ZombieWorkerSend.NewNonce();
            if (!ZombieWorkerSend.TrySend(active.wgo.unique_id, scriptName, nonce, OnAnswer, out string reason))
                CoopMod.Logger.LogWarning("[ZombieWorker] Creation of '" + scriptName + "' was not sent: " + reason);
            return true;
        }

        /// <summary>The crafter's own Flow_PlayerEnable(true): the player's control and the NPC interaction audio end.</summary>
        private static void ApplyPlayerEnable()
        {
            GS.SetPlayerEnable(true, false);
            SmartAudioEngine.me.OnEndNPCInteraction(null);
        }

        private static void OnAnswer(byte code)
        {
            if (code != ZombieWorkerWire.GrantedCode)
                CoopMod.Logger.LogWarning("[ZombieWorker] The host did not grant a creation: code " + code);
        }
    }
}
