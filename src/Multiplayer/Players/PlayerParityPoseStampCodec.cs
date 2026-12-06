using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The pose stamp fields of the animator-global parity payload (payload
    /// version 6, protocol revision 66): the pose sequence, the owner kind and
    /// the movement action sequence the pose was captured under. The sender
    /// incarnation is not carried. The receiver takes it from its transport,
    /// as the fishing payload does.
    ///
    /// The fields are decoded in W2 and passed to the arbiter by the
    /// animator-global callers from slice W5. The arbiter confirms the stamp
    /// against the bound sender incarnation first (PlayerPresentationArbiter.ConfirmStamp).
    /// The codec is portable so that the parity suites can run it.
    /// </summary>
    internal static class PlayerParityPoseStampCodec
    {
        /// <summary>
        /// PresentationOwner.Generic. Animator globals are applied on the
        /// generic action stream, so this lane's owner kind is Generic. The
        /// arbiter's enum is not linked here; a test pins the value.
        /// </summary>
        internal const byte OwnerKindGeneric = 1;

        /// <summary>Pose sequence (4) + owner kind (1) + action sequence (4).</summary>
        internal const int WireBytes = 9;

        /// <summary>
        /// The next pose counter. Zero is the refused value, so the counter
        /// skips it when it wraps.
        /// </summary>
        internal static uint NextPoseSequence(uint previous)
        {
            uint next = unchecked(previous + 1U);
            return next == 0U ? 1U : next;
        }

        /// <summary>
        /// A pose needs a non-zero pose counter and the generic owner kind. A
        /// zero action sequence is valid: it means no movement action yet, and
        /// the arbiter treats that stamp as unknown (decision AA).
        /// </summary>
        internal static bool IsValid(uint poseSequence, byte ownerKind)
        {
            return poseSequence != 0U && ownerKind == OwnerKindGeneric;
        }

        /// <summary>Writes the stamp. Throws for an invalid stamp, so nothing is sent.</summary>
        internal static void Write(BinaryWriter writer, uint poseSequence, byte ownerKind, uint actionSequence)
        {
            if (writer == null || !IsValid(poseSequence, ownerKind))
                throw new InvalidDataException("Player parity pose stamp is not valid");
            writer.Write(poseSequence);
            writer.Write(ownerKind);
            writer.Write(actionSequence);
        }

        /// <summary>
        /// Reads one stamp. Returns false for a short read or for a stamp that
        /// <see cref="IsValid"/> refuses. The outputs are set only on success.
        /// </summary>
        internal static bool TryRead(BinaryReader reader, out uint poseSequence, out byte ownerKind,
            out uint actionSequence)
        {
            poseSequence = 0U;
            ownerKind = 0;
            actionSequence = 0U;
            if (reader == null)
                return false;
            try
            {
                uint candidatePose = reader.ReadUInt32();
                byte candidateOwner = reader.ReadByte();
                uint candidateAction = reader.ReadUInt32();
                if (!IsValid(candidatePose, candidateOwner))
                    return false;
                poseSequence = candidatePose;
                ownerKind = candidateOwner;
                actionSequence = candidateAction;
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }
    }
}
