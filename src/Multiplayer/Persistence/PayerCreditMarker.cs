using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Why a payer-credit marker was refused.</summary>
    public enum PayerCreditMarkerFailure : byte
    {
        None = 0,
        Malformed = 1,
        TooManyIds = 2,
        Unsorted = 3,
        Duplicate = 4,
        EmptyId = 5,
        Full = 6
    }

    /// <summary>
    /// The custody ids a payer's own character has been credited for (Phase A WP-6 stage 2, format 19). It lives in
    /// the payer's character record, so a refund is applied once even across a restart: the credit and this marker
    /// are written in one profile write. It is an immutable, strictly ascending set of non-empty ids, at most
    /// <see cref="MaximumIds"/>. Each id is 16 bytes, RFC 4122 big-endian (the hexadecimal text of
    /// <c>Guid.ToString("N")</c>), so byte order and text order agree. Decoding is strict: an unsorted list, a
    /// duplicate, an empty id, a count past the cap, a short frame or a trailing byte is refused, never repaired.
    /// <para>
    /// The cap bounds the profile size (64 KiB of ids at most). It is not pruned in this format: removing an id would
    /// allow a second credit, so pruning waits for a host retire signal (WP-6 sub-slice iv). At the cap a new credit
    /// fails closed. A format-17 or format-18 record has no marker and reads as <see cref="Empty"/>.
    /// </para>
    /// </summary>
    public sealed class PayerCreditMarker
    {
        public const int MaximumIds = 4096;
        public const int IdBytes = 16;

        /// <summary>The marker of a record that has no credits: a two-byte zero count on the wire.</summary>
        public static readonly PayerCreditMarker Empty = new PayerCreditMarker(new Guid[0]);

        private readonly Guid[] ids;

        private PayerCreditMarker(Guid[] ids)
        {
            this.ids = ids;
        }

        public int Count => ids.Length;

        public Guid GetId(int index) => ids[index];

        public bool Contains(Guid id)
        {
            for (int i = 0; i < ids.Length; i++)
                if (ids[i] == id) return true;
            return false;
        }

        /// <summary>Builds a marker from ids in any order. An empty id, a duplicate or a list past the cap is refused.</summary>
        public static bool TryCreate(IList<Guid> source, out PayerCreditMarker marker, out PayerCreditMarkerFailure failure)
        {
            marker = null;
            failure = PayerCreditMarkerFailure.Malformed;
            if (source == null) return false;
            if (source.Count > MaximumIds)
            {
                failure = PayerCreditMarkerFailure.TooManyIds;
                return false;
            }
            var sorted = new Guid[source.Count];
            for (int i = 0; i < sorted.Length; i++)
            {
                if (source[i] == Guid.Empty)
                {
                    failure = PayerCreditMarkerFailure.EmptyId;
                    return false;
                }
                sorted[i] = source[i];
            }
            Array.Sort(sorted, CompareIds);
            for (int i = 1; i < sorted.Length; i++)
            {
                if (CompareIds(sorted[i - 1], sorted[i]) != 0) continue;
                failure = PayerCreditMarkerFailure.Duplicate;
                return false;
            }
            marker = new PayerCreditMarker(sorted);
            failure = PayerCreditMarkerFailure.None;
            return true;
        }

        /// <summary>The same marker with one more id, or false when the id is already there, empty, or the marker is full.</summary>
        public bool TryWithCredit(Guid custodyId, out PayerCreditMarker marker, out PayerCreditMarkerFailure failure)
        {
            marker = null;
            if (custodyId == Guid.Empty)
            {
                failure = PayerCreditMarkerFailure.EmptyId;
                return false;
            }
            if (Contains(custodyId))
            {
                failure = PayerCreditMarkerFailure.Duplicate;
                return false;
            }
            if (ids.Length >= MaximumIds)
            {
                failure = PayerCreditMarkerFailure.Full;
                return false;
            }
            var grown = new List<Guid>(ids) { custodyId };
            return TryCreate(grown, out marker, out failure);
        }

        /// <summary>The same marker without one id (WP-6 pruning, after the host's retire). False when the id is absent.</summary>
        public bool TryWithout(Guid custodyId, out PayerCreditMarker marker)
        {
            marker = null;
            if (custodyId == Guid.Empty || !Contains(custodyId)) return false;
            var shrunk = new List<Guid>(ids);
            shrunk.Remove(custodyId);
            return TryCreate(shrunk, out marker, out _);
        }

        /// <summary>Exact encoding: a UInt16 count, then the ids in ascending order.</summary>
        public static bool TryEncode(PayerCreditMarker marker, out byte[] bytes)
        {
            bytes = null;
            if (marker == null) return false;
            var encoded = new byte[2 + marker.Count * IdBytes];
            encoded[0] = (byte)(marker.Count & 0xFF);
            encoded[1] = (byte)((marker.Count >> 8) & 0xFF);
            for (int i = 0; i < marker.Count; i++)
                Buffer.BlockCopy(IdToBytes(marker.GetId(i)), 0, encoded, 2 + i * IdBytes, IdBytes);
            bytes = encoded;
            return true;
        }

        /// <summary>Strict decoding: the frame must be exactly the canonical encoding of its content.</summary>
        public static bool TryDecode(byte[] bytes, out PayerCreditMarker marker, out PayerCreditMarkerFailure failure)
        {
            marker = null;
            failure = PayerCreditMarkerFailure.Malformed;
            if (bytes == null || bytes.Length < 2) return false;
            int count = bytes[0] | (bytes[1] << 8);
            if (count > MaximumIds)
            {
                failure = PayerCreditMarkerFailure.TooManyIds;
                return false;
            }
            if (bytes.Length != 2 + count * IdBytes) return false;
            var list = new Guid[count];
            for (int i = 0; i < count; i++)
            {
                var raw = new byte[IdBytes];
                Buffer.BlockCopy(bytes, 2 + i * IdBytes, raw, 0, IdBytes);
                list[i] = BytesToId(raw);
                if (list[i] == Guid.Empty)
                {
                    failure = PayerCreditMarkerFailure.EmptyId;
                    return false;
                }
                if (i > 0 && CompareIds(list[i - 1], list[i]) >= 0)
                {
                    failure = CompareIds(list[i - 1], list[i]) == 0
                        ? PayerCreditMarkerFailure.Duplicate
                        : PayerCreditMarkerFailure.Unsorted;
                    return false;
                }
            }
            marker = new PayerCreditMarker(list);
            failure = PayerCreditMarkerFailure.None;
            return true;
        }

        /// <summary>Writes the marker into a profile body. A null marker writes the empty marker.</summary>
        public static void WriteTo(BinaryWriter writer, PayerCreditMarker marker)
        {
            PayerCreditMarker value = marker ?? Empty;
            if (!TryEncode(value, out byte[] bytes))
                throw new InvalidDataException("payer-credit marker cannot be encoded");
            writer.Write(bytes);
        }

        /// <summary>Reads one marker from a profile body, refusing any content <see cref="TryDecode"/> would refuse.</summary>
        public static PayerCreditMarker ReadFrom(BinaryReader reader)
        {
            int count = reader.ReadUInt16();
            if (count > MaximumIds)
                throw new InvalidDataException("payer-credit marker exceeds its bound");
            var frame = new byte[2 + count * IdBytes];
            frame[0] = (byte)(count & 0xFF);
            frame[1] = (byte)((count >> 8) & 0xFF);
            byte[] body = reader.ReadBytes(count * IdBytes);
            if (body.Length != count * IdBytes)
                throw new InvalidDataException("payer-credit marker is truncated");
            Buffer.BlockCopy(body, 0, frame, 2, body.Length);
            if (!TryDecode(frame, out PayerCreditMarker marker, out _))
                throw new InvalidDataException("payer-credit marker is not canonical");
            return marker;
        }

        /// <summary>Order of the ids as they are written: the big-endian bytes compare like the text does.</summary>
        internal static int CompareIds(Guid left, Guid right) =>
            string.CompareOrdinal(left.ToString("N"), right.ToString("N"));

        private static byte[] IdToBytes(Guid id)
        {
            string hex = id.ToString("N");
            var bytes = new byte[IdBytes];
            for (int i = 0; i < IdBytes; i++)
                bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return bytes;
        }

        private static Guid BytesToId(byte[] bytes)
        {
            var hex = new System.Text.StringBuilder(IdBytes * 2);
            for (int i = 0; i < IdBytes; i++) hex.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return new Guid(hex.ToString());
        }
    }
}
