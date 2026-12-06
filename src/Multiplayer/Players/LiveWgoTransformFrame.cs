using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>One live world-object transform entry: an object and its position.</summary>
    internal struct LiveWgoTransformEntry
    {
        internal long UniqueId;
        internal float X, Y, Z;
    }

    /// <summary>
    /// The live world-object transform frame, payload version 1: the version,
    /// the host's batch sequence, the entry count and that many entries of an
    /// object's unique id and its x, y and z. The reader is strict: a frame of
    /// another version, with sequence 0, with more entries than a sender writes
    /// or with any length other than exactly its entries is refused whole. An
    /// entry whose position is not finite is left out, and the rest of the frame
    /// applies.
    /// </summary>
    internal static class LiveWgoTransformCodec
    {
        internal const byte PayloadVersion = 1;
        internal const int MaxEntries = 48;
        internal const int HeaderBytes = sizeof(byte) + sizeof(uint) + sizeof(ushort);
        internal const int EntryBytes = sizeof(long) + 3 * sizeof(float);

        /// <summary>Writes at most <see cref="MaxEntries"/> entries, as the host sends them.</summary>
        internal static byte[] Encode(uint sequence, IList<LiveWgoTransformEntry> entries)
        {
            int count = Math.Min(entries?.Count ?? 0, MaxEntries);
            using (var stream = new MemoryStream(HeaderBytes + count * EntryBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(PayloadVersion);
                writer.Write(sequence);
                writer.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    LiveWgoTransformEntry entry = entries[i];
                    writer.Write(entry.UniqueId);
                    writer.Write(entry.X);
                    writer.Write(entry.Y);
                    writer.Write(entry.Z);
                }
                writer.Flush();
                return stream.ToArray();
            }
        }

        /// <summary>
        /// Reads a whole frame. <paramref name="skipped"/> counts the entries
        /// left out because their position is not finite.
        /// </summary>
        internal static bool TryDecode(byte[] payload, out uint sequence,
            out List<LiveWgoTransformEntry> entries, out int skipped)
        {
            sequence = 0U;
            entries = null;
            skipped = 0;
            if (payload == null || payload.Length < HeaderBytes) return false;
            using (var stream = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadByte() != PayloadVersion) return false;
                uint batch = reader.ReadUInt32();
                int count = reader.ReadUInt16();
                if (batch == 0U || count > MaxEntries || payload.Length != HeaderBytes + count * EntryBytes)
                    return false;
                var decoded = new List<LiveWgoTransformEntry>(count);
                for (int i = 0; i < count; i++)
                {
                    var entry = new LiveWgoTransformEntry
                    {
                        UniqueId = reader.ReadInt64(),
                        X = reader.ReadSingle(),
                        Y = reader.ReadSingle(),
                        Z = reader.ReadSingle()
                    };
                    // A non-finite position skips this object, not the packet.
                    if (!WgoFieldUpdatePolicy.IsFiniteValue(entry.X) ||
                        !WgoFieldUpdatePolicy.IsFiniteValue(entry.Y) ||
                        !WgoFieldUpdatePolicy.IsFiniteValue(entry.Z))
                    {
                        skipped++;
                        continue;
                    }
                    decoded.Add(entry);
                }
                sequence = batch;
                entries = decoded;
                return true;
            }
        }
    }

    /// <summary>
    /// A live-transform scope proved by the transport for the exact received
    /// world envelope. Replay identity uses the wire-visible namespace,
    /// generation, sender and nonce. The retained peer lifetime separately
    /// fences target application after a same-nonce peer recreation.
    /// </summary>
    internal sealed class LiveWgoTransformScope
    {
        internal LiveWgoTransformScope(object worldNamespace, ulong worldGenerationId,
            ulong senderSteamId, ulong senderNonce, object peerLifetime,
            object validationToken)
        {
            WorldNamespace = worldNamespace;
            WorldGenerationId = worldGenerationId;
            SenderSteamId = senderSteamId;
            SenderNonce = senderNonce;
            PeerLifetime = peerLifetime;
            ValidationToken = validationToken;
        }

        internal object WorldNamespace { get; }
        internal ulong WorldGenerationId { get; }
        internal readonly ulong SenderSteamId;
        internal ulong SenderNonce { get; }
        internal object PeerLifetime { get; }
        internal object ValidationToken { get; }

        internal bool IsValid => WorldNamespace != null && WorldGenerationId != 0UL &&
            SenderSteamId != 0UL && SenderNonce != 0UL && PeerLifetime != null &&
            ValidationToken != null;

        internal bool SameReplayIdentity(LiveWgoTransformScope other) => other != null &&
            ReferenceEquals(WorldNamespace, other.WorldNamespace) &&
            WorldGenerationId == other.WorldGenerationId &&
            SenderSteamId == other.SenderSteamId && SenderNonce == other.SenderNonce;

        internal bool SameLifetimeIdentity(LiveWgoTransformScope other) =>
            SameReplayIdentity(other) &&
            ReferenceEquals(PeerLifetime, other.PeerLifetime);
    }

    /// <summary>
    /// Client: the host sends its live transform batches unreliably, so they
    /// can arrive out of order, and each carries only the objects that moved
    /// since the last. Per object this keeps the sequence of the last batch
    /// whose position was taken for it: a batch older than that leaves the
    /// object where the newer one put it, while the batch's other objects,
    /// whose positions in it are still their latest, are taken. The marks belong
    /// to one authenticated envelope scope. A changed wire-visible replay key
    /// retires old marks; a same-key peer-lifetime change retires old targets
    /// only. An unknown scope cannot clear either. A peer-lifetime token decides
    /// whether an old target may still be applied.
    /// </summary>
    internal sealed class LiveWgoTransformOrder
    {
        // Keep storage bounded without forgetting an existing replay floor.
        // When full, previously unseen ids are refused until an authenticated
        // scope retirement; a replay can never free the old ids by pressuring
        // this table.
        internal const int MaxMarks = 16384;

        private readonly Dictionary<long, uint> taken = new Dictionary<long, uint>();
        private LiveWgoTransformScope scope;

        internal int Count => taken.Count;

        internal void Reset()
        {
            taken.Clear();
            scope = null;
        }

        /// <summary>
        /// Enters a scope that was proved against the received envelope. Returns
        /// false for unknown/incomplete scopes, without changing any floor.
        /// </summary>
        internal bool TryEnterScope(LiveWgoTransformScope next, out bool changed)
        {
            changed = false;
            if (next == null || !next.IsValid) return false;
            if (scope != null && scope.SameReplayIdentity(next))
            {
                // Keep the sequence floor for an unchanged wire-visible scope,
                // while retiring target proofs if the peer lifetime was
                // recreated with the same numeric nonce.
                changed = !scope.SameLifetimeIdentity(next);
                scope = next;
                return true;
            }

            taken.Clear();
            scope = next;
            changed = true;
            return true;
        }

        internal bool IsCurrentScope(LiveWgoTransformScope candidate) =>
            scope != null && scope.SameLifetimeIdentity(candidate);

        internal bool IsScopeSender(ulong senderSteamId) =>
            scope != null && scope.SenderSteamId == senderSteamId;

        internal LiveWgoTransformScope CurrentScope => scope;

        /// <summary>
        /// Whether the batch of this sequence may set the object's position: only
        /// a batch newer than the last one taken for it. A batch is taken at
        /// most once per object, so a repeated sequence is refused too.
        /// </summary>
        internal bool TryTake(long uniqueId, uint sequence)
        {
            if (scope == null || sequence == 0U) return false;
            if (taken.TryGetValue(uniqueId, out uint last))
            {
                if (sequence <= last) return false;
            }
            else if (taken.Count >= MaxMarks)
            {
                return false;
            }
            taken[uniqueId] = sequence;
            return true;
        }
    }
}
