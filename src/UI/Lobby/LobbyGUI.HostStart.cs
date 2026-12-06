using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.UI
{
    public partial class LobbyGUI
    {
        // Decision 31: how long the newcomers refused before commit have to leave the lobby
        // after a pre-commit departure. No existing world-entry budget describes a
        // departure, so this is a local deadline. A newcomer that leaves on the refusal
        // does so within a few frames; one that is still present after this ends the
        // start on today's failure path.
        private const float RefusedNewcomerDepartureWaitSeconds = 30f;

        private static object activeHostStartDispatch;
        // The start that owns the dispatch above, kept so the lobby save list can
        // ask which slot it is using. Released when its reservation fails or it
        // is superseded; the next press replaces it.
        private static HostStartAuthority activeHostStartAuthority;

        private static long HostStartTimingBegin() =>
            System.Diagnostics.Stopwatch.GetTimestamp();

        private static void HostStartTimingEnd(string name, long started)
        {
            if (started == 0L) return;
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            CoopMod.Logger.LogInfo("[MenuTiming] " + name + ": " +
                elapsed * 1000L / System.Diagnostics.Stopwatch.Frequency + "ms");
        }

        /// <summary>
        /// True only while the kept host start owns a world-entry attempt it
        /// reserved itself, selected this slot and is still current. Asking
        /// changes nothing. A start that failed, was superseded, or reached the
        /// game holds nothing; an unreadable start holds its slot (fail closed).
        /// </summary>
        internal static bool IsSaveSlotHeldByHostStart(string filename)
        {
            HostStartAuthority authority = activeHostStartAuthority;
            // A press that found the lobby's attempt already spent ended at once
            // with every fence still current: only an attempt the start reserved
            // itself makes it a holder.
            if (authority == null || string.IsNullOrEmpty(filename) ||
                authority.Attempt == null ||
                ReferenceEquals(authority.Attempt, authority.InitialAttempt) ||
                !string.Equals(authority.SelectedSlot?.filename_no_extension, filename,
                    StringComparison.Ordinal))
                return false;
            try
            {
                // The fence the start itself applies: once its save claim is armed
                // it must still own that claim; before that, it owns none.
                return authority.IsCurrent(requireSaveClaim: authority.HasSaveClaim);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[UI] Could not read the host start; its save stays held: " + ex.Message);
                return true;
            }
        }

        private static void ReleaseHostStart(HostStartAuthority authority)
        {
            if (ReferenceEquals(unstartedHostStart?.Authority, authority))
                ClearUnstartedHostStart();
            if (ReferenceEquals(activeHostStartAuthority, authority))
                activeHostStartAuthority = null;
            if (authority != null)
            {
                authority.Released = true;
                authority.RefusedNewcomers.Clear();
            }
        }

        // B2a: the no-newcomer host start that has reserved its attempt and not yet
        // sent GAME_START. Only this start may be rebuilt when a required member leaves.
        private sealed class UnstartedHostStart
        {
            internal readonly LobbyGUI Gui;
            internal readonly HostStartAuthority Authority;
            internal readonly SaveSlotData SelectedSlot;
            internal readonly SaveSlotsMenuGUI SaveMenu;

            internal UnstartedHostStart(LobbyGUI gui, HostStartAuthority authority,
                SaveSlotData selectedSlot, SaveSlotsMenuGUI saveMenu)
            {
                Gui = gui;
                Authority = authority;
                SelectedSlot = selectedSlot;
                SaveMenu = saveMenu;
            }
        }

        private static UnstartedHostStart unstartedHostStart;

        private void ArmUnstartedHostStart(HostStartAuthority authority,
            SaveSlotData selectedSlot, SaveSlotsMenuGUI saveMenu)
        {
            SteamP2PManager transport = authority?.Transport;
            if (transport == null) return;
            ClearUnstartedHostStart();
            unstartedHostStart = new UnstartedHostStart(this, authority, selectedSlot, saveMenu);
            transport.UnstartedRosterDeparture += OnUnstartedRosterDeparture;
        }

        private static void ClearUnstartedHostStart()
        {
            UnstartedHostStart pending = unstartedHostStart;
            unstartedHostStart = null;
            if (pending?.Authority?.Transport != null)
                pending.Authority.Transport.UnstartedRosterDeparture -= OnUnstartedRosterDeparture;
        }

        // Runs inside the departure callback, so it only schedules the rebuild for a
        // later frame, after the synchronous start chain that observed the departure has
        // returned.
        private static void OnUnstartedRosterDeparture(WorldEntryLoadAttempt attempt)
        {
            UnstartedHostStart pending = unstartedHostStart;
            if (pending == null || attempt == null ||
                !ReferenceEquals(pending.Authority.Attempt, attempt) || pending.Gui == null)
                return;
            pending.Gui.StartCoroutine(pending.Gui.RebuildUnstartedHostStart(pending, attempt));
        }

        private System.Collections.IEnumerator RebuildUnstartedHostStart(
            UnstartedHostStart pending, WorldEntryLoadAttempt departed)
        {
            yield return null;
            if (!ReferenceEquals(unstartedHostStart, pending) ||
                !ReferenceEquals(pending.Authority.Attempt, departed))
                yield break;
            HostStartAuthority authority = pending.Authority;
            SteamP2PManager transport = authority.Transport;
            if (transport == null || CampaignNewcomerHostEnrollment.IsActive)
            {
                ClearUnstartedHostStart();
                yield break;
            }

            // 1. Cancel the armed local save once: the captured reservation is checked
            // by CancelLocalHostStart, and the field is cleared so no second cancel runs.
            if (authority.SaveReservation != null)
            {
                SaveSystemPatches.CancelLocalHostStart(pending.SaveMenu, authority.SaveReservation);
                authority.SaveReservation = null;
            }
            authority.HasSaveClaim = false;

            // 2. Reset the waiting-for-players state of the departed attempt.
            if (ReferenceEquals(authority.LoadSync?.CurrentWorldEntryAttempt, departed))
                authority.LoadSync.ResetSyncState();

            // 3. Re-freeze on R' under the same claim; the transport retires the departed
            // attempt, its generation and its served receipts before the new one is active.
            // Every declined rebuild, after the save was cancelled, ends the start visibly with
            // its reason; a silent decline would leave the host waiting with nothing happening.
            if (!transport.TryPrepareUnstartedRebuild(departed, pending.Authority.RefusedNewcomers,
                    out WorldEntryLoadAttempt rebuilt, out bool exhausted))
            {
                ClearUnstartedHostStart();
                FailHostStartForNewcomers(authority, exhausted
                    ? "a player left before the game started, and the start could not be re-formed again"
                    : "a player left before the game started, and the start could not be re-formed");
                yield break;
            }

            // 4. Restart the same start from its save selection, with the new attempt.
            if (!authority.AcceptReservedAttempt(rebuilt))
            {
                ClearUnstartedHostStart();
                FailHostStartForNewcomers(authority,
                    "a player left before the game started, and the re-formed start was refused");
                yield break;
            }
            ContinueHostStart(authority, pending.SelectedSlot, rebuilt, pending.SaveMenu);
        }

        private sealed class HostStartAuthority
        {
            internal readonly LobbyGUI Gui;
            internal readonly object Dispatch;
            internal readonly SaveSelectorPanel Selector;
            internal readonly GUIElements GuiElements;
            internal readonly SaveSlotsMenuGUI SaveMenu;
            internal readonly SteamLobbyManager Lobby;
            internal readonly SteamP2PManager Transport;
            internal readonly GameLoadSync LoadSync;
            internal readonly OnlineCoopManager Online;
            internal readonly MainGame Game;
            internal readonly object WorldRoot;
            internal readonly GameSave Save;
            internal readonly SaveSlotData GameSaveSlot;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly ulong LobbyId;
            internal readonly WorldEntryLoadAttempt InitialAttempt;
            internal SaveSlotData SelectedSlot;
            internal GameSave SelectedLinkedSave;
            internal WorldEntryLoadAttempt Attempt;
            internal object SaveReservation;
            internal bool HasSaveClaim;
            // Decision 31: newcomers refused before commit by a pre-commit departure. Scoped
            // to this start: cleared when it is released or reaches GAME_START.
            internal readonly HashSet<ulong> RefusedNewcomers = new HashSet<ulong>();
            internal bool Released;

            internal HostStartAuthority(LobbyGUI gui, object dispatch,
                SaveSelectorPanel selector, GUIElements guiElements,
                SaveSlotsMenuGUI saveMenu)
            {
                Gui = gui;
                Dispatch = dispatch;
                Selector = selector;
                GuiElements = guiElements;
                SaveMenu = saveMenu;
                Lobby = SteamLobbyManager.Instance;
                Transport = SteamP2PManager.Instance;
                LoadSync = GameLoadSync.Instance;
                Online = OnlineCoopManager.Instance;
                Game = MainGame.me;
                WorldRoot = Game?.world_root;
                Save = Game?.save;
                GameSaveSlot = Game?.save_slot;
                LobbyId = Lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                InitialAttempt = Transport?.ActiveWorldEntryAttempt;
                Attempt = InitialAttempt;
                ActorOperationSessionBinding session = null;
                if (LobbyId != 0UL)
                    ActorOperationSession.TryGetLobbyBinding(LobbyId, out session);
                Session = session;
            }

            internal bool IsCurrent(bool requireSaveClaim) =>
                IsCurrentCore(requireSaveClaim, compareAttempt: true);

            /// <summary>
            /// The start's own lobby and session before GAME_START, whatever
            /// became of its UI custody or attempt. A deferred start that can no
            /// longer continue still owns closing this lobby, because its
            /// attempt reservation is spent.
            /// </summary>
            internal bool IsLobbySessionCurrent()
            {
                try
                {
                    return !MainGame.game_started && Lobby != null && Transport != null &&
                        Session != null && LobbyId != 0UL &&
                        ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                        ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                        Lobby.IsInLobby && Lobby.IsHost &&
                        Lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                        ReferenceEquals(Transport.WorldEntryAdmissionSession, Session);
                }
                catch (Exception) { return false; }
            }

            private bool IsCurrentCore(bool requireSaveClaim, bool compareAttempt)
            {
                if (!ReferenceEquals(activeHostStartDispatch, Dispatch) ||
                    !ReferenceEquals(LobbyGUI.Instance, Gui) ||
                    !ReferenceEquals(Gui.saveSelectorPanel, Selector) ||
                    !ReferenceEquals(GUIElements.me, GuiElements) ||
                    !ReferenceEquals(GuiElements?.saves, SaveMenu) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(GameLoadSync.Instance, LoadSync) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !ReferenceEquals(MainGame.me, Game) || MainGame.game_started ||
                    !ReferenceEquals(Game?.world_root, WorldRoot) ||
                    !ReferenceEquals(Game?.save, Save) ||
                    !ReferenceEquals(Game?.save_slot, GameSaveSlot) ||
                    Lobby?.IsInLobby != true || !Lobby.IsHost ||
                    Lobby.CurrentLobbyID.m_SteamID != LobbyId || Transport == null ||
                    !ReferenceEquals(Transport.WorldEntryAdmissionSession, Session) ||
                    (compareAttempt &&
                     !ReferenceEquals(Transport.ActiveWorldEntryAttempt, Attempt)) ||
                    Session == null || Session.Role != ActorOperationSessionRole.Host ||
                    Session.LobbyId != LobbyId ||
                    !ActorOperationSession.TryGetLocalBinding(LobbyId,
                        Session.LocalActorSteamId,
                        out ActorOperationSessionBinding currentSession) ||
                    !ReferenceEquals(currentSession, Session))
                    return false;

                if (SelectedSlot != null &&
                    (!ReferenceEquals(SelectedSlot.linked_save, SelectedLinkedSave) ||
                     !ReferenceEquals(Selector?.GetSelectedSlot(), SelectedSlot)))
                    return false;
                if (Attempt != null && !Attempt.MatchesSession(Session))
                    return false;
                if (SaveReservation != null &&
                    !SaveSystemPatches.IsCurrentLocalHostStartOperation(SaveMenu,
                        SelectedSlot, Attempt, SaveReservation, requireSaveClaim))
                    return false;
                return true;
            }

            internal bool AcceptReservedAttempt(WorldEntryLoadAttempt attempt)
            {
                if (!IsCurrentCore(requireSaveClaim: false, compareAttempt: false) ||
                    !ReferenceEquals(Transport.ActiveWorldEntryAttempt, attempt))
                    return false;
                Attempt = attempt;
                return IsCurrent(requireSaveClaim: false);
            }

            internal void AcceptSaveOperation(object reservation, bool hasClaim)
            {
                SaveReservation = reservation;
                HasSaveClaim = hasClaim;
            }
        }

        /// <summary>
        /// The production host-start caller keeps the invocation's original
        /// lobby, session, world and UI custody through every pre-handoff
        /// callback. A reentrant start supersedes this invocation immediately.
        /// </summary>
        private void RunHostStartWithReceiptScope()
        {
            long timingStarted = HostStartTimingBegin();
            using (CheckpointNativeMaterializationReadReceipt.EnterCurrentCheckScope())
            {
                try { OnHostStartGame(); }
                finally { HostStartTimingEnd("host start click", timingStarted); }
            }
        }

        private void OnHostStartGame()
        {
            if (BlockReentrantLegacyHostStart())
                return;

            // A start waiting for its newcomers' keepers owns this lobby's only
            // attempt; another press must not supersede it.
            if (CampaignNewcomerHostEnrollment.IsActive)
            {
                ChatManager.AddMessage(
                    "[System] Keepers for new players are still being created; please wait.");
                return;
            }
            object dispatch = new object();
            activeHostStartDispatch = dispatch;
            SaveSelectorPanel selector = saveSelectorPanel;
            GUIElements guiElements = GUIElements.me;
            SaveSlotsMenuGUI saveMenu = guiElements?.saves;
            var authority = new HostStartAuthority(this, dispatch, selector,
                guiElements, saveMenu);
            activeHostStartAuthority = authority;

            CoopMod.Logger.LogInfo("[UI] Host starting game...");
            if (!authority.IsCurrent(requireSaveClaim: false)) return;

            int totalCount = authority.Lobby.GetLobbyMemberCount();
            if (!authority.IsCurrent(requireSaveClaim: false)) return;

            MainMenuPatches.IsMultiplayerSaveMode = true;

            if (totalCount > 1 && !LobbyReadySystem.CheckAllPlayersReady())
            {
                if (!authority.IsCurrent(requireSaveClaim: false)) return;
                int readyCount = LobbyReadySystem.GetReadyPlayerCount();
                if (!authority.IsCurrent(requireSaveClaim: false)) return;
                ChatManager.AddMessage($"[System] Waiting for players to ready up ({readyCount}/{totalCount} ready)");
                return;
            }
            if (!authority.IsCurrent(requireSaveClaim: false)) return;

            if (selector != null)
            {
                if (!selector.HasSelection())
                {
                    if (authority.IsCurrent(requireSaveClaim: false))
                        ChatManager.AddMessage("[System] Please select a save slot first!");
                    return;
                }
                if (!authority.IsCurrent(requireSaveClaim: false)) return;

                SaveSlotData selectedSlot = selector.GetSelectedSlot();
                bool selectedSlotDamaged = selectedSlot != null &&
                    CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        selectedSlot.filename_no_extension) &&
                    CheckpointNativeMaterializationPatches.IsDamagedSlot(selectedSlot);
                if (!authority.IsCurrent(requireSaveClaim: false)) return;
                if (selectedSlotDamaged)
                {
                    ChatManager.AddMessage(
                        "[System] This save is damaged and unavailable. Select a healthy save.");
                    return;
                }
                authority.SelectedSlot = selectedSlot;
                authority.SelectedLinkedSave = selectedSlot?.linked_save;
                if (!authority.IsCurrent(requireSaveClaim: false)) return;

                // The legacy route is intentionally a lobby host-start branch:
                // it confirms and reads privately before this ordinary path
                // reserves or advertises the world entry to peers.
                if (TryHandleLegacyHostStartSelection(authority,
                        ref selectedSlot, saveMenu))
                    return;
                if (!authority.IsCurrent(requireSaveClaim: false)) return;

                // The attempt names the slot by its native filename: every
                // receiver compares the host's slot filename with it, and the
                // checkpoint lane classifies it as a managed campaign name.
                string saveSlotName = selectedSlot?.filename_no_extension ?? string.Empty;
                CoopMod.Logger.LogInfo(
                    $"[UI] Selected save slot: {selectedSlot?.real_time ?? string.Empty} ({saveSlotName})");
                if (!authority.IsCurrent(requireSaveClaim: false)) return;

                WorldEntryLoadAttempt attempt = null;
                // A one-member online host still owns a real native world.
                // Mint its generation now so later running-game joins inherit
                // that lifetime instead of choosing one from their own load.
                if (authority.Session != null && authority.Session.Role ==
                    ActorOperationSessionRole.Host)
                {
                    bool reserved = authority.Transport.TryReserveWorldEntryLoad(
                        selectedSlot == null, saveSlotName, out attempt);
                    if (!authority.AcceptReservedAttempt(attempt)) return;
                    if (!reserved)
                    {
                        ReleaseHostStart(authority);
                        ChatManager.AddMessage(
                            "[System] Could not reserve a safe load. Please recreate the lobby.");
                        return;
                    }
                }

                // A never-enrolled lobby member gets a keeper first; the start then
                // resumes from the same reserved attempt.
                long newcomerTiming = HostStartTimingBegin();
                try
                {
                    if (selectedSlot != null && attempt != null &&
                        TryDeferHostStartForNewcomers(authority, selectedSlot, attempt, saveMenu))
                        return;
                }
                finally { HostStartTimingEnd("host start: newcomer check", newcomerTiming); }
                // No newcomer enrolls: this is the B2a window, before any publication.
                if (attempt != null)
                    ArmUnstartedHostStart(authority, selectedSlot, saveMenu);
                ContinueHostStart(authority, selectedSlot, attempt, saveMenu);
            }
            else
            {
                CoopMod.Logger.LogWarning("[UI] Save selector panel not available");
                if (authority.IsCurrent(requireSaveClaim: false))
                    ChatManager.AddMessage("[System] Please select a save slot first!");
            }
        }

        /// <summary>
        /// The part of a host start after the attempt is reserved. It runs
        /// directly, or, when never-enrolled lobby members first get keepers,
        /// from that enrollment's continuation with the same reserved attempt.
        /// </summary>
        private void ContinueHostStart(HostStartAuthority authority,
            SaveSlotData selectedSlot, WorldEntryLoadAttempt attempt,
            SaveSlotsMenuGUI saveMenu)
        {
            if (selectedSlot != null)
            {
                long claimTiming = HostStartTimingBegin();
                SaveSystemPatches.LocalHostStartDisposition disposition =
                    SaveSystemPatches.BeginLocalHostStartWithDisposition(this,
                        saveMenu, selectedSlot, attempt, out object reservation);
                HostStartTimingEnd("host start: save claim", claimTiming);
                if (disposition == SaveSystemPatches.LocalHostStartDisposition.Superseded)
                {
                    // A superseded start owns nothing; a newer start is not touched.
                    ReleaseHostStart(authority);
                    return;
                }
                authority.AcceptSaveOperation(reservation,
                    disposition == SaveSystemPatches.LocalHostStartDisposition.Armed);
                if (!authority.IsCurrent(requireSaveClaim:
                        disposition == SaveSystemPatches.LocalHostStartDisposition.Armed))
                {
                    SaveSystemPatches.CancelLocalHostStart(saveMenu, reservation);
                    return;
                }
                if (disposition == SaveSystemPatches.LocalHostStartDisposition.RefusedCurrent)
                {
                    ChatManager.AddMessage(
                        "[System] The selected save could not be safely admitted for host startup.");
                    if (authority.IsCurrent(requireSaveClaim: false) && attempt != null)
                        authority.Lobby.LeaveLobby(
                            "host_native_save_admission_unavailable");
                    SaveSystemPatches.CancelLocalHostStart(saveMenu, reservation);
                    return;
                }
            }

            if (!authority.IsCurrent(requireSaveClaim:
                    selectedSlot != null))
            {
                SaveSystemPatches.CancelLocalHostStart(saveMenu,
                    authority.SaveReservation);
                return;
            }

            if (selectedSlot != null && attempt != null)
            {
                SaveTransferManager.SetHostSaveSlot(selectedSlot);
                if (!authority.IsCurrent(requireSaveClaim: true)) return;
            }

            if (attempt != null)
            {
                CoopMod.Logger.LogInfo("[UI] Starting GameLoadSync for multiplayer");
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                long waitingTiming = HostStartTimingBegin();
                bool waitingStarted =
                    authority.LoadSync?.StartWaitingForPlayers(attempt) == true;
                HostStartTimingEnd("host start: sync wait", waitingTiming);
                if (!waitingStarted)
                {
                    SaveSystemPatches.CancelLocalHostStart(saveMenu,
                        authority.SaveReservation);
                    return;
                }
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                SaveSystemPatches.MarkLocalHostStartWaiting(saveMenu, attempt);
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                if (selectedSlot != null)
                {
                    authority.LoadSync.NotifyHostSaveTransferStarted();
                    if (!authority.IsCurrent(requireSaveClaim: true)) return;
                }
            }

            if (attempt != null)
            {
                CoopMod.Logger.LogInfo("[UI] Broadcasting GAME_START to all clients");
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                long broadcastTiming = HostStartTimingBegin();
                bool startAccepted = authority.Transport.BroadcastGameStart(attempt);
                HostStartTimingEnd("host start: broadcast", broadcastTiming);
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                if (!startAccepted)
                {
                    CoopMod.Logger.LogError(
                        "[UI] GAME_START was not accepted for every lobby " +
                        "member; aborting the session before local load");
                    if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                    ChatManager.AddMessage(
                        "[System] Could not start safely for every player. " +
                        "The lobby was closed; please create it again.");
                    if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                    SaveSystemPatches.CancelLocalHostStart(saveMenu,
                        authority.SaveReservation);
                    authority.Lobby.LeaveLobby("game_start_send_rejected");
                    return;
                }
            }

            if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
            authority.RefusedNewcomers.Clear();
            long runningTiming = HostStartTimingBegin();
            authority.Lobby.MarkGameRunning();
            HostStartTimingEnd("host start: mark running", runningTiming);
            if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;

            long hideTiming = HostStartTimingBegin();
            Hide(false);
            HostStartTimingEnd("host start: hide lobby", hideTiming);
            if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;

            if (saveMenu != null)
            {
                CoopMod.Logger.LogInfo("[UI] Triggering game start via SaveSlotsMenuGUI");
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;
                authority.LoadSync?.ReportWorldEntryPhase("Starting The Game");
                long menuTiming = HostStartTimingBegin();
                SaveSlotsMenuPatches.BeginHostStartMenuWarmOpen(saveMenu);
                try { saveMenu.Open(); }
                finally { SaveSlotsMenuPatches.EndHostStartMenuWarmOpen(saveMenu); }
                HostStartTimingEnd("host start: save menu open", menuTiming);
                if (!authority.IsCurrent(requireSaveClaim: selectedSlot != null)) return;

                if (selectedSlot != null)
                {
                    CoopMod.Logger.LogInfo(
                        $"[UI] Starting game with existing save: {selectedSlot.real_time}");
                    if (!authority.IsCurrent(requireSaveClaim: true)) return;
                    authority.LoadSync?.ReportWorldEntryPhase("Loading The Save");
                    long selectTiming = HostStartTimingBegin();
                    saveMenu.OnSelectSlotPressed(selectedSlot);
                    HostStartTimingEnd("host start: select save", selectTiming);
                }
                else
                {
                    CoopMod.Logger.LogInfo("[UI] Starting new game");
                    if (!authority.IsCurrent(requireSaveClaim: false)) return;
                    authority.LoadSync?.ReportWorldEntryPhase(
                        "Creating The New World");
                    saveMenu.OnSelectSlotPressed(null);
                }
            }
            else
            {
                SaveSystemPatches.CancelLocalHostStart(saveMenu,
                    authority.SaveReservation);
                CoopMod.Logger.LogError("[UI] GUIElements.me.saves is null!");
            }
        }

        /// <summary>
        /// Starts a newcomer enrollment when lobby members have no keeper in
        /// the selected typed campaign. Returns true when the start must not
        /// continue now:
        /// <list type="bullet">
        /// <item>the enrollment began, and its continuation resumes the start
        /// once the slot carries the refreshed receipt;</item>
        /// <item>or the selected save cannot be prepared for this group.</item>
        /// </list>
        /// Every failure, and a start that changed while it waited, closes this
        /// start's lobby while it is still its own. A legacy native save, or a
        /// group whose members all have keepers, continues unchanged.
        /// </summary>
        private bool TryDeferHostStartForNewcomers(HostStartAuthority authority,
            SaveSlotData selectedSlot, WorldEntryLoadAttempt attempt,
            SaveSlotsMenuGUI saveMenu)
        {
            // A one-member lobby has no newcomer to enroll. Its selected
            // receipt is still verified by the claim and by the native read.
            if (authority?.Lobby == null || authority.Lobby.GetLobbyMemberCount() <= 1)
                return false;
            if (!CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    selectedSlot.filename_no_extension))
                return false;
            string folder = SaveSystemPatches.NormalizeLoadFolder(PlatformSpecific.GetSaveFolder());
            if (folder == null ||
                !CheckpointNativeMaterializationPatches.TryGetDiscoveredReceipt(selectedSlot,
                    folder, out CheckpointNativeMaterializationReadReceipt baseSlot) ||
                !authority.IsCurrent(requireSaveClaim: false))
                return false;

            bool recoveredPublishedContinuation = false;
            bool receiptVerified = false;
            // A cheap selected-head probe stands in for the receipt's full
            // reopen: it proves this exact campaign, store, generation and
            // head are still the selected pointer. The full reopen runs only
            // when the pointer moved or cannot be read, which is the raced
            // publication this start already knows how to recover. The load
            // still binds and fully verifies the receipt on its worker before
            // any byte is used, and a newcomer enrollment below takes the full
            // check before it publishes.
            if (!CheckpointNativeMaterializationPatches.TryConfirmSelectedHeadUnchanged(baseSlot))
            {
                if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(selectedSlot,
                        folder, out CheckpointNativeMaterializationReadReceipt currentSlot) ||
                    !ReferenceEquals(currentSlot, baseSlot))
                {
                    // A previous start can durably publish the next continuation
                    // before its selected native slot is refreshed. The discovery
                    // receipt is sealed historical evidence for this exact slot;
                    // recovery rechecks selection, head and caller authority.
                    if (!TryRecoverHostStartSlot(authority, selectedSlot, folder,
                            baseSlot, out CheckpointNativeMaterializationReadReceipt recovered))
                        return false;
                    baseSlot = recovered;
                    recoveredPublishedContinuation = true;
                }
                else
                {
                    receiptVerified = true;
                }
            }

            bool detected = CampaignNewcomerEnrollmentPublication.TryDetectNewcomers(baseSlot,
                attempt.Roster, authority.Session.HostSteamId,
                CampaignNewcomerStartPoint.TryRead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
                out string refusal);
            if (!detected || facts == null ||
                (!receiptVerified &&
                 !CheckpointNativeMaterializationPatches.TryConfirmSelectedHeadUnchanged(baseSlot)))
            {
                // A previous start can publish the next continuation and end
                // before this slot is refreshed. Recover exactly that
                // published revision once, then re-read the facts from it.
                if (!recoveredPublishedContinuation &&
                    TryRecoverHostStartSlot(authority, selectedSlot, folder,
                        baseSlot, out CheckpointNativeMaterializationReadReceipt recovered))
                {
                    baseSlot = recovered;
                    recoveredPublishedContinuation = true;
                    detected = CampaignNewcomerEnrollmentPublication.TryDetectNewcomers(
                        baseSlot, attempt.Roster, authority.Session.HostSteamId,
                        CampaignNewcomerStartPoint.TryRead,
                        CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                        out facts, out refusal);
                }
                if (!detected || facts == null ||
                    !CheckpointNativeMaterializationPatches.TryConfirmSelectedHeadUnchanged(
                        baseSlot))
                {
                    FailHostStartForNewcomers(authority,
                        "the selected save could not be prepared for this group: " + refusal);
                    return true;
                }
            }
            // The selected slot's receipt is verified current at the detected head. A
            // leftover Continue intent that this slot already satisfies would refuse
            // every later seal of the campaign until the game restarts, so it is
            // cleared here with the writers free and this start still current. A
            // refusal keeps the intent for startup and never changes how the start
            // continues.
            if (CampaignNewcomerEnrollmentPublication.TryClearSatisfiedContinueIntent(baseSlot,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    () => authority.IsCurrent(requireSaveClaim: false),
                    () => !SaveCutWriterGate.IsCheckpointHeld && !SaveCutWriterGate.IsActive,
                    out bool clearedIntent, out string intentRefusal))
            {
                if (clearedIntent)
                    CoopMod.Logger.LogInfo("[UI] Cleared the selected save's satisfied " +
                        "native-slot recovery intent");
            }
            else
                CoopMod.Logger.LogInfo("[UI] The selected save's leftover native-slot " +
                    "recovery intent stays for the next start: " + intentRefusal);
            // Read-only evidence for the returning-character path: it records
            // what the carry-forward decision would say for each roster member
            // and never changes whether or how this start continues.
            ObserveHostStartReturningShadow(authority.Session, facts, baseSlot,
                () => authority.IsCurrent(requireSaveClaim: false));
            if (facts.NewcomerCount == 0) return false;
            if (!authority.IsCurrent(requireSaveClaim: false))
            {
                FailHostStartForNewcomers(authority,
                    "the host start changed before the new players could be enrolled");
                return true;
            }

            // Enrolling a newcomer publishes the campaign's next revision from
            // this head, so the slot must be exactly current before it begins.
            // A head that moved after detection refuses the start here instead
            // of enrolling off it; the worker would refuse the load anyway.
            if (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(selectedSlot,
                    folder, out CheckpointNativeMaterializationReadReceipt enrollmentCurrent) ||
                !ReferenceEquals(enrollmentCurrent, baseSlot))
            {
                FailHostStartForNewcomers(authority,
                    "the selected save changed before the new players could be enrolled");
                return true;
            }

            ChatManager.AddMessage("[System] Creating keepers for " + facts.NewcomerCount +
                " new player(s); keep this save selected and wait...");
            ulong[] newcomers = facts.CopyNewcomers();
            if (!CampaignNewcomerHostEnrollment.TryBegin(authority.Transport,
                    authority.Lobby, authority.Session, attempt, selectedSlot, folder,
                    baseSlot, facts, () => authority.IsCurrent(requireSaveClaim: false),
                    materialized => ResumeHostStartAfterNewcomers(authority, selectedSlot,
                        attempt, saveMenu, folder, materialized),
                    (reason, mayHaveCommitted) => OnNewcomerEnrollmentFailed(authority,
                        selectedSlot, attempt, saveMenu, newcomers, reason, mayHaveCommitted),
                    out string beginRefusal))
                FailHostStartForNewcomers(authority,
                    "the new players could not be enrolled: " + beginRefusal);
            return true;
        }

        /// <summary>
        /// Optional read-only returning-character evidence for the roster this
        /// start was detected over. It never throws into the start and never
        /// influences it; builds without the implementation omit the call.
        /// </summary>
        static partial void ObserveHostStartReturningShadow(
            ActorOperationSessionBinding session,
            CampaignNewcomerEnrollmentPublication.NewcomerBaseFacts facts,
            object nativeSlot, Func<bool> stillCurrent);

        private static bool TryRecoverHostStartSlot(HostStartAuthority authority,
            SaveSlotData selectedSlot, string folder,
            CheckpointNativeMaterializationReadReceipt stale,
            out CheckpointNativeMaterializationReadReceipt recovered)
        {
            recovered = null;
            if (authority == null || selectedSlot == null || stale == null ||
                !authority.IsCurrent(requireSaveClaim: false) ||
                !CampaignNewcomerEnrollmentPublication.TryRecoverPublishedContinuation(
                    stale, CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    () => authority.IsCurrent(requireSaveClaim: false),
                    out CheckpointNativeMaterializationReadReceipt candidate, out _) ||
                candidate == null ||
                !CheckpointNativeMaterializationPatches.TryBindRematerializedReceipt(
                    selectedSlot, stale, candidate) ||
                !CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(selectedSlot,
                    folder, out CheckpointNativeMaterializationReadReceipt current) ||
                !ReferenceEquals(current, candidate) ||
                !authority.IsCurrent(requireSaveClaim: false))
                return false;
            recovered = candidate;
            return true;
        }

        private void ResumeHostStartAfterNewcomers(HostStartAuthority authority,
            SaveSlotData selectedSlot, WorldEntryLoadAttempt attempt,
            SaveSlotsMenuGUI saveMenu, string folder,
            CheckpointNativeMaterializationReadReceipt materialized)
        {
            if (!authority.IsCurrent(requireSaveClaim: false))
            {
                FailHostStartForNewcomers(authority,
                    "the new players' keepers were saved, but the host start changed meanwhile");
                return;
            }
            if (materialized == null ||
                !CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(selectedSlot,
                    folder, out CheckpointNativeMaterializationReadReceipt current) ||
                !ReferenceEquals(current, materialized) ||
                !authority.IsCurrent(requireSaveClaim: false))
            {
                FailHostStartForNewcomers(authority,
                    "the new players' keepers were saved, but the selected save is not the refreshed one");
                return;
            }
            CoopMod.Logger.LogInfo("[UI] New players enrolled; continuing the host start");
            ContinueHostStart(authority, selectedSlot, attempt, saveMenu);
        }

        /// <summary>
        /// The enrollment ended without a publication. A departure before the commit
        /// refuses the newcomers (already sent by the coordinator) and waits for them to
        /// leave; every other failure, and any failure after a commit or an uncertain
        /// publication, keeps today's failure path.
        /// </summary>
        private static void OnNewcomerEnrollmentFailed(HostStartAuthority authority,
            SaveSlotData selectedSlot, WorldEntryLoadAttempt attempt, SaveSlotsMenuGUI saveMenu,
            ulong[] newcomers, string reason, bool mayHaveCommitted)
        {
            if (!mayHaveCommitted && authority.Gui != null && newcomers != null &&
                newcomers.Length > 0 && authority.Transport != null &&
                authority.IsLobbySessionCurrent() &&
                authority.Transport.IsWorldEntryAttemptRevokedByDeparture(attempt))
            {
                foreach (ulong newcomer in newcomers) authority.RefusedNewcomers.Add(newcomer);
                CoopMod.Logger.LogWarning("[UI] Newcomer enrollment refused before commit after a " +
                    "player left (" + reason + "); waiting for the refused players to leave");
                ChatManager.AddMessage("[System] A player left before the new players' keepers " +
                    "were saved. The new players were refused and are leaving the lobby; the " +
                    "start continues without them.");
                authority.Gui.StartCoroutine(authority.Gui.ContinueAfterRefusedNewcomersLeave(
                    authority, selectedSlot, attempt, saveMenu));
                return;
            }
            FailHostStartForNewcomers(authority, reason);
        }

        private static bool CanStillContinueRefusedWait(HostStartAuthority authority,
            WorldEntryLoadAttempt departed)
        {
            return !authority.Released && authority.Gui != null &&
                ReferenceEquals(authority.Attempt, departed) &&
                !CampaignNewcomerHostEnrollment.IsActive && authority.IsLobbySessionCurrent();
        }

        private static bool AnyRefusedNewcomerStillInLobby(HostStartAuthority authority)
        {
            foreach (ulong newcomer in authority.RefusedNewcomers)
                if (authority.Transport.IsCurrentLobbyMember(new CSteamID(newcomer)))
                    return true;
            return false;
        }

        /// <summary>
        /// Decision 31: after a pre-commit departure, waits a bounded time for every refused
        /// newcomer to leave the lobby, then continues the start through the B2a rebuild on
        /// the survivors. The departures count as one roster change. Any failure ends the
        /// start on today's path.
        /// </summary>
        private System.Collections.IEnumerator ContinueAfterRefusedNewcomersLeave(
            HostStartAuthority authority, SaveSlotData selectedSlot,
            WorldEntryLoadAttempt departed, SaveSlotsMenuGUI saveMenu)
        {
            yield return null;
            float deadline = UnityEngine.Time.realtimeSinceStartup + RefusedNewcomerDepartureWaitSeconds;
            while (AnyRefusedNewcomerStillInLobby(authority))
            {
                if (!CanStillContinueRefusedWait(authority, departed))
                {
                    FailHostStartForNewcomers(authority,
                        "a player left before the game started, and the host start changed");
                    yield break;
                }
                if (UnityEngine.Time.realtimeSinceStartup >= deadline)
                {
                    FailHostStartForNewcomers(authority,
                        "the refused new players did not leave the lobby in time");
                    yield break;
                }
                yield return null;
            }
            if (!CanStillContinueRefusedWait(authority, departed))
            {
                FailHostStartForNewcomers(authority,
                    "a player left before the game started, and the host start changed");
                yield break;
            }

            // Re-form on the survivors, as B2a does: the transport re-derives the roster
            // from the current lobby, excluding the refused newcomers.
            SteamP2PManager transport = authority.Transport;
            if (ReferenceEquals(authority.LoadSync?.CurrentWorldEntryAttempt, departed))
                authority.LoadSync.ResetSyncState();
            if (!transport.TryPrepareUnstartedRebuild(departed, authority.RefusedNewcomers,
                    out WorldEntryLoadAttempt rebuilt, out bool exhausted))
            {
                FailHostStartForNewcomers(authority, exhausted
                    ? "a player left before the game started, and the start could not be re-formed again"
                    : "a player left before the game started, and the start could not be re-formed");
                yield break;
            }
            if (authority.Lobby.GetLobbyMemberCount() != rebuilt.Roster.Count)
            {
                FailHostStartForNewcomers(authority,
                    "the lobby holds players outside the re-formed start");
                yield break;
            }
            if (!authority.AcceptReservedAttempt(rebuilt))
            {
                FailHostStartForNewcomers(authority,
                    "a player left before the game started, and the re-formed start was refused");
                yield break;
            }

            // Re-derive the newcomer facts from the current head over the re-formed roster.
            // A survivor who still needed a keeper would begin an enrollment here, not start.
            if (TryDeferHostStartForNewcomers(authority, selectedSlot, rebuilt, saveMenu))
                yield break;
            ArmUnstartedHostStart(authority, selectedSlot, saveMenu);
            ContinueHostStart(authority, selectedSlot, rebuilt, saveMenu);
        }

        // Closes only this start's own lobby and session; a later lobby or
        // session is never touched.
        private static void FailHostStartForNewcomers(HostStartAuthority authority,
            string reason)
        {
            if (!authority.IsLobbySessionCurrent()) return;
            CoopMod.Logger.LogWarning("[UI] Newcomer enrollment failed: " + reason);
            ChatManager.AddMessage("[System] Could not start: " + reason +
                ". The lobby was closed; please create it again.");
            if (!authority.IsLobbySessionCurrent()) return;
            authority.Lobby.LeaveLobby("newcomer_enrollment_failed");
        }

    }
}
