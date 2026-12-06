using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>One literal argument of a story node: the name and the value, both plain printable text.</summary>
    internal sealed class SceneWriteLiteral
    {
        public SceneWriteLiteral(string name, string value)
        {
            Name = name;
            Value = value;
        }

        public string Name { get; }
        public string Value { get; }
    }

    /// <summary>
    /// One decoded scene.write:v1 request (decisions 90 and CS). The token is the press nonce of the runner's approved
    /// scene start. The node is named by its graph and index, with its kind and literal arguments as the runner's game
    /// reads them. The target is an optional object (0 when none), and the firing sequence tells two firings of one
    /// node apart.
    /// </summary>
    internal sealed class SceneWriteRequest
    {
        public byte[] Token { get; set; }
        public string Scene { get; set; }
        public string Graph { get; set; }
        public uint NodeIndex { get; set; }
        public string Kind { get; set; }
        public SceneWriteLiteral[] Literals { get; set; }
        public ulong Firing { get; set; }

        /// <summary>
        /// The named world objects, in the order the guest names them (null or empty when none). A single-target write names one.
        /// Decoding gives null for none, so a canonical payload round-trips.
        /// </summary>
        public long[] TargetIds { get; set; }

        /// <summary>The first named object, or 0 when none is named. A setter names exactly that one object.</summary>
        public long TargetId
        {
            get { return TargetIds != null && TargetIds.Length > 0 ? TargetIds[0] : 0L; }
            set { TargetIds = value == 0L ? null : new[] { value }; }
        }

        /// <summary>
        /// The authenticated sender's SteamID, set by the host from the admitted actor before the applier runs. It is not on the
        /// wire (the payload never carries it), so a spawn applier can name the origin of its object.
        /// </summary>
        public ulong SenderSteamId { get; set; }

        /// <summary>
        /// The guest's answer callback for this write: the answer code and the canonical object ID (0 when none). It is local to the
        /// guest and never encoded, so it does not change the payload or the trigger identity.
        /// </summary>
        public Action<byte, long> OnAnswer { get; set; }
    }

    /// <summary>
    /// Wire form of scene.write:v1, layout version 1 (decisions 90 and CS). It travels on opcode 130 by its token, like
    /// scene.start:v1, and its answer is one code byte on opcode 131. Byte 0 is the layout version. Then the token (16
    /// bytes, never all zero), then four length-prefixed texts: the scene ID (1 through 64 bytes), the graph name (1
    /// through 64 printable bytes, no colon or star, no edge spaces), the node kind (the same rule), and the node's index
    /// (4 bytes, little endian). Then the literal count (0 through 8) and each literal in strictly ascending name order:
    /// a name of 1 through 32 printable bytes and a value of 0 through 128 printable bytes. Then the target count (0 through
    /// 16) and each target's object ID (8 bytes, little endian, positive), then the firing sequence (8 bytes, at least 1).
    /// Decoding re-encodes the fields and refuses any byte string that is not that canonical encoding.
    /// </summary>
    internal static class SceneWriteWire
    {
        public const string Token = "scene.write:v1";

        /// <summary>
        /// Layout version 2 (protocol revision 66): the request names a bounded list of world objects for one firing, after its
        /// literals (the version step for multi-target writes). Version 1 is no longer read.
        /// </summary>
        public const byte LayoutVersion = 2;

        public const int TokenBytes = 16;
        public const int MaximumTextBytes = 64;
        public const int MaximumLiterals = 8;
        public const int MaximumLiteralNameBytes = 32;
        public const int MaximumLiteralValueBytes = 128;

        /// <summary>
        /// The one native port name with a leading space: Flow_SpawnNPC's " Is it a copy?" input (note DG). Only this exact
        /// name may begin or end with a space; every other literal name keeps the trimmed rule.
        /// </summary>
        public const string NativeLeadingSpaceLiteralName = " Is it a copy?";

        /// <summary>
        /// The most world objects one firing names. Flow_DestroyWGOOrStages' stage branch destroys every object of one stage ID at
        /// its coordinates, so it is the widest kind. A single-target write names one object.
        /// </summary>
        public const int MaximumTargets = 16;

        /// <summary>The largest encodable payload: every field at its bound. The route's bound is the host's frame bound.</summary>
        public const int MaximumPayloadBytes = 2048;

        /// <summary>
        /// Layout version of the answer (opcode 131), its own step inside protocol revision 66. Byte 0 is this version, byte 1 is
        /// the code. An applied spawn adds the canonical object ID after the code (8 bytes, little endian, positive); every other
        /// answer is two bytes.
        /// </summary>
        public const byte AnswerLayoutVersion = 2;

        /// <summary>The answer's fixed bytes: the layout version and the code.</summary>
        public const int ResultBytes = 2;

        /// <summary>The canonical object ID an applied spawn answers with (8 bytes after the fixed bytes).</summary>
        public const int SpawnedIdBytes = 8;

        /// <summary>The write was accepted, applied by its kind's applier, and recorded once for its token, node and firing.</summary>
        public const byte AppliedCode = 1;
        /// <summary>Deterministic refusal: the request names a session generation other than the host's current one.</summary>
        public const byte SessionStaleCode = 2;
        /// <summary>Deterministic refusal: the sender holds no live token for the scene under that nonce.</summary>
        public const byte NoTokenCode = 3;
        /// <summary>Deterministic refusal: the graph is not in the scene's reach.</summary>
        public const byte GraphOutOfReachCode = 4;
        /// <summary>Deterministic refusal: the host's loaded graph has no node at that index.</summary>
        public const byte NodeMissingCode = 5;
        /// <summary>Deterministic refusal: the node at that index has another kind.</summary>
        public const byte KindMismatchCode = 6;
        /// <summary>Deterministic refusal: the node's literal arguments are not the ones the request names.</summary>
        public const byte LiteralMismatchCode = 7;
        /// <summary>Deterministic refusal: the named target does not exist on the host.</summary>
        public const byte TargetMissingCode = 8;
        /// <summary>Deterministic refusal: the named target is outside the runner's reach.</summary>
        public const byte TargetOutOfReachCode = 9;
        /// <summary>Deterministic refusal: this token already wrote this node for this firing.</summary>
        public const byte DuplicateWriteCode = 10;
        /// <summary>Deterministic refusal: this token has reached its bound of recorded writes.</summary>
        public const byte TokenBoundCode = 11;
        /// <summary>Deterministic refusal: no applier is registered for the node's kind, so the write has no host lane.</summary>
        public const byte NotCoveredCode = 12;
        /// <summary>Deterministic refusal: the kind's applier refused the write.</summary>
        public const byte ApplierRefusedCode = 13;
        /// <summary>Deterministic refusal: the request names one world object more than once.</summary>
        public const byte DuplicateTargetCode = 14;

        private const string ProducerDomain = "gkcoop.host-command.scene-write.v1\0";

        public static bool TryEncodePayload(SceneWriteRequest request, out byte[] payload)
        {
            payload = null;
            if (request == null || !IsToken(request.Token) || !IsIdentity(request.Scene) ||
                !IsName(request.Graph) || !IsName(request.Kind) || !TargetsAreCanonical(request.TargetIds) || request.Firing == 0UL)
                return false;
            SceneWriteLiteral[] literals = request.Literals ?? new SceneWriteLiteral[0];
            if (literals.Length > MaximumLiterals || !LiteralsAreCanonical(literals))
                return false;

            byte[] scene = Encoding.ASCII.GetBytes(request.Scene);
            byte[] graph = Encoding.ASCII.GetBytes(request.Graph);
            byte[] kind = Encoding.ASCII.GetBytes(request.Kind);
            long[] targets = request.TargetIds ?? new long[0];
            int size = 1 + TokenBytes + 1 + scene.Length + 1 + graph.Length + 4 + 1 + kind.Length + 1 + 1 + 8;
            var literalBytes = new byte[literals.Length][][];
            for (int i = 0; i < literals.Length; i++)
            {
                literalBytes[i] = new[]
                {
                    Encoding.ASCII.GetBytes(literals[i].Name),
                    Encoding.ASCII.GetBytes(literals[i].Value ?? string.Empty),
                };
                size += 1 + literalBytes[i][0].Length + 1 + literalBytes[i][1].Length;
            }

            size += 8 * targets.Length;
            payload = new byte[size];
            int offset = 0;
            payload[offset++] = LayoutVersion;
            Buffer.BlockCopy(request.Token, 0, payload, offset, TokenBytes);
            offset += TokenBytes;
            offset = WriteText(payload, offset, scene);
            offset = WriteText(payload, offset, graph);
            WriteU32(payload, offset, request.NodeIndex);
            offset += 4;
            offset = WriteText(payload, offset, kind);
            payload[offset++] = (byte)literals.Length;
            for (int i = 0; i < literals.Length; i++)
            {
                offset = WriteText(payload, offset, literalBytes[i][0]);
                offset = WriteText(payload, offset, literalBytes[i][1]);
            }

            payload[offset++] = (byte)targets.Length;
            foreach (long target in targets)
            {
                WriteU64(payload, offset, (ulong)target);
                offset += 8;
            }

            WriteU64(payload, offset, request.Firing);
            return true;
        }

        /// <summary>Decodes one payload and refuses any byte string that is not the canonical encoding of its fields.</summary>
        public static bool TryDecodePayload(byte[] payload, out SceneWriteRequest request)
        {
            request = null;
            if (payload == null || payload.Length < 1 + TokenBytes + 2 + 4 + 2 + 1 + 1 + 8 || payload.Length > MaximumPayloadBytes ||
                payload[0] != LayoutVersion)
                return false;

            int offset = 1;
            var token = new byte[TokenBytes];
            Buffer.BlockCopy(payload, offset, token, 0, TokenBytes);
            offset += TokenBytes;
            if (!TryReadText(payload, ref offset, out string scene, 1, MaximumTextBytes, IsIdentityByte) ||
                !TryReadText(payload, ref offset, out string graph, 1, MaximumTextBytes, IsNameByte))
                return false;
            if (offset + 4 > payload.Length)
                return false;
            uint nodeIndex = ReadU32(payload, offset);
            offset += 4;
            if (!TryReadText(payload, ref offset, out string kind, 1, MaximumTextBytes, IsNameByte))
                return false;
            if (offset >= payload.Length)
                return false;
            int count = payload[offset++];
            if (count > MaximumLiterals)
                return false;
            var literals = new SceneWriteLiteral[count];
            for (int i = 0; i < count; i++)
            {
                if (!TryReadLiteralName(payload, ref offset, out string name) ||
                    !TryReadText(payload, ref offset, out string value, 0, MaximumLiteralValueBytes, IsValueByte))
                    return false;
                literals[i] = new SceneWriteLiteral(name, value);
            }

            if (offset >= payload.Length)
                return false;
            int targetCount = payload[offset++];
            if (targetCount > MaximumTargets || offset + 8 * targetCount + 8 != payload.Length)
                return false;
            var targets = new long[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                ulong id = ReadU64(payload, offset);
                offset += 8;
                if (id == 0UL || id > long.MaxValue)
                    return false;
                targets[i] = (long)id;
            }

            ulong firing = ReadU64(payload, offset);

            var decoded = new SceneWriteRequest
            {
                Token = token,
                Scene = scene,
                Graph = graph,
                NodeIndex = nodeIndex,
                Kind = kind,
                Literals = literals,
                TargetIds = targetCount == 0 ? null : targets,
                Firing = firing,
            };
            if (!TryEncodePayload(decoded, out byte[] again) || !SameBytes(again, payload))
                return false;
            request = decoded;
            return true;
        }

        /// <summary>
        /// The digest that names one request for its trigger identity. The same resent request has the same digest, so the
        /// host answers it once.
        /// </summary>
        public static bool TryDeriveRequestDigest(byte[] canonicalPayload, out byte[] digest)
        {
            digest = null;
            if (!TryDecodePayload(canonicalPayload, out SceneWriteRequest _))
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

        /// <summary>True when the target list is absent, or holds at most <see cref="MaximumTargets"/> positive object IDs.</summary>
        public static bool TargetsAreCanonical(long[] targetIds)
        {
            if (targetIds == null)
                return true;
            if (targetIds.Length > MaximumTargets)
                return false;
            foreach (long id in targetIds)
            {
                if (id <= 0L)
                    return false;
            }

            return true;
        }

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            return TryReadAnswer(canonicalResult, out code, out long _);
        }

        /// <summary>
        /// Reads an answer. A two-byte answer carries only the code. An applied spawn carries the canonical object ID too, which
        /// is positive and only with <see cref="AppliedCode"/>. Any other length, version or code is refused.
        /// </summary>
        public static bool TryReadAnswer(byte[] canonicalResult, out byte code, out long spawnedId)
        {
            code = 0;
            spawnedId = 0L;
            if (canonicalResult == null || canonicalResult.Length < ResultBytes || canonicalResult[0] != AnswerLayoutVersion ||
                canonicalResult[1] == 0)
                return false;
            code = canonicalResult[1];
            if (canonicalResult.Length == ResultBytes)
                return true;
            if (canonicalResult.Length != ResultBytes + SpawnedIdBytes || !CarriesSpawnedId(code))
                return false;
            ulong id = ReadU64(canonicalResult, ResultBytes);
            if (id == 0UL || id > long.MaxValue)
                return false;
            spawnedId = (long)id;
            return true;
        }

        public static byte[] EncodeAnswer(byte code)
        {
            return new[] { AnswerLayoutVersion, code };
        }

        /// <summary>
        /// A code that carries the canonical object ID of a spawn: the applied write, and a duplicate of it (a resend is answered with
        /// the ID the first answer named, so a lost first answer still reaches the guest).
        /// </summary>
        public static bool CarriesSpawnedId(byte code)
        {
            return code == AppliedCode || code == DuplicateWriteCode;
        }

        /// <summary>The answer of an applied spawn: its code and the canonical object ID it created.</summary>
        public static byte[] EncodeSpawnAnswer(long spawnedId)
        {
            return EncodeSpawnAnswer(AppliedCode, spawnedId);
        }

        /// <summary>The answer that carries a spawn's canonical ID: the applied code, or the duplicate code for a resend.</summary>
        public static byte[] EncodeSpawnAnswer(byte code, long spawnedId)
        {
            if (spawnedId <= 0L)
                throw new ArgumentOutOfRangeException(nameof(spawnedId), "A spawned object ID is positive.");
            if (!CarriesSpawnedId(code))
                throw new ArgumentOutOfRangeException(nameof(code), "Only an applied or a duplicate write carries an ID.");
            var answer = new byte[ResultBytes + SpawnedIdBytes];
            answer[0] = AnswerLayoutVersion;
            answer[1] = code;
            WriteU64(answer, ResultBytes, (ulong)spawnedId);
            return answer;
        }

        /// <summary>True when a literal list is strictly ascending by name, with every name and value inside its bounds.</summary>
        public static bool LiteralsAreCanonical(SceneWriteLiteral[] literals)
        {
            if (literals == null || literals.Length > MaximumLiterals)
                return false;
            for (int i = 0; i < literals.Length; i++)
            {
                SceneWriteLiteral literal = literals[i];
                if (literal == null || !IsLiteralName(literal.Name) ||
                    literal.Value == null || !IsText(literal.Value, 0, MaximumLiteralValueBytes, IsValueByte))
                    return false;
                if (i > 0 && string.CompareOrdinal(literals[i - 1].Name, literal.Name) >= 0)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// A literal name: 1 to <see cref="MaximumLiteralNameBytes"/> printable bytes, trimmed of spaces, except the one native
        /// name in <see cref="NativeLeadingSpaceLiteralName"/>, which must match exactly.
        /// </summary>
        private static bool IsLiteralName(string name)
        {
            if (name == null || name.Length == 0 || name.Length > MaximumLiteralNameBytes)
                return false;
            if (name == NativeLeadingSpaceLiteralName)
                return true;
            return IsText(name, 1, MaximumLiteralNameBytes, IsNameByte);
        }

        private static bool TryReadLiteralName(byte[] source, ref int offset, out string name)
        {
            // The trimmed rule is applied after the read, so the native name's leading space is read the same way.
            if (!TryReadText(source, ref offset, out name, 0, MaximumLiteralNameBytes, IsNameByte))
                return false;
            return IsLiteralName(name);
        }

        private static bool IsToken(byte[] token)
        {
            if (token == null || token.Length != TokenBytes)
                return false;
            foreach (byte b in token)
            {
                if (b != 0)
                    return true;
            }

            return false;
        }

        private static bool IsIdentity(string value)
        {
            return IsText(value, 1, MaximumTextBytes, IsIdentityByte);
        }

        private static bool IsName(string value)
        {
            return IsText(value, 1, MaximumTextBytes, IsNameByte);
        }

        private static bool IsText(string value, int minimum, int maximum, Func<byte, bool> allowed)
        {
            if (value == null || value.Length < minimum || value.Length > maximum)
                return false;
            foreach (char c in value)
            {
                if (c > 127 || !allowed((byte)c))
                    return false;
            }

            return minimum == 0 || (value[0] != ' ' && value[value.Length - 1] != ' ');
        }

        /// <summary>A scene identity: letters, digits and the separators the start wire already allows.</summary>
        private static bool IsIdentityByte(byte b)
        {
            return (b >= (byte)'a' && b <= (byte)'z') || (b >= (byte)'A' && b <= (byte)'Z') ||
                (b >= (byte)'0' && b <= (byte)'9') || b == (byte)'_' || b == (byte)'-' || b == (byte)'.' || b == (byte)':';
        }

        /// <summary>A graph or kind name or a literal name: printable ASCII, without a colon or a star.</summary>
        private static bool IsNameByte(byte b)
        {
            return b >= 0x20 && b <= 0x7E && b != (byte)':' && b != (byte)'*';
        }

        /// <summary>A literal value: printable ASCII, colon and star included.</summary>
        private static bool IsValueByte(byte b)
        {
            return b >= 0x20 && b <= 0x7E;
        }

        private static bool TryReadText(byte[] source, ref int offset, out string text, int minimum, int maximum,
            Func<byte, bool> allowed)
        {
            text = null;
            if (offset >= source.Length)
                return false;
            int length = source[offset++];
            if (length < minimum || length > maximum || offset + length > source.Length)
                return false;
            var bytes = new byte[length];
            Buffer.BlockCopy(source, offset, bytes, 0, length);
            offset += length;
            for (int i = 0; i < length; i++)
            {
                if (!allowed(bytes[i]))
                    return false;
            }

            if (minimum > 0 && length > 0 && (bytes[0] == (byte)' ' || bytes[length - 1] == (byte)' '))
                return false;
            text = Encoding.ASCII.GetString(bytes);
            return true;
        }

        private static int WriteText(byte[] target, int offset, byte[] text)
        {
            target[offset++] = (byte)text.Length;
            Buffer.BlockCopy(text, 0, target, offset, text.Length);
            return offset + text.Length;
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
