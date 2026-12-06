using System;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The game's window seam for the keyed affected-view set. This file names the
    // native window types, so only the mod compiles it; portable suites pass doubles.
    // Nothing here writes game state: each path reads the open window and redraws it.
    public partial class InventorySync : IAffectedViewWindows
    {
        private static readonly FieldInfo AutopsyStationField =
            typeof(AutopsyGUI).GetField("_autopti_obj", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo CraftStationField =
            typeof(BaseCraftGUI).GetField("craftery_wgo", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo AutopsyDrawBodyMethod =
            typeof(AutopsyGUI).GetMethod("DrawBody", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo BaseGuiOpenFrameField =
            typeof(BaseGUI).GetField("_open_frame", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo BaseGuiHideFrameField =
            typeof(BaseGUI).GetField("_hide_frame", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ChestLastSelectedPanelField =
            typeof(ChestGUI).GetField("_last_selected_panel", BindingFlags.Instance | BindingFlags.NonPublic);
        private const string OpeningLookupUnavailable =
            "cannot read the frame counters that name an opening of the chest " +
            "window: every opening then counts as the same one, so a redraw " +
            "requested before a close and reopen is delivered to the reopened " +
            "chest, and the first update after switching to another chest is " +
            "dropped";
        private const string SelectedPanelLookupUnavailable =
            "cannot read the selected panel of the chest window before its " +
            "redraw: the controller focus is then no longer kept on the " +
            "selected item across the redraw";
        private const string FullRedrawMethodUnavailable =
            "cannot call ChestGUI.FullRedrawPanels: an open chest is never " +
            "redrawn after a change";
        private const string OpenChestLookupUnavailable =
            "cannot read the open chest of the chest window: no redraw of an " +
            "open chest is delivered";
        private static bool openingLookupReported;
        private static bool selectedPanelLookupReported;
        private static bool fullRedrawMethodReported;
        private static bool openChestLookupReported;
        private readonly LocalChestPanelRefreshQueue localChestPanelRefresh =
            new LocalChestPanelRefreshQueue();
        private ChestGUI localChestObservedWindow;
        private long localChestObservedOpening;
        private bool localChestCaptureAttempted;

        private void FlushAffectedViews()
        {
            affectedViews.Flush(AffectedWindows);
        }

        private void ObserveLocalChestPanelBinding(SnapshotUpdateTick tick)
        {
            if (!CanObserveLocalChestPanelBinding(tick))
            {
                ClearLocalChestPanelRefresh();
                return;
            }

            ChestGUI gui = GUIElements.me?.chest;
            if (gui == null || !gui.is_shown)
            {
                ClearLocalChestPanelRefresh();
                return;
            }

            long opening = ReadLocalChestOpening(gui);
            if (ReferenceEquals(gui, localChestObservedWindow) &&
                localChestCaptureAttempted &&
                opening == localChestObservedOpening)
            {
                if (!localChestPanelRefresh.HasObserved)
                    return;

                LocalChestPanelRefreshBinding observed =
                    localChestPanelRefresh.Observed;
                if (ReferenceEquals(observed.Actor, tick.Player) &&
                    ReferenceEquals(observed.Session, tick.Session) &&
                    observed.CharacterSessionGeneration ==
                        tick.CharacterSessionGeneration)
                {
                    localChestPanelRefresh.UpdateValidationContext(tick);
                    return;
                }
            }

            // The shown check, the window reference and the two frame counters
            // are cheap on every Update. The window keeps its reference when
            // another chest, or the same one, is opened again: its opening
            // changes then. Read the private target only once per opening.
            localChestObservedWindow = gui;
            localChestObservedOpening = opening;
            localChestCaptureAttempted = true;
            if (TryCaptureLocalChestPanelBinding(gui, opening, tick,
                    out LocalChestPanelRefreshBinding binding))
            {
                localChestPanelRefresh.Observe(binding);
            }
            else
            {
                localChestPanelRefresh.Clear();
            }
        }

        private bool CanObserveLocalChestPanelBinding(SnapshotUpdateTick tick)
        {
            return tick != null && tick.SyncEnabled && !tick.ApplyingRemote &&
                tick.OnlineEnabled && tick.HasSession && tick.Session != null &&
                tick.Player != null;
        }

        private bool TryCaptureLocalChestPanelBinding(
            ChestGUI gui,
            long opening,
            SnapshotUpdateTick tick,
            out LocalChestPanelRefreshBinding binding)
        {
            binding = default(LocalChestPanelRefreshBinding);
            if (gui == null || !gui.is_shown || tick?.Player == null ||
                tick.Session == null)
                return false;

            try
            {
                if (chestObjectField == null)
                {
                    chestObjectField = typeof(ChestGUI).GetField(
                        "_chest_obj",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    if (chestObjectField == null)
                    {
                        ReportUnavailableLocalChestLookup(
                            ref openChestLookupReported, OpenChestLookupUnavailable);
                        return false;
                    }
                }
                WorldGameObject chest = chestObjectField?.GetValue(gui) as WorldGameObject;
                if (!IsCurrentOpenChestTarget(chest))
                    return false;

                binding = new LocalChestPanelRefreshBinding(
                    gui, opening, chest, chest.unique_id, tick.Player,
                    tick.Session, tick.CharacterSessionGeneration, tick);
                return binding.IsBound;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsCurrentOpenChestTarget(WorldGameObject chest)
        {
            if (chest == null || chest.is_removed || chest.unique_id <= 0L)
                return false;
            try
            {
                return ReferenceEquals(
                    WorldMap.GetWorldGameObjectByUniqueId(chest.unique_id, false), chest);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool QueueLocalChestPanelRefresh(SnapshotUpdateTick tick)
        {
            return tick != null && tick.SyncEnabled && !tick.ApplyingRemote &&
                tick.HasSession && tick.Session != null && tick.Player != null &&
                IsSnapshotUpdateTickCurrent(tick, requireLatest: false) &&
                RequestObservedLocalChestPanelRefresh(tick);
        }

        // The hook reads only which opening of the window is live, never the
        // chest or its widgets: those are read on Update, before any redraw.
        private bool RequestObservedLocalChestPanelRefresh(SnapshotUpdateTick tick)
        {
            try
            {
                ChestGUI gui = GUIElements.me?.chest;
                if (gui == null || !gui.is_shown)
                    return false;

                var live = new LocalChestPanelRefreshBinding(
                    gui, ReadLocalChestOpening(gui), null, 0L, tick.Player,
                    tick.Session, tick.CharacterSessionGeneration, tick);
                if (localChestPanelRefresh.Request(live))
                    return true;
            }
            catch (Exception)
            {
                return false;
            }

            // A refused request may have met a witness of another keeper,
            // session or generation. It schedules one exact recapture on
            // Update. That stays a field write.
            if (localChestObservedWindow != null)
                localChestCaptureAttempted = false;
            return false;
        }

        // One warning for every native member the open chest redraw needs and
        // the game does not expose, and one flag for each consequence: no
        // cause clears within a process, and one must not hide another.
        private static void ReportUnavailableLocalChestLookup(ref bool reported, string consequence)
        {
            if (reported)
                return;
            reported = true;
            CoopMod.Logger.LogWarning("[InventorySync] The open chest redraw " + consequence + ".");
        }

        // BaseGUI.Open writes _open_frame and BaseGUI.Hide writes _hide_frame on
        // every call. They name one opening of the singleton window even across
        // two ticks that never saw it closed. If the game stops exposing them,
        // every opening of the window counts as the same one.
        private static long ReadLocalChestOpening(ChestGUI gui)
        {
            if (BaseGuiOpenFrameField == null || BaseGuiHideFrameField == null)
            {
                ReportUnavailableLocalChestLookup(
                    ref openingLookupReported, OpeningLookupUnavailable);
                return 0L;
            }
            try
            {
                return LocalChestOpening.FromFrames(
                    (int)BaseGuiOpenFrameField.GetValue(gui),
                    (int)BaseGuiHideFrameField.GetValue(gui));
            }
            catch (Exception)
            {
                ReportUnavailableLocalChestLookup(
                    ref openingLookupReported, OpeningLookupUnavailable);
                return 0L;
            }
        }

        private void FlushLocalChestPanelRefresh(SnapshotUpdateTick updateTick)
        {
            if (!localChestPanelRefresh.TryTake(
                    out LocalChestPanelRefreshBinding requested))
                return;

            var requestedTick = requested.ValidationContext as SnapshotUpdateTick;
            if (!IsSnapshotUpdateTickCurrent(requestedTick, requireLatest: false) ||
                !IsSnapshotUpdateTickCurrent(updateTick))
                return;

            ChestGUI gui = GUIElements.me?.chest;
            if (gui == null || !gui.is_shown)
            {
                ClearLocalChestPanelRefresh();
                return;
            }

            long opening = ReadLocalChestOpening(gui);
            localChestObservedWindow = gui;
            localChestObservedOpening = opening;
            localChestCaptureAttempted = true;
            if (!TryCaptureLocalChestPanelBinding(gui, opening, updateTick,
                    out LocalChestPanelRefreshBinding current))
            {
                localChestPanelRefresh.Clear();
                return;
            }

            if (!LocalChestPanelRefreshQueue.MatchesCurrent(requested, current) ||
                !IsSnapshotUpdateTickCurrent(requestedTick, requireLatest: false) ||
                !IsSnapshotUpdateTickCurrent(updateTick))
            {
                // Adopt the new live binding for a later mutation, but never
                // let a stale request redraw a replacement chest/window: that
                // includes the same chest opened again after the request.
                localChestPanelRefresh.Observe(current);
                return;
            }

            localChestPanelRefresh.Observe(current);
            if (!IsSnapshotUpdateTickCurrent(requestedTick, requireLatest: false) ||
                !IsSnapshotUpdateTickCurrent(updateTick))
                return;
            try
            {
                RedrawOpenChestPanels(gui);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Could not refresh the local player's open chest: {ex.Message}");
            }
        }

        private void ClearLocalChestPanelRefresh()
        {
            localChestPanelRefresh.Clear();
            localChestObservedWindow = null;
            localChestObservedOpening = 0L;
            localChestCaptureAttempted = false;
        }

        object IAffectedViewWindows.OpenWindow(AffectedViewKey key)
        {
            try
            {
                switch (key.Kind)
                {
                    case AffectedViewKind.OpenChest:
                        return OpenChestWindow(key.TargetId);
                    case AffectedViewKind.Ingredients:
                    case AffectedViewKind.CraftQueue:
                        return OpenCraftWindow(key.TargetId);
                    case AffectedViewKind.AutopsyChoices:
                        return OpenAutopsyWindow(key.TargetId);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Could not read open window for {key}: {ex.Message}");
            }
            return null;
        }

        object IAffectedViewWindows.LocalActor() => MainGame.me?.player;

        void IAffectedViewWindows.Redraw(AffectedViewKey key, object window)
        {
            try
            {
                switch (key.Kind)
                {
                    case AffectedViewKind.OpenChest:
                        RedrawOpenChestPanels((ChestGUI)window);
                        break;
                    case AffectedViewKind.Ingredients:
                        foreach (CraftItemGUI item in ((CraftGUI)window).GetItemsList())
                            item?.Redraw();
                        break;
                    case AffectedViewKind.CraftQueue:
                        ((CraftGUI)window).queue?.Redraw();
                        break;
                    case AffectedViewKind.AutopsyChoices:
                        AutopsyDrawBodyMethod?.Invoke((AutopsyGUI)window, null);
                        break;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Could not redraw open view {key}: {ex.Message}");
            }
        }

        private ChestGUI OpenChestWindow(long uniqueId)
        {
            ChestGUI gui = GUIElements.me?.chest;
            if (gui == null || !gui.is_shown)
                return null;

            if (chestObjectField == null)
            {
                chestObjectField = typeof(ChestGUI).GetField(
                    "_chest_obj",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (chestObjectField == null)
                {
                    ReportUnavailableLocalChestLookup(
                        ref openChestLookupReported, OpenChestLookupUnavailable);
                }
            }
            WorldGameObject openChest =
                chestObjectField?.GetValue(gui) as WorldGameObject;
            return openChest != null && openChest.unique_id == uniqueId ? gui : null;
        }

        // Without the native redraw nothing has changed, so the focus is not
        // touched either.
        private void RedrawOpenChestPanels(ChestGUI gui)
        {
            if (chestFullRedrawMethod == null)
            {
                chestFullRedrawMethod = typeof(ChestGUI).GetMethod(
                    "FullRedrawPanels",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (chestFullRedrawMethod == null)
                {
                    ReportUnavailableLocalChestLookup(
                        ref fullRedrawMethodReported, FullRedrawMethodUnavailable);
                    return;
                }
            }

            OpenChestPanelFocus focus = OpenChestRedrawFocus(gui);
            chestFullRedrawMethod.Invoke(
                gui, new object[] { focus.FullRedrawArgument });
            RefocusAfterRedraw(gui, focus);
        }

        // The selection read before the redraw. FullRedrawPanels gives a
        // passed index precedence over the selected item. Only a focus without
        // a selected item passes one. ChestGUI keeps the focused cell as the
        // selected item of its last selected panel; that panel and that item
        // are kept for the lookup made after the redraw. Only a focus under the
        // controller has either: the native redraw leaves the keyboard
        // selection alone, and so does the mod.
        private static OpenChestPanelFocus OpenChestRedrawFocus(ChestGUI gui)
        {
            try
            {
                bool controllerFocus = BaseGUI.for_gamepad &&
                    gui.gamepad_controller != null;
                if (!controllerFocus)
                    return default(OpenChestPanelFocus);

                InventoryPanelGUI panel = null;
                Item selected = null;
                if (ChestLastSelectedPanelField == null)
                {
                    ReportUnavailableLocalChestLookup(
                        ref selectedPanelLookupReported, SelectedPanelLookupUnavailable);
                }
                else
                {
                    panel = ChestLastSelectedPanelField.GetValue(gui) as InventoryPanelGUI;
                    selected = panel?.selected_item;
                    if (selected == null || selected.IsEmpty())
                    {
                        panel = null;
                        selected = null;
                    }
                }
                return new OpenChestPanelFocus(
                    controllerFocus,
                    gui.gamepad_controller.focused_item_index,
                    panel,
                    selected);
            }
            catch (Exception)
            {
                // The native default: resolve the selected item in its panel.
                ReportUnavailableLocalChestLookup(
                    ref selectedPanelLookupReported, SelectedPanelLookupUnavailable);
                return default(OpenChestPanelFocus);
            }
        }

        // A selected item was left to the native redraw, which has resolved it
        // by identity when it survived. One that an update has replaced or
        // removed was not found, and the game then focused its first cell: the
        // index read before the redraw is restored instead, as long as the
        // rebuilt list still has it, on an active item. Otherwise nothing is
        // called, and the focus stays where the game put it. An empty cell and
        // the keyboard have no selected item and never get here.
        private static void RefocusAfterRedraw(ChestGUI gui, OpenChestPanelFocus focus)
        {
            if (!focus.HasSelectedItem)
                return;

            try
            {
                GamepadNavigationController controller = gui.gamepad_controller;
                BaseItemCellGUI cell = gui.is_shown && controller != null
                    ? (focus.SelectedPanel as InventoryPanelGUI)?.GetItemCellGuiForItem(
                        focus.SelectedItem as Item)
                    : null;
                bool found = cell != null;
                // The list is read only once the item has proved gone.
                bool? itemAtIndexIsActive = found
                    ? null
                    : ActiveNavigationItemAt(controller, focus.FocusedIndex);
                if (!focus.RestoresIndex(found, itemAtIndexIsActive))
                    return;
                controller.SetFocusedItem(focus.FocusedIndex, true);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Could not keep the focus of the open chest: " +
                    ex.GetType().Name + ": " + ex.Message);
            }
        }

        // GamepadNavigationController keeps its rebuilt list private. Its range
        // is public through the items of that list: ReinitItems collects the
        // navigation items under the controller and numbers each by its place.
        // SetFocusedItem turns an index outside the list into the first cell,
        // so no index is passed without this check. Null when the list has no
        // item there, otherwise whether that item is active: its index branch
        // focuses nothing when the item is inactive.
        private static bool? ActiveNavigationItemAt(GamepadNavigationController controller, int index)
        {
            if (controller == null || index < 0)
                return null;
            foreach (GamepadNavigationItem item in
                controller.GetComponentsInChildren<GamepadNavigationItem>())
            {
                if (item != null && item.index == index)
                    return item.active;
            }
            return null;
        }

        private static CraftGUI OpenCraftWindow(long stationId)
        {
            CraftGUI gui = GUIElements.me?.craft;
            if (gui == null || !gui.is_shown)
                return null;
            WorldGameObject station = CraftStationField?.GetValue(gui) as WorldGameObject;
            return station != null && station.unique_id == stationId ? gui : null;
        }

        private static AutopsyGUI OpenAutopsyWindow(long stationId)
        {
            AutopsyGUI gui = GUIElements.me?.autopsy;
            if (gui == null || !gui.is_shown)
                return null;
            WorldGameObject station = AutopsyStationField?.GetValue(gui) as WorldGameObject;
            return station != null && station.unique_id == stationId ? gui : null;
        }
    }
}
