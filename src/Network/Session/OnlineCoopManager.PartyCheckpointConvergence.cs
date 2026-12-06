using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    // Production integration of the checkpoint helpers for the authenticated
    // active party of a served checkpoint head.
    //
    // The authenticated checkpoint transfer supplies the exact accepted head and
    // manifest. The received-entry install supplies the exact custody and the
    // local owner. A member's own receipt and the host's per-member expectation
    // take their roster from the exact load attempt. The host's transaction
    // takes the wider roster of the active-party census: the host, the players
    // it has let into its world, the running joins it accepts and the receiver.
    // An accepted joiner that has no retained record in the served manifest yet
    // (a newcomer whose continuation is not published) is left out of the
    // census and is added at its own selection; any other census member without
    // a record refuses the convergence, which then opens no transaction and
    // commits nothing until a later convergence opportunity retries it. Historical
    // manifest-active identities and players who are only connected never expand
    // a roster. Every head the host publishes afterwards (a multiplayer save)
    // rebuilds the transaction at that head from the exact manifest that was
    // committed for it and from the current census, and a member that names the
    // head it applied is answered only when the host's bounded head chain knows
    // that head; a member whose head the chain cannot place is reported, never
    // repaired here. A
    // canonical receipt marks only the local owner's record installed; every
    // other record is carried, never written to the local player. A member that
    // did not load the served head still gets its own canonical receipt from the
    // host, checks it with the owner guard, keeps it as metadata and confirms
    // its digest. This partial records the joining hold, sends authenticated
    // published-head notices and receipt confirmations, and keeps exact-head
    // recovery pending until the matching canonical receipt arrives. It does not
    // transfer or install another player's personal record, and nothing in it
    // gates a join, a transfer or a save.
    public partial class OnlineCoopManager
    {
        private sealed class HostPartyCheckpointExpectation
        {
            internal PartyCheckpointConvergenceBinding Binding;
            internal WorldEntryLoadAttempt Attempt;
            internal ActorOperationSessionBinding Session;
            internal CampaignRevisionReference Reference;
        }

        private sealed class ClientPartyCheckpointOffer
        {
            internal ActorOperationSessionBinding Session;
            internal WorldEntryLoadAttempt Attempt;
            internal CampaignRevisionReference Reference;
        }

        private readonly Dictionary<ulong, HostPartyCheckpointExpectation>
            partyExpectations =
                new Dictionary<ulong, HostPartyCheckpointExpectation>();
        // Host side: the receipt transaction for the active party at the newest
        // head a selection served. Inside one campaign, session and world
        // generation its head only moves forward: a selection at an older head
        // keeps it, a selection at the same head keeps it when it already covers
        // that selection's roster. The same revision with another digest is
        // refused. A census roster at the same head that the transaction does
        // not cover, a newer head, or another campaign, session or world
        // generation replaces it.
        private PartyCheckpointTransaction partyTransaction;
        // Host side: the last census refusal that was logged, keyed by lobby, host,
        // head revision and reason. The same refusal at the same head is logged once.
        private string partyCensusRefusalLogged;
        // Host side: the bounded, strictly ascending record of the heads the party
        // was served or the host published in this session, for one campaign. It
        // decides which applied heads a recovery request may name. It resets with
        // the session; a published head of another campaign starts it over.
        private PartyPublishedHeadChain partyHeadChain;
        // Host side: what the host was told about each member that did not
        // confirm. The head says which head the host's chat line was printed
        // for: one chat line per player and head, even when a wider transaction
        // at the same head asks that player again. The transaction says which
        // transaction the log line was written for: one log line per member and
        // transaction. A new transaction keeps the marks of members that stay in
        // the party, so it cannot repeat a chat line for the same head; a new
        // readiness admission of the member, its departure and a session reset
        // clear its mark, which asks and reports it afresh. A mark with
        // NeedsCheckpoint says the member named an applied head the host cannot
        // place: no receipt is sent to it for that head, by the recovery answer or
        // by the scheduled delivery, until a new head, a new admission or a reset.
        private sealed class PartySilentMark
        {
            internal Guid CampaignId;
            internal ulong HeadRevision;
            internal byte[] HeadDigest;
            internal PartyCheckpointTransaction LoggedFor;
            internal bool NeedsCheckpoint;
        }

        private readonly Dictionary<ulong, PartySilentMark> partySilentMembersReported =
            new Dictionary<ulong, PartySilentMark>();
        // Client side: the canonical receipt this member last took for its party
        // lane, its own installed receipt or a later host delivery, and the
        // readiness record it belongs to. The owner guard compares a host
        // delivery with these exact bytes, never with values rebuilt from the
        // lane. FromHost says the receipt at this head is the host's party
        // receipt, which the hold refresh must not put back to the local one.
        private NativeStateReadiness partyHeldReceiptState;
        private PartyCheckpointLoadReceipt partyHeldReceipt;
        private bool partyHeldReceiptFromHost;
        private int partyClientRefusalsLogged;
        private ulong partyClientStaleNoticeLoggedRevision;
        private const int MaxPartyClientRefusalLogs = 3;
        // Host-side party traffic is advisory. A fault inside it is logged a few
        // times per session and contained, so it can never reach a join, a
        // checkpoint transfer or the frame loop.
        private int partyHostFaultsLogged;
        private const int MaxPartyHostFaultLogs = 3;
        // Keep the exact authenticated source identity even if readiness has not
        // been created. An older receipt cannot satisfy a newer offer for this load.
        private readonly Dictionary<ulong, ClientPartyCheckpointOffer>
            partyTransferOffers =
                new Dictionary<ulong, ClientPartyCheckpointOffer>();
        // The transaction's confirmation is bound to the exact host-side peer
        // admission object. Re-admitting the same Steam actor starts a fresh
        // confirmation even when the checkpoint head is unchanged.
        private readonly Dictionary<ulong, PendingStateReceiver>
            partyTransactionAdmissions =
                new Dictionary<ulong, PendingStateReceiver>();
        // Host side: the head each admitted recipient was last sent in a notice and
        // the link that notice carried. Records belong to the same admission as the
        // transaction entry, and are released and cleared with it.
        private readonly PartyHeadNoticeLinks partyNoticeLinks =
            new PartyHeadNoticeLinks();

        private static bool TryCopyPartyRoster(WorldEntryLoadAttempt attempt,
            out ulong[] roster)
        {
            roster = null;
            if (attempt == null ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(attempt.Roster.Count))
                return false;
            var copy = new ulong[attempt.Roster.Count];
            for (int index = 0; index < copy.Length; index++)
            {
                copy[index] = attempt.Roster[index];
                if (copy[index] == 0UL ||
                    (index > 0 && copy[index] <= copy[index - 1]))
                    return false;
            }
            roster = copy;
            return true;
        }

        private static bool TryBuildPartyBinding(CheckpointManifest manifest,
            CampaignRevisionReference reference, WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, ulong actor,
            PartyConvergenceTarget target, out PartyCheckpointConvergenceBinding binding)
        {
            binding = null;
            if (manifest == null || manifest.Lineage == null || reference == null ||
                attempt == null || session == null || actor == 0UL ||
                !attempt.MatchesSession(session) ||
                attempt.LobbyId != session.LobbyId ||
                attempt.HostSteamId != session.HostSteamId ||
                attempt.WorldGenerationId == 0UL || attempt.LoadId == 0UL ||
                !attempt.Contains(session.HostSteamId) || !attempt.Contains(actor) ||
                reference.CampaignId != manifest.Lineage.CampaignId ||
                !TryCopyPartyRoster(attempt, out ulong[] roster) ||
                Array.BinarySearch(roster, session.HostSteamId) < 0 ||
                Array.BinarySearch(roster, actor) < 0)
                return false;
            return PartyCheckpointConvergenceBinding.TryCreate(reference.CampaignId,
                reference.Revision, reference.GetManifestHash(), session.LobbyId,
                session.HostSteamId, session.Epoch, attempt.WorldGenerationId,
                attempt.LoadId, actor, target, roster, out binding);
        }

        /// <summary>
        /// Called after the received typed profile was installed on its owner's
        /// machine. The receipt records the exact running-join invocation roster
        /// at the accepted head, with only this owner installed here and every
        /// other invocation record carried. The caller has already authenticated
        /// the transfer and session; this method only binds and records.
        /// </summary>
        internal bool NoteLocalPartyCheckpointLoad(TypedCheckpointCustody custody,
            TypedCheckpointCharacter localCharacter, WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, Func<bool> installationCurrent,
            Func<bool> passiveInstallationCurrent, out object publicationToken)
        {
            publicationToken = null;
            if (custody == null || localCharacter == null || localCharacter.Descriptor == null ||
                attempt == null || session == null ||
                installationCurrent == null || passiveInstallationCurrent == null ||
                session.LocalActorSteamId != localCharacter.Descriptor.SteamId ||
                !IsLocalPartyInstallationCurrent(custody, attempt, session,
                    installationCurrent))
                return false;
            CheckpointManifest manifest = custody.SelectedManifest;
            CampaignRevisionReference reference = custody.SelectedReference;
            ulong actor = localCharacter.Descriptor.SteamId;
            PartyCheckpointConvergenceRefusal refusal =
                PartyCheckpointConvergenceRefusal.None;
            if (!TryBuildPartyBinding(manifest, reference, attempt, session, actor,
                    PartyConvergenceTarget.Receiver,
                    out PartyCheckpointConvergenceBinding binding) ||
                !PartyCheckpointManifestBridge.TryBuildReceiptFromManifest(
                    binding, manifest, custody, true,
                    out PartyCheckpointLoadReceipt receipt, out refusal))
            {
                if (installationCurrent())
                    CoopMod.Logger.LogWarning("[PartyCheckpoint] The received checkpoint's " +
                        "invocation-roster receipt was refused (" + refusal + "); the ordinary " +
                        "baseline hold is unchanged.");
                return false;
            }

            // Logging can run observers. Complete all callback-capable work before
            // publishing, then recheck the original invocation and its captured
            // native install target immediately before the passive registry write.
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Local full-party checkpoint " +
                "receipt prepared at revision " + receipt.HeadRevision + " for " +
                binding.ActiveCount + " active owner(s); " +
                (custody.SelectedManifest?.CharacterCount ?? 0) +
                " retained record(s) were carried or installed locally.");
            if (!IsLocalPartyInstallationCurrent(custody, attempt, session,
                    installationCurrent) || !passiveInstallationCurrent())
                return false;
            if (!PartyCheckpointConvergenceRegistry.TryRecordLocalReceipt(binding,
                    receipt))
                return false;

            // The registry write is passive. Detect replacement across that final
            // publication and revoke only this exact receipt on failure.
            if (!passiveInstallationCurrent())
            {
                PartyCheckpointConvergenceRegistry.TryRemoveLocalReceipt(binding,
                    receipt);
                return false;
            }

            publicationToken = receipt;
            return true;
        }

        internal bool RevokeLocalPartyCheckpointLoad(TypedCheckpointCustody custody,
            TypedCheckpointCharacter localCharacter, WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, object publicationToken)
        {
            if (custody == null || localCharacter?.Descriptor == null ||
                attempt == null || session == null ||
                !(publicationToken is PartyCheckpointLoadReceipt expectedReceipt) ||
                session.LocalActorSteamId != localCharacter.Descriptor.SteamId)
                return false;
            CheckpointManifest manifest = custody.SelectedManifest;
            CampaignRevisionReference reference = custody.SelectedReference;
            ulong actor = localCharacter.Descriptor.SteamId;
            if (!TryBuildPartyBinding(manifest, reference, attempt, session, actor,
                    PartyConvergenceTarget.Receiver,
                    out PartyCheckpointConvergenceBinding binding))
                return false;
            return PartyCheckpointConvergenceRegistry.TryRemoveLocalReceipt(binding,
                expectedReceipt);
        }

        private static bool IsLocalPartyInstallationCurrent(
            TypedCheckpointCustody custody, WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, Func<bool> installationCurrent)
        {
            if (custody == null || attempt == null || session == null ||
                installationCurrent == null || !installationCurrent() ||
                !custody.IsSourceLifetimeCurrent()) return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                transport.IsCurrentWorldEntryAdmissionSession(session) &&
                attempt.MatchesSession(session) &&
                attempt.Contains(session.LocalActorSteamId);
        }

        /// <summary>
        /// Host side: bind the exact source the authenticated transfer accepted to
        /// this actor's party expectation. The expected receipt marks every active
        /// record carried because the host neither owns nor installs a remote
        /// record. The client's own receipt is not transmitted, so this is an
        /// expectation, not evidence that the actor installed anything.
        /// </summary>
        internal bool NoteHostPartyCheckpointSelection(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, ulong actor,
            CampaignRevisionReference reference, CheckpointManifest manifest)
        {
            try
            {
                return BindHostPartyCheckpointSelection(attempt, session, actor,
                    reference, manifest);
            }
            catch (Exception ex)
            {
                NoteHostPartyFault("selection", ex);
                return false;
            }
        }

        private bool BindHostPartyCheckpointSelection(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session, ulong actor,
            CampaignRevisionReference reference, CheckpointManifest manifest)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (!IsCurrentHostPartyInvocation(attempt, session, actor))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party selection for " +
                    actor + " refused: its load attempt is not the member's current " +
                    "checkpoint admission.");
                return false;
            }

            // Bind the authenticated session before attaching its expectation.
            // The first readiness request can otherwise clear an offer or
            // expectation recorded just before readiness was initialized.
            EnsureStateReceiverSession(transport, session);
            if (!IsCurrentHostPartyInvocation(attempt, session, actor) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !TryBuildPartyBinding(manifest, reference, attempt, session, actor,
                    PartyConvergenceTarget.Receiver,
                    out PartyCheckpointConvergenceBinding binding) ||
                !PartyCheckpointManifestBridge.TryBuildReceiptFromManifest(
                    binding, manifest, null, false,
                    out PartyCheckpointLoadReceipt receipt,
                    out PartyCheckpointConvergenceRefusal refusal))
                return false;

            CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party expectation bound " +
                "for " + actor + " at revision " + receipt.HeadRevision + ".");
            if (!IsCurrentHostPartyInvocation(attempt, session, actor) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !PartyCheckpointConvergenceRegistry.TryRecordHostExpectation(binding,
                    receipt))
                return false;
            partyExpectations[actor] = new HostPartyCheckpointExpectation
            {
                Binding = binding,
                Attempt = attempt,
                Session = session,
                Reference = reference
            };
            if (!TryEstablishFullPartyTransaction(manifest, reference, attempt,
                    session, binding, actor))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party transaction " +
                    "could not be opened for " + actor + " at revision " +
                    binding.HeadRevision + "; party confirmation stays closed for " +
                    "this selection and nothing waits on it.");
                return false;
            }
            if (pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver pending))
                AttachPartyCheckpointExpectation(pending);
            return true;
        }

        // Decision E: a refused census opens no transaction and commits nothing. The
        // reason is logged once for this head; the next selection or published head
        // retries the convergence.
        private void NoteCensusRefusal(ActorOperationSessionBinding session,
            ulong headRevision, string reason)
        {
            string key = session.LobbyId + ":" + session.HostSteamId + ":" +
                headRevision + ":" + reason;
            if (string.Equals(partyCensusRefusalLogged, key, StringComparison.Ordinal))
                return;
            partyCensusRefusalLogged = key;
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party transaction refused at " +
                "revision " + headRevision + ": " + reason + ". Nothing is committed; " +
                "the next convergence opportunity retries it.");
        }

        private void NoteHostPartyFault(string operation, Exception ex)
        {
            if (partyHostFaultsLogged >= MaxPartyHostFaultLogs) return;
            partyHostFaultsLogged++;
            CoopMod.Logger.LogWarning("[PartyCheckpoint] Host party " + operation +
                " faulted and was dropped; the join and the checkpoint transfer " +
                "continue without it: " + ex.Message);
        }

        // The scope inside which a transaction's head is ordered. A transaction
        // of another campaign, session or world generation has no order with it.
        private static bool SamePartyScope(PartyCheckpointConvergenceBinding left,
            PartyCheckpointConvergenceBinding right)
        {
            return left.CampaignId == right.CampaignId &&
                left.LobbyId == right.LobbyId &&
                left.HostSteamId == right.HostSteamId &&
                left.SessionEpoch == right.SessionEpoch &&
                left.WorldGenerationId == right.WorldGenerationId;
        }

        private static bool CoversPartyRoster(ulong[] wider, ulong[] roster)
        {
            for (int index = 0; index < roster.Length; index++)
                if (Array.BinarySearch(wider, roster[index]) < 0) return false;
            return true;
        }

        private static bool ManifestRetainsRecord(CheckpointManifest manifest,
            ulong actor)
        {
            for (int index = 0; index < manifest.CharacterCount; index++)
            {
                CheckpointCharacterReference record = manifest.GetCharacter(index);
                if (record != null && record.SteamId == actor) return true;
            }
            return false;
        }

        // An accepted joiner without a retained record at the served head is a
        // newcomer whose continuation is not published yet. It cannot have a
        // receipt at this head, so the census leaves it out instead of refusing
        // the whole party, and it is added at its own selection. The receiver,
        // the host and the players already in the world are never left out here.
        private static ulong[] KeepJoinersWithRecords(CheckpointManifest manifest,
            ulong host, ulong receiver, ulong[] worldActors, ulong[] acceptedJoiners,
            out int leftOut)
        {
            leftOut = 0;
            if (manifest == null || worldActors == null || acceptedJoiners == null)
                return acceptedJoiners;
            var kept = new List<ulong>(acceptedJoiners.Length);
            for (int index = 0; index < acceptedJoiners.Length; index++)
            {
                ulong joiner = acceptedJoiners[index];
                if (joiner == receiver || joiner == host ||
                    Array.IndexOf(worldActors, joiner) >= 0 ||
                    ManifestRetainsRecord(manifest, joiner))
                    kept.Add(joiner);
                else
                    leftOut++;
            }
            return leftOut == 0 ? acceptedJoiners : kept.ToArray();
        }

        // One expected canonical receipt per member of `roster` at the selected
        // head. A member without a retained record in the served manifest
        // refuses the whole roster; the caller then refuses the convergence.
        private static bool TryBuildPartyTransaction(CheckpointManifest manifest,
            ActorOperationSessionBinding session,
            PartyCheckpointConvergenceBinding selection, ulong[] roster,
            IList<KeyValuePair<ulong, ulong>> canonicalRemovals,
            out PartyCheckpointTransaction transaction,
            out PartyCheckpointConvergenceRefusal refusal)
        {
            transaction = null;
            refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (!PartyCheckpointConvergenceBinding.TryCreate(selection.CampaignId,
                    selection.HeadRevision, selection.CopyHeadDigest(),
                    selection.LobbyId, selection.HostSteamId, selection.SessionEpoch,
                    selection.WorldGenerationId, selection.RequestId,
                    selection.ActorSteamId, selection.Target, roster,
                    out PartyCheckpointConvergenceBinding party))
                return false;
            var receipts = new List<PartyCheckpointLoadReceipt>(party.ActiveCount);
            for (int index = 0; index < party.ActiveCount; index++)
            {
                ulong actor = party.GetActive(index);
                PartyConvergenceTarget target = actor == session.HostSteamId
                    ? PartyConvergenceTarget.Host : PartyConvergenceTarget.Receiver;
                refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
                if (!PartyCheckpointConvergenceBinding.TryCreate(
                        party.CampaignId, party.HeadRevision, party.CopyHeadDigest(),
                        party.LobbyId, party.HostSteamId, party.SessionEpoch,
                        party.WorldGenerationId, party.RequestId, actor, target,
                        roster, out PartyCheckpointConvergenceBinding owned) ||
                    !PartyCheckpointManifestBridge.TryBuildReceiptFromManifest(
                        owned, manifest, null, false, canonicalRemovals,
                        out PartyCheckpointLoadReceipt receipt, out refusal))
                    return false;
                receipts.Add(receipt);
            }
            refusal = PartyCheckpointConvergenceRefusal.ReceiptRefused;
            if (!PartyCheckpointTransaction.TryCreate(party, receipts, out transaction))
                return false;
            refusal = PartyCheckpointConvergenceRefusal.None;
            return true;
        }

        private bool TryEstablishFullPartyTransaction(CheckpointManifest manifest,
            CampaignRevisionReference reference, WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session,
            PartyCheckpointConvergenceBinding binding, ulong receiverActor)
        {
            SteamP2PManager transport = stateReceiverTransport;
            PartyCheckpointTransaction before = partyTransaction;
            if (transport == null || binding == null || session == null ||
                !partyExpectations.TryGetValue(receiverActor,
                    out HostPartyCheckpointExpectation expectation) ||
                expectation == null || !ReferenceEquals(expectation.Binding, binding))
                return false;

            // The census: the host, the players it has let into its world, the
            // running joins it accepts now, and this receiver. Its capture proves
            // a record schema and can run foreign code, so it comes first. The
            // receiver's own admission and every captured identity are rechecked
            // afterwards, before anything is written. A lobby member or a
            // manifest identity is never an input.
            bool captured = transport.TryCaptureActivePartyCensus(session, out _,
                out ulong[] worldActors, out ulong[] acceptedJoiners);
            if (!IsCurrentHostPartyInvocation(attempt, session, receiverActor) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(partyTransaction, before) ||
                !partyExpectations.TryGetValue(receiverActor,
                    out HostPartyCheckpointExpectation recorded) ||
                !ReferenceEquals(recorded, expectation))
                return false;

            // A census that refuses, that does not cover the load attempt's roster,
            // or that names a member with no usable record refuses this convergence.
            // Nothing is narrowed and nothing is committed; the next convergence
            // opportunity (a later selection or a published head) asks again.
            ulong[] censusRoster = null;
            string refusedBecause = null;
            int leftOut = 0;
            if (!captured)
                refusedBecause = "the host has no world roster for this session yet";
            else if (!PartyActiveRosterCensus.TryCompose(session.HostSteamId,
                    worldActors,
                    KeepJoinersWithRecords(manifest, session.HostSteamId,
                        receiverActor, worldActors, acceptedJoiners, out leftOut),
                    receiverActor, out censusRoster,
                    out PartyActiveRosterRefusal censusRefusal))
                refusedBecause = "the active-party census refused it (" + censusRefusal + ")";

            ulong[] attemptRoster = binding.CopyRoster();
            if (refusedBecause == null && !CoversPartyRoster(censusRoster, attemptRoster))
                refusedBecause = "the census does not contain the load attempt's own roster";
            bool commitDepartureHistory = false;
            List<PartyCheckpointMember> retainedMembers = null;
            KeyValuePair<ulong, ulong>[] removalSnapshot = null;
            if (refusedBecause == null &&
                PartyCheckpointManifestBridge.TryCopyManifestMembers(manifest, null,
                    out retainedMembers))
            {
                commitDepartureHistory = leftOut == 0 &&
                    TryPreviewHostDepartureSnapshot(session, binding.CampaignId,
                        binding.HeadRevision, binding.CopyHeadDigest(),
                        retainedMembers, censusRoster, out removalSnapshot);
                if (!commitDepartureHistory)
                    TryCopyOrInitializeHostDepartureSnapshot(session,
                        binding.CampaignId, binding.HeadRevision, retainedMembers,
                        out removalSnapshot);
            }
            PartyCheckpointTransaction candidate = null;
            if (refusedBecause == null &&
                !TryBuildPartyTransaction(manifest, session, binding, censusRoster,
                    removalSnapshot,
                    out candidate, out PartyCheckpointConvergenceRefusal censusBuild))
                refusedBecause = "a census member has no usable record in the served " +
                    "checkpoint (" + censusBuild + ")";
            if (refusedBecause != null)
            {
                NoteCensusRefusal(session, binding.HeadRevision, refusedBecause);
                return false;
            }

            // Heads only move forward. Nothing above ran foreign code since the
            // identity recheck, so the held transaction is still the captured one.
            PartyCheckpointConvergenceBinding party = candidate.Binding;
            PartyCheckpointTransaction held = partyTransaction;
            if (held != null && SamePartyScope(held.Binding, party))
            {
                if (held.HeadRevision > party.HeadRevision)
                {
                    CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party selection " +
                        "for " + receiverActor + " at revision " + party.HeadRevision +
                        " keeps the party transaction at the newer revision " +
                        held.HeadRevision + ".");
                    return ReferenceEquals(partyTransaction, held);
                }
                if (held.HeadRevision == party.HeadRevision)
                {
                    if (!PartyCheckpointLoad.SameBytes(held.Binding.CopyHeadDigest(),
                            party.CopyHeadDigest()))
                    {
                        CoopMod.Logger.LogWarning("[PartyCheckpoint] Host party " +
                            "selection for " + receiverActor + " names revision " +
                            party.HeadRevision + " with another head digest than the " +
                            "party transaction holds; the transaction is kept.");
                        return false;
                    }
                    // The same head for a roster the transaction already covers:
                    // every member keeps its expected receipt and confirmation.
                    if (CoversPartyRoster(held.Binding.CopyRoster(), party.CopyRoster()))
                        return true;
                }
            }

            PartyPublishedHeadChain currentChain = partyHeadChain;
            if (currentChain != null &&
                currentChain.CampaignId == party.CampaignId &&
                currentChain.SessionEpoch == session.Epoch &&
                currentChain.NewestRevision > party.HeadRevision)
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party selection for " +
                    receiverActor + " names historical revision " + party.HeadRevision +
                    " after the chain advanced to " + currentChain.NewestRevision +
                    "; no historical party receipt is opened.");
                return false;
            }

            // The head this selection serves is a head the party has now seen. The
            // chain only refuses a revision it already holds with another digest;
            // an older or repeated head changes nothing there.
            if (AppendPartyHead(session, party.CampaignId, party.HeadRevision,
                    party.CopyHeadDigest(), startOver: true) ==
                PartyPublishedHeadVerdict.Conflict)
            {
                CoopMod.Logger.LogWarning("[PartyCheckpoint] Host party selection for " +
                    receiverActor + " names revision " + party.HeadRevision +
                    " with another head digest than the head chain holds; the " +
                    "transaction is kept.");
                return false;
            }

            if (commitDepartureHistory && partyHeadChain != null &&
                partyHeadChain.IsKnown(party.CampaignId, session.Epoch,
                    party.HeadRevision, party.CopyHeadDigest()) &&
                !partyHeadChain.TryCommitDepartureHistory(party.CampaignId,
                    session.Epoch, party.HeadRevision, party.CopyHeadDigest(),
                    retainedMembers, party.CopyRoster()))
                return false;

            InstallPartyTransaction(session, candidate);
            // A head newer than the one the host is still announcing supersedes that
            // announcement: the members told about the older head must be told about
            // this one, or their pending recovery target could never be covered by the
            // receipt this transaction delivers. With nothing announced yet (the first
            // selections of a session) no notice is started.
            if (partyPublishedHead != null &&
                partyPublishedHead.CampaignId == party.CampaignId &&
                partyPublishedHead.Revision < party.HeadRevision)
                StartPartyHeadAnnouncement(reference);
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Authenticated active-party " +
                "transaction opened at revision " + party.HeadRevision + " for " +
                candidate.RequiredCount + " member(s)." +
                (leftOut == 0
                    ? string.Empty
                    : " " + leftOut + " accepted joiner(s) without a record at this " +
                      "head are not in it; each is added at its own selection."));
            return ReferenceEquals(partyTransaction, candidate);
        }

        // Makes `candidate` the party transaction. Nothing here runs foreign code,
        // so the caller's rechecks still hold. The host's own record is already
        // installed on this machine; it is the only member the host may confirm
        // without a receiver report. Every member that did not load this head is
        // admitted through its own current readiness request, like the receiver.
        private void InstallPartyTransaction(ActorOperationSessionBinding session,
            PartyCheckpointTransaction candidate)
        {
            PartyCheckpointConvergenceBinding party = candidate.Binding;
            if (candidate.TryGetExpectedReceipt(session.HostSteamId,
                    out PartyCheckpointLoadReceipt hostReceipt))
                candidate.Confirm(session.HostSteamId, party.HeadRevision,
                    PartyCheckpointTransaction.ReceiptDigest(hostReceipt));
            NotePartyHeadMembership(session, candidate);
            partyTransaction = candidate;
            partyTransactionAdmissions.Clear();
            partyBaselineDeliveries.ResetAll();
            PrunePartySilentMarks(party);
            for (int index = 0; index < party.ActiveCount; index++)
            {
                ulong actor = party.GetActive(index);
                if (pendingStateReceivers.TryGetValue(actor,
                        out PendingStateReceiver pending) && pending != null &&
                    pending.Request != null && !pending.LoadFailed &&
                    pending.Request.MatchesSession(session))
                    partyTransactionAdmissions[actor] = pending;
            }
        }

        // Records one head in the session's chain; a new session epoch empties the
        // chain inside the chain itself. A head of another campaign than the chain's
        // is refused, unless `startOver` says an authenticated selection of that
        // campaign replaced the party's transaction, which starts a chain for it.
        private PartyPublishedHeadVerdict AppendPartyHead(
            ActorOperationSessionBinding session, Guid campaignId, ulong revision,
            byte[] digest, bool startOver)
        {
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain == null || (startOver && chain.CampaignId != campaignId))
            {
                if (!PartyPublishedHeadChain.TryCreate(campaignId, session.Epoch,
                        out chain))
                    return PartyPublishedHeadVerdict.Invalid;
                partyHeadChain = chain;
            }
            return chain.TryAppend(campaignId, session.Epoch, revision, digest);
        }

        // Host side: attach the exact active membership of the head a transaction
        // installs, from the host's own expected receipt at that head. The chain then
        // holds the delta from its predecessor. A head whose receipt does not name
        // the same revision and digest attaches nothing, so no replay can cross it.
        private void NotePartyHeadMembership(ActorOperationSessionBinding session,
            PartyCheckpointTransaction candidate)
        {
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain == null || candidate == null ||
                !candidate.TryGetExpectedReceipt(session.HostSteamId,
                    out PartyCheckpointLoadReceipt receipt) || receipt == null ||
                receipt.HeadRevision != candidate.HeadRevision)
                return;
            byte[] digest = candidate.Binding.CopyHeadDigest();
            if (!PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(), digest))
                return;
            var members = new List<PartyHeadChange>(receipt.ActiveCount);
            for (int index = 0; index < receipt.ActiveCount; index++)
            {
                PartyCheckpointMember member = receipt.GetActive(index);
                if (!PartyHeadChange.TryCreate(member.SteamId, member.CharacterRevision,
                        member.CopyDigest(), out PartyHeadChange change))
                    return;
                members.Add(change);
            }
            chain.TryAttachMembership(receipt.HeadRevision, digest, members);
        }

        // Host side: after a notice names revision H to a recipient whose last sent
        // link is L, the recipient gets the heads after L up to H, in order, when the
        // chain holds all of them and they fit the bound. The recipient's link is the
        // head it was last told about, so these are the heads it was never sent. The
        // replay follows its notice on the same envelope; a recipient that cannot chain
        // the run falls back to the checkpoint.
        private void SendPartyHeadReplay(ActorOperationSessionBinding session,
            SteamP2PManager transport, ulong actor, PendingStateReceiver pending,
            StateReceiverReady request, PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding, ulong transactionHeadRevision,
            CampaignRevisionReference publishedHead, ulong revision, ulong link)
        {
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain == null || link == 0UL ||
                !chain.TryCopyReplay(link, revision, PartyHeadDeltaWireCodec.MaxHeads,
                    out PartyHeadDelta[] deltas) ||
                !PartyHeadDeltaWireCodec.TryEncode(deltas, out byte[] body) ||
                !StateBaselineMessage.TryCreatePartyHeadDeltas(request, body,
                    out StateBaselineMessage replay))
                return;
            if (!transport.TrySendStateBaseline(replay, () =>
                    IsCurrentPartyHostWireAdmission(session, actor, pending,
                        request, transport, transaction, binding,
                        transactionHeadRevision, publishedHead,
                        requirePublishedHeadIdentity: true)))
                return;
            // The receipt follows the replay on the same envelope, and only when the
            // replay that reaches this head was built and sent.
            SendPartyHeadReplayReceipt(session, transport, actor, pending, request,
                transaction, binding, transactionHeadRevision, publishedHead, revision);
        }

        // Host side: the member's canonical receipt for the head a replay reached. It is
        // built the way a recovery answer is built, from the transaction's expectation
        // for this member, and only when the transaction is at exactly that head. The
        // expectation is recorded for the member and head the way a checkpoint load
        // records it. The receipt carries no authority of its own: the member takes it
        // only under the rules in NoteClientPartyHeadBaseline.
        private void SendPartyHeadReplayReceipt(ActorOperationSessionBinding session,
            SteamP2PManager transport, ulong actor, PendingStateReceiver pending,
            StateReceiverReady request, PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding, ulong transactionHeadRevision,
            CampaignRevisionReference publishedHead, ulong revision)
        {
            if (transactionHeadRevision != revision || publishedHead.Revision != revision ||
                !transaction.TryGetExpectedReceipt(actor,
                    out PartyCheckpointLoadReceipt expected) ||
                expected == null || expected.HeadRevision != revision ||
                !PartyCheckpointLoad.SameBytes(expected.CopyHeadDigest(),
                    publishedHead.GetManifestHash()) ||
                !StateBaselineMessage.TryCreatePartyHeadBaseline(request,
                    expected.CopyBytes(), revision, out StateBaselineMessage receipt) ||
                !IsCurrentPartyHostWireAdmission(session, actor, pending, request,
                    transport, transaction, binding, transactionHeadRevision,
                    publishedHead, requirePublishedHeadIdentity: true))
                return;
            pending.PartyExpectedHeadRevision = expected.HeadRevision;
            pending.PartyExpectedHeadDigest = expected.CopyHeadDigest();
            pending.PartyExpectedReceiptDigest = expected.CopyDigest();
            transport.TrySendStateBaseline(receipt, () =>
                IsCurrentPartyHostWireAdmission(session, actor, pending,
                    request, transport, transaction, binding,
                    transactionHeadRevision, publishedHead,
                    requirePublishedHeadIdentity: true));
        }

        private bool IsKnownPartyHead(ActorOperationSessionBinding session,
            Guid campaignId, ulong revision, byte[] digest)
        {
            PartyPublishedHeadChain chain = partyHeadChain;
            return chain != null &&
                chain.IsKnown(campaignId, session.Epoch, revision, digest);
        }

        // The head the host served to this very member through its own authenticated
        // selection (the expectation it bound for exactly this member and session),
        // when the chain cannot place it only because the selection arrived after a
        // newer head was published. A head the chain no longer covers stays refused.
        private bool IsHeadServedToMember(ActorOperationSessionBinding session,
            ulong actor, Guid campaignId, ulong revision, byte[] digest)
        {
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain == null || chain.CampaignId != campaignId ||
                chain.SessionEpoch != session.Epoch ||
                chain.IsAtOrBelowCoverageFloor(revision) ||
                !partyExpectations.TryGetValue(actor,
                    out HostPartyCheckpointExpectation expectation) ||
                expectation == null || expectation.Binding == null ||
                !ReferenceEquals(expectation.Session, session))
                return false;
            PartyCheckpointConvergenceBinding served = expectation.Binding;
            return served.ActorSteamId == actor && served.CampaignId == campaignId &&
                served.SessionEpoch == session.Epoch && served.HeadRevision == revision &&
                PartyCheckpointLoad.SameBytes(served.CopyHeadDigest(), digest);
        }

        // Whether this member was reported as needing a fresh checkpoint for the
        // head of this transaction, so no receipt is pushed to it for that head.
        private bool IsPartyMemberReportedForHead(ulong actor,
            PartyCheckpointTransaction transaction)
        {
            if (!partySilentMembersReported.TryGetValue(actor, out PartySilentMark mark) ||
                mark == null || !mark.NeedsCheckpoint)
                return false;
            PartyCheckpointConvergenceBinding binding = transaction.Binding;
            return mark.CampaignId == binding.CampaignId &&
                mark.HeadRevision == transaction.HeadRevision &&
                PartyCheckpointLoad.SameBytes(mark.HeadDigest, binding.CopyHeadDigest());
        }

        // The head the host announces to the party, with a fresh bounded notice
        // episode.
        private void StartPartyHeadAnnouncement(CampaignRevisionReference head)
        {
            partyPublishedHead = head;
            partyPublishedNoticeAttempts = 0;
            partyPublishedNoticeNextAt = 0f;
        }

        /// <summary>
        /// Host side: one active member reported the SHA-256 of the exact canonical
        /// receipt it built. The digest is compared with the expected receipt for
        /// that member; it is never treated as proof of the member's native install.
        /// </summary>
        internal bool NoteHostPartyLoadConfirmed(ActorOperationSessionBinding session,
            ulong actor, ulong headRevision, byte[] receiptDigest)
        {
            PartyCheckpointTransaction transaction = partyTransaction;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                actor == 0UL || headRevision == 0UL ||
                !ReferenceEquals(stateReceiverSession, session) ||
                transaction == null ||
                transaction.Binding.SessionEpoch != session.Epoch ||
                transaction.Binding.LobbyId != session.LobbyId ||
                transaction.Binding.HostSteamId != session.HostSteamId ||
                !pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver pending) || pending?.Request == null ||
                !partyTransactionAdmissions.TryGetValue(actor,
                    out PendingStateReceiver admitted) ||
                !ReferenceEquals(admitted, pending) ||
                transaction.HeadRevision != headRevision ||
                !IsCurrentPartyHostPeerAdmission(session, actor, pending,
                    pending.Request) ||
                !ReferenceEquals(partyTransaction, transaction) ||
                !partyTransactionAdmissions.TryGetValue(actor,
                    out admitted) || !ReferenceEquals(admitted, pending))
                return false;
            PartyTransactionVerdict verdict = transaction.Confirm(actor,
                headRevision, receiptDigest);
            if (verdict != PartyTransactionVerdict.Confirmed &&
                verdict != PartyTransactionVerdict.Duplicate)
                return false;
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Member " + actor +
                " confirmed the full-party receipt at revision " + headRevision +
                " (" + transaction.ConfirmedCount + "/" +
                transaction.RequiredCount + ").");
            if (!ReferenceEquals(partyTransaction, transaction)) return true;
            if (transaction.IsConverged)
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Every active-party member " +
                    "confirmed the exact receipt at revision " + headRevision + ".");
            return true;
        }

        private CampaignRevisionReference partyPublishedHead;
        private int partyPublishedNoticeAttempts;
        private float partyPublishedNoticeNextAt;
        private readonly PartyBaselineDeliveryTracker partyBaselineDeliveries =
            new PartyBaselineDeliveryTracker();
        // Host side: the per-member bound on world-object resync answers (B6).
        private readonly WorldObjectResyncGate.Limiter worldObjectResyncs =
            new WorldObjectResyncGate.Limiter();

        /// <summary>
        /// Host side: the checkpoint publication path reports an exact newly
        /// published head and, when it has it, the manifest that was committed for
        /// that head. The head is recorded in the session's head chain (only heads
        /// that move forward are taken: an older, repeated or conflicting one is
        /// ignored), the party transaction is rebuilt at it from that manifest and
        /// the current census, and bounded notices go to the members on the same
        /// authenticated baseline envelope; no transfer offer is needed. Without a
        /// manifest the head is still announced, but the transaction stays where it
        /// is and the recovery of that head stays open.
        /// </summary>
        internal bool NoteHostPartyHeadPublished(ActorOperationSessionBinding session,
            CampaignRevisionReference head, CheckpointManifest manifest = null)
        {
            try
            {
                return RecordHostPartyHeadPublished(session, head, manifest);
            }
            catch (Exception ex)
            {
                NoteHostPartyFault("publication", ex);
                return false;
            }
        }

        private bool RecordHostPartyHeadPublished(ActorOperationSessionBinding session,
            CampaignRevisionReference head, CheckpointManifest manifest)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                head == null || head.Revision == 0UL ||
                head.CampaignId == Guid.Empty ||
                !ReferenceEquals(stateReceiverSession, session) ||
                transport == null ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !transport.IsCurrentWorldEntryAdmissionSession(session))
                return false;
            switch (AppendPartyHead(session, head.CampaignId, head.Revision,
                head.GetManifestHash(), startOver: false))
            {
                case PartyPublishedHeadVerdict.Appended:
                    break;
                case PartyPublishedHeadVerdict.Conflict:
                    CoopMod.Logger.LogWarning("[PartyCheckpoint] Published revision " +
                        head.Revision + " has another head digest than the head chain " +
                        "holds for it; the head is ignored.");
                    return false;
                default:
                    // An older head, one the chain already holds, one of another
                    // campaign than the chain's, or a malformed one.
                    return false;
            }
            StartPartyHeadAnnouncement(head);

            // The rebuild can run foreign code; the announcement above is already
            // in place, so a refused or replaced rebuild still notifies the party.
            if (manifest == null)
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " came without its manifest; the party transaction " +
                    "stays at its own head and recovery of this head stays open.");
            else
                RebuildPartyTransactionAtPublishedHead(session, transport, head,
                    manifest);
            // A newer head or a new session that arrived during the rebuild's foreign
            // callbacks already replaced this announcement.
            return ReferenceEquals(partyPublishedHead, head) &&
                ReferenceEquals(stateReceiverSession, session);
        }

        // The members of `actors` that have a retained record in `manifest`, plus
        // the host, which stays so the roster still names it. A member without a
        // record cannot have a receipt at this head: it is left out and added at
        // its own selection.
        private static ulong[] KeepActorsWithRecords(CheckpointManifest manifest,
            ulong host, ulong[] actors, out int leftOut)
        {
            leftOut = 0;
            var kept = new List<ulong>(actors.Length);
            for (int index = 0; index < actors.Length; index++)
            {
                if (actors[index] == host || ManifestRetainsRecord(manifest, actors[index]))
                    kept.Add(actors[index]);
                else
                    leftOut++;
            }
            return leftOut == 0 ? actors : kept.ToArray();
        }

        private bool TryPreviewHostDepartureSnapshot(
            ActorOperationSessionBinding session, Guid campaignId,
            ulong headRevision, byte[] headDigest, IList<PartyCheckpointMember> retained,
            IList<ulong> roster,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            if (session == null || retained == null || roster == null) return false;
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain != null && chain.CampaignId == campaignId &&
                chain.SessionEpoch == session.Epoch)
                return chain.TryPreviewDepartureHistory(campaignId, session.Epoch,
                    headRevision, headDigest, retained, roster, out removals);
            return new PartyDepartureHistory().TryPreview(headRevision, retained,
                roster, out removals);
        }

        private void TryCopyOrInitializeHostDepartureSnapshot(
            ActorOperationSessionBinding session, Guid campaignId,
            ulong headRevision, IList<PartyCheckpointMember> retained,
            out KeyValuePair<ulong, ulong>[] removals)
        {
            removals = null;
            PartyPublishedHeadChain chain = partyHeadChain;
            if (chain != null && session != null &&
                chain.CampaignId == campaignId && chain.SessionEpoch == session.Epoch &&
                chain.TryCopyDepartureSnapshot(headRevision, out removals))
                return;
            // An incomplete census can reuse claims this session already proved,
            // but cannot invent a departure from a narrowed roster.
            removals = new KeyValuePair<ulong, ulong>[0];
        }

        private static bool RetainedContainsRoster(
            IList<PartyCheckpointMember> retained, IList<ulong> roster)
        {
            if (retained == null || roster == null) return false;
            for (int actorIndex = 0; actorIndex < roster.Count; actorIndex++)
            {
                bool found = false;
                for (int memberIndex = 0; memberIndex < retained.Count; memberIndex++)
                    if (retained[memberIndex] != null &&
                        retained[memberIndex].SteamId == roster[actorIndex])
                    {
                        found = true;
                        break;
                    }
                if (!found) return false;
            }
            return true;
        }

        // Rebuilds the full-party transaction at a head the host just published,
        // inside the scope (campaign, lobby, host, session epoch, world generation)
        // of the one it holds. Heads only move forward, and nothing is replaced
        // unless every identity still holds after the census capture, which can run
        // foreign code. Returns false, with the held transaction untouched, when
        // there is none, when the census or a record is missing, or when anything
        // changed during the capture.
        private bool RebuildPartyTransactionAtPublishedHead(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            CampaignRevisionReference head, CheckpointManifest manifest)
        {
            PartyCheckpointTransaction held = partyTransaction;
            PartyCheckpointConvergenceBinding scope = held == null ? null : held.Binding;
            if (manifest.Lineage == null ||
                manifest.Lineage.CampaignId != head.CampaignId)
                return false;
            if (held != null &&
                (scope.CampaignId != head.CampaignId || scope.LobbyId != session.LobbyId ||
                 scope.HostSteamId != session.HostSteamId ||
                 scope.SessionEpoch != session.Epoch || held.HeadRevision >= head.Revision))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " does not extend the party transaction at " +
                    "revision " + held.HeadRevision + "; it is kept.");
                return false;
            }

            bool captured = transport.TryCaptureActivePartyCensus(session, out _,
                out ulong[] worldActors, out ulong[] acceptedJoiners);
            if (!ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                !ReferenceEquals(partyTransaction, held) ||
                !ReferenceEquals(partyPublishedHead, head))
                return false;
            if (!captured)
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " could not rebuild the party transaction: the " +
                    "host has no world roster for this session.");
                return false;
            }

            ulong host = session.HostSteamId;
            if (!PartyActiveRosterCensus.TryComposeHostRoster(host, worldActors,
                    acceptedJoiners, out ulong[] actualRoster,
                    out PartyActiveRosterRefusal actualRefusal))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " could not rebuild the party transaction: the " +
                    "authenticated host census refused it (" + actualRefusal + ").");
                return false;
            }
            if (!PartyCheckpointManifestBridge.TryCopyManifestMembers(manifest, null,
                    out List<PartyCheckpointMember> retainedMembers))
                return false;
            bool completeRoster = RetainedContainsRoster(retainedMembers, actualRoster);

            // A real host-only census is enough to record a departure at this
            // published checkpoint. It has no recipient and therefore creates no
            // synthetic transaction or confirmation.
            if (actualRoster.Length == 1)
            {
                PartyPublishedHeadChain chain = partyHeadChain;
                if (!completeRoster || chain == null ||
                    !chain.TryCommitDepartureHistory(head.CampaignId, session.Epoch,
                        head.Revision, head.GetManifestHash(), retainedMembers,
                        actualRoster))
                    return false;
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " recorded the authenticated host-only party " +
                    "census; no recipient transaction was created.");
                return true;
            }

            if (held == null)
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " has no transaction to refresh; non-host members " +
                    "remain served at their own selection.");
                return false;
            }

            ulong[] world = KeepActorsWithRecords(manifest, host, worldActors,
                out int worldLeftOut);
            ulong[] joiners = KeepActorsWithRecords(manifest, host, acceptedJoiners,
                out int joinerLeftOut);
            // The census composes a roster around one receiver; the party has none
            // here, so any member besides the host stands in. It is a member of the
            // roster either way, so which one it is changes nothing.
            ulong stand = 0UL;
            for (int index = 0; index < world.Length && stand == 0UL; index++)
                if (world[index] != host) stand = world[index];
            for (int index = 0; index < joiners.Length && stand == 0UL; index++)
                if (joiners[index] != host) stand = joiners[index];
            ulong[] roster = null;
            PartyActiveRosterRefusal censusRefusal = PartyActiveRosterRefusal.MissingHost;
            if (stand == 0UL ||
                !PartyActiveRosterCensus.TryCompose(host, world, joiners, stand,
                    out roster, out censusRefusal))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " has no other party member with a record to " +
                    "serve (" + (stand == 0UL ? "none" : censusRefusal.ToString()) +
                    "); the party transaction is kept.");
                return false;
            }
            KeyValuePair<ulong, ulong>[] removalSnapshot = null;
            bool commitDepartureHistory = completeRoster && worldLeftOut == 0 &&
                joinerLeftOut == 0 &&
                PartyCheckpointManifestBridge.TryCopyManifestMembers(manifest, null,
                    out retainedMembers) &&
                TryPreviewHostDepartureSnapshot(session, head.CampaignId,
                    head.Revision, head.GetManifestHash(), retainedMembers, roster,
                    out removalSnapshot);
            if (!commitDepartureHistory)
                TryCopyOrInitializeHostDepartureSnapshot(session, head.CampaignId,
                    head.Revision, retainedMembers, out removalSnapshot);
            PartyCheckpointConvergenceRefusal refusal =
                PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (!PartyCheckpointConvergenceBinding.TryCreate(head.CampaignId,
                    head.Revision, head.GetManifestHash(), session.LobbyId, host,
                    session.Epoch, scope.WorldGenerationId, scope.RequestId, stand,
                    PartyConvergenceTarget.Receiver, roster,
                    out PartyCheckpointConvergenceBinding selection) ||
                !TryBuildPartyTransaction(manifest, session, selection, roster,
                    removalSnapshot,
                    out PartyCheckpointTransaction candidate, out refusal))
            {
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Published revision " +
                    head.Revision + " could not rebuild the party transaction: a " +
                    "member has no usable record in the committed checkpoint (" +
                    refusal + "); the party transaction is kept.");
                return false;
            }

            // Nothing above ran foreign code since the identity recheck.
            if (!ReferenceEquals(partyTransaction, held) ||
                held.HeadRevision >= candidate.HeadRevision)
                return false;
            if (commitDepartureHistory && partyHeadChain != null &&
                !partyHeadChain.TryCommitDepartureHistory(head.CampaignId,
                    session.Epoch, head.Revision, head.GetManifestHash(),
                    retainedMembers, actualRoster))
                return false;
            InstallPartyTransaction(session, candidate);
            int leftOut = worldLeftOut + joinerLeftOut;
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Active-party transaction rebuilt " +
                "at published revision " + head.Revision + " for " +
                candidate.RequiredCount + " member(s)" +
                (leftOut == 0
                    ? "."
                    : "; " + leftOut + " member(s) without a record at this head are " +
                      "not in it and are added at their own selection."));
            return true;
        }

        internal bool NoteHostPartyHeadRecovery(ActorOperationSessionBinding session,
            ulong actor, ulong appliedRevision, byte[] appliedDigest)
        {
            PartyCheckpointTransaction transaction = partyTransaction;
            CampaignRevisionReference publishedHead = partyPublishedHead;
            SteamP2PManager transport = stateReceiverTransport;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                actor == 0UL || appliedRevision == 0UL ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !pendingStateReceivers.TryGetValue(actor, out PendingStateReceiver pending) ||
                pending == null || pending.Request == null || pending.LoadFailed ||
                !pending.Request.MatchesSession(session) ||
                transaction == null || publishedHead == null || transport == null ||
                !partyTransactionAdmissions.TryGetValue(actor,
                    out PendingStateReceiver admitted) ||
                !ReferenceEquals(admitted, pending) ||
                transaction.Binding.SessionEpoch != session.Epoch ||
                transaction.Binding.LobbyId != session.LobbyId ||
                transaction.Binding.HostSteamId != session.HostSteamId ||
                !transaction.TryGetExpectedReceipt(actor,
                    out PartyCheckpointLoadReceipt expected) ||
                expected.HeadRevision < appliedRevision ||
                appliedDigest == null ||
                appliedDigest.Length != PartyCheckpointLoadPolicy.DigestBytes)
                return false;
            PartyCheckpointConvergenceBinding transactionBinding = transaction.Binding;
            StateReceiverReady request = pending.Request;
            if (expected.CampaignId != publishedHead.CampaignId ||
                expected.HeadRevision != publishedHead.Revision ||
                !PartyCheckpointLoad.SameBytes(expected.CopyHeadDigest(),
                    publishedHead.GetManifestHash()))
                return false;
            // The applied head the member names has to be a head this host's party
            // was served or the host published. Another head at a revision the
            // chain holds, a head below what the chain still keeps and a head the
            // host never had get no baseline: that member's checkpoint copy has to
            // be loaded again, which nothing here can do for it. It is reported,
            // once per player and head, and nothing else changes. The head the host
            // bound to this member's own selection is placeable too: a save that
            // published a newer head while the member's transfer was still running
            // moved the chain past it before the selection arrived.
            // CheckpointRequired (B5): the member's applied head is one the host cannot place. The
            // member is reported once, then sent the canonical receipt for the published head through
            // the same kind-43 baseline and per-member schedule as an answer to a placeable head. The
            // member applies it only at or above its own applied head (NoteClientPartyHeadBaseline).
            if (!IsKnownPartyHead(session, expected.CampaignId, appliedRevision,
                    appliedDigest) &&
                !IsHeadServedToMember(session, actor, expected.CampaignId,
                    appliedRevision, appliedDigest))
            {
                NoteHostPartyCheckpointRequired(session, transaction, actor,
                    appliedRevision);
                if (!ReferenceEquals(partyTransaction, transaction) ||
                    !ReferenceEquals(stateReceiverSession, session))
                    return false;
            }
            // A recovery request follows a host-published notice. If that exact
            // head is no longer retained, the host cannot prove this baseline
            // covers the noticed reference and must leave ordered refresh work open.
            byte[] expectedReceiptBytes = expected.CopyBytes();
            if (!StateBaselineMessage.TryCreatePartyHeadBaseline(
                    request, expectedReceiptBytes, expected.HeadRevision,
                    out StateBaselineMessage message))
                return false;
            if (!IsCurrentPartyHostWireAdmission(session, actor, pending, request,
                    transport, transaction, transactionBinding,
                    expected.HeadRevision, publishedHead,
                    requirePublishedHeadIdentity: true))
                return false;
            // An answer is one more delivery attempt on this member's own bounded
            // schedule, so a member that repeats the request, or an attacker who
            // replays it, gets at most the reviewed attempts per episode at the
            // reviewed cadence. Charge it before the callback-capable send.
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!partyBaselineDeliveries.TryTake(actor, now, out bool due) || !due ||
                !partyBaselineDeliveries.MarkAttempt(actor, now))
                return false;
            return transport.TrySendStateBaseline(message, () =>
                IsCurrentPartyHostWireAdmission(session, actor, pending,
                    request, transport, transaction, transactionBinding,
                    expected.HeadRevision, publishedHead,
                    requirePublishedHeadIdentity: true));
        }

        private bool IsCurrentPartyHostPeerAdmission(
            ActorOperationSessionBinding session, ulong actor,
            PendingStateReceiver pending, StateReceiverReady request)
        {
            SteamP2PManager transport = stateReceiverTransport;
            CSteamID peer = new CSteamID(actor);
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                actor == 0UL || pending == null || pending.LoadFailed ||
                request == null || request.ActorSteamId != actor ||
                !SameReadyRequest(pending.Request, request) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                transport == null || !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !transport.CanPeerParticipateInActiveWorld(peer) ||
                !IsStateReceiverPeerCurrent(session, peer, pending.Character))
                return false;
            return ReferenceEquals(stateReceiverTransport, transport) &&
                ReferenceEquals(stateReceiverSession, session) &&
                pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver current) &&
                ReferenceEquals(current, pending) && !current.LoadFailed &&
                SameReadyRequest(current.Request, request);
        }

        // Character/session proof can call back into user-mod code and replace
        // the published head or transaction. Run that callback-capable proof
        // first, then passively recheck every captured identity immediately
        // before transport authorizes the send.
        private bool IsCurrentPartyHostWireAdmission(
            ActorOperationSessionBinding session, ulong actor,
            PendingStateReceiver pending, StateReceiverReady request,
            SteamP2PManager transport, PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding,
            ulong transactionHeadRevision,
            CampaignRevisionReference publishedHead,
            bool requirePublishedHeadIdentity)
        {
            if (!IsCurrentPartyHostPeerAdmission(session, actor, pending, request))
                return false;
            return transport != null && transaction != null && binding != null &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(stateReceiverTransport, transport) &&
                ReferenceEquals(stateReceiverSession, session) &&
                ReferenceEquals(partyTransaction, transaction) &&
                ReferenceEquals(transaction.Binding, binding) &&
                transaction.HeadRevision == transactionHeadRevision &&
                (!requirePublishedHeadIdentity ||
                 ReferenceEquals(partyPublishedHead, publishedHead)) &&
                pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver current) &&
                ReferenceEquals(current, pending) && !current.LoadFailed &&
                SameReadyRequest(current.Request, request) &&
                partyTransactionAdmissions.TryGetValue(actor,
                    out PendingStateReceiver currentAdmission) &&
                ReferenceEquals(currentAdmission, pending);
        }

        // The scheduled kind-43 loop additionally pins the exact nullable head
        // present when the round began. Its peer check may execute mod callbacks,
        // so the base admission runs first and this helper then verifies the
        // captured head and digest again without callbacks.
        private bool IsCurrentPartyHostBaselineAdmission(
            ActorOperationSessionBinding session, ulong actor,
            PendingStateReceiver pending, StateReceiverReady request,
            SteamP2PManager transport, PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding,
            ulong transactionHeadRevision, byte[] transactionHeadDigest,
            CampaignRevisionReference publishedHead)
        {
            if (!IsCurrentPartyHostWireAdmission(session, actor, pending, request,
                    transport, transaction, binding, transactionHeadRevision,
                    publishedHead, requirePublishedHeadIdentity: true))
                return false;
            return IsCurrentPartyHostBaselineRound(session, actor, pending, request,
                transport, transaction, binding, transactionHeadRevision,
                transactionHeadDigest, publishedHead);
        }

        // Passive terminal check used after a callback-capable check or send.
        // A null published head is valid for the initial served transaction, but
        // any later head object (even one with the same digest) ends this round.
        private bool IsCurrentPartyHostBaselineRound(
            ActorOperationSessionBinding session, ulong actor,
            PendingStateReceiver pending, StateReceiverReady request,
            SteamP2PManager transport, PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding,
            ulong transactionHeadRevision, byte[] transactionHeadDigest,
            CampaignRevisionReference publishedHead)
        {
            return IsCurrentPartyHostBaselineTransactionRound(session, transport,
                    transaction, binding, transactionHeadRevision,
                    transactionHeadDigest, publishedHead) &&
                actor != 0UL && pending != null && request != null &&
                pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver current) &&
                ReferenceEquals(current, pending) && !current.LoadFailed &&
                SameReadyRequest(current.Request, request) &&
                partyTransactionAdmissions.TryGetValue(actor,
                    out PendingStateReceiver admitted) &&
                ReferenceEquals(admitted, pending);
        }

        private bool IsCurrentPartyHostBaselineTransactionRound(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            PartyCheckpointTransaction transaction,
            PartyCheckpointConvergenceBinding binding,
            ulong transactionHeadRevision, byte[] transactionHeadDigest,
            CampaignRevisionReference publishedHead)
        {
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                transport != null && transaction != null && binding != null &&
                transactionHeadDigest != null &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(stateReceiverTransport, transport) &&
                ReferenceEquals(stateReceiverSession, session) &&
                ReferenceEquals(partyTransaction, transaction) &&
                ReferenceEquals(transaction.Binding, binding) &&
                transaction.HeadRevision == transactionHeadRevision &&
                binding.HeadRevision == transactionHeadRevision &&
                binding.SessionEpoch == session.Epoch &&
                binding.LobbyId == session.LobbyId &&
                binding.HostSteamId == session.HostSteamId &&
                PartyCheckpointLoad.SameBytes(binding.CopyHeadDigest(),
                    transactionHeadDigest) &&
                ReferenceEquals(partyPublishedHead, publishedHead) &&
                (publishedHead == null ||
                 (publishedHead.CampaignId == binding.CampaignId &&
                  publishedHead.Revision == transactionHeadRevision &&
                  PartyCheckpointLoad.SameBytes(publishedHead.GetManifestHash(),
                      transactionHeadDigest)));
        }

        private bool NoteClientPartyHeadNotice(ActorOperationSessionBinding session,
            NativeStateReadiness state, ulong noticeSequence, byte[] noticeBody)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                state == null || !ReferenceEquals(nativeStateReadiness, state) ||
                !ReferenceEquals(stateReceiverSession, session) || state.Request == null ||
                !state.Request.MatchesSession(session) ||
                !PartyConvergenceWireCodec.TryDecodeNotice(noticeBody,
                    out ulong revision, out ulong previousRevision,
                    out ulong bodySequence, out byte[] digest) ||
                bodySequence != noticeSequence)
                return false;
            // Judged before any state changes: a refused link changes nothing.
            PartyHeadNoticeLinkVerdict linkVerdict = PartyHeadNoticeLinks.Judge(
                revision, previousRevision, state.PartyAppliedHeadRevision);
            if (linkVerdict == PartyHeadNoticeLinkVerdict.Refused)
                return false;
            ReplicationEpoch epoch = partyTransferOffers.TryGetValue(
                    session.LocalActorSteamId, out ClientPartyCheckpointOffer offered) &&
                offered.Session != null && offered.Attempt != null
                    ? new ReplicationEpoch(offered.Session.Epoch,
                        offered.Attempt.WorldGenerationId, offered.Attempt.LoadId)
                    : new ReplicationEpoch(session.Epoch, 0UL, 0UL);
            PartyLaterHeadObserver observer = state.PartyHeadObserver
                as PartyLaterHeadObserver;
            if (observer == null || !observer.Epoch.Equals(epoch))
            {
                if (!PartyLaterHeadObserver.TryCreate(epoch, out observer))
                    return false;
                state.PartyHeadObserver = observer;
            }
            if (!PartyHeadAnnouncement.TryCreate(epoch, revision, digest,
                    noticeSequence, out PartyHeadAnnouncement announcement))
                return false;
            // A notice for a head this player already holds (a retry after a replay)
            // is not a gap, whatever link it carries.
            if (linkVerdict == PartyHeadNoticeLinkVerdict.Gap &&
                revision > state.PartyAppliedHeadRevision)
            {
                // A missed notice is recorded here. The verdict below still takes
                // the checkpoint path, as it did before the link existed.
                bool newGap = state.PartyNoticeGapHeadRevision != revision ||
                    state.PartyNoticeGapLinkRevision != previousRevision;
                state.PartyNoticeGapObservations++;
                state.PartyNoticeGapHeadRevision = revision;
                state.PartyNoticeGapLinkRevision = previousRevision;
                if (newGap)
                    CoopMod.Logger.LogWarning("[PartyCheckpoint] Head notice " + revision +
                        " links to revision " + previousRevision + ", which this player does not hold (applied " +
                        state.PartyAppliedHeadRevision + "). The gap is recorded; recovery uses a checkpoint.");
            }
            PartyLaterHeadVerdict verdict = observer.Observe(announcement,
                state.PartyAppliedHeadRevision, state.PartyAppliedHeadDigest, false);
            state.PartyLaterHeadVerdict = (byte)verdict;
            if (verdict == PartyLaterHeadVerdict.AdvanceDetected ||
                verdict == PartyLaterHeadVerdict.CheckpointRequired)
            {
                // This is metadata recovery only. The native join hold is
                // governed by the separately accepted transfer source and its
                // local installation receipt below.
                bool targetChanged = state.PartyRecoveryTargetRevision != revision ||
                    !PartyCheckpointLoad.SameBytes(
                        state.PartyRecoveryTargetDigest, digest);
                state.PartyRecoveryTargetRevision = revision;
                state.PartyRecoveryTargetDigest = (byte[])digest.Clone();
                if (targetChanged)
                {
                    state.PartyRecoveryRequired = true;
                    state.PartyRecoveryRevision = state.PartyAppliedHeadRevision;
                    state.PartyRecoveryDigest = state.PartyAppliedHeadDigest == null
                        ? null : (byte[])state.PartyAppliedHeadDigest.Clone();
                    state.PartyRecoveryAttempts = 0;
                    // A new target is a new recovery: the arm for the last replayed head
                    // no longer decides which receipt is taken.
                    state.PartyReplayArm = null;
                    // A linked notice may be followed by the host's replay on the same
                    // envelope. The checkpoint request waits one retry interval so that
                    // a replay that lands can close the recovery; a first notice has no
                    // replay and asks at once, as before.
                    state.PartyRecoveryNextAt = linkVerdict == PartyHeadNoticeLinkVerdict.FirstNotice
                        ? 0f
                        : UnityEngine.Time.realtimeSinceStartup +
                          PartyConvergencePolicy.HeadNoticeRetrySeconds;
                }
            }
            return true;
        }

        // Client side: the host's replay of later heads that follows a notice. It is
        // applied only while this player is recovering toward exactly the head the
        // replay ends at, on the lane this player already holds, and only heads that
        // chain from the applied head. A break leaves the recovery open, so the
        // checkpoint still recovers the player. A replay that reaches the target
        // clears the recovery, so no checkpoint is requested.
        private bool NoteClientPartyHeadDeltas(ActorOperationSessionBinding session,
            NativeStateReadiness state, ulong targetRevision, byte[] deltaBody)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                state == null || !ReferenceEquals(nativeStateReadiness, state) ||
                !ReferenceEquals(stateReceiverSession, session) || state.Request == null ||
                !state.Request.MatchesSession(session) ||
                state.Request.HostSteamId != session.HostSteamId ||
                state.Request.ActorSteamId != session.LocalActorSteamId ||
                !state.PartyRecoveryRequired ||
                state.PartyRecoveryTargetRevision != targetRevision ||
                state.PartyRecoveryTargetDigest == null)
                return false;
            // From here the replay is toward the open recovery target. Any failure
            // is marked, so this envelope's receipt for that head is not taken.
            if (!PartyHeadDeltaWireCodec.TryDecode(deltaBody, out PartyHeadDelta[] deltas) ||
                deltas[deltas.Length - 1].Revision != targetRevision ||
                !deltas[deltas.Length - 1].MatchesHead(targetRevision,
                    state.PartyRecoveryTargetDigest))
                return FailPartyReplay(state, targetRevision);
            byte[] digest = (byte[])state.PartyRecoveryTargetDigest.Clone();
            if (!PartyReplayedHead.TryCreate(session.Epoch, targetRevision, digest,
                    out PartyReplayedHead arm))
                return FailPartyReplay(state, targetRevision);
            var lane = state.PartyLane as PartyConvergenceLane;
            if (lane == null || lane.AppliedHeadRevision != state.PartyAppliedHeadRevision)
                return FailPartyReplay(state, targetRevision);
            ReplicationEpoch epoch = partyTransferOffers.TryGetValue(
                    session.LocalActorSteamId, out ClientPartyCheckpointOffer offered) &&
                offered.Session != null && offered.Attempt != null
                    ? new ReplicationEpoch(offered.Session.Epoch,
                        offered.Attempt.WorldGenerationId, offered.Attempt.LoadId)
                    : new ReplicationEpoch(session.Epoch, 0UL, 0UL);
            PartyHeadReplayResult result = PartyHeadReplay.Replay(lane, epoch, deltas,
                targetRevision, digest, out int applied);
            if (result != PartyHeadReplayResult.CaughtUp)
            {
                // The lane was reset when a head had been offered; the open recovery
                // now asks for the checkpoint as it did before the replay existed.
                CoopMod.Logger.LogWarning("[PartyCheckpoint] Head replay to revision " +
                    targetRevision + " stopped (" + result + ") after " + applied +
                    " head(s); recovery uses a checkpoint.");
                return FailPartyReplay(state, targetRevision);
            }
            state.PartyAppliedHeadRevision = targetRevision;
            state.PartyAppliedHeadDigest = (byte[])digest.Clone();
            state.PartyLaterHeadVerdict = (byte)PartyLaterHeadVerdict.Current;
            ClearClientPartyRecovery(state);
            // Only the head this replay reached may now be confirmed by a receipt.
            state.PartyReplayArm = arm;
            if (state.PartyReplayFailedRevision == targetRevision)
                state.PartyReplayFailedRevision = 0UL;
            CoopMod.Logger.LogInfo("[PartyCheckpoint] Replayed " + applied + " head(s) to " +
                "revision " + targetRevision + "; no checkpoint is requested.");
            return true;
        }

        // Client side: a replay toward the open recovery target that did not land arms
        // nothing and marks that head. The mark ends when this player asks for the
        // checkpoint fallback, so the host's answer to that request is still taken.
        private static bool FailPartyReplay(NativeStateReadiness state, ulong targetRevision)
        {
            state.PartyReplayArm = null;
            state.PartyReplayFailedRevision = targetRevision;
            return false;
        }

        private static bool PartyReceiptCoversNoticedHead(
            PartyCheckpointLoadReceipt receipt, ulong noticedRevision,
            byte[] noticedDigest)
        {
            if (receipt == null || noticedRevision == 0UL ||
                noticedDigest == null ||
                noticedDigest.Length != PartyCheckpointLoadPolicy.DigestBytes ||
                receipt.HeadRevision != noticedRevision)
                return false;
            return PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(),
                noticedDigest);
        }

        private static void ClearClientPartyRecovery(NativeStateReadiness state)
        {
            if (state == null) return;
            state.PartyRecoveryRequired = false;
            state.PartyRecoveryRevision = 0UL;
            state.PartyRecoveryDigest = null;
            state.PartyRecoveryAttempts = 0;
            state.PartyRecoveryNextAt = 0f;
            state.PartyRecoveryTargetRevision = 0UL;
            state.PartyRecoveryTargetDigest = null;
        }

        private static void SetClientPartyConfirmation(
            NativeStateReadiness state, PartyCheckpointLoadReceipt receipt,
            bool authenticatedHostBaseline = false, float now = 0f)
        {
            if (state == null || receipt == null) return;
            byte[] digest = PartyConvergenceWireCodec.ReceiptDigest(receipt);
            if (digest == null) return;
            if (state.PartyConfirmationHead == receipt.HeadRevision &&
                PartyCheckpointLoad.SameBytes(state.PartyConfirmationDigest, digest))
            {
                // A passive hold refresh or a duplicate baseline during an
                // active retry episode cannot restart its budget. A fresh,
                // authenticated host baseline can open at most the reviewed
                // number of bounded recovery episodes for the same receipt.
                if (!authenticatedHostBaseline ||
                    state.PartyConfirmationAttempts < PartyConvergencePolicy.MaxHeadNotices ||
                    state.PartyConfirmationEpisodes >=
                        PartyConvergencePolicy.BaselineRefreshEpisodes ||
                    !BaselineConvergencePolicy.IsFiniteSeconds(now) || now < 0f)
                    return;
                state.PartyConfirmationEpisodes++;
                state.PartyConfirmationAttempts = 0;
                if (now > state.PartyConfirmationNextAt)
                    state.PartyConfirmationNextAt = now;
                return;
            }
            state.PartyConfirmationDigest = digest;
            state.PartyConfirmationHead = receipt.HeadRevision;
            state.PartyConfirmationAttempts = 0;
            state.PartyConfirmationEpisodes = 1;
            state.PartyConfirmationNextAt = 0f;
        }

        private void HoldClientPartyReceipt(NativeStateReadiness state,
            PartyCheckpointLoadReceipt receipt, bool fromHost)
        {
            partyHeldReceiptState = state;
            partyHeldReceipt = receipt;
            partyHeldReceiptFromHost = fromHost;
        }

        private bool TryGetHeldClientPartyReceipt(NativeStateReadiness state,
            out PartyCheckpointLoadReceipt receipt)
        {
            receipt = state != null && ReferenceEquals(partyHeldReceiptState, state)
                ? partyHeldReceipt
                : null;
            return receipt != null;
        }

        // An early delivery that lost an ordering race is expected and stays
        // quiet. A receipt that does not cover the head this member was told
        // about is logged once per noticed head, so the host's later "has not
        // confirmed" line can be traced to it. Any other refusal means the host
        // described this member's party differently than the member can accept.
        // Together they are bounded per session.
        private void NoteClientPartyReceiptRefused(PartyReceiptOwnerRefusal refusal,
            ulong noticedRevision)
        {
            if (refusal == PartyReceiptOwnerRefusal.LowerHead ||
                partyClientRefusalsLogged >= MaxPartyClientRefusalLogs)
                return;
            if (refusal == PartyReceiptOwnerRefusal.NoticedHeadNotCovered)
            {
                if (noticedRevision == 0UL ||
                    noticedRevision == partyClientStaleNoticeLoggedRevision)
                    return;
                partyClientStaleNoticeLoggedRevision = noticedRevision;
                partyClientRefusalsLogged++;
                CoopMod.Logger.LogWarning("[PartyCheckpoint] A host party receipt did " +
                    "not cover the head this player was told about (revision " +
                    noticedRevision + ") and was not taken; this player's party " +
                    "metadata and its own record are unchanged, and the recovery " +
                    "for that head stays open.");
                return;
            }
            partyClientRefusalsLogged++;
            CoopMod.Logger.LogWarning("[PartyCheckpoint] A host party receipt was " +
                "refused by the owner guard (" + refusal + "); this player's party " +
                "metadata and its own record are unchanged.");
        }

        /// <summary>
        /// Client side: the host delivered this member's canonical party receipt.
        /// The owner guard judges it against the exact receipt the member holds:
        /// it must be addressed to this member by this session's host, in the
        /// member's campaign, at a head that is not lower and that covers a
        /// noticed head, and the member's own record may be neither older nor
        /// another record at the same character revision. An accepted receipt is
        /// kept as party metadata and its digest is confirmed. Nothing is
        /// installed: every other member's record is only carried, and the
        /// joining hold keeps needing the member's own local receipt.
        /// </summary>
        private bool NoteClientPartyHeadBaseline(ActorOperationSessionBinding session,
            NativeStateReadiness state, byte[] receiptBytes)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                state == null || !ReferenceEquals(nativeStateReadiness, state) ||
                !ReferenceEquals(stateReceiverSession, session) || state.Request == null ||
                !state.Request.MatchesSession(session) ||
                // A member with no already-installed party lane cannot turn a
                // host baseline into its own install evidence. It stays pending
                // until its local received-profile path records the receipt.
                (state.PartyLane == null && !state.PartyLoadComplete) ||
                !TryGetHeldClientPartyReceipt(state,
                    out PartyCheckpointLoadReceipt held) ||
                !PartyReceiptOwnerView.TryFromReceipt(held,
                    out PartyReceiptOwnerView view) ||
                // An open recovery always names its target head.
                (state.PartyRecoveryRequired &&
                 state.PartyRecoveryTargetRevision == 0UL))
                return false;
            bool noticed = state.PartyRecoveryRequired;
            PartyReceiptOwnerJudgement judgement = PartyReceiptOwnerGuard.Judge(
                receiptBytes, view, session.LocalActorSteamId, session.HostSteamId,
                noticed ? state.PartyRecoveryTargetRevision : 0UL,
                noticed ? state.PartyRecoveryTargetDigest : null);
            if (judgement.Verdict == PartyReceiptOwnerVerdict.Refused)
            {
                NoteClientPartyReceiptRefused(judgement.Refusal,
                    noticed ? state.PartyRecoveryTargetRevision : 0UL);
                return false;
            }
            PartyCheckpointLoadReceipt receipt = judgement.Receipt;
            if (receipt == null ||
                receipt.HeadRevision < state.PartyAppliedHeadRevision)
                return false;
            // A replay that failed toward this head sends nothing: this envelope's
            // receipt for it is not taken until the checkpoint fallback is requested.
            if (state.PartyReplayFailedRevision != 0UL &&
                receipt.HeadRevision == state.PartyReplayFailedRevision)
                return false;
            // After a successful replay, the receipt taken is for the head that replay
            // reached, under this session epoch, and for no other head.
            if (state.PartyReplayArm != null &&
                !state.PartyReplayArm.Accepts(session.Epoch, receipt))
                return false;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (judgement.Verdict == PartyReceiptOwnerVerdict.Duplicate)
            {
                // Byte for byte the receipt this member holds: nothing to take.
                // An authenticated repeat still settles a noticed head it covers
                // and may open one more bounded confirmation episode.
                state.PartyLaterHeadVerdict = (byte)PartyLaterHeadVerdict.Current;
                ClearClientPartyRecovery(state);
                partyHeldReceiptFromHost = true;
                SetClientPartyConfirmation(state, held,
                    authenticatedHostBaseline: true, now: now);
                return true;
            }
            ReplicationEpoch epoch = partyTransferOffers.TryGetValue(
                    session.LocalActorSteamId, out ClientPartyCheckpointOffer offered) &&
                offered.Session != null && offered.Attempt != null
                    ? new ReplicationEpoch(offered.Session.Epoch,
                        offered.Attempt.WorldGenerationId, offered.Attempt.LoadId)
                    : new ReplicationEpoch(session.Epoch, 0UL, 0UL);
            var lane = new PartyConvergenceLane();
            if (!lane.TryBeginBaseline(epoch, receipt, receipt.CopyHeadDigest(),
                    out _) || !lane.CompleteBaseline(epoch, receipt.HeadRevision))
                return false;
            while (lane.TryDequeueReplay(out _)) { }
            state.PartyLane = lane;
            state.PartyAppliedHeadRevision = receipt.HeadRevision;
            state.PartyAppliedHeadDigest = receipt.CopyHeadDigest();
            state.PartyLaterHeadVerdict = (byte)PartyLaterHeadVerdict.Current;
            ClearClientPartyRecovery(state);
            HoldClientPartyReceipt(state, receipt, fromHost: true);
            SetClientPartyConfirmation(state, receipt,
                authenticatedHostBaseline: true, now: now);
            return true;
        }

        partial void TickPartyConvergence(NativeStateReadiness state,
            ActorOperationSessionBinding session, float now)
        {
            if (state == null || session == null) return;
            if (session.Role == ActorOperationSessionRole.Host)
            {
                // This runs ahead of the host's own lane dispatch in every frame
                // update, so a fault here must stop at this boundary.
                try
                {
                    TickHostPartyBaselines(session, now);
                    TickHostPartyHeadNotices(state, session, now);
                }
                catch (Exception ex)
                {
                    NoteHostPartyFault("tick", ex);
                }
                return;
            }
            if (!ReferenceEquals(stateReceiverSession, session) || state.Request == null)
                return;
            StateReceiverReady request = state.Request;
            SteamP2PManager transport = stateReceiverTransport;
            if (!IsCurrentPartyClientRequest(session, state, transport, request))
                return;
            if (state.PartyConfirmationDigest != null &&
                state.PartyConfirmationAttempts < PartyConvergencePolicy.MaxHeadNotices &&
                now >= state.PartyConfirmationNextAt && transport != null &&
                StateBaselineMessage.TryCreatePartyLoadConfirmed(request,
                    state.PartyConfirmationHead,
                    (byte[])state.PartyConfirmationDigest.Clone(),
                    out StateBaselineMessage confirmation))
            {
                state.PartyConfirmationAttempts++;
                state.PartyConfirmationNextAt = now +
                    PartyConvergencePolicy.HeadNoticeRetrySeconds;
                ulong confirmationHead = state.PartyConfirmationHead;
                byte[] confirmationDigest = confirmation.CopyDigest();
                transport.TrySendStateBaseline(confirmation, () =>
                    IsCurrentPartyClientRequest(session, state, transport, request) &&
                    state.PartyConfirmationHead == confirmationHead &&
                    PartyCheckpointLoad.SameBytes(
                        state.PartyConfirmationDigest, confirmationDigest));
            }
            if (!IsCurrentPartyClientRequest(session, state, transport, request))
                return;
            if (state.PartyRecoveryRequired && state.PartyRecoveryDigest != null &&
                state.PartyRecoveryAttempts < PartyConvergencePolicy.MaxHeadNotices &&
                now >= state.PartyRecoveryNextAt && transport != null &&
                StateBaselineMessage.TryCreatePartyHeadRecovery(request,
                    state.PartyRecoveryRevision,
                    (byte[])state.PartyRecoveryDigest.Clone(),
                    out StateBaselineMessage recovery))
            {
                state.PartyRecoveryAttempts++;
                state.PartyRecoveryNextAt = now +
                    PartyConvergencePolicy.HeadNoticeRetrySeconds;
                // The checkpoint fallback is requested, so the host's answer to it is
                // taken again even when the replay that preceded it failed.
                state.PartyReplayFailedRevision = 0UL;
                ulong recoveryRevision = state.PartyRecoveryRevision;
                byte[] recoveryDigest = recovery.CopyDigest();
                ulong targetRevision = state.PartyRecoveryTargetRevision;
                byte[] targetDigest = state.PartyRecoveryTargetDigest == null
                    ? null : (byte[])state.PartyRecoveryTargetDigest.Clone();
                transport.TrySendStateBaseline(recovery, () =>
                    IsCurrentPartyClientRequest(session, state, transport, request) &&
                    state.PartyRecoveryRequired &&
                    state.PartyRecoveryRevision == recoveryRevision &&
                    PartyCheckpointLoad.SameBytes(state.PartyRecoveryDigest,
                        recoveryDigest) &&
                    state.PartyRecoveryTargetRevision == targetRevision &&
                    PartyCheckpointLoad.SameBytes(
                        state.PartyRecoveryTargetDigest, targetDigest));
            }
        }

        private bool IsCurrentPartyClientRequest(ActorOperationSessionBinding session,
            NativeStateReadiness state, SteamP2PManager transport,
            StateReceiverReady request)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                state == null || request == null || transport == null ||
                !request.EnsureEnvelopeCoverage() ||
                !request.MatchesSession(session) ||
                request.ActorSteamId != session.LocalActorSteamId ||
                !ReferenceEquals(nativeStateReadiness, state) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !(state.Announced || state.SendingReady) ||
                !SameReadyRequest(state.Request, request))
                return false;
            return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                transport.IsCurrentWorldEntryAdmissionSession(session) &&
                ReferenceEquals(nativeStateReadiness, state) &&
                ReferenceEquals(stateReceiverSession, session) &&
                ReferenceEquals(stateReceiverTransport, transport) &&
                SameReadyRequest(state.Request, request);
        }

        private void TickHostPartyBaselines(ActorOperationSessionBinding session,
            float now)
        {
            PartyCheckpointTransaction transaction = partyTransaction;
            PartyCheckpointConvergenceBinding binding = transaction?.Binding;
            CampaignRevisionReference publishedHead = partyPublishedHead;
            ulong transactionHeadRevision = transaction?.HeadRevision ?? 0UL;
            byte[] transactionHeadDigest = binding?.CopyHeadDigest();
            SteamP2PManager transport = stateReceiverTransport;
            if (transaction == null || binding == null || transport == null ||
                !ReferenceEquals(stateReceiverSession, session) ||
                transaction.IsConverged || transactionHeadDigest == null ||
                transactionHeadRevision != binding.HeadRevision ||
                (publishedHead != null &&
                 (publishedHead.CampaignId != binding.CampaignId ||
                  publishedHead.Revision != transactionHeadRevision ||
                  !PartyCheckpointLoad.SameBytes(publishedHead.GetManifestHash(),
                      transactionHeadDigest))))
                return;
            int activeCount = binding.ActiveCount;
            for (int index = 0; index < activeCount; index++)
            {
                if (!IsCurrentPartyHostBaselineTransactionRound(session, transport,
                        transaction, binding, transactionHeadRevision,
                        transactionHeadDigest, publishedHead)) return;
                ulong actor = binding.GetActive(index);
                if (actor == session.HostSteamId ||
                    transaction.IsConfirmed(actor)) continue;
                // A member reported as needing a fresh checkpoint for this head gets
                // no receipt for it: the push must not undo what the report said.
                if (IsPartyMemberReportedForHead(actor, transaction)) continue;
                if (!pendingStateReceivers.TryGetValue(actor,
                        out PendingStateReceiver pending) || pending == null ||
                    pending.Request == null || pending.LoadFailed ||
                    !pending.Request.MatchesSession(session) ||
                    !partyTransactionAdmissions.TryGetValue(actor,
                        out PendingStateReceiver admitted) ||
                    !ReferenceEquals(admitted, pending) ||
                    !IsCurrentPartyHostBaselineAdmission(session, actor, pending,
                        pending.Request, transport, transaction, binding,
                        transactionHeadRevision, transactionHeadDigest,
                        publishedHead)) continue;
                if (!partyBaselineDeliveries.TryTake(actor, now, out bool due))
                {
                    // Every bounded episode for this member went unanswered.
                    if (partyBaselineDeliveries.IsExhausted(actor) &&
                        !NoteSilentPartyMember(session, transaction, actor))
                        return;
                    continue;
                }
                if (!due) continue;
                StateReceiverReady request = pending.Request;
                if (!transaction.TryGetExpectedReceipt(actor,
                        out PartyCheckpointLoadReceipt expected) ||
                    expected.HeadRevision != transactionHeadRevision ||
                    !StateBaselineMessage.TryCreatePartyHeadBaseline(request,
                        expected.CopyBytes(), expected.HeadRevision,
                        out StateBaselineMessage message)) continue;
                if (!partyBaselineDeliveries.TryReserveAttempt(actor, now,
                        out bool reservedDue,
                        out PartyBaselineDeliveryTracker.AttemptReservation reservation))
                {
                    if (partyBaselineDeliveries.IsExhausted(actor) &&
                        !NoteSilentPartyMember(session, transaction, actor))
                        return;
                    continue;
                }
                if (!reservedDue) continue;
                bool authorized = false;
                try
                {
                    transport.TrySendStateBaseline(message, () =>
                    {
                        authorized = IsCurrentPartyHostBaselineAdmission(session,
                            actor, pending, request, transport, transaction, binding,
                            transactionHeadRevision, transactionHeadDigest,
                            publishedHead);
                        return authorized;
                    });
                }
                finally
                {
                    partyBaselineDeliveries.CompleteAttempt(reservation, now,
                        authorized);
                }
                if (!IsCurrentPartyHostBaselineRound(session, actor, pending,
                        request, transport, transaction, binding,
                        transactionHeadRevision, transactionHeadDigest,
                        publishedHead)) return;
            }
        }

        // The user's decision for a connected member that does not confirm
        // within the bound (three delivery episodes of five one-second attempts,
        // about 45 seconds): report only. One log entry per member and
        // transaction, and one chat line for the host per player and head: a
        // wider transaction at the same head asks the member again and writes its
        // own log entry, but the host is not told twice. The joiner is released
        // by its own data as before, nobody is removed, no join, transfer or save
        // waits on this, and a later head asks and reports the member again.
        // Returns false when the report's own callbacks replaced the round.
        private bool NoteSilentPartyMember(ActorOperationSessionBinding session,
            PartyCheckpointTransaction transaction, ulong actor) =>
            ReportPartyMemberToHost(session, transaction, actor, false, 0UL);

        // A member asked for the party state while holding a head the host's chain
        // cannot place. It needs a fresh checkpoint load. The host is told on the same
        // terms as for a silent member; NoteHostPartyHeadRecovery then refreshes the
        // member with the canonical head baseline (B5). Returns false when the report's
        // own callbacks replaced the round.
        private bool NoteHostPartyCheckpointRequired(
            ActorOperationSessionBinding session,
            PartyCheckpointTransaction transaction, ulong actor, ulong appliedRevision) =>
            ReportPartyMemberToHost(session, transaction, actor, true,
                appliedRevision);

        // `needsCheckpoint` is false for a member that stayed silent, and true for
        // one that named an applied head the host cannot place (`appliedRevision`).
        private bool ReportPartyMemberToHost(ActorOperationSessionBinding session,
            PartyCheckpointTransaction transaction, ulong actor, bool needsCheckpoint,
            ulong appliedRevision)
        {
            if (actor == 0UL || actor == session.HostSteamId ||
                transaction.IsConfirmed(actor) ||
                !transaction.TryGetExpectedReceipt(actor, out _))
                return true;
            PartyCheckpointConvergenceBinding binding = transaction.Binding;
            byte[] headDigest = binding.CopyHeadDigest();
            partySilentMembersReported.TryGetValue(actor, out PartySilentMark mark);
            if (mark != null && ReferenceEquals(mark.LoggedFor, transaction))
            {
                if (needsCheckpoint) mark.NeedsCheckpoint = true;
                return true;
            }
            bool sameHead = mark != null && mark.CampaignId == binding.CampaignId &&
                mark.HeadRevision == transaction.HeadRevision &&
                PartyCheckpointLoad.SameBytes(mark.HeadDigest, headDigest);
            // Mark before any callback so a re-entrant tick cannot report twice.
            partySilentMembersReported[actor] = new PartySilentMark
            {
                CampaignId = binding.CampaignId,
                HeadRevision = transaction.HeadRevision,
                HeadDigest = headDigest,
                LoggedFor = transaction,
                NeedsCheckpoint = needsCheckpoint
            };
            ulong revision = transaction.HeadRevision;
            string name = null;
            try
            {
                name = SteamManager.Initialized
                    ? SteamFriends.GetFriendPersonaName(new CSteamID(actor))
                    : null;
            }
            catch (Exception) { name = null; }
            if (string.IsNullOrEmpty(name)) name = "Player " + actor;
            string what = !needsCheckpoint
                ? "did not confirm the party state at revision " + revision +
                  " within the bounded delivery episodes. This is reported only: no " +
                  "join, transfer or save waits on it, nobody is removed, and the " +
                  "member is asked again when the next party transaction opens."
                : "asked for the party state at revision " + revision + " while " +
                  "holding a checkpoint (revision " + appliedRevision + ") that this " +
                  "host cannot place among the heads it served or published: another " +
                  "head at that revision, one older than the host keeps, or one it " +
                  "never had. No baseline is sent for this head. This member needs a fresh " +
                  "checkpoint load, which is not repaired during play. This is " +
                  "reported only: no join, transfer or save waits on it and nobody " +
                  "is removed.";
            CoopMod.Logger.LogWarning("[PartyCheckpoint] Member " + actor + " (" + name +
                ") " + what +
                (sameHead ? " The host was already told about this head in chat." : ""));
            if (!sameHead)
            {
                try
                {
                    GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + name +
                        " has not confirmed the shared party checkpoint. Play continues " +
                        "and nobody was removed; they will be asked again later.");
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[PartyCheckpoint] Chat line: " + ex.Message);
                }
            }
            return ReferenceEquals(partyTransaction, transaction) &&
                ReferenceEquals(stateReceiverSession, session);
        }

        // A new transaction keeps the marks of the members that stay in the
        // party, so the chat line stays once per player and head. It drops every
        // other mark, which bounds the table to the party.
        private void PrunePartySilentMarks(PartyCheckpointConvergenceBinding party)
        {
            if (partySilentMembersReported.Count == 0) return;
            var stale = new List<ulong>();
            foreach (ulong actor in partySilentMembersReported.Keys)
            {
                bool member = false;
                for (int index = 0; index < party.ActiveCount && !member; index++)
                    member = party.GetActive(index) == actor;
                if (!member) stale.Add(actor);
            }
            for (int index = 0; index < stale.Count; index++)
                partySilentMembersReported.Remove(stale[index]);
        }

        private void TickHostPartyHeadNotices(NativeStateReadiness state,
            ActorOperationSessionBinding session, float now)
        {
            CampaignRevisionReference publishedHead = partyPublishedHead;
            PartyCheckpointTransaction transaction = partyTransaction;
            PartyCheckpointConvergenceBinding binding = transaction?.Binding;
            SteamP2PManager transport = stateReceiverTransport;
            if (publishedHead == null || transaction == null || binding == null ||
                partyPublishedNoticeAttempts >= PartyConvergencePolicy.MaxHeadNotices ||
                now < partyPublishedNoticeNextAt || transport == null ||
                !ReferenceEquals(stateReceiverSession, session))
                return;
            ulong revision = publishedHead.Revision;
            byte[] headDigest = publishedHead.GetManifestHash();
            if (revision == 0UL || !PartyCheckpointLoadPolicy.IsValidDigest(headDigest))
                return;
            // Count a notice round whether or not any transport accepts it. The
            // current exact head starts a new bounded episode in NoteHostPartyHeadPublished.
            partyPublishedNoticeAttempts++;
            partyPublishedNoticeNextAt = now +
                PartyConvergencePolicy.HeadNoticeRetrySeconds;
            ulong transactionHeadRevision = transaction.HeadRevision;
            int activeCount = binding.ActiveCount;
            for (int index = 0; index < activeCount; index++)
            {
                if (!ReferenceEquals(partyPublishedHead, publishedHead) ||
                    !ReferenceEquals(partyTransaction, transaction) ||
                    !ReferenceEquals(transaction.Binding, binding) ||
                    !ReferenceEquals(stateReceiverSession, session) ||
                    !ReferenceEquals(stateReceiverTransport, transport)) return;
                ulong actor = binding.GetActive(index);
                if (actor == session.HostSteamId ||
                    !pendingStateReceivers.TryGetValue(actor, out PendingStateReceiver pending) ||
                    pending == null || pending.Request == null || pending.LoadFailed ||
                    !pending.Request.MatchesSession(session) ||
                    !partyTransactionAdmissions.TryGetValue(actor,
                        out PendingStateReceiver admitted) ||
                    !ReferenceEquals(admitted, pending) ||
                    !IsCurrentPartyHostWireAdmission(session, actor, pending,
                        pending.Request, transport, transaction, binding,
                        transactionHeadRevision, publishedHead,
                        requirePublishedHeadIdentity: true)) continue;
                StateReceiverReady request = pending.Request;
                // Each recipient gets the link for the head it was last sent. The
                // record moves only after the notice exists.
                if (!partyNoticeLinks.TryPrepare(actor, pending, revision, out ulong link) ||
                    !PartyConvergenceWireCodec.TryEncodeNotice(revision, link, revision,
                        headDigest, out byte[] body) ||
                    !StateBaselineMessage.TryCreatePartyHeadNotice(request,
                        body, revision,
                        out StateBaselineMessage message) ||
                    !partyNoticeLinks.NoteSent(actor, pending, revision, link)) continue;
                transport.TrySendStateBaseline(message, () =>
                    IsCurrentPartyHostWireAdmission(session, actor, pending,
                        request, transport, transaction, binding,
                        transactionHeadRevision, publishedHead,
                        requirePublishedHeadIdentity: true));
                SendPartyHeadReplay(session, transport, actor, pending, request,
                    transaction, binding, transactionHeadRevision, publishedHead,
                    revision, link);
                if (!ReferenceEquals(partyPublishedHead, publishedHead) ||
                    !ReferenceEquals(partyTransaction, transaction) ||
                    !ReferenceEquals(stateReceiverSession, session)) return;
            }
        }

        /// <summary>
        /// Host side: the receiver's authenticated selection agreement named this
        /// exact accepted source. That proves selection, not installation, so the
        /// expectation stays distinct from a load receipt.
        /// </summary>
        internal bool NoteHostPartyCheckpointSelectionAccepted(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            ulong actor, CampaignRevisionReference reference)
        {
            try
            {
                return MarkHostPartySelectionAccepted(attempt, session, actor,
                    reference);
            }
            catch (Exception ex)
            {
                NoteHostPartyFault("selection acceptance", ex);
                return false;
            }
        }

        private bool MarkHostPartySelectionAccepted(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            ulong actor, CampaignRevisionReference reference)
        {
            if (!partyExpectations.TryGetValue(actor,
                    out HostPartyCheckpointExpectation expectation) ||
                expectation == null || expectation.Binding == null ||
                !ReferenceEquals(expectation.Attempt, attempt) ||
                !ReferenceEquals(expectation.Session, session) ||
                !ReferenceEquals(expectation.Reference, reference) ||
                !IsCurrentHostPartyInvocation(attempt, session, actor))
                return false;
            PartyCheckpointConvergenceBinding binding = expectation.Binding;
            if (binding.ActorSteamId != actor ||
                binding.LobbyId != session.LobbyId ||
                binding.HostSteamId != session.HostSteamId ||
                binding.SessionEpoch != session.Epoch ||
                binding.WorldGenerationId != attempt.WorldGenerationId ||
                binding.RequestId != attempt.LoadId ||
                binding.HeadRevision != reference.Revision ||
                !PartyCheckpointLoad.SameBytes(binding.CopyHeadDigest(),
                    reference.GetManifestHash()))
                return false;

            CoopMod.Logger.LogInfo("[PartyCheckpoint] Host party selection accepted " +
                "by " + actor + " at revision " + binding.HeadRevision + ".");
            if (!IsCurrentHostPartyInvocation(attempt, session, actor) ||
                !PartyCheckpointConvergenceRegistry.TryMarkHostSelectionAccepted(binding))
                return false;
            if (pendingStateReceivers.TryGetValue(actor, out PendingStateReceiver pending) &&
                pending != null && ReferenceEquals(pending.PartyExpectationBinding,
                    binding))
                pending.PartySelectionAccepted = true;
            return true;
        }

        partial void AttachPartyCheckpointExpectation(PendingStateReceiver pending)
        {
            if (pending == null || pending.Request == null) return;
            try
            {
                ulong actor = pending.Request.ActorSteamId;
                if (partyTransaction != null &&
                    partyTransaction.TryGetExpectedReceipt(actor, out _))
                {
                    if (partyTransactionAdmissions.TryGetValue(actor,
                            out PendingStateReceiver previous) &&
                        !ReferenceEquals(previous, pending))
                    {
                        // A re-admitted member is asked and reported afresh.
                        partyTransaction.ResetConfirmation(actor);
                        partyBaselineDeliveries.Reset(actor);
                        partySilentMembersReported.Remove(actor);
                    }
                    partyTransactionAdmissions[actor] = pending;
                }
                AttachPartyCheckpointExpectation(actor);
            }
            catch (Exception ex)
            {
                NoteHostPartyFault("admission", ex);
            }
        }

        partial void ResetPartyCheckpointConvergence()
        {
            partyExpectations.Clear();
            partyTransferOffers.Clear();
            partyTransactionAdmissions.Clear();
            partyNoticeLinks.Clear();
            partyBaselineDeliveries.ResetAll();
            worldObjectResyncs.ResetAll();
            partySilentMembersReported.Clear();
            partyTransaction = null;
            partyHeadChain = null;
            partyHostFaultsLogged = 0;
            partyHeldReceiptState = null;
            partyHeldReceipt = null;
            partyHeldReceiptFromHost = false;
            partyClientRefusalsLogged = 0;
            partyClientStaleNoticeLoggedRevision = 0UL;
            partyPublishedHead = null;
            partyPublishedNoticeAttempts = 0;
            partyPublishedNoticeNextAt = 0f;
        }

        partial void RetirePartyCheckpointExpectation(ulong actor,
            PendingStateReceiver pending)
        {
            if (actor != 0UL) partyNoticeLinks.Release(actor, pending);
            if (actor != 0UL) worldObjectResyncs.Reset(actor);
            if (actor != 0UL &&
                partyTransactionAdmissions.TryGetValue(actor,
                    out PendingStateReceiver admitted) &&
                (pending == null || ReferenceEquals(pending, admitted)))
            {
                partyTransactionAdmissions.Remove(actor);
                partyTransaction?.ResetConfirmation(actor);
                partyBaselineDeliveries.Reset(actor);
                partySilentMembersReported.Remove(actor);
            }
            if (actor == 0UL ||
                !partyExpectations.TryGetValue(actor,
                    out HostPartyCheckpointExpectation expectation)) return;
            if (pending == null || pending.PartyExpectationBinding == null ||
                ReferenceEquals(pending.PartyExpectationBinding, expectation.Binding))
                partyExpectations.Remove(actor);
        }

        private void AttachPartyCheckpointExpectation(ulong actor)
        {
            if (actor == 0UL ||
                !partyExpectations.TryGetValue(actor,
                    out HostPartyCheckpointExpectation expectation) ||
                expectation == null || expectation.Binding == null ||
                !pendingStateReceivers.TryGetValue(actor,
                    out PendingStateReceiver pending) || pending == null ||
                pending.Request == null ||
                pending.Request.ActorSteamId != actor ||
                !IsCurrentHostPartyInvocation(expectation.Attempt,
                    expectation.Session, actor) ||
                pending.Request.LobbyId != expectation.Binding.LobbyId ||
                pending.Request.HostSteamId != expectation.Binding.HostSteamId ||
                pending.Request.SessionEpoch != expectation.Binding.SessionEpoch ||
                expectation.Binding.WorldGenerationId != expectation.Attempt.WorldGenerationId ||
                expectation.Binding.RequestId != expectation.Attempt.LoadId ||
                SteamP2PManager.Instance?.IsHostCheckpointInvocationCurrent(
                    new CSteamID(actor), expectation.Attempt) != true ||
                !PartyCheckpointConvergenceRegistry.TryGetHostExpectation(
                    expectation.Binding, out PartyCheckpointLoadReceipt receipt,
                    out bool accepted))
                return;
            pending.PartyExpectationBinding = expectation.Binding;
            pending.PartyExpectationPresent = true;
            pending.PartySelectionAccepted = accepted;
            pending.PartyExpectedHeadRevision = receipt.HeadRevision;
            pending.PartyExpectedHeadDigest = receipt.CopyHeadDigest();
            pending.PartyExpectedReceiptDigest = receipt.CopyDigest();
            // A new authenticated readiness request for this exact actor is a new
            // delivery opportunity, not a continuation of the old schedule.
            partyBaselineDeliveries.Reset(actor);
        }

        /// <summary>
        /// Client side: a real authenticated checkpoint offer named a head. The
        /// bounded observer compares it with the last locally installed head and
        /// records AdvanceDetected / Current / CheckpointRequired. The transfer
        /// itself is the recovery; the portable host notice remains unconnected.
        /// </summary>
        internal bool NoteClientPartyCheckpointOffer(ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, ulong actor,
            CampaignRevisionReference reference)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (session == null || attempt == null || reference == null ||
                session.Role != ActorOperationSessionRole.Client ||
                actor != session.LocalActorSteamId ||
                !attempt.MatchesSession(session) || attempt.WorldGenerationId == 0UL ||
                attempt.LoadId == 0UL || !attempt.Contains(actor) ||
                transport == null ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt))
                return false;

            // Offers can arrive before native readiness is published. Bind the
            // already-authenticated session now so the later readiness setup
            // does not reset and erase this exact offer. Reset callbacks may
            // replace the session or attempt, so validate them again before
            // storing any convergence state.
            EnsureStateReceiverSession(transport, session);
            if (!ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(stateReceiverTransport, transport) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !attempt.MatchesSession(session) || !attempt.Contains(actor))
                return false;

            NativeStateReadiness state = nativeStateReadiness;
            var offer = new ClientPartyCheckpointOffer
            {
                Session = session,
                Attempt = attempt,
                Reference = reference
            };
            if (partyTransferOffers.Count >= PartyCheckpointLoadPolicy.MaxActiveMembers &&
                !partyTransferOffers.ContainsKey(actor))
                partyTransferOffers.Clear();
            partyTransferOffers[actor] = offer;
            if (state == null || !ReferenceEquals(stateReceiverSession, session) ||
                state.Request == null || !state.Request.MatchesSession(session) ||
                state.Request.ActorSteamId != actor)
                return true;
            return ApplyClientPartyCheckpointOffer(state, offer, actor);
        }

        private bool ApplyClientPartyCheckpointOffer(NativeStateReadiness state,
            ClientPartyCheckpointOffer offer, ulong actor)
        {
            if (state == null || offer == null || offer.Session == null ||
                offer.Attempt == null || offer.Reference == null || actor == 0UL ||
                !ReferenceEquals(stateReceiverSession, offer.Session) ||
                state.Request == null || !state.Request.MatchesSession(offer.Session) ||
                state.Request.ActorSteamId != actor ||
                !ReferenceEquals(SteamP2PManager.Instance?.WorldEntryAdmissionSession,
                    offer.Session) ||
                !ReferenceEquals(SteamP2PManager.Instance?.ActiveWorldEntryAttempt,
                    offer.Attempt)) return false;
            bool sameObservedOffer = SameClientPartyCheckpointOffer(
                state.PartyObservedOffer as ClientPartyCheckpointOffer, offer);
            state.PartyLoadRequired = true;
            if (!sameObservedOffer && !state.HoldReleased)
                state.PartyLoadComplete = false;
            if (sameObservedOffer)
            {
                state.PartyObservedOffer = offer;
                return true;
            }

            byte[] offerDigest = offer.Reference.GetManifestHash();
            PartyLaterHeadVerdict offerVerdict =
                offer.Reference.Revision < state.PartyAppliedHeadRevision
                    ? PartyLaterHeadVerdict.Ignored
                    : offer.Reference.Revision == state.PartyAppliedHeadRevision
                        ? (state.PartyAppliedHeadDigest != null &&
                           PartyCheckpointLoad.SameBytes(state.PartyAppliedHeadDigest,
                               offerDigest)
                            ? PartyLaterHeadVerdict.Current
                            : PartyLaterHeadVerdict.CheckpointRequired)
                        : PartyLaterHeadVerdict.AdvanceDetected;
            state.PartyLaterHeadVerdict = (byte)offerVerdict;
            state.PartyObservedOffer = offer;
            // An accepted transfer offer is bound to this exact session and load
            // attempt, but it does not consume the host's independent notice
            // sequence. Only authenticated PartyHeadNotice frames advance the
            // later-head observer; otherwise the first host notice can be hidden
            // by the synthetic sequence used to observe this offer.
            if (offerVerdict == PartyLaterHeadVerdict.AdvanceDetected ||
                offerVerdict == PartyLaterHeadVerdict.CheckpointRequired)
                CoopMod.Logger.LogInfo("[PartyCheckpoint] Later host head " +
                    offer.Reference.Revision + " observed from an authenticated transfer (" +
                    offerVerdict + ").");
            return true;
        }

        private static bool SameClientPartyCheckpointOffer(
            ClientPartyCheckpointOffer left, ClientPartyCheckpointOffer right)
        {
            if (left == null || right == null ||
                !ReferenceEquals(left.Session, right.Session) ||
                !ReferenceEquals(left.Attempt, right.Attempt) ||
                left.Reference == null || right.Reference == null ||
                left.Reference.CampaignId != right.Reference.CampaignId ||
                left.Reference.Revision != right.Reference.Revision)
                return false;
            return PartyCheckpointLoad.SameBytes(
                left.Reference.GetManifestHash(),
                right.Reference.GetManifestHash());
        }

        partial void RefreshPartyCheckpointHoldState(NativeStateReadiness state)
        {
            if (state == null) return;
            if (state.Request == null)
            {
                if (state.PartyLoadRequired) state.PartyLoadComplete = false;
                return;
            }
            ActorOperationSessionBinding session = stateReceiverSession;
            SteamP2PManager transport = SteamP2PManager.Instance;
            WorldEntryLoadAttempt attempt = transport?.ActiveWorldEntryAttempt;
            if (session == null || attempt == null ||
                !state.Request.MatchesSession(session) ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession, session) ||
                attempt.WorldGenerationId == 0UL || attempt.LoadId == 0UL)
            {
                if (state.PartyLoadRequired) state.PartyLoadComplete = false;
                return;
            }

            ulong actor = state.Request.ActorSteamId;
            if (!partyTransferOffers.TryGetValue(actor,
                    out ClientPartyCheckpointOffer offer) || offer == null ||
                !ReferenceEquals(offer.Session, session) ||
                !ReferenceEquals(offer.Attempt, attempt))
            {
                if (state.PartyLoadRequired) state.PartyLoadComplete = false;
                return;
            }
            if (!ApplyClientPartyCheckpointOffer(state, offer, actor)) return;
            if (!ReferenceEquals(nativeStateReadiness, state) ||
                !ReferenceEquals(stateReceiverSession, session) ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                state.Request == null || !state.Request.MatchesSession(session) ||
                state.Request.ActorSteamId != actor ||
                !partyTransferOffers.TryGetValue(actor,
                    out ClientPartyCheckpointOffer currentOffer) ||
                !ReferenceEquals(currentOffer, offer) ||
                !ReferenceEquals(state.PartyObservedOffer, offer))
                return;
            if (!PartyCheckpointConvergenceRegistry.TryGetLatestLocalReceipt(
                    session.LobbyId, session.HostSteamId, session.Epoch, actor,
                    out PartyCheckpointConvergenceBinding binding,
                    out PartyCheckpointLoadReceipt receipt) ||
                binding.WorldGenerationId != attempt.WorldGenerationId ||
                binding.RequestId != attempt.LoadId ||
                binding.ActorSteamId != actor ||
                receipt.LocalActor != actor)
                return;

            // An old receipt for this session/attempt does not satisfy a later
            // accepted source. Keep its observer verdict until this exact offered
            // campaign head has been installed by the local owner.
            if (offer.Reference == null ||
                offer.Reference.CampaignId != binding.CampaignId ||
                offer.Reference.Revision != receipt.HeadRevision ||
                !PartyCheckpointLoad.SameBytes(offer.Reference.GetManifestHash(),
                    receipt.CopyHeadDigest()))
                return;

            // A later notice may still be pending. It cannot revoke this exact
            // accepted-source installation proof; it only keeps its independent
            // metadata recovery episode open until an exact later head is installed.
            bool wasRequired = state.PartyLoadRequired;
            state.PartyLoadRequired = true;
            state.PartyLoadComplete = true;
            bool receiptCoversRecoveryTarget = state.PartyRecoveryRequired &&
                PartyReceiptCoversNoticedHead(receipt,
                    state.PartyRecoveryTargetRevision,
                    state.PartyRecoveryTargetDigest);
            if (receiptCoversRecoveryTarget)
                ClearClientPartyRecovery(state);
            else if (state.PartyRecoveryRequired &&
                (state.PartyRecoveryRevision == 0UL ||
                 state.PartyRecoveryDigest == null))
            {
                // A notice can arrive before the accepted native receipt is
                // available. Use this exact local installation as the recovery
                // source, retaining the noticed target and any retry budget.
                if (state.PartyAppliedHeadRevision != 0UL &&
                    state.PartyAppliedHeadDigest != null)
                {
                    state.PartyRecoveryRevision = state.PartyAppliedHeadRevision;
                    state.PartyRecoveryDigest =
                        (byte[])state.PartyAppliedHeadDigest.Clone();
                }
                else
                {
                    state.PartyRecoveryRevision = receipt.HeadRevision;
                    state.PartyRecoveryDigest = receipt.CopyHeadDigest();
                }
            }

            bool receiptPreservesMetadataLane =
                receipt.HeadRevision > state.PartyAppliedHeadRevision ||
                (receipt.HeadRevision == state.PartyAppliedHeadRevision &&
                 (state.PartyAppliedHeadDigest == null ||
                  PartyCheckpointLoad.SameBytes(state.PartyAppliedHeadDigest,
                      receipt.CopyHeadDigest())));
            if (!receiptPreservesMetadataLane)
            {
                // The native hold is complete, but a newer metadata baseline
                // already owns the convergence lane and its confirmation.
                if (!wasRequired)
                    CoopMod.Logger.LogInfo("[PartyCheckpoint] The local full-party " +
                        "checkpoint receipt is now required by the joining hold at " +
                        "revision " + receipt.HeadRevision + ".");
                return;
            }

            state.PartyAppliedHeadRevision = receipt.HeadRevision;
            state.PartyAppliedHeadDigest = receipt.CopyHeadDigest();
            if (!state.PartyRecoveryRequired)
            {
                state.PartyLaterHeadVerdict = (byte)PartyLaterHeadVerdict.Current;
                state.PartyHeadObserver = null;
            }
            state.PartyObservedOffer = offer;
            // The local receipt above is the install proof the hold needs and it
            // stays that. The host's party receipt for this same head, once taken
            // from an authenticated delivery, is the agreement the host waits
            // for: its bytes differ whenever the party is wider than this load's
            // own roster. Putting the local receipt back here would swap the two
            // confirmations on every pass of the hold.
            bool hostReceiptHeld = partyHeldReceiptFromHost &&
                TryGetHeldClientPartyReceipt(state,
                    out PartyCheckpointLoadReceipt hostReceipt) &&
                hostReceipt.LocalActor == actor &&
                hostReceipt.HeadRevision == receipt.HeadRevision &&
                PartyCheckpointLoad.SameBytes(hostReceipt.CopyHeadDigest(),
                    receipt.CopyHeadDigest());
            if (!hostReceiptHeld)
            {
                HoldClientPartyReceipt(state, receipt, fromHost: false);
                SetClientPartyConfirmation(state, receipt);
                var laneEpoch = new ReplicationEpoch(offer.Session.Epoch,
                    offer.Attempt.WorldGenerationId, offer.Attempt.LoadId);
                var lane = new PartyConvergenceLane();
                if (lane.TryBeginBaseline(laneEpoch, receipt, receipt.CopyHeadDigest(),
                        out _) && lane.CompleteBaseline(laneEpoch, receipt.HeadRevision))
                {
                    while (lane.TryDequeueReplay(out _)) { }
                    state.PartyLane = lane;
                }
            }
            if (!wasRequired)
                CoopMod.Logger.LogInfo("[PartyCheckpoint] The local full-party " +
                    "checkpoint receipt is now required by the joining hold at " +
                    "revision " + receipt.HeadRevision + ".");
        }

        private static bool IsCurrentHostPartyInvocation(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session,
            ulong actor)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null && attempt != null && session != null &&
                session.Role == ActorOperationSessionRole.Host &&
                actor != 0UL && actor != session.HostSteamId &&
                attempt.Contains(actor) && attempt.MatchesSession(session) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                transport.IsCurrentWorldEntryAdmissionSession(session) &&
                transport.IsHostCheckpointInvocationCurrent(new CSteamID(actor),
                    attempt);
        }
    }
}
