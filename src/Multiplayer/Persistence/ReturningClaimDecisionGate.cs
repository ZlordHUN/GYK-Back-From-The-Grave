using System;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The client's ordinary-return gate for one transfer attempt. It owns the
    /// claim sends (one send, then at most two resends, 5 s apart) and consumes
    /// the host's kind-12 decision. The returned profile may be installed only
    /// after a verified <c>Current</c> or <c>CarryForward</c> decision, once. Every
    /// other outcome, including the deadline, takes the exact received capsule.
    /// <para>
    /// The gate reads no profile, save or world seed and never infers a claim:
    /// the claim bytes are the ones the caller built from the incoming prefix,
    /// or null, an explicit no-claim. The row's lobby, host, epoch, generation,
    /// load and receiver identity are compared in <see cref="ConsumeFrame"/>.
    /// </para>
    /// </summary>
    internal sealed class ReturningClaimDecisionGate
    {
        internal const int MaximumSends = 3;
        internal const double ResendSeconds = 5.0;

        internal enum GateStep : byte
        {
            /// <summary>Claim sent or to be sent; no verdict yet.</summary>
            Waiting,
            /// <summary>A verified Current or CarryForward; the local record may be installed once.</summary>
            Installable,
            /// <summary>Any other outcome: the exact received capsule is the only install.</summary>
            CapsuleFallback
        }

        internal enum ConsumeOutcome : byte
        {
            /// <summary>Not for this attempt, peer or agreement: no state change.</summary>
            Ignored,
            /// <summary>The first verdict was recorded.</summary>
            Recorded,
            /// <summary>An identical verdict after one was recorded: idempotent.</summary>
            Repeated,
            /// <summary>Host could not check (reason 8): not a verdict, keep waiting.</summary>
            NoVerdict,
            /// <summary>Malformed, conflicting or unverifiable, or past the deadline: capsule.</summary>
            Fallback
        }

        private readonly ulong hostSteamId;
        private readonly Guid transferId;
        private readonly byte[] agreementDigest;
        private readonly CampaignRevisionReference agreedReference;
        private readonly byte[] claimPayload;
        private readonly ulong servedRevision;
        private readonly byte[] servedDigest;
        private readonly double deadline;
        private GateStep state;
        private double nextSendAt;
        private int sends;
        private bool installed;
        private bool hasVerdict;
        private ReturningPeerClaimDisposition verdict = ReturningPeerClaimDisposition.Invalid;
        private CampaignRevisionReference verdictHead;
        private string fallbackReason = string.Empty;

        internal ReturningClaimDecisionGate(ulong hostSteamId, Guid transferId,
            byte[] agreementDigest, CampaignRevisionReference agreedReference,
            byte[] claimPayload, ulong servedRevision, byte[] servedDigest,
            double startedAt, double deadlineSeconds)
        {
            this.hostSteamId = hostSteamId;
            this.transferId = transferId;
            this.agreementDigest = Copy(agreementDigest);
            this.agreedReference = agreedReference;
            this.claimPayload = Copy(claimPayload);
            this.servedRevision = servedRevision;
            this.servedDigest = Copy(servedDigest);
            deadline = startedAt + deadlineSeconds;
            nextSendAt = startedAt;
            bool valid = hostSteamId != 0UL && transferId != Guid.Empty &&
                this.agreementDigest != null && this.agreementDigest.Length == 32 &&
                IsNonZero(this.agreementDigest) && agreedReference != null &&
                this.servedDigest != null && this.servedDigest.Length == 32 &&
                (this.claimPayload == null ||
                    this.claimPayload.Length == CheckpointTransferMessageCodec.ReturningClaimBytes) &&
                deadlineSeconds > 0.0;
            state = valid ? GateStep.Waiting : GateStep.CapsuleFallback;
            if (!valid) fallbackReason = "the returning-claim gate has an incomplete binding";
        }

        internal GateStep State => state;
        internal string FallbackReason => fallbackReason;
        internal int Sends => sends;
        internal byte[] ClaimPayload => Copy(claimPayload);

        /// <summary>Installs the local record once, only after a verified Current or CarryForward.</summary>
        internal bool TryMarkInstalled()
        {
            if (state != GateStep.Installable || installed) return false;
            installed = true;
            return true;
        }

        /// <summary>
        /// Whether the claim is due at <paramref name="now"/>: at most
        /// <see cref="MaximumSends"/> sends, <see cref="ResendSeconds"/> apart, and
        /// none after a verdict, the deadline or a cancel.
        /// </summary>
        internal bool TryTakeSend(double now)
        {
            if (state != GateStep.Waiting || sends >= MaximumSends || now < nextSendAt ||
                now >= deadline) return false;
            sends++;
            nextSendAt = now + ResendSeconds;
            return true;
        }

        /// <summary>The deadline passed with no verdict: capsule.</summary>
        internal void Expire(double now)
        {
            if (state == GateStep.Waiting && now >= deadline)
                Fall("no host decision before the deadline");
        }

        /// <summary>The attempt ended before a verdict: capsule.</summary>
        internal void Cancel(string reason) => Fall(reason);

        /// <summary>
        /// Consumes one decoded kind-12 frame. The frame must be a decision of this
        /// row's lobby, host, session epoch, world generation, load and receiver.
        /// </summary>
        internal ConsumeOutcome ConsumeFrame(CheckpointTransferMessageCodec.Frame frame,
            ulong lobbyId, ulong sessionEpoch, ulong worldGenerationId, ulong loadId,
            ulong receiverSteamId, ulong sender, double now)
        {
            if (frame == null || frame.Kind != CheckpointTransferMessageKind.ReturningDecision ||
                frame.LobbyId != lobbyId || frame.HostSteamId != hostSteamId ||
                frame.SessionEpoch != sessionEpoch || frame.WorldGenerationId != worldGenerationId ||
                frame.LoadId != loadId || frame.ReceiverSteamId != receiverSteamId)
                return ConsumeOutcome.Ignored;
            return Consume(sender, frame.TransferId, frame.GetReturningAgreementDigest(),
                frame.HasDecidedHead ? frame.Reference : null,
                (byte)frame.ReturningDecisionCode, frame.ReturningRefusalReason,
                frame.HasDecidedHead, now);
        }

        /// <summary>The verdict core, for a frame whose row identity is already bound.</summary>
        internal ConsumeOutcome Consume(ulong sender, Guid transfer, byte[] digest,
            CampaignRevisionReference decidedHead, byte wireDecision, byte wireReason,
            bool hasHead, double now)
        {
            if (state == GateStep.Waiting && now >= deadline)
            {
                Expire(now);
                return ConsumeOutcome.Fallback;
            }
            if (state == GateStep.CapsuleFallback) return ConsumeOutcome.Fallback;
            if (sender != hostSteamId || transfer != transferId || digest == null ||
                !SameBytes(digest, agreementDigest))
                return ConsumeOutcome.Ignored;

            if (!ReturningPeerClaimExchange.TryReadWireAnswer(wireDecision, wireReason,
                    out ReturningPeerClaimDisposition disposition,
                    out ReturningPeerClaimRefusalReason reason))
                return Protocol("a malformed host decision");
            if (hasHead != (decidedHead != null) ||
                (hasHead && !decidedHead.Equals(agreedReference)))
                return Protocol("the decided head is not the agreed head");
            if (reason == ReturningPeerClaimRefusalReason.HostCouldNotCheck)
                return hasVerdict ? Protocol("a no-verdict answer after a verdict") : ConsumeOutcome.NoVerdict;

            ReturningPeerClaimVerification verification =
                ReturningPeerClaimExchange.VerifyOrdinaryClient(claimPayload, disposition,
                    reason, decidedHead, agreedReference, servedRevision, servedDigest);
            bool install = disposition == ReturningPeerClaimDisposition.Current ||
                disposition == ReturningPeerClaimDisposition.CarryForward;
            bool verified = install
                ? verification == ReturningPeerClaimVerification.Accepted
                : verification == ReturningPeerClaimVerification.Accepted ||
                  verification == ReturningPeerClaimVerification.NoClaim ||
                  verification == ReturningPeerClaimVerification.Refused;
            if (!verified)
                return Protocol("the host decision did not verify: " + verification);

            if (hasVerdict)
            {
                if (verdict == disposition && SameHead(verdictHead, decidedHead))
                    return ConsumeOutcome.Repeated;
                return Protocol("a conflicting host decision");
            }

            hasVerdict = true;
            verdict = disposition;
            verdictHead = decidedHead;
            if (install)
            {
                state = GateStep.Installable;
                return ConsumeOutcome.Recorded;
            }
            Fall("the host decided " + disposition);
            return ConsumeOutcome.Recorded;
        }

        private ConsumeOutcome Protocol(string reason)
        {
            if (!installed) Fall(reason);
            return ConsumeOutcome.Fallback;
        }

        private void Fall(string reason)
        {
            if (installed || state == GateStep.CapsuleFallback) return;
            state = GateStep.CapsuleFallback;
            fallbackReason = reason ?? string.Empty;
        }

        private static bool SameHead(CampaignRevisionReference a, CampaignRevisionReference b) =>
            a == null ? b == null : b != null && a.Equals(b);

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int index = 0; index < a.Length; index++)
                if (a[index] != b[index]) return false;
            return true;
        }

        private static bool IsNonZero(byte[] value)
        {
            for (int index = 0; index < value.Length; index++)
                if (value[index] != 0) return true;
            return false;
        }

        private static byte[] Copy(byte[] value) =>
            value == null ? null : (byte[])value.Clone();
    }
}
