using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Closed reasons an item producer operation refused its authority. They
    /// deliberately contain no peer-controlled text.
    /// </summary>
    internal enum ItemProducerOperationFailure : byte
    {
        None,

        /// <summary>The operation carries no producer attribution.</summary>
        MissingEvidence,

        /// <summary>The operation names no valid install target.</summary>
        MissingTarget,

        /// <summary>The authenticated session, admission or reader is absent.</summary>
        MissingAuthority,

        /// <summary>No campaign head is acknowledged, so nothing can be current.</summary>
        MissingCampaignHead,

        /// <summary>The acknowledged campaign head is no longer the current one.</summary>
        CampaignHeadStale,

        /// <summary>The authenticated operation session is gone, replaced or re-owned.</summary>
        SessionChanged,

        /// <summary>
        /// The character registry session ended or rotated, so its admissions no
        /// longer exist. A reconnect produces this even for the same account.
        /// </summary>
        CharacterSessionChanged,

        /// <summary>
        /// The character registry session is current, but this exact admission
        /// incarnation was superseded by a newer one.
        /// </summary>
        AdmissionChanged,

        /// <summary>The admission and the session name different actors.</summary>
        ActorMismatch,

        /// <summary>The target does not belong to the current campaign head.</summary>
        TargetCampaignMismatch,

        /// <summary>An item may not be installed onto a character who is absent.</summary>
        TargetCharacterNotAdmitted,

        /// <summary>The attribution and the target name different campaigns.</summary>
        EvidenceCampaignMismatch,

        /// <summary>A character-scoped attribution names another character.</summary>
        EvidenceCharacterMismatch,

        /// <summary>A character-scoped attribution is not the acting character's.</summary>
        EvidenceActorMismatch,

        /// <summary>A client attempted host-only campaign or cross-character authority.</summary>
        HostAuthorityRequired,

        /// <summary>The exact target admission ended or was replaced.</summary>
        TargetAdmissionChanged,

        /// <summary>An external identity or head reader could not produce a verdict.</summary>
        AuthorityReadFailed,

        /// <summary>An external read changed the authority, so the operation is refused.</summary>
        AuthorityChangedDuringCallback
    }

    /// <summary>
    /// One item producer operation, bound to an authenticated session and
    /// admission and to the exact campaign head that was current when the
    /// operation began. A durable Steam ID alone is not permission to mutate on
    /// the strength of an old session: this value checks the session and character
    /// admissions against supplied owner/head snapshots. The snapshots are not an
    /// atomic campaign-checkpoint lease; callers must independently fence their
    /// live operation and revalidate after callback-capable native reads.
    /// <para>
    /// The binding is deliberately read-only. It carries no mutation, issues no
    /// receipt and holds no game object: it decides whether the attribution a
    /// caller supplied may be applied to the exact target it supplied, and it
    /// publishes which rule refused when it may not.
    /// </para>
    /// <para>
    /// This is a session/target lifetime check, not proof that the named producer
    /// executed. It neither consumes a per-operation nonce nor authenticates the
    /// caller-supplied readers. Production integration must supply trusted owner
    /// and checkpoint readers and independently bind the producing operation and
    /// each mutation sink; no live lane currently calls this helper.
    /// </para>
    /// </summary>
    internal sealed class ItemProducerOperationAuthority
    {
        private readonly ItemInstallTarget target;
        private readonly ActorOperationSessionBinding session;
        private readonly CharacterHandleContinuation continuation;
        private readonly SteamIdCharacterHandle handle;
        private readonly CharacterHandleContinuation targetContinuation;
        private readonly CampaignRevisionReference head;
        private readonly Func<ulong> currentLobbyOwnerSteamId;
        private readonly Func<CampaignRevisionReference> currentCampaignHead;
        private readonly Func<bool> currentCampaignBinding;

        private ItemProducerOperationAuthority(
            ItemProducerEvidence evidence,
            in ItemInstallTarget target,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation continuation,
            SteamIdCharacterHandle handle,
            CharacterHandleContinuation targetContinuation,
            CampaignRevisionReference head,
            Func<ulong> currentLobbyOwnerSteamId,
            Func<CampaignRevisionReference> currentCampaignHead,
            Func<bool> currentCampaignBinding)
        {
            Evidence = evidence;
            this.target = target;
            this.session = session;
            this.continuation = continuation;
            this.handle = handle;
            this.targetContinuation = targetContinuation;
            this.head = head;
            this.currentLobbyOwnerSteamId = currentLobbyOwnerSteamId;
            this.currentCampaignHead = currentCampaignHead;
            this.currentCampaignBinding = currentCampaignBinding;
        }

        /// <summary>The attribution this operation may apply while it stays current.</summary>
        internal ItemProducerEvidence Evidence { get; }

        internal ItemInstallTarget Target => target;

        /// <summary>The campaign head this operation acknowledged when it began.</summary>
        internal CampaignRevisionReference CampaignHead => head;

        /// <summary>
        /// Reads the enrollment's current head for a worker-registry check. This
        /// is callback-capable and can return null; it is not authority by itself.
        /// </summary>
        internal CampaignRevisionReference ReadCurrentHead()
        {
            try { return currentCampaignHead(); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Callback-free lifetime fence for the exact session/admission and
        /// campaign enrollment retained by this operation. Live product binding
        /// supplies the campaign enrollment's passive-current predicate so a
        /// head-reader callback cannot leave a stale enrollment attached.
        /// </summary>
        internal bool IsPassiveCurrent(out ItemProducerOperationFailure failure)
        {
            if (!RevalidateLocalLifetimes(out failure)) return false;
            if (currentCampaignBinding != null)
            {
                bool current;
                try { current = currentCampaignBinding(); }
                catch (Exception) { current = false; }
                if (!current)
                {
                    failure = ItemProducerOperationFailure.CampaignHeadStale;
                    return false;
                }
            }
            failure = ItemProducerOperationFailure.None;
            return true;
        }

        /// <summary>The authenticated actor this operation acts as.</summary>
        internal ulong ActorSteamId => session.LocalActorSteamId;

        internal ulong LobbyId => session.LobbyId;

        internal static bool TryCreate(
            ItemProducerEvidence evidence,
            in ItemInstallTarget target,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation continuation,
            CampaignRevisionReference acknowledgedHead,
            Func<ulong> currentLobbyOwnerSteamId,
            Func<CampaignRevisionReference> currentCampaignHead,
            out ItemProducerOperationAuthority authority,
            out ItemProducerOperationFailure failure)
            => TryCreate(evidence, in target, session, continuation,
                acknowledgedHead, currentLobbyOwnerSteamId, currentCampaignHead,
                null, out authority, out failure);

        internal static bool TryCreate(
            ItemProducerEvidence evidence,
            in ItemInstallTarget target,
            ActorOperationSessionBinding session,
            CharacterHandleContinuation continuation,
            CampaignRevisionReference acknowledgedHead,
            Func<ulong> currentLobbyOwnerSteamId,
            Func<CampaignRevisionReference> currentCampaignHead,
            Func<bool> currentCampaignBinding,
            out ItemProducerOperationAuthority authority,
            out ItemProducerOperationFailure failure)
        {
            authority = null;
            if (evidence == null)
            {
                failure = ItemProducerOperationFailure.MissingEvidence;
                return false;
            }
            if (!ItemInstallTarget.TryCreate(target.Context, target.CampaignId,
                    target.CharacterSteamId, out ItemInstallTarget validTarget, out _))
            {
                failure = ItemProducerOperationFailure.MissingTarget;
                return false;
            }
            if (session == null || continuation == null ||
                currentLobbyOwnerSteamId == null || currentCampaignHead == null)
            {
                failure = ItemProducerOperationFailure.MissingAuthority;
                return false;
            }
            if (acknowledgedHead == null)
            {
                failure = ItemProducerOperationFailure.MissingCampaignHead;
                return false;
            }
            if (!IsAttributionConsistent(evidence, in validTarget, out failure))
                return false;

            // The session names the actor this operation acts as, and the
            // admission must be that same actor's. An admission minted for one
            // account can never authorize work on behalf of another.
            if (session.LocalActorSteamId == 0UL ||
                continuation.SteamId != session.LocalActorSteamId)
            {
                failure = ItemProducerOperationFailure.ActorMismatch;
                return false;
            }

            // Being admitted is not permission to act for another character.
            // Only a current host can deliver campaign-wide evidence or address
            // campaign/other-character targets. Character-scoped evidence still
            // belongs to the actor, including on the host.
            if (evidence.IsCharacterScoped &&
                evidence.CharacterSteamId != session.LocalActorSteamId)
            {
                failure = ItemProducerOperationFailure.EvidenceActorMismatch;
                return false;
            }
            if (session.Role != ActorOperationSessionRole.Host &&
                (!evidence.IsCharacterScoped || !validTarget.IsCharacterRecord ||
                 validTarget.CharacterSteamId != session.LocalActorSteamId))
            {
                failure = ItemProducerOperationFailure.HostAuthorityRequired;
                return false;
            }

            if (!SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle resolved, out CharacterHandleFailure _))
            {
                failure = ItemProducerOperationFailure.CharacterSessionChanged;
                return false;
            }

            CharacterHandleContinuation targetAdmission = null;
            if (validTarget.IsCharacterRecord &&
                (!SteamIdCharacterResolver.TryResolve(validTarget.CharacterSteamId,
                     out SteamIdCharacterHandle targetHandle, out _) ||
                 !SteamIdCharacterResolver.TryCapture(targetHandle,
                     out targetAdmission, out _)))
            {
                failure = ItemProducerOperationFailure.TargetCharacterNotAdmitted;
                return false;
            }

            var candidate = new ItemProducerOperationAuthority(evidence, in validTarget,
                session, continuation, resolved, targetAdmission, acknowledgedHead,
                currentLobbyOwnerSteamId, currentCampaignHead, currentCampaignBinding);
            if (!candidate.IsCurrent(out failure)) return false;
            authority = candidate;
            failure = ItemProducerOperationFailure.None;
            return true;
        }

        /// <summary>
        /// The attribution and the target must name the same campaign, and a
        /// character-scoped attribution must name the target's own character.
        /// A campaign-wide attribution may still deliver to any character of its
        /// campaign, so a host reward reaches the guest it was meant for.
        /// </summary>
        private static bool IsAttributionConsistent(ItemProducerEvidence evidence,
            in ItemInstallTarget target, out ItemProducerOperationFailure failure)
        {
            failure = ItemProducerOperationFailure.EvidenceCampaignMismatch;
            if (evidence.CampaignId != target.CampaignId) return false;
            if (evidence.IsCharacterScoped &&
                evidence.CharacterSteamId != target.CharacterSteamId)
            {
                failure = ItemProducerOperationFailure.EvidenceCharacterMismatch;
                return false;
            }
            failure = ItemProducerOperationFailure.None;
            return true;
        }

        /// <summary>
        /// Check the supplied owner/head snapshots and exact internal session and
        /// actor/target admissions. The terminal callback-free check fences those
        /// internal lifetimes only: it cannot detect a reader returning an old
        /// head while changing external owner/checkpoint state without retiring
        /// a local binding. A live coordinator must provide that independent
        /// revision fence; repeated reader calls are not atomic checkpoint proof.
        /// Callers must also revalidate before mutation and after native callbacks.
        /// A failure after the first pass is reported as a mid-callback change,
        /// with the specific reason alongside it.
        /// </summary>
        internal bool IsCurrent(out ItemProducerOperationFailure failure)
            => IsCurrent(out failure, out _);

        internal bool IsCurrent(out ItemProducerOperationFailure failure,
            out ItemProducerOperationFailure changedDuringCallback)
        {
            changedDuringCallback = ItemProducerOperationFailure.None;
            if (!Revalidate(out failure)) return false;

            // The reads above cross into native and Steam code that may run
            // callbacks. Recheck the exact local binding after the last of them,
            // so an internal session or admission replaced during a callback
            // cannot be observed as current by the outer call. External head and
            // owner snapshots still require a live coordinator's revision fence.
            if (Revalidate(out ItemProducerOperationFailure midCallback) &&
                IsPassiveCurrent(out midCallback))
            {
                failure = ItemProducerOperationFailure.None;
                return true;
            }
            changedDuringCallback = midCallback;
            failure = ItemProducerOperationFailure.AuthorityChangedDuringCallback;
            return false;
        }

        private bool Revalidate(out ItemProducerOperationFailure failure)
        {
            // Readers can run native callbacks (or throw). The final check in
            // IsCurrent is deliberately callback-free: repeating readers alone
            // always leaves a last callback able to revoke earlier checks.
            try
            {
                return RevalidateWithReaders(out failure);
            }
            catch (Exception)
            {
                failure = ItemProducerOperationFailure.AuthorityReadFailed;
                return false;
            }
        }

        private bool RevalidateWithReaders(out ItemProducerOperationFailure failure)
        {
            failure = ItemProducerOperationFailure.SessionChanged;
            if (!ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, currentLobbyOwnerSteamId(),
                    out ActorOperationSessionBinding current, out _) ||
                !ReferenceEquals(current, session))
                return false;

            failure = ItemProducerOperationFailure.CharacterSessionChanged;
            if (!SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle resolved,
                    out CharacterHandleFailure registryFailure) ||
                !ReferenceEquals(resolved, handle))
            {
                failure = registryFailure == CharacterHandleFailure.AdmissionChanged
                    ? ItemProducerOperationFailure.AdmissionChanged
                    : ItemProducerOperationFailure.CharacterSessionChanged;
                return false;
            }

            failure = ItemProducerOperationFailure.ActorMismatch;
            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle local, out _) ||
                !ReferenceEquals(local, handle))
                return false;

            failure = ItemProducerOperationFailure.MissingCampaignHead;
            CampaignRevisionReference currentHead = currentCampaignHead();
            if (currentHead == null) return false;

            failure = ItemProducerOperationFailure.CampaignHeadStale;
            if (currentHead != head) return false;

            failure = ItemProducerOperationFailure.TargetCampaignMismatch;
            if (target.CampaignId != head.CampaignId) return false;

            return RevalidateTargetAdmission(out failure);
        }

        private bool RevalidateLocalLifetimes(out ItemProducerOperationFailure failure)
        {
            failure = ItemProducerOperationFailure.SessionChanged;
            if (!ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId, out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, session))
                return false;

            failure = ItemProducerOperationFailure.CharacterSessionChanged;
            if (!SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle resumed, out CharacterHandleFailure refused) ||
                !ReferenceEquals(resumed, handle))
            {
                if (refused == CharacterHandleFailure.AdmissionChanged)
                    failure = ItemProducerOperationFailure.AdmissionChanged;
                return false;
            }
            return RevalidateTargetAdmission(out failure);
        }

        private bool RevalidateTargetAdmission(out ItemProducerOperationFailure failure)
        {
            if (target.IsCharacterRecord)
            {
                failure = ItemProducerOperationFailure.TargetAdmissionChanged;
                if (!SteamIdCharacterResolver.TryResume(targetContinuation,
                        out SteamIdCharacterHandle admitted, out _) ||
                    admitted.SteamId != target.CharacterSteamId)
                    return false;
            }

            failure = ItemProducerOperationFailure.None;
            return true;
        }

        /// <summary>
        /// Decide the custody question for one claim while this authority is
        /// current. A stale session, a revoked admission or an advanced campaign
        /// head refuses before the custody policy is consulted, so a legitimately
        /// attributed item still cannot be installed through an authority that
        /// has since ended.
        /// </summary>
        internal bool TryAuthorize(in ItemProducerClaim claim,
            out ItemProducerFailure producerFailure,
            out ItemProducerOperationFailure failure)
        {
            producerFailure = ItemProducerFailure.None;
            if (!IsCurrent(out failure)) return false;
            if (!ItemProducerCustodyPolicy.Decide(in claim, in target, Evidence,
                    out producerFailure))
            {
                failure = ItemProducerOperationFailure.None;
                return false;
            }
            failure = ItemProducerOperationFailure.None;
            return true;
        }

        /// <summary>Short token for logs and error strings. Never includes user text.</summary>
        internal static string Describe(ItemProducerOperationFailure failure)
        {
            switch (failure)
            {
                case ItemProducerOperationFailure.None: return "none";
                case ItemProducerOperationFailure.MissingEvidence: return "missing_evidence";
                case ItemProducerOperationFailure.MissingTarget: return "missing_target";
                case ItemProducerOperationFailure.MissingAuthority: return "missing_authority";
                case ItemProducerOperationFailure.MissingCampaignHead: return "missing_campaign_head";
                case ItemProducerOperationFailure.CampaignHeadStale: return "campaign_head_stale";
                case ItemProducerOperationFailure.SessionChanged: return "session_changed";
                case ItemProducerOperationFailure.CharacterSessionChanged:
                    return "character_session_changed";
                case ItemProducerOperationFailure.AdmissionChanged: return "admission_changed";
                case ItemProducerOperationFailure.ActorMismatch: return "actor_mismatch";
                case ItemProducerOperationFailure.TargetCampaignMismatch:
                    return "target_campaign_mismatch";
                case ItemProducerOperationFailure.TargetCharacterNotAdmitted:
                    return "target_character_not_admitted";
                case ItemProducerOperationFailure.EvidenceCampaignMismatch:
                    return "evidence_campaign_mismatch";
                case ItemProducerOperationFailure.EvidenceCharacterMismatch:
                    return "evidence_character_mismatch";
                case ItemProducerOperationFailure.EvidenceActorMismatch:
                    return "evidence_actor_mismatch";
                case ItemProducerOperationFailure.HostAuthorityRequired:
                    return "host_authority_required";
                case ItemProducerOperationFailure.TargetAdmissionChanged:
                    return "target_admission_changed";
                case ItemProducerOperationFailure.AuthorityReadFailed:
                    return "authority_read_failed";
                case ItemProducerOperationFailure.AuthorityChangedDuringCallback:
                    return "authority_changed_during_callback";
                default: return "unknown";
            }
        }
    }
}
