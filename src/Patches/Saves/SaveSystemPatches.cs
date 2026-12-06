using HarmonyLib;
using Steamworks;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches save system to handle multiplayer scenarios.
    /// Policy: in online co-op, BOTH players can save their own character/campaign
    /// materialization, but nobody may replace the running campaign with a different
    /// save. The synchronized reload generation/acknowledgement transaction is not yet
    /// implemented, so allowing either role to load would admit queued packets from the
    /// previous world into the replacement world. Loading remains available after the
    /// online session is ended.
    /// </summary>
    [HarmonyPatch]
    public static class SaveSystemPatches
    {
        private static ulong activeCampaignLobbyId;

        private sealed class LocalLoadSelection
        {
            public SaveSlotData Slot;
            public string Filename;
            public string NativeFolder;
            public LocalHostNativeReadClaim HostStartClaim;
            public CheckpointNativeMaterializationReadReceipt NativeReadReceipt;
            public bool IsManagedManualSave;
            public bool IsNewGame;
            public bool IsCancelled;
            public bool IsInGameLoad;
        }

        // Captures the exact menu selection and host-start arm before a
        // callback-capable native admission probe. An older selection dispatch
        // may only consume or cancel the identities it saw on entry.
        private sealed class LocalLoadSelectionIntent
        {
            internal object Reservation;
            internal bool HadReservation;
            internal LocalHostNativeReadClaim HostStartClaim;
            internal bool HadHostStartClaim;
            internal LocalLoadSelection Selection;
            internal bool HadSelection;
        }

        private sealed class LocalHostStartRoots
        {
            internal readonly LobbyGUI LobbyGui;
            internal readonly SaveSlotsMenuGUI Menu;
            internal readonly SaveSlotData Slot;
            internal readonly string Filename;
            internal readonly string SlotName;
            internal readonly bool IsBinary;
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly object Reservation;
            internal readonly SteamLobbyManager Lobby;
            internal readonly SteamP2PManager Transport;
            internal readonly GameLoadSync LoadSync;
            internal readonly OnlineCoopManager Online;
            internal readonly MainGame Game;
            internal readonly LocalHostLoadingUiRoots LoadingUiRoots;
            internal readonly object WorldRoot;
            internal readonly GameSave Save;
            internal readonly SaveSlotData GameSaveSlot;
            internal readonly GameSave LinkedSave;
            internal readonly ulong LobbyId;
            internal readonly bool HasSession;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly WorldEntryLoadAttempt ActiveAttempt;

            internal LocalHostStartRoots(LobbyGUI lobbyGui, SaveSlotsMenuGUI menu,
                SaveSlotData slot, WorldEntryLoadAttempt attempt, object reservation)
            {
                LobbyGui = lobbyGui;
                Menu = menu;
                Slot = slot;
                Filename = slot?.filename_no_extension;
                SlotName = slot?.real_time;
                IsBinary = slot != null && slot.IsBinaryFormat();
                Attempt = attempt;
                Reservation = reservation;
                Lobby = SteamLobbyManager.Instance;
                Transport = SteamP2PManager.Instance;
                LoadSync = GameLoadSync.Instance;
                Online = OnlineCoopManager.Instance;
                Game = MainGame.me;
                LoadingUiRoots = new LocalHostLoadingUiRoots(menu);
                WorldRoot = Game?.world_root;
                Save = Game?.save;
                GameSaveSlot = Game?.save_slot;
                LinkedSave = slot?.linked_save;
                LobbyId = Lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                ActiveAttempt = Transport?.ActiveWorldEntryAttempt;
                ActorOperationSessionBinding session = null;
                HasSession = LobbyId != 0UL &&
                    ActorOperationSession.TryGetLobbyBinding(LobbyId, out session);
                Session = HasSession ? session : null;
            }

            internal bool IsCurrent()
            {
                if (!IsCurrentLocalHostStartReservation(Menu, Reservation) ||
                    !ReferenceEquals(LobbyGUI.Instance, LobbyGui) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(GameLoadSync.Instance, LoadSync) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !LoadingUiRoots.IsCurrent() ||
                    !ReferenceEquals(MainGame.me, Game) || MainGame.game_started ||
                    !ReferenceEquals(Game?.world_root, WorldRoot) ||
                    !ReferenceEquals(Game?.save, Save) ||
                    !ReferenceEquals(Game?.save_slot, GameSaveSlot) ||
                    !ReferenceEquals(Slot?.linked_save, LinkedSave) ||
                    !string.Equals(Slot?.filename_no_extension, Filename,
                        StringComparison.Ordinal) ||
                    !string.Equals(Slot?.real_time, SlotName, StringComparison.Ordinal) ||
                    (Slot != null && Slot.IsBinaryFormat() != IsBinary) ||
                    Lobby?.IsInLobby != true || !Lobby.IsHost ||
                    Lobby.CurrentLobbyID.m_SteamID != LobbyId || Transport == null ||
                    !ReferenceEquals(Transport.WorldEntryAdmissionSession, Session))
                    return false;

                if (HasSession)
                {
                    if (!ActorOperationSession.TryGetLocalBinding(LobbyId,
                            Session.LocalActorSteamId,
                            out ActorOperationSessionBinding current) ||
                        !ReferenceEquals(current, Session))
                        return false;
                }
                else if (ActorOperationSession.TryGetLobbyBinding(LobbyId, out _))
                {
                    return false;
                }

                if (Attempt != null)
                    return ReferenceEquals(Transport.ActiveWorldEntryAttempt, Attempt) &&
                        Session != null && Attempt.MatchesSession(Session);
                return ReferenceEquals(Transport.ActiveWorldEntryAttempt, ActiveAttempt);
            }
        }

        internal enum LocalHostStartDisposition
        {
            Armed,
            RefusedCurrent,
            Superseded
        }

        // The native menu hides itself before its delayed OnLoadSlot call. A
        // weak-key table keeps one bounded selection per menu without retaining
        // destroyed Unity menu instances.
        private static readonly ConditionalWeakTable<SaveSlotsMenuGUI, LocalLoadSelection>
            localLoadSelections = new ConditionalWeakTable<SaveSlotsMenuGUI, LocalLoadSelection>();
        private static readonly ConditionalWeakTable<SaveSlotsMenuGUI, LocalHostNativeReadClaim>
            localHostStartClaims = new ConditionalWeakTable<SaveSlotsMenuGUI, LocalHostNativeReadClaim>();
        private static readonly ConditionalWeakTable<SaveSlotsMenuGUI, object>
            localHostStartReservations = new ConditionalWeakTable<SaveSlotsMenuGUI, object>();

        private sealed class SaveWriteState
        {
            public string DataPath;
            public bool Existed;
            public System.DateTime LastWriteUtc;
        }

        /// <summary>
        /// Guard the vanilla load boundary. The earlier slot-selection guard normally
        /// rejects unpublished manual saves before LoadingGUI opens; this prefix
        /// rechecks the selected slot immediately before the native load is entered.
        /// </summary>
        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnLoadSlot")]
        [HarmonyPriority(Priority.High)]
        [HarmonyPrefix]
        public static bool OnLoadSlot_Prefix(SaveSlotsMenuGUI __instance, SaveSlotData slot,
            out IDisposable __state)
        {
            __state = null;
            ReceivedSaveLoadCallbackBinding receivedLoad =
                ReceivedSaveLoadCallbackBinding.CurrentCallback;
            if (receivedLoad != null)
            {
                if (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot?.filename_no_extension))
                {
                    if (!receivedLoad.IsReceivedTypedMaterializationBinding)
                    {
                        receivedLoad.FailIfCurrent(
                            "Indexed native checkpoints require the exact received materialization binding.");
                        return false;
                    }
                }
                string nativeFolder;
                try { nativeFolder = NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder()); }
                catch (Exception ex)
                {
                    receivedLoad.FailIfCurrent(
                        "The native save folder could not be checked: " + ex.Message);
                    return false;
                }

                if (!receivedLoad.TryAuthorizeNativeLoad(
                        __instance, slot, slot?.filename_no_extension, nativeFolder))
                    return false;

                if (!CampaignSaveManifestPatches.BeginLoad_Prefix())
                {
                    receivedLoad.FailIfCurrent(
                        "The received campaign could not begin loading.");
                    return false;
                }
                if (TryBlockOnlineCampaignReplacement(
                        "SaveSlotsMenuGUI.OnLoadSlot"))
                {
                    receivedLoad.FailIfCurrent(
                        "The running online campaign cannot be replaced by this load.");
                    return false;
                }

                // The campaign and online-session guards above can consult or
                // invoke game/UI code. Revalidate the exact received target and
                // attempt immediately before admitting vanilla's native method.
                if (!receivedLoad.TryAuthorizeNativeLoad(
                        __instance, slot, slot?.filename_no_extension, nativeFolder))
                    return false;

                receivedLoad.MarkNativeLoadAdmitted();
                return receivedLoad.NativeLoadAdmitted;
            }

            // Ignore an obsolete callback before any existing guard can display
            // a refusal, unwind a newer loading UI, or change campaign state.
            if (IsObsoleteLocalLoadSelection(__instance, slot))
                return false;

            if (!CampaignSaveManifestPatches.BeginLoad_Prefix())
            {
                if (RetireMatchingLocalLoadSelection(__instance, slot,
                        out bool wasInGameLoad))
                    RestoreLoadMenu(__instance, wasInGameLoad, slot?.filename_no_extension);
                return false;
            }
            bool blocked = TryBlockOnlineCampaignReplacement(
                "SaveSlotsMenuGUI.OnLoadSlot");
            if (blocked)
            {
                AbortBlockedCampaignReplacementUi();
                if (RetireMatchingLocalLoadSelection(__instance, slot,
                        out bool wasInGameLoad))
                    RestoreLoadMenu(__instance, wasInGameLoad, slot?.filename_no_extension);
                return false;
            }

            if (!TryAdmitLocalLoadAtBoundary(
                    __instance, slot, out bool isInGameLoad,
                    out bool isObsolete, out string error))
            {
                if (!isObsolete)
                    ReportLocalLoadRefusal("SaveSlotsMenuGUI.OnLoadSlot", error,
                        __instance, isInGameLoad, slot?.filename_no_extension,
                        loadingStarted: true);
                return false;
            }

            if (isInGameLoad)
                SaveLoadPatches.MarkInGameLoadStarting();

            if (!TryEnterLocalHostStartupLoad(__instance, slot, out __state,
                    out string hostLoadError))
            {
                if (ShouldReportLocalHostStartFailure(__instance, slot))
                    ReportLocalLoadRefusal("SaveSlotsMenuGUI.OnLoadSlot", hostLoadError,
                        __instance, isInGameLoad, slot?.filename_no_extension,
                        loadingStarted: true);
                return false;
            }

            return true;
        }

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnLoadSlot")]
        [HarmonyPostfix]
        private static void OnLoadSlot_Postfix(IDisposable __state) => __state?.Dispose();

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnLoadSlot")]
        [HarmonyFinalizer]
        private static Exception OnLoadSlot_Finalizer(Exception __exception, IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }

        /// <summary>
        /// Guard the only known vanilla CreateNewSave caller without skipping that
        /// asynchronous method's completion callback.
        /// </summary>
        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnNewGame")]
        [HarmonyPrefix]
        public static bool OnNewGame_Prefix(SaveSlotsMenuGUI __instance,
            bool __runOriginal = true)
        {
            if (!__runOriginal)
                return false;
            if (GraveyardKeeperCoop.Multiplayer.NativeCampaignBootstrapCoordinator
                    .IsCurrentOnNewGamePermit(__instance))
            {
                CancelLocalLoadSelection(__instance);
                return true;
            }

            CancelLocalLoadSelection(__instance);
            if (!CampaignSaveManifestPatches.BeginLoad_Prefix())
                return false;
            bool blocked = TryBlockOnlineCampaignReplacement(
                "SaveSlotsMenuGUI.OnNewGame");
            if (blocked)
                AbortBlockedCampaignReplacementUi();
            return !blocked;
        }

        /// <summary>
        /// Latch the running campaign to the current Steam lobby after the first
        /// synchronized world entry. This remains armed even when a one-player host
        /// has no remote avatar and OnlineCoopManager has not enabled its runtime
        /// systems yet.
        /// </summary>
        [HarmonyPatch(typeof(MainGame), "OnGameStartedPlaying")]
        [HarmonyPostfix]
        private static void OnGameStartedPlaying_Postfix()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil)
                return;

            activeCampaignLobbyId = lobbyId.m_SteamID;
            CoopMod.Logger.LogInfo(
                $"[LoadBlock] Armed online campaign boundary for lobby " +
                $"{activeCampaignLobbyId}");
        }

        /// <summary>
        /// Capture the old file timestamp because vanilla catches save I/O failures and
        /// still invokes its completion callback. The postfix must not commit joiner state
        /// against an unchanged stale .dat after a failed write.
        /// </summary>
        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPrefix]
        private static void SaveGameDataToSlot_Prefix(
            SaveSlotData slot,
            out SaveWriteState __state)
        {
            __state = new SaveWriteState();
            OnlineCoopManager coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled || !coop.IsHost ||
                !MainGame.game_started)
            {
                return;
            }

            if (slot == null || string.IsNullOrEmpty(slot.filename_no_extension))
                return;

            try
            {
                __state.DataPath = PlatformSpecific.GetSaveFolder() +
                                   slot.filename_no_extension + ".dat";
                __state.Existed = System.IO.File.Exists(__state.DataPath);
                if (__state.Existed)
                    __state.LastWriteUtc = System.IO.File.GetLastWriteTimeUtc(__state.DataPath);
            }
            catch (System.Exception ex)
            {
                __state.DataPath = null;
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Could not inspect host save before write: {ex.Message}");
            }
        }

        /// <summary>
        /// Publish a legacy post-save revision notice after the .dat write is
        /// observed. A joiner may take a compatibility snapshot on receipt, but
        /// this is not an atomic personal-character checkpoint.
        /// </summary>
        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPostfix]
        private static void SaveGameDataToSlot_Postfix(
            SaveSlotData slot,
            SaveWriteState __state)
        {
            // A native writer refused by checkpoint exclusion never changed a
            // file and must not reach legacy profile/transfer publication.
            if (CheckpointNativeCaptureGate.IsCheckpointLeaseActive)
                return;

            if (!ManualSaveNativeWriteCoordinator.AllowsHostSaveNotifications(
                    slot, out bool trackedOperation))
                return;

            if (trackedOperation)
            {
                bool notifyProfile = false;
                bool transferSucceeded = false;
                try
                {
                    if (__state != null && !string.IsNullOrEmpty(__state.DataPath) &&
                        System.IO.File.Exists(__state.DataPath) &&
                        (!__state.Existed || System.IO.File.GetLastWriteTimeUtc(__state.DataPath) !=
                            __state.LastWriteUtc))
                    {
                        notifyProfile = true;
                        transferSucceeded = true;
                    }
                    else if (__state?.Existed == true && !string.IsNullOrEmpty(__state.DataPath) &&
                             System.IO.File.Exists(__state.DataPath))
                    {
                        CoopMod.Logger.LogWarning(
                            "[JoinerProfile] Host save file did not change; personal profile " +
                            "commit was withheld in case the save write failed");
                    }
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[JoinerProfile] Could not inspect completed host save: {ex.Message}");
                }

                // The ticket consumes this one-use intent only after its outer
                // native writer returns normally and the exact .dat/.info output
                // passes verification. The ordinary native overwrite path below
                // retains its existing postfix timing and failure notices.
                ManualSaveNativeWriteCoordinator.RecordHostSaveNotificationIntent(
                    slot, notifyProfile, transferSucceeded);
                return;
            }

            try
            {
                if (__state == null || string.IsNullOrEmpty(__state.DataPath) ||
                    !System.IO.File.Exists(__state.DataPath))
                {
                    Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                        slot,
                        false);
                    return;
                }

                if (__state.Existed &&
                    System.IO.File.GetLastWriteTimeUtc(__state.DataPath) == __state.LastWriteUtc)
                {
                    CoopMod.Logger.LogWarning(
                        "[JoinerProfile] Host save file did not change; personal profile " +
                        "commit was withheld in case the save write failed");
                    Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                        slot,
                        false);
                    return;
                }

                Multiplayer.JoinerProfileManager.NotifyHostSaveCompleted(slot);
                Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                    slot,
                    true);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Could not verify completed host save: {ex.Message}");
                Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                    slot,
                    false);
            }
        }

        internal static bool PublishTrackedHostSaveNotifications(SaveSlotData slot,
            bool notifyProfile, bool transferSucceeded, out string error)
        {
            error = null;
            if (notifyProfile)
            {
                if (!ManualSaveNativeWriteCoordinator.TryAuthorizeTrackedHostSaveNotification(
                        slot, out error))
                    return false;

                try
                {
                    Multiplayer.JoinerProfileManager.NotifyHostSaveCompleted(slot);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[JoinerProfile] Could not verify completed host save: {ex.Message}");
                    if (!ManualSaveNativeWriteCoordinator.TryAuthorizeTrackedHostSaveNotification(
                            slot, out error))
                        return false;
                    try
                    {
                        Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                            slot, false);
                        return true;
                    }
                    catch (System.Exception transferException)
                    {
                        error = "The transfer failure notice threw: " + transferException.Message;
                        return false;
                    }
                }

                // Profile callbacks can replace the admitted actor/session or
                // alter native output. Recheck both before transfer publication.
                if (!ManualSaveNativeWriteCoordinator.TryAuthorizeTrackedHostSaveNotification(
                        slot, out error))
                    return false;
            }

            if (!ManualSaveNativeWriteCoordinator.TryAuthorizeTrackedHostSaveNotification(
                    slot, out error))
                return false;
            try
            {
                Multiplayer.SaveTransferManager.NotifyHostSaveWriteCompleted(
                    slot, transferSucceeded);
                return true;
            }
            catch (System.Exception ex)
            {
                error = "The host save transfer notice threw: " + ex.Message;
                return false;
            }
        }

        internal static bool TryBlockOnlineCampaignReplacement(string source)
        {
            if (!HasActiveOnlineCampaign() ||
                StateOwnershipPolicy.CanReplaceCampaignWhileOnline())
            {
                return false;
            }

            CoopMod.Logger.LogWarning(
                $"[LoadBlock] {source} blocked while online co-op is active; " +
                "end the session before replacing the campaign");
            TryShowActiveSessionLoadBlockedMessage();
            return true;
        }

        /// <summary>
        /// Checks only canonical managed manual names. Other native slot names,
        /// including legacy and automatic saves, keep their existing load path.
        /// </summary>
        internal static bool TryAdmitManagedManualLoad(SaveSlotData slot,
            out string nativeFolder, out string error)
        {
            nativeFolder = null;
            error = null;
            if (slot == null) return true;
            if (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension))
            {
                error = "Indexed native checkpoints require an admitted local-host " +
                    "startup selection; the ordinary native load path is unavailable.";
                return false;
            }
            if (!ManualSavePublication.IsManagedManualBasename(slot.filename_no_extension))
                return true;

            try
            {
                nativeFolder = PlatformSpecific.GetSaveFolder();
            }
            catch (Exception ex)
            {
                error = "The native save folder could not be checked: " + ex.Message;
                return false;
            }

            if (ManualSavePublication.IsLoadableForNativeLoad(
                    nativeFolder, slot.filename_no_extension))
                return true;

            error = "The managed manual save is not published for loading or its " +
                "matching .dat payload is missing, empty, unreadable, or an unsupported file type.";
            return false;
        }

        /// <summary>
        /// Allows an indexed native checkpoint only when this exact menu already
        /// owns the local-host claim created from its discovery receipt. Direct,
        /// offline and manual-manager loads remain closed to the raw game reader.
        /// </summary>
        internal static bool TryAdmitSelectedSlotForNativeLoad(
            SaveSlotsMenuGUI menu, SaveSlotData slot,
            out string nativeFolder, out string error)
        {
            nativeFolder = null;
            error = null;
            // The selection already reads the managed checkpoint catalog. Take
            // the process load admission here so the startup cleanup cannot be
            // applying under that read; the later native load reuses it.
            if (!CheckpointLoadAdmission.TryBeginLoad(out string cleanupRefusal))
            {
                error = cleanupRefusal;
                return false;
            }
            ReceivedSaveLoadCallbackBinding receivedDispatch =
                ReceivedSaveLoadCallbackBinding.CurrentDispatch;
            if (receivedDispatch?.IsReceivedTypedMaterializationBinding == true)
            {
                if (slot == null || !CheckpointNativeMaterializationStore
                        .MustUseMaterializationIndex(slot.filename_no_extension))
                {
                    error = "The received materialization is not bound to an indexed slot.";
                    return false;
                }
                try { nativeFolder = NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder()); }
                catch (Exception ex)
                {
                    error = "The native save folder could not be checked: " + ex.Message;
                    return false;
                }
                return receivedDispatch.TryAuthorizeReceivedTypedSelection(
                    menu, slot, slot.filename_no_extension, nativeFolder, out error);
            }
            if (slot == null || !CheckpointNativeMaterializationStore
                    .MustUseMaterializationIndex(slot.filename_no_extension))
                return TryAdmitManagedManualLoad(slot, out nativeFolder, out error);

            LocalHostNativeReadClaim claim = GetLocalHostStartClaim(menu);
            if (claim == null || !ReferenceEquals(claim.Slot, slot) ||
                !string.Equals(claim.Filename, slot.filename_no_extension,
                    StringComparison.Ordinal))
            {
                error = "The indexed checkpoint has no matching local-host startup claim.";
                return false;
            }

            try { nativeFolder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception ex)
            {
                error = "The native save folder could not be checked: " + ex.Message;
                return false;
            }

            if (claim.NativeReadReceipt == null)
            {
                error = "The indexed checkpoint receipt or host-start claim is stale.";
                return false;
            }
            // The one-member claim already deferred the receipt's full
            // currentness check to the background native read, which reopens
            // and binds this exact receipt before any byte is used. Reuse that
            // deferral here: the selection only confirms the claim's exact
            // discovered receipt instead of reopening the catalog and store a
            // second time on the click.
            bool receiptCaptured;
            CheckpointNativeMaterializationReadReceipt receipt;
            if (claim.DefersReceiptCurrentness)
            {
                receiptCaptured = CheckpointNativeMaterializationPatches
                    .TryGetDiscoveredReceipt(slot, nativeFolder, out receipt);
            }
            else
            {
                receiptCaptured = CheckpointNativeMaterializationPatches
                    .TryGetCurrentReceipt(slot, nativeFolder, out receipt);
            }
            if (!receiptCaptured ||
                !ReferenceEquals(receipt, claim.NativeReadReceipt) ||
                !claim.IsCurrentBeforeSelection())
            {
                error = "The indexed checkpoint receipt or host-start claim is stale.";
                return false;
            }
            if (!ReferenceEquals(GetLocalHostStartClaim(menu), claim) ||
                !ReferenceEquals(claim.Slot, slot))
            {
                error = "A newer host-start selection replaced this checkpoint.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Pins the latest vanilla menu intent across its delayed OnLoadSlot call.
        /// New-game intents are tombstoned so an older delayed save callback cannot
        /// inherit permission from that selection.
        /// </summary>
        internal static object CaptureLocalLoadSelectionIntent(SaveSlotsMenuGUI menu)
        {
            var intent = new LocalLoadSelectionIntent();
            if (menu == null) return intent;
            intent.HadReservation = localHostStartReservations.TryGetValue(
                menu, out intent.Reservation);
            intent.HadHostStartClaim = localHostStartClaims.TryGetValue(
                menu, out intent.HostStartClaim);
            intent.HadSelection = localLoadSelections.TryGetValue(
                menu, out intent.Selection);
            return intent;
        }

        internal static bool IsLocalLoadSelectionIntentCurrent(
            SaveSlotsMenuGUI menu, object capturedIntent)
        {
            if (!(capturedIntent is LocalLoadSelectionIntent intent)) return false;
            if (menu == null) return true;
            bool hasReservation = localHostStartReservations.TryGetValue(
                menu, out object reservation);
            bool hasClaim = localHostStartClaims.TryGetValue(
                menu, out LocalHostNativeReadClaim claim);
            bool hasSelection = localLoadSelections.TryGetValue(
                menu, out LocalLoadSelection selection);
            return hasReservation == intent.HadReservation &&
                (!hasReservation || ReferenceEquals(reservation, intent.Reservation)) &&
                hasClaim == intent.HadHostStartClaim &&
                (!hasClaim || ReferenceEquals(claim, intent.HostStartClaim)) &&
                hasSelection == intent.HadSelection &&
                (!hasSelection || ReferenceEquals(selection, intent.Selection));
        }

        internal static void CaptureLocalLoadSelection(SaveSlotsMenuGUI menu,
            SaveSlotData slot, string nativeFolder, bool isInGameLoad) =>
            CaptureLocalLoadSelection(menu, slot, nativeFolder, isInGameLoad,
                CaptureLocalLoadSelectionIntent(menu));

        internal static bool CaptureLocalLoadSelection(SaveSlotsMenuGUI menu,
            SaveSlotData slot, string nativeFolder, bool isInGameLoad,
            object capturedIntent)
        {
            if (menu == null || !IsLocalLoadSelectionIntentCurrent(menu, capturedIntent))
                return false;
            LocalHostNativeReadClaim hostStartClaim =
                BindLocalHostStartSelection(menu, slot, capturedIntent);
            bool isNewGame = slot == null;
            bool isManaged = !isNewGame && ManualSavePublication.IsManagedManualBasename(
                slot.filename_no_extension);
            bool isMaterialized = !isNewGame &&
                CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension);
            SetLocalLoadSelection(menu, new LocalLoadSelection
            {
                Slot = slot,
                Filename = slot?.filename_no_extension,
                NativeFolder = isManaged || isMaterialized
                    ? NormalizeLoadFolder(nativeFolder) : null,
                HostStartClaim = hostStartClaim,
                NativeReadReceipt = isMaterialized
                    ? hostStartClaim?.NativeReadReceipt : null,
                IsManagedManualSave = isManaged,
                IsNewGame = isNewGame,
                IsInGameLoad = isInGameLoad
            });
            return true;
        }

        /// <summary>
        /// Marks an intent terminal without removing its tombstone. This prevents
        /// an older delayed callback from being treated as an unpinned direct call.
        /// </summary>
        internal static void CancelLocalLoadSelection(SaveSlotsMenuGUI menu)
        {
            if (menu == null) return;
            CancelLocalHostStart(menu);
            SetLocalLoadSelection(menu, new LocalLoadSelection { IsCancelled = true });
        }

        internal static bool CancelLocalLoadSelection(SaveSlotsMenuGUI menu,
            object capturedIntent)
        {
            if (menu == null || !IsLocalLoadSelectionIntentCurrent(menu, capturedIntent))
                return false;
            CancelLocalHostStart(menu);
            SetLocalLoadSelection(menu, new LocalLoadSelection { IsCancelled = true });
            return true;
        }

        /// <summary>
        /// Captures one host lobby startup intent before the selected existing
        /// slot enters the native save menu. This token carries no general load
        /// permission; OnLoadSlot must claim it and the nested LoadGame call
        /// must consume that exact synchronous call scope.
        /// </summary>
        internal static bool BeginLocalHostStart(LobbyGUI lobbyGui,
            SaveSlotsMenuGUI menu, SaveSlotData slot, WorldEntryLoadAttempt attempt)
        {
            return BeginLocalHostStartCore(lobbyGui, menu, slot, attempt,
                retainCurrentRefusal: false, out _) == LocalHostStartDisposition.Armed;
        }

        internal static LocalHostStartDisposition BeginLocalHostStartWithDisposition(
            LobbyGUI lobbyGui, SaveSlotsMenuGUI menu, SaveSlotData slot,
            WorldEntryLoadAttempt attempt, out object startupAuthority)
        {
            return BeginLocalHostStartCore(lobbyGui, menu, slot, attempt,
                retainCurrentRefusal: true, out startupAuthority);
        }

        private static LocalHostStartDisposition BeginLocalHostStartCore(
            LobbyGUI lobbyGui, SaveSlotsMenuGUI menu, SaveSlotData slot,
            WorldEntryLoadAttempt attempt, bool retainCurrentRefusal,
            out object startupAuthority)
        {
            startupAuthority = null;
            if (lobbyGui == null || menu == null || slot == null ||
                string.IsNullOrEmpty(slot.filename_no_extension))
                return LocalHostStartDisposition.RefusedCurrent;

            // Reserve the menu before any Steam, filesystem, or native-format
            // probe can reenter host start or cancellation. An older outer
            // invocation may publish only while it still owns this generation.
            object reservation = ReserveLocalHostStart(menu);
            var roots = new LocalHostStartRoots(lobbyGui, menu, slot, attempt,
                reservation);
            startupAuthority = reservation;
            bool claimPublished = false;
            bool retainReservation = false;
            try
            {
                bool armed = BeginLocalHostStartReserved(roots, out claimPublished);
                if (armed) return LocalHostStartDisposition.Armed;
                LocalHostStartDisposition disposition = roots.IsCurrent()
                    ? LocalHostStartDisposition.RefusedCurrent
                    : LocalHostStartDisposition.Superseded;
                retainReservation = retainCurrentRefusal &&
                    disposition == LocalHostStartDisposition.RefusedCurrent;
                return disposition;
            }
            catch
            {
                LocalHostStartDisposition disposition = roots.IsCurrent()
                    ? LocalHostStartDisposition.RefusedCurrent
                    : LocalHostStartDisposition.Superseded;
                retainReservation = retainCurrentRefusal &&
                    disposition == LocalHostStartDisposition.RefusedCurrent;
                return disposition;
            }
            finally
            {
                if (!claimPublished && !retainReservation)
                    RetireLocalHostStartReservation(menu, roots.Reservation, null);
            }
        }

        private static bool BeginLocalHostStartReserved(LocalHostStartRoots roots,
            out bool claimPublished)
        {
            claimPublished = false;
            LobbyGUI lobbyGui = roots.LobbyGui;
            SaveSlotsMenuGUI menu = roots.Menu;
            SaveSlotData slot = roots.Slot;
            WorldEntryLoadAttempt attempt = roots.Attempt;
            object reservation = roots.Reservation;
            SteamLobbyManager lobby = roots.Lobby;
            SteamP2PManager transport = roots.Transport;
            GameLoadSync loadSync = roots.LoadSync;
            OnlineCoopManager online = roots.Online;
            MainGame game = roots.Game;
            string filename = roots.Filename;
            string slotName = roots.SlotName;
            bool isBinary = roots.IsBinary;
            ulong lobbyId = roots.LobbyId;
            ActorOperationSessionBinding session = roots.Session;
            if (Path.GetFileName(filename) != filename ||
                filename.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
                game == null || lobby?.IsInLobby != true || !lobby.IsHost ||
                transport == null ||
                !string.Equals(attempt?.SaveSlotName ?? filename,
                    filename, StringComparison.Ordinal) ||
                (attempt != null && attempt.IsNewGame) || lobbyId == 0UL ||
                !roots.HasSession || session == null || !roots.IsCurrent())
                return false;

            string folder;
            string dataPath;
            FileInfo info;
            CheckpointNativeMaterializationReadReceipt nativeReadReceipt = null;
            // The native read binds and fully reopens the same receipt on its
            // worker before any byte is used, so the click does not reopen the
            // catalog, store and outputs. A cheap selected-head probe runs
            // instead; only a head that is no longer the selected pointer falls
            // back to the full reopen here, and that raced case keeps the same
            // refusal it had before. Newcomer detection re-reads the selected
            // campaign, store, generation and head itself, and newcomer
            // enrollment takes the full receipt check before it publishes.
            bool deferReceiptCurrentness = false;
            try
            {
                folder = NormalizeLoadFolder(PlatformSpecific.GetSaveFolder());
                if (folder == null || !roots.IsCurrent())
                    return false;
                string folderAfterProbe = NormalizeLoadFolder(
                    PlatformSpecific.GetSaveFolder());
                if (!FoldersMatch(folder, folderAfterProbe) || !roots.IsCurrent())
                    return false;
                if (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(filename))
                {
                    bool captured = CheckpointNativeMaterializationPatches
                        .TryGetDiscoveredReceipt(slot, folder, out nativeReadReceipt);
                    if (!captured || nativeReadReceipt == null || !roots.IsCurrent())
                        return false;
                    if (!CheckpointNativeMaterializationPatches
                            .TryConfirmSelectedHeadUnchanged(nativeReadReceipt) &&
                        (!CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(
                             slot, folder, out nativeReadReceipt) ||
                         !roots.IsCurrent()))
                        return false;
                    deferReceiptCurrentness = true;
                }
                dataPath = Path.GetFullPath(Path.Combine(folder, filename + ".dat"));
                if (!FoldersMatch(folder, NormalizeLoadFolder(Path.GetDirectoryName(dataPath))))
                    return false;
                info = new FileInfo(dataPath);
                if (!info.Exists || info.Length < 1 ||
                    info.Length > NativeSaveBinaryPreflight.MaxBytes)
                    return false;
                ulong actor = SteamUser.GetSteamID().m_SteamID;
                if (!roots.IsCurrent()) return false;
                ulong ownerBefore = lobby.GetLobbyOwner().m_SteamID;
                if (!roots.IsCurrent()) return false;
                if (actor == 0UL || ownerBefore != actor ||
                    session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId != actor || session.HostSteamId != ownerBefore ||
                    !ActorOperationSession.TryGetCurrent(lobbyId, actor, ownerBefore,
                        out ActorOperationSessionBinding current, out _) ||
                    !ReferenceEquals(session, current) || !roots.IsCurrent())
                    return false;
                ulong ownerAfter = lobby.GetLobbyOwner().m_SteamID;
                if (ownerAfter != ownerBefore || lobby.CurrentLobbyID.m_SteamID != lobbyId ||
                    !roots.IsCurrent()) return false;

                if (!ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                    !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                    (attempt != null && (!attempt.MatchesSession(session) ||
                        !transport.IsCurrentWorldEntryAttempt(attempt))) ||
                    !roots.IsCurrent())
                    return false;
            }
            catch
            {
                return false;
            }

            if (!roots.IsCurrent())
                return false;

            LocalHostNativeReadClaim claim = null;
            claim = new LocalHostNativeReadClaim(lobbyGui, menu, slot, filename,
                folder, session, attempt, lobby, transport, loadSync, online, game,
                roots.WorldRoot, roots.Save, roots.GameSaveSlot, roots.LinkedSave,
                slotName, roots.LoadingUiRoots,
                () => ReferenceEquals(GetLocalHostStartClaim(menu), claim) &&
                    IsCurrentLocalHostStartReservation(menu, reservation),
                info.Length, info.LastWriteTimeUtc.Ticks, dataPath, isBinary,
                nativeReadReceipt, deferReceiptCurrentness);
            if (!roots.IsCurrent())
                return false;
            localHostStartClaims.Remove(menu);
            localHostStartClaims.Add(menu, claim);
            claimPublished = true;
            if (claim.IsCurrentBeforeSelection()) return true;
            RetireLocalHostStartReservation(menu, reservation, claim);
            claimPublished = false;
            return false;
        }

        private static object ReserveLocalHostStart(SaveSlotsMenuGUI menu)
        {
            localHostStartClaims.Remove(menu);
            localHostStartReservations.Remove(menu);
            var reservation = new object();
            localHostStartReservations.Add(menu, reservation);
            return reservation;
        }

        internal static bool IsCurrentLocalHostStartReservation(
            SaveSlotsMenuGUI menu, object reservation) => menu != null && reservation != null &&
            localHostStartReservations.TryGetValue(menu, out object current) &&
            ReferenceEquals(current, reservation);

        private static void RetireLocalHostStartReservation(SaveSlotsMenuGUI menu,
            object reservation, LocalHostNativeReadClaim expectedClaim)
        {
            if (!IsCurrentLocalHostStartReservation(menu, reservation)) return;
            if (expectedClaim == null ||
                ReferenceEquals(GetLocalHostStartClaim(menu), expectedClaim))
                localHostStartClaims.Remove(menu);
            localHostStartReservations.Remove(menu);
        }

        private static LocalHostNativeReadClaim BindLocalHostStartSelection(
            SaveSlotsMenuGUI menu, SaveSlotData slot, object capturedIntent)
        {
            if (!(capturedIntent is LocalLoadSelectionIntent intent) ||
                !IsLocalLoadSelectionIntentCurrent(menu, capturedIntent))
                return null;
            LocalHostNativeReadClaim claim = intent.HadHostStartClaim
                ? intent.HostStartClaim : null;
            if (claim == null) return null;
            if (slot != null && ReferenceEquals(claim.Slot, slot) &&
                string.Equals(claim.Filename, slot.filename_no_extension,
                    StringComparison.Ordinal))
            {
                claim.MarkSelected();
                if (claim.IsCurrent())
                    LegacyConversionProduction.TryBindExistingClaimForNativeStart(claim);
                return claim;
            }
            RetireLocalHostStartReservation(menu,
                intent.HadReservation ? intent.Reservation : null, claim);
            return null;
        }

        private static bool TryEnterLocalHostStartupLoad(SaveSlotsMenuGUI menu,
            SaveSlotData slot, out IDisposable scope, out string error)
        {
            scope = null;
            error = "The selected host startup load is no longer current.";
            LocalHostNativeReadClaim claim =
                LocalHostNativeReadCoordinator.CurrentLoadingCallbackClaim;
            if (claim == null)
            {
                if (menu != null && localLoadSelections.TryGetValue(menu,
                        out LocalLoadSelection withoutCallback) &&
                    withoutCallback.HostStartClaim != null)
                    return false;
                return true;
            }
            if (!ReferenceEquals(GetLocalHostStartClaim(menu), claim) ||
                !localLoadSelections.TryGetValue(menu, out LocalLoadSelection selected) ||
                !ReferenceEquals(selected.HostStartClaim, claim))
                return false;
            if (!claim.WasSelected || !ReferenceEquals(claim.Slot, slot) ||
                !string.Equals(claim.Filename, slot?.filename_no_extension,
                    StringComparison.Ordinal))
                return false;
            if (!claim.IsCurrent()) return false;
            scope = LocalHostNativeReadCoordinator.EnterOnLoadSlot(claim);
            error = null;
            return true;
        }

        private static bool HasCurrentLocalHostStartClaim(SaveSlotsMenuGUI menu) =>
            GetLocalHostStartClaim(menu) != null;

        /// <summary>
        /// A lobby's save selector and the native menu can enumerate separate
        /// SaveSlotData objects for the same filename. Once this exact menu has
        /// a live host-start claim, its existing path owns selection dispatch;
        /// the legacy-conversion prefix must leave that dispatch untouched.
        /// Filename equality identifies the same selected target while the
        /// claim's passive fence proves the active lobby, session and attempt.
        /// </summary>
        internal static bool IsCurrentLocalHostStartSelection(
            SaveSlotsMenuGUI menu, SaveSlotData slot)
        {
            LocalHostNativeReadClaim claim = GetLocalHostStartClaim(menu);
            return claim != null && ReferenceEquals(claim.Menu, menu) && slot != null &&
                string.Equals(claim.Filename, slot.filename_no_extension,
                    StringComparison.Ordinal) && claim.IsPassiveCurrentBeforeSelection();
        }

        private static bool ShouldReportLocalHostStartFailure(SaveSlotsMenuGUI menu,
            SaveSlotData slot)
        {
            LocalHostNativeReadClaim callbackClaim =
                LocalHostNativeReadCoordinator.CurrentLoadingCallbackClaim;
            return callbackClaim != null && ReferenceEquals(
                    GetLocalHostStartClaim(menu), callbackClaim) &&
                localLoadSelections.TryGetValue(menu,
                    out LocalLoadSelection selected) &&
                ReferenceEquals(selected.Slot, slot) &&
                ReferenceEquals(selected.HostStartClaim, callbackClaim);
        }

        private static LocalHostNativeReadClaim GetLocalHostStartClaim(
            SaveSlotsMenuGUI menu)
        {
            return menu != null && localHostStartClaims.TryGetValue(menu,
                out LocalHostNativeReadClaim claim) ? claim : null;
        }

        internal static void CancelLocalHostStart(SaveSlotsMenuGUI menu)
        {
            if (menu == null) return;
            localHostStartClaims.Remove(menu);
            localHostStartReservations.Remove(menu);
        }

        internal static bool CancelLocalHostStart(SaveSlotsMenuGUI menu,
            object capturedReservation)
        {
            if (!IsCurrentLocalHostStartReservation(menu, capturedReservation))
                return false;
            localHostStartClaims.Remove(menu);
            localHostStartReservations.Remove(menu);
            return true;
        }

        internal static bool IsCurrentLocalHostStartOperation(
            SaveSlotsMenuGUI menu, SaveSlotData slot,
            WorldEntryLoadAttempt attempt, object capturedReservation,
            bool requirePublishedClaim)
        {
            if (!IsCurrentLocalHostStartReservation(menu, capturedReservation))
                return false;
            LocalHostNativeReadClaim claim = GetLocalHostStartClaim(menu);
            if (claim == null)
                return !requirePublishedClaim;
            return requirePublishedClaim && ReferenceEquals(claim.Slot, slot) &&
                ReferenceEquals(claim.Attempt, attempt) && claim.OwnsStartToken &&
                claim.IsPassiveCurrentBeforeSelection();
        }

        internal static void MarkLocalHostStartWaiting(SaveSlotsMenuGUI menu,
            WorldEntryLoadAttempt attempt)
        {
            LocalHostNativeReadClaim claim = GetLocalHostStartClaim(menu);
            if (claim != null && ReferenceEquals(claim.Attempt, attempt))
                claim.MarkWorldEntryWaiting();
        }

        internal static IDisposable EnterLocalHostStartSelectionDispatch(
            SaveSlotsMenuGUI menu, SaveSlotData slot)
        {
            if (menu == null || !localLoadSelections.TryGetValue(menu,
                    out LocalLoadSelection selected) ||
                !ReferenceEquals(selected.Slot, slot) ||
                selected.HostStartClaim == null)
                return null;
            // Preserve the captured identity even when stale. LoadingGUI must
            // bind a guarded no-op instead of mistaking an invalid host callback
            // for an ordinary offline delegate.
            return LocalHostNativeReadCoordinator.EnterSelectionDispatch(
                selected.HostStartClaim);
        }

        internal static void CompleteLocalHostStart(LocalHostNativeReadClaim claim)
        {
            if (claim == null || claim.Menu == null || !claim.OwnsStartToken) return;
            bool hasReservation = localHostStartReservations.TryGetValue(
                claim.Menu, out object reservation);
            localHostStartClaims.Remove(claim.Menu);
            // Claim ownership is tied to the active reservation. A replacement
            // arm installed during completion must survive this old callback.
            if (hasReservation && reservation != null)
                localHostStartReservations.Remove(claim.Menu);
        }

        internal static void ReportLocalHostNativeReadRefusal(
            LocalHostNativeReadClaim claim, string reason)
        {
            if (claim == null || !claim.IsCurrentForOwnedRecovery()) return;
            try
            {
                CoopMod.Logger.LogWarning(
                    "[LocalHostSave] Bounded startup load refused: " + reason);
                if (!claim.IsCurrentForOwnedRecovery()) return;
                LoadingGUI.HideImmediate();
                if (!claim.IsCurrentForOwnedRecovery()) return;
                LoadingGUI.ShowBlackBackground(false, false);
                if (!claim.IsCurrentForOwnedRecovery()) return;
                SaveSlotsMenuGUI menu = claim.Menu;
                if (menu == null) return;
                if (!claim.IsCurrentForOwnedRecovery()) return;
                MainMenuPatches.IsLoadGameMode = true;
                MainMenuPatches.IsSaveGameMode = false;
                MainMenuPatches.IsModsMode = false;
                MainMenuPatches.WasInGame = false;
                MainMenuPatches.IsMultiplayerSaveMode = false;
                if (!claim.IsCurrentForOwnedRecovery()) return;
                AccessTools.Method(typeof(SaveSlotsMenuGUI), "Open", Type.EmptyTypes)
                    ?.Invoke(menu, null);
                if (!claim.IsCurrentForOwnedRecovery()) return;
                Utils.ChatManager.AddMessage(
                    "[System] The selected host save could not be loaded safely. Select it again or choose another save.");
                if (!claim.IsCurrentForOwnedRecovery()) return;
            }
            catch (Exception ex)
            {
                // Error logging is itself callback-capable. It is the last
                // permitted effect, and only while the original recovery still
                // owns every captured root.
                if (claim.IsCurrentForOwnedRecovery())
                    CoopMod.Logger.LogWarning(
                        "[LocalHostSave] Could not recover the selected save menu: " + ex.Message);
            }
            finally { CompleteLocalHostStart(claim); }
        }

        private static bool IsObsoleteLocalLoadSelection(SaveSlotsMenuGUI menu,
            SaveSlotData slot)
        {
            if (menu == null || !localLoadSelections.TryGetValue(menu,
                    out LocalLoadSelection selected))
                return false;

            return selected.IsCancelled || selected.IsNewGame ||
                !ReferenceEquals(selected.Slot, slot) ||
                !ReferenceEquals(selected.HostStartClaim,
                    LocalHostNativeReadCoordinator.CurrentLoadingCallbackClaim) &&
                    (selected.HostStartClaim != null ||
                     LocalHostNativeReadCoordinator.CurrentLoadingCallbackClaim != null) ||
                !string.Equals(selected.Filename, slot?.filename_no_extension,
                    StringComparison.Ordinal);
        }

        private static bool TryAdmitLocalLoadAtBoundary(SaveSlotsMenuGUI menu,
            SaveSlotData slot, out bool isInGameLoad, out bool isObsolete,
            out string error)
        {
            isInGameLoad = false;
            isObsolete = false;
            error = null;
            if (menu == null || !localLoadSelections.TryGetValue(menu, out LocalLoadSelection selected))
                return TryAdmitManagedManualLoad(slot, out _, out error);

            if (selected.IsCancelled || selected.IsNewGame)
            {
                error = "A newer menu action canceled this delayed load.";
                isObsolete = true;
                return false;
            }

            if (!ReferenceEquals(selected.Slot, slot))
            {
                error = "The delayed load no longer matches the selected slot instance.";
                isObsolete = true;
                return false;
            }

            string filename = slot?.filename_no_extension;
            if (!string.Equals(selected.Filename, filename, StringComparison.Ordinal))
            {
                error = "The delayed load target no longer matches the selected save.";
                isObsolete = true;
                return false;
            }

            isInGameLoad = selected.IsInGameLoad;

            if (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(filename))
            {
                string currentFolder;
                try { currentFolder = PlatformSpecific.GetSaveFolder(); }
                catch (Exception ex)
                {
                    error = "The native save folder could not be checked: " + ex.Message;
                    isObsolete = !ReferenceEquals(GetLocalLoadSelection(menu), selected);
                    if (!isObsolete) MarkLocalLoadSelectionTerminal(menu, selected);
                    return false;
                }

                LocalHostNativeReadClaim claim = selected.HostStartClaim;
                if (selected.NativeReadReceipt == null || claim == null ||
                    !ReferenceEquals(claim.NativeReadReceipt, selected.NativeReadReceipt) ||
                    !ReferenceEquals(LocalHostNativeReadCoordinator
                        .CurrentLoadingCallbackClaim, claim) ||
                    !FoldersMatch(selected.NativeFolder, currentFolder) ||
                    !CheckpointNativeMaterializationPatches.TryGetCurrentReceipt(
                        slot, currentFolder,
                        out CheckpointNativeMaterializationReadReceipt currentReceipt) ||
                    !ReferenceEquals(currentReceipt, selected.NativeReadReceipt) ||
                    !ReferenceEquals(GetLocalHostStartClaim(menu), claim))
                {
                    error = "The indexed checkpoint lost its exact local-host receipt " +
                        "before native loading.";
                    isObsolete = !ReferenceEquals(GetLocalLoadSelection(menu), selected);
                    if (!isObsolete) MarkLocalLoadSelectionTerminal(menu, selected);
                    return false;
                }
            }
            else if (selected.IsManagedManualSave)
            {
                if (!TryAdmitManagedManualLoad(slot, out string currentFolder, out error))
                {
                    isObsolete = !ReferenceEquals(GetLocalLoadSelection(menu), selected);
                    if (!isObsolete)
                        MarkLocalLoadSelectionTerminal(menu, selected);
                    return false;
                }

                if (!FoldersMatch(selected.NativeFolder, currentFolder))
                {
                    error = "The native save folder changed after the slot was selected.";
                    isObsolete = !ReferenceEquals(GetLocalLoadSelection(menu), selected);
                    if (!isObsolete)
                        MarkLocalLoadSelectionTerminal(menu, selected);
                    return false;
                }
            }

            MarkLocalLoadSelectionTerminal(menu, selected);
            return true;
        }

        private static void SetLocalLoadSelection(SaveSlotsMenuGUI menu,
            LocalLoadSelection selection)
        {
            localLoadSelections.Remove(menu);
            localLoadSelections.Add(menu, selection);
        }

        private static void MarkLocalLoadSelectionTerminal(SaveSlotsMenuGUI menu,
            LocalLoadSelection expected)
        {
            if (menu == null || !ReferenceEquals(GetLocalLoadSelection(menu), expected))
                return;
            SetLocalLoadSelection(menu, new LocalLoadSelection
            {
                Slot = expected.Slot,
                Filename = expected.Filename,
                HostStartClaim = expected.HostStartClaim,
                IsCancelled = true
            });
        }

        private static LocalLoadSelection GetLocalLoadSelection(SaveSlotsMenuGUI menu)
        {
            return menu != null && localLoadSelections.TryGetValue(menu,
                out LocalLoadSelection selected) ? selected : null;
        }

        private static bool RetireMatchingLocalLoadSelection(SaveSlotsMenuGUI menu,
            SaveSlotData slot, out bool isInGameLoad)
        {
            isInGameLoad = false;
            if (menu == null || !localLoadSelections.TryGetValue(menu,
                    out LocalLoadSelection selected) || selected.IsCancelled || selected.IsNewGame)
                return false;
            if (string.Equals(selected.Filename, slot?.filename_no_extension,
                StringComparison.Ordinal))
            {
                isInGameLoad = selected.IsInGameLoad;
                MarkLocalLoadSelectionTerminal(menu, selected);
                return true;
            }
            return false;
        }

        internal static string NormalizeLoadFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) return null;
            try
            {
                string full = Path.GetFullPath(folder);
                string root = Path.GetPathRoot(full);
                string trimmed = full.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                string trimmedRoot = (root ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                return !string.IsNullOrEmpty(root) &&
                    string.Equals(trimmed, trimmedRoot, StringComparison.OrdinalIgnoreCase)
                    ? root : trimmed;
            }
            catch
            {
                return null;
            }
        }

        private static bool FoldersMatch(string expected, string current)
        {
            string normalizedExpected = NormalizeLoadFolder(expected);
            string normalizedCurrent = NormalizeLoadFolder(current);
            if (normalizedExpected == null || normalizedCurrent == null) return false;
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(normalizedExpected, normalizedCurrent, comparison);
        }

        internal static void ReportLocalLoadRefusal(string source,
            string error, SaveSlotsMenuGUI menu = null, bool wasInGameLoad = false,
            string filename = null, bool loadingStarted = false)
        {
            CoopMod.Logger.LogWarning(
                $"[ManualSaveLoad] {source} refused an unpublished, unavailable, or " +
                $"stale save selection: {error}");

            if (loadingStarted)
            {
                UnwindLocalLoadUi();
                RestoreLoadMenu(menu, wasInGameLoad, filename);
            }

            const string message =
                "This save is not ready or is no longer available. Refresh the save list and try again.";
            try
            {
                if (GUIElements.me?.dialog != null)
                {
                    GUIElements.me.dialog.OpenOK(message,
                        new GJCommons.VoidDelegate(OnLocalLoadRefusalClosed));
                    return;
                }

                Utils.ChatManager.AddMessage("[System] " + message);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[ManualSaveLoad] Could not display refusal: {ex.Message}");
            }
        }

        private static void OnLocalLoadRefusalClosed()
        {
        }

        private static void RestoreLoadMenu(SaveSlotsMenuGUI menu, bool wasInGameLoad,
            string filename)
        {
            if (menu == null)
                return;
            LocalLoadSelection selected = GetLocalLoadSelection(menu);
            if (selected != null && (!selected.IsCancelled ||
                !string.Equals(selected.Filename, filename, StringComparison.Ordinal)))
                return;

            try
            {
                MainMenuPatches.IsLoadGameMode = true;
                MainMenuPatches.IsSaveGameMode = false;
                MainMenuPatches.IsModsMode = false;
                MainMenuPatches.WasInGame = wasInGameLoad;
                MainMenuPatches.IsMultiplayerSaveMode = false;
                System.Reflection.MethodInfo open = AccessTools.Method(
                    typeof(SaveSlotsMenuGUI), "Open", Type.EmptyTypes);
                open?.Invoke(menu, null);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSaveLoad] Could not restore the save list after refusal: " + ex.Message);
            }
        }

        internal static bool HasActiveOnlineCampaign()
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil)
                return false;

            if (activeCampaignLobbyId == lobbyId.m_SteamID)
                return true;

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled &&
                   MainGame.game_started;
        }

        internal static void ClearActiveOnlineCampaign()
        {
            activeCampaignLobbyId = 0UL;
        }

        private static void AbortBlockedCampaignReplacementUi()
        {
            try
            {
                LoadingGUI.HideImmediate();
                LoadingGUI.ShowBlackBackground(false, false);
                if (MainGame.me?.player != null)
                    MainGame.game_started = true;
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[LoadBlock] Could not unwind blocked loading UI: {ex.Message}");
            }
        }

        private static void UnwindLocalLoadUi()
        {
            try
            {
                LoadingGUI.HideImmediate();
                LoadingGUI.ShowBlackBackground(false, false);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSaveLoad] Could not unwind the refused local load UI: " + ex.Message);
            }
        }

        private static void TryShowActiveSessionLoadBlockedMessage()
        {
            const string message =
                "End the current online co-op session before loading another save.";
            try
            {
                if (GUIElements.me?.dialog != null)
                {
                    GUIElements.me.dialog.OpenOK(
                        message,
                        new GJCommons.VoidDelegate(OnLoadBlockedMessageClosed));
                    return;
                }

                Utils.ChatManager.AddMessage("[System] " + message);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[LoadBlock] Could not show load-blocked message: {ex.Message}");
            }
        }

        private static void OnLoadBlockedMessageClosed()
        {
        }
    }
}
