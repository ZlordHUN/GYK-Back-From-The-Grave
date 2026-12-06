using System;
using System.Reflection;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Product only. The active flag a Flow placement sends.
    ///
    /// The game switches an object off while its chunk is out of view
    /// (ChunkedGameObject), and a teleport keeps the old chunk's state until the
    /// next visibility pass. A story NPC moved from its far stock point therefore
    /// read as switched off at the moment of the move, and the other players'
    /// games switched it off where their own chunk system had it in view, so it
    /// never came back there: Barney never saw the cultist reach the cellar gate
    /// (live 12-06). Only an object the game itself keeps off in view (a story
    /// hide) is sent as off; one that is off only because its chunk is out of
    /// view is sent as on, as the game's own stock spawn does.
    /// </summary>
    internal static class FlowPlacementActivity
    {
        private static readonly FieldInfo ShownByChunkField =
            AccessTools.Field(typeof(ChunkedGameObject), "_obj_really_visible");

        internal static bool ActiveForPlacement(WorldGameObject wgo)
        {
            if (wgo == null)
                return false;
            if (wgo.gameObject.activeSelf)
                return true;
            try
            {
                ChunkedGameObject chunk = wgo.GetComponent<ChunkedGameObject>();
                if (chunk == null || ShownByChunkField == null || !chunk.can_go_inactive)
                    return false;
                return !(bool)ShownByChunkField.GetValue(chunk);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
