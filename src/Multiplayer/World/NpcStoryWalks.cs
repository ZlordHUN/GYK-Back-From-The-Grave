using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pure rules for story and cutscene NPC walks (decisions 84 and 85, slice d-npc2, note CD). The
    /// machine that runs a scene's Flow_GoTo announces the walk: the host when it runs the scene, a
    /// member otherwise. A member sends its announcement to the host, which validates it and relays it
    /// to every other guest. Each guest walks the same native GD-graph route under the d-npc1 lease.
    /// The walk identity is the runner's SceneId with its steam id. Nothing here touches Unity, Steam
    /// or the game world. Two frames share revision 66: a route start and a stop, each with its own
    /// body version byte.
    /// </summary>
    internal static class NpcStoryWalkRules
    {
        /// <summary>Body version of the route-start frame.</summary>
        internal const byte StartVersion = 1;

        /// <summary>Body version of the stop frame.</summary>
        internal const byte StopVersion = 2;

        /// <summary>Most story walks the host holds at once. A further walk is refused.</summary>
        internal const int MaxActiveWalks = 64;

        /// <summary>
        /// A runner sends only in a live online session with members, and never for a mirrored
        /// cutscene: each machine runs a mirrored scene's own walk.
        /// </summary>
        internal static bool CanAnnounce(bool online, bool syncEnabled, int remotePlayers, bool mirrored) =>
            online && syncEnabled && remotePlayers > 0 && !mirrored;

        /// <summary>A member may only announce its own walks: the origin must be the authenticated sender.</summary>
        internal static bool OriginIsSender(ulong origin, ulong senderId) => origin != 0UL && origin == senderId;

        /// <summary>A walk identity is usable when the runner and the scene are non-zero.</summary>
        internal static bool IsWalkIdentity(ulong origin, uint sceneId) => origin != 0UL && sceneId != 0U;

        /// <summary>
        /// Longest position walk the host admits, measured from the NPC's host position. 64 tiles of 96 units:
        /// the tile size of AStarTools.RescanTile (AStarTools.cs:17) and the chunk size of ChunkedGameObject
        /// (ChunkedGameObject.cs:484). This is a judgment of the game's scale, not a measured map limit.
        /// </summary>
        internal const float MaxPositionWalkDistance = 96f * 64f;

        /// <summary>The largest GoToMethod value a walk may name: AStar 0, GDGraph 1, Direct 2.</summary>
        internal const byte MaxMethodByte = 2;

        /// <summary>True when a position walk's end is finite and within the cap of the NPC's host position.</summary>
        internal static bool IsWithinReach(float fromX, float fromY, float toX, float toY)
        {
            if (!NpcScheduleWalkRules.IsFinite(fromX) || !NpcScheduleWalkRules.IsFinite(fromY) ||
                !NpcScheduleWalkRules.IsFinite(toX) || !NpcScheduleWalkRules.IsFinite(toY))
                return false;
            float dx = toX - fromX;
            float dy = toY - fromY;
            return dx * dx + dy * dy <= MaxPositionWalkDistance * MaxPositionWalkDistance;
        }
    }

    /// <summary>How a route start names its destination: a GD point by its tag, or a world position with a GoToMethod.</summary>
    internal enum NpcStoryWalkDestinationKind : byte
    {
        GdTag = 0,
        Position = 1
    }

    /// <summary>One route start: the runner, its scene, the NPC, the destination GD point and the speed.</summary>
    internal struct NpcStoryWalkStart
    {
        public ulong Origin;
        public uint SceneId;
        public long UniqueId;
        public string ObjId;
        public string CustomTag;
        public NpcStoryWalkDestinationKind Kind;
        /// <summary>The GD point's tag, for a GD tag destination.</summary>
        public string Destination;
        /// <summary>The end position and GoToMethod, for a position destination.</summary>
        public float X;
        public float Y;
        public byte Method;
        public float Speed;
    }

    /// <summary>One stop: the walk it ends and the point and active flag where the NPC stands.</summary>
    internal struct NpcStoryWalkStop
    {
        public ulong Origin;
        public uint SceneId;
        public long UniqueId;
        public string ObjId;
        public string CustomTag;
        public float X;
        public float Y;
        public bool Active;
    }

    /// <summary>
    /// Wire bodies of the two story walk frames. The SpawnSync frame carries its version byte, the
    /// sub-type and the sender's sequence before each body. A body with a foreign version, a field out
    /// of bounds or trailing bytes is refused before any field is used.
    /// </summary>
    internal static class NpcStoryWalkWireCodec
    {
        internal static void WriteStart(BinaryWriter writer, NpcStoryWalkStart start)
        {
            writer.Write(NpcStoryWalkRules.StartVersion);
            writer.Write(start.Origin);
            writer.Write(start.SceneId);
            writer.Write(start.UniqueId);
            writer.Write(start.ObjId ?? string.Empty);
            writer.Write(start.CustomTag ?? string.Empty);
            writer.Write((byte)start.Kind);
            if (start.Kind == NpcStoryWalkDestinationKind.Position)
            {
                writer.Write(start.X);
                writer.Write(start.Y);
                writer.Write(start.Method);
            }
            else
            {
                writer.Write(start.Destination ?? string.Empty);
            }
            writer.Write(start.Speed);
        }

        internal static bool TryReadStart(BinaryReader reader, out NpcStoryWalkStart start)
        {
            start = default(NpcStoryWalkStart);
            if (reader == null || reader.ReadByte() != NpcStoryWalkRules.StartVersion) return false;
            ulong origin = reader.ReadUInt64();
            uint scene = reader.ReadUInt32();
            long uid = reader.ReadInt64();
            string objId, tag, destination = string.Empty;
            if (!BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out objId) ||
                !BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out tag))
                return false;
            byte kind = reader.ReadByte();
            if (kind > (byte)NpcStoryWalkDestinationKind.Position) return false;
            float destX = 0f, destY = 0f;
            byte method = 0;
            if (kind == (byte)NpcStoryWalkDestinationKind.Position)
            {
                destX = reader.ReadSingle();
                destY = reader.ReadSingle();
                method = reader.ReadByte();
                if (!NpcScheduleWalkRules.IsFinite(destX) || !NpcScheduleWalkRules.IsFinite(destY) ||
                    method > NpcStoryWalkRules.MaxMethodByte)
                    return false;
            }
            else if (!BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out destination) ||
                     string.IsNullOrEmpty(destination))
            {
                return false;
            }
            float speed = reader.ReadSingle();
            if (reader.BaseStream.Position != reader.BaseStream.Length) return false;
            if (!NpcStoryWalkRules.IsWalkIdentity(origin, scene) || uid <= 0L ||
                string.IsNullOrEmpty(objId) || string.IsNullOrEmpty(tag) ||
                !NpcScheduleWalkRules.IsWalkSpeed(speed))
                return false;
            start = new NpcStoryWalkStart
            {
                Origin = origin, SceneId = scene, UniqueId = uid, ObjId = objId, CustomTag = tag,
                Kind = (NpcStoryWalkDestinationKind)kind, Destination = destination,
                X = destX, Y = destY, Method = method, Speed = speed
            };
            return true;
        }

        internal static void WriteStop(BinaryWriter writer, NpcStoryWalkStop stop)
        {
            writer.Write(NpcStoryWalkRules.StopVersion);
            writer.Write(stop.Origin);
            writer.Write(stop.SceneId);
            writer.Write(stop.UniqueId);
            writer.Write(stop.ObjId ?? string.Empty);
            writer.Write(stop.CustomTag ?? string.Empty);
            writer.Write(stop.X);
            writer.Write(stop.Y);
            writer.Write(stop.Active);
        }

        internal static bool TryReadStop(BinaryReader reader, out NpcStoryWalkStop stop)
        {
            stop = default(NpcStoryWalkStop);
            if (reader == null || reader.ReadByte() != NpcStoryWalkRules.StopVersion) return false;
            ulong origin = reader.ReadUInt64();
            uint scene = reader.ReadUInt32();
            long uid = reader.ReadInt64();
            string objId, tag;
            if (!BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out objId) ||
                !BoundedBinaryReads.TryReadString(reader, NpcScheduleWalkRules.MaxNameChars, out tag))
                return false;
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            bool active = reader.ReadBoolean();
            if (reader.BaseStream.Position != reader.BaseStream.Length) return false;
            if (!NpcStoryWalkRules.IsWalkIdentity(origin, scene) || uid <= 0L ||
                string.IsNullOrEmpty(objId) || string.IsNullOrEmpty(tag) ||
                !NpcScheduleWalkRules.IsFinite(x) || !NpcScheduleWalkRules.IsFinite(y))
                return false;
            stop = new NpcStoryWalkStop
            {
                Origin = origin, SceneId = scene, UniqueId = uid, ObjId = objId, CustomTag = tag,
                X = x, Y = y, Active = active
            };
            return true;
        }
    }

    /// <summary>What the host does with one route start.</summary>
    internal enum NpcStoryWalkAdmission : byte
    {
        Admitted = 0,
        /// <summary>The NPC or the destination GD point does not resolve on the host.</summary>
        Unresolved = 1,
        /// <summary>Another runner owns a walk of this NPC that has not ended.</summary>
        Foreign = 2,
        /// <summary>The runner's scene is not newer than its last admitted walk.</summary>
        Stale = 3,
        /// <summary>The host holds its maximum of active walks.</summary>
        Full = 4,
        /// <summary>A position destination is not finite or lies beyond the reach cap from the NPC.</summary>
        OutOfReach = 5
    }

    /// <summary>
    /// The host's record of the walks it has admitted. A walk is keyed by its NPC; a runner can
    /// replace only its own walk, and its scenes must only grow.
    /// </summary>
    internal sealed class NpcStoryWalkHostTable
    {
        internal sealed class Walk
        {
            public ulong Origin;
            public uint SceneId;
            public string ObjId;
            public string CustomTag;
            public string Destination;
            /// <summary>A position walk has no GD point arrival, so its entry waits for the runner's completion stop.</summary>
            public bool Positional;
        }

        private readonly Dictionary<long, Walk> walks = new Dictionary<long, Walk>();
        private readonly Dictionary<ulong, uint> newestScene = new Dictionary<ulong, uint>();

        internal int Count => walks.Count;

        internal bool TryGet(long uniqueId, out Walk walk) => walks.TryGetValue(uniqueId, out walk);

        /// <summary>Admits a route start from a validated runner. The caller has resolved the NPC and the point.</summary>
        internal NpcStoryWalkAdmission Admit(NpcStoryWalkStart start, bool npcResolved, bool destinationResolved, bool withinReach = true)
        {
            if (!npcResolved || !destinationResolved) return NpcStoryWalkAdmission.Unresolved;
            if (!withinReach) return NpcStoryWalkAdmission.OutOfReach;
            Walk current;
            if (walks.TryGetValue(start.UniqueId, out current) && current.Origin != start.Origin)
                return NpcStoryWalkAdmission.Foreign;
            uint newest;
            if (newestScene.TryGetValue(start.Origin, out newest) && start.SceneId <= newest)
                return NpcStoryWalkAdmission.Stale;
            if (current == null && walks.Count >= NpcStoryWalkRules.MaxActiveWalks)
                return NpcStoryWalkAdmission.Full;
            newestScene[start.Origin] = start.SceneId;
            walks[start.UniqueId] = new Walk
            {
                Origin = start.Origin, SceneId = start.SceneId, Destination = start.Destination,
                ObjId = start.ObjId, CustomTag = start.CustomTag,
                Positional = start.Kind == NpcStoryWalkDestinationKind.Position
            };
            return NpcStoryWalkAdmission.Admitted;
        }

        /// <summary>Matches a stop to the walk it ends: the same runner and the same scene.</summary>
        internal bool MatchesStop(NpcStoryWalkStop stop)
        {
            Walk walk;
            return walks.TryGetValue(stop.UniqueId, out walk) &&
                   walk.Origin == stop.Origin && walk.SceneId == stop.SceneId;
        }

        internal bool MatchesTarget(long uniqueId, string objId, string customTag)
        {
            return walks.TryGetValue(uniqueId, out Walk walk) &&
                string.Equals(walk.ObjId, objId, StringComparison.Ordinal) &&
                string.Equals(walk.CustomTag, customTag, StringComparison.Ordinal);
        }

        /// <summary>Ends the host's entry for an NPC whatever its runner, at the arrival of the host's copy.</summary>
        internal bool EndAny(long uniqueId) => walks.Remove(uniqueId);

        /// <summary>
        /// Ends a GD point walk's entry at the host copy's arrival. A position walk's entry stays until its runner's
        /// completion stop (or its departure), so that stop passes the host check.
        /// </summary>
        internal bool EndAtArrival(long uniqueId)
        {
            Walk walk;
            if (!walks.TryGetValue(uniqueId, out walk) || walk.Positional) return false;
            walks.Remove(uniqueId);
            return true;
        }

        /// <summary>
        /// A departed runner's walks end. Its newest scene stays, so a rejoining peer cannot replay an older walk.
        /// Returns the NPCs whose walks ended.
        /// </summary>
        internal List<long> ReleaseOrigin(ulong origin)
        {
            var ended = new List<long>();
            foreach (KeyValuePair<long, Walk> pair in walks)
            {
                if (pair.Value.Origin == origin) ended.Add(pair.Key);
            }
            foreach (long uniqueId in ended) walks.Remove(uniqueId);
            return ended;
        }

        /// <summary>Ends a walk (after its stop or its arrival). Only the matching walk is removed.</summary>
        internal bool End(long uniqueId, ulong origin, uint sceneId)
        {
            Walk walk;
            if (!walks.TryGetValue(uniqueId, out walk) || walk.Origin != origin || walk.SceneId != sceneId)
                return false;
            walks.Remove(uniqueId);
            return true;
        }

        internal void Clear()
        {
            walks.Clear();
            newestScene.Clear();
        }
    }

    /// <summary>
    /// A guest's record of the walks it runs for a host relay: one active walk per NPC. A route start
    /// applies only when its scene is newer than the newest one applied for its runner. A stop applies
    /// only to the walk it names.
    /// </summary>
    internal sealed class NpcStoryWalkGuestRecords
    {
        internal struct Active
        {
            public ulong Origin;
            public uint SceneId;
        }

        private readonly Dictionary<long, Active> active = new Dictionary<long, Active>();
        private readonly Dictionary<ulong, uint> newestScene = new Dictionary<ulong, uint>();
        /// <summary>The scene of each runner whose stop has been applied. A scene's stop applies once.</summary>
        private readonly Dictionary<ulong, uint> stoppedScene = new Dictionary<ulong, uint>();

        internal int Count => active.Count;

        internal bool IsLeased(long uniqueId) => active.ContainsKey(uniqueId);

        internal bool IsCurrentScene(long uniqueId, ulong origin, uint sceneId) =>
            active.TryGetValue(uniqueId, out Active walk) &&
            walk.Origin == origin && walk.SceneId == sceneId;

        internal bool TryGet(long uniqueId, out Active walk) => active.TryGetValue(uniqueId, out walk);

        /// <summary>True when a relayed route start is newer than the runner's last applied scene.</summary>
        internal bool CanAcceptStart(NpcStoryWalkStart start)
        {
            uint newest;
            return !newestScene.TryGetValue(start.Origin, out newest) || start.SceneId > newest;
        }

        internal bool AcceptStart(NpcStoryWalkStart start)
        {
            if (!CanAcceptStart(start)) return false;
            newestScene[start.Origin] = start.SceneId;
            active[start.UniqueId] = new Active { Origin = start.Origin, SceneId = start.SceneId };
            return true;
        }

        /// <summary>True when a relayed stop names the walk this guest runs. That walk ends.</summary>
        internal bool EndForStop(NpcStoryWalkStop stop)
        {
            Active walk;
            if (!active.TryGetValue(stop.UniqueId, out walk) ||
                walk.Origin != stop.Origin || walk.SceneId != stop.SceneId)
                return false;
            active.Remove(stop.UniqueId);
            return true;
        }

        /// <summary>Ends the lease of the walk for this NPC (arrival or a canonical placement). False when none.</summary>
        internal bool EndAny(long uniqueId) => active.Remove(uniqueId);

        /// <summary>
        /// Accepts a relayed stop that ends the walk it names. The stop applies when its lease is still held, or when
        /// the lease already ended through the guest's own completion and the stop names the runner's newest scene.
        /// </summary>
        internal bool AcceptStopForScene(NpcStoryWalkStop stop)
        {
            uint applied;
            if (stoppedScene.TryGetValue(stop.Origin, out applied) && applied == stop.SceneId) return false;
            Active walk;
            if (active.TryGetValue(stop.UniqueId, out walk))
            {
                if (walk.Origin != stop.Origin || walk.SceneId != stop.SceneId) return false;
                active.Remove(stop.UniqueId);
                stoppedScene[stop.Origin] = stop.SceneId;
                return true;
            }
            uint newest;
            if (!newestScene.TryGetValue(stop.Origin, out newest) || newest != stop.SceneId) return false;
            stoppedScene[stop.Origin] = stop.SceneId;
            return true;
        }

        /// <summary>A departed runner's leases end. Its newest scene stays, as on the host. Returns the NPCs released.</summary>
        internal List<long> ReleaseOrigin(ulong origin)
        {
            var released = new List<long>();
            foreach (KeyValuePair<long, Active> pair in active)
            {
                if (pair.Value.Origin == origin) released.Add(pair.Key);
            }
            foreach (long uniqueId in released) active.Remove(uniqueId);
            ForgetStops(origin);
            return released;
        }

        /// <summary>A departed runner can send no more stops, so its applied-stop record goes (slice d-npc2).</summary>
        internal bool ForgetStops(ulong origin) => stoppedScene.Remove(origin);

        /// <summary>Ends the lease of one walk when its native route completes. A newer walk keeps its lease.</summary>
        internal bool EndScene(long uniqueId, ulong origin, uint sceneId)
        {
            Active walk;
            if (!active.TryGetValue(uniqueId, out walk) || walk.Origin != origin || walk.SceneId != sceneId)
                return false;
            active.Remove(uniqueId);
            return true;
        }

        internal void Clear()
        {
            active.Clear();
            newestScene.Clear();
            stoppedScene.Clear();
        }
    }
}
