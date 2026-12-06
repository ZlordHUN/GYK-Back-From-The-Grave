using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// Manages save slot selection in the multiplayer lobby - mirrors singleplayer save selector.
    /// On the HOST, displays the host's own local saves (clickable, selectable).
    /// On a CLIENT, displays the host's saves mirrored via HostSaveListSync (read-only,
    /// including the host's "New Game" option and currently-selected slot highlighted).
    /// </summary>
    public class SaveSelectorPanel : MonoBehaviour
    {
        private const int SelectionFrameHorizontalPadding = 14;
        private const int SelectionFrameVerticalPadding = 8;

        private GameObject dialogFrame;
        private UILabel titleLabel;
        private UIScrollView scrollView;
        private UIPanel scrollPanel;
        private GameObject slotsContainer;
        private SimpleUITable slotsTable;
        private List<GameObject> slotItems = new List<GameObject>();
        // The host rows' save data, as read from the save folder (host mode only).
        private List<SaveSlotData> loadedHostSlots;
        private GameObject slotTemplate;
        private SaveSlotData selectedSlot;
        private bool hasSelection;
        private bool deleteInProgress;
        private bool deleteConfirmationOpen;
        private object deleteConfirmationLifetime = new object();
        private bool readOnlyMirrorMode; // true = show host's saves (client view)
        private bool subscribedToHostSaveListUpdates;
        private long userSelectionRevision;
        private long slotsRevision;
        private int managedSelectionDepth;
        // Fingerprint of the host's save folder at the last disk read, so
        // opening the lobby does not reread an unchanged slot list.
        private string loadedSaveFingerprint;
        // The rows on screen were read from this machine's save folder. A lobby joined
        // as a member shows the host's mirrored rows instead; those are display-only and
        // must be rebuilt when this machine later hosts, even if its folder is unchanged.
        private bool slotRowsAreLocalSaves;

        /// <summary>
        /// Set by the main-menu warm-up while it builds the lobby: the panel is
        /// built without reading the local saves (see Initialize).
        /// </summary>
        internal static bool DeferLocalSaveReadOnCreate;
        
        public System.Action<SaveSlotData> OnSlotSelected;
        public System.Action OnSlotsChanged;

        internal long UserSelectionRevision => Interlocked.Read(
            ref userSelectionRevision);
        internal long SlotsRevision => Interlocked.Read(ref slotsRevision);
        
        /// <summary>
        /// Initialize the save selector panel with singleplayer-style dialog
        /// </summary>
        /// <param name="parent">Parent transform</param>
        /// <param name="localPosition">Local position in UI space</param>
        /// <param name="saveSlotTemplate">Save slot template to clone from SaveSlotsMenuGUI</param>
        public void Initialize(Transform parent, Vector3 localPosition, GameObject saveSlotTemplate)
        {
            deleteConfirmationLifetime = new object();
            transform.SetParent(parent, false);
            gameObject.name = "SaveSelectorPanel";
            gameObject.layer = 13;
            transform.localPosition = localPosition;
            
            this.slotTemplate = saveSlotTemplate;
            
            // Client-in-lobby = mirror host's saves read-only. Host shows own saves normally.
            readOnlyMirrorMode = (SteamLobbyManager.Instance != null
                                  && SteamLobbyManager.Instance.CurrentLobbyID.IsValid()
                                  && !SteamLobbyManager.Instance.IsHost);
            CoopMod.Logger.LogInfo($"[SaveSelectorPanel] readOnlyMirrorMode = {readOnlyMirrorMode}");
            
            // Find and clone the SaveSlotsMenuGUI as a base
            var saveSlotsMenuGUI = Object.FindObjectOfType<SaveSlotsMenuGUI>(true);
            if (saveSlotsMenuGUI != null)
            {
                // Clone the entire save slots menu to get the proper frame
                GameObject menuClone = Object.Instantiate(saveSlotsMenuGUI.gameObject, transform);
                menuClone.name = "SaveSelectorDialog";
                menuClone.layer = 13;
                menuClone.transform.localPosition = Vector3.zero;
                menuClone.transform.localScale = Vector3.one;

                // Navigation in the cloned save menu belongs to the original
                // SaveSlotsMenuGUI. Lobby slots receive fresh callbacks below.
                foreach (var controller in menuClone.GetComponentsInChildren<GamepadNavigationController>(true))
                    Object.DestroyImmediate(controller);
                foreach (var navigationItem in menuClone.GetComponentsInChildren<GamepadNavigationItem>(true))
                    Object.DestroyImmediate(navigationItem);
                foreach (var menuItem in menuClone.GetComponentsInChildren<MenuItemGUI>(true))
                    Object.DestroyImmediate(menuItem);
                
                // Remove the SaveSlotsMenuGUI component - we'll manage it ourselves
                var menuComponent = menuClone.GetComponent<SaveSlotsMenuGUI>();
                if (menuComponent != null)
                {
                    Object.DestroyImmediate(menuComponent);
                }
                
                // Clean up any stale ModEntry_ objects that leaked from Mods mode
                var modEntries = menuClone.GetComponentsInChildren<Transform>(true);
                foreach (var t in modEntries)
                {
                    if (t != null && t.name.StartsWith("ModEntry_"))
                    {
                        CoopMod.Logger.LogInfo($"[SaveSelector] Removing stale mod entry: {t.name}");
                        Object.DestroyImmediate(t.gameObject);
                    }
                }
                
                // Find the scroll view and table from the cloned menu
                scrollView = menuClone.GetComponentInChildren<UIScrollView>(true);
                slotsTable =
                    menuClone.GetComponentInChildren<SimpleUITable>(true);
                
                if (scrollView != null)
                {
                    scrollPanel = scrollView.GetComponent<UIPanel>();
                    CoopMod.Logger.LogInfo("Found ScrollView and UIPanel from cloned SaveSlotsMenuGUI");
                }
                
                if (slotsTable != null)
                {
                    // Match vanilla SaveSlotsMenuGUI. The prefab also carries a
                    // disabled legacy UITable whose bounds-based X calculation
                    // shifts these asymmetric rows left when invoked manually.
                    slotsTable.dont_change_x = true;
                    slotsContainer = slotsTable.gameObject;
                    CoopMod.Logger.LogInfo(
                        "Found SimpleUITable for save slots (X locked)");
                    RemoveClonedMenuSaveSlots();
                }
                
                // Find and update the title label
                var labels = menuClone.GetComponentsInChildren<UILabel>(true);
                foreach (var label in labels)
                {
                    if (label.text.Contains("Pick") || label.text.Contains("save") || label.name.ToLower().Contains("title"))
                    {
                        titleLabel = label;
                        titleLabel.text = readOnlyMirrorMode ? "Host's save slot" : "Pick a save slot";
                        CoopMod.Logger.LogInfo($"Found and updated title label: {titleLabel.name}");
                        break;
                    }
                }
                
                // Remove the close button (red X) - we don't need it in multiplayer
                var allButtons = menuClone.GetComponentsInChildren<UIButton>(true);
                foreach (var button in allButtons)
                {
                    if (button.name.ToLower().Contains("close") || button.name.ToLower().Contains("exit") || 
                        button.gameObject.name.ToLower().Contains("x"))
                    {
                        button.gameObject.SetActive(false);
                        CoopMod.Logger.LogInfo($"Removed close button: {button.name}");
                    }
                }
                
                menuClone.SetActive(true);
                dialogFrame = menuClone;
            }
            else
            {
                CoopMod.Logger.LogError("Could not find SaveSlotsMenuGUI to clone!");
                CreateFallbackDialog();
            }
            
            // Load save slots. The main-menu warm-up builds this panel before
            // anyone hosts: reading the local saves there opens and checks every
            // campaign store on one frame (live 12-04: 3.7 s with 11 saves, the
            // main-menu freeze after startup), and a joining player never needs
            // them. The rows are read when the lobby opens as host instead
            // (InitializeAsHost -> SetReadOnlyMirrorMode(false) -> LoadSaveSlots).
            if (DeferLocalSaveReadOnCreate && !readOnlyMirrorMode)
                CoopMod.Logger.LogInfo("[SaveSelectorPanel] Local save list deferred until the lobby opens as host");
            else
                LoadSaveSlots();

            // Client: keep panel in sync with host's list / selection changes.
            if (readOnlyMirrorMode)
            {
                SubscribeToHostSaveListUpdates();
            }
            
            CoopMod.Logger.LogInfo($"SaveSelectorPanel initialized at {localPosition}");
        }

        private void OnDestroy()
        {
            deleteConfirmationLifetime = null;
            UnsubscribeFromHostSaveListUpdates();
            if (HostSaveListSync.LoadedHostSlots == (System.Func<IList<SaveSlotData>>)ProvideLoadedHostSlots)
                HostSaveListSync.LoadedHostSlots = null;
        }

        /// <summary>
        /// The host rows' save data while it still matches the save folder, so
        /// the list sent to the lobby is not read from disk again.
        /// </summary>
        private IList<SaveSlotData> ProvideLoadedHostSlots()
        {
            if (this == null || readOnlyMirrorMode || loadedHostSlots == null ||
                SaveListChangedSinceLoad())
                return null;
            return new List<SaveSlotData>(loadedHostSlots);
        }

        /// <summary>
        /// Removes the row of a save that was just deleted and keeps the other
        /// rows, which a full reload would rebuild by verifying every save
        /// again. False when the row is not there; the caller then reloads.
        /// </summary>
        private bool TryRemoveDeletedSlotRow(string filename)
        {
            string rowName = "SaveSlot_" + filename;
            int index = slotItems.FindIndex(row => row != null && row.name == rowName);
            if (index < 0)
                return false;
            GameObject removed = slotItems[index];
            slotItems.RemoveAt(index);
            removed.SetActive(false);
            Object.Destroy(removed);
            loadedHostSlots?.RemoveAll(slot =>
                slot != null && string.Equals(slot.filename_no_extension, filename,
                    System.StringComparison.Ordinal));
            UpdateSlotHighlights();
            if (slotsTable != null)
                slotsTable.Reposition();
            if (scrollView != null)
                scrollView.RestrictWithinBounds(true);
            loadedSaveFingerprint = CurrentSaveFingerprint();
            Interlocked.Increment(ref slotsRevision);
            OnSlotsChanged?.Invoke();
            CoopMod.Logger.LogInfo($"[SaveSelectorPanel] Removed the row of deleted save '{filename}'");
            return true;
        }

        public void SetReadOnlyMirrorMode(bool enabled)
        {
            if (readOnlyMirrorMode == enabled)
            {
                if (enabled)
                {
                    SubscribeToHostSaveListUpdates();
                }
                else
                {
                    UnsubscribeFromHostSaveListUpdates();
                }

                CoopMod.Logger.LogInfo($"[SaveSelectorPanel] Refreshing {(enabled ? "client mirror" : "host local")} save list");
                if (!enabled && slotRowsAreLocalSaves && !SaveListChangedSinceLoad())
                    return;
                LoadSaveSlots();
                return;
            }

            if (enabled)
            {
                SubscribeToHostSaveListUpdates();
            }
            else
            {
                UnsubscribeFromHostSaveListUpdates();
            }

            readOnlyMirrorMode = enabled;
            selectedSlot = null;
            hasSelection = false;

            if (titleLabel != null)
            {
                titleLabel.text = readOnlyMirrorMode ? "Host's save slot" : "Pick a save slot";
            }

            CoopMod.Logger.LogInfo($"[SaveSelectorPanel] Switched to {(readOnlyMirrorMode ? "client mirror" : "host local")} mode");
            LoadSaveSlots();
        }

        private void SubscribeToHostSaveListUpdates()
        {
            if (subscribedToHostSaveListUpdates)
                return;

            HostSaveListSync.OnUpdated += OnHostSaveListUpdated;
            subscribedToHostSaveListUpdates = true;
        }

        private void UnsubscribeFromHostSaveListUpdates()
        {
            if (!subscribedToHostSaveListUpdates)
                return;

            HostSaveListSync.OnUpdated -= OnHostSaveListUpdated;
            subscribedToHostSaveListUpdates = false;
        }

        private void OnHostSaveListUpdated()
        {
            // Rebuild slot list from the mirrored host data.
            LoadSaveSlots();
        }
        
        private void CreateFallbackDialog()
        {
            // Fallback: create a simple dialog if we can't clone SaveSlotsMenuGUI
            CoopMod.Logger.LogWarning("Using fallback dialog creation");
            
            dialogFrame = new GameObject("SaveSelectorDialog");
            dialogFrame.layer = 13;
            dialogFrame.transform.SetParent(transform, false);
            dialogFrame.transform.localPosition = Vector3.zero;
            dialogFrame.transform.localScale = Vector3.one;
            
            // Create a simple panel
            var panel = dialogFrame.AddComponent<UIPanel>();
            panel.depth = 110;
            
            // Create title
            GameObject titleObj = new GameObject("Title");
            titleObj.layer = 13;
            titleObj.transform.SetParent(dialogFrame.transform, false);
            titleObj.transform.localPosition = new Vector3(0, 200, 0);
            
            titleLabel = titleObj.AddComponent<UILabel>();
            titleLabel.text = "Pick a save slot";
            titleLabel.fontSize = 24;
            titleLabel.alignment = NGUIText.Alignment.Center;
            titleLabel.depth = 111;
            
            CreateScrollView();
        }
        
        private void CreateScrollView()
        {
            // Fallback scroll view creation (only used if we couldn't clone SaveSlotsMenuGUI)
            GameObject scrollObj = new GameObject("SaveScrollView");
            scrollObj.layer = 13;
            scrollObj.transform.SetParent(dialogFrame.transform, false);
            scrollObj.transform.localPosition = new Vector3(0, 0, 0);
            scrollObj.transform.localScale = Vector3.one;
            
            scrollPanel = scrollObj.AddComponent<UIPanel>();
            scrollPanel.depth = 111;
            scrollPanel.clipping = UIDrawCall.Clipping.SoftClip;
            scrollPanel.clipSoftness = new Vector2(4, 4);
            scrollPanel.baseClipRegion = new Vector4(0, 0, 400, 400);
            
            scrollView = scrollObj.AddComponent<UIScrollView>();
            scrollView.movement = UIScrollView.Movement.Vertical;
            scrollView.dragEffect = UIScrollView.DragEffect.MomentumAndSpring;
            scrollView.scrollWheelFactor = 0.5f;
            scrollView.restrictWithinPanel = true;
            
            slotsContainer = new GameObject("SlotsContainer");
            slotsContainer.layer = 13;
            slotsContainer.transform.SetParent(scrollObj.transform, false);
            slotsContainer.transform.localPosition = Vector3.zero;
            
            slotsTable = slotsContainer.AddComponent<SimpleUITable>();
            slotsTable.alignment = SimpleUITable.Alignment.Top;
            slotsTable.offset = 10;
            slotsTable.dont_change_x = true;
            
            CoopMod.Logger.LogInfo("Created fallback scroll view");
        }
        
        private void LoadSaveSlots()
        {
            long timingStarted = MenuTiming.Begin();
            // The lobby is reused across sessions. Rebuilding every slot row
            // clones the native save menu for each row, which costs seconds;
            // keep the rows when the host's save list itself is unchanged.
            if (!readOnlyMirrorMode && slotRowsAreLocalSaves && slotItems.Count > 0 &&
                !SaveListChangedSinceLoad())
            {
                MenuTiming.End("SaveSelectorPanel.LoadSaveSlots skipped", timingStarted);
                return;
            }
            // Clear existing slots
            ClearSlots();

            loadedSaveFingerprint = CurrentSaveFingerprint();
            if (readOnlyMirrorMode)
            {
                // Client: build from mirrored host list; don't touch local disk.
                loadedHostSlots = null;
                BuildSlotsFromHostMirror();
            }
            else
            {
                // Host: read local disk saves as normal. With save diagnostics
                // on, the co-op save check inside the read logs its time by
                // stage (live 12-04: ~300 ms per co-op save, cause not known).
                bool timeSaveCheck = timingStarted != 0L;
                if (timeSaveCheck)
                {
                    GraveyardKeeperCoop.Multiplayer.Persistence.CheckpointNativeMaterializationStore.ResetDiscoveryTiming();
                    GraveyardKeeperCoop.Multiplayer.Persistence.CheckpointNativeMaterializationStore.DiscoveryTimingEnabled = true;
                }
                try { PlatformSpecific.ReadSaveSlots(OnSaveSlotsLoaded); }
                finally { GraveyardKeeperCoop.Multiplayer.Persistence.CheckpointNativeMaterializationStore.DiscoveryTimingEnabled = false; }
                if (timeSaveCheck)
                    CoopMod.Logger.LogInfo("[MenuTiming] co-op save check by stage: " +
                        GraveyardKeeperCoop.Multiplayer.Persistence.CheckpointNativeMaterializationStore.DescribeDiscoveryTiming());
            }
            slotRowsAreLocalSaves = !readOnlyMirrorMode;
            loadedSaveFingerprint = CurrentSaveFingerprint();
            MenuTiming.End("SaveSelectorPanel.LoadSaveSlots", timingStarted);
        }

        /// <summary>
        /// True when the host save folder changed since its last disk read.
        /// The fingerprint is names, lengths and write times only; it never
        /// reads a save body. An unavailable fingerprint forces a reload.
        /// </summary>
        private bool SaveListChangedSinceLoad()
        {
            string current = CurrentSaveFingerprint();
            return current == null || loadedSaveFingerprint == null ||
                !string.Equals(current, loadedSaveFingerprint,
                    System.StringComparison.Ordinal);
        }

        private static string CurrentSaveFingerprint()
        {
            try
            {
                string folder = PlatformSpecific.GetSaveFolder();
                if (string.IsNullOrEmpty(folder) ||
                    !System.IO.Directory.Exists(folder))
                    return "missing";
                string[] files = System.IO.Directory.GetFiles(folder);
                System.Array.Sort(files, System.StringComparer.Ordinal);
                var builder = new System.Text.StringBuilder(files.Length * 32);
                builder.Append(folder).Append(';');
                foreach (string path in files)
                {
                    string name = System.IO.Path.GetFileName(path);
                    // Only the files that define the visible slot list. Runtime
                    // sidecars such as <slot>.coop_identity.dat and
                    // <slot>.coop_positions.json change during play, and an
                    // autosave rewrites <slot>.info. None of those add or
                    // remove a row, so only names take part: a content change
                    // must not force a multi-second full rebuild when the
                    // lobby reopens. A new or removed slot changes the name
                    // set and reloads once, as it should.
                    if (!(name.EndsWith(".info", System.StringComparison.OrdinalIgnoreCase) ||
                          name.EndsWith(".gyk-coop-reservation",
                              System.StringComparison.OrdinalIgnoreCase)))
                        continue;
                    builder.Append(name).Append(';');
                }
                return builder.ToString();
            }
            catch (System.Exception) { return null; }
        }

        private void RemoveClonedMenuSaveSlots()
        {
            if (slotsContainer == null)
                return;

            var inheritedSlots = slotsContainer.GetComponentsInChildren<SaveSlotGUI>(true);
            int removed = 0;
            foreach (var inheritedSlot in inheritedSlots)
            {
                if (inheritedSlot == null || inheritedSlot.gameObject == slotTemplate)
                    continue;

                inheritedSlot.gameObject.SetActive(false);
                Object.Destroy(inheritedSlot.gameObject);
                removed++;
            }

            if (removed > 0)
            {
                CoopMod.Logger.LogInfo($"[SaveSelectorPanel] Removed {removed} inherited save slot(s) from cloned menu");
            }
        }

        /// <summary>
        /// Build slot items from HostSaveListSync (client mirror view).
        /// </summary>
        private void BuildSlotsFromHostMirror()
        {
            if (slotsContainer == null || slotTemplate == null)
            {
                CoopMod.Logger.LogWarning("[SaveSelectorPanel] Mirror load skipped - missing container or template");
                return;
            }

            var entries = HostSaveListSync.HostSlots;
            string selected = HostSaveListSync.HostSelectedFilename;
            bool hostHasSelection = selected != null;

            // Reflect the pre-list state in the title.
            if (titleLabel != null)
            {
                titleLabel.text = (entries == null || entries.Count == 0)
                    ? "Receiving the host's save list..."
                    : "Host's save slot";
            }

            if (entries != null)
            {
                foreach (var e in entries)
                {
                    CreateMirrorSlotItem(
                        e,
                        hostHasSelection &&
                        string.Equals(e.Filename, selected, System.StringComparison.Ordinal));
                }
            }

            if (slotsTable != null) slotsTable.Reposition();
            GuardRowLayouts();
            if (scrollView != null) scrollView.ResetPosition();
            Interlocked.Increment(ref slotsRevision);
            OnSlotsChanged?.Invoke();

            CoopMod.Logger.LogInfo(
                $"[SaveSelectorPanel] Built {slotItems.Count} mirrored host slot(s), " +
                $"selected='{selected ?? "<none>"}'");
        }

        private void ClearSlots()
        {
            foreach (var slot in slotItems)
            {
                if (slot != null)
                {
                    slot.SetActive(false);
                    Object.Destroy(slot);
                }
            }
            slotItems.Clear();
            slotRowsAreLocalSaves = false;
        }
        
        private void OnSaveSlotsLoaded(List<SaveSlotData> slots)
        {
            // In the multiplayer lobby, only show coop saves. Do not mutate the list
            // owned by PlatformSpecific: vanilla also uses it to allocate filenames.
            int sourceCount = slots != null ? slots.Count : 0;
            slots = (slots ?? new List<SaveSlotData>())
                .Where(GraveyardKeeperCoop.Patches.MainMenuPatches.IsMultiplayerSave)
                .ToList();
            CoopMod.Logger.LogInfo($"Loaded {slots.Count} of {sourceCount} save slots for multiplayer lobby (coop saves only)");
            loadedHostSlots = new List<SaveSlotData>(slots);
            HostSaveListSync.LoadedHostSlots = ProvideLoadedHostSlots;

            // ReadSaveSlots returns fresh objects. Preserve selection by filename when a
            // different slot was deleted and the list is rebuilt.
            if (hasSelection && selectedSlot != null)
            {
                string selectedFilename = selectedSlot.filename_no_extension;
                selectedSlot = slots.Find(slot =>
                    slot != null &&
                    string.Equals(
                        slot.filename_no_extension,
                        selectedFilename,
                        System.StringComparison.Ordinal));
                if (selectedSlot == null ||
                    (GraveyardKeeperCoop.Multiplayer.Persistence
                        .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                            selectedSlot.filename_no_extension) &&
                     GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                        .IsDamagedSlot(selectedSlot)))
                {
                    selectedSlot = null;
                    hasSelection = false;
                }
            }
            
            if (slotsContainer == null || slotTemplate == null)
            {
                CoopMod.Logger.LogError("Cannot create slots - missing container or template");
                return;
            }
            
            // Add "New Game" option first
            CreateSlotItem(null);
            
            // Add each save slot
            foreach (var slot in slots)
            {
                // Legacy empty metadata stays hidden. A current indexed native
                // materialization is a real checkpoint even when its committed
                // game time is zero or near zero.
                if (slot != null && (slot.game_time > 0.01f ||
                    (GraveyardKeeperCoop.Multiplayer.Persistence
                        .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                            slot.filename_no_extension) &&
                     GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                        .IsDamagedSlot(slot)) ||
                    GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                        .IsCurrentMaterializedSlot(slot)))
                {
                    CreateSlotItem(slot);
                }
            }

            UpdateSlotHighlights();
            
            // Reposition table/grid
            if (slotsTable != null)
            {
                slotsTable.Reposition();
            }
            LogRowLayout("built");
            GuardRowLayouts();
            
            // Reset scroll view position
            if (scrollView != null)
            {
                scrollView.ResetPosition();
            }

            Interlocked.Increment(ref slotsRevision);
            OnSlotsChanged?.Invoke();
            
            CoopMod.Logger.LogInfo($"Created {slotItems.Count} save slot items");
        }
        
        private void CreateSlotItem(SaveSlotData slotData)
        {
            if (slotTemplate == null)
            {
                CoopMod.Logger.LogError("No slot template available!");
                return;
            }
            
            // Clone the save slot template (this is already a properly configured SaveSlotGUI)
            GameObject slotObj = Object.Instantiate(slotTemplate, slotsContainer.transform);
            slotObj.name = slotData != null ? $"SaveSlot_{slotData.filename_no_extension}" : "NewGameSlot";
            slotObj.layer = 13;
            slotObj.transform.localScale = Vector3.one;
            Vector3 slotPosition = slotObj.transform.localPosition;
            slotPosition.x = 0f;
            slotObj.transform.localPosition = slotPosition;
            slotObj.SetActive(true);
            
            // Get the SaveSlotGUI component and configure it
            var saveSlotGUI = slotObj.GetComponent<SaveSlotGUI>();
            bool isDamaged = slotData != null &&
                GraveyardKeeperCoop.Multiplayer.Persistence
                    .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slotData.filename_no_extension) &&
                GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .IsDamagedSlot(slotData);
            UIWidget selectionFrame = null;
            GameObject deleteButtonObject = null;
            if (saveSlotGUI != null)
            {
                // Disable the SaveSlotGUI component to prevent auto-loading
                // but keep it for now to use Show() method
                saveSlotGUI.Show(slotData);
                if (isDamaged)
                    GraveyardKeeperCoop.Patches.SaveSlotsMenuPatches
                        .PresentDamagedSlot(slotObj);
                
                // Hide the gamepad_frame initially (we use it for selection highlighting)
                if (saveSlotGUI.gamepad_frame != null)
                {
                    selectionFrame = saveSlotGUI.gamepad_frame;
                    saveSlotGUI.gamepad_frame.gameObject.SetActive(false);
                    BindSelectionFrameToRow(slotObj, selectionFrame, saveSlotGUI.back);
                }

                deleteButtonObject = saveSlotGUI.delete_button;
                
                // NOW destroy it so it doesn't handle clicks
                Object.Destroy(saveSlotGUI);
                
                // Host slots keep a replacement delete action. New Game and mirrored
                // client slots never expose deletion.
                if (deleteButtonObject != null)
                {
                    deleteButtonObject.SetActive(slotData != null && !readOnlyMirrorMode && !isDamaged);
                    if (slotData != null && !readOnlyMirrorMode && !isDamaged)
                        ConfigureDeleteButton(deleteButtonObject, slotData);
                }
                
                // Disable default slot buttons while preserving the rebound delete button.
                var uiButtons = slotObj.GetComponentsInChildren<UIButton>(true);
                foreach (var btn in uiButtons)
                {
                    if (deleteButtonObject != null && slotData != null && !readOnlyMirrorMode &&
                        (btn.gameObject == deleteButtonObject ||
                         btn.transform.IsChildOf(deleteButtonObject.transform)))
                    {
                        continue;
                    }
                    Object.Destroy(btn);
                }
                
                CoopMod.Logger.LogInfo($"Configured SaveSlotGUI for: {(slotData != null ? slotData.real_time : "New Game")}");
            }
            else
            {
                CoopMod.Logger.LogWarning("SaveSlotGUI component not found on cloned slot");
                // Fallback: manually update labels
                UpdateSlotLabels(slotObj, slotData);
                if (isDamaged)
                    GraveyardKeeperCoop.Patches.SaveSlotsMenuPatches
                        .PresentDamagedSlot(slotObj);

                deleteButtonObject = FindDeleteButton(slotObj);
                if (deleteButtonObject != null)
                {
                    deleteButtonObject.SetActive(slotData != null && !readOnlyMirrorMode && !isDamaged);
                    if (slotData != null && !readOnlyMirrorMode && !isDamaged)
                        ConfigureDeleteButton(deleteButtonObject, slotData);
                }
            }
            
            // Add click handler
            AddClickHandler(slotObj, slotData, deleteButtonObject, selectionFrame);
            AddControllerHandler(slotObj, slotData, selectionFrame);
            
            slotItems.Add(slotObj);
        }

        private void AddControllerHandler(GameObject slotObj, SaveSlotData slotData, UIWidget selectionFrame)
        {
            foreach (var childItem in slotObj.GetComponentsInChildren<GamepadNavigationItem>(true))
            {
                if (childItem.gameObject != slotObj)
                    Object.DestroyImmediate(childItem);
            }

            var navigationItem = slotObj.GetComponent<GamepadNavigationItem>() ??
                                 slotObj.AddComponent<GamepadNavigationItem>();
            navigationItem.active = true;
            navigationItem.focus_frame = selectionFrame != null ? selectionFrame.gameObject : null;
            navigationItem.SetCallbacks(
                null,
                UpdateSlotHighlights,
                () => OnUserSlotClicked(slotData));
        }

        /// <summary>
        /// Client-only variant: render a host-mirrored save slot. No click handler,
        /// no delete button, no "New Game" entry, and if this slot matches the host's
        /// current selection we keep the gamepad_frame highlight visible.
        /// </summary>
        private void CreateMirrorSlotItem(HostSaveEntryWire entry, bool isHostSelected)
        {
            if (slotTemplate == null) return;

            GameObject slotObj = Object.Instantiate(slotTemplate, slotsContainer.transform);
            slotObj.name = $"MirroredSaveSlot_{entry.Filename}";
            slotObj.layer = 13;
            slotObj.transform.localScale = Vector3.one;
            Vector3 slotPosition = slotObj.transform.localPosition;
            slotPosition.x = 0f;
            slotObj.transform.localPosition = slotPosition;
            slotObj.SetActive(true);

            var saveSlotGUI = slotObj.GetComponent<SaveSlotGUI>();
            bool isDamaged = string.Equals(entry.RealTime,
                GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .DamagedSlotDisplayText,
                System.StringComparison.Ordinal);
            if (saveSlotGUI != null)
            {
                if (string.IsNullOrEmpty(entry.Filename))
                {
                    saveSlotGUI.Show(null);
                }
                else
                {
                    // Build a throwaway SaveSlotData purely to drive SaveSlotGUI.Show() labels.
                    // We leave linked_save blank so nothing tries to load it.
                    var fakeSlot = new SaveSlotData
                    {
                        filename_no_extension = entry.Filename,
                        real_time = entry.RealTime ?? "",
                        stats = entry.Stats ?? "",
                        game_time = entry.GameTime,
                        version = entry.Version,
                    };
                    saveSlotGUI.Show(fakeSlot);
                }
                if (isDamaged)
                    GraveyardKeeperCoop.Patches.SaveSlotsMenuPatches
                        .PresentDamagedSlot(slotObj);

                // Show the highlight frame only on the host's currently-selected slot.
                if (saveSlotGUI.gamepad_frame != null)
                {
                    BindSelectionFrameToRow(
                        slotObj,
                        saveSlotGUI.gamepad_frame,
                        saveSlotGUI.back);
                    saveSlotGUI.gamepad_frame.gameObject.SetActive(isHostSelected);
                }

                // Kill the GUI component so it cannot auto-load.
                Object.Destroy(saveSlotGUI);

                // No delete button in mirror view.
                var deleteButton = slotObj.transform.Find("delete_button");
                if (deleteButton != null) deleteButton.gameObject.SetActive(false);

                // Strip all UIButtons so there is zero interactive behavior.
                foreach (var btn in slotObj.GetComponentsInChildren<UIButton>(true))
                {
                    Object.Destroy(btn);
                }

                // Also strip any BoxCollider so it can't absorb mouse events.
                foreach (var box in slotObj.GetComponentsInChildren<BoxCollider>(true))
                {
                    Object.Destroy(box);
                }
            }
            else
            {
                // Fallback - manually fill labels if SaveSlotGUI isn't present.
                UpdateMirrorSlotLabels(slotObj, entry);
                if (isDamaged)
                    GraveyardKeeperCoop.Patches.SaveSlotsMenuPatches
                        .PresentDamagedSlot(slotObj);
            }

            // Mirrored client slots display the host's choice and are deliberately
            // not controller-selectable on the client.
            foreach (var navigationItem in slotObj.GetComponentsInChildren<GamepadNavigationItem>(true))
            {
                Object.DestroyImmediate(navigationItem);
            }

            // Intentionally NOT calling AddClickHandler - mirror view is read-only.
            slotItems.Add(slotObj);
        }

        private static void BindSelectionFrameToRow(
            GameObject slotObj,
            UIWidget selectionFrame,
            UIWidget rowBackground)
        {
            if (slotObj == null || selectionFrame == null || rowBackground == null)
                return;

            // The cloned native frame can retain anchors from the single-player
            // menu. Those anchors are evaluated against the old menu geometry and
            // visibly offset the highlight after the lobby panel is scaled.
            if (selectionFrame.leftAnchor != null) selectionFrame.leftAnchor.target = null;
            if (selectionFrame.rightAnchor != null) selectionFrame.rightAnchor.target = null;
            if (selectionFrame.topAnchor != null) selectionFrame.topAnchor.target = null;
            if (selectionFrame.bottomAnchor != null) selectionFrame.bottomAnchor.target = null;

            var geometryDriver = slotObj.GetComponent<ControllerFocusFrameDriver>() ??
                                 slotObj.AddComponent<ControllerFocusFrameDriver>();
            // The native selection sprite includes transparent edge pixels. Match
            // the padding used by the other controller focus frames so its visible
            // border surrounds the complete save-row background.
            geometryDriver.Initialize(
                selectionFrame,
                0,
                0,
                rowBackground,
                SelectionFrameHorizontalPadding,
                SelectionFrameVerticalPadding);
        }

        private void UpdateMirrorSlotLabels(GameObject slotObj, HostSaveEntryWire entry)
        {
            foreach (var label in slotObj.GetComponentsInChildren<UILabel>(true))
            {
                if (label.name == "slot_name" || label.name.Contains("name"))
                {
                    label.text = "";
                }
                else if (label.name == "txt_realtime" || label.name.Contains("realtime"))
                {
                    label.text = entry.RealTime ?? "";
                }
                else if (label.name == "txt_stats" || label.name.Contains("stats"))
                {
                    label.text = entry.Stats ?? "";
                }
                else if (label.name == "txt_descr" || label.name.Contains("descr"))
                {
                    float gameTime = Mathf.Max(0f, entry.GameTime - 1.5f);
                    label.text = $"[c][F0A33E]Play time: {gameTime:0.0} hours[-][/c]";
                }
            }
        }
        
        private void AddClickHandler(
            GameObject slotObj,
            SaveSlotData slotData,
            GameObject deleteButton,
            UIWidget selectionFrame)
        {
            // Add a component to handle clicks
            var clickHandler = slotObj.AddComponent<SaveSlotClickHandler>();
            clickHandler.Initialize(slotData, () => OnUserSlotClicked(slotData), deleteButton, selectionFrame);
        }

        private static GameObject FindDeleteButton(GameObject slotObj)
        {
            if (slotObj == null)
                return null;

            foreach (var child in slotObj.GetComponentsInChildren<Transform>(true))
            {
                if (child != null &&
                    string.Equals(child.name, "delete_button", System.StringComparison.OrdinalIgnoreCase))
                {
                    return child.gameObject;
                }
            }

            return null;
        }

        private void ConfigureDeleteButton(GameObject deleteButton, SaveSlotData slotData)
        {
            if (deleteButton == null || slotData == null)
                return;

            // Remove callbacks targeting the SaveSlotGUI component that this panel replaces.
            var eventTargets = new HashSet<GameObject> { deleteButton };
            foreach (var button in deleteButton.GetComponentsInChildren<UIButton>(true))
            {
                button.onClick.Clear();
                button.isEnabled = true;
                eventTargets.Add(button.gameObject);
            }
            foreach (var trigger in deleteButton.GetComponentsInChildren<UIEventTrigger>(true))
            {
                trigger.onClick.Clear();
                eventTargets.Add(trigger.gameObject);
            }
            foreach (var collider in deleteButton.GetComponentsInChildren<BoxCollider>(true))
                eventTargets.Add(collider.gameObject);
            foreach (var collider in deleteButton.GetComponentsInChildren<BoxCollider2D>(true))
                eventTargets.Add(collider.gameObject);
            foreach (var message in deleteButton.GetComponentsInChildren<UIButtonMessage>(true))
                Object.Destroy(message);
            foreach (var forwarder in deleteButton.GetComponentsInChildren<UIForwardEvents>(true))
                forwarder.onClick = false;

            foreach (GameObject eventTarget in eventTargets)
            {
                UIEventListener listener = UIEventListener.Get(eventTarget);
                listener.onClick = go => RequestDeleteSlot(slotData);
            }
        }

        private void RequestDeleteSlot(SaveSlotData slotData)
        {
            if (readOnlyMirrorMode || slotData == null || deleteInProgress || deleteConfirmationOpen)
                return;
            if (!GraveyardKeeperCoop.Patches.MainMenuPatches.IsMultiplayerSave(slotData))
            {
                CoopMod.Logger.LogWarning("[SaveSelectorPanel] Refused deletion of a non-co-op save");
                return;
            }
            if (RefuseDeletionOfSaveInUse(slotData, "request"))
                return;

            var dialog = GUIElements.me?.dialog;
            if (dialog == null)
            {
                CoopMod.Logger.LogError("[SaveSelectorPanel] Cannot confirm save deletion because the dialog UI is unavailable");
                return;
            }

            SaveSlotDeletionConfirmationContext captured = CaptureDeleteConfirmationContext(slotData);
            if (captured == null || !captured.CanConfirm)
            {
                CoopMod.Logger.LogWarning("[SaveSelectorPanel] Cannot confirm deletion because the save or UI lifetime is unavailable");
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] This save could not be identified, so it was not deleted.");
                return;
            }
            var confirmation = new SaveSlotDeletionConfirmation(captured);

            deleteConfirmationOpen = true;
            System.Action clearConfirmation = () => deleteConfirmationOpen = false;
            System.Action reportStaleConfirmation = () =>
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveSelectorPanel] Refused stale delete confirmation for '{slotData.filename_no_extension}'");
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] The save or lobby changed while deletion was being confirmed. Please try again.");
            };
            SaveSlotDeletionConfirmationCallbacks callbacks = confirmation.CreateDialogCallbacks(
                () => CaptureDeleteConfirmationContext(slotData),
                () => DeleteSlot(slotData), clearConfirmation, reportStaleConfirmation);
            try
            {
                dialog.OpenYesNo(
                    GJL.L("delete_slot"),
                    new GJCommons.VoidDelegate(callbacks.Yes),
                    new GJCommons.VoidDelegate(callbacks.No),
                    new GJCommons.VoidDelegate(callbacks.Hide));
            }
            catch (System.Exception ex)
            {
                deleteConfirmationOpen = false;
                confirmation.Invalidate();
                CoopMod.Logger.LogError($"[SaveSelectorPanel] Failed to open delete confirmation: {ex}");
            }
        }

        private SaveSlotDeletionConfirmationContext CaptureDeleteConfirmationContext(
            SaveSlotData slotData)
        {
            GUIElements gui = GUIElements.me;
            MainGame game = MainGame.me;
            return new SaveSlotDeletionConfirmationContext(this,
                deleteConfirmationLifetime, gameObject, slotData, slotData?.linked_save,
                slotData?.filename_no_extension, selectedSlot, hasSelection,
                LobbyGUI.Instance, gui, gui?.dialog, gui?.saves, game,
                game?.world_root, game?.save, game?.save_slot, MainGame.game_started);
        }

        /// <summary>
        /// True, after telling the host in chat and once in the log, when the
        /// slot is in use and must not be deleted. Called when the confirmation
        /// is requested and again right before the native delete.
        /// </summary>
        private static bool RefuseDeletionOfSaveInUse(SaveSlotData slotData, string stage)
        {
            string filename = slotData?.filename_no_extension;
            SaveSlotDeletionDecision decision = SaveSlotDeletionPolicy.Decide(filename,
                LobbyGUI.IsSaveSlotHeldByHostStart(filename),
                GraveyardKeeperCoop.Multiplayer.CampaignNewcomerHostEnrollment.IsActive,
                MainGame.game_started,
                MainGame.me?.save_slot?.filename_no_extension);
            if (decision == SaveSlotDeletionDecision.Allowed)
                return false;

            CoopMod.Logger.LogWarning(
                $"[SaveSelectorPanel] Refused deletion of '{filename}' at {stage}: {decision}");
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                SaveSlotDeletionPolicy.RefusalMessage(decision));
            return true;
        }

        private void DeleteSlot(SaveSlotData slotData)
        {
            if (readOnlyMirrorMode || slotData == null || deleteInProgress)
                return;
            if (!GraveyardKeeperCoop.Patches.MainMenuPatches.IsMultiplayerSave(slotData))
            {
                CoopMod.Logger.LogWarning("[SaveSelectorPanel] Save no longer qualifies as co-op; deletion cancelled");
                return;
            }
            // The rows match the save folder: after the delete only this row goes.
            // Read before the last ask, so nothing runs between it and the delete.
            bool rowsMatchFolder = slotItems.Count > 0 && !SaveListChangedSinceLoad();
            // A start or an enrollment can begin while the confirmation is open.
            if (RefuseDeletionOfSaveInUse(slotData, "delete"))
                return;

            deleteInProgress = true;
            string filename = slotData.filename_no_extension ?? string.Empty;

            try
            {
                PlatformSpecific.DeleteSlot(slotData, () =>
                {
                    try
                    {
                        GraveyardKeeperCoop.Multiplayer.MultiplayerSavePositions.DeleteSidecar(filename);
                        GraveyardKeeperCoop.Multiplayer.PlayerIdentificationColorSync
                            .DeleteCampaignRecord(filename);
                        GraveyardKeeperCoop.Patches.CoopSaveKinds.ForgetDeleted(filename);

                        bool deletedSelectedSlot =
                            hasSelection && selectedSlot != null &&
                            string.Equals(
                                selectedSlot.filename_no_extension,
                                filename,
                                System.StringComparison.Ordinal);
                        if (deletedSelectedSlot)
                            OnUserSlotClicked(null);

                        CoopMod.Logger.LogInfo($"[SaveSelectorPanel] Deleted multiplayer save '{filename}'");
                        if (!rowsMatchFolder || !TryRemoveDeletedSlotRow(filename))
                            LoadSaveSlots();
                        HostSaveListSync.HostBroadcastCurrentList();
                    }
                    finally
                    {
                        deleteInProgress = false;
                    }
                });
            }
            catch (System.Exception ex)
            {
                deleteInProgress = false;
                CoopMod.Logger.LogError($"[SaveSelectorPanel] Failed to delete multiplayer save '{filename}': {ex}");
            }
        }
        
        private void UpdateSlotLabels(GameObject slotObj, SaveSlotData slotData)
        {
            // Fallback label update if SaveSlotGUI isn't working
            var labels = slotObj.GetComponentsInChildren<UILabel>(true);
            
            foreach (var label in labels)
            {
                if (label.name == "slot_name" || label.name.Contains("name"))
                {
                    label.text = slotData == null ? "NEW GAME" : "";
                }
                else if (label.name == "txt_realtime" || label.name.Contains("realtime"))
                {
                    label.text = slotData != null ? slotData.real_time : "";
                }
                else if (label.name == "txt_stats" || label.name.Contains("stats"))
                {
                    label.text = slotData != null ? slotData.stats : "";
                }
                else if (label.name == "txt_descr" || label.name.Contains("descr"))
                {
                    if (slotData != null)
                    {
                        float gameTime = Mathf.Max(0f, slotData.game_time - 1.5f);
                        label.text = $"[c][F0A33E]Play time: {gameTime:0.0} hours[-][/c]";
                    }
                    else
                    {
                        label.text = "";
                    }
                }
            }
        }
        
        private void OnSlotClicked(SaveSlotData slotData)
        {
            if (slotData != null &&
                GraveyardKeeperCoop.Multiplayer.Persistence
                    .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slotData.filename_no_extension) &&
                GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .IsDamagedSlot(slotData))
            {
                CoopMod.Logger.LogWarning(
                    "[SaveSelectorPanel] Refused selection of a half-deleted indexed save");
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] This save is damaged and unavailable. Select a healthy save.");
                return;
            }
            selectedSlot = slotData;
            hasSelection = true;
            UpdateSlotHighlights();

            // Notify listeners
            OnSlotSelected?.Invoke(slotData);

            string slotName = slotData != null ? slotData.real_time : "New Game";
            CoopMod.Logger.LogInfo($"Save slot selected: {slotName}");
        }

        private void OnUserSlotClicked(SaveSlotData slotData)
        {
            if (Volatile.Read(ref managedSelectionDepth) == 0)
                Interlocked.Increment(ref userSelectionRevision);
            OnSlotClicked(slotData);
        }

        private void UpdateSlotHighlights()
        {
            // Highlight selected slot using gamepad_frame (like the original game does)
            foreach (var slotObj in slotItems)
            {
                var clickHandler = slotObj.GetComponent<SaveSlotClickHandler>();
                if (clickHandler == null) continue;
                
                bool isSelected = hasSelection && clickHandler.SlotData == selectedSlot;
                clickHandler.SetSelected(isSelected);
            }
        }
        
        public SaveSlotData GetSelectedSlot()
        {
            return selectedSlot;
        }

        /// <summary>
        /// A new host lobby starts with no selected save. The rows are reused
        /// when the save list is unchanged, so the old highlight must be
        /// cleared explicitly instead of relying on a rebuild.
        /// </summary>
        internal void ClearSelection()
        {
            selectedSlot = null;
            hasSelection = false;
            UpdateSlotHighlights();
            LogRowLayout("lobby opened");
        }

        public bool HasSelection()
        {
            return hasSelection;
        }

        public GamepadNavigationItem[] GetControllerNavigationItems()
        {
            var result = new List<GamepadNavigationItem>();
            foreach (var slot in slotItems)
            {
                if (slot == null)
                    continue;
                var item = slot.GetComponent<GamepadNavigationItem>();
                if (item != null)
                    result.Add(item);
            }
            return result.ToArray();
        }

        public void ApplyLayout(Vector3 localPosition, Vector3 localScale)
        {
            transform.localPosition = localPosition;
            transform.localScale = localScale;

            if (dialogFrame != null)
            {
                dialogFrame.transform.localPosition = Vector3.zero;
                dialogFrame.transform.localScale = Vector3.one;
            }
        }
        
        public void SetActive(bool active)
        {
            if (dialogFrame != null)
            {
                dialogFrame.SetActive(active);
            }
            else
            {
                gameObject.SetActive(active);
            }
            
            // Refresh save slots when becoming active only when the list
            // changed; client mirror data is rebuilt from the in-memory host
            // list and stays cheap.
            if (active && (readOnlyMirrorMode || SaveListChangedSinceLoad()))
            {
                RefreshSaveSlots();
            }
            if (active)
                LogRowLayout("shown");
        }

        /// <summary>
        /// One line per row and per active widget in it: size, place, pivot and anchor targets. The rows are
        /// reused across lobby openings, and a host saw the New Game row drawn narrower and further left than
        /// the save rows; this records which part of the row moved. Diagnostic only, it changes nothing.
        /// </summary>
        private void LogRowLayout(string when)
        {
            try
            {
                var text = new System.Text.StringBuilder();
                text.Append("[SaveSelectorPanel] Row layout (").Append(when).Append("): ").Append(slotItems.Count).Append(" rows");
                // Every object in the row table, ours or not: a leftover row from the cloned native menu would
                // show here as a name that is not one of the rows below.
                if (slotsContainer != null)
                {
                    text.Append("; table children:");
                    foreach (Transform child in slotsContainer.transform)
                        if (child != null)
                            text.Append(" ").Append(child.name).Append(child.gameObject.activeInHierarchy ? "" : "(hidden)")
                                .Append("@").Append(child.localPosition);
                }
                foreach (GameObject row in slotItems)
                {
                    if (row == null) continue;
                    Transform rowTransform = row.transform;
                    text.Append("\n  ").Append(row.name).Append(" active=").Append(row.activeInHierarchy)
                        .Append(" pos=").Append(rowTransform.localPosition).Append(" scale=").Append(rowTransform.localScale);
                    foreach (UIWidget widget in row.GetComponentsInChildren<UIWidget>(false))
                    {
                        if (widget == null) continue;
                        text.Append("\n    ").Append(WidgetPath(widget.transform, rowTransform))
                            .Append(" ").Append(widget.width).Append("x").Append(widget.height)
                            .Append(" pos=").Append(widget.transform.localPosition)
                            .Append(" pivot=").Append(widget.pivot);
                        if (widget.isAnchored)
                            text.Append(" anchors=").Append(widget.updateAnchors)
                                .Append(" L=").Append(AnchorName(widget.leftAnchor, rowTransform))
                                .Append(" R=").Append(AnchorName(widget.rightAnchor, rowTransform))
                                .Append(" T=").Append(AnchorName(widget.topAnchor, rowTransform))
                                .Append(" B=").Append(AnchorName(widget.bottomAnchor, rowTransform));
                    }
                }
                CoopMod.Logger.LogInfo(text.ToString());
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning("[SaveSelectorPanel] Row layout log failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Every row is built with the same layout (the row-layout log proves it), but a host saw the New
        /// Game row narrower and further left in a later lobby. Each row now keeps its built layout and puts
        /// it back if anything changes it, logging what moved.
        /// </summary>
        private void GuardRowLayouts()
        {
            foreach (GameObject row in slotItems)
            {
                if (row == null) continue;
                var guard = row.GetComponent<SaveSlotRowLayoutGuard>() ?? row.AddComponent<SaveSlotRowLayoutGuard>();
                guard.Capture();
            }
        }

        internal static string WidgetPath(Transform widget, Transform row)
        {
            if (widget == row) return ".";
            string path = widget.name;
            for (Transform parent = widget.parent; parent != null && parent != row; parent = parent.parent)
                path = parent.name + "/" + path;
            return path;
        }

        private static string AnchorName(UIRect.AnchorPoint anchor, Transform row)
        {
            if (anchor == null || anchor.target == null) return "-";
            Transform target = anchor.target;
            string where = target == row || target.IsChildOf(row) ? "row:" + WidgetPath(target, row) : "outside:" + target.name;
            return where + "(" + anchor.relative.ToString("0.##") + "," + anchor.absolute + ")";
        }
        
        /// <summary>
        /// Refresh the save slots list (reload from disk)
        /// </summary>
        public void RefreshSaveSlots()
        {
            LoadSaveSlots();
        }

        /// <summary>
        /// Selects a typed slot only when the current native file is backed by
        /// its exact healthy materialization receipt. Used after a private
        /// conversion read returns to the normal lobby Ready flow.
        /// </summary>
        internal bool TrySelectCurrentManagedSlotByFilename(
            string basename, out SaveSlotData selected)
        {
            selected = null;
            if (string.IsNullOrEmpty(basename) ||
                !GraveyardKeeperCoop.Multiplayer.Persistence
                    .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(basename))
                return false;

            string folder;
            try
            {
                folder = GraveyardKeeperCoop.Patches.SaveSystemPatches
                    .NormalizeLoadFolder(PlatformSpecific.GetSaveFolder());
            }
            catch (System.Exception) { return false; }
            if (string.IsNullOrEmpty(folder)) return false;

            SaveSlotData target = null;
            foreach (GameObject item in slotItems)
            {
                SaveSlotClickHandler handler = item == null
                    ? null : item.GetComponent<SaveSlotClickHandler>();
                SaveSlotData candidate = handler?.SlotData;
                if (candidate != null && string.Equals(
                        candidate.filename_no_extension, basename,
                        System.StringComparison.Ordinal))
                {
                    target = candidate;
                    break;
                }
            }
            if (target == null ||
                GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .IsDamagedSlot(target) ||
                !GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .TryGetCurrentReceipt(target, folder,
                        out GraveyardKeeperCoop.Multiplayer.Persistence
                            .CheckpointNativeMaterializationReadReceipt receipt) ||
                receipt == null || !receipt.IsCurrent() ||
                !string.Equals(receipt.Basename, basename,
                    System.StringComparison.Ordinal))
                return false;

            Interlocked.Increment(ref managedSelectionDepth);
            try { OnSlotClicked(target); }
            finally { Interlocked.Decrement(ref managedSelectionDepth); }
            if (!ReferenceEquals(GetSelectedSlot(), target)) return false;
            selected = target;
            return true;
        }
    }
    
    /// <summary>
    /// Click handler for save slot items
    /// </summary>
    public class SaveSlotClickHandler : MonoBehaviour
    {
        private SaveSlotData slotData;
        private System.Action onClicked;
        private UIWidget backgroundWidget;
        private UIWidget selectionFrame;
        private UIWidget[] deleteWidgets;
        private Camera uiCamera;
        
        public SaveSlotData SlotData => slotData;
        
        public void Initialize(
            SaveSlotData data,
            System.Action clickCallback,
            GameObject deleteButton = null,
            UIWidget exactSelectionFrame = null)
        {
            slotData = data;
            onClicked = clickCallback;
            selectionFrame = exactSelectionFrame;
            
            // Find background widget for bounds detection
            backgroundWidget = GetComponentInChildren<UIWidget>();
            deleteWidgets = deleteButton != null
                ? deleteButton.GetComponentsInChildren<UIWidget>(true)
                : new UIWidget[0];
            
            // Find UI camera
            uiCamera = NGUITools.FindCameraForLayer(gameObject.layer);
            
            CoopMod.Logger.LogInfo($"SaveSlotClickHandler initialized: {(data != null ? data.real_time : "New Game")}");
        }

        public void SetSelected(bool selected)
        {
            if (selectionFrame != null)
                selectionFrame.gameObject.SetActive(selected);
        }
        
        private void Update()
        {
            // Hidden under the loading screen during a party reload: the
            // chosen save must not change under it.
            if (GraveyardKeeperCoop.Network.PartyReload.VeilsLobby)
                return;
            // Check for mouse clicks
            if (Input.GetMouseButtonDown(0) && uiCamera != null && backgroundWidget != null)
            {
                Vector3 mousePos = Input.mousePosition;

                // The delete X owns its click and must not also select the slot below it.
                for (int i = 0; i < deleteWidgets.Length; i++)
                {
                    if (deleteWidgets[i] != null && IsWithinWidget(deleteWidgets[i], mousePos))
                        return;
                }
                
                if (IsWithinWidget(backgroundWidget, mousePos))
                {
                    CoopMod.Logger.LogInfo($"SaveSlot clicked: {(slotData != null ? slotData.real_time : "New Game")}");
                    onClicked?.Invoke();
                }
            }
        }

        private bool IsWithinWidget(UIWidget widget, Vector3 screenPosition)
        {
            if (widget == null || uiCamera == null)
                return false;

            Vector3[] worldCorners = widget.worldCorners;
            Vector2 min = uiCamera.WorldToScreenPoint(worldCorners[0]);
            Vector2 max = uiCamera.WorldToScreenPoint(worldCorners[2]);

            float minX = Mathf.Min(min.x, max.x);
            float maxX = Mathf.Max(min.x, max.x);
            float minY = Mathf.Min(min.y, max.y);
            float maxY = Mathf.Max(min.y, max.y);

            return screenPosition.x >= minX && screenPosition.x <= maxX &&
                   screenPosition.y >= minY && screenPosition.y <= maxY;
        }
    }

    /// <summary>
    /// Keeps one lobby save row at the layout it was built with. The table owns the row's height position
    /// (it moves rows when one is deleted), so only the row's sideways position, scale and size, and its
    /// widgets' own positions and sizes are kept. Widgets that were hidden when the row was built (the
    /// selection frame, sized every frame by its driver) are left alone.
    /// </summary>
    internal sealed class SaveSlotRowLayoutGuard : MonoBehaviour
    {
        private const float CheckSeconds = 0.25f;
        private const int MaxReports = 5;

        private UIWidget root;
        private float rootX;
        private Vector3 rootScale;
        private int rootWidth, rootHeight;
        private UIWidget[] widgets = new UIWidget[0];
        private Vector3[] positions = new Vector3[0];
        private int[] widths = new int[0], heights = new int[0];
        private float nextCheckAt;
        private int reports;

        internal void Capture()
        {
            root = GetComponent<UIWidget>();
            rootX = transform.localPosition.x;
            rootScale = transform.localScale;
            rootWidth = root != null ? root.width : 0;
            rootHeight = root != null ? root.height : 0;
            var list = new List<UIWidget>();
            foreach (UIWidget widget in GetComponentsInChildren<UIWidget>(false))
                if (widget != null && widget != root) list.Add(widget);
            widgets = list.ToArray();
            positions = new Vector3[widgets.Length];
            widths = new int[widgets.Length];
            heights = new int[widgets.Length];
            for (int i = 0; i < widgets.Length; i++)
            {
                positions[i] = widgets[i].transform.localPosition;
                widths[i] = widgets[i].width;
                heights[i] = widgets[i].height;
            }
            nextCheckAt = 0f;
        }

        private void LateUpdate()
        {
            float now = Time.unscaledTime;
            if (now < nextCheckAt) return;
            nextCheckAt = now + CheckSeconds;
            System.Text.StringBuilder moved = null;
            Vector3 rowPosition = transform.localPosition;
            // Sub-pixel float noise from the table is not a move.
            if (Mathf.Abs(rowPosition.x - rootX) > 0.5f || transform.localScale != rootScale)
            {
                Note(ref moved, ". pos.x=" + rowPosition.x + " scale=" + transform.localScale +
                    " (built " + rootX + ", " + rootScale + ")");
                rowPosition.x = rootX;
                transform.localPosition = rowPosition;
                transform.localScale = rootScale;
            }
            if (root != null && (root.width != rootWidth || root.height != rootHeight))
            {
                Note(ref moved, ". " + root.width + "x" + root.height + " (built " + rootWidth + "x" + rootHeight + ")");
                root.width = rootWidth;
                root.height = rootHeight;
            }
            for (int i = 0; i < widgets.Length; i++)
            {
                UIWidget widget = widgets[i];
                if (widget == null) continue;
                Transform widgetTransform = widget.transform;
                // A label sizes itself to its text; only its place is kept.
                bool keepSize = !(widget is UILabel);
                if (widgetTransform.localPosition == positions[i] &&
                    (!keepSize || (widget.width == widths[i] && widget.height == heights[i]))) continue;
                Note(ref moved, SaveSelectorPanel.WidgetPath(widgetTransform, transform) + " " + widget.width + "x" +
                    widget.height + " pos=" + widgetTransform.localPosition + " (built " + widths[i] + "x" +
                    heights[i] + " pos=" + positions[i] + ")");
                widgetTransform.localPosition = positions[i];
                if (!keepSize) continue;
                widget.width = widths[i];
                widget.height = heights[i];
            }
            if (moved != null && reports < MaxReports)
            {
                reports++;
                CoopMod.Logger.LogInfo("[SaveSelectorPanel] Row " + name + " layout changed and was put back: " + moved);
            }
        }

        private static void Note(ref System.Text.StringBuilder moved, string part)
        {
            if (moved == null) moved = new System.Text.StringBuilder();
            else moved.Append("; ");
            moved.Append(part);
        }
    }
}
