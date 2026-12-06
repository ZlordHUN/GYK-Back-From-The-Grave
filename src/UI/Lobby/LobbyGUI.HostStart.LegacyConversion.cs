using System;
using System.Collections.Generic;
using System.Threading;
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
        private sealed class LegacyHostStartConfirmation
        {
            internal readonly HostStartAuthority Authority;
            internal readonly SaveSlotData Slot;
            internal readonly SaveSlotsMenuGUI SaveMenu;
            internal readonly string Folder;
            internal readonly LegacyLobbyHostStartInspection Inspection;
            internal readonly ulong[] LobbyRoster;
            internal readonly long UserSelectionRevision;
            internal int ConfirmationConsumed;

            internal LegacyHostStartConfirmation(HostStartAuthority authority,
                SaveSlotData slot, SaveSlotsMenuGUI saveMenu, string folder,
                LegacyLobbyHostStartInspection inspection, ulong[] lobbyRoster,
                long userSelectionRevision)
            {
                Authority = authority;
                Slot = slot;
                SaveMenu = saveMenu;
                Folder = folder;
                Inspection = inspection;
                LobbyRoster = lobbyRoster;
                UserSelectionRevision = userSelectionRevision;
            }
        }

        private sealed class LegacyManagedHandoffWait
        {
            internal readonly HostStartAuthority Authority;
            internal readonly SaveSlotData OriginalSlot;
            internal readonly SaveSlotsMenuGUI SaveMenu;
            internal readonly string Folder;
            internal readonly string TypedBasename;
            internal readonly LegacyConversionClaim Claim;
            internal readonly ulong[] LobbyRoster;
            internal readonly long UserSelectionRevision;
            internal readonly long InitialSlotsRevision;
            internal readonly LegacyConversionHostStartContinuation Continuation;
            internal Action SlotsChanged;

            internal LegacyManagedHandoffWait(HostStartAuthority authority,
                SaveSlotData originalSlot, SaveSlotsMenuGUI saveMenu,
                string folder, string typedBasename, LegacyConversionClaim claim,
                ulong[] lobbyRoster, long userSelectionRevision,
                long initialSlotsRevision,
                LegacyConversionHostStartContinuation continuation)
            {
                Authority = authority;
                OriginalSlot = originalSlot;
                SaveMenu = saveMenu;
                Folder = folder;
                TypedBasename = typedBasename;
                Claim = claim;
                LobbyRoster = lobbyRoster;
                UserSelectionRevision = userSelectionRevision;
                InitialSlotsRevision = initialSlotsRevision;
                Continuation = continuation;
            }
        }

        private sealed class LegacyPrivateHostRead
        {
            internal readonly HostStartAuthority Authority;
            internal readonly SaveSlotData SourceSlot;
            internal readonly SaveSlotsMenuGUI SaveMenu;
            internal readonly string Folder;
            internal readonly LegacyConversionClaim Claim;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Cycle;
            internal readonly ulong[] LobbyRoster;
            internal readonly long UserSelectionRevision;
            internal object SaveReservation;
            internal LegacyConversionHostStartContinuation Continuation;

            internal LegacyPrivateHostRead(HostStartAuthority authority,
                SaveSlotData sourceSlot, SaveSlotsMenuGUI saveMenu, string folder,
                LegacyConversionClaim claim, WorldEntryLoadAttempt attempt,
                object cycle, ulong[] lobbyRoster, long userSelectionRevision)
            {
                Authority = authority;
                SourceSlot = sourceSlot;
                SaveMenu = saveMenu;
                Folder = folder;
                Claim = claim;
                Attempt = attempt;
                Cycle = cycle;
                LobbyRoster = lobbyRoster;
                UserSelectionRevision = userSelectionRevision;
            }
        }

        private static LegacyHostStartConfirmation pendingLegacyHostStartConfirmation;
        private static LegacyConversionHostStartContinuation activeLegacyHostStartContinuation;
        private static LegacyPrivateHostRead activeLegacyPrivateHostRead;
        private static LegacyManagedHandoffWait pendingLegacyManagedHandoff;

        private bool BlockReentrantLegacyHostStart()
        {
            LegacyHostStartConfirmation confirmation =
                pendingLegacyHostStartConfirmation;
            if (confirmation != null)
            {
                if (!confirmation.Authority.IsCurrent(requireSaveClaim: false))
                    RetireStaleLegacyConfirmation(confirmation);
                else
                {
                    ChatManager.AddMessage(
                        "[System] Confirm the selected older save before starting.");
                    return true;
                }
            }

            LegacyManagedHandoffWait handoff = pendingLegacyManagedHandoff;
            if (handoff != null)
            {
                if (IsLegacyManagedHandoffCurrent(handoff))
                {
                    ChatManager.AddMessage(
                        "[System] The converted save is being added to the lobby list.");
                    return true;
                }
                RetirePendingLegacyManagedHandoff(handoff);
            }

            LegacyConversionHostStartContinuation continuation =
                activeLegacyHostStartContinuation;
            if (continuation != null)
            {
                if (continuation.IsTerminal)
                    activeLegacyHostStartContinuation = null;
                else if (continuation.IsCurrent())
                {
                    ChatManager.AddMessage(
                        "[System] The selected older save is still being checked.");
                    return true;
                }
                else
                    continuation.AbortConversionOnly(
                        "the host selection or lobby changed during the private read");
            }
            return false;
        }

        /// <summary>
        /// Retires only continuation state owned by a LobbyGUI as it is
        /// destroyed. An older lobby must not unsubscribe or release a newer
        /// lobby's wait, selection, or host-start authority.
        /// </summary>
        internal static void OnHostStartLobbyDestroyed(LobbyGUI gui)
        {
            if (gui == null) return;

            LegacyHostStartConfirmation confirmation =
                pendingLegacyHostStartConfirmation;
            if (confirmation != null &&
                ReferenceEquals(confirmation.Authority.Gui, gui))
                gui.RetireStaleLegacyConfirmation(confirmation);

            LegacyManagedHandoffWait wait = pendingLegacyManagedHandoff;
            if (wait != null && ReferenceEquals(wait.Authority.Gui, gui))
                RetirePendingLegacyManagedHandoff(wait);

            LegacyPrivateHostRead read = activeLegacyPrivateHostRead;
            if (read != null && ReferenceEquals(read.Authority.Gui, gui))
                read.Continuation?.AbortConversionOnly(
                    "the lobby was closed during legacy save conversion");
        }

        /// <summary>
        /// Returns true when this start is waiting, refused, or running the
        /// private legacy read. A completed conversion updates the selector to
        /// its verified managed slot and lets the ordinary Ready start continue.
        /// </summary>
        private bool TryHandleLegacyHostStartSelection(
            HostStartAuthority authority, ref SaveSlotData selectedSlot,
            SaveSlotsMenuGUI saveMenu)
        {
            if (!LegacyConversionSwitch.IsEnabled || selectedSlot == null)
                return false;

            if (!authority.IsCurrent(requireSaveClaim: false) ||
                authority.Session?.Role != ActorOperationSessionRole.Host)
                return true;

            string folder;
            try
            {
                folder = SaveSystemPatches.NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder());
            }
            catch (Exception)
            {
                RefuseLegacyHostStart(authority,
                    "the selected save folder could not be checked");
                return true;
            }

            LegacyLobbyHostStartInspection inspection =
                LegacyConversionProduction.InspectLobbyHostStartSlot(folder,
                    selectedSlot.filename_no_extension,
                    authority.Session.LocalActorSteamId,
                    () => authority.IsCurrent(requireSaveClaim: false));
            if (!authority.IsCurrent(requireSaveClaim: false) || inspection == null)
            {
                RefuseLegacyHostStart(authority,
                    "the selected save changed while it was checked");
                return true;
            }

            switch (inspection.Kind)
            {
                case LegacyLobbyHostStartKind.Ordinary:
                    return false;

                case LegacyLobbyHostStartKind.Completed:
                    if (TryRedirectToVerifiedManagedSlot(authority,
                            inspection, ref selectedSlot))
                        return false;
                    else
                    {
                        RefuseLegacyHostStart(authority,
                            "the completed campaign's managed save is no longer current");
                        return true;
                    }

                case LegacyLobbyHostStartKind.NeedsConfirmation:
                    ShowLegacyHostStartConfirmation(authority, selectedSlot,
                        saveMenu, folder, inspection);
                    return true;

                default:
                    RefuseLegacyHostStart(authority,
                        inspection.Reason);
                    return true;
            }
        }

        private void ShowLegacyHostStartConfirmation(
            HostStartAuthority authority, SaveSlotData slot,
            SaveSlotsMenuGUI saveMenu, string folder,
            LegacyLobbyHostStartInspection inspection)
        {
            var dialog = authority.GuiElements?.dialog;
            if (dialog == null || !authority.IsCurrent(requireSaveClaim: false))
            {
                RefuseLegacyHostStart(authority,
                    "the save conversion confirmation could not be opened");
                return;
            }

            if (!TryCaptureLobbyRoster(authority, out ulong[] lobbyRoster))
            {
                RefuseLegacyHostStart(authority,
                    "the Ready lobby roster could not be captured");
                return;
            }
            if (!authority.IsCurrent(requireSaveClaim: false) ||
                !ReferenceEquals(authority.Selector?.GetSelectedSlot(), slot))
            {
                RefuseLegacyHostStart(authority,
                    "the selected save changed while the lobby roster was checked");
                return;
            }

            var pending = new LegacyHostStartConfirmation(authority, slot,
                saveMenu, folder, inspection, lobbyRoster,
                authority.Selector.UserSelectionRevision);
            pendingLegacyHostStartConfirmation = pending;
            try
            {
                dialog.Open(
                    "Was this your own co-op save from before version 1.3.0 of the mod? " +
                    "Converting creates a new campaign and keeps your original save. " +
                    "Other players will wait in the lobby.",
                    "Convert",
                    new GJCommons.VoidDelegate(() =>
                        ConfirmLegacyHostStart(pending)),
                    "Not now",
                    new GJCommons.VoidDelegate(() =>
                        DeclineLegacyHostStart(pending)),
                    null, GameKey.Select, GameKey.Back, "", false, "");
            }
            catch (Exception)
            {
                RetireStaleLegacyConfirmation(pending);
                RefuseLegacyHostStart(authority,
                    "the save conversion confirmation could not be opened");
            }
        }

        private void ConfirmLegacyHostStart(LegacyHostStartConfirmation pending)
        {
            if (pending == null || Interlocked.CompareExchange(
                    ref pending.ConfirmationConsumed, 1, 0) != 0)
                return;
            if (ReferenceEquals(pendingLegacyHostStartConfirmation, pending))
                pendingLegacyHostStartConfirmation = null;

            HostStartAuthority authority = pending.Authority;
            if (!IsLegacyConfirmationCurrent(pending))
            {
                RefuseLegacyHostStart(authority,
                    "the selected slot, save files, or Ready roster changed before confirmation");
                return;
            }

            if (!LegacyConversionProduction.TryFileConfirmedLobbyHostClaim(
                    pending.Folder, pending.Slot.filename_no_extension,
                    authority.Session.LocalActorSteamId,
                    pending.Inspection.Classification, pending.Inspection.Claim,
                    () => IsLegacyConfirmationCurrent(pending),
                    out LegacyConversionClaim claim) || claim == null ||
                !IsLegacyConfirmationCurrent(pending))
            {
                RefuseLegacyHostStart(authority,
                    "the source changed or its exact conversion claim could not be filed");
                return;
            }

            StartPrivateLegacyHostRead(authority, pending.Slot,
                pending.SaveMenu, pending.Folder, claim, pending.LobbyRoster,
                pending.UserSelectionRevision);
        }

        private static bool IsLegacyConfirmationCurrent(
            LegacyHostStartConfirmation pending)
        {
            HostStartAuthority authority = pending?.Authority;
            return pending != null && authority != null &&
                authority.IsCurrent(requireSaveClaim: false) &&
                ReferenceEquals(authority.Selector?.GetSelectedSlot(),
                    pending.Slot) &&
                authority.Selector.UserSelectionRevision ==
                    pending.UserSelectionRevision &&
                FolderStillCurrent(pending.Folder) &&
                IsSameReadyLobbyRoster(authority, pending.LobbyRoster);
        }

        private static bool TryCaptureLobbyRoster(HostStartAuthority authority,
            out ulong[] roster)
        {
            roster = null;
            if (authority == null || !authority.IsLobbySessionCurrent() ||
                authority.Lobby == null || authority.Session == null ||
                authority.LobbyId == 0UL)
                return false;

            try
            {
                int count = authority.Lobby.GetLobbyMemberCount();
                if (count < 1 || count > WorldEntryLoadAttempt.MaxRosterCount)
                    return false;
                var members = new List<ulong>(count);
                CSteamID lobbyId = new CSteamID(authority.LobbyId);
                for (int index = 0; index < count; index++)
                {
                    CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(
                        lobbyId, index);
                    if (member == CSteamID.Nil || members.Contains(member.m_SteamID) ||
                        (member.m_SteamID != authority.Session.LocalActorSteamId &&
                         !authority.Lobby.IsPeerCompatibilityValidated(member)))
                        return false;
                    members.Add(member.m_SteamID);
                }
                members.Sort();
                if (members.Count != count ||
                    !members.Contains(authority.Session.LocalActorSteamId) ||
                    !members.Contains(authority.Session.HostSteamId) ||
                    authority.Lobby.GetLobbyMemberCount() != count ||
                    !authority.IsLobbySessionCurrent())
                    return false;

                roster = members.ToArray();
                return true;
            }
            catch (Exception)
            {
                roster = null;
                return false;
            }
        }

        private static bool IsSameReadyLobbyRoster(HostStartAuthority authority,
            ulong[] expectedRoster)
        {
            if (expectedRoster == null ||
                !TryCaptureLobbyRoster(authority, out ulong[] current) ||
                !SameLobbyRoster(expectedRoster, current))
                return false;

            // Match the ordinary host start's solo rule: readiness is a group
            // gate and a one-member host can start without lobby Ready flags.
            return current.Length == 1 ||
                LobbyReadySystem.CheckAllPlayersReady();
        }

        private static bool SameLobbyRoster(IReadOnlyList<ulong> expected,
            IReadOnlyList<ulong> current)
        {
            if (expected == null || current == null ||
                expected.Count != current.Count)
                return false;
            for (int index = 0; index < expected.Count; index++)
                if (expected[index] != current[index]) return false;
            return true;
        }

        private void DeclineLegacyHostStart(LegacyHostStartConfirmation pending)
        {
            if (pending == null || Interlocked.CompareExchange(
                    ref pending.ConfirmationConsumed, 1, 0) != 0)
                return;
            if (ReferenceEquals(pendingLegacyHostStartConfirmation, pending))
                pendingLegacyHostStartConfirmation = null;
            ReleaseHostStart(pending.Authority);
            if (pending.Authority.IsLobbySessionCurrent())
                ChatManager.AddMessage(
                    "[System] The older save was not started. The lobby is still Ready.");
        }

        private void RetireStaleLegacyConfirmation(
            LegacyHostStartConfirmation pending)
        {
            if (pending == null || Interlocked.Exchange(ref pending.ConfirmationConsumed, 1) != 0)
                return;
            if (ReferenceEquals(pendingLegacyHostStartConfirmation, pending))
                pendingLegacyHostStartConfirmation = null;
            ReleaseHostStart(pending.Authority);
        }

        private void StartPrivateLegacyHostRead(HostStartAuthority authority,
            SaveSlotData slot, SaveSlotsMenuGUI saveMenu, string folder,
            LegacyConversionClaim claim, ulong[] lobbyRoster,
            long userSelectionRevision)
        {
            if (saveMenu == null || !authority.IsCurrent(requireSaveClaim: false) ||
                !ReferenceEquals(authority.Selector?.GetSelectedSlot(), slot))
            {
                RefuseLegacyHostStart(authority,
                    "the native save menu or lobby selection is no longer current");
                return;
            }

            if (!authority.Transport.TryReserveLocalConversionWorldEntryLoad(
                    slot.filename_no_extension, out WorldEntryLoadAttempt attempt) ||
                attempt == null || !SameLobbyRoster(lobbyRoster, attempt?.Roster) ||
                !authority.AcceptReservedAttempt(attempt))
            {
                if (attempt != null)
                    authority.Transport.TryRetireLocalConversionWorldEntryLoad(attempt);
                RefuseLegacyHostStart(authority,
                    "a private host read could not be reserved");
                return;
            }

            if (authority.LoadSync == null ||
                !authority.LoadSync.BeginLocalConversionReadCycle(attempt,
                    out object cycle) || cycle == null)
            {
                authority.Transport.TryRetireLocalConversionWorldEntryLoad(attempt);
                RefuseLegacyHostStart(authority,
                    "the private native-read cycle could not be opened");
                return;
            }

            var state = new LegacyPrivateHostRead(authority, slot, saveMenu,
                folder, claim, attempt, cycle, lobbyRoster,
                userSelectionRevision);
            var continuation = new LegacyConversionHostStartContinuation(
                () => IsLegacyPrivateReadCurrent(state),
                typedBasename => CompletePrivateLegacyHostRead(state, typedBasename),
                reason => AbortPrivateLegacyHostRead(state, reason));
            state.Continuation = continuation;

            SaveSystemPatches.LocalHostStartDisposition disposition =
                SaveSystemPatches.BeginLocalHostStartWithDisposition(this,
                    saveMenu, slot, attempt, out object reservation);
            if (disposition != SaveSystemPatches.LocalHostStartDisposition.Armed ||
                reservation == null)
            {
                state.SaveReservation = reservation;
                AbortPrivateLegacyHostRead(state,
                    "the exact private native-load claim could not be armed");
                return;
            }
            state.SaveReservation = reservation;
            authority.AcceptSaveOperation(reservation, hasClaim: true);

            if (!LegacyConversionProduction.TryRegisterHostStartSelection(slot,
                    authority.Session, attempt, folder,
                    slot.filename_no_extension, claim, slot.game_time,
                    continuation) || !IsLegacyPrivateReadCurrent(state))
            {
                AbortPrivateLegacyHostRead(state,
                    "the selected source could not be bound to this private read");
                return;
            }

            activeLegacyHostStartContinuation = continuation;
            activeLegacyPrivateHostRead = state;
            try
            {
                // Keep the lobby visible and ready; this call opens only the
                // host's native loader for the exact locally selected source.
                saveMenu.Open();
                if (!IsLegacyPrivateReadCurrent(state))
                {
                    AbortPrivateLegacyHostRead(state,
                        "the lobby changed before the private native read began");
                    return;
                }
                saveMenu.OnSelectSlotPressed(slot);
            }
            catch (Exception ex)
            {
                AbortPrivateLegacyHostRead(state,
                    "the private native read failed to start (" +
                    ex.GetType().Name + ")");
            }
        }

        private static bool IsLegacyPrivateReadCurrent(LegacyPrivateHostRead state)
        {
            if (state == null) return false;
            HostStartAuthority authority = state.Authority;
            if (!IsLegacyLobbyUiCurrent(state))
                return false;

            bool ownsPrivateCycle =
                ReferenceEquals(authority.Transport?.ActiveWorldEntryAttempt,
                    state.Attempt) &&
                authority.LoadSync?.IsCurrentLocalConversionReadOwner(
                    state.Cycle, state.Attempt) == true;
            if (ownsPrivateCycle)
            {
                if (HasOriginalLegacyReadRoots(authority, state.SourceSlot))
                    return authority.IsCurrent(requireSaveClaim: true) &&
                        SaveSystemPatches.IsCurrentLocalHostStartOperation(
                            state.SaveMenu, state.SourceSlot, state.Attempt,
                            state.SaveReservation, requirePublishedClaim: true);

                // During the decoder's private publication window, permit only
                // the captured native claim's exact original/decoded roots.
                return authority.Transport.IsCurrentWorldEntryAttempt(state.Attempt) &&
                    SaveSystemPatches.IsCurrentLocalHostStartReservation(
                        state.SaveMenu, state.SaveReservation) &&
                    LegacyConversionProduction.IsCurrentHostStartReadSource(
                        state.SourceSlot, authority.Session, state.Attempt,
                        state.Continuation);
            }

            // The native coordinator calls Complete/Abort after restoring the
            // original roots and retiring this exact private cycle and attempt.
            return authority.Transport?.ActiveWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryCycle == null &&
                HasOriginalLegacyReadRoots(authority, state.SourceSlot) &&
                SaveSystemPatches.IsCurrentLocalHostStartReservation(
                    state.SaveMenu, state.SaveReservation);
        }

        private static bool IsLegacyLobbyUiCurrent(LegacyPrivateHostRead state)
        {
            HostStartAuthority authority = state?.Authority;
            return state != null && authority != null &&
                authority.IsLobbySessionCurrent() &&
                ReferenceEquals(activeHostStartAuthority, authority) &&
                ReferenceEquals(activeHostStartDispatch, authority.Dispatch) &&
                ReferenceEquals(LobbyGUI.Instance, authority.Gui) &&
                ReferenceEquals(authority.Selector,
                    authority.Gui?.saveSelectorPanel) &&
                ReferenceEquals(authority.Selector?.GetSelectedSlot(),
                    state.SourceSlot) &&
                authority.Selector.UserSelectionRevision ==
                    state.UserSelectionRevision &&
                ReferenceEquals(GUIElements.me, authority.GuiElements) &&
                ReferenceEquals(authority.GuiElements?.saves, state.SaveMenu) &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                IsSameReadyLobbyRoster(authority, state.LobbyRoster) &&
                FolderStillCurrent(state.Folder);
        }

        private static bool HasOriginalLegacyReadRoots(
            HostStartAuthority authority, SaveSlotData sourceSlot) =>
            authority != null &&
            ReferenceEquals(authority.Game?.world_root, authority.WorldRoot) &&
            ReferenceEquals(authority.Game?.save, authority.Save) &&
            ReferenceEquals(authority.Game?.save_slot, authority.GameSaveSlot) &&
            ReferenceEquals(sourceSlot?.linked_save,
                authority.SelectedLinkedSave);

        private bool CompletePrivateLegacyHostRead(
            LegacyPrivateHostRead state, string typedBasename)
        {
            if (!IsLegacyPrivateReadCurrent(state) ||
                !LegacySlotNames.IsTypedCampaignName(typedBasename))
                return false;

            if (!LegacyConversionProduction.TryUnwindHostStartLoadingUi(
                    state.SourceSlot, state.Authority.Session, state.Attempt,
                    state.Continuation))
                return false;

            var wait = new LegacyManagedHandoffWait(state.Authority,
                state.SourceSlot, state.SaveMenu, state.Folder, typedBasename,
                state.Claim, state.LobbyRoster, state.UserSelectionRevision,
                state.Authority.Selector.SlotsRevision, state.Continuation);
            if (ReferenceEquals(activeLegacyPrivateHostRead, state))
                activeLegacyPrivateHostRead = null;
            Action changed = null;
            changed = () =>
            {
                if (!ReferenceEquals(pendingLegacyManagedHandoff, wait)) return;
                wait.Authority.Selector.OnSlotsChanged -= changed;
                pendingLegacyManagedHandoff = null;

                SaveSlotData refreshedOriginalSlot =
                    wait.Authority.Selector?.GetSelectedSlot();
                if (!IsLegacyLobbyAfterSelectorRefresh(wait,
                        refreshedOriginalSlot))
                {
                    CleanupRetiredLegacyRead(state,
                        "the lobby changed before the verified save was selected");
                    return;
                }

                LegacyLobbyHostStartInspection refreshed =
                    LegacyConversionProduction.InspectLobbyHostStartSlot(
                        wait.Folder,
                        wait.OriginalSlot.filename_no_extension,
                        wait.Authority.Session.LocalActorSteamId,
                        () => IsLegacyLobbyAfterSelectorRefresh(wait,
                                refreshedOriginalSlot) &&
                            FolderStillCurrent(wait.Folder));
                if (!IsLegacyLobbyAfterSelectorRefresh(wait,
                        refreshedOriginalSlot) ||
                    refreshed?.Kind != LegacyLobbyHostStartKind.Completed ||
                    refreshed.Claim == null ||
                    !LegacyConversionClaimCodec.SameCanonicalClaim(
                        wait.Claim, refreshed.Claim) ||
                    !string.Equals(refreshed.TypedBasename,
                        wait.TypedBasename, StringComparison.Ordinal) ||
                    refreshed.VerifiedReceipt == null ||
                    !refreshed.VerifiedReceipt.IsCurrent())
                {
                    CleanupRetiredLegacyRead(state,
                        "the campaign's current managed head changed before it was selected");
                    return;
                }

                if (!wait.Authority.Selector.TrySelectCurrentManagedSlotByFilename(
                        wait.TypedBasename, out SaveSlotData typedSlot) ||
                    typedSlot == null || !IsCurrentVerifiedManagedSlot(
                        typedSlot, wait.TypedBasename, wait.Claim,
                        refreshed.VerifiedReceipt))
                {
                    CleanupRetiredLegacyRead(state,
                        "the converted campaign's managed slot could not be verified");
                    return;
                }

                wait.Authority.SelectedSlot = typedSlot;
                wait.Authority.SelectedLinkedSave = typedSlot.linked_save;
                if (!IsLegacyLobbyManagedSelectionCurrent(wait, typedSlot,
                        refreshed.VerifiedReceipt))
                {
                    CleanupRetiredLegacyRead(state,
                        "the managed campaign or lobby changed during selection");
                    return;
                }
                LegacyConversionProduction.RetireHostStartSelection(
                    state.SourceSlot, state.Continuation);
                if (ReferenceEquals(activeLegacyHostStartContinuation,
                        state.Continuation))
                    activeLegacyHostStartContinuation = null;
                if (ReferenceEquals(activeHostStartAuthority, wait.Authority))
                    ReleaseHostStart(wait.Authority);
                try { wait.SaveMenu?.Hide(true); }
                catch (Exception) { }

                // Re-enter the production Ready path with the exact verified
                // materialization selected. Only this managed name reaches
                // SetHostSaveSlot/GAME_START/typed transfer.
                wait.Authority.Gui?.OnHostStartGame();
            };
            wait.SlotsChanged = changed;
            pendingLegacyManagedHandoff = wait;
            state.Authority.Selector.OnSlotsChanged += changed;
            try
            {
                state.Authority.Selector.RefreshSaveSlots();
                return true;
            }
            catch (Exception)
            {
                state.Authority.Selector.OnSlotsChanged -= changed;
                if (ReferenceEquals(pendingLegacyManagedHandoff, wait))
                    pendingLegacyManagedHandoff = null;
                return false;
            }
        }

        private static bool IsLegacyManagedHandoffCurrent(
            LegacyManagedHandoffWait wait)
        {
            HostStartAuthority authority = wait?.Authority;
            return wait != null && authority != null &&
                ReferenceEquals(pendingLegacyManagedHandoff, wait) &&
                ReferenceEquals(activeHostStartAuthority, authority) &&
                ReferenceEquals(activeHostStartDispatch, authority.Dispatch) &&
                authority.IsLobbySessionCurrent() &&
                ReferenceEquals(LobbyGUI.Instance, authority.Gui) &&
                ReferenceEquals(authority.Gui?.saveSelectorPanel,
                    authority.Selector) &&
                ReferenceEquals(authority.Selector?.GetSelectedSlot(),
                    wait.OriginalSlot) &&
                authority.Selector.UserSelectionRevision ==
                    wait.UserSelectionRevision &&
                authority.Selector.SlotsRevision <= wait.InitialSlotsRevision &&
                ReferenceEquals(GUIElements.me, authority.GuiElements) &&
                ReferenceEquals(authority.GuiElements?.saves, authority.SaveMenu) &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                ReferenceEquals(authority.Game?.world_root, authority.WorldRoot) &&
                ReferenceEquals(authority.Game?.save, authority.Save) &&
                ReferenceEquals(authority.Game?.save_slot,
                    authority.GameSaveSlot) &&
                authority.Transport?.ActiveWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryCycle == null &&
                IsSameReadyLobbyRoster(authority, wait.LobbyRoster) &&
                FolderStillCurrent(wait.Folder);
        }

        private static void RetirePendingLegacyManagedHandoff(
            LegacyManagedHandoffWait wait)
        {
            if (wait == null) return;
            if (wait.SlotsChanged != null && wait.Authority?.Selector != null)
                wait.Authority.Selector.OnSlotsChanged -= wait.SlotsChanged;
            if (!ReferenceEquals(pendingLegacyManagedHandoff, wait)) return;

            pendingLegacyManagedHandoff = null;
            LegacyConversionProduction.RetireHostStartSelection(
                wait.OriginalSlot, wait.Continuation);
            if (ReferenceEquals(activeLegacyHostStartContinuation,
                    wait.Continuation))
                activeLegacyHostStartContinuation = null;
            if (ReferenceEquals(activeHostStartAuthority, wait.Authority))
                ReleaseHostStart(wait.Authority);
        }

        private static bool IsLegacyLobbyAfterSelectorRefresh(
            LegacyManagedHandoffWait wait, SaveSlotData refreshedOriginalSlot)
        {
            HostStartAuthority authority = wait?.Authority;
            return wait != null && authority != null &&
                refreshedOriginalSlot != null &&
                string.Equals(refreshedOriginalSlot.filename_no_extension,
                    wait.OriginalSlot.filename_no_extension,
                    StringComparison.Ordinal) &&
                authority.IsLobbySessionCurrent() &&
                ReferenceEquals(activeHostStartAuthority, authority) &&
                ReferenceEquals(activeHostStartDispatch, authority.Dispatch) &&
                ReferenceEquals(LobbyGUI.Instance, authority.Gui) &&
                ReferenceEquals(authority.Gui?.saveSelectorPanel,
                    authority.Selector) &&
                ReferenceEquals(authority.Selector?.GetSelectedSlot(),
                    refreshedOriginalSlot) &&
                authority.Selector.UserSelectionRevision ==
                    wait.UserSelectionRevision &&
                authority.Selector.SlotsRevision > wait.InitialSlotsRevision &&
                ReferenceEquals(GUIElements.me, authority.GuiElements) &&
                ReferenceEquals(authority.GuiElements?.saves, authority.SaveMenu) &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                ReferenceEquals(authority.Game?.world_root, authority.WorldRoot) &&
                ReferenceEquals(authority.Game?.save, authority.Save) &&
                ReferenceEquals(authority.Game?.save_slot,
                    authority.GameSaveSlot) &&
                authority.Transport?.ActiveWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryCycle == null &&
                IsSameReadyLobbyRoster(authority, wait.LobbyRoster) &&
                FolderStillCurrent(wait.Folder);
        }

        private static bool IsLegacyLobbyManagedSelectionCurrent(
            LegacyManagedHandoffWait wait, SaveSlotData typedSlot,
            CheckpointNativeMaterializationReadReceipt expectedReceipt)
        {
            HostStartAuthority authority = wait?.Authority;
            return wait != null && authority != null && typedSlot != null &&
                authority.IsLobbySessionCurrent() &&
                ReferenceEquals(activeHostStartAuthority, authority) &&
                ReferenceEquals(activeHostStartDispatch, authority.Dispatch) &&
                ReferenceEquals(LobbyGUI.Instance, authority.Gui) &&
                ReferenceEquals(authority.Gui?.saveSelectorPanel,
                    authority.Selector) &&
                ReferenceEquals(authority.Selector?.GetSelectedSlot(), typedSlot) &&
                authority.Selector.UserSelectionRevision ==
                    wait.UserSelectionRevision &&
                authority.Selector.SlotsRevision > wait.InitialSlotsRevision &&
                ReferenceEquals(GUIElements.me, authority.GuiElements) &&
                ReferenceEquals(authority.GuiElements?.saves, authority.SaveMenu) &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                ReferenceEquals(authority.Game?.world_root, authority.WorldRoot) &&
                ReferenceEquals(authority.Game?.save, authority.Save) &&
                ReferenceEquals(authority.Game?.save_slot,
                    authority.GameSaveSlot) &&
                authority.Transport?.ActiveWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryAttempt == null &&
                authority.LoadSync?.CurrentWorldEntryCycle == null &&
                IsSameReadyLobbyRoster(authority, wait.LobbyRoster) &&
                FolderStillCurrent(wait.Folder) &&
                IsCurrentVerifiedManagedSlot(typedSlot, wait.TypedBasename,
                    wait.Claim, expectedReceipt);
        }

        private static void CleanupRetiredLegacyRead(LegacyPrivateHostRead state,
            string reason)
        {
            if (state == null) return;
            bool mayCleanUi = IsLegacyLobbyUiCleanupCurrent(state);
            LegacyConversionProduction.RetireHostStartSelection(
                state.SourceSlot, state.Continuation);
            if (ReferenceEquals(activeLegacyHostStartContinuation,
                    state.Continuation))
                activeLegacyHostStartContinuation = null;
            if (ReferenceEquals(activeLegacyPrivateHostRead, state))
                activeLegacyPrivateHostRead = null;
            if (ReferenceEquals(activeHostStartAuthority, state.Authority))
                ReleaseHostStart(state.Authority);
            if (mayCleanUi && IsLegacyLobbyUiCleanupCurrent(state))
            {
                try { state.SaveMenu?.Hide(true); }
                catch (Exception) { }
            }
            if (state.Authority.IsLobbySessionCurrent())
                ChatManager.AddMessage("[System] Conversion could not continue: " +
                    (string.IsNullOrEmpty(reason) ? "the managed handoff was refused" : reason) +
                    ". The lobby remains open.");
        }

        private static void AbortPrivateLegacyHostRead(
            LegacyPrivateHostRead state, string reason)
        {
            if (state == null) return;
            bool wasCurrentAuthority =
                ReferenceEquals(activeHostStartAuthority, state.Authority) &&
                ReferenceEquals(activeHostStartDispatch, state.Authority.Dispatch);
            bool mayCleanUi = wasCurrentAuthority &&
                IsLegacyLobbyUiCleanupCurrent(state);

            if (wasCurrentAuthority &&
                ReferenceEquals(state.Authority.Selector?.GetSelectedSlot(),
                    state.SourceSlot) &&
                IsLegacyLobbyUiCleanupCurrent(state))
                LegacyConversionProduction.TryUnwindHostStartLoadingUi(
                    state.SourceSlot, state.Authority.Session, state.Attempt,
                    state.Continuation);

            SaveSystemPatches.CancelLocalHostStart(state.SaveMenu,
                state.SaveReservation);
            state.Authority.LoadSync?.RetireLocalConversionReadCycle(
                state.Attempt, state.Cycle);
            state.Authority.Transport?.TryRetireLocalConversionWorldEntryLoad(
                state.Attempt);
            LegacyConversionProduction.RetireHostStartSelection(
                state.SourceSlot, state.Continuation);

            if (ReferenceEquals(activeLegacyHostStartContinuation,
                    state.Continuation))
                activeLegacyHostStartContinuation = null;
            if (ReferenceEquals(activeLegacyPrivateHostRead, state))
                activeLegacyPrivateHostRead = null;
            if (wasCurrentAuthority)
            {
                ReleaseHostStart(state.Authority);
                if (mayCleanUi && IsLegacyLobbyUiCleanupCurrent(state))
                {
                    try { state.SaveMenu?.Hide(true); }
                    catch (Exception) { }
                }
                if (state.Authority.IsLobbySessionCurrent())
                    ChatManager.AddMessage("[System] Conversion could not continue: " +
                        (string.IsNullOrEmpty(reason) ? "the private read was refused" : reason) +
                        ". The lobby remains open and Ready.");
            }
        }

        private static bool IsLegacyLobbyUiCleanupCurrent(
            LegacyPrivateHostRead state)
        {
            HostStartAuthority authority = state?.Authority;
            if (state == null || authority == null ||
                !ReferenceEquals(activeHostStartDispatch, authority.Dispatch) ||
                (activeHostStartAuthority != null &&
                 !ReferenceEquals(activeHostStartAuthority, authority)) ||
                !authority.IsLobbySessionCurrent() ||
                !ReferenceEquals(LobbyGUI.Instance, authority.Gui) ||
                !ReferenceEquals(authority.Gui?.saveSelectorPanel,
                    authority.Selector) ||
                !ReferenceEquals(GUIElements.me, authority.GuiElements) ||
                !ReferenceEquals(authority.GuiElements?.saves, state.SaveMenu) ||
                !ReferenceEquals(MainGame.me, authority.Game))
                return false;

            return HasOriginalLegacyReadRoots(authority, state.SourceSlot) ||
                LegacyConversionProduction.IsCurrentHostStartReadSource(
                    state.SourceSlot, authority.Session, state.Attempt,
                    state.Continuation);
        }

        private bool TryRedirectToVerifiedManagedSlot(
            HostStartAuthority authority,
            LegacyLobbyHostStartInspection inspection,
            ref SaveSlotData selectedSlot)
        {
            if (authority?.Selector == null || inspection?.Claim == null ||
                string.IsNullOrEmpty(inspection.TypedBasename) ||
                !authority.IsCurrent(requireSaveClaim: false) ||
                !authority.Selector.TrySelectCurrentManagedSlotByFilename(
                    inspection.TypedBasename, out SaveSlotData managed) ||
                managed == null || !IsCurrentVerifiedManagedSlot(managed,
                    inspection.TypedBasename, inspection.Claim,
                    inspection.VerifiedReceipt))
                return false;

            selectedSlot = managed;
            authority.SelectedSlot = managed;
            authority.SelectedLinkedSave = managed.linked_save;
            return authority.IsCurrent(requireSaveClaim: false) &&
                ReferenceEquals(authority.Selector.GetSelectedSlot(), managed) &&
                IsCurrentVerifiedManagedSlot(managed,
                    inspection.TypedBasename, inspection.Claim,
                    inspection.VerifiedReceipt);
        }

        private static bool IsCurrentVerifiedManagedSlot(SaveSlotData slot,
            string basename, LegacyConversionClaim claim,
            CheckpointNativeMaterializationReadReceipt expectedReceipt)
        {
            if (slot == null || claim == null ||
                !string.Equals(slot.filename_no_extension, basename,
                    StringComparison.Ordinal))
                return false;
            string folder;
            try
            {
                folder = SaveSystemPatches.NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder());
            }
            catch (Exception) { return false; }
            if (string.IsNullOrEmpty(folder) ||
                CheckpointNativeMaterializationPatches.IsDamagedSlot(slot) ||
                !CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(
                    slot, folder,
                    out CheckpointNativeMaterializationReadReceipt current) ||
                current == null || current.CampaignId != claim.CampaignId ||
                current.StoreId != claim.StoreId || !current.IsCurrent())
                return false;
            if (expectedReceipt == null) return true;
            return expectedReceipt.IsCurrent() &&
                expectedReceipt.CampaignId == current.CampaignId &&
                expectedReceipt.StoreId == current.StoreId &&
                expectedReceipt.SelectionGeneration == current.SelectionGeneration &&
                expectedReceipt.SourceReference.Equals(current.SourceReference);
        }

        private static bool FolderStillCurrent(string expectedFolder)
        {
            try
            {
                string current = SaveSystemPatches.NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder());
                return string.Equals(current, expectedFolder,
                    System.IO.Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private void RefuseLegacyHostStart(HostStartAuthority authority,
            string reason)
        {
            ReleaseHostStart(authority);
            if (authority?.IsLobbySessionCurrent() == true)
                ChatManager.AddMessage("[System] This older save cannot start safely: " +
                    (string.IsNullOrEmpty(reason) ? "source evidence was refused" : reason) +
                    ". The lobby remains open.");
        }
    }
}
