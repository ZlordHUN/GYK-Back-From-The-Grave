using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded, last-arrival visual deltas. The caller owns the exact avatar
    /// lifetime; this buffer never resolves a player or applies native state.
    /// </summary>
    internal sealed class DeferredPlayerVisualBuffer
    {
        // Payload v3 fixed fields plus the maximum bounded carry/drop-id bytes.
        // Carry itself is retained separately in the avatar's sequence cursor.
        private const int HeaderBytes = 1 + 8 + 4 + 4 + 2 + 256 + 2 + 32 + 2;
        private readonly int maxEntries;
        private readonly int maxPayloadBytes;
        private Dictionary<ulong, Delta> deltas = new Dictionary<ulong, Delta>();
        private long nextOrder;
        private long scaleOrder;
        private float characterScaleX;
        private bool hasSnapshot;

        private sealed class Delta
        {
            public ulong Key;
            public string Value;
            public int Bytes;
            public long Order;
        }

        internal DeferredPlayerVisualBuffer(int maxEntries, int maxPayloadBytes)
        {
            if (maxEntries < 1 || maxPayloadBytes < HeaderBytes)
                throw new ArgumentOutOfRangeException();
            this.maxEntries = maxEntries;
            this.maxPayloadBytes = maxPayloadBytes;
        }

        internal int Count => deltas.Count;
        internal int EncodedBytes { get; private set; } = HeaderBytes;

        internal bool TryMerge(float scaleX, IList<string> entries)
        {
            if (float.IsNaN(scaleX) || float.IsInfinity(scaleX) ||
                (entries != null && entries.Count > maxEntries))
                return false;

            var incoming = new List<Delta>(entries?.Count ?? 0);
            int incomingBytes = HeaderBytes;
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    string value = entries[i];
                    if (string.IsNullOrEmpty(value) || value.Length > maxPayloadBytes ||
                        !TryGetKey(value, out ulong key))
                        return false;
                    int bytes = Encoding.UTF8.GetByteCount(value);
                    bytes += 2; // v2 UTF8 strings have an unsigned-short byte count.
                    if (bytes > maxPayloadBytes - incomingBytes)
                        return false;
                    incomingBytes += bytes;
                    incoming.Add(new Delta { Key = key, Value = value, Bytes = bytes });
                }
            }

            if (nextOrder > long.MaxValue - incoming.Count - 1L)
                return false;
            var staged = new Dictionary<ulong, Delta>(deltas);
            int stagedBytes = EncodedBytes;
            long order = nextOrder + 1;
            long stagedScaleOrder = order;
            for (int i = 0; i < incoming.Count; i++)
            {
                Delta delta = incoming[i];
                if (staged.TryGetValue(delta.Key, out Delta previous))
                    stagedBytes -= previous.Bytes;
                delta.Order = ++order;
                staged[delta.Key] = delta;
                stagedBytes += delta.Bytes;
            }
            if (staged.Count > maxEntries || stagedBytes > maxPayloadBytes)
                return false;

            deltas = staged;
            EncodedBytes = stagedBytes;
            nextOrder = order;
            scaleOrder = stagedScaleOrder;
            characterScaleX = scaleX;
            hasSnapshot = true;
            return true;
        }

        internal bool TryTake(out float scaleX, out List<string> entries, out int scaleIndex)
        {
            scaleX = characterScaleX;
            entries = null;
            scaleIndex = 0;
            if (!hasSnapshot)
                return false;

            var ordered = new List<Delta>(deltas.Values);
            ordered.Sort((left, right) => left.Order.CompareTo(right.Order));
            entries = new List<string>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                entries.Add(ordered[i].Value);
                if (ordered[i].Order < scaleOrder)
                    scaleIndex++;
            }
            Clear();
            return true;
        }

        internal void Clear()
        {
            deltas.Clear();
            EncodedBytes = HeaderBytes;
            nextOrder = 0;
            scaleOrder = 0;
            characterScaleX = 1f;
            hasSnapshot = false;
        }

        /// <summary>
        /// The identity of one raw delta: the hashed hierarchy path plus whether
        /// it is a transform or a sprite entry. Shared with
        /// <c>PlayerVisualDeltaCursor</c> so that sequencing and deferral can
        /// never disagree about which entries replace each other.
        /// </summary>
        internal static bool TryGetKey(string value, out ulong key)
        {
            key = 0;
            bool transform = value.StartsWith("T:", StringComparison.Ordinal);
            int start = transform ? 2 : 0;
            int separator = value.IndexOf(':', start);
            if (separator <= start ||
                !uint.TryParse(value.Substring(start, separator - start),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hash))
                return false;
            key = ((ulong)hash << 1) | (transform ? 1UL : 0UL);
            return true;
        }
    }
}
