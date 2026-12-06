using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of tavern.idle-lock:v1, layout version 1 (note FG part 3, note FK shape). A guest's talk to a tavern visitor
    /// runs Flow_TavernEngineGetIdlePoint with no scene token. The guest's game locks an idle point on its own copy, and this
    /// request asks the host to lock the same point once, for the same visitor.
    /// </summary>
    /// <remarks>
    /// Layout: layout version (1 byte), graph name (96 bytes, printable ASCII, zero padded), the graph's node index (4 bytes,
    /// little endian), the idle point number (4 bytes, little endian, 0 to <see cref="MaximumPointNumber"/>), the visitor's
    /// unique id (8 bytes, little endian, positive) and a nonzero nonce (8 bytes, little endian, one per request).
    /// The committed answer is one code byte: Applied, Unchanged or Refused. Refused and Unchanged change nothing.
    /// </remarks>
    internal static class TavernIdleLockWire
    {
        public const string Token = "tavern.idle-lock:v1";

        public const byte LayoutVersion = 1;

        /// <summary>The flow node name of the idle point pick (Flow_TavernEngineGetIdlePoint).</summary>
        public const string NodeName = "Flow_TavernEngineGetIdlePoint";

        public const int GraphBytes = 96;
        public const int MaximumPointNumber = 9999;
        public const int PayloadBytes = 1 + GraphBytes + 4 + 4 + 8 + 8;
        public const int ResultBytes = 1;

        /// <summary>Committed answer: the host locked the point once for the visitor.</summary>
        public const byte AppliedCode = 1;

        /// <summary>Committed answer: the host already holds this point locked for the same visitor. Nothing changed.</summary>
        public const byte UnchangedCode = 2;

        /// <summary>Deterministic refusal: the node, the point, the visitor or the point's lock does not allow it. Nothing changed.</summary>
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.tavern-idle-lock.v1\0";

        public static bool TryEncodePayload(string graph, uint nodeIndex, int pointNumber, long visitorUniqueId, ulong nonce,
            out byte[] payload)
        {
            payload = null;
            if (!BitConverter.IsLittleEndian || nonce == 0UL || visitorUniqueId <= 0L)
                return false;
            if (pointNumber < 0 || pointNumber > MaximumPointNumber)
                return false;
            if (!PhraseWriteWire.IsWireText(graph, GraphBytes))
                return false;

            payload = new byte[PayloadBytes];
            int at = 0;
            payload[at++] = LayoutVersion;
            for (int i = 0; i < GraphBytes; i++)
                payload[at++] = i < graph.Length ? (byte)graph[i] : (byte)0;
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)(nodeIndex >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)((uint)pointNumber >> (8 * i));
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)((ulong)visitorUniqueId >> (8 * i));
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(nonce >> (8 * i));
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out string graph, out uint nodeIndex, out int pointNumber,
            out long visitorUniqueId, out ulong nonce)
        {
            graph = string.Empty;
            nodeIndex = 0U;
            pointNumber = 0;
            visitorUniqueId = 0L;
            nonce = 0UL;
            if (payload == null || payload.Length != PayloadBytes || payload[0] != LayoutVersion)
                return false;

            graph = ReadText(payload, 1, GraphBytes);
            int at = 1 + GraphBytes;
            uint index = 0U;
            for (int i = 0; i < 4; i++)
                index |= (uint)payload[at + i] << (8 * i);
            at += 4;
            uint point = 0U;
            for (int i = 0; i < 4; i++)
                point |= (uint)payload[at + i] << (8 * i);
            at += 4;
            ulong visitor = 0UL;
            for (int i = 0; i < 8; i++)
                visitor |= (ulong)payload[at + i] << (8 * i);
            at += 8;
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)payload[at + i] << (8 * i);

            if (point > MaximumPointNumber || visitor > long.MaxValue)
                return false;
            if (!TryEncodePayload(graph, index, (int)point, (long)visitor, value, out byte[] again) || !SameBytes(again, payload))
                return false;

            nodeIndex = index;
            pointNumber = (int)point;
            visitorUniqueId = (long)visitor;
            nonce = value;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out _, out _, out _, out _, out _))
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

        private static string ReadText(byte[] payload, int offset, int length)
        {
            var text = new StringBuilder();
            for (int i = 0; i < length; i++)
            {
                byte b = payload[offset + i];
                if (b == 0)
                    break;
                text.Append((char)b);
            }

            return text.ToString();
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
