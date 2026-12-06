using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Strict readers for the frames <c>SteamP2PManager</c> used to parse inline.
    /// Each reads the whole frame after the opcode in the layout its sender
    /// writes, and refuses a short frame, a partial optional field, bytes left
    /// over, a boolean other than 0 or 1, a non-finite position, duration or
    /// save time and a destroy notice whose unique id is 0 or below before
    /// anything acts on the frame. The layouts are unchanged, so only frames
    /// that no sender writes are refused. The exceptions are CutsceneSync and
    /// CutsceneComplete, which gained a run number in revision 66 and refuse the
    /// layouts before it. After a refusal the reader's position
    /// is unspecified and the outputs hold their defaults.
    /// </summary>
    internal static class InlineFrameCodecs
    {
        private const int Vector3Bytes = 3 * sizeof(float);
        // The smallest save-list entry: three empty strings and two floats.
        private const int MinHostSaveEntryBytes = 3 + 2 * sizeof(float);

        /// <summary>A frame that carries nothing after its opcode.</summary>
        internal static bool TryReadEmpty(ref MsgReader reader) => reader.Remaining == 0;

        /// <summary>
        /// The length-prefixed payload (<c>MsgWriter.WriteBytes</c>) of the sync
        /// lanes and the two interaction lanes, with nothing after it.
        /// </summary>
        internal static bool TryReadSyncPayload(ref MsgReader reader, out byte[] payload)
        {
            if (!reader.TryReadBytes(int.MaxValue, out payload) || reader.Remaining != 0)
            {
                payload = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// The same frame under a caller-chosen largest body: a longer declared
        /// length is refused before the payload is allocated (InteractionZeroHp,
        /// whose codec accepts at most 91 bytes, S13i).
        /// </summary>
        internal static bool TryReadBoundedSyncPayload(ref MsgReader reader, int maxLength, out byte[] payload)
        {
            if (maxLength < 0 || !reader.TryReadBytes(maxLength, out payload) || reader.Remaining != 0)
            {
                payload = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// NpcVisualSync: the length-prefixed payload, then either nothing (the
        /// older layout) or the one-byte critical flag (0 or 1) that
        /// <c>BroadcastNpcVisualSync</c> writes and the deferred drain reads.
        /// </summary>
        internal static bool TryReadNpcVisualPayload(ref MsgReader reader, out byte[] payload)
        {
            if (!reader.TryReadBytes(int.MaxValue, out payload) || reader.Remaining > 1 ||
                (reader.Remaining == 1 && reader.ReadByte() > 1))
            {
                payload = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// IntroSkipState: phase, owner Steam id, attempt id and hold progress,
        /// seventeen bytes. The handler judges the values.
        /// </summary>
        internal static bool TryReadIntroSkipState(ref MsgReader reader, out byte phase, out ulong ownerSteamId,
            out uint attemptId, out float progress)
        {
            phase = 0;
            ownerSteamId = 0UL;
            attemptId = 0U;
            progress = 0f;
            if (reader.Remaining != 1 + sizeof(ulong) + sizeof(uint) + sizeof(float)) return false;
            phase = reader.ReadByte();
            ownerSteamId = reader.ReadUInt64();
            attemptId = reader.ReadUInt32();
            progress = reader.ReadFloat();
            return true;
        }

        /// <summary>The version byte of the WGODestroy frame (protocol revision 66 layout).</summary>
        internal const byte WgoDestroyFrameVersion = 2;

        /// <summary>
        /// The WGODestroy frame after its opcode: the version byte, the positive unique id, the
        /// non-zero incarnation of the object the sender means, and the non-zero actor steam id
        /// (the peer whose edit it is). The old nine-byte layout is refused by its length.
        /// </summary>
        internal const int WgoDestroyFrameBytes = 1 + sizeof(long) + sizeof(uint) + sizeof(ulong);

        /// <summary>
        /// WGODestroy: the version byte, the unique id, the incarnation and the actor. A frame
        /// that carries a zero or negative unique id, a zero incarnation or a zero actor is
        /// malformed here, before any lookup or relay. The receiver matches the id against
        /// the registry's whole snapshot, which keeps objects whose id is 0.
        /// </summary>
        internal static bool TryReadWgoDestroy(ref MsgReader reader, out long uniqueId,
            out uint incarnation, out ulong actorSteamId)
        {
            uniqueId = 0L;
            incarnation = 0U;
            actorSteamId = 0UL;
            if (reader.Remaining != WgoDestroyFrameBytes) return false;
            if (reader.ReadByte() != WgoDestroyFrameVersion) return false;
            uniqueId = reader.ReadInt64();
            incarnation = reader.ReadUInt32();
            actorSteamId = reader.ReadUInt64();
            if (uniqueId > 0L && incarnation != 0U && actorSteamId != 0UL) return true;
            uniqueId = 0L;
            incarnation = 0U;
            actorSteamId = 0UL;
            return false;
        }

        /// <summary>The WGODestroy fields after the opcode, in the layout the reader expects.</summary>
        internal static byte[] WgoDestroyFields(long uniqueId, uint incarnation, ulong actorSteamId)
        {
            using (var stream = new System.IO.MemoryStream(WgoDestroyFrameBytes))
            using (var writer = new System.IO.BinaryWriter(stream))
            {
                writer.Write(WgoDestroyFrameVersion);
                writer.Write(uniqueId);
                writer.Write(incarnation);
                writer.Write(actorSteamId);
                writer.Flush();
                return stream.ToArray();
            }
        }

        /// <summary>The CutsceneSync flags byte: bit 0 marks a start sent to a late joiner, which never mirrors.</summary>
        internal const byte CutsceneStartLateJoinFlag = 1;

        /// <summary>
        /// CutsceneSync (protocol revision 66 layout): the script name, the origin, the facing byte,
        /// the zone id (empty when the sender has none), the sender's non-zero run number and the
        /// flags byte. Nothing may follow. The name-only layout, the layout without a zone, a zero
        /// run number and a flag other than bit 0 are refused, so a start can always be tied to one
        /// run of its script. Run numbers are only compared for equality.
        /// </summary>
        internal static bool TryReadCutsceneSync(ref MsgReader reader, out string scriptName,
            out Vector3 origin, out byte facing, out string zoneId, out uint runId, out bool lateJoin)
        {
            scriptName = null;
            origin = default;
            facing = 0;
            zoneId = "";
            runId = 0U;
            lateJoin = false;
            if (!TryReadString(ref reader, out string name)) return false;
            if (reader.Remaining < Vector3Bytes + 1 || !TryReadFiniteVector3(ref reader, out Vector3 position))
                return false;
            byte face = reader.ReadByte();
            if (!TryReadString(ref reader, out string zone)) return false;
            if (reader.Remaining != sizeof(uint) + 1) return false;
            uint run = reader.ReadUInt32();
            byte flags = reader.ReadByte();
            if (run == 0U || (flags & ~CutsceneStartLateJoinFlag) != 0) return false;
            scriptName = name;
            origin = position;
            facing = face;
            zoneId = zone;
            runId = run;
            lateJoin = (flags & CutsceneStartLateJoinFlag) != 0;
            return true;
        }

        /// <summary>CutsceneWalkTo: the position and the facing byte.</summary>
        internal static bool TryReadCutsceneWalkTo(ref MsgReader reader, out Vector3 position, out byte facing)
        {
            position = default;
            facing = 0;
            if (reader.Remaining != Vector3Bytes + 1 || !TryReadFiniteVector3(ref reader, out Vector3 value))
                return false;
            facing = reader.ReadByte();
            position = value;
            return true;
        }

        /// <summary>
        /// CutsceneCamera: fly-back flag, target unique id, tag, object id,
        /// name, relative path, position and duration.
        /// </summary>
        internal static bool TryReadCutsceneCamera(ref MsgReader reader, out CutsceneCameraState state)
        {
            state = null;
            if (!TryReadBool(ref reader, out bool flyBack) || reader.Remaining < sizeof(long)) return false;
            long uniqueId = reader.ReadInt64();
            if (!TryReadString(ref reader, out string tag) || !TryReadString(ref reader, out string objId) ||
                !TryReadString(ref reader, out string name) || !TryReadString(ref reader, out string path) ||
                reader.Remaining != Vector3Bytes + sizeof(float) ||
                !TryReadFiniteVector3(ref reader, out Vector3 position)) return false;
            float duration = reader.ReadFloat();
            if (!IsFinite(duration)) return false;
            state = new CutsceneCameraState
            {
                FlyBack = flyBack,
                TargetUniqueId = uniqueId,
                TargetCustomTag = tag,
                TargetObjId = objId,
                TargetName = name,
                TargetRelativePath = path,
                TargetPosition = position,
                Duration = duration
            };
            return true;
        }

        /// <summary>
        /// CutsceneComplete (protocol revision 66 layout): the script name, the origin, the zone id
        /// (empty when the sender has none) and the non-zero run number of the start it finishes.
        /// Nothing may follow. The layout without a zone or a run number and a zero run number are
        /// refused.
        /// </summary>
        internal static bool TryReadCutsceneComplete(ref MsgReader reader, out string scriptName,
            out Vector3 origin, out string zoneId, out uint runId)
        {
            scriptName = null;
            origin = default;
            zoneId = "";
            runId = 0U;
            if (!TryReadString(ref reader, out string name) || reader.Remaining < Vector3Bytes ||
                !TryReadFiniteVector3(ref reader, out Vector3 position) ||
                !TryReadString(ref reader, out string zone) ||
                reader.Remaining != sizeof(uint)) return false;
            uint run = reader.ReadUInt32();
            if (run == 0U) return false;
            scriptName = name;
            origin = position;
            zoneId = zone;
            runId = run;
            return true;
        }

        /// <summary>
        /// NpcInteraction: tag, object id and position, then optionally the zone
        /// id, and after the zone optionally the owner's Steam id. Without an
        /// owner the caller keeps its own rule (the sender).
        /// </summary>
        internal static bool TryReadNpcInteraction(ref MsgReader reader, out string tag, out string objId,
            out Vector3 position, out string zoneId, out bool hasOwner, out ulong ownerSteamId)
        {
            tag = null;
            objId = null;
            position = default;
            zoneId = "";
            hasOwner = false;
            ownerSteamId = 0UL;
            if (!TryReadString(ref reader, out string readTag) || !TryReadString(ref reader, out string readObj) ||
                reader.Remaining < Vector3Bytes || !TryReadFiniteVector3(ref reader, out Vector3 readPosition))
                return false;
            string zone = "";
            bool owner = false;
            ulong ownerId = 0UL;
            if (reader.Remaining > 0)
            {
                if (!TryReadString(ref reader, out zone)) return false;
                if (reader.Remaining > 0)
                {
                    if (reader.Remaining != sizeof(ulong)) return false;
                    ownerId = reader.ReadUInt64();
                    owner = true;
                }
            }
            tag = readTag;
            objId = readObj;
            position = readPosition;
            zoneId = zone;
            hasOwner = owner;
            ownerSteamId = ownerId;
            return true;
        }

        /// <summary>NpcInteractionComplete: tag and object id.</summary>
        internal static bool TryReadNpcInteractionComplete(ref MsgReader reader, out string tag, out string objId)
        {
            tag = null;
            objId = null;
            if (!TryReadString(ref reader, out string readTag) || !TryReadString(ref reader, out string readObj) ||
                reader.Remaining != 0) return false;
            tag = readTag;
            objId = readObj;
            return true;
        }

        /// <summary>
        /// HostSaveList: whether a slot is selected, its filename when it is,
        /// the entry count and the entries (filename, real time, stats, game time
        /// and version).
        /// </summary>
        internal static bool TryReadHostSaveList(ref MsgReader reader, out List<HostSaveEntryWire> entries,
            out string selected)
        {
            entries = null;
            selected = null;
            if (!TryReadBool(ref reader, out bool hasSelection)) return false;
            string selection = null;
            if (hasSelection && !TryReadString(ref reader, out selection)) return false;
            if (reader.Remaining < sizeof(ushort)) return false;
            int count = reader.ReadUInt16();
            if (count > reader.Remaining / MinHostSaveEntryBytes) return false;
            var list = new List<HostSaveEntryWire>(count);
            for (int i = 0; i < count; i++)
            {
                if (!TryReadString(ref reader, out string filename) || !TryReadString(ref reader, out string realTime) ||
                    !TryReadString(ref reader, out string stats) || reader.Remaining < 2 * sizeof(float))
                    return false;
                float gameTime = reader.ReadFloat();
                float version = reader.ReadFloat();
                if (!IsFinite(gameTime) || !IsFinite(version)) return false;
                list.Add(new HostSaveEntryWire
                {
                    Filename = filename,
                    RealTime = realTime,
                    Stats = stats,
                    GameTime = gameTime,
                    Version = version
                });
            }
            if (reader.Remaining != 0) return false;
            entries = list;
            selected = selection;
            return true;
        }

        /// <summary>ChatMessage: the message text.</summary>
        internal static bool TryReadChatMessage(ref MsgReader reader, out string message)
        {
            message = null;
            if (!TryReadString(ref reader, out string value) || reader.Remaining != 0) return false;
            message = value;
            return true;
        }

        /// <summary>HostSaveSelected: the selected filename ("" is a new game).</summary>
        internal static bool TryReadHostSaveSelected(ref MsgReader reader, out string selected)
        {
            selected = null;
            if (!TryReadString(ref reader, out string value) || reader.Remaining != 0) return false;
            selected = value;
            return true;
        }

        // Bounded by the frame: MsgReader refuses a declared length past the end
        // before it reads or sizes anything.
        private static bool TryReadString(ref MsgReader reader, out string value) =>
            reader.TryReadString(int.MaxValue, out value);

        private static bool TryReadBool(ref MsgReader reader, out bool value)
        {
            value = false;
            if (reader.Remaining < 1) return false;
            byte raw = reader.ReadByte();
            if (raw > 1) return false;
            value = raw == 1;
            return true;
        }

        private static bool TryReadFiniteVector3(ref MsgReader reader, out Vector3 value)
        {
            value = default;
            if (reader.Remaining < Vector3Bytes) return false;
            Vector3 read = reader.ReadVector3();
            if (!IsFinite(read.x) || !IsFinite(read.y) || !IsFinite(read.z)) return false;
            value = read;
            return true;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
