using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>How one bounded delivery attempt ended.</summary>
    public enum DurableGrantDeliveryOutcome
    {
        /// <summary>The call did not reach a decision (invalid inputs).</summary>
        None,

        /// <summary>The native application ran and the receipt was committed.</summary>
        Delivered,

        /// <summary>The character already held this receipt; nothing was applied.</summary>
        AlreadyDelivered,

        /// <summary>A precondition, the settlement fence or the reservation refused the attempt.</summary>
        Refused,

        /// <summary>The native application ran but the receipt could not be committed.</summary>
        CommitFailed,

        /// <summary>Native work or the settlement fence became unknown; delivery is not proven.</summary>
        OutcomeUncertain
    }

    /// <summary>
    /// One delivery attempt at a time per call stack. A native or fence callback
    /// may re-enter the mod; that nested attempt must be refused before it reads
    /// the fence, consumes the reservation or applies a reward.
    /// </summary>
    internal static class GrantDeliveryAttemptGuard
    {
        [ThreadStatic]
        private static object holder;

        internal static bool TryClaim(out object token)
        {
            token = null;
            if (holder != null) return false;
            token = new object();
            holder = token;
            return true;
        }

        internal static bool IsHeldBy(object token) =>
            token != null && ReferenceEquals(holder, token);

        internal static void Release(object token)
        {
            if (IsHeldBy(token)) holder = null;
        }
    }

    /// <summary>
    /// Binds the pure exactly-once delivery decision to one caller-owned native
    /// application and one resulting character revision.
    /// <para>
    /// The caller still owns every authority decision: it must prove the
    /// authenticated actor, the current session, the exact campaign and
    /// character heads, the target and ownership before calling. This adapter
    /// adds the ordering the policy cannot express by itself: the reward bytes
    /// are decoded through the recorded adapter identity, the reservation is
    /// taken before any native call, the native mutation runs only while the
    /// caller's settlement fence is current, and the receipt is bound to the
    /// revision the native mutation produced.
    /// </para>
    /// <para>
    /// A native callback that returns false or throws is <em>uncertain</em>, not
    /// a clean failure: it may already have mutated. The reservation is kept so
    /// the same session cannot reapply the reward, and the caller must persist the
    /// native mutation and the returned receipts together in one character
    /// revision. A reservation is deliberately not durable, so a later session
    /// retries an uncommitted event — which is only safe once the caller has
    /// published the earlier mutation atomically.
    /// </para>
    /// </summary>
    public static class DurableGrantDeliveryAdapter
    {
        /// <summary>
        /// Attempts one delivery of <paramref name="grant"/> to the character
        /// owning <paramref name="receipts"/>.
        /// <para>
        /// <paramref name="applyNativeReward"/> receives the decoded item
        /// identifier and count and must return true only when the native
        /// personal mutation is complete. <paramref name="readResultingCharacterRevision"/>
        /// is called afterwards and must return the nonzero revision that
        /// mutation produced. <paramref name="isCurrent"/> is the caller's
        /// settlement fence and is rechecked before the native call, before the
        /// revision read and before the receipt commit.
        /// </para>
        /// Returns false only for invalid inputs; a well-formed refusal returns
        /// true with a typed outcome. A nested attempt returns
        /// <see cref="DurableGrantDeliveryOutcome.Refused"/> before any callback.
        /// </summary>
        public static bool TryDeliver(
            GrantEventRecord grant,
            GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations,
            ulong authenticatedActor,
            Func<bool> isCurrent,
            Func<string, int, bool> applyNativeReward,
            Func<ulong> readResultingCharacterRevision,
            out CharacterGrantDeliveryReceipts next,
            out DurableGrantDeliveryOutcome outcome,
            out DurableGrantFailure failure)
        {
            if (!GrantDeliveryAttemptGuard.TryClaim(out object token))
            {
                next = receipts;
                outcome = DurableGrantDeliveryOutcome.Refused;
                failure = DurableGrantFailure.None;
                return true;
            }
            object reservationOwner = null;
            try
            {
                if (reservations != null &&
                    !reservations.TryEnterDeliveryAttempt(out reservationOwner))
                {
                    next = receipts;
                    outcome = DurableGrantDeliveryOutcome.Refused;
                    failure = DurableGrantFailure.None;
                    return true;
                }
                return TryDeliverOwned(token, reservationOwner, grant, ledger,
                    receipts, reservations, authenticatedActor, isCurrent, applyNativeReward,
                    readResultingCharacterRevision, out next, out outcome,
                    out failure);
            }
            finally
            {
                if (reservations != null && reservationOwner != null)
                    reservations.ExitDeliveryAttempt(reservationOwner);
                GrantDeliveryAttemptGuard.Release(token);
            }
        }

        internal static bool TryDeliverOwned(object token,
            object reservationOwner,
            GrantEventRecord grant,
            GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations,
            ulong authenticatedActor,
            Func<bool> isCurrent,
            Func<string, int, bool> applyNativeReward,
            Func<ulong> readResultingCharacterRevision,
            out CharacterGrantDeliveryReceipts next,
            out DurableGrantDeliveryOutcome outcome,
            out DurableGrantFailure failure)
        {
            next = receipts;
            outcome = DurableGrantDeliveryOutcome.None;
            failure = DurableGrantFailure.InvalidContainer;
            if (!GrantDeliveryAttemptGuard.IsHeldBy(token))
            {
                failure = DurableGrantFailure.None;
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }
            if (reservations != null &&
                !reservations.IsDeliveryAttemptOwner(reservationOwner))
            {
                failure = DurableGrantFailure.None;
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }
            if (grant == null || ledger == null || receipts == null ||
                reservations == null || isCurrent == null ||
                applyNativeReward == null || readResultingCharacterRevision == null)
                return false;

            failure = DurableGrantFailure.InvalidActor;
            if (authenticatedActor == 0UL ||
                receipts.ActorSteamId != authenticatedActor)
                return false;

            failure = DurableGrantFailure.InvalidIdentity;
            if (grant.OriginCampaignId == Guid.Empty ||
                grant.EventId == Guid.Empty)
                return false;

            // A receipt set that does not belong to this ledger must fail before
            // native application, not after it at commit time.
            if (!DurableGrantDeliveryPolicy.TryRevalidateReceipts(receipts, ledger,
                    out failure))
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }

            // The event the caller holds must be the exact ledger obligation, not
            // a same-named record with different reward content.
            failure = DurableGrantFailure.MissingEvent;
            if (!ledger.TryFind(grant.OriginCampaignId, grant.EventId,
                    out GrantEventRecord canonical))
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }
            failure = DurableGrantFailure.EventDigestMismatch;
            if (!DurableOperationEncoding.BytesEqual(canonical.GetEventDigest(),
                    grant.GetEventDigest()))
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }

            // Decode through the recorded adapter identity; a live catalogue is
            // never consulted for the meaning of an old obligation.
            if (!StoryPersonalGrantEvent.TryDecodeReward(canonical,
                    out string itemId, out int count, out failure))
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                return true;
            }

            if (!IsCurrent(isCurrent))
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                failure = DurableGrantFailure.None;
                return true;
            }

            GrantDeliveryDisposition disposition =
                DurableGrantDeliveryPolicy.TryBeginDelivery(ledger, receipts,
                    reservations, grant.OriginCampaignId, grant.EventId);
            if (disposition == GrantDeliveryDisposition.AlreadyDelivered)
            {
                outcome = DurableGrantDeliveryOutcome.AlreadyDelivered;
                failure = DurableGrantFailure.None;
                return true;
            }
            if (disposition != GrantDeliveryDisposition.Deliver)
            {
                outcome = DurableGrantDeliveryOutcome.Refused;
                failure = MapDisposition(disposition);
                return true;
            }

            if (!IsCurrent(isCurrent))
            {
                // Nothing native ran: drop the reservation so the event can be
                // retried in this session once the fence is current again.
                DurableGrantDeliveryPolicy.TryAbortDelivery(reservations,
                    grant.OriginCampaignId, grant.EventId);
                outcome = DurableGrantDeliveryOutcome.Refused;
                failure = DurableGrantFailure.None;
                return true;
            }

            bool applied;
            try
            {
                applied = applyNativeReward(itemId, count);
            }
            catch (Exception)
            {
                // A throw is not evidence that nothing changed. Keep the
                // reservation so this session cannot apply the reward twice.
                outcome = DurableGrantDeliveryOutcome.OutcomeUncertain;
                failure = DurableGrantFailure.None;
                return true;
            }
            if (!applied)
            {
                // A false result may still have installed part of the reward.
                // Never release the reservation on the strength of that result.
                outcome = DurableGrantDeliveryOutcome.OutcomeUncertain;
                failure = DurableGrantFailure.None;
                return true;
            }

            // Native mutation may already have happened. From here the
            // reservation is never silently released; only an exact receipt can
            // suppress a later retry.
            if (!IsCurrent(isCurrent))
            {
                outcome = DurableGrantDeliveryOutcome.OutcomeUncertain;
                failure = DurableGrantFailure.None;
                return true;
            }

            ulong resultingRevision;
            try
            {
                resultingRevision = readResultingCharacterRevision();
            }
            catch (Exception)
            {
                resultingRevision = 0UL;
            }
            if (resultingRevision == 0UL)
            {
                outcome = DurableGrantDeliveryOutcome.OutcomeUncertain;
                failure = DurableGrantFailure.InvalidOrdinal;
                return true;
            }
            if (!IsCurrent(isCurrent))
            {
                outcome = DurableGrantDeliveryOutcome.OutcomeUncertain;
                failure = DurableGrantFailure.None;
                return true;
            }

            if (!DurableGrantDeliveryPolicy.TryCommitDelivery(receipts,
                    reservations, ledger, grant.OriginCampaignId, grant.EventId,
                    resultingRevision, out CharacterGrantDeliveryReceipts committed,
                    out DurableGrantFailure commitFailure))
            {
                outcome = DurableGrantDeliveryOutcome.CommitFailed;
                failure = commitFailure;
                return true;
            }

            next = committed;
            outcome = DurableGrantDeliveryOutcome.Delivered;
            failure = DurableGrantFailure.None;
            return true;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        private static DurableGrantFailure MapDisposition(
            GrantDeliveryDisposition disposition)
        {
            switch (disposition)
            {
                case GrantDeliveryDisposition.AlreadyReserved:
                    return DurableGrantFailure.AlreadyInFlight;
                case GrantDeliveryDisposition.NotEligible:
                    return DurableGrantFailure.MissingEvent;
                case GrantDeliveryDisposition.CapacityExceeded:
                    return DurableGrantFailure.TooManyEvents;
                case GrantDeliveryDisposition.InvalidIdentity:
                    return DurableGrantFailure.InvalidIdentity;
                default:
                    return DurableGrantFailure.InvalidContainer;
            }
        }
    }
}
