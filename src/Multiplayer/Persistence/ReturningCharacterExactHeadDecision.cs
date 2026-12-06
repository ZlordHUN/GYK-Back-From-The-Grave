using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Why <see cref="ReturningCharacterExactHeadDecision.TryDecide"/> reached no
    /// verdict. Neither value is a decision: nothing may be recorded for it and it
    /// is never answered as a rollback or a conflict.
    /// </summary>
    internal enum ReturningExactHeadUnavailable
    {
        /// <summary>A verdict was reached.</summary>
        None = 0,
        /// <summary>
        /// The caller's inputs cannot be decided (no or a mismatched served head,
        /// no usable store root) or the decision failed internally. The detail
        /// token says which.
        /// </summary>
        NotDecidable = 1,
        /// <summary>
        /// The host could not read the history evidence the verdict needs right
        /// now (the node store would not open, or a node could not be read). The
        /// claim may be perfectly good: ask again, and if it keeps failing, say
        /// that the host could not read its records, never that the peer's record
        /// conflicts.
        /// </summary>
        EvidenceUnreadable = 2
    }

    /// <summary>
    /// The read-only carry-forward decision for one returning character at one
    /// exact, already verified head. It is the cascade the store's recovering
    /// reader runs once it has opened its current head (retained records, then a
    /// history membership proof or the head's own continue link), but it is
    /// decided against the head the caller names and not against whatever head
    /// the store holds now, and it never rewrites an index or a witness, takes a
    /// lease, selects, installs or writes anything.
    /// <para>
    /// The caller supplies the verified manifest; this type never reopens the
    /// committed container. The only storage it reads is the persisted history
    /// node store, and only when a claim older than the head sits inside the
    /// head's own history segment. A claim more than one link older than the head
    /// that the segment does not cover (a manifest without a segment, or a claim
    /// that predates the segment) is reported as unproven by this bounded reader
    /// rather than guessed.
    /// </para>
    /// <para>
    /// Two callers share it: the returning-character shadow (which opens the
    /// store's head once per observation and decides each joining actor through
    /// <see cref="ServedHead"/>) and the host side of the ordinary-return claim
    /// exchange (through <see cref="TryDecide"/>, which also orders the two
    /// character revisions and tells unreadable evidence from a verdict).
    /// </para>
    /// </summary>
    internal static class ReturningCharacterExactHeadDecision
    {
        /// <summary>
        /// Decides one authenticated peer's claim at the exact served head. A true
        /// return is a definitive verdict: <paramref name="decision"/> says it, and
        /// <paramref name="failure"/> and <paramref name="detail"/> explain a
        /// refusal. A false return means no verdict was reached
        /// (<paramref name="decision"/> is <see cref="ReturningOrdinaryDecision.None"/>,
        /// <paramref name="unavailable"/> says which kind and
        /// <paramref name="detail"/> names why with a code-owned token) and is
        /// never terminal: the caller must not record or answer it as a refusal
        /// and may ask again.
        /// <list type="bullet">
        /// <item>The peer must hold a record at the served head, whatever it
        /// claims: without one (or with no actor) the verdict is UnknownCharacter,
        /// also for a no-claim frame.</item>
        /// <item>The carry-forward cascade then decides the claim's head: ahead
        /// (Rewind), the served revision with another manifest
        /// (SameRevisionConflict), another campaign (DivergentCampaign), not
        /// provably an ancestor (UnprovenAncestry).</item>
        /// <item>With the ancestry proven, the two character revisions are
        /// ordered. The same revision and content is Current (the claim is the
        /// served head) or CarryForward (an older head). A host record at a higher
        /// character revision is HostNewer. A host record at a lower revision is
        /// HostRecordOlder and one at the same revision with other content is
        /// HostRecordConflict: both are refusals, because installing either would
        /// roll back or overwrite the player's own record.</item>
        /// <item>History evidence that could not be read is not a verdict:
        /// <see cref="ReturningExactHeadUnavailable.EvidenceUnreadable"/> with
        /// <c>history_unreadable</c>. Only evidence that was read and does not
        /// prove the claim is UnprovenAncestry.</item>
        /// </list>
        /// </summary>
        internal static bool TryDecide(CheckpointManifest servedManifest,
            CampaignRevisionReference servedReference, string storeRoot, ulong actor,
            CharacterRecordLineage claim, out ReturningOrdinaryDecision decision,
            out ReturningExactHeadUnavailable unavailable, out CampaignHeadFailure failure,
            out string detail)
        {
            decision = ReturningOrdinaryDecision.None;
            unavailable = ReturningExactHeadUnavailable.NotDecidable;
            failure = CampaignHeadFailure.None;
            detail = null;
            try
            {
                // The store root and the served head come first: without a usable
                // root, or with a manifest that is not exactly the served
                // reference, nothing is decided, not even a claim-only verdict.
                if (string.IsNullOrEmpty(storeRoot))
                {
                    detail = "store_unavailable";
                    return false;
                }
                if (!CheckpointPublicationStore.TryResolveRoot(storeRoot, out string rootPath,
                        out _))
                {
                    detail = "store_invalid_root";
                    return false;
                }
                if (!ServedHead.TryCreate(servedManifest, servedReference, rootPath,
                        out ServedHead head, out string notUsable))
                {
                    detail = notUsable;
                    return false;
                }

                // The exchange is for enrolled players only: a peer the served
                // head holds no record for is unknown whatever it claims, and a
                // no-claim frame from it is not answered "no claim".
                if (actor == 0UL ||
                    !head.TryGetRecord(actor, out CheckpointCharacterReference hostRecord))
                {
                    failure = actor == 0UL
                        ? CampaignHeadFailure.InvalidSteamId
                        : CampaignHeadFailure.MissingReference;
                    return Decided(ReturningOrdinaryDecision.UnknownCharacter, out decision,
                        out unavailable);
                }
                if (claim == null)
                {
                    failure = CampaignHeadFailure.MissingReference;
                    return Decided(ReturningOrdinaryDecision.NoClaim, out decision,
                        out unavailable);
                }
                if (actor != claim.SteamId)
                {
                    failure = CampaignHeadFailure.InvalidSteamId;
                    return Decided(ReturningOrdinaryDecision.UnknownCharacter, out decision,
                        out unavailable);
                }

                CharacterRecordDecision cascade = head.DecideCore(actor, claim,
                    out CampaignHeadFailure cascadeFailure, out string cascadeDetail,
                    out bool evidenceUnreadable);
                if (evidenceUnreadable)
                {
                    // The evidence could not be read. That says nothing about the
                    // claim, so it is no verdict and is never kept as one.
                    unavailable = ReturningExactHeadUnavailable.EvidenceUnreadable;
                    detail = "history_unreadable";
                    return false;
                }

                ReturningOrdinaryDecision ordered;
                switch (cascade)
                {
                    case CharacterRecordDecision.Current:
                        ordered = ReturningOrdinaryDecision.Current;
                        break;
                    case CharacterRecordDecision.CarryForward:
                        ordered = ReturningOrdinaryDecision.CarryForward;
                        break;
                    case CharacterRecordDecision.SupersededByHostRecord:
                        // The cascade only says the host's row is not the claim's
                        // row. Which of the two is newer decides the answer.
                        ordered = OrderHostRecord(hostRecord, claim, out cascadeDetail);
                        break;
                    case CharacterRecordDecision.UnknownCharacter:
                        ordered = ReturningOrdinaryDecision.UnknownCharacter;
                        break;
                    case CharacterRecordDecision.DivergentCampaign:
                        ordered = ReturningOrdinaryDecision.DivergentCampaign;
                        break;
                    case CharacterRecordDecision.Rewind:
                        ordered = ReturningOrdinaryDecision.Rewind;
                        break;
                    case CharacterRecordDecision.SameRevisionConflict:
                        ordered = ReturningOrdinaryDecision.SameRevisionConflict;
                        break;
                    case CharacterRecordDecision.UnprovenAncestry:
                        ordered = ReturningOrdinaryDecision.UnprovenAncestry;
                        break;
                    default:
                        ordered = ReturningOrdinaryDecision.None;
                        break;
                }
                if (ordered == ReturningOrdinaryDecision.None)
                {
                    detail = "decision_failed";
                    return false;
                }
                failure = cascadeFailure;
                detail = cascadeDetail;
                return Decided(ordered, out decision, out unavailable);
            }
            catch (Exception)
            {
                // A failure is no verdict. It is never turned into a refusal.
                decision = ReturningOrdinaryDecision.None;
                unavailable = ReturningExactHeadUnavailable.NotDecidable;
                failure = CampaignHeadFailure.None;
                detail = "decision_failed";
                return false;
            }
        }

        private static bool Decided(ReturningOrdinaryDecision verdict,
            out ReturningOrdinaryDecision decision,
            out ReturningExactHeadUnavailable unavailable)
        {
            decision = verdict;
            unavailable = ReturningExactHeadUnavailable.None;
            return true;
        }

        /// <summary>
        /// Orders the host's record against the claim's own record once the
        /// cascade has proven the claim's ancestry and found the two rows unequal:
        /// by character revision first, and by content only at the same revision.
        /// A publication only ever lets a row stay identical or advance by one, and
        /// a claim copies the row of the head it names, so an intact local record
        /// can only meet a host record that is ahead; the two refusals mean a
        /// damaged or forged record, or a host chain that broke its own rule.
        /// </summary>
        private static ReturningOrdinaryDecision OrderHostRecord(
            CheckpointCharacterReference hostRecord, CharacterRecordLineage claim,
            out string detail)
        {
            detail = null;
            if (hostRecord == null || hostRecord.State == null)
                return ReturningOrdinaryDecision.None;
            if (hostRecord.Revision > claim.CharacterRevision)
                return ReturningOrdinaryDecision.HostNewer;
            if (hostRecord.Revision < claim.CharacterRevision)
            {
                detail = "host_record_behind_claim";
                return ReturningOrdinaryDecision.HostRecordOlder;
            }
            byte[] host = hostRecord.State.GetHash();
            byte[] own = claim.GetCharacterDigest();
            bool same = host != null && host.Length == own.Length;
            for (int i = 0; same && i < own.Length; i++) same = host[i] == own[i];
            if (same)
                // The cascade called identical rows unequal: decide nothing.
                return ReturningOrdinaryDecision.None;
            detail = "host_record_differs_at_revision";
            return ReturningOrdinaryDecision.HostRecordConflict;
        }

        /// <summary>
        /// One verified head, adopted from the caller's manifest: its retained
        /// character records and its own head reference. It holds no open file and
        /// can decide any number of actors.
        /// </summary>
        internal sealed class ServedHead
        {
            private readonly string rootPath;
            private readonly CheckpointManifest manifest;
            private readonly RetainedCharacterRecords retained;
            private readonly CampaignHeadReference head;

            private ServedHead(string rootPath, CheckpointManifest manifest,
                RetainedCharacterRecords retained, CampaignHeadReference head)
            {
                this.rootPath = rootPath;
                this.manifest = manifest;
                this.retained = retained;
                this.head = head;
            }

            /// <summary>
            /// Adopts <paramref name="manifest"/> as the head named by
            /// <paramref name="reference"/>. It is refused, before any decision,
            /// when the manifest is absent or is not exactly that reference.
            /// <paramref name="rootPath"/> is the resolved store root the history
            /// node store is read from.
            /// </summary>
            internal static bool TryCreate(CheckpointManifest manifest,
                CampaignRevisionReference reference, string rootPath,
                out ServedHead served, out string detail)
            {
                served = null;
                detail = null;
                if (manifest == null || reference == null)
                {
                    detail = "served_head_missing";
                    return false;
                }
                if (!CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference actual, out _) ||
                    !actual.Equals(reference))
                {
                    detail = "served_manifest_mismatch";
                    return false;
                }
                if (!RetainedCharacterRecords.TryFromManifest(manifest,
                        out RetainedCharacterRecords retained, out _) ||
                    !CampaignHeadReference.TryCreate(reference.CampaignId,
                        reference.Revision, reference.GetManifestHash(),
                        out CampaignHeadReference head, out _))
                {
                    detail = "served_manifest_unusable";
                    return false;
                }
                served = new ServedHead(rootPath, manifest, retained, head);
                return true;
            }

            /// <summary>
            /// The host's record of one character at this head. False when the
            /// head holds none.
            /// </summary>
            internal bool TryGetRecord(ulong actor, out CheckpointCharacterReference record)
                => retained.TryGet(actor, out record);

            /// <summary>
            /// The cascade <c>DecideReturnAtCurrent</c> runs once the head is
            /// open, using only read-only evidence: the retained records decide
            /// every claim at or beyond the head and every unknown actor; an
            /// older claim needs a history membership proof or the head's own
            /// continue link, and is reported unproven otherwise. This is the
            /// shadow's view: it reports history evidence that could not be read
            /// as unproven, exactly as it always has.
            /// </summary>
            internal CharacterRecordDecision Decide(ulong actor, CharacterRecordLineage claim,
                out CampaignHeadFailure ancestryFailure, out string detail)
                => DecideCore(actor, claim, out ancestryFailure, out detail, out _);

            /// <summary>
            /// The same cascade, also saying whether an unproven result only means
            /// the history evidence could not be read (the node store would not
            /// open, or a node read failed) rather than that the evidence was read
            /// and does not prove the claim. The decision, failure and detail are
            /// exactly what <see cref="Decide"/> returns.
            /// </summary>
            internal CharacterRecordDecision DecideCore(ulong actor,
                CharacterRecordLineage claim, out CampaignHeadFailure ancestryFailure,
                out string detail, out bool evidenceUnreadable)
            {
                detail = null;
                evidenceUnreadable = false;
                if (!retained.TryGet(actor, out _) ||
                    claim.Head.CampaignId != head.CampaignId ||
                    claim.Head.Revision >= head.Revision)
                    return retained.DecideReturn(actor, claim, head, (CampaignHeadChain)null,
                        out ancestryFailure);

                if (manifest.HasHistory && claim.Head.Revision >= manifest.HistoryStartRevision)
                {
                    if (CampaignRevisionReference.TryCreate(claim.Head.CampaignId,
                            claim.Head.Revision, claim.Head.GetDigest(),
                            out CampaignRevisionReference selected, out _))
                    {
                        if (!CheckpointHistoryStore.TryOpen(rootPath,
                                out CheckpointHistoryStore historyStore, out _))
                            evidenceUnreadable = true;
                        else if (!CheckpointHistory.TryCreateMembershipProof(manifest, selected,
                                     historyStore, out CheckpointHistoryMembershipProof proof,
                                     out CheckpointHistoryFailure proofFailure))
                            // A node that is missing, locked or damaged is evidence
                            // that could not be read. Nodes that were read and do
                            // not fold to the head's frontier are a real mismatch.
                            evidenceUnreadable =
                                proofFailure == CheckpointHistoryFailure.NodeReadFailed ||
                                proofFailure == CheckpointHistoryFailure.MissingNode ||
                                proofFailure == CheckpointHistoryFailure.InvalidHash;
                        else if (CheckpointHistory.TryVerifyMembership(manifest, proof,
                                     out VerifiedCheckpointAncestry ancestry, out _))
                            return retained.DecideReturn(actor, claim, head, ancestry,
                                out ancestryFailure);
                    }
                    ancestryFailure = CampaignHeadFailure.UnprovenAncestry;
                    detail = "history_proof_unavailable";
                    return CharacterRecordDecision.UnprovenAncestry;
                }

                CampaignRevisionReference parent = manifest.Lineage?.Parent;
                if (manifest.Lineage != null &&
                    manifest.Lineage.Kind == CampaignLineageKind.Continue && parent != null &&
                    parent.CampaignId == claim.Head.CampaignId &&
                    parent.Revision == claim.Head.Revision &&
                    string.Equals(parent.ManifestHashText, claim.Head.DigestText,
                        StringComparison.Ordinal) &&
                    CampaignHeadLink.TryCreate(head, CampaignLineageKind.Continue, claim.Head,
                        out CampaignHeadLink link, out _) &&
                    CampaignHeadChain.TryCreate(new[] { link }, out CampaignHeadChain chain,
                        out _))
                    return retained.DecideReturn(actor, claim, head, chain,
                        out ancestryFailure);

                ancestryFailure = CampaignHeadFailure.UnprovenAncestry;
                detail = "ancestry_beyond_read_only_depth";
                return CharacterRecordDecision.UnprovenAncestry;
            }
        }
    }
}
