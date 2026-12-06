using System;
using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The bodies of the two frames of a host-settled death of an ordinary
    /// object (a tree or a stone): a client's death claim request and the
    /// host's decision. The caller reads and writes the channel, sub-type and
    /// sequence; no frame identifier is allocated here. The request names the
    /// claimant's own attempt and the object state (unique id and object id);
    /// the sender is the claimant, so the body names no actor. The decision
    /// answers one attempt for one object state with an outcome, names the
    /// winner exactly when the claim lost, and names the host revision of the
    /// grant exactly when the claim ran. A body is refused whole, with
    /// nothing returned: a truncated field, a declared string length past the
    /// end, a trailing byte, attempt 0, an invalid object state, an unknown
    /// outcome, a winner on a run or a refusal, no winner on a loss, a
    /// revision other than on a run, or a run with revision 0. A
    /// writer refuses the same values before writing anything, and an object
    /// id with an unpaired surrogate, which would read back as another id.
    /// </summary>
    internal static class ObjectDeathClaimCodec
    {
        internal static bool TryReadRequest(
            BinaryReader reader,
            out ulong attempt,
            out long uniqueId,
            out string objId)
        {
            attempt = 0UL;
            uniqueId = 0L;
            objId = string.Empty;
            if (reader == null || reader.BaseStream == null)
                return false;

            ulong readAttempt;
            long readId;
            string readObjId;
            try
            {
                readAttempt = reader.ReadUInt64();
                readId = reader.ReadInt64();
                readObjId = BoundedBinaryReads.ReadString(reader);
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            if (readAttempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(readId, readObjId))
                return false;
            attempt = readAttempt;
            uniqueId = readId;
            objId = readObjId;
            return true;
        }

        internal static bool TryWriteRequest(
            BinaryWriter writer,
            ulong attempt,
            long uniqueId,
            string objId)
        {
            if (writer == null || attempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(uniqueId, objId) ||
                !IsWellFormedUtf16(objId))
                return false;
            writer.Write(attempt);
            writer.Write(uniqueId);
            writer.Write(objId);
            return true;
        }

        internal static bool TryReadDecision(
            BinaryReader reader,
            out ulong attempt,
            out long uniqueId,
            out string objId,
            out ObjectDeathOutcome outcome,
            out ulong winner,
            out ulong revision)
        {
            attempt = 0UL;
            uniqueId = 0L;
            objId = string.Empty;
            outcome = ObjectDeathOutcome.Refused;
            winner = 0UL;
            revision = 0UL;
            if (reader == null || reader.BaseStream == null)
                return false;

            ulong readAttempt;
            long readId;
            string readObjId;
            byte readOutcome;
            ulong readWinner;
            ulong readRevision;
            try
            {
                readAttempt = reader.ReadUInt64();
                readId = reader.ReadInt64();
                readObjId = BoundedBinaryReads.ReadString(reader);
                readOutcome = reader.ReadByte();
                readWinner = reader.ReadUInt64();
                readRevision = reader.ReadUInt64();
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            if (readAttempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(readId, readObjId) ||
                !ObjectDeathArbitrationPolicy.IsDefinedOutcome(readOutcome) ||
                !ObjectDeathArbitrationPolicy.IsConsistentDecision(
                    (ObjectDeathOutcome)readOutcome, readWinner) ||
                !ObjectDeathArbitrationPolicy.IsConsistentRevision(
                    (ObjectDeathOutcome)readOutcome, readRevision))
                return false;
            attempt = readAttempt;
            uniqueId = readId;
            objId = readObjId;
            outcome = (ObjectDeathOutcome)readOutcome;
            winner = readWinner;
            revision = readRevision;
            return true;
        }

        internal static bool TryWriteDecision(
            BinaryWriter writer,
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathOutcome outcome,
            ulong winner,
            ulong revision)
        {
            if (writer == null || attempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(uniqueId, objId) ||
                !IsWellFormedUtf16(objId) ||
                !ObjectDeathArbitrationPolicy.IsDefinedOutcome((byte)outcome) ||
                !ObjectDeathArbitrationPolicy.IsConsistentDecision(outcome, winner) ||
                !ObjectDeathArbitrationPolicy.IsConsistentRevision(outcome, revision))
                return false;
            writer.Write(attempt);
            writer.Write(uniqueId);
            writer.Write(objId);
            writer.Write((byte)outcome);
            writer.Write(winner);
            writer.Write(revision);
            return true;
        }

        // UTF-8 carries a surrogate only as half of a pair.
        private static bool IsWellFormedUtf16(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                        return false;
                    i++;
                }
                else if (char.IsLowSurrogate(c))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
