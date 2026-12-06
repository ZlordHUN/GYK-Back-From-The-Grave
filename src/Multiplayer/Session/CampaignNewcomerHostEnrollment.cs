using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host side of the never-enrolled route for one host start of an existing
    /// typed campaign. It runs in the lobby before GAME_START, with the start's
    /// single reserved world-entry attempt.
    /// <list type="number">
    /// <item>Detect: the selected slot's current receipt names the exact
    /// selection, store, generation and head. The newcomer facts minted from
    /// that committed head supply the base, the keeper's-house start point
    /// and the never-enrolled members to every later step.</item>
    /// <item>Enroll: an opcode-127 newcomer enrollment prepares exactly those
    /// members. Each upload is admitted by byte-equal re-derivation from this
    /// host's live fresh recipe at the start point.</item>
    /// <item>Publish: the next continuation under the start's owner fence.
    /// Once it is durable, the published notice goes out at once, then the
    /// same slot is re-materialized and its receipt swapped for the new one
    /// under a post-commit storage fence that no longer depends on the start's
    /// authority or roster.</item>
    /// <item>Resume: the caller's continuation receives the new receipt and
    /// continues the start exactly as for a campaign where everyone is
    /// enrolled.</item>
    /// </list>
    /// Any failure ends the start before GAME_START, and the caller closes the
    /// lobby while it is still this start's, because an attempt reservation is
    /// one-shot per session. Newcomers are refused only while nothing is
    /// committed; after a commit, or an uncertain outcome, they receive no
    /// refusal. The owner fence fails as soon as the start's authority, the
    /// attempt (including its exact roster), the lobby or the session changes.
    /// </summary>
    internal sealed class CampaignNewcomerHostEnrollment
    {
        private static readonly object Gate = new object();
        private static CampaignNewcomerHostEnrollment active;

        private readonly SteamP2PManager transport;
        private readonly SteamLobbyManager lobby;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly SaveSlotData slot;
        private readonly string nativeSaveFolder;
        private readonly CheckpointNativeMaterializationReadReceipt baseSlot;
        private readonly CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts;
        private readonly JoinerProfileManager profiles;
        private readonly Func<bool> startOwnerCurrent;
        private readonly Action<CheckpointNativeMaterializationReadReceipt> onPublished;
        private readonly Action<string, bool> onFailed;
        private NativeFreshPersonalStateSource freshSource;
        private NativeFreshPersonalRecipe recipe;
        private NativeBootstrapEnrollmentCoordinator.HostEnrollment enrollment;
        private CheckpointPublicationReservation reservation;
        private string refusalReason;
        // Set before the publication is attempted: from then on a failure may already be
        // durable, so the caller must not treat the start as free to continue.
        private bool mayHaveCommitted;
        private int finished;

        private CampaignNewcomerHostEnrollment(SteamP2PManager transport,
            SteamLobbyManager lobby, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, SaveSlotData slot, string nativeSaveFolder,
            CheckpointNativeMaterializationReadReceipt baseSlot,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            JoinerProfileManager profiles, Func<bool> startOwnerCurrent,
            Action<CheckpointNativeMaterializationReadReceipt> onPublished,
            Action<string, bool> onFailed)
        {
            this.transport = transport;
            this.lobby = lobby;
            this.session = session;
            this.attempt = attempt;
            this.slot = slot;
            this.nativeSaveFolder = nativeSaveFolder;
            this.baseSlot = baseSlot;
            this.facts = facts;
            this.profiles = profiles;
            this.startOwnerCurrent = startOwnerCurrent;
            this.onPublished = onPublished;
            this.onFailed = onFailed;
        }

        internal static bool IsActive
        {
            get { lock (Gate) return active != null; }
        }

        /// <summary>
        /// Begins a newcomer enrollment for the facts the caller detected from
        /// <paramref name="baseSlot"/>. Returns false, with a refusal, when it
        /// cannot begin; nothing durable has happened then.
        /// </summary>
        internal static bool TryBegin(SteamP2PManager transport, SteamLobbyManager lobby,
            ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt,
            SaveSlotData slot, string nativeSaveFolder,
            CheckpointNativeMaterializationReadReceipt baseSlot,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            Func<bool> startOwnerCurrent,
            Action<CheckpointNativeMaterializationReadReceipt> onPublished,
            Action<string, bool> onFailed, out string refusal)
        {
            refusal = "the newcomer enrollment could not begin";
            JoinerProfileManager profiles = JoinerProfileManager.Instance;
            if (transport == null || lobby == null || session == null || attempt == null ||
                slot == null || string.IsNullOrEmpty(nativeSaveFolder) || baseSlot == null ||
                facts == null || facts.NewcomerCount == 0 || profiles == null ||
                startOwnerCurrent == null || onPublished == null || onFailed == null ||
                session.Role != ActorOperationSessionRole.Host || attempt.IsNewGame ||
                !attempt.MatchesSession(session))
                return false;
            ulong[] roster = facts.CopyRoster();
            if (roster.Length != attempt.Roster.Count) return false;
            for (int i = 0; i < roster.Length; i++)
                if (roster[i] != attempt.Roster[i]) return false;

            var created = new CampaignNewcomerHostEnrollment(transport, lobby, session,
                attempt, slot, nativeSaveFolder, baseSlot, facts, profiles,
                startOwnerCurrent, onPublished, onFailed);
            lock (Gate)
            {
                if (active != null)
                {
                    refusal = "another newcomer enrollment is still running";
                    return false;
                }
                active = created;
            }
            if (!created.TryStart(out refusal))
            {
                created.Release();
                return false;
            }
            return true;
        }

        private bool TryStart(out string refusal)
        {
            refusal = "the newcomer enrollment could not begin";
            if (!IsOwnerCurrent())
            {
                refusal = "the host start changed before the newcomer enrollment began";
                return false;
            }
            if (!NativeFreshPersonalStateProducer.TryCreate(out freshSource,
                    out string sourceError) || freshSource == null ||
                !freshSource.TryCaptureRecipe(out recipe) || recipe == null ||
                !IsOwnerCurrent())
            {
                refusal = string.IsNullOrEmpty(sourceError)
                    ? "this installation's native fresh keeper defaults are unavailable"
                    : sourceError;
                return false;
            }

            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            if (!CampaignNewcomerEnrollmentPublication.TryReserveForFacts(facts, Guid.NewGuid(),
                    Guid.NewGuid(), files, IsOwnerCurrent, out reservation) ||
                reservation == null || !IsOwnerCurrent())
            {
                refusal = "the campaign's next revision could not be reserved";
                return false;
            }

            INativeBootstrapEnrollmentTransport enrollmentTransport =
                transport.CreateNativeBootstrapEnrollmentTransport(session);
            ulong[] roster = facts.CopyRoster();
            if (enrollmentTransport == null ||
                !NativeBootstrapEnrollmentAttempt.TryCreate(attempt.LobbyId,
                    attempt.HostSteamId, attempt.SessionEpoch, attempt.WorldGenerationId,
                    attempt.LoadId, roster,
                    out NativeBootstrapEnrollmentAttempt enrollmentAttempt))
            {
                refusal = "the newcomer enrollment transport or attempt was unavailable";
                return false;
            }

            var request = new NativeBootstrapEnrollmentCoordinator.HostRequest
            {
                Purpose = NativeBootstrapEnrollmentPurpose.Newcomer,
                Entrants = facts.CopyNewcomers(),
                Attempt = enrollmentAttempt,
                BootstrapId = Guid.NewGuid(),
                H1Reference = facts.BaseHead,
                X = facts.X,
                Y = facts.Y,
                Z = facts.Z,
                IsOwnerCurrent = IsOwnerCurrent,
                Transport = enrollmentTransport,
                Admit = Admit,
                OnAllAdmitted = OnAllAdmitted,
                IsRecipientCurrent = IsRecipientCurrent,
                OnFailure = (failed, reason) => Finish(false, null,
                    refusalReason ?? (IsStartOwnerCurrent()
                        ? "a new player could not be enrolled: " + reason
                        : "the host start changed while the new players' keepers were " +
                          "being created; keep the save selected and wait")),
                OnEntrantRefusedAfterAdmission = (admitted, newcomer, code) =>
                {
                    try
                    {
                        CoopMod.Logger.LogWarning("[Newcomer] Player " + newcomer +
                            " ended its enrollment after admission: " + code);
                    }
                    catch (Exception) { }
                }
            };
            if (!NativeBootstrapEnrollmentCoordinator.TryBeginHost(request,
                    Time.realtimeSinceStartup,
                    out NativeBootstrapEnrollmentCoordinator.HostEnrollment begun,
                    out string beginError) || begun == null)
            {
                refusal = "the newcomer enrollment could not begin: " + beginError;
                return false;
            }
            enrollment = begun;
            refusal = string.Empty;
            return true;
        }

        private bool IsOwnerCurrent()
        {
            try
            {
                return Volatile.Read(ref finished) == 0 && !MainGame.game_started &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    transport.IsCurrentWorldEntryAttempt(attempt) &&
                    ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                    startOwnerCurrent();
            }
            catch (Exception) { return false; }
        }

        private bool IsStartOwnerCurrent()
        {
            try { return startOwnerCurrent(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Session identifiers go only to compatibility-validated peers still
        /// in the exact lobby.
        /// </summary>
        private bool IsRecipientCurrent(ulong peer)
        {
            try
            {
                return peer != 0UL && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    transport.IsCurrentLobbyMember(new CSteamID(peer)) &&
                    lobby.IsPeerCompatibilityValidated(new CSteamID(peer));
            }
            catch (Exception) { return false; }
        }

        private bool Admit(NativeBootstrapEnrollmentCoordinator.HostEnrollment admitting,
            ulong newcomerSteamId, byte[] uploadedBody,
            out INativeBootstrapEntrantAdmission admission, out string refusal)
        {
            admission = null;
            refusal = "the newcomer admission owner is unavailable";
            NativeFreshPersonalRecipe current = recipe;
            if (admitting == null || current == null || freshSource == null ||
                !freshSource.IsStillCurrent() || !IsOwnerCurrent() ||
                !ReferenceEquals(admitting, enrollment))
                return false;
            // The base head and the start point come only from the facts
            // minted from the committed head.
            if (!facts.IsNewcomer(newcomerSteamId))
            {
                refusal = "this player is not one of the start's new players";
                return false;
            }
            if (!profiles.TryAdmitCampaignNewcomerProfile(current, session.HostSteamId,
                    admitting.AdmissionOwner, newcomerSteamId, admitting.BootstrapId,
                    facts.BaseHead, facts.X, facts.Y, facts.Z, uploadedBody,
                    IsOwnerCurrent, out CampaignNewcomerAdmission admitted,
                    out refusal) ||
                admitted == null)
                return false;
            admission = admitted;
            return true;
        }

        private void OnAllAdmitted(NativeBootstrapEnrollmentCoordinator.HostEnrollment admitted)
        {
            if (!ReferenceEquals(admitted, enrollment) || Volatile.Read(ref finished) != 0)
                return;
            ICheckpointPublicationFiles files =
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            IReadOnlyList<INativeBootstrapEntrantAdmission> views = admitted.CopyAdmissions();
            var admissions = new List<CampaignNewcomerAdmission>();
            if (views != null)
                foreach (INativeBootstrapEntrantAdmission view in views)
                    if (view is CampaignNewcomerAdmission newcomer) admissions.Add(newcomer);
            if (views == null || admissions.Count != views.Count || !IsOwnerCurrent())
            {
                RefuseBeforeCommit("the admitted new players changed before their keepers were saved");
                return;
            }

            CheckpointNativeMaterializationIntentOwner intentOwner = null;
            if (!CampaignNewcomerEnrollmentPublication.TryCreateMaterializationIntentOwner(
                    facts, nativeSaveFolder, out intentOwner) || intentOwner == null)
            {
                RefuseBeforeCommit("the new players' native-slot recovery intent could not be set up");
                return;
            }
            CampaignNewcomerEnrollmentReceipt receipt = null;
            CampaignRevisionReference committed;
            mayHaveCommitted = true;
            try
            {
                CampaignNewcomerEnrollmentPublication.TryPublishForFactsWithIntent(
                    facts, reservation, admissions, admitted.BootstrapId,
                    admitted.AdmissionOwner, files, IsOwnerCurrent, intentOwner,
                    out receipt, out committed, out bool uncertain,
                    out string refusal);
                if (committed == null)
                {
                    if (uncertain)
                        // Neither a notice nor a refusal: the durable state proves
                        // neither outcome.
                        Finish(false, null, "saving the new players' keepers could not be " +
                            "confirmed; check the save list before starting this campaign again");
                    else
                        RefuseBeforeCommit("the new players' keepers could not be saved: " +
                            refusal);
                    return;
                }
            }
            finally
            {
                receipt?.Dispose();
            }

            // The continuation is durable: announce it at once, before any later
            // host-local step, and never refuse a newcomer from here on.
            if (!NativeBootstrapEnrollmentCoordinator.TryAnnouncePublished(admitted, committed,
                    IsSessionCurrent, Time.realtimeSinceStartup))
            {
                Finish(false, null, "the new players' keepers were saved, but the host session " +
                    "ended before they could be told");
                return;
            }
            // The remote members' replica roster is frozen at the commit, before any
            // transfer of the continuation can be offered. A refusal changes nothing
            // about the durable head.
            HostReplicaAckProduction.FreezeCommitted(
                CheckpointReplicaInstallStore.StoreRootPath(facts.CatalogRoot,
                    facts.Selection.StoreId), committed, session, facts.CopyRoster(),
                "newcomer enrollment");
            if (!CampaignNewcomerEnrollmentPublication.TryMaterializeContinuation(facts,
                    baseSlot, committed, nativeSaveFolder, files, IsPostCommitCurrent,
                    out CheckpointNativeMaterializationReadReceipt materialized,
                    out string materializeRefusal) || materialized == null)
            {
                Finish(false, null, "the new players' keepers were saved, but the selected save " +
                    "could not be refreshed: " + materializeRefusal);
                return;
            }
            if (!CheckpointNativeMaterializationPatches.TryBindRematerializedReceipt(
                    slot, baseSlot, materialized))
            {
                Finish(false, null, "the new players' keepers were saved and the save was " +
                    "refreshed, but the selected slot changed");
                return;
            }
            CompleteMaterializationIntent(intentOwner, committed);
            Finish(true, materialized, null);
        }

        // After the continuation is durable and announced, only the session
        // matters for resending the notice.
        private bool IsSessionCurrent()
        {
            try
            {
                return ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session);
            }
            catch (Exception) { return false; }
        }

        // Storage-only fence for refreshing the slot after the commit: this
        // host's lobby and session before GAME_START. Unlike the owner fence it
        // ignores the start's authority and roster, which no longer decide
        // anything once the continuation is durable.
        private bool IsPostCommitCurrent()
        {
            try
            {
                return !MainGame.game_started &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session);
            }
            catch (Exception) { return false; }
        }

        // Only while nothing is committed: the newcomers receive the refusal.
        private void RefuseBeforeCommit(string reason)
        {
            refusalReason = reason;
            NativeBootstrapEnrollmentCoordinator.HostEnrollment begun = enrollment;
            if (begun != null && begun.State == NativeBootstrapEnrollmentCoordinator.HostState.Admitted)
                NativeBootstrapEnrollmentCoordinator.FailHost(begun, reason,
                    NativeBootstrapEnrollmentRefusal.PublicationFailed);
            Finish(false, null, reason);
        }

        // The slot refresh is durable, so the sealed intent has no further
        // recovery work. A failure only leaves storage bookkeeping for startup;
        // it never invalidates the committed continuation or the refreshed slot.
        private void CompleteMaterializationIntent(
            CheckpointNativeMaterializationIntentOwner intentOwner,
            CampaignRevisionReference committed)
        {
            if (intentOwner == null || committed == null) return;
            try
            {
                if (!intentOwner.TryComplete(committed, reservation.OperationId,
                        out string intentRefusal))
                    CoopMod.Logger.LogWarning("[Newcomer] Host start: the native-slot recovery " +
                        "intent could not be cleared: " +
                        (string.IsNullOrEmpty(intentRefusal) ? "unknown" : intentRefusal));
            }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogWarning("[Newcomer] Host start: the native-slot recovery " +
                        "intent could not be cleared: " + exception.GetType().Name);
                }
                catch (Exception) { }
            }
        }

        private void Finish(bool published,
            CheckpointNativeMaterializationReadReceipt materialized, string reason)
        {
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            Release();
            try
            {
                if (published) onPublished(materialized);
                else onFailed(string.IsNullOrEmpty(reason)
                    ? "a new player could not be enrolled" : reason, mayHaveCommitted);
            }
            catch (Exception exception)
            {
                try
                {
                    CoopMod.Logger.LogError("[Newcomer] Host start continuation failed: " +
                        exception.GetType().Name);
                }
                catch (Exception) { }
            }
            finally
            {
                // Retiring sends nothing. A newcomer that misses the notice still
                // checks the received continuation against its prepare base.
                NativeBootstrapEnrollmentCoordinator.HostEnrollment begun = enrollment;
                if (begun != null) NativeBootstrapEnrollmentCoordinator.RetireHost(begun);
            }
        }

        private void Release()
        {
            NativeFreshPersonalStateSource source = freshSource;
            freshSource = null;
            recipe = null;
            try { source?.Dispose(); }
            catch (Exception) { }
            lock (Gate)
            {
                if (ReferenceEquals(active, this)) active = null;
            }
        }

        /// <summary>Ends any running enrollment silently, for session teardown.</summary>
        internal static void RetireForSessionTeardown()
        {
            CampaignNewcomerHostEnrollment running;
            lock (Gate) running = active;
            if (running == null) return;
            Interlocked.Exchange(ref running.finished, 1);
            running.Release();
        }
    }
}
