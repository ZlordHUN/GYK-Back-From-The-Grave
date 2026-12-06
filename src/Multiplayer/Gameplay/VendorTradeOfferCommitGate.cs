using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One-shot gate for a member's vendor FinishOffer renewal. It freezes the exact GUI/lease/offer
    /// identity while the host decides, then issues one native commit permit only for that same offer.
    /// </summary>
    internal sealed class VendorTradeOfferCommitGate
    {
        private ulong nextRequestId;
        private ulong pendingRequestId;
        private object pendingGui;
        private long pendingVendorId;
        private ulong pendingGeneration;
        private uint pendingRevision;
        private string pendingFingerprint;
        private float pendingDeadline;

        private object permitGui;
        private long permitVendorId;
        private ulong permitGeneration;
        private uint permitRevision;
        private string permitFingerprint;

        internal bool TryBegin(object gui, long vendorId, ulong generation, uint revision,
            string fingerprint, float now, float deadline, out ulong requestId)
        {
            requestId = 0UL;
            if (gui == null || vendorId <= 0L || generation == 0UL ||
                !WorkstationLeasePolicy.IsGrantableRevision(revision) ||
                string.IsNullOrEmpty(fingerprint) || !WorkstationLeasePolicy.IsFinite(now) ||
                !WorkstationLeasePolicy.IsFinite(deadline) || deadline <= now ||
                pendingRequestId != 0UL || permitGui != null)
                return false;

            nextRequestId = nextRequestId == ulong.MaxValue ? 1UL : nextRequestId + 1UL;
            pendingRequestId = nextRequestId;
            pendingGui = gui;
            pendingVendorId = vendorId;
            pendingGeneration = generation;
            pendingRevision = revision;
            pendingFingerprint = fingerprint;
            pendingDeadline = deadline;
            requestId = pendingRequestId;
            return true;
        }

        internal bool IsWaitingFor(object gui) => gui != null && pendingRequestId != 0UL &&
            ReferenceEquals(pendingGui, gui);

        internal bool TryComplete(ulong requestId, bool accepted, object gui, long vendorId,
            ulong generation, uint revision, string currentFingerprint, float now)
        {
            if (requestId == 0UL || requestId != pendingRequestId)
                return false;

            bool exact = accepted && ReferenceEquals(pendingGui, gui) &&
                pendingVendorId == vendorId && pendingGeneration == generation &&
                pendingRevision == revision &&
                string.Equals(pendingFingerprint, currentFingerprint, StringComparison.Ordinal) &&
                WorkstationLeasePolicy.IsFinite(now) &&
                WorkstationLeasePolicy.IsBeforeDeadline(now, pendingDeadline);
            if (!exact)
            {
                ClearPending();
                return false;
            }

            permitGui = pendingGui;
            permitVendorId = pendingVendorId;
            permitGeneration = pendingGeneration;
            permitRevision = pendingRevision;
            permitFingerprint = pendingFingerprint;
            ClearPending();
            return true;
        }

        internal bool TryConsumePermit(object gui, long vendorId, ulong generation,
            uint revision, string currentFingerprint)
        {
            bool exact = permitGui != null && ReferenceEquals(permitGui, gui) &&
                permitVendorId == vendorId && permitGeneration == generation &&
                permitRevision == revision &&
                string.Equals(permitFingerprint, currentFingerprint, StringComparison.Ordinal);
            if (permitGui != null && ReferenceEquals(permitGui, gui))
                ClearPermit();
            return exact;
        }

        internal void Cancel(object gui, ulong generation)
        {
            if (pendingRequestId != 0UL && ReferenceEquals(pendingGui, gui) &&
                pendingGeneration == generation)
                ClearPending();
            if (permitGui != null && ReferenceEquals(permitGui, gui) &&
                permitGeneration == generation)
                ClearPermit();
        }

        private void ClearPending()
        {
            pendingRequestId = 0UL;
            pendingGui = null;
            pendingVendorId = 0L;
            pendingGeneration = 0UL;
            pendingRevision = 0U;
            pendingFingerprint = null;
            pendingDeadline = 0f;
        }

        private void ClearPermit()
        {
            permitGui = null;
            permitVendorId = 0L;
            permitGeneration = 0UL;
            permitRevision = 0U;
            permitFingerprint = null;
        }
    }
}
