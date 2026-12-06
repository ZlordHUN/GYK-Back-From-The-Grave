using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Continuing checks for applying a host-authored chest result on a client.
    /// <para>
    /// The operation lease revalidates the attempt incarnation, pinned roots and
    /// session binding. On a typed-campaign session it also carries the head and
    /// enrollment authenticated through that exact session
    /// (<see cref="CampaignOperationBinding"/>); the lease itself has no
    /// worker-registry fence. This helper captures an admitted head and checks
    /// worker membership on each use. Its product caller is
    /// <c>InventorySync.TryCreateChestResultFence</c>, which supplies a
    /// callback-free predicate that passively compares the exact admitted attempt,
    /// session, enrollment and registry identities; the result handler checks
    /// before the callback-capable readers of the host's entry and again
    /// immediately before the sink. The head comparison can only observe an
    /// advance where the enrollment can re-read a store: a received-entry client
    /// reports the exact received head and never a later host publication.
    /// </para>
    /// <para>
    /// Worker claims are optional: an ordinary item carries no claim, and the
    /// registry resolver deliberately refuses an empty request, so a claim-free
    /// entry keeps applying without a registry read. This helper does not prove
    /// campaign or operation custody, nor that a registry-membership answer
    /// belongs to the selected campaign.
    /// </para>
    /// </summary>
    internal sealed class ChestResultApplyFence
    {
        private readonly CampaignRevisionReference admittedHead;
        private readonly Func<CampaignRevisionReference> readHead;
        private readonly long[] workerClaims;
        private readonly Func<long[], bool> resolveWorkers;
        private readonly Func<bool> bindingCurrent;

        private ChestResultApplyFence(CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead, long[] workerClaims,
            Func<long[], bool> resolveWorkers, Func<bool> bindingCurrent)
        {
            this.admittedHead = admittedHead;
            this.readHead = readHead;
            this.workerClaims = workerClaims;
            this.resolveWorkers = resolveWorkers;
            this.bindingCurrent = bindingCurrent;
        }

        internal bool HasWorkerClaims => workerClaims.Length > 0;

        internal CampaignRevisionReference AdmittedHead => admittedHead;

        /// <summary>
        /// Exact worker-identity equality between the claim derived from the
        /// received encoded entry and the claim read from the sealed native tree
        /// that the sink installs. The sets must be identical, ascending,
        /// distinct and bounded; a malformed or internally inconsistent native
        /// claim never matches. Worker-free on both sides matches, which is the
        /// ordinary claim-free entry. This compares identities only: the sealed
        /// content digest already binds every other field to the received
        /// document, and this check does not consult the worker registry.
        /// </summary>
        internal bool ClaimsMatch(in ItemProducerClaim nativeClaim)
        {
            if (!ItemProducerCustodyPolicy.TryValidateClaim(in nativeClaim,
                    out ItemProducerFailure _))
                return false;
            long[] native = nativeClaim.WorkerIds ?? new long[0];
            if (native.Length != workerClaims.Length) return false;
            for (int i = 0; i < native.Length; i++)
                if (native[i] != workerClaims[i]) return false;
            return true;
        }

        /// <summary>
        /// Captures the admitted head and proves it is current now. When the entry
        /// names worker identities, the registry must resolve them now as well.
        /// <paramref name="workerClaims"/> must be null/empty or a bounded array
        /// of strictly ascending positive worker IDs, matching
        /// <see cref="ItemWorkerCustody.IsValidSet"/>.
        /// <paramref name="bindingCurrent"/> must passively compare the retained
        /// exact admitted attempt, session, head and registry identities. It must
        /// not perform Steam/native reads or invoke another callback.
        /// </summary>
        internal static bool TryCreate(CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            long[] workerClaims,
            Func<long[], bool> resolveWorkers,
            Func<bool> bindingCurrent,
            out ChestResultApplyFence fence,
            out string error)
        {
            fence = null;
            error = "the chest result fence needs the admitted campaign head";
            if (admittedHead == null || admittedHead.CampaignId == Guid.Empty)
                return false;
            error = "the chest result fence needs its head reader";
            if (readHead == null) return false;
            error = "the chest result fence needs its passive binding-current predicate";
            if (bindingCurrent == null) return false;

            error = "the claimed worker identities exceed the bounded limit";
            if (workerClaims != null &&
                workerClaims.Length > ItemProducerCustodyPolicy.MaxWorkerIds)
                return false;

            long[] claims = workerClaims == null ? new long[0] :
                (long[])workerClaims.Clone();
            error = "the claimed worker identities are invalid or exceed the bounded limit";
            if (!AreValidWorkerClaims(claims)) return false;

            // Claims are only meaningful through the registry resolver; a claim
            // set with no resolver is refused rather than ignored.
            if (claims.Length > 0 && resolveWorkers == null)
            {
                error = "the chest result fence needs its worker registry resolver";
                return false;
            }

            // Capture proves the admitted head is current now, and that every
            // worker claim resolves now. A claim-free entry reads no registry.
            error = claims.Length > 0
                ? "the claimed worker identities are not in the registry"
                : "the admitted campaign head is not current";
            if (!IsCurrent(admittedHead, readHead, claims, resolveWorkers,
                    bindingCurrent))
                return false;

            fence = new ChestResultApplyFence(admittedHead, readHead, claims,
                resolveWorkers, bindingCurrent);
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// True only while the caller's attempt is still current, the committed
        /// head still equals the admitted head, and every worker claim still
        /// resolves. The final retained passive predicate catches callback-driven
        /// replacement of the exact attempt, session, head or registry binding.
        /// Any throw is a refusal.
        /// </summary>
        internal bool IsCurrent(Func<bool> attemptCurrent)
        {
            if (attemptCurrent == null) return false;
            try
            {
                if (!IsBindingCurrent(bindingCurrent)) return false;

                bool callerAttemptCurrent;
                try { callerAttemptCurrent = attemptCurrent(); }
                catch (Exception)
                {
                    IsBindingCurrent(bindingCurrent);
                    return false;
                }
                bool bindingAfterAttempt = IsBindingCurrent(bindingCurrent);
                if (!callerAttemptCurrent || !bindingAfterAttempt)
                    return false;

                return IsCurrent(admittedHead, readHead, workerClaims,
                    resolveWorkers, bindingCurrent);
            }
            catch (Exception) { return false; }
        }

        private static bool IsCurrent(CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead, long[] workerClaims,
            Func<long[], bool> resolveWorkers, Func<bool> bindingCurrent)
        {
            if (!IsBindingCurrent(bindingCurrent)) return false;

            CampaignRevisionReference observed;
            try { observed = readHead(); }
            catch (Exception)
            {
                IsBindingCurrent(bindingCurrent);
                return false;
            }
            bool bindingAfterHeadRead = IsBindingCurrent(bindingCurrent);
            if (!bindingAfterHeadRead || observed == null || observed != admittedHead)
                return false;

            if (workerClaims.Length > 0)
            {
                bool resolved;
                try
                {
                    // The callback receives a fresh copy every time. It may retain
                    // or mutate this array without changing the captured claim set.
                    resolved = resolveWorkers != null &&
                        resolveWorkers((long[])workerClaims.Clone());
                }
                catch (Exception)
                {
                    IsBindingCurrent(bindingCurrent);
                    return false;
                }
                bool bindingAfterWorkerRead = IsBindingCurrent(bindingCurrent);
                if (!bindingAfterWorkerRead || !resolved) return false;
            }

            // The last callback-capable reader can revoke or replace any part of
            // the admitted binding while still returning a successful answer.
            return IsBindingCurrent(bindingCurrent);
        }

        private static bool IsBindingCurrent(Func<bool> bindingCurrent)
        {
            if (bindingCurrent == null) return false;
            try { return bindingCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool AreValidWorkerClaims(long[] workerClaims)
        {
            if (workerClaims == null ||
                workerClaims.Length > ItemProducerCustodyPolicy.MaxWorkerIds)
                return false;

            long previous = 0L;
            for (int i = 0; i < workerClaims.Length; i++)
            {
                long workerId = workerClaims[i];
                if (workerId <= previous) return false;
                previous = workerId;
            }
            return true;
        }
    }
}
