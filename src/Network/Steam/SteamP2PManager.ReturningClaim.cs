using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    // The host side of the ordinary returning-player claim (opcode-124 kind 11). A
    // returning player's client sends its own last recorded character lineage, or an
    // explicit "no claim", after it agreed the host's served head; the client sends it
    // from its native-entry probe and consumes kind 12 through ReturningClaimDecisionGate.
    // The host decides it read-only at that exact head, records the decision once per
    // peer, session and attempt, and answers with kind 12.
    //
    // What one claim reads on the main thread (nothing else, and never the head, its
    // container, the revision index, the transition witness, a lease or a journal):
    //  - the pinned served manifest and reference, already in memory (the per-attempt
    //    source owner holds them), hashed once to prove they are the served reference;
    //  - the store root's directory attributes (one resolve of the path), and only for a
    //    claim older than the served head and inside the head's history segment: the
    //    history node store is opened (attribute checks only) and the membership proof
    //    reads, per level of the proof, one node locator and one node body, each a file
    //    of a few dozen bytes, behind a dozen directory attribute checks. The proof has
    //    one level per doubling of the segment's length, so about ten levels for a
    //    thousand revisions. Nothing is written or created.
    //  - A frame that is a replay of a recorded decision, or that fails any check before
    //    the decision, reads nothing at all.
    // The reads are bounded by the claim budget (eight frames in sixty seconds for one
    // sender, charged before anything else) and by the table: one decision is recorded
    // per peer, session and attempt, so only a claim whose evidence could not be read
    // (never recorded) is decided again, and at most eight times a minute.
    public partial class SteamP2PManager
    {
        // Implemented here. A harness that compiles the transfer runtime without this
        // partial keeps the previous behaviour: the host reads no kind-11 frame.
        partial void HandleHostReturningClaim(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            try
            {
                HandleReturningClaimFrame(sender, frame);
            }
            catch (Exception ex)
            {
                // A fault is no verdict: nothing was recorded and nothing is answered.
                CoopMod.Logger.LogWarning(ReturningClaimLogPrefix + "A claim from peer " +
                    sender.m_SteamID + " faulted and was dropped (" + ex.GetType().Name + ").");
            }
        }

        partial void NoteHostReturningClaimAgreement(HostCheckpointTransfer transfer)
        {
            try
            {
                RecordReturningClaimAgreement(transfer);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(ReturningClaimLogPrefix +
                    "An agreement could not be recorded (" + ex.GetType().Name +
                    "); that peer's claim will not be read.");
            }
        }

        // The peer left: its decisions, agreements, unreadable counts and claim window
        // go, in every attempt. A claim presented later is decided fresh.
        partial void RetireReturningClaimsForPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil) return;
            ulong id = peer.m_SteamID;
            foreach (ReturningClaimAttempt state in returningClaimAttempts)
                state.RetirePeer(id);
            returningClaimWindows.RemoveAll(window => window.Sender == id);
        }

        // The session ended or was replaced: every table of it goes with it.
        partial void RetireReturningClaimsForSession(ActorOperationSessionBinding session)
        {
            if (session == null) return;
            returningClaimAttempts.RemoveAll(state => ReferenceEquals(state.Session, session));
            returningClaimWindows.Clear();
        }

        private void DropReturningClaimAttemptsOfSession(ActorOperationSessionBinding session)
        {
            if (session == null) return;
            returningClaimAttempts.RemoveAll(state => ReferenceEquals(state.Session, session));
        }

        // An attempt that can never bind a request again (it was replaced, or its
        // accepted running join lapsed) takes its decisions with it.
        partial void PruneReturningClaimAttempts()
        {
            if (returningClaimAttempts.Count == 0) return;
            returningClaimAttempts.RemoveAll(state =>
                !IsHostTransferAttemptAdmittable(state.Attempt, state.Session));
        }

        private const string ReturningClaimLogPrefix = "[ReturningClaim] ";
        private const int MaximumReturningClaimAttempts = 16;
        private const int MaximumReturningClaimPeersPerAttempt = 8;
        private const int MaximumReturningClaimWindows = 16;

        /// <summary>
        /// The third time the host cannot read its own history evidence for one peer
        /// and attempt, it tells that peer so (never a rollback or a conflict). The
        /// first two are not answered: the client resends and the read is tried again.
        /// </summary>
        internal const int ReturningClaimUnreadableBeforeAnswer = 3;

