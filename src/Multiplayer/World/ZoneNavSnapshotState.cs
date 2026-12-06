using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Detached capture and target preflight for the existing zone/navigation
    /// projection. No setters, scene scans, achievements, or native lookups run
    /// here. A plan is not an applied receipt for callback-capable SetActive work.
    /// </summary>
    internal sealed class ZoneNavSnapshotState
    {
        private const ulong FnvOffset64 = 14695981039346656037UL;
        private const ulong FnvPrime64 = 1099511628211UL;
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo ItemParamsField = typeof(Item).GetField("_params", PrivateInstance);
        private static readonly FieldInfo ParamTypesField = typeof(GameRes).GetField("_res_type", PrivateInstance);
        private static readonly FieldInfo ParamValuesField = typeof(GameRes).GetField("_res_v", PrivateInstance);

        private readonly MainGame game;
        private readonly WorldGameObject player;
        private readonly object map, root, logics;
        private readonly List<GDPoint> points;
        private readonly GDPoint[] pointItems;
        private readonly GameObject[] gameObjects;
        private readonly string[] tags, names, zones;
        private readonly bool[] enabled;
        private readonly WorldZoneSnapshotState worldZones;
        private readonly GameRes parameters;
        private readonly List<string> parameterTypes;
        private readonly List<float> parameterValues;
        private readonly bool hasLock, hasLockParam;
        private readonly float rawLock, rawLockParam;

        public ZoneNavSnapshot Snapshot { get; }
        public GameSave Save { get; }
        public List<string> Zones { get; }
        public Item PlayerData { get; }

        private ZoneNavSnapshotState(uint sequence)
        {
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage is unavailable.");
            if (ItemParamsField == null || ParamTypesField == null || ParamValuesField == null)
                throw new InvalidOperationException("Native navigation parameter fields are unavailable.");
            game = MainGame.me;
            Save = game?.save;
            player = game?.player;
            PlayerData = player?.data;
            map = Save?.map;
            logics = Save?.game_logics;
            root = game?.world_root;
            Zones = Save?.known_world_zones;
            points = WorldMap.gd_points;
            if (!Alive(game) || Save == null || !Alive(player) || PlayerData == null ||
                !Alive(map) || !Alive(logics) || !Alive(root) || Zones == null || points == null)
                throw new InvalidOperationException("Native navigation owners or collections are incomplete.");
            if (Zones.Count > ZoneNavSnapshotCodec.MaxZones || points.Count > ZoneNavSnapshotCodec.MaxGDPoints)
                throw new InvalidOperationException($"Native navigation collection bounds exceeded " +
                    $"(zones={Zones.Count}/{ZoneNavSnapshotCodec.MaxZones}, points={points.Count}/{ZoneNavSnapshotCodec.MaxGDPoints}).");
            if (!WorldZoneSnapshotState.TryCapture(game.world_root, out worldZones))
                throw new InvalidOperationException("Native WorldZone collider layout is incomplete, changed or exceeds supported bounds.");

            parameters = ItemParamsField.GetValue(PlayerData) as GameRes;
            if (parameters == null) throw new InvalidOperationException("Native player parameters are absent.");
            parameterTypes = ParamTypesField.GetValue(parameters) as List<string>;
            parameterValues = ParamValuesField.GetValue(parameters) as List<float>;
            if (!TryReadLocks(out hasLock, out rawLock, out hasLockParam, out rawLockParam) ||
                (double)rawLockParam < int.MinValue || (double)rawLockParam > int.MaxValue)
                throw new InvalidOperationException("Native navigation parameters are incomplete or invalid.");

            zones = Zones.ToArray();
            pointItems = points.ToArray();
            gameObjects = new GameObject[pointItems.Length];
            tags = new string[pointItems.Length];
            names = new string[pointItems.Length];
            enabled = new bool[pointItems.Length];
            var capturedPoints = new List<ZoneNavPointSnapshot>(pointItems.Length);
            for (int i = 0; i < pointItems.Length; i++)
            {
                GDPoint point = pointItems[i];
                // Native subscene import appends without deduplicating. Preserve
                // repeated references ordinally; preparation rejects conflicting writes.
                if (!Alive(point))
                    throw new InvalidOperationException("Native navigation point is absent.");
                gameObjects[i] = point.gameObject;
                tags[i] = point.gd_tag;
                names[i] = point.name;
                if (!Alive(gameObjects[i]) || tags[i] == null || names[i] == null)
                    throw new InvalidOperationException("Native navigation point identity is incomplete.");
                enabled[i] = gameObjects[i].activeSelf;
                capturedPoints.Add(new ZoneNavPointSnapshot(tags[i], enabled[i]));
            }
            if (!ZoneNavSnapshotCodec.TryCreate(sequence, zones, ComputeLayoutHash(tags, names), capturedPoints,
                    rawLock > 0.5f, (int)rawLockParam, worldZones.Snapshot, out var snapshot))
                throw new InvalidOperationException("Native navigation state does not fit the complete snapshot grammar.");
            Snapshot = snapshot;
        }

        public static bool TryCapture(uint sequence, out ZoneNavSnapshotState state) =>
            TryCapture(sequence, out state, out _);

        public static bool TryCapture(uint sequence, out ZoneNavSnapshotState state, out string failure)
        {
            state = null;
            failure = null;
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage())
            {
                failure = "ZoneNav wire-record coverage is unavailable.";
                return false;
            }
            if (!MainGame.game_started)
            {
                failure = "The native game has not started.";
                return false;
            }
            try
            {
                var candidate = new ZoneNavSnapshotState(sequence);
                if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || !candidate.IsStillCurrent() ||
                    !ZoneNavSnapshotCodec.EnsureWireFieldCoverage())
                {
                    failure = "Native navigation state changed during capture.";
                    return false;
                }
                state = candidate;
                return true;
            }
            catch (Exception ex) { failure = ex.Message; return false; }
        }

        /// <summary>
        /// Exact native owners and point identities, excluding evolving zone,
        /// activation and lock values. Same-list SetParam additions are allowed.
        /// </summary>
        public bool IsLifetimeCurrent()
        {
            try
            {
                if (!MainGame.game_started || !Alive(game) || !Alive(player) ||
                    !Alive(map) || !Alive(root) || !Alive(logics) ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, Save) ||
                    !ReferenceEquals(game.player, player) || !ReferenceEquals(player.data, PlayerData) ||
                    !ReferenceEquals(Save.map, map) || !ReferenceEquals(Save.game_logics, logics) ||
                    !ReferenceEquals(game.world_root, root) || !ReferenceEquals(Save.known_world_zones, Zones) ||
                    !ReferenceEquals(WorldMap.gd_points, points) || points.Count != pointItems.Length ||
                    !ReferenceEquals(ItemParamsField.GetValue(PlayerData), parameters) ||
                    !ReferenceEquals(ParamTypesField.GetValue(parameters), parameterTypes) ||
                    !ReferenceEquals(ParamValuesField.GetValue(parameters), parameterValues) ||
                    parameterTypes == null || parameterValues == null || parameterTypes.Count != parameterValues.Count ||
                    !worldZones.IsLifetimeCurrent())
                    return false;
                for (int i = 0; i < pointItems.Length; i++)
                {
                    GDPoint point = pointItems[i];
                    if (!Alive(point) || !Alive(gameObjects[i]) || !ReferenceEquals(points[i], point) ||
                        !ReferenceEquals(point.gameObject, gameObjects[i]) ||
                        !Same(point.gd_tag, tags[i]) || !Same(point.name, names[i])) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Passive exact-value proof used before the first native write.</summary>
        public bool IsStillCurrent()
        {
            try
            {
                if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || !IsLifetimeCurrent() ||
                    !worldZones.IsStillCurrent() || Zones.Count != zones.Length) return false;
                for (int i = 0; i < zones.Length; i++) if (!Same(Zones[i], zones[i])) return false;
                for (int i = 0; i < pointItems.Length; i++) if (gameObjects[i].activeSelf != enabled[i]) return false;
                return TryReadLocks(out var currentHasLock, out var currentLock,
                           out var currentHasParam, out var currentParam) &&
                    currentHasLock == hasLock && currentHasParam == hasLockParam &&
                    SameFloat(currentLock, rawLock) && SameFloat(currentParam, rawLockParam) &&
                    ZoneNavSnapshotCodec.EnsureWireFieldCoverage();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Resolve every advertised point before any application. Indexed mode
        /// requires the legacy name/tag layout and exact advertised tag order.
        /// Fallback accepts only unique nonempty tags; it never chooses a local
        /// scene branch through IsDisabled or a first-match hierarchy lookup.
        /// </summary>
        public bool TryPrepare(ZoneNavSnapshot incoming, out ZoneNavSnapshotPlan plan)
        {
            plan = null;
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || incoming == null ||
                (double)(float)incoming.TeleportLockParam != (double)incoming.TeleportLockParam ||
                !IsStillCurrent()) return false;
            try
            {
                var merged = new List<string>(zones);
                var seenZones = new HashSet<string>(zones, StringComparer.Ordinal);
                foreach (string zone in incoming.KnownZones)
                {
                    if (seenZones.Add(zone)) merged.Add(zone);
                    if (merged.Count > ZoneNavSnapshotCodec.MaxZones) return false;
                }

                bool indexed = incoming.Points.Count == pointItems.Length && incoming.LayoutHash == Snapshot.LayoutHash;
                if (indexed)
                    for (int i = 0; i < pointItems.Length; i++)
                        if (!Same(incoming.Points[i].Tag, tags[i])) return false;

                var targets = new List<ZoneNavPointTarget>(incoming.Points.Count);
                var gameObjectWrites = new Dictionary<GameObject, bool>(ReferenceComparer<GameObject>.Instance);
                var incomingTags = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < incoming.Points.Count; i++)
                {
                    ZoneNavPointSnapshot point = incoming.Points[i];
                    int targetIndex = i;
                    if (!indexed)
                    {
                        if (string.IsNullOrEmpty(point.Tag) || !incomingTags.Add(point.Tag)) return false;
                        targetIndex = -1;
                        for (int j = 0; j < tags.Length; j++)
                        {
                            if (!Same(tags[j], point.Tag)) continue;
                            if (targetIndex != -1) return false;
                            targetIndex = j;
                        }
                        if (targetIndex == -1) return false;
                    }
                    GameObject targetObject = gameObjects[targetIndex];
                    if (gameObjectWrites.TryGetValue(targetObject, out bool previousEnabled))
                    {
                        if (previousEnabled != point.Enabled) return false;
                    }
                    else gameObjectWrites.Add(targetObject, point.Enabled);
                    targets.Add(new ZoneNavPointTarget(pointItems[targetIndex], targetObject, point.Enabled));
                }
                if (!worldZones.TryPrepare(incoming.WorldZones, out var worldProjection) || !IsStillCurrent() ||
                    !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return false;
                plan = new ZoneNavSnapshotPlan(this, merged, targets, indexed, worldProjection);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// A targeted receipt needs the complete indexed point projection and a
        /// host-equal zone union. Never delete retained discoveries or certify a
        /// tag fallback that leaves unadvertised local points outside the offer.
        /// Admission ignores zone ordering; publication preserves offered order.
        /// </summary>
        public bool TryPrepareReceiverBaseline(ZoneNavSnapshot incoming, out ZoneNavSnapshotPlan plan)
        {
            plan = null;
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || !TryPrepare(incoming, out var merged) || !merged.UsedIndexedLayout ||
                !new HashSet<string>(merged.KnownZones, StringComparer.Ordinal).SetEquals(incoming.KnownZones)) return false;
            var candidate = new ZoneNavSnapshotPlan(this, incoming.KnownZones, merged.Points, true, merged.WorldZones);
            if (!IsStillCurrent() || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return false;
            plan = candidate;
            return true;
        }

        /// <summary>
        /// Prepare a bounded, passive staged proof for this exact native plan.
        /// Capacity allocation finishes here, before any shared value publication.
        /// Player control parameters remain outside the projected shared facts.
        /// </summary>
        public bool TryPrepareProjection(ZoneNavSnapshotPlan plan, out ZoneNavSnapshotProjection projection)
        {
            projection = null;
            if (!ZoneNavSnapshotCodec.EnsureWireFieldCoverage() || plan == null || !ReferenceEquals(plan.Owner, this) || !IsStillCurrent()) return false;
            try
            {
                var candidate = new ZoneNavSnapshotProjection(this, plan, zones, gameObjects, enabled);
                if (Zones.Capacity < plan.KnownZones.Count) Zones.Capacity = plan.KnownZones.Count;
                if (!IsStillCurrent() || !candidate.IsComplete() || !ZoneNavSnapshotCodec.EnsureWireFieldCoverage()) return false;
                projection = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        private bool TryReadLocks(out bool foundLock, out float lockValue, out bool foundParam, out float paramValue)
        {
            foundLock = foundParam = false;
            lockValue = paramValue = 0f;
            if (parameterTypes == null || parameterValues == null || parameterTypes.Count != parameterValues.Count) return false;
            for (int i = 0; i < parameterTypes.Count; i++)
            {
                if (Same(parameterTypes[i], "lock_tp"))
                {
                    if (foundLock) return false;
                    foundLock = true;
                    lockValue = parameterValues[i];
                }
                else if (Same(parameterTypes[i], "lock_tp_param"))
                {
                    if (foundParam) return false;
                    foundParam = true;
                    paramValue = parameterValues[i];
                }
            }
            return !float.IsNaN(lockValue) && !float.IsInfinity(lockValue) &&
                !float.IsNaN(paramValue) && !float.IsInfinity(paramValue);
        }

        private static ulong ComputeLayoutHash(string[] pointTags, string[] pointNames)
        {
            ulong hash = FnvOffset64;
            HashInt32(ref hash, pointTags.Length);
            for (int i = 0; i < pointTags.Length; i++)
            {
                HashString(ref hash, pointTags[i]);
                HashString(ref hash, pointNames[i]);
            }
            return hash;
        }

        private static void HashString(ref ulong hash, string value)
        {
            HashInt32(ref hash, value.Length);
            foreach (char c in value)
            {
                HashByte(ref hash, (byte)c);
                HashByte(ref hash, (byte)(c >> 8));
            }
        }

        private static void HashInt32(ref ulong hash, int value)
        {
            HashByte(ref hash, (byte)value);
            HashByte(ref hash, (byte)(value >> 8));
            HashByte(ref hash, (byte)(value >> 16));
            HashByte(ref hash, (byte)(value >> 24));
        }

        private static void HashByte(ref ulong hash, byte value) => hash = unchecked((hash ^ value) * FnvPrime64);
        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.Ordinal);
        private static bool SameFloat(float a, float b) =>
            BitConverter.ToInt32(BitConverter.GetBytes(a), 0) == BitConverter.ToInt32(BitConverter.GetBytes(b), 0);
        private static bool Alive(object value) => !ReferenceEquals(value, null) &&
            (!(value is UnityEngine.Object native) || native != null);

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T a, T b) => ReferenceEquals(a, b);
            public int GetHashCode(T value) => RuntimeHelpers.GetHashCode(value);
        }
    }

    internal sealed class ZoneNavSnapshotPlan
    {
        internal ZoneNavSnapshotPlan(ZoneNavSnapshotState owner, IList<string> knownZones,
            IList<ZoneNavPointTarget> points, bool usedIndexedLayout, WorldZoneSnapshotProjection worldZones)
        {
            Owner = owner;
            KnownZones = new List<string>(knownZones).AsReadOnly();
            Points = new List<ZoneNavPointTarget>(points).AsReadOnly();
            UsedIndexedLayout = usedIndexedLayout;
            WorldZones = worldZones;
        }

        internal ZoneNavSnapshotState Owner { get; }
        public IList<string> KnownZones { get; }
        public IList<ZoneNavPointTarget> Points { get; }
        public bool UsedIndexedLayout { get; }
        internal WorldZoneSnapshotProjection WorldZones { get; }
    }

    internal sealed class ZoneNavPointTarget
    {
        internal ZoneNavPointTarget(GDPoint point, GameObject gameObject, bool enabled)
        {
            Point = point;
            GameObject = gameObject;
            Enabled = enabled;
        }

        public GDPoint Point { get; }
        public GameObject GameObject { get; }
        public bool Enabled { get; }
    }
}
