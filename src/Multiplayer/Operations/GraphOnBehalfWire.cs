using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of graph.onbehalf:v1, layout version 1 (note GB; decisions 106, 111, 113; inside protocol revision 66).
    /// A member's start of a reviewed object graph asks the host to run that graph once, on the host's copy, for the
    /// member. Byte 0 is the layout version (1). Byte 1 is the kind: <see cref="KindZeroHpStart"/> (the object's
    /// script_after_hp_0 graph, granted by the host's zero-health record) or <see cref="KindInteractionEvent"/> (the
    /// default "interaction" event of an object's attached script). Bytes 2 to 9 are the object's unique ID (8 bytes,
    /// little endian, above zero). Bytes 10 to 57 are the object ID and bytes 58 to 105 the graph or script name, each
    /// 48 bytes of ASCII letters, digits and underscores, zero padded, one to 48 bytes. Bytes 106 to 113 are the request
    /// nonce (8 bytes, little endian, nonzero). The payload is exactly <see cref="PayloadBytes"/> bytes.
    /// </summary>
    /// <remarks>
    /// The committed answer is one code byte: <see cref="GrantedCode"/> or <see cref="RefusedCode"/>. A refusal changes
    /// nothing and records nothing, so a later resend is judged afresh. A granted request is recorded, and a resend of it
    /// is answered from the record without running the graph again.
    /// </remarks>
    internal static class GraphOnBehalfWire
    {
        public const string Token = "graph.onbehalf:v1";

        public const byte LayoutVersion = 1;

        /// <summary>The object's script_after_hp_0 graph, started on the granted finisher's copy.</summary>
        public const byte KindZeroHpStart = 1;

        /// <summary>The default "interaction" event fired into an object's persistent attached-script controller.</summary>
        public const byte KindInteractionEvent = 2;

        public const int NameBytes = 48;
        public const int PayloadBytes = 1 + 1 + 8 + NameBytes + NameBytes + 8;
        public const int ResultBytes = 1;

        public const byte GrantedCode = 1;
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.graph-onbehalf.v1\0";

        public static bool TryEncodeRequest(byte kind, long objectUniqueId, string objectId, string scriptName, ulong nonce,
            out byte[] payload)
        {
            payload = null;
            if (!IsKind(kind) || objectUniqueId <= 0L || nonce == 0UL ||
                !IsName(objectId) || !IsName(scriptName))
            {
                return false;
            }

            payload = new byte[PayloadBytes];
            payload[0] = LayoutVersion;
            payload[1] = kind;
            WriteUInt64(payload, 2, (ulong)objectUniqueId);
            WriteName(payload, 10, objectId);
            WriteName(payload, 10 + NameBytes, scriptName);
            WriteUInt64(payload, 10 + 2 * NameBytes, nonce);
            return true;
        }

        public static bool TryDecodeRequest(byte[] payload, out byte kind, out long objectUniqueId, out string objectId,
            out string scriptName, out ulong nonce)
        {
            kind = 0;
            objectUniqueId = 0L;
            objectId = string.Empty;
            scriptName = string.Empty;
            nonce = 0UL;
            if (payload == null || payload.Length != PayloadBytes || payload[0] != LayoutVersion || !IsKind(payload[1]))
                return false;

            ulong unique = ReadUInt64(payload, 2);
            if (unique == 0UL || unique > (ulong)long.MaxValue)
                return false;
            if (!TryReadName(payload, 10, out objectId) || !TryReadName(payload, 10 + NameBytes, out scriptName))
                return false;
            ulong value = ReadUInt64(payload, 10 + 2 * NameBytes);
            if (value == 0UL)
                return false;

            kind = payload[1];
            objectUniqueId = (long)unique;
            nonce = value;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodeRequest(canonicalPayload, out _, out _, out _, out _, out _))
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

        public static bool IsKind(byte kind)
        {
            return kind == KindZeroHpStart || kind == KindInteractionEvent;
        }

        /// <summary>One to 48 ASCII letters, digits or underscores.</summary>
        public static bool IsName(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > NameBytes)
                return false;
            foreach (char c in value)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }
            return true;
        }

        private static void WriteName(byte[] buffer, int offset, string value)
        {
            for (int i = 0; i < value.Length; i++)
                buffer[offset + i] = (byte)value[i];
        }

        private static bool TryReadName(byte[] buffer, int offset, out string value)
        {
            value = string.Empty;
            var text = new StringBuilder();
            int i = 0;
            while (i < NameBytes && buffer[offset + i] != 0)
            {
                text.Append((char)buffer[offset + i]);
                i++;
            }

            for (int j = i; j < NameBytes; j++)
            {
                if (buffer[offset + j] != 0)
                    return false;
            }

            value = text.ToString();
            return IsName(value);
        }

        private static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)buffer[offset + i] << (8 * i);
            return value;
        }
    }
}
