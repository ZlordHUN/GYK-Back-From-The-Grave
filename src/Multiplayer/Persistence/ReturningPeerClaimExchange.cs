using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ReturningPeerClaimVerification
    {
        NoClaim,
        Accepted,
        Refused,
        MissingClaim,
        ForeignCampaign,
        HeadMismatch,
        Rewind,
        /// <summary>
        /// Ordinary-return lane only: the host answered with a disposition that is
        /// not a decision it may send (a transport-level result such as Foreign,
        /// Replayed, Stale, Invalid or TableFull, or an undefined value).
        /// </summary>
        UnexpectedDisposition,
        /// <summary>
        /// Ordinary-return lane only: the refusal reason cannot be true for the
        /// claim the client sent and the record the host served (for example a
        /// rewind while the claim is older), a refusal carries no or an undefined
        /// reason, or an answer that is not a refusal carries one.
        /// </summary>
        UnexpectedReason,
        /// <summary>
        /// Ordinary-return lane only: the host's answer installs its record, but
        /// the record it actually served is not what that answer says (not the
        /// claim's own record for Current and CarryForward, not a higher character
        /// revision for HostNewer), or the client holds no served record at all.
        /// </summary>
        RecordMismatch,
        /// <summary>
        /// Ordinary-return lane only: the host said it could not read its own
        /// records. It is no verdict about the claim: nothing was decided or
        /// recorded, so the client may ask again and must never report it as a
        /// rollback or a conflict.
        /// </summary>
        HostCouldNotCheck
    }

    /// <summary>
    /// Why the host refused an ordinary returning claim. The values are the
    /// wire's reason byte: zero means no refusal, and a reason is carried only
    /// with <see cref="ReturningPeerClaimDisposition.Refused"/>.
    /// </summary>
    internal enum ReturningPeerClaimRefusalReason : byte
    {
        None = 0,
        /// <summary>The claim's head is ahead of the head the host served.</summary>
        Rewind = 1,
        /// <summary>The claim names the served revision with a different manifest.</summary>
        SameRevisionConflict = 2,
        /// <summary>The claim's ancestry could not be proven from the served head.</summary>
        UnprovenAncestry = 3,
        /// <summary>The served head holds no record for the peer.</summary>
        UnknownCharacter = 4,
        /// <summary>The claim belongs to another campaign than the served head.</summary>
        DivergentCampaign = 5,
        /// <summary>
        /// The claim's ancestry is proven, but the host's record of the character
        /// is at a lower character revision than the claim: installing it would
        /// roll the player's own record back.
        /// </summary>
        HostRecordOlder = 6,
        /// <summary>
        /// The claim's ancestry is proven and both records are at the same
        /// character revision, but their content differs.
        /// </summary>
        HostRecordConflict = 7,
        /// <summary>
        /// The host could not read its own records, so it reached no verdict. It
        /// is never a decision: the host records nothing for it and the client
        /// may ask again. It is never worded as a rollback or a conflict.
        /// </summary>
        HostCouldNotCheck = 8
    }

    /// <summary>What the client does with an ordinary-return outcome.</summary>
    internal enum ReturningPeerClaimOutcomeGroup
    {
        /// <summary>Install the host's record (the exact received capsule).</summary>
        InstallHostRecord,
        /// <summary>The host's record would roll back or conflict with the peer's own.</summary>
        RollbackOrConflict,
        /// <summary>The exchange itself is wrong: a protocol refusal.</summary>
        ProtocolRefusal,
        /// <summary>
        /// The host could not read its own records. Nothing is installed and
        /// nothing was decided; it says nothing about the peer's record.
        /// </summary>
        HostCouldNotCheck
    }

    /// <summary>
    /// The host's definitive verdict for one ordinary returning peer at the exact
    /// served head. It is the only value the recording path keeps and the only
    /// one the host answers with. Zero is "no decision", so a value that was
    /// never set can never read as a permissive verdict. The numbers are this
    /// policy's own: they are not the disposition's and not the wire's decision
    /// byte, which <see cref="ReturningPeerClaimExchange.TryGetWireAnswer"/> and
    /// <see cref="ReturningPeerClaimExchange.TryReadWireAnswer"/> map explicitly.
    /// </summary>
    internal enum ReturningOrdinaryDecision
    {
        /// <summary>Nothing was decided. Never recorded and never answered.</summary>
        None = 0,
        /// <summary>The peer carried no claim; the host's record is installed.</summary>
        NoClaim = 1,
        /// <summary>The claim is the served head and the host's record is the claim's.</summary>
        Current = 2,
        /// <summary>The claim is a proven ancestor and the host's record is the claim's.</summary>
        CarryForward = 3,
        /// <summary>
        /// The claim's ancestry is proven and the host's record is at a higher
        /// character revision: the host's record is installed.
        /// </summary>
        HostNewer = 4,
        /// <summary>The claim's head is ahead of the served head.</summary>
        Rewind = 5,
        /// <summary>The claim names the served revision with another manifest.</summary>
        SameRevisionConflict = 6,
        /// <summary>The claim's head could not be proven an ancestor of the served head.</summary>
        UnprovenAncestry = 7,
        /// <summary>The host's record is at a lower character revision than the claim.</summary>
        HostRecordOlder = 8,
        /// <summary>Same character revision, different content.</summary>
        HostRecordConflict = 9,
        /// <summary>
        /// The served head holds no record for the peer, or the claim names
        /// another character than the authenticated peer.
        /// </summary>
        UnknownCharacter = 10,
        /// <summary>The claim belongs to another campaign than the served head.</summary>
        DivergentCampaign = 11
    }

    internal sealed class ReturningPeerClaimExchangeDecision
    {
        internal ReturningPeerClaimExchangeDecision(
            ReturningPeerClaimDisposition disposition,
            CharacterRecordDecision hostDecision,
            CampaignRevisionReference decidedHead,
            CharacterRecordLineage claim, string reason)
        {
            Disposition = disposition;
            HostDecision = hostDecision;
            DecidedHead = decidedHead;
            Claim = claim;
            Reason = reason;
        }

        internal ReturningPeerClaimDisposition Disposition { get; }
        internal CharacterRecordDecision HostDecision { get; }
        internal CampaignRevisionReference DecidedHead { get; }
        internal CharacterRecordLineage Claim { get; }
        internal string Reason { get; }
    }

    /// <summary>
    /// The authenticated newcomer claim exchange: the host accepts the peer's
    /// exact claim through <see cref="ReturningPeerClaimTransport"/> and decides
    /// it with its own store at its own head; the client verifies the returned
    /// decision and head against its claim and the host's published base. Only
    /// <see cref="ReturningPeerClaimDisposition.Current"/> and
    /// <see cref="ReturningPeerClaimDisposition.CarryForward"/> authorize using
    /// the peer's recorded character; every mismatch refuses. No claim is never
    /// made into one.
    /// </summary>
    internal static class ReturningPeerClaimExchange
    {
        internal static ReturningPeerClaimExchangeDecision DecideHost(
            ReturningPeerClaimTransport transport, ulong peer, object session,
            object attempt, Guid enrollmentId, Guid campaignId, byte[] claimPayload,
            CampaignRevisionReference hostHead,
            Func<CharacterRecordLineage, CharacterRecordDecision> hostDecision)
        {
            if (transport == null)
                return new ReturningPeerClaimExchangeDecision(
                    ReturningPeerClaimDisposition.Invalid,
                    default(CharacterRecordDecision), null, null,
                    "the host claim transport is absent");
            ReturningPeerClaimOutcome accepted = transport.Accept(peer, session,
                attempt, enrollmentId, campaignId, claimPayload, hostDecision);
            if (accepted.Disposition == ReturningPeerClaimDisposition.NoClaim)
                return new ReturningPeerClaimExchangeDecision(
                    ReturningPeerClaimDisposition.NoClaim,
                    default(CharacterRecordDecision), null, null,
                    accepted.Reason);
            if (accepted.Disposition == ReturningPeerClaimDisposition.Current)
            {
                if (hostHead == null || accepted.Claim == null ||
                    !HeadEquals(accepted.Claim.Head, hostHead))
                    return new ReturningPeerClaimExchangeDecision(
                        ReturningPeerClaimDisposition.Refused,
                        CharacterRecordDecision.UnprovenAncestry, null,
                        accepted.Claim,
                        "the host head does not equal the peer's current recorded head");
                return new ReturningPeerClaimExchangeDecision(
                    ReturningPeerClaimDisposition.Current,
                    accepted.HostDecision, hostHead, accepted.Claim,
                    accepted.Reason);
            }
            if (accepted.Disposition == ReturningPeerClaimDisposition.CarryForward)
            {
                if (hostHead == null || accepted.Claim == null ||
                    hostHead.CampaignId != accepted.Claim.Head.CampaignId ||
                    hostHead.Revision <= accepted.Claim.Head.Revision)
                    return new ReturningPeerClaimExchangeDecision(
                        ReturningPeerClaimDisposition.Refused,
                        CharacterRecordDecision.UnprovenAncestry, null,
                        accepted.Claim,
                        "the host head cannot carry the peer's recorded head forward");
                return new ReturningPeerClaimExchangeDecision(
                    ReturningPeerClaimDisposition.CarryForward,
                    accepted.HostDecision, hostHead, accepted.Claim,
                    accepted.Reason);
            }
            return new ReturningPeerClaimExchangeDecision(
                accepted.Disposition, accepted.HostDecision, null,
                accepted.Claim, accepted.Reason);
        }

        internal static ReturningPeerClaimVerification VerifyClient(byte[] claimPayload,
            ReturningPeerClaimDisposition disposition,
            CampaignRevisionReference decidedHead,
            CampaignRevisionReference publishedBase)
        {
            if (claimPayload == null || claimPayload.Length == 0)
                return disposition == ReturningPeerClaimDisposition.NoClaim &&
                    decidedHead == null
                        ? ReturningPeerClaimVerification.NoClaim
                        : ReturningPeerClaimVerification.MissingClaim;
            if (!ReturningPeerClaim.TryDecode(claimPayload,
                    out ReturningPeerClaim claim, out _) ||
                !claim.TryGetLineage(out CharacterRecordLineage lineage, out _))
                return ReturningPeerClaimVerification.MissingClaim;
            if (disposition == ReturningPeerClaimDisposition.NoClaim)
                return ReturningPeerClaimVerification.MissingClaim;
            if (disposition == ReturningPeerClaimDisposition.Refused)
                return ReturningPeerClaimVerification.Refused;
            if (decidedHead == null || publishedBase == null ||
                !decidedHead.Equals(publishedBase))
                return ReturningPeerClaimVerification.HeadMismatch;
            if (claim.CampaignId != publishedBase.CampaignId)
                return ReturningPeerClaimVerification.ForeignCampaign;
            if (disposition == ReturningPeerClaimDisposition.Current)
                return HeadEquals(lineage.Head, publishedBase) &&
                    HeadEquals(lineage.Head, decidedHead)
                        ? ReturningPeerClaimVerification.Accepted
                        : ReturningPeerClaimVerification.HeadMismatch;
            if (disposition == ReturningPeerClaimDisposition.CarryForward)
            {
                if (publishedBase.Revision < lineage.Head.Revision)
                    return ReturningPeerClaimVerification.Rewind;
                return publishedBase.Revision > lineage.Head.Revision
                    ? ReturningPeerClaimVerification.Accepted
                    : ReturningPeerClaimVerification.HeadMismatch;
            }
            return ReturningPeerClaimVerification.Refused;
        }

        /// <summary>The wire's decision byte for <see cref="ReturningPeerClaimDisposition.Current"/>.</summary>
        internal const byte WireCurrent = 1;
        /// <summary>The wire's decision byte for <see cref="ReturningPeerClaimDisposition.CarryForward"/>.</summary>
        internal const byte WireCarryForward = 2;
        /// <summary>The wire's decision byte for <see cref="ReturningPeerClaimDisposition.Refused"/>.</summary>
        internal const byte WireRefused = 3;
        /// <summary>The wire's decision byte for <see cref="ReturningPeerClaimDisposition.NoClaim"/>.</summary>
        internal const byte WireNoClaim = 4;
        /// <summary>The wire's decision byte for <see cref="ReturningPeerClaimDisposition.Superseded"/> (HostNewer).</summary>
        internal const byte WireHostNewer = 5;

        /// <summary>
        /// Sorts the host's ordinary-return decision into the disposition it is
        /// answered with and, for a refusal, its reason. False means the value is
        /// not a decision (<see cref="ReturningOrdinaryDecision.None"/> or an
        /// undefined value): nothing is classified, recorded or answered.
        /// <list type="bullet">
        /// <item>Install the host's record: Current, CarryForward, HostNewer
        /// (<see cref="ReturningPeerClaimDisposition.Superseded"/>, the common
        /// honest case because a returning claim lags the host) and NoClaim.</item>
        /// <item>Rollback or conflict: Rewind, SameRevisionConflict,
        /// UnprovenAncestry, HostRecordOlder and HostRecordConflict (Refused with
        /// that reason).</item>
        /// <item>Protocol refusal: UnknownCharacter and DivergentCampaign (Refused
        /// with that reason); an ordinary returner always has a row and its claim
        /// is only ever sent for the served campaign.</item>
        /// </list>
        /// The carry-forward cascade's own "superseded" verdict is not an input
        /// here: it only says the host's row is not the claim's row, and the
        /// exact-head decision orders the two character revisions before anything
        /// reaches this mapping. The newcomer lane keeps its own mapping
        /// (<c>Accept</c>); this one never changes it.
        /// </summary>
        internal static bool ClassifyOrdinary(ReturningOrdinaryDecision decision,
            out ReturningPeerClaimDisposition disposition,
            out ReturningPeerClaimRefusalReason reason)
        {
            reason = ReturningPeerClaimRefusalReason.None;
            switch (decision)
            {
                case ReturningOrdinaryDecision.NoClaim:
                    disposition = ReturningPeerClaimDisposition.NoClaim;
                    return true;
                case ReturningOrdinaryDecision.Current:
                    disposition = ReturningPeerClaimDisposition.Current;
                    return true;
                case ReturningOrdinaryDecision.CarryForward:
                    disposition = ReturningPeerClaimDisposition.CarryForward;
                    return true;
                case ReturningOrdinaryDecision.HostNewer:
                    disposition = ReturningPeerClaimDisposition.Superseded;
                    return true;
                case ReturningOrdinaryDecision.Rewind:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.Rewind;
                    return true;
                case ReturningOrdinaryDecision.SameRevisionConflict:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.SameRevisionConflict;
                    return true;
                case ReturningOrdinaryDecision.UnprovenAncestry:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.UnprovenAncestry;
                    return true;
                case ReturningOrdinaryDecision.HostRecordOlder:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.HostRecordOlder;
                    return true;
                case ReturningOrdinaryDecision.HostRecordConflict:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.HostRecordConflict;
                    return true;
                case ReturningOrdinaryDecision.UnknownCharacter:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.UnknownCharacter;
                    return true;
                case ReturningOrdinaryDecision.DivergentCampaign:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    reason = ReturningPeerClaimRefusalReason.DivergentCampaign;
                    return true;
                default:
                    disposition = ReturningPeerClaimDisposition.Invalid;
                    return false;
            }
        }

        /// <summary>
        /// What the carry-forward cascade alone would call an ordinary decision.
        /// It is kept only so an outcome can still state the cascade's verdict;
        /// it is coarser than the decision (it does not order the two character
        /// revisions) and must never be classified or answered in its place.
        /// Anything that is not a decision reads as
        /// <see cref="CharacterRecordDecision.UnprovenAncestry"/>, never as a
        /// permissive verdict.
        /// </summary>
        internal static CharacterRecordDecision CascadeVerdictOf(
            ReturningOrdinaryDecision decision)
        {
            switch (decision)
            {
                case ReturningOrdinaryDecision.NoClaim:
                    return CharacterRecordDecision.ProfileNotLineageAware;
                case ReturningOrdinaryDecision.Current:
                    return CharacterRecordDecision.Current;
                case ReturningOrdinaryDecision.CarryForward:
                    return CharacterRecordDecision.CarryForward;
                case ReturningOrdinaryDecision.HostNewer:
                case ReturningOrdinaryDecision.HostRecordOlder:
                case ReturningOrdinaryDecision.HostRecordConflict:
                    return CharacterRecordDecision.SupersededByHostRecord;
                case ReturningOrdinaryDecision.Rewind:
                    return CharacterRecordDecision.Rewind;
                case ReturningOrdinaryDecision.SameRevisionConflict:
                    return CharacterRecordDecision.SameRevisionConflict;
                case ReturningOrdinaryDecision.UnknownCharacter:
                    return CharacterRecordDecision.UnknownCharacter;
                case ReturningOrdinaryDecision.DivergentCampaign:
                    return CharacterRecordDecision.DivergentCampaign;
                default:
                    return CharacterRecordDecision.UnprovenAncestry;
            }
        }

        /// <summary>
        /// The group an ordinary outcome belongs to. A refusal with no reason, an
        /// unknown reason, or any transport-level disposition is a protocol
        /// refusal: nothing unclear is read as a rollback. A host that could not
        /// read its records is its own group and never a rollback or a conflict.
        /// </summary>
        internal static ReturningPeerClaimOutcomeGroup GroupOf(
            ReturningPeerClaimDisposition disposition,
            ReturningPeerClaimRefusalReason reason)
        {
            switch (disposition)
            {
                case ReturningPeerClaimDisposition.Current:
                case ReturningPeerClaimDisposition.CarryForward:
                case ReturningPeerClaimDisposition.Superseded:
                case ReturningPeerClaimDisposition.NoClaim:
                    return ReturningPeerClaimOutcomeGroup.InstallHostRecord;
                case ReturningPeerClaimDisposition.Refused:
                    if (reason == ReturningPeerClaimRefusalReason.HostCouldNotCheck)
                        return ReturningPeerClaimOutcomeGroup.HostCouldNotCheck;
                    return reason == ReturningPeerClaimRefusalReason.Rewind ||
                        reason == ReturningPeerClaimRefusalReason.SameRevisionConflict ||
                        reason == ReturningPeerClaimRefusalReason.UnprovenAncestry ||
                        reason == ReturningPeerClaimRefusalReason.HostRecordOlder ||
                        reason == ReturningPeerClaimRefusalReason.HostRecordConflict
                            ? ReturningPeerClaimOutcomeGroup.RollbackOrConflict
                            : ReturningPeerClaimOutcomeGroup.ProtocolRefusal;
                default:
                    return ReturningPeerClaimOutcomeGroup.ProtocolRefusal;
            }
        }

        /// <summary>
        /// The one map from a disposition to the wire's decision byte. Only the
        /// five dispositions a host may answer with have one; every transport-level
        /// result (Foreign, Replayed, Stale, Invalid, TableFull) and every
        /// undefined value has none. The numbers of the disposition enum are not
        /// the wire's (enum 4 and 5 are Foreign and Replayed, wire 4 and 5 are
        /// NoClaim and HostNewer), so nothing may ever cast one to the other.
        /// </summary>
        internal static bool TryGetWireDecision(ReturningPeerClaimDisposition disposition,
            out byte wireDecision)
        {
            switch (disposition)
            {
                case ReturningPeerClaimDisposition.Current:
                    wireDecision = WireCurrent;
                    return true;
                case ReturningPeerClaimDisposition.CarryForward:
                    wireDecision = WireCarryForward;
                    return true;
                case ReturningPeerClaimDisposition.Refused:
                    wireDecision = WireRefused;
                    return true;
                case ReturningPeerClaimDisposition.NoClaim:
                    wireDecision = WireNoClaim;
                    return true;
                case ReturningPeerClaimDisposition.Superseded:
                    wireDecision = WireHostNewer;
                    return true;
                default:
                    wireDecision = 0;
                    return false;
            }
        }

        /// <summary>The reverse of <see cref="TryGetWireDecision"/>; any other byte has no disposition.</summary>
        internal static bool TryGetDispositionOfWire(byte wireDecision,
            out ReturningPeerClaimDisposition disposition)
        {
            switch (wireDecision)
            {
                case WireCurrent:
                    disposition = ReturningPeerClaimDisposition.Current;
                    return true;
                case WireCarryForward:
                    disposition = ReturningPeerClaimDisposition.CarryForward;
                    return true;
                case WireRefused:
                    disposition = ReturningPeerClaimDisposition.Refused;
                    return true;
                case WireNoClaim:
                    disposition = ReturningPeerClaimDisposition.NoClaim;
                    return true;
                case WireHostNewer:
                    disposition = ReturningPeerClaimDisposition.Superseded;
                    return true;
                default:
                    disposition = ReturningPeerClaimDisposition.Invalid;
                    return false;
            }
        }

        /// <summary>
        /// The host's whole wire answer for one decision: the decision byte, the
        /// reason byte (non-zero exactly for a refusal) and whether the answer
        /// carries the decided head (Current, CarryForward and HostNewer only).
        /// False for anything that is not a decision.
        /// </summary>
        internal static bool TryGetWireAnswer(ReturningOrdinaryDecision decision,
            out byte wireDecision, out byte wireReason, out bool carriesHead)
        {
            wireDecision = 0;
            wireReason = 0;
            carriesHead = false;
            if (!ClassifyOrdinary(decision, out ReturningPeerClaimDisposition disposition,
                    out ReturningPeerClaimRefusalReason reason) ||
                !TryGetWireDecision(disposition, out wireDecision))
            {
                wireDecision = 0;
                return false;
            }
            wireReason = (byte)reason;
            carriesHead = CarriesHead(disposition);
            return true;
        }

        /// <summary>
        /// The host's wire answer when it could not read its own records: a
        /// refusal with <see cref="ReturningPeerClaimRefusalReason.HostCouldNotCheck"/>
        /// and no head. It is not a decision and has no
        /// <see cref="ReturningOrdinaryDecision"/>, so the recording path cannot
        /// hold it; a host sends it only after its own retries kept failing.
        /// </summary>
        internal static void GetHostCouldNotCheckWireAnswer(out byte wireDecision,
            out byte wireReason)
        {
            wireDecision = WireRefused;
            wireReason = (byte)ReturningPeerClaimRefusalReason.HostCouldNotCheck;
        }

        /// <summary>
        /// Reads the two wire bytes of a host answer back into a disposition and a
        /// reason. False means the pair is not an answer a host may send: an
        /// unknown decision byte, a refusal with no or an undefined reason, or a
        /// reason on anything but a refusal.
        /// </summary>
        internal static bool TryReadWireAnswer(byte wireDecision, byte wireReason,
            out ReturningPeerClaimDisposition disposition,
            out ReturningPeerClaimRefusalReason reason)
        {
            reason = ReturningPeerClaimRefusalReason.None;
            if (!TryGetDispositionOfWire(wireDecision, out disposition)) return false;
            bool refused = disposition == ReturningPeerClaimDisposition.Refused;
            if (refused != (wireReason != 0) ||
                wireReason > (byte)ReturningPeerClaimRefusalReason.HostCouldNotCheck)
            {
                disposition = ReturningPeerClaimDisposition.Invalid;
                return false;
            }
            reason = (ReturningPeerClaimRefusalReason)wireReason;
            return true;
        }

        /// <summary>
        /// The returning client's check of the host's ordinary-return answer
        /// against everything the client holds itself: the exact claim bytes it
        /// sent (null or empty when it sent no claim), the head the host says it
        /// decided at (null when the answer carries none), the head both sides
        /// agreed on (the SelectedHead agreement) and the record of its own
        /// character in what the host actually served (its character revision and
        /// content digest; zero and null when the client holds none). The wire
        /// carries a head only for Current, CarryForward and HostNewer, and it must
        /// be exactly the agreed reference. Anything but
        /// <see cref="ReturningPeerClaimVerification.NoClaim"/>,
        /// <see cref="ReturningPeerClaimVerification.Accepted"/>,
        /// <see cref="ReturningPeerClaimVerification.Refused"/> or
        /// <see cref="ReturningPeerClaimVerification.HostCouldNotCheck"/> is a
        /// protocol violation. The newcomer verification
        /// (<see cref="VerifyClient"/>) is unchanged.
        /// <list type="bullet">
        /// <item>Current is accepted only when the claim's head is the agreed head
        /// and the served record is the claim's own record.</item>
        /// <item>CarryForward is accepted only when the claim's head is strictly
        /// older than the agreed head (an equal head would have been Current) and
        /// the served record is the claim's own record.</item>
        /// <item>HostNewer is accepted only when the claim's head is not ahead of
        /// the agreed head (an equal revision must be the same manifest) and the
        /// served record is at a strictly higher character revision than the
        /// claim. A served record that is older, or equal in revision with other
        /// content, is exactly what must never be installed: it is a
        /// <see cref="ReturningPeerClaimVerification.RecordMismatch"/>.</item>
        /// <item>A refusal must be one the client can see for itself: a rewind
        /// only when its claim is ahead, a same-revision conflict only at the
        /// agreed revision with another manifest, unproven ancestry only for an
        /// older claim, an older or conflicting host record only when the served
        /// record really is so. Anything else is an
        /// <see cref="ReturningPeerClaimVerification.UnexpectedReason"/>.</item>
        /// <item>A claim ahead of the agreed head is a Rewind for CarryForward and
        /// HostNewer; a Current answer with any other head is a HeadMismatch.</item>
        /// </list>
        /// </summary>
        internal static ReturningPeerClaimVerification VerifyOrdinaryClient(
            byte[] claimPayload, ReturningPeerClaimDisposition disposition,
            ReturningPeerClaimRefusalReason reason,
            CampaignRevisionReference decidedHead, CampaignRevisionReference agreedReference,
            ulong servedCharacterRevision, byte[] servedCharacterDigest)
        {
            if (disposition != ReturningPeerClaimDisposition.NoClaim &&
                disposition != ReturningPeerClaimDisposition.Current &&
                disposition != ReturningPeerClaimDisposition.CarryForward &&
                disposition != ReturningPeerClaimDisposition.Superseded &&
                disposition != ReturningPeerClaimDisposition.Refused)
                return ReturningPeerClaimVerification.UnexpectedDisposition;

            // Only a refusal carries a reason, and it carries a defined one.
            bool refused = disposition == ReturningPeerClaimDisposition.Refused;
            if (refused != (reason != ReturningPeerClaimRefusalReason.None) ||
                (byte)reason > (byte)ReturningPeerClaimRefusalReason.HostCouldNotCheck)
                return ReturningPeerClaimVerification.UnexpectedReason;

            // The host may only answer the claim the client actually sent.
            bool sent = claimPayload != null && claimPayload.Length != 0;
            CharacterRecordLineage lineage = null;
            if (sent)
            {
                if (!ReturningPeerClaim.TryDecode(claimPayload,
                        out ReturningPeerClaim claim, out _) ||
                    !claim.TryGetLineage(out lineage, out _))
                    return ReturningPeerClaimVerification.MissingClaim;
                if (disposition == ReturningPeerClaimDisposition.NoClaim)
                    return ReturningPeerClaimVerification.MissingClaim;
            }
            else if (disposition != ReturningPeerClaimDisposition.NoClaim &&
                reason != ReturningPeerClaimRefusalReason.HostCouldNotCheck)
                return ReturningPeerClaimVerification.MissingClaim;

            // No claim and a refusal carry no head; a decision that installs does.
            if (!CarriesHead(disposition))
            {
                if (decidedHead != null)
                    return ReturningPeerClaimVerification.HeadMismatch;
                if (disposition == ReturningPeerClaimDisposition.NoClaim)
                    return ReturningPeerClaimVerification.NoClaim;
                if (reason == ReturningPeerClaimRefusalReason.HostCouldNotCheck)
                    return ReturningPeerClaimVerification.HostCouldNotCheck;
                return IsPlausibleRefusal(reason, lineage, agreedReference,
                    servedCharacterRevision, servedCharacterDigest)
                        ? ReturningPeerClaimVerification.Refused
                        : ReturningPeerClaimVerification.UnexpectedReason;
            }
            if (decidedHead == null || agreedReference == null ||
                !decidedHead.Equals(agreedReference))
                return ReturningPeerClaimVerification.HeadMismatch;
            if (lineage.Head.CampaignId != agreedReference.CampaignId)
                return ReturningPeerClaimVerification.ForeignCampaign;

            if (disposition == ReturningPeerClaimDisposition.Current)
            {
                if (!HeadEquals(lineage.Head, agreedReference))
                    return ReturningPeerClaimVerification.HeadMismatch;
            }
            else
            {
                if (lineage.Head.Revision > agreedReference.Revision)
                    return ReturningPeerClaimVerification.Rewind;
                if (lineage.Head.Revision == agreedReference.Revision &&
                    (disposition != ReturningPeerClaimDisposition.Superseded ||
                        !HeadEquals(lineage.Head, agreedReference)))
                    return ReturningPeerClaimVerification.HeadMismatch;
            }

            // The answer installs the host's record, so the record the host
            // actually served must be what the answer says it is.
            ServedRecordOrder order = OrderServedRecord(lineage, servedCharacterRevision,
                servedCharacterDigest);
            bool consistent = disposition == ReturningPeerClaimDisposition.Superseded
                ? order == ServedRecordOrder.ServedNewer
                : order == ServedRecordOrder.Same;
            return consistent
                ? ReturningPeerClaimVerification.Accepted
                : ReturningPeerClaimVerification.RecordMismatch;
        }

        private enum ServedRecordOrder
        {
            Unknown,
            Same,
            ServedNewer,
            ServedOlder,
            Conflict
        }

        /// <summary>
        /// Orders the record the host served against the claim's own record by
        /// character revision first, and by content only at the same revision.
        /// No served record (revision zero or no 32-byte digest) is Unknown.
        /// </summary>
        private static ServedRecordOrder OrderServedRecord(CharacterRecordLineage claim,
            ulong servedCharacterRevision, byte[] servedCharacterDigest)
        {
            if (claim == null || servedCharacterRevision == 0UL ||
                servedCharacterDigest == null ||
                servedCharacterDigest.Length != CharacterRecordLineage.DigestBytes)
                return ServedRecordOrder.Unknown;
            if (servedCharacterRevision > claim.CharacterRevision)
                return ServedRecordOrder.ServedNewer;
            if (servedCharacterRevision < claim.CharacterRevision)
                return ServedRecordOrder.ServedOlder;
            byte[] own = claim.GetCharacterDigest();
            for (int i = 0; i < own.Length; i++)
                if (own[i] != servedCharacterDigest[i]) return ServedRecordOrder.Conflict;
            return ServedRecordOrder.Same;
        }

        /// <summary>
        /// Whether a refusal reason can be true for the claim the client sent.
        /// The two protocol reasons are never checked: they end the join as a
        /// protocol refusal whatever the claim is.
        /// </summary>
        private static bool IsPlausibleRefusal(ReturningPeerClaimRefusalReason reason,
            CharacterRecordLineage claim, CampaignRevisionReference agreedReference,
            ulong servedCharacterRevision, byte[] servedCharacterDigest)
        {
            if (reason == ReturningPeerClaimRefusalReason.UnknownCharacter ||
                reason == ReturningPeerClaimRefusalReason.DivergentCampaign)
                return true;
            if (claim == null || agreedReference == null ||
                claim.Head.CampaignId != agreedReference.CampaignId)
                return false;
            bool sameHead = HeadEquals(claim.Head, agreedReference);
            bool older = claim.Head.Revision < agreedReference.Revision;
            switch (reason)
            {
                case ReturningPeerClaimRefusalReason.Rewind:
                    return claim.Head.Revision > agreedReference.Revision;
                case ReturningPeerClaimRefusalReason.SameRevisionConflict:
                    return claim.Head.Revision == agreedReference.Revision && !sameHead;
                case ReturningPeerClaimRefusalReason.UnprovenAncestry:
                    return older;
                case ReturningPeerClaimRefusalReason.HostRecordOlder:
                    return (older || sameHead) &&
                        OrderServedRecord(claim, servedCharacterRevision,
                            servedCharacterDigest) == ServedRecordOrder.ServedOlder;
                case ReturningPeerClaimRefusalReason.HostRecordConflict:
                    return (older || sameHead) &&
                        OrderServedRecord(claim, servedCharacterRevision,
                            servedCharacterDigest) == ServedRecordOrder.Conflict;
                default:
                    return false;
            }
        }

        private static bool CarriesHead(ReturningPeerClaimDisposition disposition)
            => disposition == ReturningPeerClaimDisposition.Current ||
                disposition == ReturningPeerClaimDisposition.CarryForward ||
                disposition == ReturningPeerClaimDisposition.Superseded;

        private static bool HeadEquals(CampaignHeadReference head,
            CampaignRevisionReference reference)
            => head != null && reference != null &&
                head.CampaignId == reference.CampaignId &&
                head.Revision == reference.Revision &&
                string.Equals(head.DigestText, reference.ManifestHashText,
                    StringComparison.Ordinal);
    }
}
