using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Wire form of vendor.trade:lease:v1 (decision 77). A member asks the host
    /// to open, renew or close the trade window of one NPC vendor. The payload
    /// is kind (1 byte), vendor unique ID (8 bytes, little endian) and lease
    /// revision (4 bytes, little endian; zero for an open). The committed answer
    /// is code (1 byte) and revision (4 bytes). Its code is Held or Released.
    /// <para>
    /// The same token carries the decision of the sale itself (Phase A, nested
    /// inventory item 6), in two more shapes. A sale is kind 4, the vendor (8),
    /// the lease revision (4), the sale serial (4, at or above the sale floor),
    /// the digest of the member's frozen offer fingerprint (32, SHA-256), the
    /// payment (4, the float's bits), the purchased count (1: zero, or one bag)
    /// and the purchased item id (64, ASCII, zero padded). Its granted answer is
    /// the code <see cref="SaleGrantedCode"/> with the revision. A sale cancel
    /// is kind 5, the vendor (8), the lease revision (4) and the sale serial (4);
    /// it is answered Released or Refused. A lease renewal (Held) is never a
    /// sale decision.
    /// </para>
    /// </summary>
    internal static class VendorTradeLeaseWire
    {
        public const string Token = "vendor.trade:lease:v1";

        public const byte OpenKind = 1;
        public const byte RenewKind = 2;
        public const byte CloseKind = 3;

        /// <summary>The member asks the host to decide one exact sale under the lease it holds.</summary>
        public const byte SaleKind = 4;

        /// <summary>The member will not run the native commit of a granted sale; the host refunds it.</summary>
        public const byte SaleCancelKind = 5;

        /// <summary>The window kinds: kind, vendor and lease revision.</summary>
        public const int PayloadBytes = 13;

        public const int SaleCancelPayloadBytes = 1 + 8 + 4 + 4;
        public const int SaleDigestBytes = 32;
        public const int SalePayloadBytes = 1 + 8 + 4 + 4 + SaleDigestBytes + 4 + 1 + VendorSaleRules.MaximumItemIdBytes;

        /// <summary>The largest frame the token accepts: a sale.</summary>
        public const int MaximumPayloadBytes = SalePayloadBytes;

        public const int ResultBytes = 5;

        /// <summary>Committed answer: the vendor is held (open or renew) under the revision.</summary>
        public const byte HeldCode = 1;

        /// <summary>Committed answer: the trade window's lease was released.</summary>
        public const byte ReleasedCode = 2;

        /// <summary>Deterministic refusal: busy, not held, stale, expired or invalid. Nothing changed.</summary>
        public const byte RefusedCode = 3;

        /// <summary>
        /// Committed answer to a sale: the host decided this exact sale for the
        /// authenticated payer under the lease revision it names.
        /// </summary>
        public const byte SaleGrantedCode = 4;

        private const string ProducerDomain = "gkcoop.host-command.vendor-trade-lease.v1\0";

        public static bool TryEncodePayload(byte kind, long vendorUniqueId, uint revision, out byte[] payload)
        {
            payload = null;
            if ((kind != OpenKind && kind != RenewKind && kind != CloseKind) || vendorUniqueId <= 0L)
                return false;
            if (kind == OpenKind && revision != 0U)
                return false;
            if (kind != OpenKind && revision == 0U)
                return false;

            payload = new byte[PayloadBytes];
            payload[0] = kind;
            ulong id = (ulong)vendorUniqueId;
            for (int i = 0; i < 8; i++)
                payload[1 + i] = (byte)(id >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[9 + i] = (byte)(revision >> (8 * i));
            return true;
        }

        /// <summary>
        /// Reads the kind, the vendor and the lease revision of any frame the
        /// token accepts. A sale's other fields are read by its own decoder.
        /// </summary>
        public static bool TryDecodePayload(byte[] payload, out byte kind, out long vendorUniqueId, out uint revision)
        {
            kind = 0;
            vendorUniqueId = 0L;
            revision = 0U;
            if (payload == null)
                return false;
            if (payload.Length == SaleCancelPayloadBytes)
            {
                if (!TryDecodeSaleCancelPayload(payload, out vendorUniqueId, out revision, out uint _))
                    return false;
                kind = SaleCancelKind;
                return true;
            }
            if (payload.Length == SalePayloadBytes)
            {
                if (!TryDecodeSalePayload(payload, out vendorUniqueId, out revision, out uint _, out string _,
                        out float _, out string _))
                    return false;
                kind = SaleKind;
                return true;
            }
            if (payload.Length != PayloadBytes)
                return false;
            kind = payload[0];
            ulong id = 0UL;
            for (int i = 0; i < 8; i++)
                id |= (ulong)payload[1 + i] << (8 * i);
            uint rev = 0U;
            for (int i = 0; i < 4; i++)
                rev |= (uint)payload[9 + i] << (8 * i);
            if (!TryEncodePayload(kind, (long)id, rev, out byte[] again) || !SameBytes(again, payload))
                return false;
            vendorUniqueId = (long)id;
            revision = rev;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out byte _, out long _, out uint _))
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

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code, out uint revision)
        {
            code = 0;
            revision = 0U;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes || canonicalResult[0] == 0)
                return false;
            code = canonicalResult[0];
            for (int i = 0; i < 4; i++)
                revision |= (uint)canonicalResult[1 + i] << (8 * i);
            return true;
        }

        /// <summary>
        /// A sale: the vendor, the lease revision, the serial, the hex digest of
        /// the frozen offer fingerprint, the payment and the one purchased bag.
        /// An empty item id means the offer credits no bag; then the count is zero.
        /// </summary>
        public static bool TryEncodeSalePayload(
            long vendorUniqueId,
            uint revision,
            uint serial,
            string digestHex,
            float total,
            string purchasedItemId,
            out byte[] payload)
        {
            payload = null;
            string id = purchasedItemId ?? string.Empty;
            if (vendorUniqueId <= 0L || !BitConverter.IsLittleEndian || revision == 0U ||
                !VendorSaleRules.IsSaleSerial(serial) || !VendorSaleRules.IsDigest(digestHex) ||
                !VendorSaleRules.IsFinite(total) ||
                (id.Length != 0 && !VendorSaleRules.IsItemId(id)))
                return false;

            payload = new byte[SalePayloadBytes];
            int at = 0;
            payload[at++] = SaleKind;
            ulong vendor = (ulong)vendorUniqueId;
            for (int i = 0; i < 8; i++)
                payload[at++] = (byte)(vendor >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)(revision >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[at++] = (byte)(serial >> (8 * i));
            for (int i = 0; i < SaleDigestBytes; i++)
                payload[at++] = (byte)(HexValue(digestHex[2 * i]) * 16 + HexValue(digestHex[2 * i + 1]));
            byte[] bits = BitConverter.GetBytes(total);
            Buffer.BlockCopy(bits, 0, payload, at, 4);
            at += 4;
            payload[at++] = (byte)(id.Length == 0 ? 0 : 1);
            for (int i = 0; i < id.Length; i++)
                payload[at++] = (byte)id[i];
            return true;
        }

        /// <summary>Reads a sale. False for any frame that is not exactly the canonical encoding of one.</summary>
        public static bool TryDecodeSalePayload(
            byte[] payload,
            out long vendorUniqueId,
            out uint revision,
            out uint serial,
            out string digestHex,
            out float total,
            out string purchasedItemId)
        {
            vendorUniqueId = 0L;
            revision = 0U;
            serial = 0U;
            digestHex = null;
            total = 0f;
            purchasedItemId = string.Empty;
            if (payload == null || payload.Length != SalePayloadBytes || payload[0] != SaleKind)
                return false;

            ulong vendor = 0UL;
            for (int i = 0; i < 8; i++)
                vendor |= (ulong)payload[1 + i] << (8 * i);
            uint rev = 0U;
            for (int i = 0; i < 4; i++)
                rev |= (uint)payload[9 + i] << (8 * i);
            uint saleSerial = 0U;
            for (int i = 0; i < 4; i++)
                saleSerial |= (uint)payload[13 + i] << (8 * i);
            var digest = new StringBuilder(VendorSaleRules.DigestHexBytes);
            for (int i = 0; i < SaleDigestBytes; i++)
                digest.Append(payload[17 + i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            float amount = BitConverter.ToSingle(payload, 49);
            int count = payload[53];
            var id = new StringBuilder(VendorSaleRules.MaximumItemIdBytes);
            int length = 0;
            // Zero padding follows the text: a zero byte inside the name is not a canonical frame.
            while (length < VendorSaleRules.MaximumItemIdBytes && payload[54 + length] != 0)
                id.Append((char)payload[54 + length++]);
            string itemId = id.ToString();
            if (vendor > (ulong)long.MaxValue || (count == 0 ? itemId.Length != 0 : count != 1) ||
                !IsZeroPadded(payload, 54 + length))
                return false;
            if (!TryEncodeSalePayload((long)vendor, rev, saleSerial, digest.ToString(), amount, itemId,
                    out byte[] again) || !SameBytes(again, payload))
                return false;

            vendorUniqueId = (long)vendor;
            revision = rev;
            serial = saleSerial;
            digestHex = digest.ToString();
            total = amount;
            purchasedItemId = itemId;
            return true;
        }

        /// <summary>A sale cancel: the vendor, the lease revision and the serial of the granted sale.</summary>
        public static bool TryEncodeSaleCancelPayload(long vendorUniqueId, uint revision, uint serial, out byte[] payload)
        {
            payload = null;
            if (vendorUniqueId <= 0L || revision == 0U || !VendorSaleRules.IsSaleSerial(serial))
                return false;

            payload = new byte[SaleCancelPayloadBytes];
            payload[0] = SaleCancelKind;
            ulong vendor = (ulong)vendorUniqueId;
            for (int i = 0; i < 8; i++)
                payload[1 + i] = (byte)(vendor >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[9 + i] = (byte)(revision >> (8 * i));
            for (int i = 0; i < 4; i++)
                payload[13 + i] = (byte)(serial >> (8 * i));
            return true;
        }

        /// <summary>Reads a sale cancel. False for any other frame.</summary>
        public static bool TryDecodeSaleCancelPayload(
            byte[] payload, out long vendorUniqueId, out uint revision, out uint serial)
        {
            vendorUniqueId = 0L;
            revision = 0U;
            serial = 0U;
            if (payload == null || payload.Length != SaleCancelPayloadBytes || payload[0] != SaleCancelKind)
                return false;
            ulong vendor = 0UL;
            for (int i = 0; i < 8; i++)
                vendor |= (ulong)payload[1 + i] << (8 * i);
            uint rev = 0U;
            for (int i = 0; i < 4; i++)
                rev |= (uint)payload[9 + i] << (8 * i);
            uint saleSerial = 0U;
            for (int i = 0; i < 4; i++)
                saleSerial |= (uint)payload[13 + i] << (8 * i);
            if (vendor > (ulong)long.MaxValue ||
                !TryEncodeSaleCancelPayload((long)vendor, rev, saleSerial, out byte[] again) ||
                !SameBytes(again, payload))
                return false;

            vendorUniqueId = (long)vendor;
            revision = rev;
            serial = saleSerial;
            return true;
        }

        public static byte[] EncodeAnswer(byte code, uint revision)
        {
            var result = new byte[ResultBytes];
            result[0] = code;
            for (int i = 0; i < 4; i++)
                result[1 + i] = (byte)(revision >> (8 * i));
            return result;
        }

        private static int HexValue(char c) => c <= '9' ? c - '0' : c - 'a' + 10;

        private static bool IsZeroPadded(byte[] payload, int from)
        {
            for (int i = from; i < payload.Length; i++)
                if (payload[i] != 0)
                    return false;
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
