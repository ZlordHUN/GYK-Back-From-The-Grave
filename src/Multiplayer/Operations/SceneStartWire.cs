using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of scene.start:v1, layout version 6 (guest-started host-run story scenes, decisions 90-93). Version 2
    /// adds the open-route kind (d-cov3c). Version 3 adds the event object of an object's zero-health start (decision
    /// 106, note ET): the object's unique ID and ID, after the scene ID. Version 4 adds the object-graph kind (decision
    /// 116, note GG, slice s-body3a): a guest's start of a reviewed object graph names the object by its unique ID as the
    /// calling object, with the scene ID of the reviewed graph and no event object. Version 5 adds the end kind (11), and version 6
    /// adds the original start-token nonce to that end request, so an old completion cannot release a replacement run. Byte 0 is the
    /// layout version. Byte 1 is the
    /// trigger kind, which must match the scene's own start kind (an object-graph kind names no catalog scene).
    /// Then the calling object's unique ID (8 bytes, little endian, positive), the guest's position (three
    /// 32-bit little-endian floats, finite), the session generation (8 bytes), the host-run sequence the
    /// guest last saw (8 bytes), the request nonce (16 bytes, never all zero), and length-prefixed ASCII
    /// texts: the scene ID, the zone ID (each 1 through 64 bytes). Then the event object's unique ID (8 bytes, little endian;
    /// zero when there is no event object) and its ID as a length-prefixed text (zero length when there is none). Kind 11
    /// adds the original start-token nonce after the event fields.
    /// The committed answer is one code byte.
    /// A request frame on opcode 130 is unchanged from every other host-command token (family, token and layout).
    /// </summary>
    internal static class SceneStartWire
    {
        public const string Token = "scene.start:v1";

        public const byte LayoutVersion = 6;

        /// <summary>The start kinds a name-started scene can carry (decision 92). Any other value is refused.</summary>
        /// <summary>
        /// A craft end's start (decision 113, note FX): a reviewed tavern craft's end script. The request names the station
        /// (the calling object) and the script (the scene ID). The host grants it only when the station's craft completion
        /// names the script (the completion token or the station craft lease). Layout 3 carries it unchanged.
        /// </summary>
        public const byte CraftEndKind = 1;
        public const byte ZeroHpKind = 2;
        public const byte ItemUseKind = 3;
        public const byte TechUnlockKind = 4;
        public const byte QuestStepKind = 5;
        public const byte DropKind = 6;
        public const byte ZoneArrivalKind = 7;
        /// <summary>
        /// A name-started scene whose guest route does not carry its kind (the flow-script prefix sees only the name).
        /// The host's catalog facts report the scene's kind as this value until d-scene0 maps each scene.
        /// </summary>
        public const byte NamedKind = 8;
        /// <summary>
        /// A guest's own start of a scene whose every trigger is an open route (NPC talk, object, craft end, defeat; decision 93).
        /// The host checks the scene and the guest's spot, and a covered start mints the guest's write token (d-cov3c). The
        /// answer is the usual one: committed acceptance, or a refusal code that changes nothing else.
        /// </summary>
        public const byte OpenKind = 9;
        /// <summary>
        /// A guest's start of a reviewed object graph (decision 116, note GG, slice s-body3a): body_spawn, a graph of one object
        /// that is not a catalog scene. The calling object is that object (its unique ID, positive) and the scene ID names the
        /// reviewed graph. The host mints one token per object per run; the answer is the usual one (committed or refused).
        /// </summary>
        public const byte ObjectGraphKind = 10;
        /// <summary>
    /// The guest's end of a reviewed object graph's run (decision 116, note GG, slice s-body3b; kind 11). The guest sends it
        /// when its copy of the graph ends, so the host releases that runner's token for the object. The calling object and the scene
    /// name the token as the start did; its layout-6 tail carries the original start-token nonce, separate from the fresh request nonce.
    /// The answer is committed when that live token was released, and a
        /// deterministic refusal (not in scope) when none was held. The same kind ends an open copy (slice g-life1, note GH): when
        /// the scene is not a reviewed object graph, the scene names the open copy, and the host releases the runner's open copy
        /// record for it. The calling object is then any positive unique ID; the answer is the same. The scene "pray" is the
        /// sermon starter's end (P2EH-S2): the start-nonce tail is the sermon's press nonce, and the host releases the runner's
        /// live pray copy and its write-ledger entries.
        /// </summary>
        public const byte ObjectGraphEndKind = 11;

        public const int NonceBytes = 16;
        public const int MaximumTextBytes = 64;
        public const int MaximumPayloadBytes = 2 + 8 + 12 + 8 + 8 + NonceBytes + 1 + MaximumTextBytes + 1 + MaximumTextBytes +
            8 + 1 + MaximumTextBytes + NonceBytes;
        public const int ResultBytes = 1;

        /// <summary>Committed answer: the host admits the start. The guest's game runs the scene on its own character.</summary>
        public const byte AcceptedCode = 1;
        /// <summary>Deterministic refusal: another copy of this scene is under way (the host's or another guest's).</summary>
        public const byte UnderWayCode = 2;
        /// <summary>Deterministic refusal: the scene is not a lobby-host scene in this campaign, or the spot is out of scope.</summary>
        public const byte NotInScopeCode = 3;
        /// <summary>Deterministic refusal: a catalog precondition on the host's campaign state is not met.</summary>
        public const byte PreconditionCode = 4;
        /// <summary>Deterministic refusal: the request names another start kind than the scene's.</summary>
        public const byte WrongTriggerCode = 5;
        /// <summary>Deterministic refusal: a one-shot scene already recorded as done.</summary>
        public const byte AlreadyDoneCode = 6;
        /// <summary>Deterministic refusal: the session generation, nonce or sequence is stale or repeated.</summary>
        public const byte StaleCode = 7;
        /// <summary>Deterministic refusal: the scene's shared writes have no host-checked lane yet (host-only).</summary>
        public const byte NotCoveredCode = 8;
        /// <summary>Deterministic refusal: this guest already holds a request. Decided on the guest; never sent.</summary>
        public const byte BusyCode = 9;

        public const byte NoticeVersion = 1;
        /// <summary>
        /// Host to each member, on opcode 131, once per approval. The fixed header is the version (1), the runner (8),
        /// the generation (8), the nonce (16), the host sequence (8) and the scene ID's length (1). The scene ID follows.
        /// </summary>
        public const int NoticeHeaderBytes = 1 + 8 + 8 + NonceBytes + 8 + 1;

        private const string ProducerDomain = "gkcoop.host-command.scene-start.v1\0";

        public static bool TryEncodePayload(
            byte kind,
            long callingObjectId,
            float x,
            float y,
            float z,
            string zoneId,
            ulong sessionGeneration,
            ulong sequence,
            byte[] nonce,
            string sceneId,
            out byte[] payload)
        {
            return TryEncodePayload(kind, callingObjectId, x, y, z, zoneId, sessionGeneration, sequence, nonce, sceneId,
                0L, null, null, out payload);
        }

        /// <summary>
        /// Encodes one request. An event object (decision 106, note ET) is named by its unique ID and ID together, or
        /// by neither: a zero unique ID with an empty ID is a request with no event object.
        /// </summary>
        public static bool TryEncodePayload(
            byte kind,
            long callingObjectId,
            float x,
            float y,
            float z,
            string zoneId,
            ulong sessionGeneration,
            ulong sequence,
            byte[] nonce,
            string sceneId,
            long eventUniqueId,
            string eventObjectId,
            out byte[] payload)
        {
            return TryEncodePayload(kind, callingObjectId, x, y, z, zoneId, sessionGeneration, sequence, nonce, sceneId,
                eventUniqueId, eventObjectId, null, out payload);
        }

        /// <summary>Encodes one request, including the start token identity required by an end request.</summary>
        public static bool TryEncodePayload(
            byte kind,
            long callingObjectId,
            float x,
            float y,
            float z,
            string zoneId,
            ulong sessionGeneration,
            ulong sequence,
            byte[] nonce,
            string sceneId,
            long eventUniqueId,
            string eventObjectId,
            byte[] targetStartNonce,
            out byte[] payload)
        {
            payload = null;
            bool hasEvent = eventUniqueId != 0L || !string.IsNullOrEmpty(eventObjectId);
            bool isEnd = kind == ObjectGraphEndKind;
            if (!IsKind(kind) || callingObjectId <= 0L || !IsFinite(x) || !IsFinite(y) || !IsFinite(z) ||
                sessionGeneration == 0UL || nonce == null || nonce.Length != NonceBytes || IsAllZero(nonce) ||
                !IsText(zoneId) || !IsText(sceneId) ||
                (hasEvent && (eventUniqueId <= 0L || !IsText(eventObjectId))) ||
                (isEnd && (hasEvent || targetStartNonce == null || targetStartNonce.Length != NonceBytes || IsAllZero(targetStartNonce))) ||
                (!isEnd && targetStartNonce != null))
                return false;

            byte[] zone = Encoding.ASCII.GetBytes(zoneId);
            byte[] scene = Encoding.ASCII.GetBytes(sceneId);
            byte[] eventText = hasEvent ? Encoding.ASCII.GetBytes(eventObjectId) : new byte[0];
            payload = new byte[2 + 8 + 12 + 8 + 8 + NonceBytes + 1 + zone.Length + 1 + scene.Length +
                8 + 1 + eventText.Length + (isEnd ? NonceBytes : 0)];
            payload[0] = LayoutVersion;
            payload[1] = kind;
            WriteU64(payload, 2, (ulong)callingObjectId);
            WriteU32(payload, 10, BitConverter.ToUInt32(BitConverter.GetBytes(x), 0));
            WriteU32(payload, 14, BitConverter.ToUInt32(BitConverter.GetBytes(y), 0));
            WriteU32(payload, 18, BitConverter.ToUInt32(BitConverter.GetBytes(z), 0));
            WriteU64(payload, 22, sessionGeneration);
            WriteU64(payload, 30, sequence);
            Buffer.BlockCopy(nonce, 0, payload, 38, NonceBytes);
            int offset = 38 + NonceBytes;
            payload[offset++] = (byte)zone.Length;
            Buffer.BlockCopy(zone, 0, payload, offset, zone.Length);
            offset += zone.Length;
            payload[offset++] = (byte)scene.Length;
            Buffer.BlockCopy(scene, 0, payload, offset, scene.Length);
            offset += scene.Length;
            WriteU64(payload, offset, hasEvent ? (ulong)eventUniqueId : 0UL);
            offset += 8;
            payload[offset++] = (byte)eventText.Length;
            Buffer.BlockCopy(eventText, 0, payload, offset, eventText.Length);
            offset += eventText.Length;
            if (isEnd)
                Buffer.BlockCopy(targetStartNonce, 0, payload, offset, NonceBytes);
            return true;
        }

        /// <summary>Decodes one payload and refuses any byte string that is not the canonical encoding of its fields.</summary>
        public static bool TryDecodePayload(
            byte[] payload,
            out byte kind,
            out long callingObjectId,
            out float x,
            out float y,
            out float z,
            out string zoneId,
            out ulong sessionGeneration,
            out ulong sequence,
            out byte[] nonce,
            out string sceneId)
        {
            return TryDecodePayload(payload, out kind, out callingObjectId, out x, out y, out z, out zoneId,
                out sessionGeneration, out sequence, out nonce, out sceneId, out _, out _, out _);
        }

        /// <summary>Decodes one payload with its event object (decision 106, note ET), and refuses any non-canonical form.</summary>
        public static bool TryDecodePayload(
            byte[] payload,
            out byte kind,
            out long callingObjectId,
            out float x,
            out float y,
            out float z,
            out string zoneId,
            out ulong sessionGeneration,
            out ulong sequence,
            out byte[] nonce,
            out string sceneId,
            out long eventUniqueId,
            out string eventObjectId)
        {
            return TryDecodePayload(payload, out kind, out callingObjectId, out x, out y, out z, out zoneId,
                out sessionGeneration, out sequence, out nonce, out sceneId, out eventUniqueId, out eventObjectId, out _);
        }

        /// <summary>Decodes one payload with its event object and the exact start token named by an end.</summary>
        public static bool TryDecodePayload(
            byte[] payload,
            out byte kind,
            out long callingObjectId,
            out float x,
            out float y,
            out float z,
            out string zoneId,
            out ulong sessionGeneration,
            out ulong sequence,
            out byte[] nonce,
            out string sceneId,
            out long eventUniqueId,
            out string eventObjectId,
            out byte[] targetStartNonce)
        {
            eventUniqueId = 0L;
            eventObjectId = null;
            kind = 0;
            callingObjectId = 0L;
            x = y = z = 0f;
            zoneId = null;
            sessionGeneration = 0UL;
            sequence = 0UL;
            nonce = null;
            sceneId = null;
            targetStartNonce = null;
            if (payload == null || payload.Length < 38 + NonceBytes + 2 || payload.Length > MaximumPayloadBytes ||
                payload[0] != LayoutVersion || !IsKind(payload[1]))
                return false;

            ulong id = ReadU64(payload, 2);
            float px = BitConverter.ToSingle(BitConverter.GetBytes(ReadU32(payload, 10)), 0);
            float py = BitConverter.ToSingle(BitConverter.GetBytes(ReadU32(payload, 14)), 0);
            float pz = BitConverter.ToSingle(BitConverter.GetBytes(ReadU32(payload, 18)), 0);
            ulong generation = ReadU64(payload, 22);
            ulong seq = ReadU64(payload, 30);
            var pressNonce = new byte[NonceBytes];
            Buffer.BlockCopy(payload, 38, pressNonce, 0, NonceBytes);
            int offset = 38 + NonceBytes;
            int zoneLength = payload[offset++];
            if (zoneLength < 1 || zoneLength > MaximumTextBytes || offset + zoneLength + 1 > payload.Length)
                return false;
            string zone = Encoding.ASCII.GetString(payload, offset, zoneLength);
            offset += zoneLength;
            int sceneLength = payload[offset++];
            if (sceneLength < 1 || sceneLength > MaximumTextBytes || offset + sceneLength + 9 > payload.Length)
                return false;
            string scene = Encoding.ASCII.GetString(payload, offset, sceneLength);
            offset += sceneLength;
            ulong eventId = ReadU64(payload, offset);
            int eventLength = payload[offset + 8];
            offset += 9;
            bool isEnd = payload[1] == ObjectGraphEndKind;
            int expectedEndBytes = isEnd ? NonceBytes : 0;
            if (eventLength > MaximumTextBytes || offset + eventLength + expectedEndBytes != payload.Length)
                return false;
            string eventText = eventLength > 0 ? Encoding.ASCII.GetString(payload, offset, eventLength) : null;
            offset += eventLength;
            byte[] endTokenNonce = null;
            if (isEnd)
            {
                endTokenNonce = new byte[NonceBytes];
                Buffer.BlockCopy(payload, offset, endTokenNonce, 0, NonceBytes);
                if (IsAllZero(endTokenNonce)) return false;
            }

            if (eventId > long.MaxValue ||
                !TryEncodePayload(payload[1], (long)id, px, py, pz, zone, generation, seq, pressNonce, scene,
                    (long)eventId, eventText, endTokenNonce, out byte[] again) ||
                !SameBytes(again, payload))
                return false;
            eventUniqueId = (long)eventId;
            eventObjectId = eventText;
            kind = payload[1];
            callingObjectId = (long)id;
            x = px;
            y = py;
            z = pz;
            zoneId = zone;
            sessionGeneration = generation;
            sequence = seq;
            nonce = pressNonce;
            sceneId = scene;
            targetStartNonce = endTokenNonce;
            return true;
        }

        /// <summary>
        /// The digest that names one request for its trigger identity (the handler builds the identity from it). The
        /// same resent request has the same digest, so the host answers it once.
        /// </summary>
        public static bool TryDeriveRequestDigest(byte[] canonicalPayload, out byte[] digest)
        {
            return TryDeriveDigest(canonicalPayload, out digest);
        }

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes || canonicalResult[0] == 0)
                return false;
            code = canonicalResult[0];
            return true;
        }

        public static byte[] EncodeAnswer(byte code)
        {
            return new[] { code };
        }

        /// <summary>
        /// The approval notice a host sends every member once a request is accepted. Its record is the runner,
        /// the scene, the nonce, the session generation and the host's sequence for that approval.
        /// </summary>
        public static bool TryEncodeNotice(ulong runnerSteamId, string sceneId, byte[] nonce,
            ulong sessionGeneration, ulong hostSequence, out byte[] record)
        {
            record = null;
            if (runnerSteamId == 0UL || !IsText(sceneId) || nonce == null || nonce.Length != NonceBytes ||
                IsAllZero(nonce) || sessionGeneration == 0UL || hostSequence == 0UL)
                return false;
            byte[] scene = Encoding.ASCII.GetBytes(sceneId);
            if (scene.Length > MaximumTextBytes)
                return false;
            record = new byte[NoticeHeaderBytes + scene.Length];
            record[0] = NoticeVersion;
            WriteU64(record, 1, runnerSteamId);
            WriteU64(record, 9, sessionGeneration);
            Buffer.BlockCopy(nonce, 0, record, 17, NonceBytes);
            WriteU64(record, 33, hostSequence);
            record[41] = (byte)scene.Length;
            Buffer.BlockCopy(scene, 0, record, NoticeHeaderBytes, scene.Length);
            return true;
        }

        public static bool TryDecodeNotice(byte[] record, out ulong runnerSteamId, out string sceneId,
            out byte[] nonce, out ulong sessionGeneration, out ulong hostSequence)
        {
            runnerSteamId = 0UL;
            sceneId = null;
            nonce = null;
            sessionGeneration = 0UL;
            hostSequence = 0UL;
            if (record == null || record.Length < NoticeHeaderBytes + 1 || record[0] != NoticeVersion)
                return false;
            int length = record[41];
            if (length < 1 || length > MaximumTextBytes || record.Length != NoticeHeaderBytes + length)
                return false;
            ulong runner = ReadU64(record, 1);
            ulong generation = ReadU64(record, 9);
            var noticeNonce = new byte[NonceBytes];
            Buffer.BlockCopy(record, 17, noticeNonce, 0, NonceBytes);
            ulong sequence = ReadU64(record, 33);
            string scene = Encoding.ASCII.GetString(record, NoticeHeaderBytes, length);
            if (runner == 0UL || generation == 0UL || sequence == 0UL || IsAllZero(noticeNonce) || !IsText(scene))
                return false;
            if (!TryEncodeNotice(runner, scene, noticeNonce, generation, sequence, out byte[] again) ||
                !SameBytes(again, record))
                return false;
            runnerSteamId = runner;
            sceneId = scene;
            nonce = noticeNonce;
            sessionGeneration = generation;
            hostSequence = sequence;
            return true;
        }

        private static bool TryDeriveDigest(byte[] canonicalPayload, out byte[] digest)
        {
            digest = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out long _, out float _, out float _, out float _,
                    out string _, out ulong _, out ulong _, out byte[] _, out string _))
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
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);
            return true;
        }

        private static bool IsKind(byte kind)
        {
            return kind >= CraftEndKind && kind <= ObjectGraphEndKind;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static bool IsText(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaximumTextBytes) return false;
            foreach (char c in value)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                    c == '_' || c == '-' || c == '.' || c == ':';
                if (!ok) return false;
            }

            return true;
        }

        private static bool IsAllZero(byte[] value)
        {
            foreach (byte b in value)
            {
                if (b != 0) return false;
            }

            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i]) return false;
            }

            return true;
        }

        private static void WriteU64(byte[] target, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                target[offset + i] = (byte)(value >> (8 * i));
        }

        private static void WriteU32(byte[] target, int offset, uint value)
        {
            for (int i = 0; i < 4; i++)
                target[offset + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadU64(byte[] source, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)source[offset + i] << (8 * i);
            return value;
        }

        private static uint ReadU32(byte[] source, int offset)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++)
                value |= (uint)source[offset + i] << (8 * i);
            return value;
        }
    }
}
