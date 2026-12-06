using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound host side of tavern.idle-lock:v1 (note FG part 3). The graph manifest is the one the scene-write appliers
    /// read. The locks and the visitors are the host's own tavern engine and world map.
    /// </summary>
    internal sealed class TavernIdleLockHostLive : ITavernIdleLockHost
    {
        private readonly SceneWriteNodeIndex index = new SceneWriteNodeIndex(SceneWriteGameGraphLoader.Load);

        public bool TryReadNodeKind(string graph, uint nodeIndex, out string kind)
        {
            return index.TryReadNode(graph, nodeIndex, out kind, out _);
        }

        public ITavernIdleLockBook Book
        {
            get
            {
                return MainGame.game_started && MainGame.me != null && MainGame.me.save != null &&
                       MainGame.me.save.players_tavern_engine != null &&
                       MainGame.me.save.players_tavern_engine.locks != null
                    ? new EngineBook(MainGame.me.save.players_tavern_engine)
                    : null;
            }
        }

        private sealed class EngineBook : ITavernIdleLockBook
        {
            private readonly PlayersTavernEngine engine;
            private readonly List<PlayersTavernEngine.GDPointLock> locks;

            public EngineBook(PlayersTavernEngine engine)
            {
                this.engine = engine;
                locks = engine?.locks;
            }

            public bool VisitorPresent(long visitorUniqueId)
            {
                if (visitorUniqueId <= 0L || engine == null || engine.visitors_temporarily_removed ||
                    engine.visitors == null)
                    return false;

                WorldGameObject currentVisitor = WorldMap.GetWorldGameObjectByUniqueId(visitorUniqueId, false);
                if (currentVisitor == null || currentVisitor.unique_id != visitorUniqueId)
                    return false;

                foreach (WorldGameObject visitor in engine.visitors)
                    if (ReferenceEquals(visitor, currentVisitor) && visitor.unique_id == visitorUniqueId)
                        return true;
                return false;
            }

            public bool TryGetLocker(int pointNumber, out long lockerUniqueId)
            {
                foreach (PlayersTavernEngine.GDPointLock row in locks)
                {
                    if (row != null && row.num == pointNumber)
                    {
                        lockerUniqueId = row.locker_unique_id;
                        return true;
                    }
                }

                lockerUniqueId = -1L;
                return false;
            }

            public void Lock(int pointNumber, long visitorUniqueId)
            {
                foreach (PlayersTavernEngine.GDPointLock row in locks)
                {
                    if (row != null && row.locker_unique_id == visitorUniqueId)
                        row.locker_unique_id = -1L;
                }

                foreach (PlayersTavernEngine.GDPointLock row in locks)
                {
                    if (row != null && row.num == pointNumber)
                    {
                        row.locker_unique_id = visitorUniqueId;
                        return;
                    }
                }
            }
        }
    }
}
