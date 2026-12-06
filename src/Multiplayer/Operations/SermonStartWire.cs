using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of sermon.start:v1, layout version 2 (decision 78). Byte 0 is the
    /// layout version (2). Byte 1 is the kind: Start asks whether a press may run
    /// the ordinary sermon; Abandon gives back a start the member could not run;
    /// Begun says the member's replay ran, so the start can no longer be given back.
    /// Then the altar's unique ID (8 bytes, little endian), the press nonce (16
    /// bytes, never all zero, one per press) and two length-prefixed ASCII texts:
    /// the zone ID and the selected prayer's craft ID (each 1 through 48 bytes).
    /// Abandon and Begun repeat the fields of their start, so they name its
    /// operation. The committed answer is one code byte.
    /// </summary>
    internal static class SermonStartWire
    {
        public const string Token = "sermon.start:v1";

        public const byte LayoutVersion = 2;
        public const byte StartKind = 1;
        public const byte AbandonKind = 2;
        public const byte BegunKind = 3;

        public const int NonceBytes = 16;
        public const int MaximumTextBytes = 48;
        public const int HeaderBytes = 2 + 8 + NonceBytes;
        public const int MaximumPayloadBytes = HeaderBytes + 1 + MaximumTextBytes + 1 + MaximumTextBytes;
        public const int ResultBytes = 1;

        /// <summary>Committed answer: this start is the sermon of the week, and it runs on the member's game.</summary>
        public const byte AcceptedCode = 1;

        /// <summary>Deterministic refusal: another sermon in this church is under way.</summary>
        public const byte UnderWayCode = 2;

        /// <summary>Deterministic refusal: the campaign's sermon for this bishop week is already spent.</summary>
        public const byte WeekSpentCode = 3;

        /// <summary>Deterministic refusal: the press is not a valid start (stale, foreign, repeated or invalid).</summary>
        public const byte RefusedCode = 4;

        /// <summary>Committed answer: the host gave the week back for an abandoned start, and its flag is clear again.</summary>
        public const byte RestoredCode = 5;

        /// <summary>Deterministic refusal: an abandon that changes nothing (foreign, stale, repeated, after the hold or after the run).</summary>
        public const byte IgnoredCode = 6;

        /// <summary>Committed answer: the host noted that the member's sermon has run. Nothing changed.</summary>
        public const byte RecordedCode = 7;

        private const string ProducerDomain = "gkcoop.host-command.sermon-start.v1\0";

        public static bool TryEncodePayload(
            byte kind,
            long altarUniqueId,
            byte[] nonce,
            string zoneId,
            string prayerCraftId,
            out byte[] payload)
        {
            payload = null;
            if ((kind != StartKind && kind != AbandonKind && kind != BegunKind) ||
                altarUniqueId <= 0L || nonce == null || nonce.Length != NonceBytes || IsAllZero(nonce) ||
                !IsText(zoneId) || !IsText(prayerCraftId))
                return false;

            byte[] zone = Encoding.ASCII.GetBytes(zoneId);
            byte[] prayer = Encoding.ASCII.GetBytes(prayerCraftId);
            payload = new byte[HeaderBytes + 1 + zone.Length + 1 + prayer.Length];
            payload[0] = LayoutVersion;
            payload[1] = kind;
            ulong id = (ulong)altarUniqueId;
            for (int i = 0; i < 8; i++)
                payload[2 + i] = (byte)(id >> (8 * i));
            Buffer.BlockCopy(nonce, 0, payload, 10, NonceBytes);
            int offset = HeaderBytes;
            payload[offset++] = (byte)zone.Length;
            Buffer.BlockCopy(zone, 0, payload, offset, zone.Length);
            offset += zone.Length;
            payload[offset++] = (byte)prayer.Length;
            Buffer.BlockCopy(prayer, 0, payload, offset, prayer.Length);
            return true;
        }

        /// <summary>
        /// Decodes one payload and refuses any byte string that is not the
        /// canonical encoding of its own fields, including another layout version.
        /// </summary>
        public static bool TryDecodePayload(
            byte[] payload,
            out byte kind,
            out long altarUniqueId,
            out byte[] nonce,
            out string zoneId,
            out string prayerCraftId)
        {
            kind = 0;
            altarUniqueId = 0L;
            nonce = null;
            zoneId = null;
            prayerCraftId = null;
            if (payload == null || payload.Length < HeaderBytes + 2 || payload.Length > MaximumPayloadBytes ||
                payload[0] != LayoutVersion)
                return false;

            ulong id = 0UL;
            for (int i = 0; i < 8; i++)
                id |= (ulong)payload[2 + i] << (8 * i);
            var pressNonce = new byte[NonceBytes];
            Buffer.BlockCopy(payload, 10, pressNonce, 0, NonceBytes);
            int offset = HeaderBytes;
            int zoneLength = payload[offset++];
            if (zoneLength < 1 || zoneLength > MaximumTextBytes || offset + zoneLength + 1 > payload.Length)
                return false;
            string zone = Encoding.ASCII.GetString(payload, offset, zoneLength);
            offset += zoneLength;
            int prayerLength = payload[offset++];
            if (prayerLength < 1 || prayerLength > MaximumTextBytes || offset + prayerLength != payload.Length)
                return false;
            string prayer = Encoding.ASCII.GetString(payload, offset, prayerLength);

            if (!TryEncodePayload(payload[1], (long)id, pressNonce, zone, prayer, out byte[] again) ||
                !SameBytes(again, payload))
                return false;
            kind = payload[1];
            altarUniqueId = (long)id;
            nonce = pressNonce;
            zoneId = zone;
            prayerCraftId = prayer;
            return true;
        }

        /// <summary>
        /// The canonical start payload that names the same press as a payload of any kind.
        /// Abandon and Begun use it to find the start they refer to.
        /// </summary>
        public static bool TryStartFormOf(byte[] canonicalPayload, out byte[] startPayload)
        {
            startPayload = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out long altar, out byte[] nonce,
                    out string zone, out string prayer))
                return false;
            return TryEncodePayload(StartKind, altar, nonce, zone, prayer, out startPayload);
        }

        /// <summary>
        /// The trigger identity of one message, from its canonical payload. The
        /// same message resent has the same identity, so the host answers it once.
        /// </summary>
        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            return TryDeriveDigest(canonicalPayload, out byte[] digest) &&
                ActorOperationTriggerIdentity.TryCreate(Token, digest, out expected, out ActorOperationFailure _);
        }

        /// <summary>
        /// The operation ID of the press a payload names: the first eight bytes of the
        /// digest of its start form, little endian, never zero. A start and the
        /// abandon or begun that refer to it share one operation ID.
        /// </summary>
        public static bool TryDeriveOperationId(byte[] canonicalPayload, out ulong operationId)
        {
            operationId = 0UL;
            if (!TryStartFormOf(canonicalPayload, out byte[] start) || !TryDeriveDigest(start, out byte[] digest))
                return false;
            for (int i = 0; i < 8; i++)
                operationId |= (ulong)digest[i] << (8 * i);
            if (operationId == 0UL)
                operationId = 1UL;
            return true;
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

        private static bool TryDeriveDigest(byte[] canonicalPayload, out byte[] digest)
        {
            digest = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out long _, out byte[] _, out string _, out string _))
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
    }
}
