using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// An ordered fingerprint of the exact received item documents. It guards
    /// input identity independently of the native Item decoder's output: two
    /// different documents keep different fingerprints even if a deterministic
    /// decoder maps them to the same tree. It does not prove that a decoder
    /// faithfully materialized one unchanged document. The fingerprint hashes
    /// the primary document and every secondary slot in wire order, with a
    /// presence marker for null/empty slots and explicit UTF-8 byte lengths. It
    /// is not a canonical spelling rebuilder: raw-quoted and canonical-escaped
    /// spellings are distinct inputs, and a caller must compare the fingerprint
    /// captured from that same operation.
    /// </summary>
    internal sealed class ItemDocumentFingerprint
    {
        internal const int DigestBytes = 32;
        private const ushort FormatVersion = 1;
        private const int MaximumDocumentUtf8Bytes = 1024 * 1024;
        private const int MaximumSecondaryDocuments = 256;
        private const long MaximumTotalUtf8Bytes = 4L * 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private readonly byte[] digest;

        private ItemDocumentFingerprint(byte[] digest)
        {
            this.digest = digest;
        }

        /// <summary>
        /// Fingerprints the exact primary string and the exact ordered secondary
        /// slots. Null and empty secondary strings are both absent slots, exactly
        /// as <c>ApplyChestWgoEntry</c> treats them. No native Item is constructed
        /// and no expression is read or evaluated.
        /// </summary>
        internal static bool TryCreate(string itemJson,
            IList<string> secondaryItemJsons,
            out ItemDocumentFingerprint fingerprint, out string error)
        {
            fingerprint = null;
            error = "the received item document is absent";
            if (string.IsNullOrEmpty(itemJson)) return false;
            if (secondaryItemJsons != null &&
                secondaryItemJsons.Count > MaximumSecondaryDocuments)
            {
                error = "the received item document has too many secondary slots";
                return false;
            }

            byte[] computedDigest = null;
            try
            {
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer, Utf8, true))
                {
                    writer.Write(FormatVersion);
                    long total = 0;
                    if (!TryWriteDocument(writer, itemJson, ref total, out error))
                        return false;

                    int count = secondaryItemJsons == null ? 0 : secondaryItemJsons.Count;
                    writer.Write(count);
                    for (int i = 0; i < count; i++)
                    {
                        string secondary = secondaryItemJsons[i];
                        bool present = !string.IsNullOrEmpty(secondary);
                        writer.Write(present ? (byte)1 : (byte)0);
                        if (present &&
                            !TryWriteDocument(writer, secondary, ref total, out error))
                            return false;
                    }
                    writer.Flush();

                    using (SHA256 hash = SHA256.Create())
                        computedDigest = hash.ComputeHash(buffer.ToArray());
                }
            }
            catch (Exception)
            {
                fingerprint = null;
                error = "the received item document could not be fingerprinted";
                return false;
            }

            fingerprint = new ItemDocumentFingerprint(computedDigest);
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Compares two independently captured fingerprints. This is a content
        /// comparison of the exact document bytes, not a native Item identity.
        /// </summary>
        internal bool Matches(ItemDocumentFingerprint other)
            => other != null && SameBytes(digest, other.digest);

        /// <summary>
        /// Recomputes the fingerprint of the offered documents and compares it to
        /// the captured one. An absent, malformed or bounded-out document never
        /// matches, so a caller cannot turn a failed fingerprint into acceptance.
        /// </summary>
        internal bool Matches(string itemJson, IList<string> secondaryItemJsons)
        {
            if (!TryCreate(itemJson, secondaryItemJsons, out ItemDocumentFingerprint current,
                    out _))
                return false;
            return SameBytes(digest, current.digest);
        }

        private static bool TryWriteDocument(BinaryWriter writer, string document,
            ref long total, out string error)
        {
            int byteCount = Utf8.GetByteCount(document);
            if (byteCount <= 0 || byteCount > MaximumDocumentUtf8Bytes ||
                byteCount > MaximumTotalUtf8Bytes - total)
            {
                error = "the received item document exceeds its byte bound";
                return false;
            }
            byte[] bytes = Utf8.GetBytes(document);
            writer.Write(byteCount);
            writer.Write(bytes);
            total += byteCount;
            error = string.Empty;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
