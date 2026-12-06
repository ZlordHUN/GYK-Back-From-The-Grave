using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum RetainedNpcWalkDisposition
    {
        Refused,
        RetainedForPromotion,
        RouteSelectedOwnerMovement
    }

    /// <summary>
    /// Production lifecycle seam for retained NPC observations. Harmony
    /// receive, update, completion, dialogue-end and disconnect hooks all call
    /// this object; tests link this same implementation and replace only native
    /// activation leaves.
    /// </summary>
    internal sealed class RetainedNpcObservationRuntime
    {
        private readonly RetainedNpcObservationCoordinator coordinator =
            new RetainedNpcObservationCoordinator();

        internal int Count => coordinator.Count;

        internal bool TryReceive(
            RetainedNpcObservationRecord candidate,
            float now,
            float maximumAge,
            Predicate<RetainedNpcObservationRecord> isCurrent,
            out bool duplicate)
        {
            return coordinator.TryRetain(
                candidate,
                now,
                maximumAge,
                isCurrent,
                out duplicate);
        }

        internal bool TryPromote(
            float now,
            float maximumAge,
            float localX,
            float localY,
            Predicate<RetainedNpcObservationRecord> isCurrent,
            Predicate<RetainedNpcObservationRecord> isEligible,
            Action<RetainedNpcObservationRecord> activate,
            out RetainedNpcObservationRecord promoted)
        {
            promoted = null;
            if (activate == null)
                return false;

            RetainedNpcObservationRecord selected =
                coordinator.TakeBestEligible(
                    now,
                    maximumAge,
                    localX,
                    localY,
                    isCurrent,
                    isEligible);
            if (selected == null)
                return false;

            // TakeBestEligible has already consumed the exact pending record.
            // Callback effects therefore cannot retry or remove a successor.
            promoted = selected;
            activate(selected);
            return true;
        }

        internal RetainedNpcWalkDisposition RetainWalk(
            RetainedNpcObservationRecord record,
            bool selectedOwner,
            bool promotionInProgress,
            float x,
            float y,
            float z,
            byte facing,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            if (record == null || isCurrent == null)
                return RetainedNpcWalkDisposition.Refused;

            // The selected-owner route is still conditional on the captured
            // actor/session/world lifetime. In particular, a later walk must
            // not flow through a stale retained presentation after world swap.
            if (!isCurrent(record))
                return RetainedNpcWalkDisposition.Refused;

            if (selectedOwner && !promotionInProgress)
            {
                // The exact selected owner has already promoted; let its
                // existing movement presentation consume subsequent walks.
                return RetainedNpcWalkDisposition.RouteSelectedOwnerMovement;
            }

            if (!isCurrent(record) ||
                (!selectedOwner && !coordinator.IsRetainedExact(record)))
            {
                return RetainedNpcWalkDisposition.Refused;
            }

            return record.RetainWalk(x, y, z, facing)
                ? RetainedNpcWalkDisposition.RetainedForPromotion
                : RetainedNpcWalkDisposition.Refused;
        }

        /// <summary>
        /// Whether a current owned interaction names this NPC and belongs to
        /// another owner only. Read-only; it decides a speech line, not a state change.
        /// </summary>
        internal bool IsNamedNpcOwnedByAnother(
            object speakerIdentity,
            string speakerObjectId,
            ulong senderSteamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            return coordinator.IsNamedNpcOwnedByAnother(
                speakerIdentity, speakerObjectId, senderSteamId, isCurrent);
        }

        internal RetainedNpcObservationRecord FindOwner(
            ulong steamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            return coordinator.TryGetOwner(
                    steamId,
                    isCurrent,
                    out RetainedNpcObservationRecord record)
                ? record
                : null;
        }

        internal bool RetireCompletedTarget(
            ulong steamId,
            string tag,
            string objectId,
            RetainedNpcObservationRecord activeOwner,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            // A completion for the already-selected owner belongs to that
            // consumed lifetime. Do not let it match a reentrant queued
            // successor from the same owner and target.
            if (activeOwner != null &&
                activeOwner.Owner.SteamId == steamId &&
                string.Equals(activeOwner.Tag, tag, StringComparison.Ordinal) &&
                string.Equals(activeOwner.ObjectId, objectId, StringComparison.Ordinal))
            {
                return false;
            }

            return coordinator.RetireExactTarget(
                steamId,
                tag,
                objectId,
                isCurrent);
        }

        internal bool RetireDialogueEnd(
            ulong steamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            RetainedNpcObservationRecord record = FindOwner(
                steamId,
                isCurrent);
            return record != null && coordinator.RetireExact(record);
        }

        internal int RetireDepartedPeer(
            ulong steamId,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            return coordinator.RetireDepartedPeer(steamId, isCurrent);
        }

        internal int Prune(
            float now,
            float maximumAge,
            Predicate<RetainedNpcObservationRecord> isCurrent)
        {
            return coordinator.Prune(now, maximumAge, isCurrent);
        }

        /// <summary>
        /// Removes every record of one Steam ID, in any admission. The hub
        /// calls this for a departed peer with no current admission.
        /// </summary>
        internal int RetireOwner(ulong steamId) => coordinator.RetireOwner(steamId);

        /// <summary>
        /// Removes records whose owner key is no longer a current admission.
        /// </summary>
        internal int RetireOwnersNotCurrent(Func<PeerSessionKey, bool> isCurrentOwner) =>
            coordinator.RetireOwnersNotCurrent(isCurrentOwner);

        internal void Clear() => coordinator.Clear();
    }
}
