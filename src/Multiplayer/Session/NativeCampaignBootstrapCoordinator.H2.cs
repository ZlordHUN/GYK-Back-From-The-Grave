using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        internal sealed partial class Attempt
        {
            private int nativeH2Started;
            private int nativeH2Published;
            private readonly object nativeH2Owner = new object();
            private NativeBootstrapH2Publication.NativeBootstrapH1BootstrapFacts nativeH2Facts;
            private JoinerProfileManager.NativeBootstrapVerifiedHostRecipe
                nativeH2VerifiedRecipe;
            private CheckpointPublicationReservation nativeH2Reservation;
            private NativeBootstrapEnrollmentCoordinator.HostEnrollment nativeH2Enrollment;
            private NativeBootstrapH2PublicationReceipt nativeH2Receipt;
            private CampaignRevisionReference nativeH2CommittedReference;
            private ActiveCampaignSelectionRecord nativeH2Selection;
            private CheckpointNativeMaterializationIntentOwner nativeH2IntentOwner;
            private NativePayloadOwner nativeH2PayloadOwner;
            private NativeBootstrapH1StorageIdentitySnapshot nativeH2Identity;
            private int nativeH2IdentityCaptured;
            private readonly Dictionary<ulong, NativeBootstrapH2EntrantAdmission>
                nativeH2Admissions = new Dictionary<ulong, NativeBootstrapH2EntrantAdmission>();

            /// <summary>
            /// The durably committed H2, set as soon as the commit is known
            /// even when the committed revision could not be reopened.
            /// </summary>
            internal CampaignRevisionReference NativeBootstrapH2Reference =>
                Volatile.Read(ref nativeH2CommittedReference);
            internal NativeBootstrapH2PublicationReceipt NativeBootstrapH2Receipt =>
                nativeH2Receipt;
            internal ActiveCampaignSelectionRecord NativeBootstrapH2Selection =>
                nativeH2Selection;
            internal bool IsNativeBootstrapH2Published =>
                Volatile.Read(ref nativeH2Published) == 1;

            partial void BeginNativeBootstrapH2AfterH1(NativePayloadOwner owner,
                ref bool continued)
            {
                continued = TryBeginNativeBootstrapH2(owner);
            }

            partial void DisposeNativeBootstrapH2Resources()
            {
                NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment =
                    Interlocked.Exchange(ref nativeH2Enrollment, null);
                // Tell every entrant the exact enrollment ended; the failure
                // callback is a no-op for this already retired Attempt.
                if (enrollment != null)
                    NativeBootstrapEnrollmentCoordinator.FailHost(enrollment,
                        "the host bootstrap Attempt retired",
                        NativeBootstrapEnrollmentRefusal.AttemptRetired);
                // The recipe is bound to the H1-owned fresh source, which
                // the H1 resource disposal closes; nothing else is owned here.
                nativeH2VerifiedRecipe = null;
                // The durable H2 reference and selection stay recorded; only
                // the reopened live snapshot is closed with the Attempt.
                try { nativeH2Receipt?.Dispose(); }
                catch (Exception) { }
            }

            /// <summary>
            /// The live H2 owner for frequent callbacks (storage streams,
            /// admission, the enrollment pump): this exact Attempt is unretired
            /// and the H1 identity captured when H2 began (Steam actor, live
            /// cohort, account folder, target, frozen native state) is
            /// unchanged. Like H1's active storage fence it skips the costly
            /// serializer-probe proof, which
            /// <see cref="IsNativeBootstrapH2OwnerFullyCurrent"/> adds at every
            /// H2 phase boundary. The H1 namespace claim is checked separately
            /// by every H2 storage fence.
            /// </summary>
            internal bool IsNativeBootstrapH2OwnerCurrent()
            {
                NativePayloadOwner owner = nativeH2PayloadOwner;
                try
                {
                    if (Volatile.Read(ref retired) != 0 || owner == null ||
                        Volatile.Read(ref nativeH2IdentityCaptured) == 0 ||
                        !ReferenceEquals(nativePayloadOwner, owner) ||
                        nativeH1Receipt == null)
                        return false;
                    NativeBootstrapH1StorageIdentitySnapshot identity = nativeH2Identity;
                    return identity.IsCurrentIdentity(this) &&
                        IsNativePayloadOwnerActiveCurrent(owner, identity.Save,
                            identity.Inventory, requireEncoderEvidence: false,
                            verifyPatchGraph: false) &&
                        identity.IsCurrentIdentity(this) &&
                        Volatile.Read(ref retired) == 0;
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// The full H2 owner proof for phase boundaries: the frequent
            /// check above plus the captured H1 serializer-probe proof.
            /// </summary>
            private bool IsNativeBootstrapH2OwnerFullyCurrent()
            {
                try
                {
                    return IsNativeBootstrapH2OwnerCurrent() &&
                        nativeH2Identity.IsCurrentFull(this) &&
                        IsNativeBootstrapH2OwnerCurrent();
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// The post-commit H2 owner, which fences the published enrollment's
            /// notices and acknowledgements once H2 is durable: this Attempt
            /// has not failed and the exact host world-entry session, lobby
            /// and authenticated local host actor are unchanged. The frozen
            /// live cohort is deliberately not part of it: H2 already contains
            /// every accepted entrant, so a later departure is host-local.
            /// </summary>
            internal bool IsNativeBootstrapH2PostCommitCurrent()
            {
                try
                {
                    return Volatile.Read(ref retired) == 0 &&
                        Volatile.Read(ref nativeH2CommittedReference) != null &&
                        transport != null && session != null && lobby != null &&
                        ReferenceEquals(SteamP2PManager.Instance, transport) &&
                        ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                        transport.IsCurrentWorldEntryAdmissionSession(session) &&
                        ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                        lobby.IsInLobby && lobby.IsHost && lobbyId != 0UL &&
                        lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                        session.Role == ActorOperationSessionRole.Host &&
                        session.LocalActorSteamId != 0UL &&
                        session.LocalActorSteamId == session.HostSteamId &&
                        session.LobbyId == lobbyId &&
                        ActorOperationSession.TryGetCurrent(session.LobbyId,
                            session.LocalActorSteamId, session.HostSteamId,
                            out ActorOperationSessionBinding currentSession, out _) &&
                        ReferenceEquals(currentSession, session) &&
                        Volatile.Read(ref retired) == 0;
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// The full post-commit proof for host-local steps after H2 is
            /// durable: the session-level post-commit fence, the captured H1
            /// identity and serializer-probe proof (frozen native state), and
            /// the unchanged account save folder, without the live cohort.
            /// </summary>
            private bool IsNativeBootstrapH2PostCommitFullyCurrent()
            {
                try
                {
                    return IsNativeBootstrapH2PostCommitCurrent() &&
                        Volatile.Read(ref nativeH2IdentityCaptured) != 0 &&
                        nativeH2Identity.IsCurrentFull(this) &&
                        string.Equals(PlatformSpecific.GetSaveFolder(), saveFolder,
                            StringComparison.Ordinal) &&
                        IsNativeBootstrapH2PostCommitCurrent();
                }
                catch (Exception) { return false; }
            }

            private enum NativeBootstrapH2CommitOutcome
            {
                NotCommitted,
                Committed,
                Uncertain
            }

            /// <summary>
            /// Starts H2 immediately after the exact H1 was published and
            /// reopened. It reads the committed H1 facts, proves this host's
            /// live fresh recipe reproduces the committed H1 host body, and
            /// reserves the H2 Continue operation. A solo roster publishes H2 at
            /// once; otherwise every accepted entrant is prepared over opcode
            /// 127 and H2 is published only after all are strictly admitted.
            /// Native completion stays held throughout.
            /// </summary>
            internal bool TryBeginNativeBootstrapH2(NativePayloadOwner owner)
            {
                if (Interlocked.CompareExchange(ref nativeH2Started, 1, 0) != 0)
                    return Fail("the native bootstrap H2 transition ran more than once");
                NativeBootstrapH1PublicationReceipt h1 = nativeH1Receipt;
                NativeBootstrapH1Namespace ns = nativeH1Namespace;
                if (owner == null || h1 == null || ns == null || profiles == null ||
                    session == null || loadAttempt == null || transport == null ||
                    !ReferenceEquals(nativePayloadOwner, owner))
                    return Fail("the exact committed H1 owner was unavailable for H2");
                nativeH2PayloadOwner = owner;
                NativeSaveStepTimer step = NativeSaveStepTimer.Start(
                    "H2 begin owner identity", "Preparing The Keeper's Data");
                var identity = new NativeBootstrapH1StorageIdentitySnapshot(this, owner);
                if (!identity.IsCurrentFull(this))
                    return Fail("the native H1 owner changed before H2 could begin");
                nativeH2Identity = identity;
                Volatile.Write(ref nativeH2IdentityCaptured, 1);
                if (!IsNativeBootstrapH2OwnerFullyCurrent())
                    return Fail("the native H1 owner changed before H2 could begin");

                ICheckpointPublicationFiles files =
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                Func<bool> live = IsNativeBootstrapH2OwnerCurrent;
                step.Restart("H2 read committed H1 facts", "Preparing The Keeper's Data");
                if (!NativeBootstrapH2Publication.TryReadH1BootstrapFacts(ns, h1.Reference,
                        files, live,
                        out NativeBootstrapH2Publication.NativeBootstrapH1BootstrapFacts facts,
                        out string refusal) || facts == null ||
                    facts.HostSteamId != session.HostSteamId ||
                    facts.BootstrapId != ns.BootstrapId || !live())
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the committed H1 facts did not match this host Attempt" : refusal);
                nativeH2Facts = facts;

                // The recipe comes from the exact fresh source H1's native
                // inventory was validated against; no second kernel is built
                // while native completion is held.
                NativeFreshPersonalStateSource source = nativeH1FreshSource;
                step.Restart("H2 capture fresh personal recipe", "Preparing The Keeper's Data");
                if (source == null || !source.IsStillCurrent() ||
                    !source.TryCaptureRecipe(out NativeFreshPersonalRecipe recipe) ||
                    recipe == null || !live())
                    return Fail("the exact H1 fresh personal-state recipe was unavailable for H2");

                // Entrant admission requires the verified recipe, which only
                // this proof against the committed H1 host body can mint.
                step.Restart("H2 verify host recipe", "Preparing The Keeper's Data");
                if (!profiles.TryVerifyNativeBootstrapRecipeReproducesHostBody(recipe,
                        facts, live,
                        out JoinerProfileManager.NativeBootstrapVerifiedHostRecipe verified,
                        out refusal) || verified == null || !live())
                    return Fail(string.IsNullOrEmpty(refusal)
                        ? "the H2 owner changed while verifying the host recipe" : refusal);
                nativeH2VerifiedRecipe = verified;

                // H2's selection does not exist yet. Seal the exact expected
                // generation-one selection before the reservation so a crash
                // after the H2 commit but before selection can be recovered.
                CheckpointNativeMaterializationIntentOwner intentOwner = null;
                if (!NativeBootstrapH2Publication.TryCreateExpectedLocalSelection(ns,
                        h1.Anchor, out ActiveCampaignSelectionRecord expectedSelection) ||
                    expectedSelection == null ||
                    !CheckpointNativeMaterializationIntentOwner.TryCreateContinue(
                        ns.CatalogRoot, ns.StoreRoot, saveFolder, ns.StoreId,
                        expectedSelection, out intentOwner) || intentOwner == null)
                    return Fail("the H2 native-slot recovery intent could not be set up");
                nativeH2IntentOwner = intentOwner;

                step.Restart("H2 reserve Continue operation", "Preparing The Keeper's Data");
                if (!NativeBootstrapH2Publication.TryReserve(ns, h1.Reference,
                        Guid.NewGuid(), Guid.NewGuid(), files, live,
                        out CheckpointPublicationReservation reservation) ||
                    reservation == null || !IsNativeBootstrapH2OwnerFullyCurrent())
                    return Fail("the exact H2 Continue operation could not be reserved");
                nativeH2Reservation = reservation;

                ulong[] roster = facts.CopyRoster();
                if (roster.Length == 1)
                {
                    step.Restart("H2 commit solo roster", "Writing The World Checkpoint");
                    if (TryCommitNativeBootstrapH2(
                            Array.Empty<NativeBootstrapH2EntrantAdmission>(), nativeH2Owner,
                            out string commitFailure) != NativeBootstrapH2CommitOutcome.Committed ||
                        !string.IsNullOrEmpty(commitFailure))
                        return Fail(commitFailure);
                    step.Restart("H2 select committed campaign", "Finishing The World Setup");
                    if (!TrySelectCommittedNativeBootstrapH2(out commitFailure))
                        return Fail(commitFailure);
                    step.Restart("H2 publish continuation", "Finishing The World Setup");
                    bool soloContinued = true;
                    AfterNativeBootstrapH2Published(ref soloContinued);
                    step.Dispose();
                    return soloContinued;
                }

                step.Restart("H2 begin entrant enrollment", "Preparing The Keeper's Data");
                INativeBootstrapEnrollmentTransport enrollmentTransport =
                    transport.CreateNativeBootstrapEnrollmentTransport(session);
                if (enrollmentTransport == null ||
                    !NativeBootstrapEnrollmentAttempt.TryCreate(lobbyId,
                        session.HostSteamId, session.Epoch, worldGenerationId,
                        loadAttempt.LoadId, roster,
                        out NativeBootstrapEnrollmentAttempt enrollmentAttempt))
                    return Fail("the exact H2 enrollment transport or attempt was unavailable");

                var request = new NativeBootstrapEnrollmentCoordinator.HostRequest
                {
                    Attempt = enrollmentAttempt,
                    BootstrapId = facts.BootstrapId,
                    H1Reference = facts.H1Reference,
                    X = facts.X,
                    Y = facts.Y,
                    Z = facts.Z,
                    IsOwnerCurrent = IsNativeBootstrapH2OwnerCurrent,
                    Transport = enrollmentTransport,
                    Admit = AdmitNativeBootstrapH2Entrant,
                    OnAllAdmitted = OnNativeBootstrapH2EntrantsAdmitted,
                    IsRecipientCurrent = IsNativeBootstrapEnrollmentRecipientCurrent,
                    OnFailure = (enrollment, reason) =>
                    {
                        if (Volatile.Read(ref retired) == 0)
                            Fail("native bootstrap H2 enrollment failed: " + reason);
                    },
                    // H2 already contains every admitted entrant, so a later
                    // refusal is host-local information, not a failure.
                    OnEntrantRefusedAfterAdmission = (enrollment, entrant, code) =>
                    {
                        try
                        {
                            CoopMod.Logger.LogWarning("[NativeBootstrap] Entrant " + entrant +
                                " ended its local H2 enrollment after admission: " + code);
                        }
                        catch (Exception) { }
                    }
                };
                if (!NativeBootstrapEnrollmentCoordinator.TryBeginHost(request,
                        Time.realtimeSinceStartup,
                        out NativeBootstrapEnrollmentCoordinator.HostEnrollment begun,
                        out string enrollmentError) || begun == null)
                    return Fail("native bootstrap H2 enrollment could not begin: " +
                        enrollmentError);
                nativeH2Enrollment = begun;
                step.Dispose();
                return true;
            }

            /// <summary>
            /// Session identifiers go only to compatibility-validated peers still
            /// in the exact lobby.
            /// </summary>
            private bool IsNativeBootstrapEnrollmentRecipientCurrent(ulong peer)
            {
                try
                {
                    SteamP2PManager manager = transport;
                    SteamLobbyManager currentLobby = lobby;
                    return peer != 0UL && manager != null && currentLobby != null &&
                        ReferenceEquals(SteamP2PManager.Instance, manager) &&
                        ReferenceEquals(SteamLobbyManager.Instance, currentLobby) &&
                        manager.IsCurrentLobbyMember(new CSteamID(peer)) &&
                        currentLobby.IsPeerCompatibilityValidated(new CSteamID(peer));
                }
                catch (Exception) { return false; }
            }

            private bool AdmitNativeBootstrapH2Entrant(
                NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment,
                ulong entrantSteamId, byte[] uploadedBody,
                out INativeBootstrapEntrantAdmission admission, out string refusal)
            {
                admission = null;
                refusal = "the H2 entrant admission owner is unavailable";
                JoinerProfileManager.NativeBootstrapVerifiedHostRecipe verified =
                    nativeH2VerifiedRecipe;
                if (enrollment == null || verified == null || profiles == null ||
                    !IsNativeBootstrapH2OwnerCurrent() ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !verified.IsCurrentFor(profiles))
                {
                    // The host side changed, not the entrant's body: end the
                    // enrollment as retired rather than as a rejected profile.
                    NativeBootstrapEnrollmentCoordinator.FailHost(enrollment,
                        "the host H2 admission owner changed before admission",
                        NativeBootstrapEnrollmentRefusal.AttemptRetired);
                    return false;
                }
                // Bind to this enrollment's own token so no admission from any
                // other enrollment can satisfy its publication.
                if (!profiles.TryAdmitNativeBootstrapH2EntrantProfile(verified,
                        enrollment.AdmissionOwner, entrantSteamId, uploadedBody,
                        IsNativeBootstrapH2OwnerCurrent,
                        out NativeBootstrapH2EntrantAdmission concrete, out refusal) ||
                    concrete == null)
                    return false;
                lock (nativeH2Admissions)
                {
                    if (nativeH2Admissions.ContainsKey(entrantSteamId))
                    {
                        refusal = "the entrant was already admitted";
                        return false;
                    }
                    nativeH2Admissions.Add(entrantSteamId, concrete);
                }
                admission = concrete;
                return true;
            }

            /// <summary>
            /// Runs once from the enrollment pump after every entrant was
            /// strictly admitted. It commits H2 from the exact retained
            /// admissions and announces it at once; only then do the host-local
            /// selection and native-release steps run. A failure before commit
            /// refuses every entrant; a failure after commit is host-local and
            /// never reaches entrants as a pre-commit refusal.
            /// </summary>
            private void OnNativeBootstrapH2EntrantsAdmitted(
                NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment)
            {
                if (enrollment == null || !ReferenceEquals(enrollment, nativeH2Enrollment))
                    return;
                IReadOnlyList<INativeBootstrapEntrantAdmission> tokens =
                    enrollment.CopyAdmissions();
                var admissions = new List<NativeBootstrapH2EntrantAdmission>();
                lock (nativeH2Admissions)
                {
                    if (tokens == null || tokens.Count != nativeH2Admissions.Count)
                    {
                        NativeBootstrapEnrollmentCoordinator.FailHost(enrollment,
                            "the admitted entrant set did not match its retained receipts",
                            NativeBootstrapEnrollmentRefusal.PublicationFailed);
                        return;
                    }
                    for (int i = 0; i < tokens.Count; i++)
                    {
                        if (tokens[i] == null ||
                            !nativeH2Admissions.TryGetValue(tokens[i].OwnerSteamId,
                                out NativeBootstrapH2EntrantAdmission concrete) ||
                            !ReferenceEquals(concrete, tokens[i]))
                        {
                            NativeBootstrapEnrollmentCoordinator.FailHost(enrollment,
                                "an admitted entrant token was not its exact retained receipt",
                                NativeBootstrapEnrollmentRefusal.PublicationFailed);
                            return;
                        }
                        admissions.Add(concrete);
                    }
                }

                string failure;
                NativeBootstrapH2CommitOutcome outcome;
                using (NativeSaveStepTimer.Start("H2 commit admitted entrants", "Writing The World Checkpoint"))
                {
                    outcome = TryCommitNativeBootstrapH2(admissions,
                        enrollment.AdmissionOwner, out failure);
                }
                if (outcome == NativeBootstrapH2CommitOutcome.NotCommitted)
                {
                    // Nothing was committed and H1 remains the head: entrants
                    // are told first, then the failure callback fails this
                    // Attempt.
                    NativeBootstrapEnrollmentCoordinator.FailHost(enrollment, failure,
                        NativeBootstrapEnrollmentRefusal.PublicationFailed);
                    return;
                }
                if (outcome == NativeBootstrapH2CommitOutcome.Uncertain)
                {
                    // A later recovery may still complete or roll back H2, so
                    // entrants get neither a notice nor a refusal; their own
                    // deadlines end their wait.
                    NativeBootstrapEnrollmentCoordinator.RetireHost(enrollment);
                    Fail("the H2 commit outcome is uncertain: " + failure);
                    return;
                }
                // H2 is durable from here: announce it before any host-local
                // step can fail.
                CampaignRevisionReference committed =
                    Volatile.Read(ref nativeH2CommittedReference);
                if (committed == null ||
                    !NativeBootstrapEnrollmentCoordinator.TryAnnouncePublished(enrollment,
                        committed, IsNativeBootstrapH2PostCommitCurrent,
                        Time.realtimeSinceStartup))
                {
                    Fail(string.IsNullOrEmpty(failure)
                        ? "the committed H2 could not be announced to its entrants"
                        : failure);
                    return;
                }
                // The entrants' replica roster is frozen at the commit, before any
                // transfer of H2 can be offered. A refusal changes nothing about the
                // durable H2.
                HostReplicaAckProduction.FreezeCommitted(nativeH1Namespace.StoreRoot,
                    committed, session, enrollment.Attempt.CopyRoster(), "H2");
                if (!string.IsNullOrEmpty(failure) ||
                    !TrySelectCommittedNativeBootstrapH2(out failure))
                {
                    Fail(failure);
                    return;
                }
                bool continued = true;
                AfterNativeBootstrapH2Published(ref continued);
                if (!continued && Volatile.Read(ref retired) == 0)
                    Fail(nativeBootstrapFailureReason ??
                        "the published H2 could not continue native release");
            }

            /// <summary>
            /// Publishes the exact H2 and classifies the durable outcome. A
            /// committed H2 records its reference before anything else; if the
            /// committed revision could not be reopened under the pre-commit
            /// fence it is reopened under the post-commit fence. It never
            /// retires the Attempt: callers decide how a failure is reported.
            /// A committed outcome may still carry a host-local failure.
            /// </summary>
            private NativeBootstrapH2CommitOutcome TryCommitNativeBootstrapH2(
                IReadOnlyList<NativeBootstrapH2EntrantAdmission> admissions,
                object exactOwner, out string failure)
            {
                failure = "the exact H2 publication inputs changed before publication";
                NativeBootstrapH1PublicationReceipt h1 = nativeH1Receipt;
                NativeBootstrapH1Namespace ns = nativeH1Namespace;
                CheckpointPublicationReservation reservation = nativeH2Reservation;
                if (h1 == null || ns == null || reservation == null || admissions == null ||
                    exactOwner == null || nativeH2Receipt != null ||
                    Volatile.Read(ref nativeH2CommittedReference) != null ||
                    Volatile.Read(ref nativeH2Published) != 0 ||
                    !IsNativeBootstrapH2OwnerFullyCurrent())
                    return NativeBootstrapH2CommitOutcome.NotCommitted;

                ICheckpointPublicationFiles files =
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                Func<bool> live = IsNativeBootstrapH2OwnerCurrent;
                CheckpointNativeMaterializationIntentOwner intentOwner = nativeH2IntentOwner;
                if (intentOwner == null)
                {
                    failure = "the H2 native-slot recovery intent was unavailable";
                    return NativeBootstrapH2CommitOutcome.NotCommitted;
                }
                NativeBootstrapH2Publication.TryPublishWithIntent(ns, h1.Reference,
                    reservation, admissions, exactOwner, files, live, intentOwner,
                    out NativeBootstrapH2PublicationReceipt receipt,
                    out CampaignRevisionReference committed, out bool uncertain,
                    out string refusal);
                if (committed == null)
                {
                    receipt?.Dispose();
                    failure = string.IsNullOrEmpty(refusal)
                        ? "the exact H2 could not be published" : refusal;
                    return uncertain ? NativeBootstrapH2CommitOutcome.Uncertain
                        : NativeBootstrapH2CommitOutcome.NotCommitted;
                }
                if (Interlocked.CompareExchange(ref nativeH2CommittedReference, committed,
                        null) != null)
                {
                    receipt?.Dispose();
                    failure = "the exact native bootstrap H2 commit was recorded more than once";
                    return NativeBootstrapH2CommitOutcome.Committed;
                }

                failure = string.Empty;
                // The publisher's receipt reads through the frozen-cohort
                // fence. Hold exactly one receipt, reopened under the
                // post-commit owner, so its snapshot stays readable however
                // the commit was reached.
                receipt?.Dispose();
                receipt = null;
                string reopenRefusal;
                bool reopened;
                using (NativeSaveStepTimer.Start("H2 reopen committed revision", "Finishing The World Setup"))
                {
                    reopened = NativeBootstrapH2Publication.TryReopenCommitted(ns,
                        h1.Reference, files, IsNativeBootstrapH2PostCommitCurrent,
                        out receipt, out reopenRefusal) && receipt != null;
                }
                if (!reopened)
                {
                    receipt?.Dispose();
                    receipt = null;
                    failure = "the committed H2 could not be reopened: " +
                        (string.IsNullOrEmpty(reopenRefusal) ? refusal : reopenRefusal);
                }
                if (receipt != null && !receipt.Reference.Equals(committed))
                {
                    receipt.Dispose();
                    receipt = null;
                    failure = "the reopened H2 was not the exact committed revision";
                }
                if (receipt != null &&
                    Interlocked.CompareExchange(ref nativeH2Receipt, receipt, null) != null)
                {
                    receipt.Dispose();
                    failure = "the exact native bootstrap H2 receipt was installed more than once";
                }
                if (Volatile.Read(ref retired) != 0 && string.IsNullOrEmpty(failure))
                    failure = "the host bootstrap Attempt retired during H2 publication";
                return NativeBootstrapH2CommitOutcome.Committed;
            }

            /// <summary>
            /// Host-local step after a durable H2: the one-time local selection
            /// by the exact H1 anchor and the full owner proof. A failure here
            /// never affects the durable H2 or the entrants' outcome.
            /// </summary>
            private bool TrySelectCommittedNativeBootstrapH2(out string failure)
            {
                failure = "the committed H2 was unavailable for local selection";
                NativeBootstrapH1PublicationReceipt h1 = nativeH1Receipt;
                NativeBootstrapH1Namespace ns = nativeH1Namespace;
                NativeBootstrapH2PublicationReceipt receipt = nativeH2Receipt;
                if (h1 == null || ns == null || receipt == null ||
                    Volatile.Read(ref nativeH2Published) != 0 ||
                    Volatile.Read(ref retired) != 0)
                    return false;
                ICheckpointPublicationFiles files =
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
                // Selection is host-local and follows the post-commit owner: a
                // departure after commit must not abort a durable outcome.
                string refusal = string.Empty;
                ActiveCampaignSelectionRecord selection = null;
                bool selected;
                using (NativeSaveStepTimer.Start("H2 select committed campaign", "Finishing The World Setup"))
                {
                    selected = IsNativeBootstrapH2PostCommitFullyCurrent() &&
                        NativeBootstrapH2Publication.TrySelectLocalCampaign(ns, h1.Anchor,
                            receipt, files, IsNativeBootstrapH2PostCommitCurrent,
                            out selection, out refusal) && selection != null;
                }
                if (!selected)
                {
                    failure = string.IsNullOrEmpty(refusal)
                        ? "the published H2 campaign could not be selected locally" : refusal;
                    return false;
                }
                if (!IsNativeBootstrapH2PostCommitFullyCurrent())
                {
                    failure = "the native H2 owner changed after exact publication and selection";
                    return false;
                }
                nativeH2Selection = selection;
                Volatile.Write(ref nativeH2Published, 1);
                failure = string.Empty;
                return true;
            }

            // Implemented by the H2 native-release partial. Until it exists the
            // published H2 Attempt keeps the original native completion held.
            partial void AfterNativeBootstrapH2Published(ref bool continued);
        }
    }
}
