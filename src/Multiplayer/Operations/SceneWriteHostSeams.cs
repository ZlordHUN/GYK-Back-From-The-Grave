using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's loaded game graph, read by node index (scene.write:v1). <see cref="SceneWriteNodeIndex"/> reads it from the
    /// game; the tests supply a fake. The repository keeps no node bodies (StoryInventory/README.md), so the host reads them at run time.
    /// </summary>
    internal interface ISceneWriteNodeIndex
    {
        /// <summary>
        /// Reads the node at this index of the named graph: its kind and its literal arguments. False when the graph or the
        /// node is absent. The literals are the ones the graph's own node holds, in any order.
        /// </summary>
        bool TryReadNode(string graph, uint nodeIndex, out string kind, out SceneWriteLiteral[] literals);
    }

    /// <summary>The host's live reads for scene.write:v1: the scene's reach, the target and the runner's position.</summary>
    internal interface ISceneWriteHostFacts
    {
        /// <summary>The graph is in the scene's generated reach (the catalog's reachGraphs field).</summary>
        bool GraphInReach(string scene, string graph);

        /// <summary>
        /// The target object exists on the host. Its position and zone are read when it does. <paramref name="personal"/> is true
        /// for a player character's object (the host's own or a guest's): that state is personal, so no write may name it (note CS).
        /// </summary>
        bool TryReadTarget(long objectId, out float x, out float y, out string zoneId, out bool personal);

        /// <summary>The host's live view of the runner's character: its position and zone. False when there is none.</summary>
        bool TryReadRunnerPosition(ulong runner, out float x, out float y, out string zoneId);

        /// <summary>
        /// The GD point with this tag resolves on the host to exactly one point (the registry's unique tag, GDPointEventTarget).
        /// Its position is read when it does. A GD point carries no zone of its own, so its reach is its distance only.
        /// </summary>
        bool TryReadGDPoint(string gdTag, out float x, out float y);
    }

    /// <summary>
    /// The target of one write, resolved on the host. Null when the request names none. A world object is named by its shared
    /// identity (<see cref="ObjectId"/>); a GD point is named by its tag (<see cref="GDPointTag"/>), since it is not an object
    /// with a unique ID.
    /// </summary>
    internal sealed class SceneWriteTarget
    {
        public SceneWriteTarget(long objectId, float x, float y, string zoneId)
        {
            ObjectId = objectId;
            X = x;
            Y = y;
            ZoneId = zoneId;
        }

        public SceneWriteTarget(string gdPointTag, float x, float y)
        {
            GDPointTag = gdPointTag;
            X = x;
            Y = y;
        }

        public long ObjectId { get; }
        public float X { get; }
        public float Y { get; }
        public string ZoneId { get; }

        /// <summary>The GD point's tag when the write names a GD point; null for a world object.</summary>
        public string GDPointTag { get; }
    }

    /// <summary>
    /// Applies the accepted writes of one node kind to the host's state (scene.write:v1). An applier answers
    /// <see cref="SceneWriteWire.AppliedCode"/> or a refusal code. A refusal is given before any state changes, so the
    /// ledger releases the write's reservation. Each applier slice adds one, by kind.
    /// </summary>
    internal interface ISceneWriteApplier
    {
        /// <summary>The node kind this applier handles.</summary>
        string Kind { get; }

        /// <summary>
        /// The parameter names whose values the request may carry (a port fed by a connection, which the node index does not list).
        /// A literal parameter is read from the node index; a name listed here is read from the request and validated.
        /// </summary>
        string[] ComputedNames { get; }

        /// <summary>Applies the write. <paramref name="nodeLiterals"/> are the literals the host's node index gives the node.</summary>
        byte Apply(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target);
    }

    /// <summary>
    /// An applier whose write names a bounded list of objects for one firing (note d-cov5b2). The policy has checked each target
    /// (it exists, is not a player character's, is in reach and is named once) before this runs. The applier validates the whole list
    /// and changes nothing unless the whole list is accepted, so a list with one bad target is refused whole.
    /// </summary>
    internal interface ISceneWriteTargetsApplier : ISceneWriteApplier
    {
        /// <summary>Applies the write to every target of the list. <paramref name="targets"/> holds the admitted targets, in the request's order.</summary>
        byte ApplyTargets(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget[] targets);
    }

    /// <summary>
    /// An applier whose write creates an object on the host (Flow_SpawnWGO, note DE). It answers the canonical
    /// object ID it created, which the answer carries back so the guest's own object takes that ID.
    /// </summary>
    internal interface ISceneWriteSpawnApplier : ISceneWriteApplier
    {
        /// <summary>Applies the spawn. <paramref name="spawnedId"/> is the canonical ID of the created object when it returns <see cref="SceneWriteWire.AppliedCode"/>.</summary>
        byte ApplySpawn(SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, out long spawnedId);
    }

    /// <summary>The appliers by node kind. Empty by default, so every accepted write is answered NotCovered.</summary>
    internal sealed class SceneWriteApplierRegistry
    {
        private static readonly string[] NoNames = new string[0];

        private readonly Dictionary<string, ISceneWriteApplier> appliers = new Dictionary<string, ISceneWriteApplier>(StringComparer.Ordinal);

        public static SceneWriteApplierRegistry Empty => new SceneWriteApplierRegistry();

        public int Count => appliers.Count;

        /// <summary>Registers one applier for its kind. False for a missing kind or a kind that already has an applier.</summary>
        public bool TryAddApplier(ISceneWriteApplier applier)
        {
            if (applier == null || string.IsNullOrEmpty(applier.Kind) || appliers.ContainsKey(applier.Kind))
                return false;
            appliers.Add(applier.Kind, applier);
            return true;
        }

        public bool Has(string kind)
        {
            return !string.IsNullOrEmpty(kind) && appliers.ContainsKey(kind);
        }

        /// <summary>True when the kind's applier takes a list of targets (<see cref="ISceneWriteTargetsApplier"/>).</summary>
        public bool TakesTargets(string kind)
        {
            ISceneWriteApplier applier;
            return Has(kind) && appliers.TryGetValue(kind, out applier) && applier is ISceneWriteTargetsApplier;
        }

        /// <summary>The computed parameter names of the kind's applier. Empty for a kind with none.</summary>
        public string[] ComputedNamesOf(string kind)
        {
            ISceneWriteApplier applier;
            if (!Has(kind) || !appliers.TryGetValue(kind, out applier) || applier.ComputedNames == null)
                return NoNames;
            return (string[])applier.ComputedNames.Clone();
        }

        /// <summary>Runs the kind's applier. A kind with none is not covered; an applier that throws is refused.</summary>
        public byte Apply(string kind, SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target)
        {
            return Apply(kind, request, nodeLiterals, target, out bool _);
        }

        /// <summary>
        /// Runs the kind's applier. <paramref name="mayHaveChanged"/> is true when the applier threw: its state change may be
        /// partial, so the caller keeps the write reserved and never applies it again. A returned refusal changed nothing.
        /// </summary>
        public byte Apply(string kind, SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target,
            out bool mayHaveChanged)
        {
            return Apply(kind, request, nodeLiterals, target, out mayHaveChanged, out long _);
        }

        /// <summary>
        /// Runs the kind's applier on the admitted targets of one request. A list applier gets the whole list; any other applier gets the one
        /// target (or none). A list applier that throws keeps <paramref name="mayHaveChanged"/> set, as the other appliers do.
        /// </summary>
        public byte ApplyTargets(string kind, SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget[] targets,
            out bool mayHaveChanged, out long spawnedId)
        {
            mayHaveChanged = false;
            spawnedId = 0L;
            ISceneWriteApplier applier;
            if (!Has(kind) || !appliers.TryGetValue(kind, out applier))
                return SceneWriteWire.NotCoveredCode;
            if (!(applier is ISceneWriteTargetsApplier list))
                return Apply(kind, request, nodeLiterals, targets != null && targets.Length == 1 ? targets[0] : null, out mayHaveChanged, out spawnedId);
            try
            {
                return list.ApplyTargets(request, nodeLiterals, targets ?? new SceneWriteTarget[0]);
            }
            catch (Exception)
            {
                mayHaveChanged = true;
                return SceneWriteWire.ApplierRefusedCode;
            }
        }

        /// <summary>
        /// Runs the kind's applier and returns the canonical ID a spawn created (0 for any other kind, or a refusal). A spawn
        /// applier that throws keeps <paramref name="mayHaveChanged"/> set, as <see cref="Apply(string, SceneWriteRequest, SceneWriteLiteral[], SceneWriteTarget, out bool)"/> does.
        /// </summary>
        public byte Apply(string kind, SceneWriteRequest request, SceneWriteLiteral[] nodeLiterals, SceneWriteTarget target,
            out bool mayHaveChanged, out long spawnedId)
        {
            mayHaveChanged = false;
            spawnedId = 0L;
            ISceneWriteApplier applier;
            if (!Has(kind) || !appliers.TryGetValue(kind, out applier))
                return SceneWriteWire.NotCoveredCode;
            try
            {
                if (applier is ISceneWriteSpawnApplier spawner)
                {
                    byte code = spawner.ApplySpawn(request, nodeLiterals, out spawnedId);
                    if (code != SceneWriteWire.AppliedCode)
                    {
                        spawnedId = 0L;
                        return code;
                    }

                    // An applied spawn without a canonical ID has created an object the guest cannot be told about: it is kept
                    // reserved, and the write is answered as refused.
                    if (spawnedId <= 0L)
                    {
                        mayHaveChanged = true;
                        return SceneWriteWire.ApplierRefusedCode;
                    }
                    return code;
                }

                return applier.Apply(request, nodeLiterals, target);
            }
            catch (Exception)
            {
                spawnedId = 0L;
                mayHaveChanged = true;
                return SceneWriteWire.ApplierRefusedCode;
            }
        }
    }

    /// <summary>
    /// The host's live inputs for scene.write:v1. The composition reads <see cref="Current"/> for each request. Until the
    /// game installs them, <see cref="Unavailable"/> answers nothing (fail closed).
    /// </summary>
    internal sealed class SceneWriteHostSeams
    {
        public static readonly SceneWriteHostSeams Unavailable = new SceneWriteHostSeams(null, null, SceneWriteApplierRegistry.Empty);

        private static SceneWriteHostSeams installed = Unavailable;

        public SceneWriteHostSeams(ISceneWriteNodeIndex nodeIndex, ISceneWriteHostFacts facts, SceneWriteApplierRegistry appliers)
        {
            NodeIndex = nodeIndex;
            Facts = facts;
            Appliers = appliers ?? SceneWriteApplierRegistry.Empty;
        }

        public ISceneWriteNodeIndex NodeIndex { get; }
        public ISceneWriteHostFacts Facts { get; }
        public SceneWriteApplierRegistry Appliers { get; }

        public static SceneWriteHostSeams Current => installed;

        public static void Install(SceneWriteHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }

        /// <summary>
        /// The seams the game installs on the host (decision CS): a node index over the game's graph loader, the host's live
        /// facts and the applier registry the game builds (<see cref="SceneWriteFamilyAppliers"/>).
        /// </summary>
        public static SceneWriteHostSeams Build(Func<string, object> loadGraph, ISceneWriteHostFacts facts,
            SceneWriteApplierRegistry appliers)
        {
            if (facts == null)
                throw new ArgumentNullException(nameof(facts));
            return new SceneWriteHostSeams(new SceneWriteNodeIndex(loadGraph), facts, appliers ?? SceneWriteApplierRegistry.Empty);
        }

        /// <summary>
        /// Session end and host teardown: the node index forgets its graphs and the seams are uninstalled, so no write is
        /// answered until a host session installs them again. Safe to call when nothing is installed.
        /// </summary>
        public static void Release()
        {
            SceneWriteHostSeams seams = installed;
            installed = Unavailable;
            if (seams != null && seams.NodeIndex is SceneWriteNodeIndex index)
                index.Clear();
        }
    }

    /// <summary>
    /// The request form of a GD point write (Flow_DisableGDPoint). Its GDPoint port is an object, so the node index never lists it:
    /// the request names the point by its tag under <see cref="Name"/>. The host reads that tag here, before the applier runs, so the
    /// reach check is part of the policy's target checks.
    /// </summary>
    internal static class SceneWriteGDPointRequest
    {
        /// <summary>The node kind whose GD point is named by a tag.</summary>
        public const string Kind = "Flow_DisableGDPoint";

        /// <summary>The request name of the point's tag.</summary>
        public const string Name = "GDPoint";

        /// <summary>The tavern engine's GD point add (Flow_TavernEngineAddGDPoint, note d-cov5k): its point is named the same way.</summary>
        public const string TavernAddGDPointKind = "Flow_TavernEngineAddGDPoint";

        /// <summary>The GD point tag a request names for this kind, or null when it names none. Only those kinds read it.</summary>
        public static string TagOf(string kind, SceneWriteLiteral[] literals)
        {
            if (!(string.Equals(kind, Kind, StringComparison.Ordinal) ||
                  string.Equals(kind, TavernAddGDPointKind, StringComparison.Ordinal)) || literals == null)
                return null;
            foreach (SceneWriteLiteral literal in literals)
            {
                if (literal != null && literal.Name == Name)
                    return literal.Value;
            }

            return null;
        }
    }

    /// <summary>
    /// The request form of a teleport (Flow_TeleportWGOToGDPoint, note DC). The target is the object (its shared identity), and the
    /// destination point is named by its tag under <see cref="TagName"/>. The host reads that tag here, so the reach check is part of the
    /// policy's checks, as for a GD point target.
    /// </summary>
    internal static class SceneWriteTeleportRequest
    {
        /// <summary>The node kind that teleports a WGO to a GD point.</summary>
        public const string Kind = "Flow_TeleportWGOToGDPoint";

        /// <summary>The request name of the destination GD point's tag (the node's "GD Point Tag" port).</summary>
        public const string TagName = "GD Point Tag";

        /// <summary>The destination tag a request names for this kind, or null for any other kind or a request that names none.</summary>
        public static string TagOf(string kind, SceneWriteLiteral[] literals)
        {
            if (!string.Equals(kind, Kind, StringComparison.Ordinal) || literals == null)
                return null;
            foreach (SceneWriteLiteral literal in literals)
            {
                if (literal != null && literal.Name == TagName)
                    return literal.Value;
            }

            return null;
        }
    }

    /// <summary>
    /// The reach rule of the stock and idle point families (note d-cov5g1). A stock or scheduled NPC sits at an off-map point
    /// (NpcVisualSync.cs about :699-701), so one end of a move is far from the runner by design. The end in the runner's zone is
    /// checked as usual, and the other end is only checked to exist: Flow_RemoveNPCToStock checks its NPC and not the stock point,
    /// Flow_SpawnNPCFromStock checks its destination point and not the stock NPC. The idle point families check their stock object as usual.
    /// </summary>
    internal static class SceneWriteStockRequest
    {
        /// <summary>Flow_RemoveNPCToStock: an NPC moved to a GD point (its stock point by default, when the tag is empty).</summary>
        public const string RemoveNPCToStockKind = "Flow_RemoveNPCToStock";

        /// <summary>Flow_SpawnNPCFromStock: an NPC taken out of stock and placed at a GD point, after the node's own lookup.</summary>
        public const string SpawnNPCFromStockKind = "Flow_SpawnNPCFromStock";

        /// <summary>The request name of a GD point's tag for the two NPC placements (the node's "GD Point Tag" port).</summary>
        public const string GDPointName = "GD Point Tag";

        /// <summary>The GD point the native node moves to when its tag is empty (Flow_RemoveNPCToStock's default).</summary>
        public const string DefaultDestroyPointTag = "default_destroy_point";

        /// <summary>True for the two NPC placement kinds.</summary>
        public static bool IsPlacementKind(string kind)
        {
            return string.Equals(kind, RemoveNPCToStockKind, StringComparison.Ordinal) ||
                string.Equals(kind, SpawnNPCFromStockKind, StringComparison.Ordinal);
        }

        /// <summary>
        /// The GD point tag a placement names: the request's tag, or the default stock point when the request's tag is empty for
        /// Flow_RemoveNPCToStock (the node's own default). Null when the request names none.
        /// </summary>
        public static string PlacementTag(string kind, string requestedTag)
        {
            if (requestedTag == null)
                return null;
            if (string.Equals(kind, RemoveNPCToStockKind, StringComparison.Ordinal) && requestedTag.Length == 0)
                return DefaultDestroyPointTag;
            return requestedTag;
        }

        /// <summary>The GD point a placement names, from the request's literals (the node's own default applied), or null when none is named.</summary>
        public static string DestinationTagOf(string kind, SceneWriteLiteral[] literals)
        {
            if (!IsPlacementKind(kind) || literals == null)
                return null;
            foreach (SceneWriteLiteral literal in literals)
            {
                if (literal != null && literal.Name == GDPointName)
                    return PlacementTag(kind, literal.Value);
            }

            return null;
        }

        /// <summary>True when the target object is not reach-checked: a spawn's NPC is taken from stock, wherever stock is.</summary>
        public static bool WaivesTargetReach(string kind)
        {
            return string.Equals(kind, SpawnNPCFromStockKind, StringComparison.Ordinal);
        }

        /// <summary>True when the destination point is not reach-checked: a removal's stock point is off the map.</summary>
        public static bool WaivesDestinationReach(string kind)
        {
            return string.Equals(kind, RemoveNPCToStockKind, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The point a spawn names by its coordinates (Flow_SpawnWGO, note DE). The node's "Point" port is an object,
    /// so the request sends the point's position as computed values. A coordinate that cannot be read is NaN, which is out of
    /// reach, so the policy refuses the spawn before the applier runs.
    /// </summary>
    internal static class SceneWriteSpawnPoint
    {
        /// <summary>The node kind whose object is created at a point (Flow_SpawnWGO, GS.Spawn at the node's point).</summary>
        public const string Kind = "Flow_SpawnWGO";

        /// <summary>The request names of the point's coordinates (the node's "Point" port is an object, so its position is sent).</summary>
        public const string XName = "Point x";
        public const string YName = "Point y";

        /// <summary>
        /// True for a spawn kind: Flow_SpawnWGO, or a refugee spawn (note d-cov5k). The point is read only for those kinds.
        /// </summary>
        public static bool IsSpawnKind(string kind)
        {
            return string.Equals(kind, Kind, StringComparison.Ordinal) ||
                string.Equals(kind, RefugeeKind, StringComparison.Ordinal) ||
                string.Equals(kind, RefugeeFromCraftKind, StringComparison.Ordinal);
        }

        /// <summary>The refugee spawn kinds (Refugees.Flow_SpawnNextRefugee and its craft variant): the point is the spawn point (note d-cov5k).</summary>
        public const string RefugeeKind = "Refugees.Flow_SpawnNextRefugee";

        /// <summary>The craft variant of the refugee spawn.</summary>
        public const string RefugeeFromCraftKind = "Refugees.Flow_SpawnNextRefugeeFromCraft";

        /// <summary>
        /// The spawn point of a spawn request's X and Y. False, with no point, for any other kind. A value the node index lists is the
        /// node's own, and a computed value is the request's (the node's value wins, as the appliers read it).
        /// </summary>
        public static bool TryRead(string kind, SceneWriteLiteral[] requestLiterals, SceneWriteLiteral[] nodeLiterals,
            out float x, out float y)
        {
            x = float.NaN;
            y = float.NaN;
            if (!IsSpawnKind(kind))
                return false;
            x = ReadCoordinate(XName, requestLiterals, nodeLiterals);
            y = ReadCoordinate(YName, requestLiterals, nodeLiterals);
            return true;
        }

        private static float ReadCoordinate(string name, SceneWriteLiteral[] requestLiterals, SceneWriteLiteral[] nodeLiterals)
        {
            string text = LiteralValue(nodeLiterals, name) ?? LiteralValue(requestLiterals, name);
            if (text == null ||
                !float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value))
                return float.NaN;
            return value;
        }

        private static string LiteralValue(SceneWriteLiteral[] literals, string name)
        {
            if (literals == null)
                return null;
            foreach (SceneWriteLiteral literal in literals)
            {
                if (literal != null && literal.Name == name)
                    return literal.Value;
            }

            return null;
        }
    }

    /// <summary>The reach rule for a write's target (decision 87), read from the same constant as the story walks.</summary>
    internal static class SceneWriteReach
    {
        /// <summary>
        /// The walk reach cap of NpcStoryWalkRules (src/Multiplayer/World/NpcStoryWalks.cs, MaxPositionWalkDistance = 96f * 64f).
        /// A source pin in the host command tests keeps the two equal.
        /// </summary>
        internal const float MaxTargetDistance = 96f * 64f;

        /// <summary>
        /// True when the target is in the runner's zone and within the cap, measured in 2D as NpcStoryWalkRules.IsWithinReach
        /// measures it. Non-finite coordinates are out of reach.
        /// </summary>
        public static bool IsWithinTargetReach(float runnerX, float runnerY, string runnerZone, float targetX, float targetY,
            string targetZone)
        {
            if (string.IsNullOrEmpty(runnerZone) || !string.Equals(runnerZone, targetZone, StringComparison.Ordinal))
                return false;
            if (!IsFinite(runnerX) || !IsFinite(runnerY) || !IsFinite(targetX) || !IsFinite(targetY))
                return false;
            float dx = targetX - runnerX;
            float dy = targetY - runnerY;
            return dx * dx + dy * dy <= MaxTargetDistance * MaxTargetDistance;
        }

        /// <summary>
        /// True when the GD point is within the cap of the runner, measured in 2D as <see cref="IsWithinTargetReach"/> measures it,
        /// with no zone test (a GD point has no zone of its own). Non-finite coordinates are out of reach.
        /// </summary>
        public static bool IsWithinPointReach(float runnerX, float runnerY, float pointX, float pointY)
        {
            if (!IsFinite(runnerX) || !IsFinite(runnerY) || !IsFinite(pointX) || !IsFinite(pointY))
                return false;
            float dx = pointX - runnerX;
            float dy = pointY - runnerY;
            return dx * dx + dy * dy <= MaxTargetDistance * MaxTargetDistance;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
