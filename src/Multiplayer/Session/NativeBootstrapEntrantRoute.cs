using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Client owner of one H2 entrant route for the exact accepted new-game
    /// attempt. The client never starts its own native new game: it enrolls a
    /// fresh keeper with the host and waits inside the loading screen for the
    /// host's published campaign. Before native handoff no native continuation
    /// exists that could capture a deferred world-entry teardown, so this owner
    /// is registered as the cycle's pre-handoff failure owner and every failure
    /// ends through one staged cleanup. It carries no install, entry, or
    /// gameplay authority.
    /// </summary>
    internal sealed partial class NativeBootstrapEntrantRoute :
        IReleasedNativeWorldEntryFailureOwner
    {
        private static readonly object Gate = new object();
        private static NativeBootstrapEntrantRoute current;

        /// <summary>
        /// The roster query behind the owner check talks to Steam; the lobby
        /// departure callback already fails the cycle at once, so the pump's
        /// silent-lapse backstop runs at this interval rather than per frame.
        /// </summary>
        internal const float OwnerCheckIntervalSeconds = 0.5f;

        private const int PrewarmPending = 0;
        private const int PrewarmReady = 1;
        private const int PrewarmFailed = 2;

        private readonly SteamP2PManager transport;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly NativeBootstrapEnrollmentAttempt enrollmentAttempt;
        private readonly GameLoadSync loadSync;
        private readonly object cycle;
        private readonly SteamLobbyManager lobby;
        private readonly LobbyGUI lobbyGui;
        private readonly JoinerProfileManager profiles;
        // The prepared character load this route's cleanup must cancel: none
        // before handoff, then exactly the one native entry adopts to it.
        private object profileAttempt;
        private object profilePreparation;
        private readonly OnlineCoopManager online;
        private readonly CosmeticsSync cosmetics;
        private readonly EnvironmentEngine environment;
        private readonly GUIElements gui;
        private readonly SaveSlotsMenuGUI guiSaveMenu;
        private readonly MainMenuGUI mainMenu;
        private readonly DialogGUI dialog;
        private readonly LoadingGUI loadingGui;
        private readonly MainGame game;
        private SteamIdCharacterHandle localHandle;
        private CharacterHandleContinuation localContinuation;
        private ulong registryGeneration;
        private NativeBootstrapEnrollmentCoordinator.EntrantEnrollment enrollment;
        private int terminalStarted;
        private int retired;
        private int publishedPending;
        private int nativeEntryStarted;
        private EntrantH2Binding h2Binding;
        private static EntrantH2Binding handedOffBinding;
        private int syncReset;
        private int resetStarted;
        private int profileCancelled;
        private int gameStopped;
        private int cleanupRetirementArmed;
        private long cleanupAttemptGeneration;
        private int cleanupMenuOpened;
        private int cleanupDialogShown;

        private float nextOwnerCheckAt = float.NegativeInfinity;
        private string currentPhase = string.Empty;
        // While the host is creating the new world this client has no local
        // work to report. Poll the host's published load phase and show that
        // step instead of a static "waiting" line; the route's own phases take
        // over once the host publishes the world.
        private bool waitingForHostWorld = true;
        private float nextHostPhasePollAt;
        private string lastHostPhase;
        private int prewarmState;
        private string prewarmFailure;
        // The pump's prewarm waits this long after the route begins. The start
        // message puts the loading screen up in the frame the route begins,
        // and the prewarm can hold a frame for about a second, so the screen
        // must draw first. The host's prepare request still prewarms at once.
        private const float PumpPrewarmDelaySeconds = 0.25f;
        private readonly float createdAt;
        private NativeBootstrapOriginCustody.OriginLease origin;
        private NativeFreshPersonalStateSource freshSource;
        private CosmeticsSync.NativeBootstrapAppearanceCapture appearance;
        private NativeBootstrapProfileBodyContent producedContent;
        private Vector3 producedPosition;

        private NativeBootstrapEntrantRoute(SteamP2PManager ownedTransport,
            ActorOperationSessionBinding ownedSession,
            WorldEntryLoadAttempt ownedAttempt,
            NativeBootstrapEnrollmentAttempt ownedEnrollmentAttempt,
            GameLoadSync ownedLoadSync, object ownedCycle)
        {
            transport = ownedTransport;
            session = ownedSession;
            attempt = ownedAttempt;
            enrollmentAttempt = ownedEnrollmentAttempt;
            loadSync = ownedLoadSync;
            cycle = ownedCycle;
            lobby = SteamLobbyManager.Instance;
            lobbyGui = LobbyGUI.Instance;
            profiles = JoinerProfileManager.Instance;
            profileAttempt = profiles?.PreparedCharacterLoadAttempt;
            profilePreparation = profiles?.PendingCharacterLoadPreparation;
            online = OnlineCoopManager.Instance;
            cosmetics = CosmeticsSync.Instance;
            environment = EnvironmentEngine.me;
            gui = GUIElements.me;
            guiSaveMenu = gui?.saves;
            mainMenu = gui?.main_menu;
            dialog = gui?.dialog;
            loadingGui = gui?.loading;
            game = MainGame.me;
            createdAt = Time.realtimeSinceStartup;
            currentPhase = "Waiting For " + HostDisplayName() +
                " To Create The World";
        }

        internal static NativeBootstrapEntrantRoute Current
        {
            get { lock (Gate) return current; }
        }

        internal WorldEntryLoadAttempt Attempt => attempt;
        internal ActorOperationSessionBinding Session => session;
        internal NativeBootstrapEnrollmentCoordinator.EntrantEnrollment Enrollment =>
            enrollment;
        internal bool IsTerminalStarted => Volatile.Read(ref terminalStarted) != 0;
        internal bool IsRetired => Volatile.Read(ref retired) != 0;
        internal INativeBootstrapEntrantH2Binding H2Binding => h2Binding;

        /// <summary>
        /// Takes the exact accepted new-game attempt from the GAME_START
        /// handler as soon as GameLoadSync holds its pending cycle, before any
        /// transfer presentation is shown. Returns false only when there is no
        /// such cycle to own or this is not a non-host client session. Once
        /// registered, every later refusal, including a session that does not
        /// fit an entrant, ends through the route's staged cleanup, and this
        /// returns true.
        /// </summary>
        internal static bool TryBegin(SteamP2PManager transport,
            WorldEntryLoadAttempt attempt, out string error)
        {
            error = "the new-game load cycle is no longer pending";
            GameLoadSync loadSync = GameLoadSync.Instance;
            object cycle = loadSync?.CurrentWorldEntryCycle;
            if (transport == null || !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                attempt == null || !attempt.IsNewGame || loadSync == null || cycle == null ||
                !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, attempt) ||
                !loadSync.IsWaitingForAttempt(attempt))
                return false;
            ActorOperationSessionBinding session = transport.WorldEntryAdmissionSession;
            // The client cleanup leaves the lobby and opens the main menu, so a
            // host session never registers for it.
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId == attempt.HostSteamId)
            {
                error = "this session is not a client entrant of the host's new game";
                return false;
            }
            NativeBootstrapEnrollmentAttempt enrollmentAttempt = null;
            if (!NativeBootstrapEnrollmentAttempt.TryCreate(attempt.LobbyId,
                    attempt.HostSteamId, attempt.SessionEpoch, attempt.WorldGenerationId,
                    attempt.LoadId, attempt.Roster, out enrollmentAttempt))
                enrollmentAttempt = null;

            var route = new NativeBootstrapEntrantRoute(transport, session, attempt,
                enrollmentAttempt, loadSync, cycle);
            NativeBootstrapEntrantRoute stale = null;
            lock (Gate)
            {
                if (current != null && !current.IsRetired)
                {
                    if (ReferenceEquals(current.attempt, attempt))
                    {
                        error = "this new-game attempt already has an entrant route";
                        return false;
                    }
                    // A route of an earlier attempt can never own this cycle.
                    stale = current;
                }
                current = route;
            }
            stale?.RetireQuietly();
            // The ordinary host-phase poll must leave the label to this route
            // while it is current: the route shows the host's phase itself and
            // then its own transfer phases.
            GameLoadSync.PreHandoffEntrantPresentationProbe = () => Current != null;
            if (!loadSync.TryRegisterPreHandoffEntrant(route, attempt, cycle,
                    route.OnWorldEntryFailed))
            {
                route.RetireQuietly();
                error = "the new-game load cycle changed before the entrant route took it";
                return false;
            }

            error = string.Empty;
            string refusal = route.CheckEntrantShape();
            if (refusal != null)
            {
                route.TryAbort(refusal);
                return true;
            }
            if (!route.TryCaptureLocalCharacter())
            {
                route.TryAbort("the local keeper's lobby session is not available");
                return true;
            }
            INativeBootstrapEnrollmentTransport enrollmentTransport =
                transport.CreateNativeBootstrapEnrollmentTransport(session);
            if (enrollmentTransport == null || !route.IsOwnerCurrent())
            {
                route.TryAbort("the new-game session changed before enrollment began");
                return true;
            }
            var request = new NativeBootstrapEnrollmentCoordinator.EntrantRequest
            {
                Attempt = enrollmentAttempt,
                LocalSteamId = session.LocalActorSteamId,
                IsOwnerCurrent = route.IsOwnerCurrent,
                IsHostRecipientCurrent = route.IsHostRecipientCurrent,
                Transport = enrollmentTransport,
                Produce = route.Produce,
                OnPublished = route.OnEnrollmentPublished,
                OnFailure = route.OnEnrollmentFailed
            };
            if (!NativeBootstrapEnrollmentCoordinator.TryBeginEntrant(request,
                    Time.realtimeSinceStartup,
                    out NativeBootstrapEnrollmentCoordinator.EntrantEnrollment begun,
                    out string beginError) || begun == null)
            {
                route.TryAbort(string.IsNullOrEmpty(beginError)
                    ? "bootstrap enrollment could not begin" : beginError);
                return true;
            }
            route.enrollment = begun;
            route.UpdateStatus(route.currentPhase);
            return true;
        }

        /// <summary>
        /// Shows the transfer-style loading presentation for the exact live
        /// route, after it owns the load, and restores its current phase text.
        /// </summary>
        internal static void ShowLoadPresentation(WorldEntryLoadAttempt expectedAttempt)
        {
            NativeBootstrapEntrantRoute route = Current;
            if (route == null || route.IsRetired || route.IsTerminalStarted ||
                !ReferenceEquals(route.attempt, expectedAttempt) ||
                !route.loadSync.IsPreHandoffEntrantRegistered(route, route.attempt,
                    route.cycle))
                return;
            try { route.loadSync.BeginClientSaveTransferPresentation(); }
            catch (Exception) { }
            route.UpdateStatus(route.currentPhase);
        }

        // An entrant is a non-host client actor of the exact accepted empty-slot
        // new-game attempt on its own client session.
        private string CheckEntrantShape()
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId == attempt.HostSteamId ||
                !string.IsNullOrEmpty(attempt.SaveSlotName) ||
                !attempt.MatchesSession(session) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt))
                return "this client is not an entrant of the host's new game";
            if (enrollmentAttempt == null)
                return "the accepted new-game attempt has no valid enrollment tuple";
            if (profiles == null || cosmetics == null || game == null)
                return "the keeper systems needed to join a new game are unavailable";
            return null;
        }

        /// <summary>
        /// Enrollment frames go only to the exact host while it is still the
        /// current lobby owner and member; a departed host gets nothing, not
        /// even a terminal refusal.
        /// </summary>
        private bool IsHostRecipientCurrent(ulong recipient)
        {
            try
            {
                return recipient != 0UL && recipient == attempt.HostSteamId &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby &&
                    lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId &&
                    transport.IsCurrentLobbyMember(new Steamworks.CSteamID(recipient)) &&
                    SteamP2PManager.IsExactCurrentLobbyOwner(
                        new Steamworks.CSteamID(recipient));
            }
            catch (Exception) { return false; }
        }

        private bool TryCaptureLocalCharacter()
        {
            ulong generation = SteamIdCharacterResolver.SessionGeneration;
            if (!SteamIdCharacterResolver.IsSessionActive || generation == 0UL)
                return false;
            bool resolved = SteamIdCharacterResolver.TryResolveLocal(
                out SteamIdCharacterHandle handle, out _);
            if (!resolved || handle == null || handle.SteamId != session.LocalActorSteamId ||
                generation != SteamIdCharacterResolver.SessionGeneration ||
                !SteamIdCharacterResolver.TryCapture(handle,
                    out CharacterHandleContinuation continuation, out _) ||
                continuation == null ||
                !SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle resumed, out _) ||
                !ReferenceEquals(resumed, handle) ||
                generation != SteamIdCharacterResolver.SessionGeneration)
                return false;
            localHandle = handle;
            localContinuation = continuation;
            registryGeneration = generation;
            return SteamIdCharacterResolver.IsPassivelyCurrent(handle, continuation,
                generation);
        }

        /// <summary>
        /// Main-thread owner of the enrollment and the producer. The roster
        /// query can reenter transport and lobby code, so it is bracketed by
        /// passive identity reads.
        /// </summary>
        internal bool IsOwnerCurrent()
        {
            try
            {
                return IsOwnerPassivelyCurrent() &&
                    transport.IsCurrentWorldEntryAttempt(attempt) &&
                    IsOwnerPassivelyCurrent();
            }
            catch (Exception) { return false; }
        }

        private bool IsOwnerPassivelyCurrent()
        {
            if (!IsLoadOwnerPassivelyCurrent()) return false;
            // Native entry prepares this client's keeper itself: it rotates the
            // profile attempt, takes the local character, and starts the
            // native game under its own checks. From then on the route keeps
            // only the exact load.
            if (Volatile.Read(ref nativeEntryStarted) != 0) return true;
            return localHandle != null && localContinuation != null &&
                IsCapturedTargetsCurrent() &&
                IsProfileStageCurrent(ReleasedNativeFailureStage.Pending) &&
                ReferenceEquals(MainGame.me, game) && !MainGame.game_started &&
                localHandle.SteamId == session.LocalActorSteamId &&
                SteamIdCharacterResolver.IsPassivelyCurrent(localHandle,
                    localContinuation, registryGeneration);
        }

        // The exact transport session, accepted attempt, lobby, and pending
        // cycle with this route's registration still stand.
        private bool IsLoadOwnerPassivelyCurrent() =>
            Volatile.Read(ref retired) == 0 &&
            Volatile.Read(ref terminalStarted) == 0 && session != null &&
            ReferenceEquals(SteamP2PManager.Instance, transport) &&
            ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
            session.Role == ActorOperationSessionRole.Client &&
            ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
            attempt.MatchesSession(session) &&
            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
            ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) &&
            loadSync.IsWaitingForAttempt(attempt) &&
            loadSync.IsPreHandoffEntrantRegistered(this, attempt, cycle) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
            lobby.IsInLobby && !lobby.IsHost &&
            lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId;

        private bool IsCapturedTargetsCurrent() =>
            ReferenceEquals(SteamP2PManager.Instance, transport) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
            ReferenceEquals(GUIElements.me, gui) &&
            ReferenceEquals(gui?.saves, guiSaveMenu) &&
            ReferenceEquals(gui?.main_menu, mainMenu) &&
            ReferenceEquals(gui?.dialog, dialog) &&
            ReferenceEquals(gui?.loading, loadingGui) &&
            ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
            ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
            ReferenceEquals(OnlineCoopManager.Instance, online) &&
            ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
            ReferenceEquals(EnvironmentEngine.me, environment);

        private void UpdateStatus(string text)
        {
            if (!string.IsNullOrEmpty(text)) currentPhase = text;
            try { loadSync?.TryUpdatePreHandoffEntrantStatus(this, currentPhase); }
            catch (Exception) { }
        }

        private string HostDisplayName()
        {
            try
            {
                if (attempt == null || attempt.HostSteamId == 0UL)
                    return "The Host";
                string name = Steamworks.SteamFriends.GetFriendPersonaName(
                    new Steamworks.CSteamID(attempt.HostSteamId));
                return string.IsNullOrEmpty(name) ? "The Host" : name;
            }
            catch (Exception) { return "The Host"; }
        }

        // ------------------------------------------------------------- pump

        /// <summary>
        /// Per-frame main-thread pump, after the enrollment pump. It ends the
        /// route when its owner lapsed silently (for example after the H2
        /// notice, when the enrollment no longer reports failures) and starts
        /// work that must not run inside the receive loop.
        /// </summary>
        internal static void PumpCurrent(SteamP2PManager pumpingTransport)
        {
            NativeBootstrapEntrantRoute route = Current;
            if (route == null || !ReferenceEquals(route.transport, pumpingTransport))
                return;
            route.Pump();
        }

        private void Pump()
        {
            if (Volatile.Read(ref retired) != 0 || Volatile.Read(ref terminalStarted) != 0)
                return;
            RefreshHostWorldPhase();
            // An admitted native load is yielded before any owner check, so an
            // owner lapse in the tick window cannot refuse to the host or
            // unwind under the native-read owner.
            if (TryYieldToAdmittedNativeLoad()) return;
            float now = Time.realtimeSinceStartup;
            bool publication = Volatile.Read(ref publishedPending) != 0;
            if (!publication && now >= nextOwnerCheckAt - OwnerCheckIntervalSeconds &&
                now < nextOwnerCheckAt)
                return;
            nextOwnerCheckAt = now + OwnerCheckIntervalSeconds;
            if (!IsOwnerCurrent())
            {
                TryAbort("the host or the lobby session ended before the shared world was ready");
                return;
            }
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment exact = enrollment;
            if (exact == null) return;
            if (exact.State == NativeBootstrapEnrollmentCoordinator.EntrantState.Failed ||
                exact.State == NativeBootstrapEnrollmentCoordinator.EntrantState.Retired)
            {
                TryAbort(string.IsNullOrEmpty(exact.FailureReason)
                    ? "bootstrap enrollment ended before the shared world was ready"
                    : exact.FailureReason);
                return;
            }
            if (Volatile.Read(ref prewarmState) == PrewarmPending &&
                Time.realtimeSinceStartup - createdAt >= PumpPrewarmDelaySeconds)
                EnsurePrewarmed(out _);
            if (Volatile.Read(ref terminalStarted) != 0) return;
            if (Interlocked.CompareExchange(ref publishedPending, 0, 1) == 1)
            {
                BeginPublishedAcquisition(exact);
                return;
            }
            EntrantH2Binding binding = h2Binding;
            if (binding == null) return;
            if (!SaveTransferManager.IsBootstrapH2AcquisitionCurrent(binding))
                TryAbort("the transfer of the host's new world ended before the world was ready");
        }

        private void RefreshHostWorldPhase()
        {
            if (!waitingForHostWorld || attempt == null) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextHostPhasePollAt) return;
            nextHostPhasePollAt = now + 1f;
            string phase = GameLoadSync.ReadPublishedHostLoadPhase();
            if (string.IsNullOrEmpty(phase) || phase == lastHostPhase) return;
            lastHostPhase = phase;
            UpdateStatus(HostDisplayName() + " Is " + phase);
        }

        private void OnEnrollmentPublished(
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment published)
        {
            if (published == null || !ReferenceEquals(published, enrollment) ||
                Volatile.Read(ref terminalStarted) != 0)
                return;
            // The host's world now exists; this client's own transfer phases
            // describe the rest.
            waitingForHostWorld = false;
            // The H2 notice arrives inside the receive loop; acquisition starts
            // from the next pump tick.
            Volatile.Write(ref publishedPending, 1);
            UpdateStatus("Requesting World And Keeper Data");
        }

        private void OnEnrollmentFailed(
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment failed, string reason)
        {
            if (failed == null || !ReferenceEquals(failed, enrollment)) return;
            TryAbort(string.IsNullOrEmpty(reason)
                ? "bootstrap enrollment ended before the shared world was ready" : reason);
        }

        private void OnWorldEntryFailed(string reason)
        {
            TryAbort(string.IsNullOrEmpty(reason)
                ? "the shared world entry failed before the world was ready" : reason);
        }

        /// <summary>
        /// Requests exactly the announced H2 over the authenticated checkpoint
        /// transfer, outside the receive loop. The fresh-default source is no
        /// longer needed; the uploaded body and its position stay retained for
        /// the received H2 check.
        /// </summary>
        private void BeginPublishedAcquisition(
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment published)
        {
            DisposeProducer();
            if (published == null || !ReferenceEquals(published, enrollment) ||
                !published.IsExactPublishedH2(enrollmentAttempt, published.H2Reference) ||
                published.H1Reference == null || published.BootstrapId == Guid.Empty ||
                published.H2Reference.Revision != 2UL ||
                published.H2Reference.CampaignId != published.H1Reference.CampaignId ||
                producedContent == null || h2Binding != null)
            {
                TryAbort("the host's new-world notice did not match this keeper's enrollment");
                return;
            }
            var binding = new EntrantH2Binding(this, published);
            h2Binding = binding;
            if (!SaveTransferManager.RequestBootstrapH2FromHost(
                    new Steamworks.CSteamID(attempt.HostSteamId), binding,
                    out string requestError))
            {
                TryAbort(string.IsNullOrEmpty(requestError)
                    ? "the host's new world could not be requested" : requestError);
                return;
            }
            UpdateStatus("Downloading The Host's New World");
        }

        /// <summary>
        /// The native load is admitted: the received native-read owner now
        /// holds failure custody. The route releases its pre-handoff
        /// registration, retires its spent enrollment, and leaves the binding
        /// as the captured fact native startup and own-install compare.
        /// </summary>
        private bool HandOffToNativeLoad(EntrantH2Binding binding)
        {
            if (binding == null || !ReferenceEquals(h2Binding, binding) ||
                Volatile.Read(ref terminalStarted) != 0 ||
                Volatile.Read(ref retired) != 0 || !binding.TryMarkHandedOff())
                return false;
            lock (Gate) handedOffBinding = binding;
            RetireQuietly();
            return true;
        }

        /// <summary>
        /// Once this route's load is admitted, the route never refuses to the
        /// host or cleans up again: it hands the binding to native startup,
        /// or retires quietly when its exact session already lapsed and the
        /// native-read owner fails that load. Returns true when admitted.
        /// </summary>
        private bool TryYieldToAdmittedNativeLoad()
        {
            EntrantH2Binding binding = h2Binding;
            if (binding == null || Volatile.Read(ref retired) != 0 ||
                Volatile.Read(ref terminalStarted) != 0 || !binding.IsNativeLoadAdmitted())
                return false;
            if (!HandOffToNativeLoad(binding)) RetireQuietly();
            return true;
        }

        // --------------------------------------------------------- producer

        /// <summary>
        /// Prewarms the expensive native fresh-default admission once, on the
        /// main thread: the native origin receipt of this installation, the
        /// admitted fresh personal kernel, and the configured appearance. A
        /// failure is latched so the host's prepare is answered promptly with
        /// a terminal refusal instead of timing out.
        /// </summary>
        private bool EnsurePrewarmed(out string error)
        {
            int state = Volatile.Read(ref prewarmState);
            if (state == PrewarmReady)
            {
                error = null;
                return origin != null && freshSource != null && appearance != null;
            }
            if (state == PrewarmFailed)
            {
                error = prewarmFailure;
                return false;
            }

            NativeFreshPersonalStateSource source = null;
            long prewarmStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                MainGame main = game;
                if (main == null || profiles == null || cosmetics == null ||
                    !IsOwnerCurrent())
                    return FailPrewarm("the entrant route owner changed before production",
                        null, out error);
                if (!NativeBootstrapOriginCustody.TryCaptureCurrentOrigin(
                        out NativeBootstrapOriginCustody.OriginLease lease) ||
                    lease == null || !lease.IsBoundTo(main, main.world, main.world_root))
                    return FailPrewarm(
                        "this installation's native default position is not available",
                        null, out error);
                if (!NativeFreshPersonalStateProducer.TryCreate(out source,
                        out string sourceError) || source == null)
                    return FailPrewarm(string.IsNullOrEmpty(sourceError)
                        ? "the native fresh keeper defaults could not be admitted"
                        : sourceError, null, out error);
                CosmeticsSync.NativeBootstrapAppearanceCapture capture = null;
                string appearanceError = null;
                if (cosmetics == null ||
                    !cosmetics.TryCaptureNativeBootstrapDefaultAppearance(
                        session.LocalActorSteamId, IsOwnerCurrent,
                        out capture, out appearanceError) || capture == null)
                    return FailPrewarm(string.IsNullOrEmpty(appearanceError)
                        ? "the keeper appearance could not be captured" : appearanceError,
                        source, out error);
                if (!IsOwnerCurrent() || !source.IsStillCurrent() ||
                    !lease.IsBoundTo(main, main.world, main.world_root))
                    return FailPrewarm("the entrant route owner changed during production",
                        source, out error);
                origin = lease;
                freshSource = source;
                appearance = capture;
                Volatile.Write(ref prewarmState, PrewarmReady);
                error = null;
                LogPrewarmTime(prewarmStartedAt);
                return true;
            }
            catch (Exception exception)
            {
                return FailPrewarm("the fresh keeper could not be prepared safely: " +
                    exception.GetType().Name, source, out error);
            }
        }

        private bool FailPrewarm(string reason, NativeFreshPersonalStateSource source,
            out string error)
        {
            try { source?.Dispose(); }
            catch (Exception) { }
            prewarmFailure = reason;
            Volatile.Write(ref prewarmState, PrewarmFailed);
            error = reason;
            return false;
        }

        /// <summary>
        /// Enrollment producer, called inside the exact prepare handler. The
        /// host's prepare carries its committed H1 saved-host position; this
        /// installation must have the same native default position bit for
        /// bit, or the two installs disagree about the campaign defaults.
        /// Only the configured appearance is this player's choice.
        /// </summary>
        private bool Produce(ulong localSteamId, float x, float y, float z,
            out byte[] body, out NativeBootstrapEnrollmentRefusal refusalCode,
            out string refusal)
        {
            body = null;
            refusalCode = NativeBootstrapEnrollmentRefusal.ProducerUnavailable;
            refusal = "the entrant fresh profile could not be produced";
            if (localSteamId == 0UL || localSteamId != session.LocalActorSteamId ||
                localHandle == null || localHandle.SteamId != localSteamId ||
                !IsOwnerCurrent())
            {
                refusal = "the entrant route owner is not current";
                return false;
            }
            UpdateStatus("Preparing Your Keeper");
            if (!EnsurePrewarmed(out string prewarmError))
            {
                refusal = string.IsNullOrEmpty(prewarmError) ? refusal : prewarmError;
                return false;
            }

            MainGame main = game;
            if (!origin.IsPassivelyBoundTo(main, main.world, main.world_root,
                    out Vector3 nativeDefault))
            {
                refusal = "this installation's native default position is no longer current";
                return false;
            }
            if (!SameBits(nativeDefault.x, x) || !SameBits(nativeDefault.y, y) ||
                !SameBits(nativeDefault.z, z))
            {
                refusalCode = NativeBootstrapEnrollmentRefusal.DefaultPositionMismatch;
                refusal = "the host's campaign default position differs from this installation's native default";
                return false;
            }
            if (!freshSource.IsStillCurrent() ||
                !freshSource.TryCaptureRecipe(out NativeFreshPersonalRecipe recipe) ||
                recipe == null)
            {
                refusal = "the native fresh keeper defaults changed before production";
                return false;
            }
            // The roster query behind IsOwnerCurrent talks to Steam. The builder
            // and its decode check currency many times, so they use the passive
            // owner reads, bracketed by one full check on each side.
            Func<bool> live = IsOwnerPassivelyCurrent;
            if (!appearance.IsCurrent(live))
            {
                refusal = "the keeper appearance changed before production";
                return false;
            }
            if (!profiles.TryProduceNativeBootstrapEntrantProfileBody(recipe, localSteamId,
                    x, y, z, appearance.State, live,
                    out NativeBootstrapProfileBodyContent content, out string produceRefusal) ||
                content == null || content.OwnerSteamId != localSteamId ||
                !IsOwnerCurrent())
            {
                if (!string.IsNullOrEmpty(produceRefusal)) refusal = produceRefusal;
                return false;
            }
            producedContent = content;
            producedPosition = new Vector3(x, y, z);
            body = content.GetProfileBody();
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// The exact fresh body this route uploaded and the prepare position
        /// it was built at, for the later check of the received H2 capsule.
        /// </summary>
        internal bool TryGetProducedProfile(out NativeBootstrapProfileBodyContent content,
            out Vector3 position)
        {
            content = producedContent;
            position = producedPosition;
            return content != null;
        }

        private static bool SameBits(float left, float right) =>
            NativeFreshPersonalStateProducer.FloatBits(left) ==
            NativeFreshPersonalStateProducer.FloatBits(right);

        private void DisposeProducer()
        {
            NativeFreshPersonalStateSource source =
                Interlocked.Exchange(ref freshSource, null);
            try { source?.Dispose(); }
            catch (Exception) { }
        }

        // --------------------------------------------------------- terminal

        /// <summary>
        /// The route's single terminal before native-load admission. It ends
        /// the enrollment (telling the host only while the host is still the
        /// current lobby owner), releases the producer, and runs the staged
        /// cleanup for the exact registered cycle. If that cleanup cannot
        /// finish, the exact cycle's presentation is still unwound so no
        /// loading screen outlives it. An admitted load is yielded instead.
        /// Returns true when this route took that cycle's cleanup claim.
        /// </summary>
        internal bool TryAbort(string reason) =>
            TryAbortCore(reason, out _, out _);

        private bool TryAbortCore(string reason, out bool completed, out bool leftLobby)
        {
            completed = false;
            leftLobby = false;
            if (Volatile.Read(ref retired) != 0 || TryYieldToAdmittedNativeLoad() ||
                Interlocked.CompareExchange(ref terminalStarted, 1, 0) != 0)
                return false;
            string failure = string.IsNullOrWhiteSpace(reason)
                ? "the new-game entrant route ended" : reason;
            LogProblem(failure);
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment exact = enrollment;
            if (exact != null)
                NativeBootstrapEnrollmentCoordinator.FailEntrant(exact, failure,
                    NativeBootstrapEnrollmentRefusal.AttemptRetired);
            DisposeProducer();
            bool claimed = false;
            try
            {
                completed = loadSync != null &&
                    loadSync.TryAbortPreHandoffEntrantWorldEntry(this, attempt, cycle,
                        failure, out claimed);
            }
            catch (Exception exception)
            {
                LogProblem("the entrant cleanup failed safely: " + exception.GetType().Name);
            }
            leftLobby = Volatile.Read(ref cleanupRetirementArmed) == 1 &&
                lobby != null && !lobby.IsInLobby;
            if (!completed) UnwindExactPresentation(failure, notify: true);
            RetireQuietly();
            return claimed;
        }

        // The staged cleanup was refused or stopped. Only presentation that
        // still belongs to this exact pre-handoff cycle is unwound: lobby,
        // session, and any successor's state are left to their owners. The
        // menu and dialog are opened only where the cleanup did not already.
        private void UnwindExactPresentation(string reason, bool notify)
        {
            try
            {
                PreHandoffPresentationContextSnapshot snapshot =
                    PreHandoffPresentationContextSnapshot.Capture();
                if (loadSync == null || IsNativeLoadAdmitted() ||
                    !loadSync.TryUnwindPreHandoffEntrantPresentation(this, attempt,
                        cycle, Volatile.Read(ref resetStarted) != 0, snapshot.IsCurrent,
                        out Func<bool> isFallbackScopeCurrent) ||
                    !notify || !isFallbackScopeCurrent())
                    return;

                if (Volatile.Read(ref cleanupMenuOpened) == 0)
                {
                    if (!isFallbackScopeCurrent() || !snapshot.IsCurrent() ||
                        !ReferenceEquals(GUIElements.me, gui) ||
                        !ReferenceEquals(gui?.main_menu, mainMenu))
                        return;
                    mainMenu?.Open(true);
                    if (!isFallbackScopeCurrent() || !snapshot.IsCurrent() ||
                        !ReferenceEquals(GUIElements.me, gui) ||
                        !ReferenceEquals(gui?.main_menu, mainMenu))
                        return;
                }

                if (Volatile.Read(ref cleanupDialogShown) == 0 &&
                    isFallbackScopeCurrent() && snapshot.IsCurrent() &&
                    ReferenceEquals(GUIElements.me, gui) &&
                    ReferenceEquals(gui?.dialog, dialog))
                {
                    dialog?.OpenOK(FailureText(reason));
                    isFallbackScopeCurrent();
                }
            }
            catch (Exception exception)
            {
                LogProblem("the entrant presentation unwind failed safely: " +
                    exception.GetType().Name);
            }
        }

        private static string FailureText(string reason) =>
            "Could not join the host's new game: " +
            (string.IsNullOrWhiteSpace(reason) ? "the new-game entrant route ended" : reason);

        private void RetireQuietly()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DisposeProducer();
            NativeBootstrapEnrollmentCoordinator.EntrantEnrollment exact = enrollment;
            if (exact != null) NativeBootstrapEnrollmentCoordinator.RetireEntrant(exact);
            try { loadSync?.ReleasePreHandoffEntrant(this); }
            catch (Exception) { }
            lock (Gate)
            {
                if (ReferenceEquals(current, this)) current = null;
            }
        }

        /// <summary>
        /// Lobby/transport teardown hook, called before LeaveLobby or
        /// ClearLobbySession tears anything down. An exact pre-handoff route
        /// ends through its own staged cleanup, which leaves the lobby itself;
        /// once it took the cleanup claim the caller must not resume an older
        /// teardown. The cleanup's own LeaveLobby passes through unhandled.
        /// </summary>
        internal static bool TryHandleSessionTeardown(SteamP2PManager capturedTransport,
            ActorOperationSessionBinding capturedSession,
            WorldEntryLoadAttempt capturedAttempt, string reason)
        {
            NativeBootstrapEntrantRoute route = Current;
            if (route == null || capturedTransport == null || capturedSession == null ||
                route.IsRetired || route.IsTerminalStarted ||
                !ReferenceEquals(route.transport, capturedTransport) ||
                !ReferenceEquals(route.session, capturedSession) ||
                capturedAttempt != null && !ReferenceEquals(route.attempt, capturedAttempt))
                return false;
            PreHandoffPresentationContextSnapshot teardownSnapshot =
                PreHandoffPresentationContextSnapshot.Capture();
            // Only a cleanup that finished, or at least left the lobby itself,
            // replaces the caller's teardown. A callback can synchronously
            // install a successor during reset or presentation cleanup, so
            // the old Leave/Clear caller is suppressed for that state too.
            route.TryAbortCore(string.IsNullOrWhiteSpace(reason)
                    ? "the lobby ended" : reason,
                out bool completed, out bool leftLobby);
            NativeBootstrapEntrantRoute successor = Current;
            return completed || leftLobby ||
                successor != null && !ReferenceEquals(successor, route) ||
                teardownSnapshot.HasSuccessorSinceEntry();
        }

        /// <summary>
        /// Exact application-session retirement. A route already inside its
        /// cleanup finishes there; any other route of that session retires
        /// without touching state a successor may own.
        /// </summary>
        internal static void RetireForSession(SteamP2PManager retiringTransport,
            ActorOperationSessionBinding retiringSession)
        {
            if (retiringSession == null) return;
            NativeBootstrapEntrantRoute route = Current;
            if (route != null && !route.IsTerminalStarted &&
                ReferenceEquals(route.transport, retiringTransport) &&
                ReferenceEquals(route.session, retiringSession))
                route.RetireWithoutCleanup();
            // Revoked last: retiring the route may itself have handed off an
            // admitted load of this same session.
            EntrantH2Binding handedOff;
            lock (Gate) handedOff = handedOffBinding;
            if (handedOff == null || !handedOff.BelongsTo(retiringTransport, retiringSession))
                return;
            handedOff.Revoke();
            lock (Gate)
                if (ReferenceEquals(handedOffBinding, handedOff))
                    handedOffBinding = null;
        }

        // The session ended before any cleanup began. No refusal, lobby, or
        // session step runs, since a successor may own that state; only
        // presentation still owned by this exact cycle is unwound.
        private void RetireWithoutCleanup()
        {
            if (Volatile.Read(ref retired) != 0 || TryYieldToAdmittedNativeLoad() ||
                Interlocked.CompareExchange(ref terminalStarted, 1, 0) != 0)
                return;
            LogProblem("the lobby session ended before the shared world was ready");
            DisposeProducer();
            UnwindExactPresentation(null, notify: false);
            RetireQuietly();
        }

        private static void LogPrewarmTime(long startedAt)
        {
            try
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - startedAt) * 1000.0 /
                    System.Diagnostics.Stopwatch.Frequency;
                CoopMod.Logger.LogInfo("[NativeBootstrap] Entrant: keeper prewarm took " +
                    ms.ToString("0") + " ms");
            }
            catch (Exception) { }
        }

        private static void LogProblem(string message)
        {
            try { CoopMod.Logger.LogWarning("[NativeBootstrap] Entrant: " + message); }
            catch (Exception) { }
        }

        /// <summary>
        /// Native startup and own-install: the exact announced H2 this route
        /// handed to native entry for exactly this attempt, while its session
        /// stands. Nothing else makes a new-game startup admissible.
        /// </summary>
        internal static bool TryGetNativeStartupH2(WorldEntryLoadAttempt startupAttempt,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (startupAttempt == null || !startupAttempt.IsNewGame) return false;
            // Native startup may run before the next pump tick; the live
            // route's exactly admitted load is handed off here first.
            NativeBootstrapEntrantRoute route = Current;
            if (route != null && ReferenceEquals(route.attempt, startupAttempt))
                route.TryYieldToAdmittedNativeLoad();
            EntrantH2Binding binding;
            lock (Gate) binding = handedOffBinding;
            if (binding == null || !ReferenceEquals(binding.Attempt, startupAttempt) ||
                !binding.IsCurrent())
                return false;
            reference = binding.H2Reference;
            return reference != null;
        }

        /// <summary>
        /// The route's binding of its announced H2. Before native entry it is
        /// current only while the route fully owns the exact load; once native
        /// entry begins, only while the route still holds that exact load;
        /// after the native load is admitted it becomes a captured fact of
        /// that exact session and attempt that only session retirement
        /// revokes.
        /// </summary>
        private sealed class EntrantH2Binding : INativeBootstrapEntrantH2Binding
        {
            private readonly NativeBootstrapEntrantRoute route;
            private readonly NativeBootstrapEnrollmentCoordinator.EntrantEnrollment enrollment;
            private int handedOff;
            private int revoked;
            // Sticky: once the native load of this binding was admitted, the
            // route never owns its failure again, even after the native-read
            // owner retires.
            private int nativeLoadAdmitted;

            internal EntrantH2Binding(NativeBootstrapEntrantRoute ownedRoute,
                NativeBootstrapEnrollmentCoordinator.EntrantEnrollment published)
            {
                route = ownedRoute;
                enrollment = published;
                H1Reference = published.H1Reference;
                H2Reference = published.H2Reference;
                BootstrapId = published.BootstrapId;
            }

            public WorldEntryLoadAttempt Attempt => route.attempt;
            public CampaignRevisionReference H1Reference { get; }
            public CampaignRevisionReference H2Reference { get; }
            public Guid BootstrapId { get; }
            public ulong LocalSteamId => route.session.LocalActorSteamId;
            internal bool IsHandedOff => Volatile.Read(ref handedOff) != 0;

            internal bool BelongsTo(SteamP2PManager expectedTransport,
                ActorOperationSessionBinding expectedSession) =>
                ReferenceEquals(route.transport, expectedTransport) &&
                ReferenceEquals(route.session, expectedSession);

            internal void Revoke() => Interlocked.Exchange(ref revoked, 1);

            internal bool IsNativeLoadAdmitted()
            {
                if (Volatile.Read(ref handedOff) != 0 ||
                    Volatile.Read(ref nativeLoadAdmitted) != 0)
                    return true;
                if (!SaveTransferManager.IsBootstrapNativeLoadAdmitted(this)) return false;
                Interlocked.Exchange(ref nativeLoadAdmitted, 1);
                return true;
            }

            // Native startup may already have begun, so only the admission of
            // exactly this binding and its standing session are required.
            internal bool TryMarkHandedOff()
            {
                if (Volatile.Read(ref revoked) != 0 || !ReferenceEquals(route.h2Binding, this) ||
                    !IsNativeLoadAdmitted() || !IsHandedOffPassiveCurrent())
                    return false;
                return Interlocked.CompareExchange(ref handedOff, 1, 0) == 0;
            }

            public bool IsCurrent()
            {
                if (Volatile.Read(ref revoked) != 0) return false;
                if (Volatile.Read(ref handedOff) != 0) return IsHandedOffPassiveCurrent();
                return route.IsOwnerCurrent() && IsRouteOwnedPassiveCurrent();
            }

            public bool IsPassiveCurrent()
            {
                if (Volatile.Read(ref revoked) != 0) return false;
                return Volatile.Read(ref handedOff) != 0
                    ? IsHandedOffPassiveCurrent()
                    : IsRouteOwnedPassiveCurrent();
            }

            private bool IsRouteOwnedPassiveCurrent() =>
                ReferenceEquals(route.h2Binding, this) &&
                ReferenceEquals(route.enrollment, enrollment) &&
                enrollment.State == NativeBootstrapEnrollmentCoordinator.EntrantState.Published &&
                H2Reference != null && H2Reference.Equals(enrollment.H2Reference) &&
                route.IsOwnerPassivelyCurrent();

            // The exact transport session and accepted attempt still stand.
            private bool IsHandedOffPassiveCurrent() =>
                ReferenceEquals(SteamP2PManager.Instance, route.transport) &&
                ReferenceEquals(route.transport.WorldEntryAdmissionSession, route.session) &&
                ReferenceEquals(route.transport.ActiveWorldEntryAttempt, route.attempt) &&
                ReferenceEquals(SteamLobbyManager.Instance, route.lobby) &&
                route.lobby.IsInLobby &&
                route.lobby.CurrentLobbyID.m_SteamID == route.attempt.LobbyId;

            public bool TryGetExpectedLocalCharacter(out byte[] capsule, out float x,
                out float y, out float z)
            {
                capsule = null;
                x = y = z = 0f;
                if (!route.TryGetProducedProfile(out NativeBootstrapProfileBodyContent content,
                        out Vector3 position) || content == null ||
                    content.OwnerSteamId != LocalSteamId ||
                    !JoinerProfileManager.TryFrameNativeBootstrapEntrantCapsule(LocalSteamId,
                        content.GetProfileBody(), out capsule))
                    return false;
                x = position.x;
                y = position.y;
                z = position.z;
                return true;
            }

            public void ReportTransferProgress(float progress)
            {
                if (float.IsNaN(progress) || float.IsInfinity(progress) ||
                    Volatile.Read(ref handedOff) != 0 || !IsRouteOwnedPassiveCurrent())
                    return;
                try { route.loadSync.ReportClientSaveTransferProgress(progress); }
                catch (Exception) { }
            }

            public void ReportTransferFailure(string reason)
            {
                if (Volatile.Read(ref handedOff) != 0 ||
                    !ReferenceEquals(route.h2Binding, this)) return;
                route.TryAbort(string.IsNullOrEmpty(reason)
                    ? "the transfer of the host's new world failed" : reason);
            }

            public bool TryBeginNativeEntry()
            {
                if (Volatile.Read(ref handedOff) != 0 || !IsCurrent()) return false;
                Interlocked.Exchange(ref route.nativeEntryStarted, 1);
                route.UpdateStatus("Loading The Host's New World");
                return IsRouteOwnedPassiveCurrent();
            }

            public void AdoptNativeEntryPreparation(object profileAttempt,
                object profilePreparation)
            {
                if (profileAttempt == null || Volatile.Read(ref handedOff) != 0 ||
                    Volatile.Read(ref route.nativeEntryStarted) == 0 ||
                    Volatile.Read(ref route.terminalStarted) != 0 ||
                    Volatile.Read(ref route.retired) != 0)
                    return;
                Volatile.Write(ref route.profilePreparation, profilePreparation);
                Volatile.Write(ref route.profileAttempt, profileAttempt);
            }

            public void OnNativeLoadAdmitted()
            {
                if (Volatile.Read(ref revoked) != 0 || !ReferenceEquals(route.h2Binding, this) ||
                    !IsNativeLoadAdmitted())
                    return;
                route.TryYieldToAdmittedNativeLoad();
            }
        }

        // ------------------------------------------------- staged cleanup

        // Once the native load is admitted, its received native-read owner holds
        // failure custody; this route never claims that cycle again.
        bool IReleasedNativeWorldEntryFailureOwner.Matches(GameLoadSync sync,
            WorldEntryLoadAttempt expectedAttempt, object expectedCycle) =>
            ReferenceEquals(sync, loadSync) && ReferenceEquals(expectedAttempt, attempt) &&
            ReferenceEquals(expectedCycle, cycle) && attempt != null && cycle != null &&
            !IsNativeLoadAdmitted();

        private bool IsNativeLoadAdmitted()
        {
            EntrantH2Binding binding = h2Binding;
            return binding != null && binding.IsNativeLoadAdmitted();
        }

        // No native world was activated before handoff, so no root proof can
        // belong to this owner.
        bool IReleasedNativeWorldEntryFailureOwner.OwnsActivatedRoots(
            IWorldGenerationNativeRootProof roots) => false;

        // Every check is a passive identity read; the host's departure is the
        // ordinary reason for this cleanup, so the strict live-session query
        // the released host owner uses would refuse exactly the case it must
        // clean up. A successor is instead excluded by exact captured objects.
        bool IReleasedNativeWorldEntryFailureOwner.IsCurrent(
            ReleasedNativeFailureStage stage) => IsFailureOwnerPassivelyCurrent(stage);

        bool IReleasedNativeWorldEntryFailureOwner.IsPassivelyCurrent(
            ReleasedNativeFailureStage stage) => IsFailureOwnerPassivelyCurrent(stage);

        private bool IsFailureOwnerPassivelyCurrent(ReleasedNativeFailureStage stage)
        {
            try
            {
                if (Volatile.Read(ref terminalStarted) == 0 ||
                    Volatile.Read(ref retired) != 0 || loadSync == null ||
                    transport == null || lobby == null || session == null ||
                    IsNativeLoadAdmitted() ||
                    !IsCapturedTargetsCurrent() || !IsProfileStageCurrent(stage))
                    return false;

                bool syncResetComplete = stage >= ReleasedNativeFailureStage.SyncReset;
                if (syncResetComplete != (Volatile.Read(ref syncReset) != 0))
                    return false;
                if (!syncResetComplete)
                {
                    if (!loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                            stage == ReleasedNativeFailureStage.Pending
                                ? ReleasedNativeFailureStage.Pending
                                : ReleasedNativeFailureStage.FailureLatched))
                        return false;
                }
                else if (!loadSync.IsReleasedNativeFailureStageCurrent(null, null,
                    ReleasedNativeFailureStage.SyncReset))
                    return false;

                if (stage >= ReleasedNativeFailureStage.MultiplayerSessionCleared &&
                    LobbyGUI.IsMultiplayerSessionActive)
                    return false;
                if (stage >= ReleasedNativeFailureStage.OnlineCoopDisabled &&
                    online != null && online.IsOnlineCoopEnabled)
                    return false;
                if (stage < ReleasedNativeFailureStage.LobbyLeft
                        ? !IsLobbyRetainedForCleanup()
                        : !IsOwnedLobbyRetirementCurrent())
                    return false;
                if (stage >= ReleasedNativeFailureStage.GameStopped &&
                    Volatile.Read(ref gameStopped) == 0)
                    return false;
                return ReferenceEquals(MainGame.me, game) && !MainGame.game_started;
            }
            catch (Exception) { return false; }
        }

        // The exact session object, lobby, and attempt (or its departure
        // revocation) still stand: no successor session or attempt exists.
        private bool IsLobbyRetainedForCleanup() =>
            ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
            (transport.ActiveWorldEntryAttempt == null ||
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt)) &&
            lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == attempt.LobbyId;

        // Only this cleanup's own LeaveLobby happened: one attempt-generation
        // advance, no session, attempt, lobby, or successor character session.
        private bool IsOwnedLobbyRetirementCurrent() =>
            Volatile.Read(ref cleanupRetirementArmed) == 1 &&
            transport.WorldEntryAdmissionSession == null &&
            transport.ActiveWorldEntryAttempt == null &&
            !lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == 0UL &&
            transport.CurrentWorldEntryAttemptGeneration ==
                NextWorldEntryAttemptGeneration(cleanupAttemptGeneration) &&
            !SteamIdCharacterResolver.IsSessionActive &&
            (localHandle == null ||
                SteamIdCharacterResolver.SessionGeneration == registryGeneration);

        private static long NextWorldEntryAttemptGeneration(long generation) =>
            generation == long.MaxValue ? 1L : generation + 1L;

        private bool IsProfileStageCurrent(ReleasedNativeFailureStage stage)
        {
            object expectedAttempt = Volatile.Read(ref profileAttempt);
            object expectedPreparation = Volatile.Read(ref profilePreparation);
            bool cancelled = Volatile.Read(ref profileCancelled) != 0 ||
                stage >= ReleasedNativeFailureStage.ProfileCancelled;
            object pending = profiles?.PendingCharacterLoadPreparation;
            // Native entry may already have cancelled the preparation it
            // adopted to this route before reporting its failure.
            return ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                       expectedAttempt) &&
                (cancelled
                    ? pending == null
                    : ReferenceEquals(pending, expectedPreparation) ||
                      (expectedPreparation != null && pending == null));
        }

        private bool IsFailureResetExternalOwnerCurrent() =>
            Volatile.Read(ref terminalStarted) != 0 && Volatile.Read(ref retired) == 0 &&
            IsCapturedTargetsCurrent() && IsLobbyRetainedForCleanup() &&
            IsProfileStageCurrent(ReleasedNativeFailureStage.ProfileCancelled) &&
            ReferenceEquals(MainGame.me, game) && !MainGame.game_started;

        bool IReleasedNativeWorldEntryFailureOwner.Run(
            ReleasedNativeFailureStep step, string reason)
        {
            switch (step)
            {
                case ReleasedNativeFailureStep.CancelPreparedCharacter:
                {
                    object expectedAttempt = Volatile.Read(ref profileAttempt);
                    object expectedPreparation = Volatile.Read(ref profilePreparation);
                    if (profiles == null ||
                        (expectedAttempt == null && expectedPreparation == null) ||
                        (ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                             expectedAttempt) &&
                         profiles.PendingCharacterLoadPreparation == null))
                    {
                        Volatile.Write(ref profileCancelled, 1);
                        return true;
                    }
                    if (!profiles.TryCancelPreparedCharacterLoad(reason,
                            expectedPreparation, expectedAttempt) ||
                        !ReferenceEquals(profiles.PreparedCharacterLoadAttempt,
                            expectedAttempt) ||
                        profiles.PendingCharacterLoadPreparation != null)
                        return false;
                    Volatile.Write(ref profileCancelled, 1);
                    return true;
                }
                case ReleasedNativeFailureStep.ResetSync:
                    // The fallback may regard a retired cycle as this
                    // cleanup's own only after the reset actually began.
                    Interlocked.Exchange(ref resetStarted, 1);
                    if (!loadSync.ResetSyncStateForReleasedNativeFailure(cycle, attempt,
                            cosmetics, IsFailureResetExternalOwnerCurrent))
                        return false;
                    Interlocked.Exchange(ref syncReset, 1);
                    return true;
                case ReleasedNativeFailureStep.ClearMultiplayerSession:
                    if (!LobbyGUI.IsMultiplayerSessionActive) return true;
                    LobbyGUI.ClearMultiplayerSession();
                    return !LobbyGUI.IsMultiplayerSessionActive;
                case ReleasedNativeFailureStep.DisableOnlineCoop:
                    online?.DisableOnlineCoop();
                    return online == null || !online.IsOnlineCoopEnabled;
                case ReleasedNativeFailureStep.LeaveLobby:
                    if (Volatile.Read(ref cleanupRetirementArmed) != 0 ||
                        !IsLobbyRetainedForCleanup())
                        return false;
                    cleanupAttemptGeneration = transport.CurrentWorldEntryAttemptGeneration;
                    Volatile.Write(ref cleanupRetirementArmed, 1);
                    lobby.LeaveLobby("entrant_world_entry_failed");
                    return !lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == 0UL;
                case ReleasedNativeFailureStep.StopGame:
                    // No native game was started before handoff; stopping one
                    // here would tear down the menu world instead.
                    if (Volatile.Read(ref gameStopped) != 0 || MainGame.game_started ||
                        !ReferenceEquals(MainGame.me, game))
                        return false;
                    Interlocked.Exchange(ref gameStopped, 1);
                    return true;
                case ReleasedNativeFailureStep.HideLoading:
                    LoadingGUI.HideImmediate();
                    return true;
                case ReleasedNativeFailureStep.HideBackground:
                    LoadingGUI.ShowBlackBackground(false, false);
                    return true;
                case ReleasedNativeFailureStep.ResumeTime:
                    environment?.EnableTime(true);
                    return true;
                case ReleasedNativeFailureStep.FinishCosmetics:
                    cosmetics?.CompleteLoadingSynchronization();
                    return true;
                case ReleasedNativeFailureStep.ReleasePresentation:
                    loadSync.ReleaseNativeBootstrapFailurePresentation();
                    return true;
                case ReleasedNativeFailureStep.OpenMainMenu:
                    mainMenu?.Open(true);
                    Volatile.Write(ref cleanupMenuOpened, 1);
                    return true;
                case ReleasedNativeFailureStep.ShowFailure:
                    dialog?.OpenOK(FailureText(reason));
                    Volatile.Write(ref cleanupDialogShown, 1);
                    return true;
                default:
                    return false;
            }
        }

        void IReleasedNativeWorldEntryFailureOwner.Finish() => RetireQuietly();
    }
}
