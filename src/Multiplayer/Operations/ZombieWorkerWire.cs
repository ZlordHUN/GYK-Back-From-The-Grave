using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of worker.zombie:v1, layout version 4 (notes FI, FL, FM, FQ, FU, GD; decision 111). A member's crafted zombie is
    /// created once, by the host, when the member's craft completes its end script. Byte 0 is the layout version (4).
    /// Byte 1 is the operation. Create (1) carries the station's unique ID (8 bytes, little endian, above zero), the
    /// craft's end script name (48 bytes, ASCII letters, digits and underscores, zero padded, one to 48 bytes), and the
    /// request nonce (8 bytes, little endian, nonzero, one per start of the end script). Link (2), Take (3), PorterTake
    /// (4) and Remove (5) carry the target workbench, mine or porter station's unique ID (8 bytes), the worker's unique ID
    /// (8 bytes) and the request nonce (8 bytes), and have their own exact length (LinkTakePayloadBytes). Remove (5) is the
    /// craft removal with its ground drop; FlowRemove (6) is the flow node's removal with no ground drop, and its target may be
    /// zero (notes GD).
    /// Layout version 2 (link and take without a porter take) and version 3 (porter take without remove) were never
    /// released, so a byte string of either version is refused, as is version 1 (create only).
    /// </summary>
    /// <remarks>
    /// The committed answer is one code byte: Granted (1), or Refused (3). A refusal changes nothing and records
    /// nothing, so a later resend is judged afresh.
    /// The host's notice (note FQ's sequel, notes FI and FL; decision 111) is a separate record with its own version
    /// byte, <see cref="NoticeVersion"/>. It goes from the host to every other member after each applied creation, link or take
    /// (the creation notice carries the stock flag the host copy holds).
    /// </remarks>
    /// <summary>
    /// The worker's root active flag, its position and its stock flag (is_disabled set) on the host's copy, carried by the host's
    /// notice (notes FU). The stock flag is set on a worker in stock and cleared on a linked one.
    /// </summary>
    internal struct ZombieWorkerPlacement
    {
        public ZombieWorkerPlacement(bool active, float x, float y, float z, bool inStock = false)
        {
            Active = active;
            X = x;
            Y = y;
            Z = z;
            InStock = inStock;
        }

        public bool Active { get; }

        public float X { get; }

        public float Y { get; }

        public float Z { get; }

        /// <summary>The worker's is_disabled param on the host's copy: true while it is in stock.</summary>
        public bool InStock { get; }
    }

    /// <summary>
    /// The host's result of one committed creation: the new worker's unique ID, or zero when the run created no
    /// identifiable worker, and the worker's placement and stock flag read after the run. Nothing is announced for zero.
    /// </summary>
    internal struct ZombieWorkerCreated
    {
        public ZombieWorkerCreated(long workerUniqueId, ZombieWorkerPlacement placement)
        {
            WorkerUniqueId = workerUniqueId;
            Placement = placement;
        }

        public long WorkerUniqueId { get; }

        public ZombieWorkerPlacement Placement { get; }
    }

    internal static class ZombieWorkerWire
    {
        public const string Token = "worker.zombie:v1";

        public const byte LayoutVersion = 4;

        public const byte CreateOperation = 1;
        public const byte LinkOperation = 2;
        public const byte TakeOperation = 3;

        /// <summary>A member's take of a worker out of a porter station (PorterStationGUI.TakeWorker, notes FU).</summary>
        public const byte PorterTakeOperation = 4;

        /// <summary>
        /// A member's craft removal of a worker to stock (the ground drop and the removal of CraftComponent.StartRemovalCraft,
        /// by its transpiler; notes FU). The target is the workbench that links the worker, above zero. The host runs the ground
        /// drop and the removal once.
        /// </summary>
        public const byte RemoveOperation = 5;

        /// <summary>
        /// A member's flow removal of a worker to stock (Flow_RemoveZombieWorkerToStock, notes GD; decision 111). The host runs
        /// the native removal only: no ground drop. The target is the workbench that links the worker, or NoTarget when no bench
        /// links it.
        /// </summary>
        public const byte FlowRemoveOperation = 6;

        /// <summary>
        /// The target of a flow removal of a worker that no bench links (operation 6, notes GD). It is the only target value
        /// that carries zero; every other operation names a target above zero.
        /// </summary>
        public const long NoTarget = 0L;

        public const int ScriptNameBytes = 48;
        public const int PayloadBytes = 1 + 1 + 8 + ScriptNameBytes + 8;

        /// <summary>The exact length of a Link or Take request: layout, operation, target, worker and nonce.</summary>
        public const int LinkTakePayloadBytes = 1 + 1 + 8 + 8 + 8;
        public const int ResultBytes = 1;

        /// <summary>
        /// The host's notice record: version (2), operation (create, link, take, porter take, remove or flow remove, 1), target
        /// unique ID (8), worker unique ID (8), session epoch (8), host sequence (8), a flags byte (1: bit 0 the worker's root
        /// active flag, bit 1 the worker's stock flag, is_disabled set; other bits zero), and the worker's position (three 32-bit
        /// little-endian floats). Sent on opcode 131 under the zombie notice frame kind (decision 111). Version 1 had no stock
        /// flag and no create operation; it was unreleased revision 66 and is refused.
        /// </summary>
        public const byte NoticeVersion = 2;
        public const int NoticeBytes = 1 + 1 + 8 + 8 + 8 + 8 + 1 + 12;

        /// <summary>The notice flags byte: bit 0 is the root active flag, bit 1 the stock flag. No other bit is valid.</summary>
        public const byte NoticeActiveBit = 1;
        public const byte NoticeInStockBit = 2;

        /// <summary>Committed answer: the creation ran once (or is answered from its record).</summary>
        public const byte GrantedCode = 1;

        /// <summary>Deterministic refusal: no lease or no finished craft, a script the station does not name, or an unknown station.</summary>
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.zombie-worker.v1\0";

        /// <summary>True for a script name the wire can carry: one to 48 ASCII letters, digits or underscores.</summary>
        public static bool IsWireScriptName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > ScriptNameBytes)
                return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }

            return true;
        }

        public static bool TryEncodeCreatePayload(long stationUniqueId, string scriptName, ulong nonce, out byte[] payload)
        {
            payload = null;
            if (stationUniqueId <= 0L || nonce == 0UL || !IsWireScriptName(scriptName) || !BitConverter.IsLittleEndian)
                return false;

            payload = new byte[PayloadBytes];
            int at = 0;
            payload[at++] = LayoutVersion;
            payload[at++] = CreateOperation;
            ulong station = (ulong)stationUniqueId;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(station >> (8 * i));
            for (int i = 0; i < ScriptNameBytes; i++)
                payload[at++] = i < scriptName.Length ? (byte)scriptName[i] : (byte)0;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(nonce >> (8 * i));
            return true;
        }

        /// <summary>Reads a Create payload. Only one canonical form is accepted: the padding is zero and the layout is exact.</summary>
        public static bool TryDecodeCreatePayload(
            byte[] payload,
            out byte operation,
            out long stationUniqueId,
            out string scriptName,
            out ulong nonce)
        {
            operation = 0;
            stationUniqueId = 0L;
            scriptName = string.Empty;
            nonce = 0UL;
            if (payload == null || payload.Length != PayloadBytes || payload[0] != LayoutVersion || payload[1] != CreateOperation)
                return false;

            ulong station = 0UL;
            for (int i = 0; i < 8; i++)
                station |= (ulong)payload[2 + i] << (8 * i);
            if (station == 0UL || station > (ulong)long.MaxValue)
                return false;

            var text = new StringBuilder();
            int at = 10;
            for (int i = 0; i < ScriptNameBytes; i++)
            {
                byte b = payload[at + i];
                if (b == 0)
                    break;
                text.Append((char)b);
            }

            ulong value = 0UL;
            int nonceAt = 10 + ScriptNameBytes;
            for (int i = 0; i < 8; i++)
                value |= (ulong)payload[nonceAt + i] << (8 * i);

            string name = text.ToString();
            if (!TryEncodeCreatePayload((long)station, name, value, out byte[] again) || !SameBytes(again, payload))
                return false;

            operation = CreateOperation;
            stationUniqueId = (long)station;
            scriptName = name;
            nonce = value;
            return true;
        }

        /// <summary>True for an operation that carries the link, take, porter take and remove shape.</summary>
        public static bool IsLinkTakeOperation(byte operation)
        {
            return operation == LinkOperation || operation == TakeOperation || operation == PorterTakeOperation ||
                operation == RemoveOperation || operation == FlowRemoveOperation;
        }

        /// <summary>
        /// True when a target unique ID is valid for the operation: above zero, or <see cref="NoTarget"/> for a flow removal with
        /// no workbench (operation 6, notes GD). A zero target is refused for every other operation, the craft removal included.
        /// </summary>
        public static bool TargetIsValid(byte operation, long targetUniqueId)
        {
            return targetUniqueId > 0L || (targetUniqueId == NoTarget && operation == FlowRemoveOperation);
        }

        /// <summary>
        /// Encodes a Link, Take, PorterTake, Remove or FlowRemove request: the target's unique ID, the worker's unique ID and the
        /// request nonce. The worker ID is above zero and the nonce is nonzero. The target is above zero, or zero for a FlowRemove
        /// of a worker no bench links.
        /// </summary>
        public static bool TryEncodeLinkOrTakePayload(byte operation, long targetUniqueId, long workerUniqueId, ulong nonce, out byte[] payload)
        {
            payload = null;
            if (!IsLinkTakeOperation(operation) || !TargetIsValid(operation, targetUniqueId) || workerUniqueId <= 0L ||
                nonce == 0UL || !BitConverter.IsLittleEndian)
                return false;

            payload = new byte[LinkTakePayloadBytes];
            payload[0] = LayoutVersion;
            payload[1] = operation;
            WriteUInt64(payload, 2, (ulong)targetUniqueId);
            WriteUInt64(payload, 10, (ulong)workerUniqueId);
            WriteUInt64(payload, 18, nonce);
            return true;
        }

        /// <summary>
        /// Reads a Link or Take request. The length, the layout version and the operation are checked before any field is
        /// read. Only one canonical form is accepted: the re-encoded bytes must match the payload.
        /// </summary>
        public static bool TryDecodeLinkOrTakePayload(
            byte[] payload,
            out byte operation,
            out long targetUniqueId,
            out long workerUniqueId,
            out ulong nonce)
        {
            operation = 0;
            targetUniqueId = 0L;
            workerUniqueId = 0L;
            nonce = 0UL;
            if (payload == null || payload.Length != LinkTakePayloadBytes || payload[0] != LayoutVersion ||
                !IsLinkTakeOperation(payload[1]) || !BitConverter.IsLittleEndian)
                return false;

            ulong target = ReadUInt64(payload, 2);
            ulong worker = ReadUInt64(payload, 10);
            ulong value = ReadUInt64(payload, 18);
            if (target > (ulong)long.MaxValue || worker == 0UL || worker > (ulong)long.MaxValue)
                return false;
            if (!TryEncodeLinkOrTakePayload(payload[1], (long)target, (long)worker, value, out byte[] again) ||
                !SameBytes(again, payload))
                return false;

            operation = payload[1];
            targetUniqueId = (long)target;
            workerUniqueId = (long)worker;
            nonce = value;
            return true;
        }

        /// <summary>
        /// Reads the operation of a payload of either shape: create, link or take. The layout version and the exact length
        /// of the operation's shape are checked first. False when no shape matches.
        /// </summary>
        public static bool TryReadOperation(byte[] payload, out byte operation)
        {
            operation = 0;
            if (payload == null || payload.Length < 2 || payload[0] != LayoutVersion)
                return false;
            if (payload.Length == PayloadBytes && payload[1] == CreateOperation)
            {
                operation = CreateOperation;
                return true;
            }

            if (payload.Length == LinkTakePayloadBytes && IsLinkTakeOperation(payload[1]))
            {
                operation = payload[1];
                return true;
            }

            return false;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodeCreatePayload(canonicalPayload, out byte _, out long _, out string _, out ulong _) &&
                !TryDecodeLinkOrTakePayload(canonicalPayload, out byte _, out long _, out long _, out ulong _))
                return false;
            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(Token);
            var tuple = new byte[domain.Length + token.Length + 1 + canonicalPayload.Length];
            int position = 0;
            Buffer.BlockCopy(domain, 0, tuple, position, domain.Length);
            position += domain.Length;
            Buffer.BlockCopy(token, 0, tuple, position, token.Length);
            position += token.Length;
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, canonicalPayload.Length);
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);
            return ActorOperationTriggerIdentity.TryCreate(Token, digest, out expected, out ActorOperationFailure _);
        }

        /// <summary>True for an operation a host notice may carry: the creation, or a link, take, porter take or removal.</summary>
        public static bool IsNoticeOperation(byte operation)
        {
            return operation == CreateOperation || IsLinkTakeOperation(operation);
        }

        /// <summary>
        /// Encodes the host's notice for one applied creation, link, take, porter take or removal. The target must be valid for the
        /// operation (zero only for a removal with no workbench; the creation names its station), the worker ID must be above zero,
        /// the epoch and sequence must be nonzero, and the position must be finite.
        /// </summary>
        public static bool TryEncodeNotice(
            byte operation,
            long targetUniqueId,
            long workerUniqueId,
            ulong sessionEpoch,
            ulong sequence,
            ZombieWorkerPlacement placement,
            out byte[] record)
        {
            record = null;
            if (!IsNoticeOperation(operation) || !TargetIsValid(operation, targetUniqueId) || workerUniqueId <= 0L ||
                sessionEpoch == 0UL || sequence == 0UL || !IsFinite(placement.X) || !IsFinite(placement.Y) ||
                !IsFinite(placement.Z) || !BitConverter.IsLittleEndian)
                return false;

            record = new byte[NoticeBytes];
            record[0] = NoticeVersion;
            record[1] = operation;
            WriteUInt64(record, 2, (ulong)targetUniqueId);
            WriteUInt64(record, 10, (ulong)workerUniqueId);
            WriteUInt64(record, 18, sessionEpoch);
            WriteUInt64(record, 26, sequence);
            record[34] = (byte)((placement.Active ? NoticeActiveBit : 0) | (placement.InStock ? NoticeInStockBit : 0));
            WriteUInt32(record, 35, BitConverter.ToUInt32(BitConverter.GetBytes(placement.X), 0));
            WriteUInt32(record, 39, BitConverter.ToUInt32(BitConverter.GetBytes(placement.Y), 0));
            WriteUInt32(record, 43, BitConverter.ToUInt32(BitConverter.GetBytes(placement.Z), 0));
            return true;
        }

        /// <summary>
        /// Reads a notice record. The length, version and operation are checked before any field is read, and only the
        /// canonical form is accepted: the re-encoded bytes must match the record.
        /// </summary>
        public static bool TryDecodeNotice(
            byte[] record,
            out byte operation,
            out long targetUniqueId,
            out long workerUniqueId,
            out ulong sessionEpoch,
            out ulong sequence,
            out ZombieWorkerPlacement placement)
        {
            operation = 0;
            targetUniqueId = 0L;
            workerUniqueId = 0L;
            sessionEpoch = 0UL;
            sequence = 0UL;
            placement = default(ZombieWorkerPlacement);
            if (record == null || record.Length != NoticeBytes || record[0] != NoticeVersion ||
                !IsNoticeOperation(record[1]) || record[34] > (NoticeActiveBit | NoticeInStockBit) ||
                !BitConverter.IsLittleEndian)
                return false;

            ulong target = ReadUInt64(record, 2);
            ulong worker = ReadUInt64(record, 10);
            ulong epoch = ReadUInt64(record, 18);
            ulong value = ReadUInt64(record, 26);
            if (target > (ulong)long.MaxValue || worker == 0UL || worker > (ulong)long.MaxValue)
                return false;

            float x = BitConverter.ToSingle(BitConverter.GetBytes(ReadUInt32(record, 35)), 0);
            float y = BitConverter.ToSingle(BitConverter.GetBytes(ReadUInt32(record, 39)), 0);
            float z = BitConverter.ToSingle(BitConverter.GetBytes(ReadUInt32(record, 43)), 0);
            var candidate = new ZombieWorkerPlacement((record[34] & NoticeActiveBit) != 0, x, y, z,
                (record[34] & NoticeInStockBit) != 0);
            if (!TryEncodeNotice(record[1], (long)target, (long)worker, epoch, value, candidate, out byte[] again) ||
                !SameBytes(again, record))
                return false;

            operation = record[1];
            targetUniqueId = (long)target;
            workerUniqueId = (long)worker;
            sessionEpoch = epoch;
            sequence = value;
            placement = candidate;
            return true;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        public static byte[] EncodeAnswer(byte code)
        {
            return new[] { code };
        }

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes || canonicalResult[0] == 0)
                return false;
            code = canonicalResult[0];
            return true;
        }

        private static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)(value >> (8 * i));
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            for (int i = 0; i < 4; i++)
                buffer[offset + i] = (byte)(value >> (8 * i));
        }

        private static uint ReadUInt32(byte[] buffer, int offset)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++)
                value |= (uint)buffer[offset + i] << (8 * i);
            return value;
        }

        private static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)buffer[offset + i] << (8 * i);
            return value;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }

            return true;
        }
    }
}
