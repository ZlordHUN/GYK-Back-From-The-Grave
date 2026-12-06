using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a replay of later party heads did to one receiver's lane.</summary>
    public enum PartyHeadReplayResult : byte
    {
        /// <summary>The replay was refused before any head was offered; the lane is unchanged.</summary>
        Refused = 0,

        /// <summary>
        /// The lane now holds exactly the target head and digest. Heads at or below the
        /// receiver's head were skipped, never applied.
        /// </summary>
        CaughtUp = 1,

        /// <summary>
        /// A head's link did not name the receiver's current head. Applying stopped there.
        /// The caller falls back to the full checkpoint.
        /// </summary>
        Mismatch = 2,

        /// <summary>The sequencer or lane refused a head that chained. Applying stopped there.</summary>
        Rejected = 3,

        /// <summary>The run ended before the target head. The caller falls back to the checkpoint.</summary>
        Incomplete = 4
    }

    /// <summary>
    /// The receiver's replay of a host's ordered head deltas. Each head is judged in
    /// order: a head at or below the lane's applied head is skipped (applying is
    /// monotonic); a head whose link is not the lane's applied head stops the replay;
    /// any other head is offered to the lane's sequencer with
    /// <see cref="PartyConvergenceLane.Admit"/> and applied with
    /// <see cref="PartyConvergenceLane.TryApplyNow"/>. A replay that fails after any
    /// head was offered resets the lane, so it never keeps a head the caller did not
    /// record; the caller then asks for the checkpoint.
    ///
    /// The caller validates the sender, session, epoch and recipient first. This
    /// method reads no clock and touches no game state.
    /// </summary>
    public static class PartyHeadReplay
    {
        /// <summary>
        /// Apply the heads that chain from the lane's applied head toward the target.
        /// </summary>
        public static PartyHeadReplayResult Replay(PartyConvergenceLane lane,
            ReplicationEpoch epoch, IList<PartyHeadDelta> deltas, ulong targetRevision,
            byte[] targetDigest, out int appliedCount)
        {
            appliedCount = 0;
            if (lane == null || deltas == null || deltas.Count == 0 || !epoch.IsValid ||
                targetRevision == 0UL || !PartyConvergencePolicy.IsValidDigest(targetDigest) ||
                !lane.IsBaselineApplied)
                return PartyHeadReplayResult.Refused;

            bool offered = false;
            PartyHeadReplayResult result = PartyHeadReplayResult.Incomplete;
            for (int index = 0; index < deltas.Count; index++)
            {
                PartyHeadDelta delta = deltas[index];
                if (delta == null || delta.Revision > targetRevision)
                {
                    result = delta == null ? PartyHeadReplayResult.Refused : PartyHeadReplayResult.Mismatch;
                    break;
                }
                // Older or equal heads are never applied: the receiver already holds them.
                if (delta.Revision <= lane.AppliedHeadRevision) continue;
                if (delta.PreviousRevision != lane.AppliedHeadRevision)
                {
                    result = PartyHeadReplayResult.Mismatch;
                    break;
                }
                offered = true;
                DeltaAdmission admission = lane.Admit(epoch, delta,
                    PartyHeadDeltaWireCodec.EncodedBytes(delta));
                if (admission != DeltaAdmission.ApplyNow || !lane.TryApplyNow(delta))
                {
                    result = PartyHeadReplayResult.Rejected;
                    break;
                }
                appliedCount++;
            }

            if (result == PartyHeadReplayResult.Incomplete &&
                lane.AppliedHeadRevision == targetRevision &&
                PartyCheckpointLoad.SameBytes(lane.CopyAppliedHeadDigest(), targetDigest))
                return PartyHeadReplayResult.CaughtUp;

            // A lane that moved, or was offered a head it did not apply, no longer
            // matches the caller's record. Reset it; the checkpoint installs a new one.
            if (offered || appliedCount > 0) lane.Reset();
            return result;
        }
    }

    /// <summary>
    /// The head one successful replay reached on this receiver, and the only receipt
    /// the receiver takes from the host for it. It is armed only by a replay that
    /// returned <see cref="PartyHeadReplayResult.CaughtUp"/>, and it names one session
    /// epoch, one revision and one digest. A receipt for another head or digest, or
    /// one under another session epoch, matches nothing. It reads no clock and sends
    /// nothing.
    /// </summary>
    public sealed class PartyReplayedHead
    {
        private readonly ulong sessionEpoch;
        private readonly ulong revision;
        private readonly byte[] digest;

        private PartyReplayedHead(ulong ownedEpoch, ulong ownedRevision, byte[] ownedDigest)
        {
            sessionEpoch = ownedEpoch;
            revision = ownedRevision;
            digest = ownedDigest;
        }

        /// <summary>The session epoch the replay ran in.</summary>
        public ulong SessionEpoch => sessionEpoch;

        /// <summary>The head revision the replay reached.</summary>
        public ulong Revision => revision;

        /// <summary>A copy of the digest of the head the replay reached.</summary>
        public byte[] CopyDigest() => (byte[])digest.Clone();

        /// <summary>Arm the expectation for one head the replay reached.</summary>
        public static bool TryCreate(ulong sessionEpoch, ulong revision, byte[] digest,
            out PartyReplayedHead head)
        {
            head = null;
            if (revision == 0UL || !PartyConvergencePolicy.IsValidDigest(digest))
                return false;
            head = new PartyReplayedHead(sessionEpoch, revision, (byte[])digest.Clone());
            return true;
        }

        /// <summary>
        /// Whether a receipt is the exact head this replay reached, under the current
        /// session epoch. The caller has already checked the sender and the ready request.
        /// </summary>
        public bool Accepts(ulong currentSessionEpoch, PartyCheckpointLoadReceipt receipt)
        {
            return receipt != null && currentSessionEpoch == sessionEpoch &&
                receipt.HeadRevision == revision &&
                PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(), digest);
        }
    }
}
