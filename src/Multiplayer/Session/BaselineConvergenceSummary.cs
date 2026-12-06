using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The canonical description of which exact offers a receiver applied, in one
    /// layout for both ends (version 2, revision 66). The host writes it from its tracker
    /// once a request has converged, and the receiver writes it from the offers it
    /// retained, so each can tell whether the other sees the same set. All integers are
    /// little-endian. The prefix is the version byte, then lobby, host, session epoch,
    /// actor and request id as u64 (41 bytes). Then one 42-byte entry for every lane in
    /// <see cref="Lanes"/>, in ascending lane order: the lane (u8), a status (u8), the
    /// offer's wire sequence (u64) and its SHA-256 digest. The nine baseline lanes are
    /// always required, so they are always applied when a summary is written. The two
    /// DLC refresh lanes are listed for every request: their status says whether the
    /// request required them and how they settled. An entry that is not applied has a
    /// zero sequence and a zero digest, so the bytes stay canonical. Pure functions of
    /// their arguments.
    /// </summary>
    public static class BaselineConvergenceSummary
    {
        /// <summary>
        /// The lanes every summary lists, ascending: the nine baseline lanes and the two
        /// DLC refresh lanes. Fixed here so both ends write the same layout.
        /// </summary>
        /// <summary>The DLC refugee refresh lane kind (StateBaselineKind.DlcRefugeeSnapshot).</summary>
        public const byte DlcRefugeeLaneKind = 33;
        /// <summary>The DLC tavern refresh lane kind (StateBaselineKind.DlcTavernSnapshot).</summary>
        public const byte DlcTavernLaneKind = 37;

        // The StateBaselineKind values, spelled as bytes: StateBaselineWireTests pins each
        // value to its enum name.
        public static readonly byte[] Lanes =
        {
            1,  // TechnologySnapshot
            4,  // WorkerSnapshot
            7,  // WeatherSharedSnapshot
            10, // QuestSharedSnapshot
            13, // ZoneNavSharedSnapshot
            16, // DungeonSavedSnapshot
            19, // InventorySnapshot
            22, // ParitySnapshot
            25, // CraftSnapshot
            DlcRefugeeLaneKind,
            DlcTavernLaneKind
        };

        /// <summary>
        /// Whether a required lane of this kind may settle as not applicable: only the two DLC
        /// refresh lanes, whose receiver can say the snapshot means nothing to it.
        /// </summary>
        public static bool IsNotApplicableLane(byte kind) =>
            kind == DlcRefugeeLaneKind || kind == DlcTavernLaneKind;

        /// <summary>The number of lanes every summary lists (the length of <see cref="Lanes"/>).</summary>
        public const int ListedLaneCount = 11;

        /// <summary>The one well-formed summary length: the prefix and one entry per listed lane.</summary>
        public const int MaxBytes = BaselineConvergencePolicy.SummaryHeaderBytes +
            ListedLaneCount * BaselineConvergencePolicy.SummaryLaneBytes;

        /// <summary>
        /// Whether a byte count can be a summary: exactly the fixed layout. Every listed
        /// lane has an entry, whatever its status.
        /// </summary>
        public static bool IsValidLength(int length) => length == MaxBytes;

        /// <summary>
        /// Write the canonical bytes. <paramref name="statuses"/>, <paramref name="sequences"/>
        /// and <paramref name="digests"/> are aligned with <see cref="Lanes"/>. A status other
        /// than absent, applied or not applicable is refused, and so is an applied entry with
        /// no digest. An entry that is not applied must carry a zero sequence and is written
        /// with zeros for its digest. The array is new on every call.
        /// </summary>
        public static bool TryWrite(
            ulong lobby,
            ulong host,
            ulong sessionEpoch,
            ulong actor,
            ulong requestId,
            byte[] statuses,
            ulong[] sequences,
            byte[][] digests,
            out byte[] bytes)
        {
            bytes = null;
            if (statuses == null || sequences == null || digests == null ||
                statuses.Length != Lanes.Length || sequences.Length != Lanes.Length ||
                digests.Length != Lanes.Length)
            {
                return false;
            }

            var result = new byte[MaxBytes];
            int offset = 0;
            result[offset++] = BaselineConvergencePolicy.SummaryVersion;
            offset = WriteUInt64(result, offset, lobby);
            offset = WriteUInt64(result, offset, host);
            offset = WriteUInt64(result, offset, sessionEpoch);
            offset = WriteUInt64(result, offset, actor);
            offset = WriteUInt64(result, offset, requestId);
            for (int index = 0; index < Lanes.Length; index++)
            {
                byte status = statuses[index];
                bool applied = status == BaselineConvergencePolicy.SummaryApplied;
                if (applied)
                {
                    if (!BaselineConvergencePolicy.IsValidDigest(digests[index])) return false;
                }
                else if (status != BaselineConvergencePolicy.SummaryNotRequired &&
                    status != BaselineConvergencePolicy.SummaryNotApplicable)
                {
                    return false;
                }
                else if (sequences[index] != 0UL)
                {
                    return false;
                }

                result[offset++] = Lanes[index];
                result[offset++] = status;
                offset = WriteUInt64(result, offset, applied ? sequences[index] : 0UL);
                if (applied)
                    System.Buffer.BlockCopy(digests[index], 0, result, offset, BaselineConvergencePolicy.DigestBytes);
                offset += BaselineConvergencePolicy.DigestBytes;
            }

            bytes = result;
            return true;
        }

        /// <summary>
        /// Read canonical bytes back into their parts. Refused for a wrong length or version,
        /// a lane that is not <see cref="Lanes"/> in order, an unknown status, a non-canonical
        /// entry, or a digest that is not a digest. Every array it returns is new, and a digest
        /// is null for an entry that is not applied.
        /// </summary>
        public static bool TryParse(
            byte[] bytes,
            out ulong lobby,
            out ulong host,
            out ulong sessionEpoch,
            out ulong actor,
            out ulong requestId,
            out byte[] statuses,
            out ulong[] sequences,
            out byte[][] digests)
        {
            lobby = host = sessionEpoch = actor = requestId = 0UL;
            statuses = null;
            sequences = null;
            digests = null;
            if (bytes == null || !IsValidLength(bytes.Length) ||
                bytes[0] != BaselineConvergencePolicy.SummaryVersion)
            {
                return false;
            }

            int offset = 1;
            lobby = ReadUInt64(bytes, ref offset);
            host = ReadUInt64(bytes, ref offset);
            sessionEpoch = ReadUInt64(bytes, ref offset);
            actor = ReadUInt64(bytes, ref offset);
            requestId = ReadUInt64(bytes, ref offset);
            var parsedStatuses = new byte[Lanes.Length];
            var parsedSequences = new ulong[Lanes.Length];
            var parsedDigests = new byte[Lanes.Length][];
            for (int index = 0; index < Lanes.Length; index++)
            {
                byte lane = bytes[offset++];
                byte status = bytes[offset++];
                ulong sequence = ReadUInt64(bytes, ref offset);
                var digest = new byte[BaselineConvergencePolicy.DigestBytes];
                System.Buffer.BlockCopy(bytes, offset, digest, 0, digest.Length);
                offset += digest.Length;
                bool applied = status == BaselineConvergencePolicy.SummaryApplied;
                bool canonical = applied
                    ? BaselineConvergencePolicy.IsValidDigest(digest)
                    : (status == BaselineConvergencePolicy.SummaryNotRequired ||
                        status == BaselineConvergencePolicy.SummaryNotApplicable) &&
                      sequence == 0UL && IsAllZero(digest);
                if (lane != Lanes[index] || !canonical)
                {
                    // A refused summary leaves nothing of itself behind.
                    lobby = host = sessionEpoch = actor = requestId = 0UL;
                    return false;
                }

                parsedStatuses[index] = status;
                parsedSequences[index] = sequence;
                parsedDigests[index] = applied ? digest : null;
            }

            statuses = parsedStatuses;
            sequences = parsedSequences;
            digests = parsedDigests;
            return true;
        }

        /// <summary>
        /// The SHA-256 of canonical bytes, which is what a notice or a report carries next to
        /// them. False for bytes that cannot be a summary or when the hash provider fails: an
        /// unverifiable digest is never published.
        /// </summary>
        public static bool TryHash(byte[] bytes, out byte[] sha256)
        {
            sha256 = null;
            if (bytes == null || !IsValidLength(bytes.Length))
                return false;
            try
            {
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    sha256 = sha.ComputeHash(bytes);
            }
            catch (System.Exception)
            {
                sha256 = null;
                return false;
            }

            if (!BaselineConvergencePolicy.IsValidDigest(sha256))
            {
                sha256 = null;
                return false;
            }

            return true;
        }

        private static bool IsAllZero(byte[] bytes)
        {
            for (int index = 0; index < bytes.Length; index++)
                if (bytes[index] != 0) return false;
            return true;
        }

        // Spelled out byte by byte so the layout cannot depend on the machine.
        private static int WriteUInt64(byte[] target, int offset, ulong value)
        {
            for (int index = 0; index < sizeof(ulong); index++)
                target[offset + index] = (byte)(value >> (8 * index));
            return offset + sizeof(ulong);
        }

        private static ulong ReadUInt64(byte[] source, ref int offset)
        {
            ulong value = 0UL;
            for (int index = 0; index < sizeof(ulong); index++)
                value |= (ulong)source[offset + index] << (8 * index);
            offset += sizeof(ulong);
            return value;
        }
    }
}