#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
        // A deterministic seam for the one step that touches storage: it replaces the
        // decision of the served head so a test can force unreadable evidence and run a
        // callback while the decision is "in flight". It carries no authority and is
        // absent from production builds.
        internal delegate bool ReturningClaimDecider(CheckpointManifest servedManifest,
            CampaignRevisionReference servedReference, string storeRoot, ulong actor,
            CharacterRecordLineage claim, out ReturningOrdinaryDecision decision,
            out ReturningExactHeadUnavailable unavailable, out CampaignHeadFailure failure,
            out string detail);

        internal static ReturningClaimDecider ReturningClaimDeciderForTest;

        // Counts every decision the handler asks for, whether the production decider or
        // the seam above answers it, so a test that installs no seam proves the production
        // call ran.
        internal static int ReturningClaimDecisionCallsForTest;
#endif

        private static bool DecideReturningClaim(CheckpointManifest servedManifest,
            CampaignRevisionReference servedReference, string storeRoot, ulong actor,
            CharacterRecordLineage claim, out ReturningOrdinaryDecision decision,
            out ReturningExactHeadUnavailable unavailable, out CampaignHeadFailure failure,
            out string detail)
        {
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            ReturningClaimDecisionCallsForTest++;
            if (ReturningClaimDeciderForTest != null)
                return ReturningClaimDeciderForTest(servedManifest, servedReference,
                    storeRoot, actor, claim, out decision, out unavailable, out failure,
                    out detail);
#endif
            return ReturningCharacterExactHeadDecision.TryDecide(servedManifest,
                servedReference, storeRoot, actor, claim, out decision, out unavailable,
                out failure, out detail);
        }

        // The agreement a peer reached on the attempt's served head: its accepted
        // SelectedHead digest and the head it names. Written only when the peer's
        // authenticated SelectedHeadAccepted retires its transfer row.
        private sealed class ReturningClaimAgreement
        {
            internal ulong Peer;
            internal byte[] Digest;
            internal CampaignRevisionReference Reference;
            internal bool Conflicted;
        }

        // How often one peer's history evidence could not be read in this attempt.
        private sealed class ReturningClaimUnreadable
        {
            internal ulong Peer;
            internal int Count;
        }

        // Everything the host keeps about returning claims for one exact attempt, so
        // that the attempt ending drops all of it at once. The decision table is this
        // lane's own instance: the newcomer lane never shares it and nothing here ever
        // calls its newcomer entry point.
        private sealed class ReturningClaimAttempt
        {
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly ReturningPeerClaimTransport Decisions =
                new ReturningPeerClaimTransport();
            internal readonly List<ReturningClaimAgreement> Agreements =
                new List<ReturningClaimAgreement>();
            internal readonly List<ReturningClaimUnreadable> Unreadable =
                new List<ReturningClaimUnreadable>();

            internal ReturningClaimAttempt(WorldEntryLoadAttempt attempt,
                ActorOperationSessionBinding session)
            {
                Attempt = attempt;
                Session = session;
            }

            internal void RetirePeer(ulong peer)
            {
                Decisions.RetirePeer(peer);
                Agreements.RemoveAll(agreement => agreement.Peer == peer);
                Unreadable.RemoveAll(entry => entry.Peer == peer);
            }

            internal bool TryRecordAgreement(ulong peer, byte[] digest,
                CampaignRevisionReference reference, out bool conflicted)
            {
                conflicted = false;
                foreach (ReturningClaimAgreement existing in Agreements)
                {
                    if (existing.Peer != peer) continue;
                    // The first agreement stays. A different one for the same peer and
                    // attempt marks the peer conflicted for good: its claims are refused.
                    if (existing.Conflicted) { conflicted = true; return false; }
                    if (ReceivedCheckpointIdentitySupport.BytesEqual(existing.Digest, digest) &&
                        existing.Reference.Equals(reference)) return true;
                    existing.Conflicted = true;
                    conflicted = true;
                    return false;
                }
                if (Agreements.Count >= MaximumReturningClaimPeersPerAttempt) return false;
                Agreements.Add(new ReturningClaimAgreement
                {
                    Peer = peer,
                    Digest = (byte[])digest.Clone(),
                    Reference = reference
                });
                return true;
            }

            internal ReturningClaimAgreement FindAgreement(ulong peer)
            {
                foreach (ReturningClaimAgreement agreement in Agreements)
                    if (agreement.Peer == peer) return agreement;
                return null;
            }

            internal int NoteUnreadable(ulong peer)
            {
                foreach (ReturningClaimUnreadable entry in Unreadable)
                {
                    if (entry.Peer != peer) continue;
                    if (entry.Count < int.MaxValue) entry.Count++;
                    return entry.Count;
                }
                if (Unreadable.Count >= MaximumReturningClaimPeersPerAttempt) return 0;
                Unreadable.Add(new ReturningClaimUnreadable { Peer = peer, Count = 1 });
                return 1;
            }

            internal void ClearUnreadable(ulong peer) =>
                Unreadable.RemoveAll(entry => entry.Peer == peer);
        }

        // One sender's frame window for kind 11. Its own table: the replica-report
        // bucket is keyed by sender and checkpoint and is not shared.
        private sealed class ReturningClaimWindow
        {
            internal ulong Sender;
            internal float Start;
            internal int Count;
            internal bool Logged;
        }

        private readonly List<ReturningClaimAttempt> returningClaimAttempts =
            new List<ReturningClaimAttempt>();
        private readonly List<ReturningClaimWindow> returningClaimWindows =
            new List<ReturningClaimWindow>();

        /// <summary>Decisions currently held (diagnostics and tests).</summary>
        internal int ReturningClaimRecordedCount
        {
            get
            {
                int total = 0;
                foreach (ReturningClaimAttempt state in returningClaimAttempts)
                    total += state.Decisions.RecordedCount;
                return total;
            }
        }

        /// <summary>Attempts that hold returning-claim state (diagnostics and tests).</summary>
        internal int ReturningClaimAttemptCount => returningClaimAttempts.Count;

        private ReturningClaimAttempt FindReturningClaimAttempt(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            foreach (ReturningClaimAttempt state in returningClaimAttempts)
                if (ReferenceEquals(state.Attempt, attempt) &&
                    ReferenceEquals(state.Session, session)) return state;
            return null;
        }

        private ReturningClaimAttempt GetOrCreateReturningClaimAttempt(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            ReturningClaimAttempt state = FindReturningClaimAttempt(attempt, session);
            if (state != null) return state;
            if (attempt == null || session == null || !ReferenceEquals(session, worldEntrySession) ||
                !IsHostTransferAttemptAdmittable(attempt, session)) return null;
            if (returningClaimAttempts.Count >= MaximumReturningClaimAttempts)
                PruneReturningClaimAttempts();
            // Still full: nothing is evicted, the new attempt reads no claim.
            if (returningClaimAttempts.Count >= MaximumReturningClaimAttempts) return null;
            state = new ReturningClaimAttempt(attempt, session);
            returningClaimAttempts.Add(state);
            return state;
        }

        private void RecordReturningClaimAgreement(HostCheckpointTransfer transfer)
        {
            AcceptedCheckpointTransferRequest request = transfer?.Request;
            HostCheckpointSourceOwner owner = transfer?.SourceOwner;
            byte[] digest = transfer?.SelectionAgreementDigest;
            if (request == null || owner == null || owner.Reference == null ||
                digest == null || digest.Length != 32 || !transfer.IsPassiveCurrent(this) ||
                !ReferenceEquals(owner, GetRegisteredHostSourceOwner(request.Attempt)) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(digest,
                    owner.SelectionAgreementDigest)) return;
            ReturningClaimAttempt state = GetOrCreateReturningClaimAttempt(request.Attempt,
                request.Session);
            if (state == null)
            {
                CoopMod.Logger.LogWarning(ReturningClaimLogPrefix + "Peer " +
                    request.Peer.m_SteamID + "'s agreement was not recorded: too many " +
                    "attempts hold claims; its claim will not be read.");
                return;
            }
            if (!state.TryRecordAgreement(request.Peer.m_SteamID, digest, owner.Reference,
                    out bool conflicted))
                CoopMod.Logger.LogWarning(ReturningClaimLogPrefix + "Peer " +
                    request.Peer.m_SteamID + "'s agreement was not recorded (" +
                    (conflicted ? "it differs from an earlier one in this attempt" :
                        "the attempt holds too many peers") + "); its claim will not be read.");
        }

        // Charges one kind-11 frame to its sender's window. The table is bounded: a
        // sender that finds it full of live windows is refused and nothing is allocated.
        private bool ChargeReturningClaimFrame(ulong sender, float now, int maximumFrames,
            float windowSeconds, out bool firstRefusal)
        {
            firstRefusal = false;
            if (sender == 0UL || maximumFrames <= 0 || !(windowSeconds > 0f)) return false;
            ReturningClaimWindow found = null;
            for (int index = returningClaimWindows.Count - 1; index >= 0; index--)
            {
                ReturningClaimWindow window = returningClaimWindows[index];
                // A clock that went backwards opens a fresh window instead of stalling one.
                bool over = now < window.Start || now - window.Start >= windowSeconds;
                if (window.Sender == sender)
                {
                    found = window;
                    continue;
                }
                if (over) returningClaimWindows.RemoveAt(index);
            }
            if (found == null)
            {
                if (returningClaimWindows.Count >= MaximumReturningClaimWindows) return false;
                found = new ReturningClaimWindow { Sender = sender, Start = now };
                returningClaimWindows.Add(found);
            }
            else if (now < found.Start || now - found.Start >= windowSeconds)
            {
                found.Start = now;
                found.Count = 0;
                found.Logged = false;
            }
            if (found.Count >= maximumFrames)
            {
                firstRefusal = !found.Logged;
                found.Logged = true;
                return false;
            }
            found.Count++;
            return true;
        }

        private void HandleReturningClaimFrame(CSteamID sender,
            CheckpointTransferMessageCodec.Frame frame)
        {
            if (frame == null || frame.Kind != CheckpointTransferMessageKind.ReturningClaim ||
                sender == CSteamID.Nil ||
                !CheckpointTransferMessageCodec.TryGetKindRow(
                    CheckpointTransferMessageKind.ReturningClaim,
                    out CheckpointTransferMessageCodec.KindRow row)) return;
            ulong peer = sender.m_SteamID;

            // 1. The cheapest refusal first: the sender's own window, before anything
            //    else is read, built or logged.
            if (!ChargeReturningClaimFrame(peer, Time.realtimeSinceStartup,
                    row.MaximumFramesPerWindow, row.WindowSeconds, out bool firstRefusal))
            {
                if (firstRefusal)
                    CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "Peer " + peer +
                        " is over its claim budget; further frames are dropped until its " +
                        "window ends.");
                return;
            }

            // 2. The authenticated sender and the exact current attempt. The frame's
            //    own identities are only compared, never trusted: this is the same
            //    capture the replica report uses, and the transfer row (already
            //    retired when a claim arrives) is not used at all.
            if (!TryCaptureHostCheckpointTransferRequest(sender, frame.LobbyId,
                    frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                    frame.LoadId, frame.ReceiverSteamId,
                    out AcceptedCheckpointTransferRequest request) || request == null ||
                !request.IsCurrent())
            {
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: it is not from an admitted member of the current attempt.");
                return;
            }
            if (request.NativeBootstrapAdmission != null)
            {
                // A new-game entrant is a newcomer: it sends no claim.
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: a new-game entrant carries none.");
                return;
            }
            ActorOperationSessionBinding session = request.Session;
            WorldEntryLoadAttempt attempt = request.Attempt;

            // 3. The pinned served head of this attempt, and what this peer agreed.
            HostCheckpointSourceOwner owner = GetRegisteredHostSourceOwner(attempt);
            CampaignRevisionReference served = owner?.Reference;
            byte[] pinnedDigest = owner?.SelectionAgreementDigest;
            if (owner == null || !owner.IsPassiveCurrent(this) || owner.Source == null ||
                served == null || pinnedDigest == null || pinnedDigest.Length != 32 ||
                owner.Source.Manifest == null)
            {
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: this attempt has no pinned served head.");
                return;
            }
            byte[] digest = frame.GetReturningAgreementDigest();
            if (!IsNonZero(digest) ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(digest, pinnedDigest) ||
                frame.Reference == null || !frame.Reference.Equals(served))
            {
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: it is not bound to the head this attempt served.");
                return;
            }
            ReturningClaimAttempt state = FindReturningClaimAttempt(attempt, session);
            ReturningClaimAgreement agreement = state?.FindAgreement(peer);
            if (agreement == null || agreement.Conflicted ||
                !ReceivedCheckpointIdentitySupport.BytesEqual(agreement.Digest, digest) ||
                !agreement.Reference.Equals(served))
            {
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: that peer has not agreed this attempt's served head.");
                return;
            }

            // 4. A frame already decided for this peer, session and attempt is answered
            //    again from the table; the decision is not made twice and storage is
            //    not read.
            byte[] claimBytes = frame.GetReturningClaimBytes();
            if (state.Decisions.TryFindRecorded(peer, session, attempt, frame.TransferId,
                    claimBytes, out ReturningPeerClaimOutcome known))
            {
                if (known.Disposition == ReturningPeerClaimDisposition.Replayed &&
                    known.HasOrdinaryDecision)
                    AnswerReturningClaim(request, state, owner, frame.TransferId, digest, known,
                        "replayed");
                else
                    CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " +
                        peer + " was dropped: " + known.Reason + ".");
                return;
            }

            // 5. Decide read-only at the served head.
            CharacterRecordLineage lineage = null;
            if (claimBytes != null &&
                (!ReturningPeerClaim.TryDecode(claimBytes, out ReturningPeerClaim decoded,
                     out _) || !decoded.TryGetLineage(out lineage, out _)))
                return; // the table already refused anything malformed in step 4
            string storeRoot = null;
            try
            {
                if (owner.Target != null && !string.IsNullOrEmpty(owner.Target.CatalogRoot))
                    storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                        owner.Target.CatalogRoot, owner.Target.StoreId);
            }
            catch (Exception)
            {
                storeRoot = null;
            }
            bool decided = DecideReturningClaim(owner.Source.Manifest, served, storeRoot, peer,
                lineage, out ReturningOrdinaryDecision decision,
                out ReturningExactHeadUnavailable unavailable,
                out CampaignHeadFailure failure, out string detail);

            // 6. The decision can have taken a while and nothing about it holds the
            //    session, the attempt or the peer: prove all three are still exactly
            //    the ones the claim was authenticated under before anything is kept.
            if (!ReferenceEquals(worldEntrySession, session) || !request.IsPassiveCurrent() ||
                !ReferenceEquals(GetRegisteredHostSourceOwner(attempt), owner) ||
                !owner.IsPassiveCurrent(this) ||
                !ReferenceEquals(FindReturningClaimAttempt(attempt, session), state) ||
                !ReferenceEquals(state.FindAgreement(peer), agreement))
            {
                CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "A claim from peer " + peer +
                    " was dropped: the attempt changed while it was decided.");
                return;
            }

            if (!decided)
            {
                if (unavailable == ReturningExactHeadUnavailable.EvidenceUnreadable)
                {
                    // Not a verdict, never recorded. The first two times it is not
                    // answered and the client's resend asks again; after that the host
                    // says it could not read its own records.
                    int count = state.NoteUnreadable(peer);
                    CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "Peer " + peer +
                        "'s claim could not be checked: the host's history evidence was " +
                        "unreadable (" + count + ").");
                    if (count >= ReturningClaimUnreadableBeforeAnswer)
                    {
                        ReturningPeerClaimExchange.GetHostCouldNotCheckWireAnswer(
                            out byte couldNotDecision, out byte couldNotReason);
                        TrySendReturningDecision(request, state, owner, frame.TransferId,
                            digest, couldNotDecision, couldNotReason, false);
                    }
                }
                else
                    CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "Peer " + peer +
                        "'s claim could not be decided (" + (detail ?? "unknown") +
                        "); nothing is recorded or answered.");
                return;
            }

            // 7. Record the one definitive decision, then answer it.
            if (!state.Decisions.Record(peer, session, attempt, frame.TransferId,
                    served.CampaignId, claimBytes, decision,
                    out ReturningPeerClaimOutcome outcome))
            {
                if (outcome != null &&
                    outcome.Disposition == ReturningPeerClaimDisposition.Foreign &&
                    outcome.RefusalReason != ReturningPeerClaimRefusalReason.None)
                {
                    // A claim for another character or campaign is refused, never kept.
                    AnswerReturningClaim(request, state, owner, frame.TransferId, digest,
                        outcome, "foreign, not recorded");
                    return;
                }
                CoopMod.Logger.LogWarning(ReturningClaimLogPrefix + "Peer " + peer +
                    "'s decision was not recorded (" +
                    (outcome == null ? "no outcome" : outcome.Disposition + ": " + outcome.Reason) +
                    "); nothing is answered.");
                return;
            }
            state.ClearUnreadable(peer);
            string note = decision == ReturningOrdinaryDecision.HostNewer && lineage != null &&
                lineage.Head.Revision == served.Revision
                    ? "the claim names the served head with another record"
                    : "decided";
            AnswerReturningClaim(request, state, owner, frame.TransferId, digest, outcome, note);
        }

        private static bool IsNonZero(byte[] value)
        {
            if (value == null || value.Length != 32) return false;
            for (int index = 0; index < value.Length; index++)
                if (value[index] != 0) return true;
            return false;
        }

        // Builds the wire answer of one outcome with the explicit map and sends it.
        private void AnswerReturningClaim(AcceptedCheckpointTransferRequest request,
            ReturningClaimAttempt state, HostCheckpointSourceOwner owner, Guid transferId,
            byte[] digest, ReturningPeerClaimOutcome outcome, string note)
        {
            byte wireDecision;
            byte wireReason;
            bool carriesHead;
            if (outcome.HasOrdinaryDecision)
            {
                if (!ReturningPeerClaimExchange.TryGetWireAnswer(outcome.OrdinaryDecision,
                        out wireDecision, out wireReason, out carriesHead)) return;
            }
            else if (outcome.Disposition == ReturningPeerClaimDisposition.Foreign &&
                outcome.RefusalReason != ReturningPeerClaimRefusalReason.None)
            {
                wireDecision = ReturningPeerClaimExchange.WireRefused;
                wireReason = (byte)outcome.RefusalReason;
                carriesHead = false;
            }
            else return;

            ulong peer = request.Peer.m_SteamID;
            bool sent = TrySendReturningDecision(request, state, owner, transferId, digest,
                wireDecision, wireReason, carriesHead);
            CoopMod.Logger.LogInfo(ReturningClaimLogPrefix + "Peer " + peer + ": answer " +
                wireDecision + (wireReason == 0 ? "" : "/" + wireReason) + " at revision " +
                (owner.Reference == null ? 0UL : owner.Reference.Revision) + " (" + note +
                (sent ? "" : "; the send failed, a resend is answered again") + ").");
        }

        private bool TrySendReturningDecision(AcceptedCheckpointTransferRequest request,
            ReturningClaimAttempt state, HostCheckpointSourceOwner owner, Guid transferId,
            byte[] digest, byte wireDecision, byte wireReason, bool carriesHead)
        {
            CheckpointTransferReturningDecision code;
            switch (wireDecision)
            {
                case ReturningPeerClaimExchange.WireCurrent:
                    code = CheckpointTransferReturningDecision.Current;
                    break;
                case ReturningPeerClaimExchange.WireCarryForward:
                    code = CheckpointTransferReturningDecision.CarryForward;
                    break;
                case ReturningPeerClaimExchange.WireRefused:
                    code = CheckpointTransferReturningDecision.Refused;
                    break;
                case ReturningPeerClaimExchange.WireNoClaim:
                    code = CheckpointTransferReturningDecision.NoClaim;
                    break;
                case ReturningPeerClaimExchange.WireHostNewer:
                    code = CheckpointTransferReturningDecision.HostNewer;
                    break;
                default:
                    return false;
            }
            WorldEntryLoadAttempt attempt = request.Attempt;
            ActorOperationSessionBinding session = request.Session;
            // The head of an answer that installs is the served head and nothing else.
            if (!CheckpointTransferMessageCodec.Frame.TryCreateReturningDecision(transferId,
                    attempt.LobbyId, attempt.HostSteamId, attempt.SessionEpoch,
                    attempt.WorldGenerationId, attempt.LoadId, request.Peer.m_SteamID, digest,
                    code, wireReason, carriesHead ? owner.Reference : null,
                    out CheckpointTransferMessageCodec.Frame reply)) return false;

            bool sent = TrySendCheckpointTransferFrame(request.Peer, reply,
                () => request.IsCurrent() && ReferenceEquals(worldEntrySession, session) &&
                    ReferenceEquals(FindReturningClaimAttempt(attempt, session), state));

            // The send can run foreign callbacks. If the session was replaced under it,
            // whatever that session recorded goes with it now rather than at the next
            // pump, and an attempt that ended is pruned the same way.
            if (!ReferenceEquals(worldEntrySession, session))
                DropReturningClaimAttemptsOfSession(session);
            else if (!request.IsPassiveCurrent())
                PruneReturningClaimAttempts();
            return sent;
        }
    }
}
