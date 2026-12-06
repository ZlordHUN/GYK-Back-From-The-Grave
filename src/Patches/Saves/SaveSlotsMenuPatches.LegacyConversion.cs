using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The save menu's side of converting a legacy co-op save (A38/L3): the selection hook that asks
    /// the conversion before the old load path, the one-time "Is this your own save?" question, and
    /// the "Needs attention" note rows. Every entry point asks <see cref="LegacyConversionSwitch"/>
    /// first and the switch is off, so with it off none of this runs, reads a file or draws a row.
    /// A fault in any of it falls back to the old load path: a legacy save is never made unplayable.
    /// </summary>
    public partial class SaveSlotsMenuPatches
    {
        private static LegacyConversionSelection legacySelection;
        private static LegacyConversionMenu legacyMenu;

        private sealed class LegacyMenuLifetime
        {
            internal long Generation;
        }

        private sealed class LegacyOldWayContinuation
        {
            internal SaveSlotsMenuGUI Menu;
            internal SaveSlotData Slot;
            internal string Folder;
            internal ulong LocalSteamId;
            internal ulong CharacterSessionGeneration;
            internal object PostCancellationIntent;
            internal long MenuGeneration;
            internal SteamLobbyManager Lobby;
            internal ulong LobbyId;
            internal bool InLobby;
            internal bool IsLobbyHost;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal WorldEntryLoadAttempt Attempt;
            internal OnlineCoopManager Online;
            internal bool OnlineEnabled;
            internal int Consumed;
        }

        private static readonly ConditionalWeakTable<SaveSlotsMenuGUI, LegacyMenuLifetime>
            legacyMenuLifetimes = new ConditionalWeakTable<SaveSlotsMenuGUI, LegacyMenuLifetime>();
        [ThreadStatic]
        private static LegacyOldWayContinuation legacyOldWayContinuation;

        private sealed class LegacyNoteEntry
        {
            internal string Note;
        }

        private static readonly ConditionalWeakTable<SaveSlotGUI, LegacyNoteEntry> legacyNoteRows =
            new ConditionalWeakTable<SaveSlotGUI, LegacyNoteEntry>();

        private static LegacyConversionSelection LegacySelection =>
            legacySelection ?? (legacySelection = LegacyConversionProduction.CreateSelection());

        private static LegacyConversionMenu LegacyMenu =>
            legacyMenu ?? (legacyMenu = LegacyConversionProduction.CreateMenu());

        internal static void NoteLegacyMenuOpened(SaveSlotsMenuGUI menu) =>
            AdvanceLegacyMenuGeneration(menu);

        internal static void NoteLegacyMenuHidden(SaveSlotsMenuGUI menu) =>
            AdvanceLegacyMenuGeneration(menu);

        private static long AdvanceLegacyMenuGeneration(SaveSlotsMenuGUI menu)
        {
            if (menu == null) return 0L;
            LegacyMenuLifetime state = legacyMenuLifetimes.GetOrCreateValue(menu);
            return Interlocked.Increment(ref state.Generation);
        }

        private static long GetLegacyMenuGeneration(SaveSlotsMenuGUI menu) =>
            menu != null && legacyMenuLifetimes.TryGetValue(menu, out LegacyMenuLifetime state)
                ? Volatile.Read(ref state.Generation) : 0L;

        private static bool TryGetLocalSteamId(out ulong id)
        {
            id = 0UL;
            try { id = Steamworks.SteamUser.GetSteamID().m_SteamID; }
            catch (Exception) { id = 0UL; }
            return id != 0UL;
        }

        /// <summary>
        /// The selection hook: a prefix that runs before the load admission's own prefix, so the
        /// conversion is asked before the old load path captures its selection. When it takes the
        /// selection over, the other prefixes and the original do not run. With the switch off it does
        /// nothing at all (and the load admission's prefix is untouched, so nothing else changes).
        /// </summary>
        [HarmonyPatch("OnSelectSlotPressed")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool OnSelectSlotPressed_LegacyConversion(SaveSlotsMenuGUI __instance, SaveSlotData slot)
        {
            if (!LegacyConversionSwitch.IsEnabled) return true;
            // Lobby startup has already reserved its exact native read before
            // this menu callback. Keep that authoritative claim and delayed
            // callback intact, even when the lobby selector and native menu
            // produced equivalent but distinct SaveSlotData objects.
            if (SaveSystemPatches.IsCurrentLocalHostStartSelection(__instance, slot))
                return true;
            ManualSaveSlotsGUI manualMenu = ManualSaveSlotsGUI.Instance;
            if (manualMenu != null && manualMenu.IsInCustomMode()) return true;
            LegacyOldWayContinuation continuation = legacyOldWayContinuation;
            object selectionIntent = continuation != null &&
                ReferenceEquals(continuation.Menu, __instance) &&
                ReferenceEquals(continuation.Slot, slot)
                ? continuation.PostCancellationIntent
                : SaveSystemPatches.CaptureLocalLoadSelectionIntent(__instance);
            return !TryInterceptLegacySlotSelection(__instance, slot, null, selectionIntent);
        }

        /// <summary>
        /// True when the conversion took this selection over (the question is open, or the converted
        /// campaign must be picked from the refreshed list) and the original must not run. False for
        /// everything else, including every fault: the old load path then runs as it always did.
        /// </summary>
        internal static bool TryInterceptLegacySlotSelection(SaveSlotsMenuGUI menu, SaveSlotData slot,
            string nativeSaveFolder, object selectionIntent)
        {
            if (!LegacyConversionSwitch.IsEnabled) return false;
            try
            {
                if (menu == null || slot == null || MainMenuPatches.IsSaveGameMode ||
                    MainMenuPatches.IsModsMode || MainMenuPatches.WasInGame ||
                    ReceivedSaveLoadCallbackBinding.CurrentDispatch != null)
                    return false;
                LegacyOldWayContinuation continuation = legacyOldWayContinuation;
                if (continuation != null && ReferenceEquals(continuation.Menu, menu) &&
                    ReferenceEquals(continuation.Slot, slot))
                    return !TryConsumeLegacyOldWayContinuation(menu, slot, selectionIntent);
                string folder = nativeSaveFolder ?? PlatformSpecific.GetSaveFolder();
                if (!TryGetLocalSteamId(out ulong local)) return false;
                var request = new LegacyConversionRequest(folder, slot.filename_no_extension, local, true,
                    () => SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(menu, selectionIntent));
                var prompt = new LegacyDialogPrompt(menu, slot, request, local);
                LegacySelectionOutcome outcome = LegacySelection.Select(request, prompt);
                return Apply(menu, slot, selectionIntent, outcome, prompt);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[LegacyConversion] The selection hook failed and the save loads the old way: " +
                    ex.GetType().Name);
                return false;
            }
        }

        private static bool Apply(SaveSlotsMenuGUI menu, SaveSlotData slot, object selectionIntent,
            LegacySelectionOutcome outcome, LegacyDialogPrompt prompt)
        {
            switch (outcome.Action)
            {
                case LegacySelectionAction.Wait:
                    // The question is on screen. Cancel the original selection, then bind the answer
                    // to the exact cancellation tombstone that now owns this menu.
                    if (!SaveSystemPatches.CancelLocalLoadSelection(menu, selectionIntent) ||
                        prompt == null || !prompt.ArmAfterCancellation())
                    {
                        prompt?.Invalidate();
                    }
                    return true;
                case LegacySelectionAction.OpenTypedSlot:
                    // The converted campaign is its own slot. It is picked from the refreshed list and
                    // loads through the ordinary typed selection, which owns the host-start claim.
                    SaveSystemPatches.CancelLocalLoadSelection(menu, selectionIntent);
                    AnnounceConverted(menu);
                    return true;
                default:
                    if (outcome.Result != null && outcome.Result.Status == LegacyConversionStatus.Quarantined)
                        Utils.ChatManager.AddMessage("[System] " + slot.filename_no_extension + ": " +
                            LegacyConversionWording.NeedsAttentionTag + ". " + outcome.Result.PlainReason +
                            " The save still loads the old way.");
                    else if (outcome.Result != null &&
                        outcome.Result.Reason == LegacyConversionReason.CaptureSourceUnsupported)
                        Utils.ChatManager.AddMessage(LegacyConversionWording.UnsupportedCaptureSourceChatLine);
                    return false;
            }
        }

        private static void AnnounceConverted(SaveSlotsMenuGUI menu)
        {
            Utils.ChatManager.AddMessage(LegacyConversionWording.ConvertedChatLine);
            ReopenLegacyMenu(menu);
        }

        private static void ReopenLegacyMenu(SaveSlotsMenuGUI menu)
        {
            MainMenuPatches.IsLoadGameMode = true;
            MainMenuPatches.IsSaveGameMode = false;
            MainMenuPatches.IsModsMode = false;
            MainMenuPatches.WasInGame = false;
            MainMenuPatches.IsMultiplayerSaveMode = false;
            AccessTools.Method(typeof(SaveSlotsMenuGUI), "Open", Type.EmptyTypes)?.Invoke(menu, null);
        }

        private static bool IsLegacySelectionStillCurrent(LegacyOldWayContinuation continuation,
            object selectionIntent)
        {
            if (continuation == null || !ReferenceEquals(continuation.PostCancellationIntent,
                    selectionIntent) || continuation.Menu == null || continuation.Slot == null ||
                !ReferenceEquals(GUIElements.me?.saves, continuation.Menu) ||
                GetLegacyMenuGeneration(continuation.Menu) != continuation.MenuGeneration ||
                MainMenuPatches.IsSaveGameMode || MainMenuPatches.IsModsMode || MainMenuPatches.WasInGame ||
                !SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(continuation.Menu,
                    continuation.PostCancellationIntent) ||
                !TryGetLocalSteamId(out ulong currentSteamId) ||
                currentSteamId != continuation.LocalSteamId ||
                SteamIdCharacterResolver.SessionGeneration != continuation.CharacterSessionGeneration ||
                !FolderMatches(continuation.Folder, PlatformSpecific.GetSaveFolder()) ||
                !SlotRemainsInMenu(continuation.Menu, continuation.Slot) ||
                !SessionRootsMatch(continuation))
                return false;
            return true;
        }

        private static bool SessionRootsMatch(LegacyOldWayContinuation continuation)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            ulong lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
            bool inLobby = lobby?.IsInLobby == true;
            bool isHost = lobby?.IsHost == true;
            ActorOperationSessionBinding session = null;
            bool hasSession = lobbyId != 0UL &&
                ActorOperationSession.TryGetLobbyBinding(lobbyId, out session);
            return ReferenceEquals(lobby, continuation.Lobby) &&
                lobbyId == continuation.LobbyId && inLobby == continuation.InLobby &&
                isHost == continuation.IsLobbyHost &&
                hasSession == (continuation.Session != null) &&
                (!hasSession || ReferenceEquals(session, continuation.Session)) &&
                ReferenceEquals(transport, continuation.Transport) &&
                ReferenceEquals(transport?.ActiveWorldEntryAttempt, continuation.Attempt) &&
                (continuation.Session == null ||
                 ReferenceEquals(transport?.WorldEntryAdmissionSession, continuation.Session)) &&
                ReferenceEquals(online, continuation.Online) &&
                (online?.IsOnlineCoopEnabled == true) == continuation.OnlineEnabled;
        }

        private static bool FolderMatches(string expected, string current)
        {
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                string left = Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                string right = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                return string.Equals(left, right, comparison);
            }
            catch { return false; }
        }

        private static bool SlotRemainsInMenu(SaveSlotsMenuGUI menu, SaveSlotData slot)
        {
            try
            {
                var rows = typeof(SaveSlotsMenuGUI).GetField("_slots", PrivateInstance)
                    ?.GetValue(menu) as List<SaveSlotGUI>;
                FieldInfo dataField = typeof(SaveSlotGUI).GetField("_data", PrivateInstance);
                if (rows == null || dataField == null) return false;
                foreach (SaveSlotGUI row in rows)
                    if (row != null && ReferenceEquals(dataField.GetValue(row), slot)) return true;
            }
            catch (Exception) { }
            return false;
        }

        private static bool TryConsumeLegacyOldWayContinuation(SaveSlotsMenuGUI menu,
            SaveSlotData slot, object selectionIntent)
        {
            LegacyOldWayContinuation continuation = legacyOldWayContinuation;
            if (continuation == null || !ReferenceEquals(continuation.Menu, menu) ||
                !ReferenceEquals(continuation.Slot, slot) ||
                Interlocked.CompareExchange(ref continuation.Consumed, 1, 0) != 0 ||
                !IsLegacySelectionStillCurrent(continuation, selectionIntent))
                return false;
            return true;
        }

        // A callback may resume the old path only while its exact cancellation intent is current.
        // The bypass is thread-scoped and cleared even when reflection fails, so it cannot leak into
        // a later selection.
        private static bool SelectLegacySlotTheOldWay(LegacyOldWayContinuation continuation)
        {
            if (!IsLegacySelectionStillCurrent(continuation, continuation?.PostCancellationIntent))
                return false;
            MethodInfo select = AccessTools.Method(typeof(SaveSlotsMenuGUI),
                "OnSelectSlotPressed", new[] { typeof(SaveSlotData) });
            if (select == null) return false;
            LegacyOldWayContinuation previous = legacyOldWayContinuation;
            legacyOldWayContinuation = continuation;
            try
            {
                select.Invoke(continuation.Menu, new object[] { continuation.Slot });
                return Volatile.Read(ref continuation.Consumed) == 1;
            }
            catch (Exception)
            {
                return false;
            }
            finally { legacyOldWayContinuation = previous; }
        }

        /// <summary>The one-time question as the game's own two-button dialog.</summary>
        private sealed class LegacyDialogPrompt : ILegacyOwnSavePrompt
        {
            private readonly SaveSlotsMenuGUI menu;
            private readonly SaveSlotData slot;
            private readonly LegacyConversionRequest request;
            private readonly ulong localSteamId;
            private LegacyOldWayContinuation continuation;
            private int answered;

            internal LegacyDialogPrompt(SaveSlotsMenuGUI saveMenu, SaveSlotData selected,
                LegacyConversionRequest asked, ulong selectedLocalSteamId)
            {
                menu = saveMenu;
                slot = selected;
                request = asked;
                localSteamId = selectedLocalSteamId;
            }

            internal bool ArmAfterCancellation()
            {
                if (menu == null || slot == null || !TryGetLocalSteamId(out ulong currentSteamId) ||
                    currentSteamId != localSteamId ||
                    !FolderMatches(request.NativeSaveFolder, PlatformSpecific.GetSaveFolder()) ||
                    !SlotRemainsInMenu(menu, slot) ||
                    !ReferenceEquals(GUIElements.me?.saves, menu))
                    return false;
                object postCancellationIntent = SaveSystemPatches.CaptureLocalLoadSelectionIntent(menu);
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(menu, postCancellationIntent))
                    return false;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                ulong lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                ActorOperationSessionBinding session = null;
                if (lobbyId != 0UL) ActorOperationSession.TryGetLobbyBinding(lobbyId, out session);
                SteamP2PManager transport = SteamP2PManager.Instance;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                continuation = new LegacyOldWayContinuation
                {
                    Menu = menu,
                    Slot = slot,
                    Folder = request.NativeSaveFolder,
                    LocalSteamId = localSteamId,
                    CharacterSessionGeneration = SteamIdCharacterResolver.SessionGeneration,
                    PostCancellationIntent = postCancellationIntent,
                    MenuGeneration = GetLegacyMenuGeneration(menu),
                    Lobby = lobby,
                    LobbyId = lobbyId,
                    InLobby = lobby?.IsInLobby == true,
                    IsLobbyHost = lobby?.IsHost == true,
                    Session = session,
                    Transport = transport,
                    Attempt = transport?.ActiveWorldEntryAttempt,
                    Online = online,
                    OnlineEnabled = online?.IsOnlineCoopEnabled == true
                };
                return continuation.MenuGeneration != 0L && SessionRootsMatch(continuation);
            }

            internal void Invalidate() => continuation = null;

            public LegacyOwnSaveAnswer Ask(string basename)
            {
                if (GUIElements.me?.dialog == null) return LegacyOwnSaveAnswer.NotNow;
                GUIElements.me.dialog.OpenDialog(LegacyConversionWording.Confirmation,
                    LegacyConversionWording.ConvertLabel, new GJCommons.VoidDelegate(OnConvert),
                    LegacyConversionWording.NotNowLabel, new GJCommons.VoidDelegate(OnNotNow));
                return LegacyOwnSaveAnswer.Pending;
            }

            // "Not now": nothing is recorded; this selection loads the old way.
            private void OnNotNow()
            {
                if (Interlocked.Exchange(ref answered, 1) != 0 ||
                    !IsLegacySelectionStillCurrent(continuation,
                        continuation?.PostCancellationIntent)) return;
                SelectLegacySlotTheOldWay(continuation);
            }

            private void OnConvert()
            {
                if (Interlocked.Exchange(ref answered, 1) != 0 ||
                    !IsLegacySelectionStillCurrent(continuation,
                        continuation?.PostCancellationIntent)) return;
                try
                {
                    LegacyConversionRequest resumed = request.WithCurrentPredicate(
                        () => IsLegacySelectionStillCurrent(continuation,
                            continuation?.PostCancellationIntent));
                    LegacySelectionOutcome outcome = LegacySelection.Confirm(resumed);
                    if (outcome.Action == LegacySelectionAction.OpenTypedSlot)
                    {
                        AnnounceConverted(menu);
                        return;
                    }
                    Utils.ChatManager.AddMessage(outcome.Result?.Reason ==
                        LegacyConversionReason.CaptureSourceUnsupported
                        ? LegacyConversionWording.UnsupportedCaptureSourceChatLine
                        : LegacyConversionWording.ConvertFailedChatLine);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[LegacyConversion] The confirmed conversion failed and the save loads the old way: " +
                        ex.GetType().Name);
                }
                SelectLegacySlotTheOldWay(continuation);
            }
        }

        /// <summary>
        /// Draws a "Needs attention" note row under each legacy slot that is set aside. Choosing
        /// the row shows the reason and where the report is written.
        /// </summary>
        [HarmonyPatch("RedrawSlots")]
        [HarmonyPostfix]
        public static void RedrawSlots_LegacyConversion(SaveSlotsMenuGUI __instance)
        {
            if (!LegacyConversionSwitch.IsEnabled) return;
            try
            {
                if (MainMenuPatches.IsSaveGameMode || MainMenuPatches.IsModsMode || MainMenuPatches.WasInGame)
                    return;
                if (!TryGetLocalSteamId(out ulong local)) return;
                string folder = PlatformSpecific.GetSaveFolder();
                var slots = typeof(SaveSlotsMenuGUI).GetField("_slots", PrivateInstance)
                    ?.GetValue(__instance) as List<SaveSlotGUI>;
                var prefab = typeof(SaveSlotsMenuGUI).GetField("_save_slot_prefab", PrivateInstance)
                    ?.GetValue(__instance) as SaveSlotGUI;
                var table = typeof(SaveSlotsMenuGUI).GetField("_slots_table", PrivateInstance)
                    ?.GetValue(__instance) as SimpleUITable;
                var scrollView = typeof(SaveSlotsMenuGUI).GetField("_scroll_view", PrivateInstance)
                    ?.GetValue(__instance) as UIScrollView;
                FieldInfo dataField = typeof(SaveSlotGUI).GetField("_data", PrivateInstance);
                if (slots == null || prefab == null || !(bool)prefab || table == null || dataField == null) return;

                bool added = false;
                for (int i = 0; i < slots.Count; i++)
                {
                    SaveSlotGUI row = slots[i];
                    if (row == null || !(bool)row) continue;
                    var data = dataField.GetValue(row) as SaveSlotData;
                    if (data == null || string.IsNullOrEmpty(data.filename_no_extension)) continue;
                    LegacySlotMenuState state = LegacyMenu.Describe(folder, data.filename_no_extension, local);
                    if (state.Kind != LegacySlotMenuKind.NeedsAttention) continue;

                    SaveSlotGUI note = prefab.Copy(null, true, "");
                    if (note == null || !(bool)note) continue;
                    note.Show(null);
                    note.slot_name.text = LegacyConversionWording.Row(state.Basename);
                    note.slot_name.color = UnavailableLabelColor;
                    legacyNoteRows.Add(note, new LegacyNoteEntry { Note = state.Note });
                    slots.Insert(i + 1, note);
                    note.transform.SetSiblingIndex(row.transform.GetSiblingIndex() + 1);
                    LegacyMenu.TryWriteReport(folder, state);
                    added = true;
                    i++;
                }
                if (!added) return;
                table.Reposition();
                if (scrollView != null)
                {
                    scrollView.ResetPosition();
                    scrollView.UpdateScrollbars(true);
                }
                if (BaseGUI.for_gamepad && __instance.gamepad_controller != null)
                    __instance.gamepad_controller.ReinitItems(false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[LegacyConversion] The save menu notes could not be drawn: " + ex.GetType().Name);
            }
        }

        /// <summary>True when the row is a "Needs attention" note row; it shows its reason instead of loading.</summary>
        internal static bool TryShowLegacyNote(SaveSlotGUI row)
        {
            if (row == null || !legacyNoteRows.TryGetValue(row, out LegacyNoteEntry entry)) return false;
            if (GUIElements.me?.dialog != null)
                GUIElements.me.dialog.OpenOK(entry.Note, new GJCommons.VoidDelegate(() => { }));
            return true;
        }
    }

    /// <summary>Routes a choice of a "Needs attention" note row to its reason. Every other row is untouched.</summary>
    [HarmonyPatch(typeof(SaveSlotGUI), "OnSlotSelect")]
    public static class SaveSlotGuiLegacyNotePatches
    {
        [HarmonyPrefix]
        public static bool OnSlotSelect_Prefix(SaveSlotGUI __instance) =>
            !(LegacyConversionSwitch.IsEnabled && SaveSlotsMenuPatches.TryShowLegacyNote(__instance));
    }
}
