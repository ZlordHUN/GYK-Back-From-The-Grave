using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Strict canonical body of one host-authored replay of later party heads
    /// (<see cref="StateBaselineKind.PartyHeadDeltas"/>). It carries an ordered
    /// chain of head deltas: each head names the revision it was sent after, so a
    /// receiver can apply the chain only where each link matches its own head.
    ///
    /// Layout: 1 version, 1 head count (1 to <see cref="MaxHeads"/>), then per head
    /// 8 revision, 8 previous revision, 32 head digest, 1 changed count, 1 removed
    /// count, the changed members (8 Steam ID, 8 character revision, 32 record
    /// digest, ascending by Steam ID) and the removed Steam IDs (8 each, ascending).
    /// The envelope sequence is the last head's revision, the head the replay
    /// names. The body grants no authority; the receiver judges every head.
    /// </summary>
    internal static class PartyHeadDeltaWireCodec
    {
        internal const byte Version = 1;

        /// <summary>Most heads one replay carries. A longer gap is recovered by checkpoint.</summary>
        internal const int MaxHeads = 8;

        /// <summary>Bytes before the first head: version and head count.</summary>
        internal const int HeaderBytes = 2;

        /// <summary>Bytes of one head before its member entries.</summary>
        internal const int HeadFixedBytes = 8 + 8 + PartyCheckpointLoadPolicy.DigestBytes + 1 + 1;

        /// <summary>Bytes of one changed-member entry.</summary>
        internal const int ChangeBytes = 8 + 8 + PartyCheckpointLoadPolicy.DigestBytes;

        /// <summary>Bytes of one removed-member entry.</summary>
        internal const int RemovalBytes = 8;

        /// <summary>The largest encoded head.</summary>
        internal const int MaxHeadBytes = HeadFixedBytes +
            PartyConvergencePolicy.MaxActiveMembers * ChangeBytes +
            PartyConvergencePolicy.MaxActiveMembers * RemovalBytes;

        /// <summary>The smallest body: one head with no member entries.</summary>
        internal const int MinimumBytes = HeaderBytes + HeadFixedBytes;

        /// <summary>The bound on one replay body, in bytes.</summary>
        internal const int MaximumBytes = HeaderBytes + MaxHeads * MaxHeadBytes;

        /// <summary>The encoded size of one head: the cost the sequencer is given.</summary>
        internal static int EncodedBytes(PartyHeadDelta delta)
        {
            return HeadFixedBytes + delta.ChangedCount * ChangeBytes +
                delta.RemovedCount * RemovalBytes;
        }

        /// <summary>
        /// Encode an ordered, chained run of heads. Refused when the run is empty,
        /// longer than <see cref="MaxHeads"/>, or does not chain: each head must name
        /// the revision of the head before it.
        /// </summary>
        internal static bool TryEncode(IList<PartyHeadDelta> deltas, out byte[] bytes)
        {
            bytes = null;
            if (deltas == null || deltas.Count < 1 || deltas.Count > MaxHeads) return false;
            int total = HeaderBytes;
            for (int index = 0; index < deltas.Count; index++)
            {
                PartyHeadDelta delta = deltas[index];
                if (delta == null) return false;
                if (index > 0 && delta.PreviousRevision != deltas[index - 1].Revision)
                    return false;
                total += EncodedBytes(delta);
            }
            if (total > MaximumBytes) return false;

            var copy = new byte[total];
            copy[0] = Version;
            copy[1] = (byte)deltas.Count;
            int offset = HeaderBytes;
            for (int index = 0; index < deltas.Count; index++)
            {
                PartyHeadDelta delta = deltas[index];
                WriteUInt64(copy, offset, delta.Revision);
                WriteUInt64(copy, offset + 8, delta.PreviousRevision);
                byte[] digest = delta.CopyHeadDigest();
                Buffer.BlockCopy(digest, 0, copy, offset + 16, digest.Length);
                offset += 16 + digest.Length;
                copy[offset++] = (byte)delta.ChangedCount;
                copy[offset++] = (byte)delta.RemovedCount;
                for (int change = 0; change < delta.ChangedCount; change++)
                {
                    PartyHeadChange member = delta.GetChanged(change);
                    WriteUInt64(copy, offset, member.SteamId);
                    WriteUInt64(copy, offset + 8, member.CharacterRevision);
                    byte[] memberDigest = member.CopyDigest();
                    Buffer.BlockCopy(memberDigest, 0, copy, offset + 16, memberDigest.Length);
                    offset += ChangeBytes;
                }
                for (int removed = 0; removed < delta.RemovedCount; removed++)
                {
                    WriteUInt64(copy, offset, delta.GetRemoved(removed));
                    offset += RemovalBytes;
                }
            }
            bytes = copy;
            return true;
        }

        /// <summary>
        /// Decode a replay body. Refused before any head is built when the length is
        /// outside the bounds, the version or count is wrong, a count is past its bound,
        /// a list is unsorted or repeated, bytes trail the last head, a link does not
        /// chain, or a head is malformed. A head that names a revision above the last
        /// one is impossible here, because revisions must rise along the chain.
        /// </summary>
        internal static bool TryDecode(byte[] bytes, out PartyHeadDelta[] deltas)
        {
            deltas = null;
            if (bytes == null || bytes.Length < MinimumBytes || bytes.Length > MaximumBytes ||
                bytes[0] != Version)
                return false;
            int count = bytes[1];
            if (count < 1 || count > MaxHeads) return false;

            var heads = new PartyHeadDelta[count];
            int offset = HeaderBytes;
            for (int index = 0; index < count; index++)
            {
                if (bytes.Length - offset < HeadFixedBytes) return false;
                ulong revision = ReadUInt64(bytes, offset);
                ulong previous = ReadUInt64(bytes, offset + 8);
                var digest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
                Buffer.BlockCopy(bytes, offset + 16, digest, 0, digest.Length);
                offset += 16 + digest.Length;
                int changedCount = bytes[offset++];
                int removedCount = bytes[offset++];
                if (changedCount > PartyConvergencePolicy.MaxActiveMembers ||
                    removedCount > PartyConvergencePolicy.MaxActiveMembers)
                    return false;
                if (bytes.Length - offset < changedCount * ChangeBytes + removedCount * RemovalBytes)
                    return false;

                var changed = new List<PartyHeadChange>(changedCount);
                ulong lastSteamId = 0UL;
                for (int change = 0; change < changedCount; change++)
                {
                    ulong steamId = ReadUInt64(bytes, offset);
                    ulong characterRevision = ReadUInt64(bytes, offset + 8);
                    var memberDigest = new byte[PartyCheckpointLoadPolicy.DigestBytes];
                    Buffer.BlockCopy(bytes, offset + 16, memberDigest, 0, memberDigest.Length);
                    offset += ChangeBytes;
                    if (steamId <= lastSteamId ||
                        !PartyHeadChange.TryCreate(steamId, characterRevision, memberDigest,
                            out PartyHeadChange member))
                        return false;
                    lastSteamId = steamId;
                    changed.Add(member);
                }

                var removed = new List<ulong>(removedCount);
                ulong lastRemoved = 0UL;
                for (int removal = 0; removal < removedCount; removal++)
                {
                    ulong steamId = ReadUInt64(bytes, offset);
                    offset += RemovalBytes;
                    if (steamId <= lastRemoved) return false;
                    lastRemoved = steamId;
                    removed.Add(steamId);
                }

                if (!PartyHeadDelta.TryCreate(revision, previous, digest, changed, removed,
                        out PartyHeadDelta delta))
                    return false;
                if (index > 0 && delta.PreviousRevision != heads[index - 1].Revision)
                    return false;
                heads[index] = delta;
            }
            if (offset != bytes.Length) return false;
            deltas = heads;
            return true;
        }

        private static void WriteUInt64(byte[] bytes, int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                bytes[offset + (shift / 8)] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] bytes, int offset)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset + (shift / 8)] << shift;
            return value;
        }
    }
}
