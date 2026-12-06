using System;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The reviewed object graphs a guest runs under a host-minted token (decision 116, note GG, slice s-body3a). The only
    /// graph is body_spawn: a dialogue on one object (body_spawn_o) whose shared writes are the object's own replacement
    /// (Flow_ChangeWGO) and one parameter write (Flow_SetWGOParam outside the creation chain). Its creation chain
    /// (Flow_SpawnNewWorker, the is_disabled write of the new worker, Flow_TransformedGetWorker and its Flow_DropItem) stays
    /// native on the guest, and its drops stay on the drop lane (note GF). The token is keyed by the object: the scene
    /// identity of its writes is the reviewed scene and the object's unique ID, joined by a colon.
    /// </summary>
    internal static class SceneObjectGraphs
    {
        /// <summary>The reviewed scene (its start request names it). It is not a catalog scene.</summary>
        public const string BodySpawnScene = "body_spawn";

        /// <summary>The one object the reviewed scene runs on (its object ID, WorldGameObject.obj_id).</summary>
        public const string BodySpawnObjectId = "body_spawn_o";

        /// <summary>The flow graph of the reviewed scene (its node index is read from this graph).</summary>
        public const string BodySpawnGraph = "body_spawn";

        /// <summary>Flow_ChangeWGO: the object is replaced with the object its obj_id port names.</summary>
        public const string ChangeWGOKind = "Flow_ChangeWGO";

        /// <summary>Flow_SetWGOParam: one parameter of an object is set.</summary>
        public const string SetWGOParamKind = "Flow_SetWGOParam";

        /// <summary>
        /// The node indexes of the creation chain of body_spawn: Flow_SpawnNewWorker, Flow_SetWGOParam (is_disabled on the new
        /// worker), Flow_TransformedGetWorker and its Flow_DropItem (slice s-body3b, note GG). On a guest the chain is one held unit:
        /// its first node (<see cref="ChainUnitNode"/>) sends the one write, and the other three apply nothing and only continue the flow.
        /// </summary>
        public static readonly uint[] CreationChainNodes = { 53, 64, 66, 86 };

        /// <summary>The chain's first node, Flow_SpawnNewWorker. Its one write is the chain unit (<see cref="ChainUnitKind"/>).</summary>
        public const uint ChainUnitNode = 53;

        /// <summary>The kind of the chain's unit write: the node kind of its first node. The host runs the whole chain for it.</summary>
        public const string ChainUnitKind = "Flow_SpawnNewWorker";

        /// <summary>
        /// The longest a minted object token lives when its guest's end never arrives (the backstop, slice s-body3b). The scene
        /// tokens have no clock of their own: they end with their copy and are capped by count (256 writes per token, 16 tokens per
        /// guest). A dialogue waits on a player, so the bound is the zombie open creation's wait (10 minutes), long enough for a
        /// dialogue and short enough that a lost end cannot hold an object for the whole session.
        /// </summary>
        public const float BackstopSeconds = 600f;

        /// <summary>The key of one object's token: the reviewed scene, a colon and the object's unique ID.</summary>
        public static string KeyOf(string scene, long objectUniqueId)
        {
            return scene + ":" + objectUniqueId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>True for a reviewed scene name (the scene a start request names, and the head of a token key).</summary>
        public static bool IsReviewedScene(string scene)
        {
            return string.Equals(scene, BodySpawnScene, StringComparison.Ordinal);
        }

        /// <summary>True when the scene is a reviewed object-graph start for this object (the object is body_spawn_o).</summary>
        public static bool IsReviewedObject(string scene, string objectId)
        {
            return IsReviewedScene(scene) && string.Equals(objectId, BodySpawnObjectId, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when the flow script a guest's object starts is a reviewed object-graph start on that object: the script is the
        /// reviewed scene and the object is body_spawn_o.
        /// </summary>
        public static bool IsStart(string scriptName, string objectId)
        {
            return IsReviewedObject(scriptName, objectId);
        }

        /// <summary>
        /// Splits a token key into its reviewed scene and object. False for any other scene, a key with no colon, or a unique
        /// ID that is not positive. A plain scene name is never a key.
        /// </summary>
        public static bool TryParseKey(string key, out string scene, out long objectUniqueId)
        {
            scene = null;
            objectUniqueId = 0L;
            if (string.IsNullOrEmpty(key))
                return false;
            int colon = key.IndexOf(':');
            if (colon <= 0 || colon == key.Length - 1)
                return false;
            string head = key.Substring(0, colon);
            if (!IsReviewedScene(head) ||
                !long.TryParse(key.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long id) ||
                id <= 0L || KeyOf(head, id) != key)
                return false;
            scene = head;
            objectUniqueId = id;
            return true;
        }

        /// <summary>True when the scene identity (a token key) belongs to a reviewed object graph.</summary>
        public static bool IsObjectKey(string key)
        {
            return TryParseKey(key, out string _, out long _);
        }

        /// <summary>True when the graph is in the reviewed scene's reach: its one reviewed graph.</summary>
        public static bool GraphInReach(string scene, string graph)
        {
            return IsReviewedScene(scene) && string.Equals(graph, BodySpawnGraph, StringComparison.Ordinal);
        }

        /// <summary>
        /// True when a write of this node may travel under an object's token: the graph is the reviewed one, the kind is one of the
        /// two reviewed kinds, and the node is not in the creation chain. Every other node keeps its native path (no send, no hold).
        /// </summary>
        public static bool NodeReviewed(string graph, uint nodeIndex, string kind)
        {
            if (!string.Equals(graph, BodySpawnGraph, StringComparison.Ordinal))
                return false;
            if (string.Equals(kind, ChangeWGOKind, StringComparison.Ordinal))
                return true;
            if (nodeIndex == ChainUnitNode && string.Equals(kind, ChainUnitKind, StringComparison.Ordinal))
                return true;
            if (!string.Equals(kind, SetWGOParamKind, StringComparison.Ordinal))
                return false;
            return Array.IndexOf(CreationChainNodes, nodeIndex) < 0;
        }

        /// <summary>True when the node is one of the creation chain's four nodes of the reviewed graph (a guest holds it).</summary>
        public static bool IsChainNode(string graph, uint nodeIndex)
        {
            return string.Equals(graph, BodySpawnGraph, StringComparison.Ordinal) && Array.IndexOf(CreationChainNodes, nodeIndex) >= 0;
        }

        /// <summary>
        /// The output port the flow continues from a held chain node: Flow_TransformedGetWorker continues on its Success output,
        /// every other node on Out. Null for a node that is not in the chain.
        /// </summary>
        public static string ChainContinuationPort(uint nodeIndex)
        {
            if (nodeIndex == 66U)
                return "Success";
            return Array.IndexOf(CreationChainNodes, nodeIndex) >= 0 ? "Out" : null;
        }
    }

    /// <summary>The host's live facts for one object-graph start (scene.start:v1, kind <see cref="SceneStartWire.ObjectGraphKind"/>).</summary>
    internal sealed class SceneObjectGraphStartFacts
    {
        /// <summary>The sender is an admitted member of this session (checked before this policy runs).</summary>
        public bool SenderAdmitted;
        /// <summary>The request names the host's current session generation.</summary>
        public bool SessionCurrent;
        /// <summary>The request names a reviewed scene.</summary>
        public bool SceneReviewed;
        /// <summary>The object exists on the host by its unique ID.</summary>
        public bool ObjectFound;
        /// <summary>The object is still body_spawn_o (a replaced object is refused: it changed).</summary>
        public bool ObjectIdReviewed;
        /// <summary>The reported spot matches the host's live view of the sender's character (the anti-spoof check).</summary>
        public bool GuestAtLivePosition;
        /// <summary>The object is in the guest's zone and within reach (decision 87).</summary>
        public bool ObjectInReach;
        /// <summary>No live or staged token exists for this object.</summary>
        public bool TokenFree;
    }

    /// <summary>
    /// The host's decision for an object-graph start (decisions 87, 90 and 116, note GG). Checks run in this order and the first
    /// failure answers: the sender and the session (no answer for an unadmitted sender, stale otherwise), the reviewed scene and
    /// the object (its existence, its ID, the spot), then the token (one per object per run). A refusal changes nothing.
    /// </summary>
    internal static class SceneObjectGraphStartPolicy
    {
        /// <summary>Returns the answer code, or null when no answer is sent (an unadmitted sender).</summary>
        public static byte? Decide(SceneObjectGraphStartFacts facts)
        {
            if (facts == null || !facts.SenderAdmitted)
                return null;
            if (!facts.SessionCurrent)
                return SceneStartWire.StaleCode;
            if (!facts.SceneReviewed || !facts.ObjectFound || !facts.ObjectIdReviewed || !facts.GuestAtLivePosition ||
                !facts.ObjectInReach)
                return SceneStartWire.NotInScopeCode;
            if (!facts.TokenFree)
                return SceneStartWire.UnderWayCode;
            return SceneStartWire.AcceptedCode;
        }
    }
}
