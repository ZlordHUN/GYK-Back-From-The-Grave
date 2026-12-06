using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Client owner of one existing-save world entry before native handoff.
    /// From GAME_START until the received save's native read hands off to the
    /// native load (its first native reference write), this client has no
    /// native continuation, so no NotifyReadyForIntro can capture a deferred
    /// world-entry teardown. The owner is registered as
    /// the cycle's pre-handoff failure owner: a world-entry failure in that
    /// window (a departure, a revoked attempt, a lobby or session teardown)
    /// ends through one staged cleanup that leaves the lobby and opens the
    /// main menu, instead of a loading screen that waits forever. Transfer
    /// and load errors while the cycle still stands keep their own path back
    /// to the lobby. The owner carries no transfer, load, or gameplay
    /// authority.
    ///
    /// At the native handoff this owner retires and passes the cycle to a
    /// second instance of the same class, the map-restore owner for that exact
    /// attempt, cycle and session. From the first native reference write until
    /// the held native startup callback has run, this client's wrappers hold
    /// vanilla's map and startup callbacks, so a failure (the host leaving
    /// before the first map callback, or anything while the startup callback
    /// is held) has no native intro to wait for. The map-restore owner takes
    /// such a failure through the same staged cleanup, which in that span also
    /// stops the native game once the held map callback has restored the
    /// scene, and tells the player in a dialog and in chat. Its custody ends
    /// without cleanup when the startup callback ran or the lobby route took
    /// the failure; a later failure waits for the native intro as before.
    /// </summary>
    internal sealed class ReceivedSavePreHandoffOwner :
        IPreHandoffReceivedSaveOwner, IMapRestoreReceivedSaveOwner
    {
        private static readonly object Gate = new object();
        private static ReceivedSavePreHandoffOwner current;

        private readonly SteamP2PManager transport;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly GameLoadSync loadSync;
        private readonly object cycle;
        private readonly SteamLobbyManager lobby;
        private readonly LobbyGUI lobbyGui;
        private readonly JoinerProfileManager profiles;
        // The prepared character load this owner's cleanup must cancel: the
        // state at GAME_START, then exactly the one the received load adopts.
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
        private readonly ulong registryGeneration;
        private int terminalStarted;
        private int retired;
        private int handedOff;
        private int syncReset;
        private int resetStarted;
        private int profileCancelled;
        private int gameStopped;
        private int cleanupRetirementArmed;
        private long cleanupAttemptGeneration;
        private int cleanupMenuOpened;
        private int cleanupDialogShown;
        // The map-restore instance takes over at the native handoff; the
        // pre-handoff instance never has these set.
        private readonly bool mapRestore;
        private int mapRestoreEntered;

        private ReceivedSavePreHandoffOwner(SteamP2PManager ownedTransport,
            ActorOperationSessionBinding ownedSession,
            WorldEntryLoadAttempt ownedAttempt, GameLoadSync ownedLoadSync,
            object ownedCycle)
        {
            transport = ownedTransport;
            session = ownedSession;
            attempt = ownedAttempt;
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
            registryGeneration = SteamIdCharacterResolver.SessionGeneration;
        }

        // The map-restore instance: the exact captures of the pre-handoff
        // owner it succeeds (including the preparation that owner adopted),
        // never re-read from whatever is current at the handoff.
        private ReceivedSavePreHandoffOwner(ReceivedSavePreHandoffOwner predecessor)
        {
            transport = predecessor.transport;
            session = predecessor.session;
            attempt = predecessor.attempt;
            loadSync = predecessor.loadSync;
            cycle = predecessor.cycle;
            lobby = predecessor.lobby;
            lobbyGui = predecessor.lobbyGui;
            profiles = predecessor.profiles;
            profileAttempt = Volatile.Read(ref predecessor.profileAttempt);
            profilePreparation = Volatile.Read(ref predecessor.profilePreparation);
            online = predecessor.online;
            cosmetics = predecessor.cosmetics;
            environment = predecessor.environment;
            gui = predecessor.gui;
            guiSaveMenu = predecessor.guiSaveMenu;
            mainMenu = predecessor.mainMenu;
            dialog = predecessor.dialog;
            loadingGui = predecessor.loadingGui;
            game = predecessor.game;
            registryGeneration = predecessor.registryGeneration;
            mapRestore = true;
        }

        internal static ReceivedSavePreHandoffOwner Current
        {
            get { lock (Gate) return current; }
        }

        internal WorldEntryLoadAttempt Attempt => attempt;
        internal bool IsTerminalStarted => Volatile.Read(ref terminalStarted) != 0;
        internal bool IsRetired => Volatile.Read(ref retired) != 0;
        internal bool IsHandedOff => Volatile.Read(ref handedOff) != 0;
        /// <summary>The instance that owns the cycle from the native handoff.</summary>
        internal bool IsMapRestoreOwner => mapRestore;
        internal bool HasEnteredMapRestore => Volatile.Read(ref mapRestoreEntered) != 0;

        /// <summary>
        /// Takes the exact accepted existing-save attempt from the GAME_START
        /// handler as soon as GameLoadSync holds its pending cycle, before any
        /// transfer presentation is shown or the save is requested. Returns
        /// false when there is no such cycle to own, when this is not a
        /// non-host client session, when this attempt already has an owner, or
        /// when the cycle changed before the registration took it. Once
        /// registered, a session that does not fit ends through the staged
        /// cleanup, and this returns true.
        /// </summary>
        internal static bool TryBegin(SteamP2PManager transport,
            WorldEntryLoadAttempt attempt, out string error)
        {
            error = "the received-save load cycle is no longer pending";
            GameLoadSync loadSync = GameLoadSync.Instance;
            object cycle = loadSync?.CurrentWorldEntryCycle;
            if (transport == null || !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                attempt == null || attempt.IsNewGame ||
                string.IsNullOrEmpty(attempt.SaveSlotName) || loadSync == null ||
                cycle == null || !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, attempt) ||
                !loadSync.IsWaitingForAttempt(attempt))
                return false;
            ActorOperationSessionBinding session = transport.WorldEntryAdmissionSession;
            // The cleanup leaves the lobby and opens the main menu, so a host
            // session never registers for it.
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId == attempt.HostSteamId)
            {
                error = "this session is not a client of the host's saved game";
                return false;
            }

            var owner = new ReceivedSavePreHandoffOwner(transport, session, attempt,
                loadSync, cycle);
            ReceivedSavePreHandoffOwner stale = null;
            lock (Gate)
            {
                if (current != null && !current.IsRetired)
                {
                    if (ReferenceEquals(current.attempt, attempt))
                    {
                        error = "this load attempt already has a received-save owner";
                        return false;
                    }
                    // An owner of an earlier attempt can never own this cycle.
                    stale = current;
                }
                current = owner;
            }
            stale?.RetireQuietly();
            if (!loadSync.TryRegisterPreHandoffReceivedSave(owner, attempt, cycle,
                    owner.OnWorldEntryFailed))
            {
                owner.RetireQuietly();
                error = "the received-save load cycle changed before its owner took it";
                return false;
            }

            error = string.Empty;
            if (!attempt.MatchesSession(session) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt))
                owner.TryAbort("this client is not a member of the host's accepted load");
            else if (owner.profiles == null || owner.cosmetics == null || owner.game == null)
                owner.TryAbort("the keeper systems needed to load the shared game are unavailable");
            return true;
        }

        /// <summary>
        /// The live owner of exactly this attempt that has not begun its
        /// cleanup or handed off: the GAME_START handler continues only then.
        /// </summary>
        internal static bool IsLiveFor(WorldEntryLoadAttempt expectedAttempt)
        {
            ReceivedSavePreHandoffOwner owner = Current;
            return owner != null && expectedAttempt != null && !owner.mapRestore &&
                ReferenceEquals(owner.attempt, expectedAttempt) && !owner.IsRetired &&
                !owner.IsTerminalStarted && !owner.IsHandedOff &&
                owner.IsCycleStillOwned();
        }

        // The exact registration and its cycle still stand. Another path that
        // already ended the cycle (a transfer error returns to the lobby)
        // leaves nothing for this owner to clean up.
        private bool IsCycleStillOwned()
        {
            try
            {
                return loadSync != null &&
                    loadSync.IsPreHandoffEntrantRegistered(this, attempt, cycle) &&
                    (loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                         ReleasedNativeFailureStage.Pending) ||
                     loadSync.IsReleasedNativeFailureStageCurrent(cycle, attempt,
                         ReleasedNativeFailureStage.FailureLatched));
            }
            catch (Exception) { return false; }
        }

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

        private void OnWorldEntryFailed(string reason)
        {
            TryAbort(string.IsNullOrEmpty(reason)
                ? (mapRestore
                    ? "the shared world entry failed while the world was loading"
                    : "the shared world entry failed before the save was loaded")
                : reason);
        }

        void IPreHandoffReceivedSaveOwner.TrackPreparedCharacterLoad(
            object adoptedAttempt, object adoptedPreparation)
        {
            if (adoptedAttempt == null || Volatile.Read(ref terminalStarted) != 0 ||
                Volatile.Read(ref retired) != 0 || Volatile.Read(ref handedOff) != 0 ||
                !ReferenceEquals(profiles?.PreparedCharacterLoadAttempt, adoptedAttempt))
                return;
            Volatile.Write(ref profilePreparation, adoptedPreparation);
            Volatile.Write(ref profileAttempt, adoptedAttempt);
        }

        /// <summary>
        /// The received native read of this exact load handed off to the
        /// native load: vanilla's continuation now carries failures to their
        /// teardown, so this owner retires without cleanup and never claims
        /// the cycle again.
        /// </summary>
        void IPreHandoffReceivedSaveOwner.OnNativeReadHandedOff()
        {
            if (mapRestore || Volatile.Read(ref terminalStarted) != 0 ||
                Interlocked.Exchange(ref handedOff, 1) != 0)
                return;
            PassCycleToMapRestoreOwner();
            RetireQuietly();
        }

        // The cycle stays owned across the native handoff by a fresh instance
        // for the same attempt, cycle and session, registered in the slot this
        // owner just left. If it cannot be registered (the cycle failed in the
        // meantime), nothing owns the cycle, as before the handoff existed.
        private void PassCycleToMapRestoreOwner()
        {
            ReceivedSavePreHandoffOwner successor = null;
            bool installed = false;
            try
            {
                successor = new ReceivedSavePreHandoffOwner(this);
                if (loadSync != null && loadSync.TryRegisterMapRestoreReceivedSave(successor,
                        attempt, cycle, successor.OnWorldEntryFailed))
                {
                    lock (Gate)
                    {
                        if (ReferenceEquals(current, this))
                        {
                            current = successor;
                            installed = true;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                LogProblem("the map-restore owner could not start: " + exception.GetType().Name);
            }
            // Not installed: another attempt took the owner slot, or the cycle
            // could not register it. Its registration, if any, goes with it.
            if (!installed) successor?.RetireQuietly();
        }

        void IMapRestoreReceivedSaveOwner.OnMapRestoreEntered()
        {
            if (mapRestore) Interlocked.Exchange(ref mapRestoreEntered, 1);
        }

        void IMapRestoreReceivedSaveOwner.OnMapRestoreEnded()
        {
            if (!mapRestore || Volatile.Read(ref terminalStarted) != 0) return;
            RetireQuietly();
        }

        // --------------------------------------------------------- terminal

        /// <summary>
        /// The owner's single terminal before native handoff. It runs the
        /// staged cleanup for the exact registered cycle; if that cleanup
        /// cannot finish, the exact cycle's presentation is still unwound so
        /// no loading screen outlives it. Returns true when this owner took
        /// that cycle's cleanup claim.
        /// </summary>
        internal bool TryAbort(string reason) =>
            TryAbortCore(reason, out _, out _);

        private bool TryAbortCore(string reason, out bool completed, out bool leftLobby)
        {
            completed = false;
            leftLobby = false;
            if (Volatile.Read(ref retired) != 0 || Volatile.Read(ref handedOff) != 0 ||
                Interlocked.CompareExchange(ref terminalStarted, 1, 0) != 0)
                return false;
            string failure = string.IsNullOrWhiteSpace(reason)
                ? "the shared load ended before the save was loaded" : reason;
            LogProblem(failure);
            bool claimed = false;
            try
            {
                completed = loadSync != null &&
                    loadSync.TryAbortPreHandoffEntrantWorldEntry(this, attempt, cycle,
                        failure, out claimed);
            }
            catch (Exception exception)
            {
                LogProblem("the cleanup failed safely: " + exception.GetType().Name);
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
                if (loadSync == null || Volatile.Read(ref handedOff) != 0 ||
                    !loadSync.TryUnwindPreHandoffEntrantPresentation(this, attempt, cycle,
                        Volatile.Read(ref resetStarted) != 0, snapshot.IsCurrent,
                        out Func<bool> isFallbackScopeCurrent) ||
                    !notify || !isFallbackScopeCurrent())
                    return;

                if (Volatile.Read(ref cleanupMenuOpened) == 0)
                {
                    if (!isFallbackScopeCurrent() ||
                        !snapshot.IsCurrent() || !ReferenceEquals(GUIElements.me, gui) ||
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
                    // OpenOK may install a successor; no following UI effect
                    // may continue on behalf of this failed attempt.
                    isFallbackScopeCurrent();
                }
            }
            catch (Exception exception)
            {
                LogProblem("the presentation unwind failed safely: " +
                    exception.GetType().Name);
            }
        }

        // The ready client's world-entry failure prefix, followed by the
        // reason as one sentence. The map-restore owner also says the way out
        // unless the reason already does.
        private string FailureText(string reason)
        {
            string sentence = string.IsNullOrWhiteSpace(reason)
                ? "the shared load ended before the save was loaded" : reason.Trim();
            sentence = char.ToUpperInvariant(sentence[0]) + sentence.Substring(1);
            if (!sentence.EndsWith(".", StringComparison.Ordinal)) sentence += ".";
            if (mapRestore &&
                sentence.IndexOf("rejoin", StringComparison.OrdinalIgnoreCase) < 0 &&
                sentence.IndexOf("recreate", StringComparison.OrdinalIgnoreCase) < 0)
                sentence += " Please rejoin.";
            return "Could not start the shared game. " + sentence;
        }

        // The failure also stays in the chat history, where the next lobby
        // shows it after the dialog was dismissed.
        private static void ReportInChat(string text)
        {
            try { GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + text); }
            catch (Exception exception)
            {
                LogProblem("the failure could not be added to chat: " + exception.GetType().Name);
            }
        }

        private void RetireQuietly()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            try { loadSync?.ReleasePreHandoffEntrant(this); }
            catch (Exception) { }
            lock (Gate)
            {
                if (ReferenceEquals(current, this)) current = null;
            }
        }

        /// <summary>
        /// Lobby/transport teardown hook, called before LeaveLobby or
        /// ClearLobbySession tears anything down. An exact owner whose cycle
        /// still stands ends through its own staged cleanup, which leaves the
        /// lobby itself; the cleanup's own LeaveLobby passes through.
        /// </summary>
        internal static bool TryHandleSessionTeardown(SteamP2PManager capturedTransport,
            ActorOperationSessionBinding capturedSession,
            WorldEntryLoadAttempt capturedAttempt, string reason)
        {
            ReceivedSavePreHandoffOwner owner = Current;
            if (owner == null || capturedTransport == null || capturedSession == null ||
                owner.IsRetired || owner.IsTerminalStarted || owner.IsHandedOff ||
                !ReferenceEquals(owner.transport, capturedTransport) ||
                !ReferenceEquals(owner.session, capturedSession) ||
                capturedAttempt != null && !ReferenceEquals(owner.attempt, capturedAttempt))
                return false;
            PreHandoffPresentationContextSnapshot teardownSnapshot =
                PreHandoffPresentationContextSnapshot.Capture();
            if (!owner.IsCycleStillOwned())
            {
                owner.RetireQuietly();
                return false;
            }
            // A completed cleanup, a lobby leave, or a successor installed by
            // a synchronous callback replaces the caller's teardown. If the
            // exact entry snapshot is unchanged and cleanup did not finish,
            // let the caller continue tearing down the current session. The
            // caller's internal reason is logged; the player reads a plain
            // sentence.
            if (!string.IsNullOrWhiteSpace(reason)) LogProblem("teardown: " + reason);
            owner.TryAbortCore(owner.mapRestore
                    ? "the lobby closed while the world was loading"
                    : "the lobby closed while the save was loading",
                out bool completed, out bool leftLobby);
            return completed || leftLobby ||
                ReceivedSavePreHandoffOwner.Current != null &&
                    !ReferenceEquals(ReceivedSavePreHandoffOwner.Current, owner) ||
                teardownSnapshot.HasSuccessorSinceEntry();
        }

        /// <summary>
        /// Exact application-session retirement. An owner already inside its
        /// cleanup finishes there; any other owner of that session retires
        /// without touching state a successor may own, unwinding only
        /// presentation its exact cycle still holds.
        /// </summary>
        internal static void RetireForSession(SteamP2PManager retiringTransport,
            ActorOperationSessionBinding retiringSession)
        {
            if (retiringSession == null) return;
            ReceivedSavePreHandoffOwner owner = Current;
            if (owner == null || owner.IsTerminalStarted ||
                !ReferenceEquals(owner.transport, retiringTransport) ||
                !ReferenceEquals(owner.session, retiringSession))
                return;
            if (Volatile.Read(ref owner.retired) != 0 ||
                Volatile.Read(ref owner.handedOff) != 0 ||
                Interlocked.CompareExchange(ref owner.terminalStarted, 1, 0) != 0)
                return;
            LogProblem("the lobby session ended before the save was loaded");
            owner.UnwindExactPresentation(null, notify: false);
            owner.RetireQuietly();
        }

        private static void LogProblem(string message)
        {
            try { CoopMod.Logger.LogWarning("[SaveTransfer] Received-save owner: " + message); }
            catch (Exception) { }
        }

        // ------------------------------------------------- staged cleanup

        bool IReleasedNativeWorldEntryFailureOwner.Matches(GameLoadSync sync,
            WorldEntryLoadAttempt expectedAttempt, object expectedCycle) =>
            ReferenceEquals(sync, loadSync) && ReferenceEquals(expectedAttempt, attempt) &&
            ReferenceEquals(expectedCycle, cycle) && attempt != null && cycle != null &&
            Volatile.Read(ref handedOff) == 0;

        // No native world was activated before handoff, so no root proof can
        // belong to this owner.
        bool IReleasedNativeWorldEntryFailureOwner.OwnsActivatedRoots(
            IWorldGenerationNativeRootProof roots) => false;

        // Every check is a passive identity read: the host's departure is the
        // ordinary reason for this cleanup, so a live-session query would
        // refuse exactly the case it must clean up. A successor is instead
        // excluded by exact captured objects.
        bool IReleasedNativeWorldEntryFailureOwner.IsCurrent(
            ReleasedNativeFailureStage stage) => IsFailureOwnerPassivelyCurrent(stage);

        bool IReleasedNativeWorldEntryFailureOwner.IsPassivelyCurrent(
            ReleasedNativeFailureStage stage) => IsFailureOwnerPassivelyCurrent(stage);

        private bool IsFailureOwnerPassivelyCurrent(ReleasedNativeFailureStage stage)
        {
            try
            {
                if (Volatile.Read(ref terminalStarted) == 0 ||
                    Volatile.Read(ref retired) != 0 || Volatile.Read(ref handedOff) != 0 ||
                    loadSync == null || transport == null || lobby == null ||
                    session == null || !IsCapturedTargetsCurrent() ||
                    !IsProfileStageCurrent(stage))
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
            SteamIdCharacterResolver.SessionGeneration == registryGeneration;

        private static long NextWorldEntryAttemptGeneration(long generation) =>
            generation == long.MaxValue ? 1L : generation + 1L;

        private bool IsProfileStageCurrent(ReleasedNativeFailureStage stage)
        {
            object expectedAttempt = Volatile.Read(ref profileAttempt);
            object expectedPreparation = Volatile.Read(ref profilePreparation);
            bool cancelled = Volatile.Read(ref profileCancelled) != 0 ||
                stage >= ReleasedNativeFailureStage.ProfileCancelled;
            object pending = profiles?.PendingCharacterLoadPreparation;
            // The received load may already have cancelled the preparation it
            // adopted to this owner before the failure reached it.
            return ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                       expectedAttempt) &&
                (cancelled
                    ? pending == null
                    : ReferenceEquals(pending, expectedPreparation) ||
                      (expectedPreparation != null && pending == null));
        }

        private bool IsFailureResetExternalOwnerCurrent() =>
            Volatile.Read(ref terminalStarted) != 0 && Volatile.Read(ref retired) == 0 &&
            Volatile.Read(ref handedOff) == 0 && IsCapturedTargetsCurrent() &&
            IsLobbyRetainedForCleanup() &&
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
                    // The fallback may treat a retired cycle as this cleanup's
                    // own only once this reset has started.
                    Interlocked.Exchange(ref resetStarted, 1);
                    if (!loadSync.ResetSyncStateForReleasedNativeFailure(cycle, attempt,
                            cosmetics, IsFailureResetExternalOwnerCurrent))
                        return false;
                    Interlocked.Exchange(ref syncReset, 1);
                    return true;
                case ReleasedNativeFailureStep.ClearMultiplayerSession:
                    // As the ready client's failure does, this also forgets
                    // the lobby's pending attempt, so late transfer callbacks
                    // find nothing to load.
                    LobbyGUI.ClearMultiplayerSession();
                    return !LobbyGUI.IsMultiplayerSessionActive;
                case ReleasedNativeFailureStep.DisableOnlineCoop:
                    online?.DisableOnlineCoop();
                    return online == null || !online.IsOnlineCoopEnabled;
                case ReleasedNativeFailureStep.LeaveLobby:
                    // Leaving also retires the transfer: the lobby session
                    // teardown resets the save transfer and the attempt.
                    if (Volatile.Read(ref cleanupRetirementArmed) != 0 ||
                        !IsLobbyRetainedForCleanup())
                        return false;
                    cleanupAttemptGeneration = transport.CurrentWorldEntryAttemptGeneration;
                    Volatile.Write(ref cleanupRetirementArmed, 1);
                    lobby.LeaveLobby("received_save_world_entry_failed");
                    return !lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == 0UL;
                case ReleasedNativeFailureStep.StopGame:
                    // No native game was started before handoff, nor before
                    // the held map callback restored the scene; stopping one
                    // there would tear down the menu world instead. Once the
                    // scene is restored the native game is stopped as vanilla's
                    // own return to the main menu does.
                    if (Volatile.Read(ref gameStopped) != 0 || MainGame.game_started ||
                        !ReferenceEquals(MainGame.me, game))
                        return false;
                    Interlocked.Exchange(ref gameStopped, 1);
                    if (mapRestore && Volatile.Read(ref mapRestoreEntered) != 0)
                        guiSaveMenu?.StopPlayingGame();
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
                {
                    string text = FailureText(reason);
                    if (mapRestore)
                    {
                        ReportInChat(text);
                        // Chat delivery is callback-capable UI work: it may
                        // install a successor session, cycle, or menu. The
                        // dialog may not then be layered over that successor.
                        if (!IsFailureOwnerPassivelyCurrent(
                                ReleasedNativeFailureStage.MainMenuOpened))
                            return false;
                    }
                    dialog?.OpenOK(text);
                    Volatile.Write(ref cleanupDialogShown, 1);
                    return true;
                }
                default:
                    return false;
            }
        }

        void IReleasedNativeWorldEntryFailureOwner.Finish() => RetireQuietly();
    }

    /// <summary>
    /// Passive entry snapshot for the presentation-only fallback. It records
    /// whichever session/profile/UI owners exist when fallback begins, even if
    /// they already differ from the failed owner's original captures. A later
    /// callback must leave that current state intact before the old owner may
    /// continue resetting or presenting UI.
    /// </summary>
    internal sealed class PreHandoffPresentationContextSnapshot
    {
        private readonly SteamP2PManager transport;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt activeAttempt;
        private readonly long attemptGeneration;
        private readonly SteamLobbyManager lobby;
        private readonly bool lobbyWasInLobby;
        private readonly ulong lobbyId;
        private readonly LobbyGUI lobbyGui;
        private readonly JoinerProfileManager profiles;
        private readonly object profileAttempt;
        private readonly object profilePreparation;
        private readonly OnlineCoopManager online;
        private readonly CosmeticsSync cosmetics;
        private readonly EnvironmentEngine environment;
        private readonly GUIElements gui;
        private readonly SaveSlotsMenuGUI saveMenu;
        private readonly MainMenuGUI mainMenu;
        private readonly DialogGUI dialog;
        private readonly LoadingGUI loadingGui;
        private readonly MainGame game;
        private readonly object world;
        private readonly object worldRoot;
        private readonly object player;
        private readonly object playerCharacter;
        private readonly object save;
        private readonly bool gameStarted;
        private readonly bool multiplayerSessionActive;
        private readonly GameLoadSync loadSync;
        private readonly object worldEntryCycle;
        private readonly WorldEntryLoadAttempt worldEntryAttempt;

        private PreHandoffPresentationContextSnapshot()
        {
            transport = SteamP2PManager.Instance;
            session = transport?.WorldEntryAdmissionSession;
            activeAttempt = transport?.ActiveWorldEntryAttempt;
            attemptGeneration = transport?.CurrentWorldEntryAttemptGeneration ?? 0L;
            lobby = SteamLobbyManager.Instance;
            lobbyWasInLobby = lobby?.IsInLobby ?? false;
            lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
            lobbyGui = LobbyGUI.Instance;
            profiles = JoinerProfileManager.Instance;
            profileAttempt = profiles?.PreparedCharacterLoadAttempt;
            profilePreparation = profiles?.PendingCharacterLoadPreparation;
            online = OnlineCoopManager.Instance;
            cosmetics = CosmeticsSync.Instance;
            environment = EnvironmentEngine.me;
            gui = GUIElements.me;
            saveMenu = gui?.saves;
            mainMenu = gui?.main_menu;
            dialog = gui?.dialog;
            loadingGui = gui?.loading;
            game = MainGame.me;
            world = game?.world;
            worldRoot = game?.world_root;
            player = game?.player;
            playerCharacter = game?.player_char;
            save = game?.save;
            gameStarted = MainGame.game_started;
            multiplayerSessionActive = LobbyGUI.IsMultiplayerSessionActive;
            loadSync = GameLoadSync.Instance;
            worldEntryCycle = loadSync?.CurrentWorldEntryCycle;
            worldEntryAttempt = loadSync?.CurrentWorldEntryAttempt;
        }

        internal static PreHandoffPresentationContextSnapshot Capture() =>
            new PreHandoffPresentationContextSnapshot();

        internal bool IsCurrent()
        {
            SteamP2PManager currentTransport = SteamP2PManager.Instance;
            SteamLobbyManager currentLobby = SteamLobbyManager.Instance;
            JoinerProfileManager currentProfiles = JoinerProfileManager.Instance;
            GUIElements currentGui = GUIElements.me;
            MainGame currentGame = MainGame.me;
            return ReferenceEquals(currentTransport, transport) &&
                ReferenceEquals(currentTransport?.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(currentTransport?.ActiveWorldEntryAttempt, activeAttempt) &&
                (currentTransport?.CurrentWorldEntryAttemptGeneration ?? 0L) ==
                    attemptGeneration &&
                ReferenceEquals(currentLobby, lobby) &&
                (currentLobby?.IsInLobby ?? false) == lobbyWasInLobby &&
                (currentLobby?.CurrentLobbyID.m_SteamID ?? 0UL) == lobbyId &&
                ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
                ReferenceEquals(currentProfiles, profiles) &&
                ReferenceEquals(currentProfiles?.PreparedCharacterLoadAttempt,
                    profileAttempt) &&
                ReferenceEquals(currentProfiles?.PendingCharacterLoadPreparation,
                    profilePreparation) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) &&
                ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
                ReferenceEquals(EnvironmentEngine.me, environment) &&
                ReferenceEquals(currentGui, gui) &&
                ReferenceEquals(currentGui?.saves, saveMenu) &&
                ReferenceEquals(currentGui?.main_menu, mainMenu) &&
                ReferenceEquals(currentGui?.dialog, dialog) &&
                ReferenceEquals(currentGui?.loading, loadingGui) &&
                ReferenceEquals(currentGame, game) &&
                ReferenceEquals(currentGame?.world, world) &&
                ReferenceEquals(currentGame?.world_root, worldRoot) &&
                ReferenceEquals(currentGame?.player, player) &&
                ReferenceEquals(currentGame?.player_char, playerCharacter) &&
                ReferenceEquals(currentGame?.save, save) &&
                MainGame.game_started == gameStarted &&
                LobbyGUI.IsMultiplayerSessionActive == multiplayerSessionActive;
        }

        internal bool HasSuccessorSinceEntry()
        {
            SteamP2PManager currentTransport = SteamP2PManager.Instance;
            if (currentTransport != null && !ReferenceEquals(currentTransport, transport))
                return true;
            if (currentTransport != null &&
                (currentTransport.WorldEntryAdmissionSession != null &&
                    !ReferenceEquals(currentTransport.WorldEntryAdmissionSession, session) ||
                 currentTransport.ActiveWorldEntryAttempt != null &&
                    !ReferenceEquals(currentTransport.ActiveWorldEntryAttempt, activeAttempt)))
                return true;

            GameLoadSync currentLoadSync = GameLoadSync.Instance;
            if (currentLoadSync != null && !ReferenceEquals(currentLoadSync, loadSync))
                return true;
            if (ReferenceEquals(currentLoadSync, loadSync) && currentLoadSync != null &&
                (currentLoadSync.CurrentWorldEntryCycle != null &&
                    !ReferenceEquals(currentLoadSync.CurrentWorldEntryCycle,
                        worldEntryCycle) ||
                 currentLoadSync.CurrentWorldEntryAttempt != null &&
                    !ReferenceEquals(currentLoadSync.CurrentWorldEntryAttempt,
                        worldEntryAttempt)))
                return true;

            SteamLobbyManager currentLobby = SteamLobbyManager.Instance;
            if (currentLobby != null && !ReferenceEquals(currentLobby, lobby)) return true;
            if (currentLobby != null && currentLobby.IsInLobby &&
                (!lobbyWasInLobby || currentLobby.CurrentLobbyID.m_SteamID != lobbyId))
                return true;

            JoinerProfileManager currentProfiles = JoinerProfileManager.Instance;
            if (currentProfiles != null && !ReferenceEquals(currentProfiles, profiles))
                return true;
            if (currentProfiles != null &&
                (currentProfiles.PreparedCharacterLoadAttempt != null &&
                    !ReferenceEquals(currentProfiles.PreparedCharacterLoadAttempt,
                        profileAttempt) ||
                 currentProfiles.PendingCharacterLoadPreparation != null &&
                    !ReferenceEquals(currentProfiles.PendingCharacterLoadPreparation,
                        profilePreparation)))
                return true;

            GUIElements currentGui = GUIElements.me;
            if (currentGui != null && !ReferenceEquals(currentGui, gui)) return true;
            if (currentGui != null &&
                (!ReferenceEquals(currentGui.main_menu, mainMenu) ||
                 !ReferenceEquals(currentGui.dialog, dialog) ||
                 !ReferenceEquals(currentGui.loading, loadingGui)))
                return true;

            MainGame currentGame = MainGame.me;
            if (currentGame != null && !ReferenceEquals(currentGame, game)) return true;
            if (currentGame != null &&
                ((!ReferenceEquals(currentGame.world, world) && currentGame.world != null) ||
                 (!ReferenceEquals(currentGame.world_root, worldRoot) &&
                    currentGame.world_root != null) ||
                 (!ReferenceEquals(currentGame.player, player) && currentGame.player != null) ||
                 (!ReferenceEquals(currentGame.player_char, playerCharacter) &&
                    currentGame.player_char != null) ||
                 (!ReferenceEquals(currentGame.save, save) && currentGame.save != null)))
                return true;

            return LobbyGUI.IsMultiplayerSessionActive && !multiplayerSessionActive;
        }
    }
}
