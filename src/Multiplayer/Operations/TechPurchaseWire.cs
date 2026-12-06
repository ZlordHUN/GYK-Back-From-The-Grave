using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The wire form of <c>technology.purchase:v1</c>: the request payload,
    /// the trigger identity derived from it, and the one-byte answer. It is
    /// pure, so the portable suites can pin it without the host composition.
    /// </summary>
    internal static class TechPurchaseCodec
    {
        public const string PurchaseToken = "technology.purchase:v1";

        /// <summary>The answer code of an accepted purchase. It is the only code below <see cref="RefusalCodeBase"/>.</summary>
        public const byte AcceptedCode = 1;

        /// <summary>
        /// A refusal's code is this base plus the planner's refusal value, so a
        /// refusal can never read as an acceptance (the planner's first refusal
        /// is 1, the same as <see cref="AcceptedCode"/>).
        /// </summary>
        public const byte RefusalCodeBase = 16;

        public const int MaximumTechnologyIdBytes = 256;
        public const int MaximumKeyBytes = 32;
        public const int ResultBytes = 1;

        /// <summary>
        /// A purchase's payload: the technology identifier with its length, the
        /// number of price entries, and each entry with its key and its bits.
        /// </summary>
        public const int PayloadBound = 2 + MaximumTechnologyIdBytes + 1 +
            TechnologyPrice.MaximumEntries * (1 + MaximumKeyBytes + 4);

        private const string ProducerDomain = "gkcoop.host-command.technology-purchase.v1\0";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool TryEncodePayload(string technologyId, TechnologyPrice price, out byte[] payload)
        {
            payload = null;
            if (price == null || !TechLegacyEventLane.IsBoundedIdentifier(technologyId))
                return false;

            int idBytes;
            try
            {
                idBytes = StrictUtf8.GetByteCount(technologyId);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (idBytes > MaximumTechnologyIdBytes)
                return false;

            var entries = new List<byte[]>();
            int total = 2 + idBytes + 1;
            for (int index = 0; index < price.Count; index++)
            {
                TechnologyPriceEntry entry = price[index];
                int keyBytes;
                try
                {
                    keyBytes = StrictUtf8.GetByteCount(entry.Key);
                }
                catch (ArgumentException)
                {
                    return false;
                }

                if (keyBytes < 1 || keyBytes > MaximumKeyBytes)
                    return false;
                var bytes = new byte[1 + keyBytes + 4];
                bytes[0] = (byte)keyBytes;
                StrictUtf8.GetBytes(entry.Key, 0, entry.Key.Length, bytes, 1);
                WriteUInt32(bytes, 1 + keyBytes, unchecked((uint)entry.ValueBits));
                entries.Add(bytes);
                total += bytes.Length;
            }

            var result = new byte[total];
            int position = 0;
            result[position++] = (byte)(idBytes & 0xff);
            result[position++] = (byte)((idBytes >> 8) & 0xff);
            position += StrictUtf8.GetBytes(technologyId, 0, technologyId.Length, result, position);
            result[position++] = (byte)entries.Count;
            foreach (byte[] bytes in entries)
            {
                Buffer.BlockCopy(bytes, 0, result, position, bytes.Length);
                position += bytes.Length;
            }

            payload = result;
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out string technologyId, out TechnologyPrice price)
        {
            technologyId = null;
            price = null;
            if (payload == null || payload.Length < 3 || payload.Length > PayloadBound)
                return false;

            int position = 0;
            int idBytes = payload[position] | (payload[position + 1] << 8);
            position += 2;
            if (idBytes < 1 || idBytes > MaximumTechnologyIdBytes || position + idBytes + 1 > payload.Length)
                return false;

            try
            {
                technologyId = StrictUtf8.GetString(payload, position, idBytes);
            }
            catch (ArgumentException)
            {
                return false;
            }

            position += idBytes;
            if (!TechLegacyEventLane.IsBoundedIdentifier(technologyId))
                return false;

            int count = payload[position++];
            if (count > TechnologyPrice.MaximumEntries)
                return false;

            var keys = new List<string>(count);
            var values = new List<float>(count);
            for (int index = 0; index < count; index++)
            {
                if (position + 1 > payload.Length)
                    return false;
                int keyBytes = payload[position++];
                if (keyBytes < 1 || keyBytes > MaximumKeyBytes || position + keyBytes + 4 > payload.Length)
                    return false;
                string key;
                try
                {
                    key = StrictUtf8.GetString(payload, position, keyBytes);
                }
                catch (ArgumentException)
                {
                    return false;
                }

                position += keyBytes;
                int bits = unchecked((int)ReadUInt32(payload, position));
                position += 4;
                float value = TechnologyPrice.BitsToSingle(bits);
                if (float.IsNaN(value) || float.IsInfinity(value))
                    return false;
                keys.Add(key);
                values.Add(value);
            }

            if (position != payload.Length || !TechnologyPrice.TryCreate(keys, values, out price))
            {
                technologyId = null;
                price = null;
                return false;
            }

            return true;
        }


        public static bool TryDeriveTrigger(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out string _, out TechnologyPrice _))
                return false;

            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(PurchaseToken);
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

            return ActorOperationTriggerIdentity.TryCreate(PurchaseToken, digest, out expected,
                out ActorOperationFailure _);
        }


        /// <summary>The answer code of a canonical result, or false when the result is not one.</summary>
        /// <summary>The refusal a code names, or the planner's zero when the code is not a refusal.</summary>
        public static TechnologyUnlockRefusal RefusalOf(byte code)
        {
            if (code <= RefusalCodeBase)
                return TechnologyUnlockRefusal.None;
            int value = code - RefusalCodeBase;
            return value <= (int)TechnologyUnlockRefusal.MalformedInput
                ? (TechnologyUnlockRefusal)value
                : TechnologyUnlockRefusal.None;
        }

        /// <summary>The answer code of a canonical result, or false when the result is not one.</summary>
        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes)
                return false;
            code = canonicalResult[0];
            return code != 0;
        }

        private static void WriteUInt32(byte[] bytes, int position, uint value)
        {
            for (int shift = 0; shift < 32; shift += 8)
                bytes[position++] = (byte)((value >> shift) & 0xff);
        }

        private static uint ReadUInt32(byte[] bytes, int position)
        {
            return unchecked((uint)(bytes[position] | (bytes[position + 1] << 8) |
                (bytes[position + 2] << 16) | (bytes[position + 3] << 24)));
        }
    }

    /// <summary>
    /// The buyer's side of a purchase, kept apart from the game so the rule
    /// can be tested. A press starts a purchase for one technology and one
    /// intent; while it is pending, another press for that technology starts
    /// nothing. The answer for an intent is applied once: an accepting answer
    /// is the only thing that yields a debit, and a second answer, or an answer
    /// for an intent that is not pending, yields none.
    /// </summary>
    internal sealed class TechPurchaseBuyerLedger
    {
        public const int IntentBytes = 16;

        private sealed class Pending
        {
            internal byte[] Intent;
            internal TechnologyPrice Price;
        }

        private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>(StringComparer.Ordinal);

        public int PendingCount => pending.Count;

        public bool IsPending(string technologyId)
        {
            return technologyId != null && pending.ContainsKey(technologyId);
        }

        /// <summary>Start a purchase. False when one is already pending for this technology, or the intent is not one.</summary>
        public bool TryBegin(string technologyId, byte[] intent, TechnologyPrice price)
        {
            if (string.IsNullOrEmpty(technologyId) || price == null || intent == null ||
                intent.Length != IntentBytes || pending.ContainsKey(technologyId))
                return false;

            pending[technologyId] = new Pending { Intent = (byte[])intent.Clone(), Price = price };
            return true;
        }

        /// <summary>Forget a pending purchase whose request could not be sent.</summary>
        public void Cancel(string technologyId)
        {
            if (technologyId != null)
                pending.Remove(technologyId);
        }

        /// <summary>
        /// Take the answer for one intent. It is consumed on the first call, so
        /// a repeated answer returns false with no price. The price is returned
        /// only for an accepting answer.
        /// </summary>
        public bool TryComplete(string technologyId, byte[] intent, bool accepted, out TechnologyPrice debit)
        {
            debit = null;
            if (technologyId == null || intent == null || !pending.TryGetValue(technologyId, out Pending entry) ||
                !SameBytes(entry.Intent, intent))
                return false;

            pending.Remove(technologyId);
            if (accepted)
                debit = entry.Price;
            return true;
        }

        /// <summary>Drop everything, at session end.</summary>
        public void Clear()
        {
            pending.Clear();
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                    return false;
            }

            return true;
        }
    }
}
