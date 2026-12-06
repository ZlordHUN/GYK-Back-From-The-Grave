using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of tavern.settlement:v1, layout version 1 (notes FG, decisions 77, 96 and 102). A member asks the
    /// host to settle one tavern cashbox or one tavern event report, to keep the lease of an open window, or to give
    /// back the lease of a window that has closed. Byte 0 is the layout version (1). Byte 1 is the kind: Cashbox,
    /// EventReport, Renew or Close. Then the target's unique ID (8 bytes, little endian; the cashbox for Cashbox, the barmen for
    /// EventReport), the lease revision (4 bytes, little endian; zero for a settlement, the granted revision for a
    /// renew or a close), the event ID (32 bytes, ASCII, zero padded; zero for Cashbox, Renew and Close), and the
    /// settlement nonce (8 bytes, little endian, one per window open; zero for a renew or a close).
    /// </summary>
    /// <remarks>
    /// The committed answer is code (1 byte), revision (4 bytes, little endian) and the settled amount (4 bytes,
    /// the float's IEEE bits, little endian). The code is Granted, Released or Refused. A refusal changes nothing.
    /// </remarks>
    internal static class TavernSettlementWire
    {
        public const string Token = "tavern.settlement:v1";

        public const byte LayoutVersion = 1;

        public const byte CashboxKind = 1;
        public const byte EventReportKind = 2;
        public const byte CloseKind = 3;
        public const byte RenewKind = 4;

        public const int EventIdBytes = 32;
        public const int PayloadBytes = 1 + 1 + 8 + 4 + EventIdBytes + 8;
        public const int ResultBytes = 1 + 4 + 4;

        /// <summary>Committed answer: the settlement ran once (or is answered from its record), the lease is held.</summary>
        public const byte GrantedCode = 1;

        /// <summary>Committed answer: the window's lease was given back.</summary>
        public const byte ReleasedCode = 2;

        /// <summary>Deterministic refusal: busy, unknown target, invalid or stale. Nothing changed.</summary>
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.tavern-settlement.v1\0";

        public static bool IsSettlementKind(byte kind)
        {
            return kind == CashboxKind || kind == EventReportKind;
        }

        /// <summary>True for an event ID the wire can carry: 1 to 32 bytes of lower-case ASCII letters, digits and underscores.</summary>
        public static bool IsWireEventId(string eventId)
        {
            if (string.IsNullOrEmpty(eventId) || eventId.Length > EventIdBytes)
                return false;
            foreach (char c in eventId)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok)
                    return false;
            }

            return true;
        }

        public static bool TryEncodePayload(
            byte kind,
            long targetUniqueId,
            uint revision,
            string eventId,
            ulong nonce,
            out byte[] payload)
        {
            payload = null;
            if (targetUniqueId <= 0L || !BitConverter.IsLittleEndian)
                return false;
            string id = eventId ?? string.Empty;
            if (kind == CashboxKind)
            {
                if (id.Length != 0 || revision != 0U || nonce == 0UL)
                    return false;
            }
            else if (kind == EventReportKind)
            {
                if (!IsWireEventId(id) || revision != 0U || nonce == 0UL)
                    return false;
            }
            else if (kind == CloseKind || kind == RenewKind)
            {
                if (id.Length != 0 || revision == 0U || nonce != 0UL)
                    return false;
            }
            else
            {
                return false;
            }

            payload = new byte[PayloadBytes];
            int at = 0;
            payload[at++] = LayoutVersion;
            payload[at++] = kind;
            ulong target = (ulong)targetUniqueId;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(target >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)(revision >> (8 * i));
            for (int i = 0; i < EventIdBytes; i++)
                payload[at++] = i < id.Length ? (byte)id[i] : (byte)0;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(nonce >> (8 * i));
            return true;
        }

        public static bool TryDecodePayload(
            byte[] payload,
            out byte kind,
            out long targetUniqueId,
            out uint revision,
            out string eventId,
            out ulong nonce)
        {
            kind = 0;
            targetUniqueId = 0L;
            revision = 0U;
            eventId = string.Empty;
            nonce = 0UL;
            if (payload == null || payload.Length != PayloadBytes || payload[0] != LayoutVersion)
                return false;

            kind = payload[1];
            ulong target = 0UL;
            for (int i = 0; i < 8; i++)
                target |= (ulong)payload[2 + i] << (8 * i);
            uint rev = 0U;
            for (int i = 0; i < 4; i++)
                rev |= (uint)payload[10 + i] << (8 * i);
            var text = new StringBuilder();
            for (int i = 0; i < EventIdBytes; i++)
            {
                byte b = payload[14 + i];
                if (b == 0)
                    break;
                text.Append((char)b);
            }

            ulong nonceValue = 0UL;
            for (int i = 0; i < 8; i++)
                nonceValue |= (ulong)payload[14 + EventIdBytes + i] << (8 * i);

            string id = text.ToString();
            if (target > (ulong)long.MaxValue)
                return false;
            if (!TryEncodePayload(kind, (long)target, rev, id, nonceValue, out byte[] again) || !SameBytes(again, payload))
                return false;

            targetUniqueId = (long)target;
            revision = rev;
            eventId = id;
            nonce = nonceValue;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out long _, out uint _, out string _, out ulong _))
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

        public static byte[] EncodeAnswer(byte code, uint revision, float amount)
        {
            var result = new byte[ResultBytes];
            result[0] = code;
            for (int i = 0; i < 4; i++)
                result[1 + i] = (byte)(revision >> (8 * i));
            byte[] bits = BitConverter.GetBytes(amount);
            Buffer.BlockCopy(bits, 0, result, 5, 4);
            return result;
        }

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code, out uint revision, out float amount)
        {
            code = 0;
            revision = 0U;
            amount = 0f;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes || canonicalResult[0] == 0 || !BitConverter.IsLittleEndian)
                return false;
            code = canonicalResult[0];
            for (int i = 0; i < 4; i++)
                revision |= (uint)canonicalResult[1 + i] << (8 * i);
            amount = BitConverter.ToSingle(canonicalResult, 5);
            return true;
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
