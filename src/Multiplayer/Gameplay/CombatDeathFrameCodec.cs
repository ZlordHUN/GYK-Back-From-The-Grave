using System;
using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The attempt and host revision of the granted claim that a death frame
    /// settles (protocol revision 66). A frame with no binding settles
    /// nothing; the default value is that unbound case.
    /// </summary>
    internal readonly struct CombatDeathBinding
    {
        internal CombatDeathBinding(ulong attempt, ulong revision)
        {
            Bound = true;
            Attempt = attempt;
            Revision = revision;
        }

        // Whether the frame carries an attempt and revision at all.
        internal bool Bound { get; }
        internal ulong Attempt { get; }
        internal ulong Revision { get; }

        internal static CombatDeathBinding None => default(CombatDeathBinding);
    }

    /// <summary>
    /// The body of the death animation (combat sub-type 7): the object state
    /// the death belongs to, as its unique id and the object id it holds,
    /// then a binding flag. The sender is the game that claims the death, so
    /// the body names no claimant. Flag 0 is an unbound death, as a mob's or
    /// a script's zero. Flag 1 adds the attempt and the host revision of the
    /// granted run that the death completes; both are nonzero. The caller
    /// reads the channel, sub-type and sequence first. A body is refused
    /// whole, with nothing returned: a truncated field, a declared string
    /// length past the end, a flag other than 0 or 1, a truncated binding, a
    /// zero attempt or revision, a trailing byte, a unique id that is not
    /// positive, or an object id that is empty or beyond the bound.
    /// </summary>
    internal static class CombatDeathFrameCodec
    {
        internal const int MaxObjIdChars = DeathClaimPolicy.MaxObjIdLength;

        private const byte UnboundFlag = 0;
        private const byte BoundFlag = 1;

        internal static bool TryRead(
            BinaryReader reader,
            out long uniqueId,
            out string objId,
            out CombatDeathBinding binding)
        {
            uniqueId = 0L;
            objId = string.Empty;
            binding = CombatDeathBinding.None;
            if (reader == null || reader.BaseStream == null)
                return false;

            long readId;
            string readObjId;
            byte flag;
            ulong attempt = 0UL;
            ulong revision = 0UL;
            try
            {
                readId = reader.ReadInt64();
                readObjId = BoundedBinaryReads.ReadString(reader);
                flag = reader.ReadByte();
                if (flag == BoundFlag)
                {
                    attempt = reader.ReadUInt64();
                    revision = reader.ReadUInt64();
                }
                else if (flag != UnboundFlag)
                {
                    return false;
                }
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            if (!DeathClaimPolicy.IsValidObjectState(readId, readObjId))
                return false;
            if (flag == BoundFlag && (attempt == 0UL || revision == 0UL))
                return false;
            uniqueId = readId;
            objId = readObjId;
            binding = flag == BoundFlag
                ? new CombatDeathBinding(attempt, revision)
                : CombatDeathBinding.None;
            return true;
        }

        // A binding a writer may send: unbound, or bound with a nonzero attempt
        // and revision. A writer checks this before it reserves a sequence.
        internal static bool CanWrite(CombatDeathBinding binding) =>
            !binding.Bound || (binding.Attempt != 0UL && binding.Revision != 0UL);

        internal static void Write(BinaryWriter writer, long uniqueId, string objId, CombatDeathBinding binding)
        {
            writer.Write(uniqueId);
            writer.Write(objId ?? string.Empty);
            if (!binding.Bound)
            {
                writer.Write(UnboundFlag);
                return;
            }
            writer.Write(BoundFlag);
            writer.Write(binding.Attempt);
            writer.Write(binding.Revision);
        }
    }
}
