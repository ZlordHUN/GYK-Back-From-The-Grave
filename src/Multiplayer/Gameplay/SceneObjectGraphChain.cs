using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's native run of body_spawn's creation chain (decision 116, note GG, slice s-body3b). The chain is Flow_SpawnNewWorker
    /// (worker_zombie_1 at the default destroy point), Flow_SetWGOParam (is_disabled on the new worker), Flow_TransformedGetWorker
    /// (FromWGOToOnGround) and its Flow_DropItem toward the requesting player. A guest holds the four nodes as one unit and sends one
    /// write of the first node; the host runs the unit once per object token through <see cref="SceneObjectGraphChainApplier"/>.
    /// The Unity glue lives in <see cref="SceneObjectGraphChainLive"/>; this file is the pure part and the applier.
    /// </summary>
    internal interface ISceneObjectChainHost
    {
        /// <summary>
        /// Runs the chain once on the host's copy for this object, dropping toward the requester's position. True when the run
        /// changed the host's copy. False, with nothing changed, when the run was refused before any change. A run that throws
        /// after its first change is kept reserved by the caller (its change may be partial).
        /// </summary>
        bool TryRun(long objectUniqueId, ulong requester, out ZombieWorkerCreated created);

        /// <summary>Sends the creation notice (zombie notice v2, operation create) once for a run that created a worker.</summary>
        void Announce(long objectUniqueId, ZombieWorkerCreated created);
    }

    /// <summary>
    /// The applier of the chain's unit write (kind <see cref="SceneObjectGraphs.ChainUnitKind"/>, node 53 of body_spawn). It accepts a
    /// write only under a body_spawn object token that names the object, on the reviewed node. The write carries no values: the host
    /// takes the chain's values from its own copy, so a guest cannot pick the item, the worker or the point. It runs the chain once and
    /// sends the creation notice once. The write handler keeps the token's one write per node and firing, so a resend never runs it again.
    /// </summary>
    internal sealed class SceneObjectGraphChainApplier : ISceneWriteApplier
    {
        private readonly ISceneObjectChainHost host;
        // The runs this host has made, by token and object. A resend of an applied unit is answered from here: it runs nothing again.
        private readonly HashSet<string> ran = new HashSet<string>(StringComparer.Ordinal);

        public SceneObjectGraphChainApplier(ISceneObjectChainHost host)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public string Kind => SceneObjectGraphs.ChainUnitKind;

        public string[] ComputedNames => new string[0];

        public byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            if (request == null || !SceneObjectGraphs.TryParseKey(request.Scene, out string head, out long keyedObjectId) ||
                !SceneObjectGraphs.IsReviewedScene(head) || request.SenderSteamId == 0UL)
                return SceneWriteWire.ApplierRefusedCode;
            if (!SceneObjectGraphs.NodeReviewed(request.Graph, request.NodeIndex, request.Kind) ||
                request.NodeIndex != SceneObjectGraphs.ChainUnitNode || !string.Equals(request.Kind, Kind, StringComparison.Ordinal))
                return SceneWriteWire.ApplierRefusedCode;
            if (target == null || target.ObjectId != keyedObjectId)
                return SceneWriteWire.ApplierRefusedCode;

            string runKey = Convert.ToBase64String(request.Token ?? new byte[0]) + "|" + request.Scene;
            if (ran.Contains(runKey))
                return SceneWriteWire.AppliedCode;

            // Refused before any change: nothing ran, so the caller releases the reservation.
            if (!host.TryRun(keyedObjectId, request.SenderSteamId, out ZombieWorkerCreated created))
                return SceneWriteWire.ApplierRefusedCode;
            ran.Add(runKey);
            if (created.WorkerUniqueId > 0L)
                host.Announce(keyedObjectId, created);
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>Registers the chain's applier in the registry. False when the registry refuses it (the caller fails closed).</summary>
        public static bool Register(SceneWriteApplierRegistry registry, ISceneObjectChainHost host)
        {
            return registry != null && host != null && registry.TryAddApplier(new SceneObjectGraphChainApplier(host));
        }
    }

    /// <summary>
    /// The guest's rule for the chain's four nodes (slice s-body3b). On a guest's game they never run their native bodies: the first
    /// node sends the unit once per object token, and the others only continue the flow. The host's own game and every other graph are
    /// untouched.
    /// </summary>
    internal static class SceneObjectGraphChainGuestRule
    {
        /// <summary>True when the guest holds this node: a guest's game runs it and the node is one of the chain's four.</summary>
        public static bool Holds(bool guestRun, string graph, uint nodeIndex)
        {
            return guestRun && SceneObjectGraphs.IsChainNode(graph, nodeIndex);
        }

        /// <summary>True when this held node sends the unit: the chain's first node, and no unit was sent under this token yet.</summary>
        public static bool SendsUnit(bool guestRun, string graph, uint nodeIndex, bool unitAlreadySent)
        {
            return Holds(guestRun, graph, nodeIndex) && nodeIndex == SceneObjectGraphs.ChainUnitNode && !unitAlreadySent;
        }
    }
}
