using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound glue of graph.onbehalf:v1 (note GB). It reads the running game and runs the host's copy. The member's
    /// hold and the host's decision are in <see cref="GraphOnBehalfAuthority"/>, which the portable suites compile.
    /// </summary>
    internal static class GraphOnBehalfLive
    {
        /// <summary>True on a member's game in an online session (the host is the other side).</summary>
        internal static bool IsMemberSession()
        {
            OnlineCoopManager manager = OnlineCoopManager.Instance;
            return manager != null && manager.IsOnlineCoopEnabled && !manager.IsHost;
        }

        /// <summary>The host's live reads and its on-behalf runs, on the host's own copy.</summary>
        internal sealed class HostStations : IGraphOnBehalfHostStations
        {
            public bool TryReadObject(long objectUniqueId, string objectId, out GraphOnBehalfObjectFacts facts)
            {
                facts = null;
                WorldGameObject obj = WorldMap.GetWorldGameObjectByUniqueId(objectUniqueId, false);
                if (obj == null || obj.obj_def == null || obj.obj_id != objectId)
                    return false;
                facts = new GraphOnBehalfObjectFacts(obj.obj_def.attached_script, obj.obj_def.script_after_hp_0);
                return true;
            }

            public bool TryReadDeathWinner(long objectUniqueId, string objectId, out ulong winner)
            {
                return CombatSync.TryReadObjectDeathWinner(objectUniqueId, objectId, out winner);
            }

            public bool TryRunZeroHp(long objectUniqueId, string scriptName)
            {
                WorldGameObject obj = WorldMap.GetWorldGameObjectByUniqueId(objectUniqueId, false);
                if (obj == null)
                    return false;
                CustomFlowScript started = obj.AttachFlowScript(scriptName, null, null);
                if (started == null)
                    return false;
                ObserverReplayMarks.RegisterOnBehalf(started);
                return true;
            }

            public bool TryRunInteraction(long objectUniqueId)
            {
                WorldGameObject obj = WorldMap.GetWorldGameObjectByUniqueId(objectUniqueId, false);
                if (obj == null)
                    return false;
                obj.FireEvent(GraphOnBehalfGraphs.InteractionEvent, 0f);
                return true;
            }
        }
    }
}
