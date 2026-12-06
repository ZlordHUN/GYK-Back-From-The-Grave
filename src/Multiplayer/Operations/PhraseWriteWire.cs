using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of phrase.write:v1, layout version 1 (note FK, notes CQ and FI, decision 72). A guest's run of a phrase
    /// node that no scene.write token covers (an NPC talk graph, an item-use graph, a repair graph) asks the host to
    /// apply the campaign part once: a phrase unlock, a blacklist add or a blacklist removal.
    /// </summary>
    /// <remarks>
    /// Layout: layout version (1 byte), node kind (1 byte: <see cref="UnlockPhraseNode"/>, <see cref="AddBlacklistNode"/>
    /// or <see cref="BlackListNode"/>), removal flag (1 byte, 0 or 1; 1 only for <see cref="AddBlacklistNode"/>), the
    /// graph's node index (4 bytes, little endian), the graph name (96 bytes, printable ASCII, zero padded), the phrase
    /// (128 bytes, printable ASCII, zero padded) and a nonzero nonce (8 bytes, little endian, one per request).
    /// The committed answer is one code byte: Applied, Unchanged or Refused. Refused and Unchanged change nothing.
    /// </remarks>
    internal static class PhraseWriteWire
    {
        public const string Token = "phrase.write:v1";

        public const byte LayoutVersion = 1;

        /// <summary>The Flow_UnlockPhrase node: GameSave.UnlockPhrase on the host's save.</summary>
        public const byte UnlockPhraseNode = 1;

        /// <summary>The Flow_AddPhraseToBlacklist node: the add, or the removal when the removal flag is set.</summary>
        public const byte AddBlacklistNode = 2;

        /// <summary>The Flow_BlackListPhrase node: GameSave.AddPhraseToBlackList on the host's save.</summary>
        public const byte BlackListNode = 3;

        public const int GraphBytes = 96;
        public const int PhraseBytes = 128;
        public const int PayloadBytes = 1 + 1 + 1 + 4 + GraphBytes + PhraseBytes + 8;
        public const int ResultBytes = 1;

        /// <summary>Committed answer: the host applied the change once.</summary>
        public const byte AppliedCode = 1;

        /// <summary>Committed answer: the host already held the state the request asks for. Nothing changed.</summary>
        public const byte UnchangedCode = 2;

        /// <summary>Deterministic refusal: the named graph has no such node, or the phrase is not the node's literal. Nothing changed.</summary>
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.phrase-write.v1\0";

        /// <summary>The flow node name the node kind byte stands for, or null for any other byte.</summary>
        public static string NodeName(byte node)
        {
            switch (node)
            {
                case UnlockPhraseNode: return "Flow_UnlockPhrase";
                case AddBlacklistNode: return "Flow_AddPhraseToBlacklist";
                case BlackListNode: return "Flow_BlackListPhrase";
                default: return null;
            }
        }

        /// <summary>The literal name the node's phrase input has in the graph manifest.</summary>
        public static string PhraseLiteralName(byte node)
        {
            return node == AddBlacklistNode ? "Phrase ID" : "Phrase";
        }

        /// <summary>True for a printable ASCII text of 1 to <paramref name="maximum"/> bytes.</summary>
        public static bool IsWireText(string text, int maximum)
        {
            if (string.IsNullOrEmpty(text) || text.Length > maximum)
                return false;
            foreach (char c in text)
            {
                if (c < 0x20 || c > 0x7E)
                    return false;
            }

            return true;
        }

        public static bool TryEncodePayload(byte node, bool remove, uint nodeIndex, string graph, string phrase, ulong nonce,
            out byte[] payload)
        {
            payload = null;
            if (!BitConverter.IsLittleEndian || NodeName(node) == null || nonce == 0UL)
                return false;
            if (remove && node != AddBlacklistNode)
                return false;
            if (!IsWireText(graph, GraphBytes) || !IsWireText(phrase, PhraseBytes))
                return false;

            payload = new byte[PayloadBytes];
            int at = 0;
            payload[at++] = LayoutVersion;
            payload[at++] = node;
            payload[at++] = (byte)(remove ? 1 : 0);
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)(nodeIndex >> (8 * i));
            for (int i = 0; i < GraphBytes; i++)
                payload[at++] = i < graph.Length ? (byte)graph[i] : (byte)0;
            for (int i = 0; i < PhraseBytes; i++)
                payload[at++] = i < phrase.Length ? (byte)phrase[i] : (byte)0;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(nonce >> (8 * i));
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out byte node, out bool remove, out uint nodeIndex, out string graph,
            out string phrase, out ulong nonce)
        {
            node = 0;
            remove = false;
            nodeIndex = 0U;
            graph = string.Empty;
            phrase = string.Empty;
            nonce = 0UL;
            if (payload == null || payload.Length != PayloadBytes || payload[0] != LayoutVersion || payload[2] > 1)
                return false;

            node = payload[1];
            remove = payload[2] == 1;
            uint index = 0U;
            for (int i = 0; i < 4; i++)
                index |= (uint)payload[3 + i] << (8 * i);
            graph = ReadText(payload, 7, GraphBytes);
            phrase = ReadText(payload, 7 + GraphBytes, PhraseBytes);
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)payload[7 + GraphBytes + PhraseBytes + i] << (8 * i);

            if (!TryEncodePayload(node, remove, index, graph, phrase, value, out byte[] again) || !SameBytes(again, payload))
                return false;

            nodeIndex = index;
            nonce = value;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out bool _, out uint _, out string _, out string _, out ulong _))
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
