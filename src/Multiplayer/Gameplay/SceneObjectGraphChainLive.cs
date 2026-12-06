using System;
using System.Collections.Generic;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The Unity glue of the body_spawn creation chain (slice s-body3b, note GG). Two halves:
    /// the host's native run (<see cref="SceneObjectGraphChainLive"/>, the same game calls as the four nodes, in their order), and
    /// the guest's hold of the four nodes (<see cref="SceneObjectGraphChainGuest"/>), which sends the unit once per object token.
    /// Nothing here creates a worker on a guest.
    /// </summary>
    internal sealed class SceneObjectGraphChainLive : ISceneObjectChainHost
    {
        /// <summary>The worker the chain creates (Flow_SpawnNewWorker's worker_id in body_spawn).</summary>
        public const string WorkerId = "worker_zombie_1";

        /// <summary>The GD point the chain spawns the worker at (Flow_FindGDPoint in body_spawn, node 221).</summary>
        public const string SpawnPointTag = "default_destroy_point";

        /// <summary>How far past the requester the drop lands, as Flow_DropItem's ToPlayer direction uses it.</summary>
        private const float DropDistance = 80f;

        public static readonly SceneObjectGraphChainLive Instance = new SceneObjectGraphChainLive();

        public bool TryRun(long objectUniqueId, ulong requester, out ZombieWorkerCreated created)
        {
            created = default(ZombieWorkerCreated);
            if (requester == 0UL || objectUniqueId <= 0L || ZombieWorkerFinishHook.Installed == null)
                return false;

            // Every read comes first. A refusal here changes nothing.
            WorldGameObject body = SceneWriteLive.FindByUniqueId(objectUniqueId);
            if (body == null || !SceneObjectGraphs.IsReviewedObject(SceneObjectGraphs.BodySpawnScene, body.obj_id))
                return false;
            GDPoint point = WorldMap.GetGDPointByGDTag(SpawnPointTag, false, true);
            WorkerDefinition data = GameBalance.me == null ? null : GameBalance.me.GetData<WorkerDefinition>(WorkerId);
            GameSave save = MainGame.me == null ? null : MainGame.me.save;
            if (point == null || data == null || save == null || save.workers == null || MainGame.me.world_root == null ||
                !TryReadRequesterPosition(requester, out Vector3 requesterAt))
                return false;
            // The chain, in the node order. From here the host's copy changes; a throw keeps the caller's reservation.
            WorldGameObject zombie = WorldMap.SpawnWGO(MainGame.me.world_root, data.worker_wgo, new Vector3?(point.pos));
            if (zombie == null)
                throw new InvalidOperationException("body_spawn chain: the worker did not spawn.");
            Item item = save.GenerateBody(1, 3, -1, -1);
            if (item == null || item.IsEmpty() || item.definition.type != ItemDefinition.ItemType.Body)
                throw new InvalidOperationException("body_spawn chain: no body for the worker.");
            Worker createdWorker = save.workers.CreateNewWorker(zombie, WorkerId, item);
            zombie.SetParam("is_disabled", 1f);
            string text = Worker.TransformWorker(Worker.WorkerState.WGO, null, zombie, Worker.WorkerState.ItemOnGround,
                out Item onGround, out WorldGameObject _);
            if (!string.IsNullOrEmpty(text) || onGround == null)
                throw new InvalidOperationException("body_spawn chain: the worker did not move to the ground: " + text);
            DropToward(body, onGround, requesterAt);

            return ZombieWorkerLiveStations.TryDescribeCreatedWorker(createdWorker, out created);
        }

        /// <summary>
        /// The drop of Flow_DropItem's ToPlayer direction, aimed at the requester's position instead of the host's own player. The
        /// drop rides the drop lane (DropResGameObject.Drop, announced by its postfix).
        /// </summary>
        private static void DropToward(WorldGameObject body, Item item, Vector3 requesterAt)
        {
            Vector2 requester = new Vector2(requesterAt.x, requesterAt.y);
            Vector2 from = new Vector2(body.transform.position.x, body.transform.position.y);
            Direction direction = (requester - from).ToDirection();
            Vector2 landing = requester - direction.ToVec() * DropDistance;
            body.DropItem(item, direction, new Vector3(landing.x, landing.y, 0f), 1f, false);
        }

        /// <summary>The requester's live position on the host: its remote character's position. False when the host has none.</summary>
        private static bool TryReadRequesterPosition(ulong requester, out Vector3 at)
        {
            at = Vector3.zero;
            WorldGameObject guest = OnlineCoopManager.Instance?.GetRemotePlayer(new CSteamID(requester));
            if (guest == null || guest.transform == null)
                return false;
            at = guest.transform.position;
            return true;
        }

        public void Announce(long objectUniqueId, ZombieWorkerCreated created)
        {
            ZombieWorkerBook book = ZombieWorkerFinishHook.Installed;
            if (book == null || created.WorkerUniqueId <= 0L || !book.TryNextNoticeSequence(out ulong sequence))
                return;
            if (!ZombieWorkerWire.TryEncodeNotice(ZombieWorkerWire.CreateOperation, objectUniqueId, created.WorkerUniqueId,
                    book.SessionEpoch, sequence, created.Placement, out byte[] record))
                return;
            ZombieWorkerNoticeFanOut.Announce(record);
        }
    }

    /// <summary>
    /// The guest's hold of the body_spawn chain (slice s-body3b). Called by the node's flow input wrapper (SceneWriteGuestLive.WrapFlowInput)
    /// for every node of the reviewed graph, on the guest's own game. A held node runs no native body: the first node sends its one write
    /// under the object token, and every chain node continues the flow out of its output. Nothing applies locally.
    /// </summary>
    internal static class SceneObjectGraphChainGuest
    {
        private static readonly HashSet<string> unitSent = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>True when the node is held, so its native body must not run. The flow has already continued out of the node.</summary>
        internal static bool TryHold(FlowNode node, Flow f)
        {
            if (node == null || node.ID < 0)
                return false;
            string graph = node.graph != null ? node.graph.name : null;
            uint index = (uint)node.ID;
            bool guestRun = SceneWriteLive.IsGuestRun();
            if (!SceneObjectGraphChainGuestRule.Holds(guestRun, graph, index))
                return false;

            if (SceneObjectGraphChainGuestRule.SendsUnit(guestRun, graph, index, UnitSentUnderLiveToken()))
                SendUnit();
            string port = SceneObjectGraphs.ChainContinuationPort(index);
            (node.GetOutputPort(port) as FlowOutput)?.Call(f);
            return true;
        }

        /// <summary>The unit write goes out once per object token: the flag is kept on the object's key.</summary>
        private static bool UnitSentUnderLiveToken()
        {
            string key = LiveObjectKey();
            return key == null || unitSent.Contains(key);
        }

        private static void SendUnit()
        {
            string key = LiveObjectKey();
            if (key == null || !SceneObjectGraphs.TryParseKey(key, out string _, out long objectId))
                return;
            // The unit is one write. A refused or dropped unit changes nothing; the flag still stops a second unit under the token.
            unitSent.Add(key);
            SceneWriteGuestLive.Write(SceneObjectGraphs.ChainUnitKind, objectId, null, (code, id) => { });
        }

        /// <summary>The one body_spawn object token this guest holds, or null when there is none or more than one.</summary>
        private static string LiveObjectKey()
        {
            string found = null;
            int count = 0;
            foreach (SceneWriteGuestToken token in SceneWriteGuestLive.TokenTable.Snapshot())
            {
                if (SceneObjectGraphs.TryParseKey(token.Scene, out string head, out long _) && SceneObjectGraphs.IsReviewedScene(head))
                {
                    found = token.Scene;
                    count++;
                }
            }

            return count == 1 ? found : null;
        }

        /// <summary>The unit of this object's token is over: its flag leaves the set (the copy ended or a new start replaced it).</summary>
        internal static void Forget(string key)
        {
            if (!string.IsNullOrEmpty(key))
                unitSent.Remove(key);
        }

        /// <summary>A session reset: every flag leaves the set.</summary>
        internal static void Clear()
        {
            unitSent.Clear();
        }
    }
}
