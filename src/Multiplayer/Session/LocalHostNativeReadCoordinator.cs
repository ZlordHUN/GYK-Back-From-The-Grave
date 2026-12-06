using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Captures the native loading presentation before any admission probe can
    /// invoke callbacks. LoadingGUI._me may legitimately be null until the
    /// native Show path initializes GUIElements.me.loading; that one transition
    /// is accepted only to this captured LoadingGUI instance. GUIElements' own
    /// background object is pinned by identity from capture and cannot be
    /// adopted or replaced during native first initialization.
    /// </summary>
    internal sealed class LocalHostLoadingUiRoots
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags StaticFlags = BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
        private static readonly FieldInfo LoadingSingletonField =
            typeof(LoadingGUI).GetField("_me", StaticFlags);
        private static readonly FieldInfo BlackBackgroundField =
            typeof(GUIElements).GetField("black_background", InstanceFlags | StaticFlags);

        private readonly GUIElements guiElements;
        private readonly LoadingGUI loadingTarget;
        private readonly SaveSlotsMenuGUI saveMenu;
        private readonly object initialLoadingSingleton;
        private readonly object initialBlackBackground;
        private readonly bool validCapture;
        private int loadingSingletonInitialized;

        internal LocalHostLoadingUiRoots(SaveSlotsMenuGUI expectedSaveMenu)
        {
            guiElements = GUIElements.me;
            loadingTarget = guiElements?.loading;
            saveMenu = guiElements?.saves;
            try
            {
                initialLoadingSingleton = LoadingSingletonField?.GetValue(null);
                initialBlackBackground = ReadBlackBackground(guiElements);
                if (initialLoadingSingleton != null)
                    loadingSingletonInitialized = 1;
                validCapture = LoadingSingletonField != null &&
                    BlackBackgroundField != null && !ReferenceEquals(guiElements, null) &&
                    !ReferenceEquals(loadingTarget, null) &&
                    ReferenceEquals(saveMenu, expectedSaveMenu) &&
                    (initialLoadingSingleton == null ||
                     ReferenceEquals(initialLoadingSingleton, loadingTarget));
            }
            catch
            {
                validCapture = false;
            }
        }

        internal bool IsCurrent()
        {
            if (!validCapture || !ReferenceEquals(GUIElements.me, guiElements) ||
                !ReferenceEquals(guiElements.loading, loadingTarget) ||
                !ReferenceEquals(guiElements.saves, saveMenu))
                return false;

            object currentLoadingSingleton;
            object currentBlackBackground;
            try
            {
                currentLoadingSingleton = LoadingSingletonField.GetValue(null);
                currentBlackBackground = ReadBlackBackground(guiElements);
            }
            catch
            {
                return false;
            }

            if (initialLoadingSingleton != null)
            {
                if (!ReferenceEquals(currentLoadingSingleton, initialLoadingSingleton))
                    return false;
            }
            else if (currentLoadingSingleton == null)
            {
                // Once native Show has promoted the captured target, a reset
                // to null is stale; it is not a second first initialization.
                if (Volatile.Read(ref loadingSingletonInitialized) != 0)
                    return false;
            }
            else
            {
                if (!ReferenceEquals(currentLoadingSingleton, loadingTarget))
                    return false;
                Interlocked.Exchange(ref loadingSingletonInitialized, 1);
            }

            return ReferenceEquals(currentBlackBackground, initialBlackBackground);
        }

        internal bool TryHideOwnedOverlay()
        {
            if (!IsCurrent()) return false;
            if (!LoadingGUI.is_shown) return true;

            try
            {
                LoadingGUI.HideImmediate();
                if (!ReferenceEquals(GUIElements.me, guiElements) ||
                    !ReferenceEquals(guiElements.loading, loadingTarget))
                    return false;

                LoadingGUI.ShowBlackBackground(false, false);
                return !LoadingGUI.is_shown &&
                    ReferenceEquals(GUIElements.me, guiElements) &&
                    ReferenceEquals(guiElements.loading, loadingTarget);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private object ReadBlackBackground(GUIElements capturedGuiElements)
        {
            if (BlackBackgroundField == null) return null;
            object target = BlackBackgroundField.IsStatic ? null : capturedGuiElements;
            if (!BlackBackgroundField.IsStatic && target == null) return null;
            return BlackBackgroundField.GetValue(target);
        }
    }

    /// <summary>
    /// Custodies the host's selected existing-save read during a lobby startup.
    /// The claim is entered only inside that exact OnLoadSlot invocation and is
    /// consumed by its synchronous PlatformSpecific.LoadGame call.
    /// </summary>
    internal sealed class LocalHostNativeReadClaim
    {
        private readonly LobbyGUI lobbyGui;
        private readonly SaveSlotsMenuGUI menu;
        private readonly SaveSlotData slot;
        private readonly string filename;
        private readonly string folder;
        private readonly ActorOperationSessionBinding session;
        private readonly WorldEntryLoadAttempt attempt;
        private readonly SteamLobbyManager lobby;
        private readonly SteamP2PManager transport;
        private readonly GameLoadSync loadSync;
        private readonly OnlineCoopManager online;
        private readonly MainGame game;
        private readonly object worldRoot;
        private readonly GameSave priorSave;
        private readonly SaveSlotData priorSaveSlot;
        private readonly GameSave priorLinkedSave;
        private readonly string slotName;
        private readonly LocalHostLoadingUiRoots loadingUiRoots;
        private readonly Func<bool> ownsStartToken;
        private readonly long fileLength;
        private readonly long fileWriteTicks;
        private readonly string dataPath;
        private readonly bool isBinary;
        private readonly CheckpointNativeMaterializationReadReceipt nativeReadReceipt;
        // Every indexed start deliberately skips the receipt's full currentness
        // check before the click: the background native read reopens and binds
        // the exact receipt before any byte is used. The later selection
        // admission reuses that deferral.
        private readonly bool defersReceiptCurrentness;
        private int selected;
        private int attemptWaiting;
        private int nativeLoadClaimed;
        private int loadingCallbackClaimed;
        // 0 = active, 1 = completed/stale, 2 = this exact claim owns the
        // terminal refusal recovery. Recovery is a separate terminal state so
        // ordinary load authority cannot be reused after decode refusal.
        private int terminal;

        internal LocalHostNativeReadClaim(LobbyGUI lobbyGui, SaveSlotsMenuGUI menu,
            SaveSlotData slot, string filename, string folder,
            ActorOperationSessionBinding session, WorldEntryLoadAttempt attempt,
            SteamLobbyManager lobby, SteamP2PManager transport, GameLoadSync loadSync,
            OnlineCoopManager online, MainGame game, object worldRoot,
            GameSave priorSave, SaveSlotData priorSaveSlot, GameSave priorLinkedSave,
            string slotName, LocalHostLoadingUiRoots loadingUiRoots,
            Func<bool> ownsStartToken,
            long fileLength, long fileWriteTicks, string dataPath, bool isBinary,
            CheckpointNativeMaterializationReadReceipt nativeReadReceipt = null,
            bool defersReceiptCurrentness = false)
        {
            this.lobbyGui = lobbyGui;
            this.menu = menu;
            this.slot = slot;
            this.filename = filename;
            this.folder = folder;
            this.session = session;
            this.attempt = attempt;
            this.lobby = lobby;
            this.transport = transport;
            this.loadSync = loadSync;
            this.online = online;
            this.game = game;
            this.worldRoot = worldRoot;
            this.priorSave = priorSave;
            this.priorSaveSlot = priorSaveSlot;
            this.priorLinkedSave = priorLinkedSave;
            this.slotName = slotName;
            this.loadingUiRoots = loadingUiRoots;
            this.ownsStartToken = ownsStartToken;
            this.fileLength = fileLength;
            this.fileWriteTicks = fileWriteTicks;
            this.dataPath = dataPath;
            this.isBinary = isBinary;
            this.nativeReadReceipt = nativeReadReceipt;
            this.defersReceiptCurrentness = defersReceiptCurrentness;
        }

        internal SaveSlotsMenuGUI Menu => menu;
        internal SaveSlotData Slot => slot;
        internal MainGame Game => game;
        internal WorldEntryLoadAttempt Attempt => attempt;
        internal string Filename => filename;
        internal string Folder => folder;
        internal string DataPath => dataPath;
        internal long FileLength => fileLength;
        internal long FileWriteTicks => fileWriteTicks;
        internal bool IsBinary => isBinary;
        internal CheckpointNativeMaterializationReadReceipt NativeReadReceipt =>
            nativeReadReceipt;
        internal bool DefersReceiptCurrentness => defersReceiptCurrentness;
        internal ActorOperationSessionBinding Session => session;
        internal SteamP2PManager Transport => transport;
        internal GameLoadSync LoadSync => loadSync;
        internal object PriorWorldRoot => worldRoot;
        internal GameSave PriorSave => priorSave;
        internal SaveSlotData PriorSaveSlot => priorSaveSlot;
        internal GameSave PriorLinkedSave => priorLinkedSave;
        internal LocalHostLoadingUiRoots LoadingUiRoots => loadingUiRoots;
        internal bool TryHideOwnedLoadingOverlay() =>
            loadingUiRoots?.TryHideOwnedOverlay() == true;
        internal bool OwnsStartToken
        {
            get { try { return ownsStartToken != null && ownsStartToken(); } catch { return false; } }
        }

        internal void MarkSelected() => Interlocked.Exchange(ref selected, 1);

        internal bool TryClaimLoadingCallback() =>
            Interlocked.CompareExchange(ref loadingCallbackClaimed, 1, 0) == 0 &&
            IsCurrent();

        internal void MarkWorldEntryWaiting() => Interlocked.Exchange(ref attemptWaiting, 1);

        internal bool WasSelected => Volatile.Read(ref selected) == 1;

        internal bool IsCurrent() => IsCurrentCore(requireSelected: true);

        internal bool IsCurrentBeforeSelection() => IsCurrentCore(requireSelected: false);

        // The load coordinator performs a callback-capable authority check
        // immediately before entering this passive fence. Keep Steam/UI owner
        // queries out of detached byte validation and native decode callbacks.
        internal bool IsPassiveCurrent() => IsPassiveOwnerAndRootsCurrent(requireSelected: true);

        // Publication follows callback-capable native and storage probes. This
        // last check reads only captured local identities and source lifetime;
        // it never reopens the moving storage head.
        internal bool IsPassiveCurrentForPublication() =>
            Volatile.Read(ref terminal) == 0 &&
            IsPassiveOwnerAndRootsCurrent(requireSelected: true);

        internal bool IsPassiveCurrentBeforeSelection() =>
            IsPassiveOwnerAndRootsCurrent(requireSelected: false);

        internal bool IsCurrentForOwnedRecovery() =>
            Volatile.Read(ref terminal) == 2 &&
            IsPassiveOwnerAndRootsCurrent(requireSelected: true);

        private bool IsCurrentCore(bool requireSelected)
        {
            if (Volatile.Read(ref terminal) != 0 || ownsStartToken == null ||
                (requireSelected && Volatile.Read(ref selected) != 1) || !ownsStartToken() ||
                ReferenceEquals(lobbyGui, null) || ReferenceEquals(menu, null) ||
                ReferenceEquals(slot, null) ||
                !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                session == null || game == null ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                loadingUiRoots == null || !loadingUiRoots.IsCurrent() ||
                !ReferenceEquals(MainGame.me, game) || MainGame.game_started ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(game.save, priorSave) ||
                !ReferenceEquals(game.save_slot, priorSaveSlot) ||
                !ReferenceEquals(slot.linked_save, priorLinkedSave) ||
                !string.Equals(slot.real_time, slotName, StringComparison.Ordinal) ||
                !string.Equals(slot.filename_no_extension, filename,
                    StringComparison.Ordinal) ||
                (attempt != null && !string.Equals(attempt.SaveSlotName,
                    slot.filename_no_extension, StringComparison.Ordinal)) ||
                slot.IsBinaryFormat() != isBinary ||
                !IsNativeFolderCurrent())
                return false;

            if (lobby?.IsInLobby != true || !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                SteamUser.GetSteamID().m_SteamID != session.LocalActorSteamId ||
                lobby.GetLobbyOwner().m_SteamID != session.HostSteamId ||
                session.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(transport?.WorldEntryAdmissionSession, session) ||
                !transport.IsCurrentWorldEntryAdmissionSession(session))
                return false;

            if (!ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding current, out _) ||
                !ReferenceEquals(current, session))
                return false;

            if (attempt != null && (!attempt.MatchesSession(session) ||
                !transport.IsCurrentWorldEntryAttempt(attempt) ||
                (Volatile.Read(ref attemptWaiting) == 1 &&
                 (loadSync == null || !loadSync.IsWaitingForAttempt(attempt)))))
                return false;

            // Callback-free terminal fence. Native Steam owner/actor queries
            // above can reenter and replace this UI, app session, coordinator,
            // or startup attempt, so repeat every identity with passive state.
            return IsPassiveOwnerAndRootsCurrent(requireSelected);
        }

        private bool IsPassiveOwnerAndRootsCurrent(bool requireSelected)
        {
            if ((requireSelected && Volatile.Read(ref selected) != 1) ||
                !OwnsStartToken ||
                !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                loadingUiRoots == null || !loadingUiRoots.IsCurrent() ||
                !ReferenceEquals(MainGame.me, game) || MainGame.game_started ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(game.save, priorSave) ||
                !ReferenceEquals(game.save_slot, priorSaveSlot) ||
                !ReferenceEquals(slot.linked_save, priorLinkedSave) ||
                !string.Equals(slot.real_time, slotName, StringComparison.Ordinal) ||
                !string.Equals(slot.filename_no_extension, filename,
                    StringComparison.Ordinal) || (attempt != null &&
                !string.Equals(attempt.SaveSlotName, slot.filename_no_extension,
                    StringComparison.Ordinal)) || slot.IsBinaryFormat() != isBinary ||
                lobby?.IsInLobby != true ||
                !lobby.IsHost || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                session.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId, out ActorOperationSessionBinding current) ||
                !ReferenceEquals(current, session))
                return false;

            if (attempt == null)
                return transport.ActiveWorldEntryAttempt == null &&
                    (loadSync == null || !loadSync.IsWaitingForAttempt(null));

            return attempt.MatchesSession(session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                (Volatile.Read(ref attemptWaiting) == 0 ||
                    loadSync != null && loadSync.IsWaitingForAttempt(attempt));
        }

        internal bool TryClaimPlatformLoad(SaveSlotData actualSlot)
        {
            if (!ReferenceEquals(actualSlot, slot) || !IsCurrent() ||
                Interlocked.CompareExchange(ref nativeLoadClaimed, 1, 0) != 0)
                return false;
            return IsCurrent();
        }

        private bool IsNativeFolderCurrent()
        {
            try
            {
                string current = Path.GetFullPath(PlatformSpecific.GetSaveFolder())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string expected = folder.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(current, expected, comparison);
            }
            catch { return false; }
        }

        internal bool TryBeginPublication(Func<bool> finalAdmissionCurrent,
            Func<bool> isPassiveOperation)
        {
            if (finalAdmissionCurrent == null || isPassiveOperation == null ||
                !finalAdmissionCurrent()) return false;

            // The caller holds the exact selected-store/folder admission lease
            // across native probes and the final storage recheck. Keep this
            // callback-free ownership fence adjacent to terminal consumption.
            return IsPassiveCurrentForPublication() && isPassiveOperation() &&
                Interlocked.CompareExchange(ref terminal, 1, 0) == 0;
        }

        internal bool TryRetireCurrent() => IsCurrent() &&
            Interlocked.CompareExchange(ref terminal, 1, 0) == 0;

        internal bool TryRetireCurrentForRecovery()
        {
            if (!IsCurrent() || Interlocked.CompareExchange(ref terminal, 2, 0) != 0)
                return false;
            if (IsCurrentForOwnedRecovery()) return true;
            Interlocked.CompareExchange(ref terminal, 1, 2);
            return false;
        }

        internal void RetireStale() => Interlocked.CompareExchange(ref terminal, 1, 0);
    }

    /// <summary>
    /// Runs the exact local host startup read using one bounded byte snapshot,
    /// the same native grammar and decoder permit as received saves, and the
    /// captured vanilla completion callback.
    /// </summary>
    internal static partial class LocalHostNativeReadCoordinator
    {
        private sealed class CallScope : IDisposable
        {
            private readonly LocalHostNativeReadClaim previous;
            private bool disposed;
            internal CallScope(LocalHostNativeReadClaim claim)
            {
                previous = currentCall;
                currentCall = claim;
            }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                currentCall = previous;
            }
        }

        private sealed class SelectionScope : IDisposable
        {
            private readonly LocalHostNativeReadClaim previousDispatch;
            private bool disposed;
            internal SelectionScope(LocalHostNativeReadClaim claim)
            {
                previousDispatch = selectionDispatch;
                selectionDispatch = claim;
            }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                selectionDispatch = previousDispatch;
            }
        }

        private sealed class CallbackScope : IDisposable
        {
            private readonly LocalHostNativeReadClaim previousCallback;
            private bool disposed;
            internal CallbackScope(LocalHostNativeReadClaim claim)
            {
                previousCallback = loadingCallback;
                loadingCallback = claim;
            }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                loadingCallback = previousCallback;
            }
        }

        private enum ReadStage
        {
            Preflight,
            Decode,
            Admission
        }

        private sealed class PendingRead
        {
            internal LocalHostNativeReadClaim Claim;
            internal PlatformSpecific.OnGameLoadedDelegate Completion;
            internal byte[] Bytes;
            internal string Json;
            internal GameSave Decoded;
            internal NativeSaveDecodePermit Permit;
            internal PostDecodeSource ActiveSourceBeforeStart;
            internal bool ActiveSourceCaptured;
            internal CheckpointNativeMaterializationReadSource NativeReadSource;
            internal float Deadline;
            internal ReadStage Stage;
            // 0 = the background read is running, 1 = exact bytes are ready,
            // 2 = the read failed. Written only by the reader thread.
            internal int ReadState;
            internal string ReadError;
            internal long ReadBytesDone;
            internal long ReadStartedTicks;
            internal long BindMilliseconds;
            internal long ReadMilliseconds;
            internal bool ReportsByteProgress;
            internal string BackgroundPhase;
            internal string LastPublishedBackgroundPhase;
            internal float NextProgressReportAt;
            internal int AdvanceScheduled;
            // Set when the operation is retired before its worker finishes. The
            // worker then disposes its own not-yet-published source.
            internal int CancelRead;
        }

        private sealed class PreBeginWait
        {
            internal readonly LocalHostNativeReadClaim Claim;
            internal readonly GJCommons.VoidDelegate Callback;
            internal readonly float Deadline;
            internal int State;

            internal PreBeginWait(LocalHostNativeReadClaim claim,
                GJCommons.VoidDelegate callback)
            {
                Claim = claim;
                Callback = callback;
                Deadline = Time.realtimeSinceStartup + TimeoutSeconds;
            }
        }

        internal const float TimeoutSeconds = 30f;
        private const float StartDelaySeconds = 0.05f;
        private const float StageDelaySeconds = 0.02f;
        private const float ReadProgressIntervalSeconds = 0.5f;

        // Diagnostics only. The product wires these through
        // SaveDiagnosticPatches; the portable hosts leave them null.
        internal static Func<bool> LoadDiagnosticsEnabled;
        internal static Action<string> LoadDiagnosticsLog;

        internal static void InitializeLoadDiagnostics(Func<bool> enabled,
            Action<string> log)
        {
            LoadDiagnosticsEnabled = enabled;
            LoadDiagnosticsLog = log;
        }

        private static void NoteLoadTiming(string message)
        {
            try
            {
                if (LoadDiagnosticsEnabled?.Invoke() == true &&
                    LoadDiagnosticsLog != null)
                    LoadDiagnosticsLog(message);
            }
            catch (Exception) { }
        }

        private static long ElapsedMilliseconds(long startedTicks) =>
            (System.Diagnostics.Stopwatch.GetTimestamp() - startedTicks) * 1000L /
            System.Diagnostics.Stopwatch.Frequency;

        private static void ScheduleAdvance(PendingRead operation, float delaySeconds)
        {
            GJTimer timer;
            try { timer = GJTimer.AddTimer(delaySeconds, () => Advance(operation)); }
            catch (Exception ex)
            {
                Refuse(operation,
                    "The selected host save's next load step could not be scheduled: " +
                    ex.Message);
                return;
            }
            if (timer == null)
                Refuse(operation,
                    "The selected host save's next load step could not be scheduled.");
        }

        [ThreadStatic]
        private static LocalHostNativeReadClaim currentCall;
        [ThreadStatic]
        private static LocalHostNativeReadClaim selectionDispatch;
        [ThreadStatic]
        private static LocalHostNativeReadClaim loadingCallback;
        private static readonly object Sync = new object();
        private static PendingRead pending;
        private static PreBeginWait preBeginWait;

        internal static IDisposable EnterOnLoadSlot(LocalHostNativeReadClaim claim) =>
            new CallScope(claim);

        internal static LocalHostNativeReadClaim CurrentOnLoadSlotClaim => currentCall;
        internal static LocalHostNativeReadClaim CurrentSelectionDispatchClaim =>
            selectionDispatch;

        internal static IDisposable EnterSelectionDispatch(
            LocalHostNativeReadClaim claim) => new SelectionScope(claim);

        internal static LocalHostNativeReadClaim CurrentLoadingCallbackClaim =>
            loadingCallback;

        internal static GJCommons.VoidDelegate BindLoadingCallback(
            GJCommons.VoidDelegate callback)
        {
            LocalHostNativeReadClaim claim = selectionDispatch;
            if (claim == null || callback == null)
                return callback;
            var wait = new PreBeginWait(claim, callback);
            PreBeginWait previous;
            lock (Sync)
            {
                previous = preBeginWait;
                preBeginWait = wait;
            }
            if (previous != null && !ReferenceEquals(previous, wait))
                RetirePreBeginWait(previous);
            return () =>
            {
                if (!IsPendingPreBeginWait(wait) ||
                    Time.realtimeSinceStartup >= wait.Deadline)
                {
                    RefusePreBeginWait(wait,
                        "The host loading callback did not start within 30 seconds.");
                    return;
                }
                if (!ClearPreBeginWait(wait)) return;
                if (!claim.TryClaimLoadingCallback())
                {
                    claim.RetireStale();
                    return;
                }
                Interlocked.Exchange(ref wait.State, 1);
                using (new CallbackScope(claim))
                    wait.Callback();
            };
        }

        internal static bool TryConsumeLoadCall(SaveSlotData slot,
            out LocalHostNativeReadClaim claim)
        {
            claim = currentCall;
            if (claim == null || !claim.TryClaimPlatformLoad(slot))
            {
                claim = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Told immediately after the bounded native binary decoder returns,
        /// before permit completion can inspect the decoded graph. The plugin
        /// binds the selected legacy source's passive baseline hook.
        /// Absent in source-linked test hosts that do not link this producer.
        /// </summary>
        internal static Action<LocalHostNativeReadClaim, byte[], GameSave> NativeDecodedRootObserver;

        /// <summary>
        /// Told, immediately before the game's completion runs, which exact bytes the native load decoded
        /// and published (the legacy conversion's hook, set by the plugin). Absent in the test hosts.
        /// </summary>
        internal static Action<LocalHostNativeReadClaim, byte[], GameSave> NativeLoadedObserver;

        /// <summary>
        /// A confirmed legacy conversion owns this exact original native read
        /// and must suppress its ordinary game completion. The consumer runs
        /// while the exact decoded roots and post-decode source are current.
        /// </summary>
        internal static Func<LocalHostNativeReadClaim, byte[], GameSave,
            bool> NativeConversionOnlyReadObserver;

        /// <summary>Completes or aborts a conversion handoff after root restore.</summary>
        internal static Action<LocalHostNativeReadClaim, bool, string>
            NativeConversionOnlyReadCompletedObserver;

        /// <summary>Handles a refused private conversion read before publication.</summary>
        internal static Func<LocalHostNativeReadClaim, string, bool>
            NativeConversionOnlyReadFailureObserver;

#if LOCAL_HOST_NATIVE_READ_TESTS
        internal static Action BeforeNativeRootPublicationTestHook;
#endif

        internal static void Begin(LocalHostNativeReadClaim claim,
            SaveSlotData slot, PlatformSpecific.OnGameLoadedDelegate completion)
        {
            if (claim == null || !ReferenceEquals(slot, claim.Slot) || completion == null)
                return;
            var operation = new PendingRead
            {
                Claim = claim,
                Completion = completion,
                Deadline = Time.realtimeSinceStartup + TimeoutSeconds,
                ReadStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp()
            };

            PendingRead previous;
            lock (Sync)
            {
                previous = pending;
                pending = operation;
            }
            if (previous != null && !ReferenceEquals(previous, operation))
                RetireStale(previous);

            try
            {
                if (!IsPendingReadCurrent(operation) || !claim.IsCurrent() ||
                    !IsPendingReadCurrent(operation))
                {
                    Refuse(operation,
                        "The selected host save changed or could not pass bounded native admission.");
                    return;
                }

                if (claim.NativeReadReceipt != null &&
                    !IsReceiptForClaim(claim.NativeReadReceipt, claim))
                {
                    Refuse(operation,
                        "The selected typed checkpoint could not bind its exact native source.");
                    return;
                }

                // Say what is happening before the first file or storage work.
                // The host's loading screen and every client then show real
                // work instead of a frozen "Loading" while the read runs.
                claim.LoadSync?.ReportWorldEntryPhase(
                    claim.NativeReadReceipt == null && claim.IsBinary
                        ? "Reading The Save File" : "Verifying The Save");
                NoteLoadTiming("host save begin: " +
                    ElapsedMilliseconds(operation.ReadStartedTicks) + "ms");

#if LOCAL_HOST_NATIVE_READ_TESTS
                // The portable suites own one deterministic native timer
                // callback: bind and read the small fixture inline there.
                if (claim.NativeReadReceipt != null &&
                    (!CheckpointNativeMaterializationStore.TryBindNativeReadSource(
                         claim.NativeReadReceipt,
                         out operation.NativeReadSource, out _) ||
                     operation.NativeReadSource == null ||
                     !operation.NativeReadSource.IsCurrent()))
                {
                    DisposePendingNativeSource(operation);
                    Refuse(operation,
                        "The selected typed checkpoint could not bind its exact native source.");
                    return;
                }
                if (!TryReadCapturedFile(operation) ||
                    !IsPendingReadCurrent(operation) || !claim.IsCurrent())
                {
                    Refuse(operation,
                        "The selected host save changed or could not pass bounded native admission.");
                    return;
                }
                Volatile.Write(ref operation.ReadState, 1);
                Interlocked.Exchange(ref operation.AdvanceScheduled, 1);
                NoteLoadTiming("host save read: " +
                    ElapsedMilliseconds(operation.ReadStartedTicks) + "ms");
                ScheduleAdvance(operation, StartDelaySeconds);
#else
                // Bind and read on a worker. A typed receipt reopen and its
                // exact committed read both perform storage IO; neither may
                // stop the loading screen. The main thread rechecks the claim
                // and the authoritative source custody before publication.
                if (!TryStartBackgroundSourceRead(operation))
                {
                    Refuse(operation,
                        "The selected host save changed or could not pass bounded native admission.");
                    return;
                }
                return;
#endif
            }
            catch (Exception ex)
            {
                Refuse(operation,
                    "The selected host save could not be read safely: " + ex.Message);
            }
        }

        private static bool TryStartBackgroundSourceRead(PendingRead operation)
        {
            LocalHostNativeReadClaim claim = operation?.Claim;
            if (claim == null || !IsPendingReadCurrent(operation) ||
                claim.FileLength < 1 ||
                claim.FileLength > NativeSaveBinaryPreflight.MaxBytes ||
                (claim.NativeReadReceipt == null && !File.Exists(claim.DataPath)))
                return false;
            operation.ReportsByteProgress = claim.NativeReadReceipt == null;
            try
            {
                ThreadPool.QueueUserWorkItem(ReadCapturedSourceInBackground,
                    operation);
                return true;
            }
            catch (Exception ex)
            {
                operation.ReadError = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Runs on a thread-pool thread. It reads only immutable captured
        /// fields and storage objects; it never touches Unity, Steam or the
        /// claim's live state. The main thread rechecks all of those before it
        /// continues the load.
        /// </summary>
        private static void ReadCapturedSourceInBackground(object state)
        {
            var operation = (PendingRead)state;
            if (operation == null) return;
            CheckpointNativeMaterializationReadSource ownedSource = null;
            try
            {
                LocalHostNativeReadClaim claim = operation.Claim;
                long expectedLength = claim.FileLength;
                long readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                if (claim.NativeReadReceipt != null)
                {
                    Volatile.Write(ref operation.BackgroundPhase,
                        "Opening The World Checkpoint");
                    if (!CheckpointNativeMaterializationStore.TryBindNativeReadSource(
                            claim.NativeReadReceipt, out ownedSource, out _) ||
                        ownedSource == null || !ownedSource.IsCurrent())
                    {
                        FailBackgroundSourceRead(operation, ref ownedSource,
                            "the selected typed checkpoint could not bind its exact native source");
                        return;
                    }
                    operation.BindMilliseconds = ElapsedMilliseconds(readStarted);
                    if (Volatile.Read(ref operation.CancelRead) != 0)
                    {
                        DisposeBackgroundSource(ref ownedSource);
                        return;
                    }
                    Volatile.Write(ref operation.BackgroundPhase,
                        "Reading The World Checkpoint");
                    readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (!ownedSource.TryReadNativeData(out byte[] committedBytes) ||
                        committedBytes == null ||
                        committedBytes.LongLength != expectedLength)
                    {
                        FailBackgroundSourceRead(operation, ref ownedSource,
                            "the selected typed checkpoint could not read its exact native data");
                        return;
                    }
                    operation.ReadMilliseconds = ElapsedMilliseconds(readStarted);
                    operation.Bytes = committedBytes;
                    PublishBackgroundBytes(operation, ref ownedSource);
                    return;
                }

                string path = claim.DataPath;
                var before = new FileInfo(path);
                if (!before.Exists || before.Length != expectedLength ||
                    before.LastWriteTimeUtc.Ticks != claim.FileWriteTicks)
                {
                    FailBackgroundSourceRead(operation, ref ownedSource,
                        "the selected host save changed before it could be read");
                    return;
                }

                byte[] candidate = new byte[(int)expectedLength];
                using (var stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 65536,
                    FileOptions.SequentialScan))
                {
                    if (stream.Length != candidate.Length)
                    {
                        FailBackgroundSourceRead(operation, ref ownedSource,
                            "the selected host save changed size while it was opened");
                        return;
                    }
                    int offset = 0;
                    while (offset < candidate.Length)
                    {
                        int count = stream.Read(candidate, offset,
                            Math.Min(65536, candidate.Length - offset));
                        if (count <= 0)
                        {
                            FailBackgroundSourceRead(operation, ref ownedSource,
                                "the selected host save ended before its captured length");
                            return;
                        }
                        offset += count;
                        Interlocked.Exchange(ref operation.ReadBytesDone, offset);
                    }
                    if (stream.ReadByte() != -1)
                    {
                        FailBackgroundSourceRead(operation, ref ownedSource,
                            "the selected host save grew past its captured length");
                        return;
                    }
                }

                var after = new FileInfo(path);
                if (!after.Exists || after.Length != candidate.Length ||
                    after.LastWriteTimeUtc.Ticks != claim.FileWriteTicks)
                {
                    FailBackgroundSourceRead(operation, ref ownedSource,
                        "the selected host save changed while it was read");
                    return;
                }

                operation.ReadMilliseconds = ElapsedMilliseconds(readStarted);
                operation.Bytes = candidate;
                PublishBackgroundBytes(operation, ref ownedSource);
            }
            catch (Exception ex)
            {
                FailBackgroundSourceRead(operation, ref ownedSource, ex.Message);
            }
        }

        private static void PublishBackgroundBytes(PendingRead operation,
            ref CheckpointNativeMaterializationReadSource source)
        {
            if (source != null)
            {
                operation.NativeReadSource = source;
                source = null;
            }
            Interlocked.Exchange(ref operation.ReadBytesDone,
                operation.Claim.FileLength);
            Volatile.Write(ref operation.ReadState, 1);
            if (Volatile.Read(ref operation.CancelRead) == 0) return;
            // The main thread retired the operation while this worker was
            // publishing. Withdraw its source so nothing is leaked; a racing
            // main-thread disposal is harmless because Dispose is idempotent.
            CheckpointNativeMaterializationReadSource owned =
                Interlocked.Exchange(ref operation.NativeReadSource, null);
            owned?.Dispose();
        }

        private static void DisposeBackgroundSource(
            ref CheckpointNativeMaterializationReadSource source)
        {
            CheckpointNativeMaterializationReadSource owned = source;
            source = null;
            owned?.Dispose();
        }

        private static void FailBackgroundSourceRead(PendingRead operation,
            ref CheckpointNativeMaterializationReadSource source, string error)
        {
            DisposeBackgroundSource(ref source);
            FailBackgroundRead(operation, error);
        }

        private static void FailBackgroundRead(PendingRead operation, string error)
        {
            operation.ReadError = error;
            Volatile.Write(ref operation.ReadState, 2);
        }

        internal static void Update()
        {
            PreBeginWait callbackWait;
            lock (Sync) callbackWait = preBeginWait;
            if (callbackWait != null &&
                Time.realtimeSinceStartup >= callbackWait.Deadline)
                RefusePreBeginWait(callbackWait,
                    "The host loading callback did not start within 30 seconds.");

            PendingRead operation;
            lock (Sync) operation = pending;
            if (operation != null && Time.realtimeSinceStartup >= operation.Deadline)
                Refuse(operation,
                    "The local host native save read did not finish within 30 seconds.");
            else if (operation != null)
                PumpPendingRead(operation);

            UpdateNativePostDecodeContinuation();
        }

        /// <summary>
        /// Main-thread continuation of the background file read. It shows live
        /// progress while bytes arrive, then releases the staged decode only
        /// after every captured identity is rechecked.
        /// </summary>
        private static void PumpPendingRead(PendingRead operation)
        {
            int readState = Volatile.Read(ref operation.ReadState);
            if (readState == 0)
            {
                ReportReadProgress(operation);
                return;
            }
            if (readState == 2)
            {
                Refuse(operation,
                    "The selected host save could not be read safely: " +
                    (operation.ReadError ?? "unknown read failure"));
                return;
            }
            if (Interlocked.CompareExchange(ref operation.AdvanceScheduled, 1, 0) != 0)
                return;
            if (!IsPendingReadCurrent(operation) || !operation.Claim.IsCurrent())
            {
                if (!operation.Claim.IsCurrent())
                    RetireStale(operation);
                else
                    Refuse(operation,
                        "The selected host save changed or could not pass bounded native admission.");
                return;
            }

            NoteLoadTiming("host save file read: " +
                ElapsedMilliseconds(operation.ReadStartedTicks) + "ms" +
                (operation.BindMilliseconds > 0L
                    ? " (bind " + operation.BindMilliseconds + "ms)" : string.Empty) +
                (operation.ReadMilliseconds > 0L
                    ? " (read " + operation.ReadMilliseconds + "ms)" : string.Empty));
            operation.Claim.LoadSync?.ReportWorldEntryPhase("Verifying The Save");
            ScheduleAdvance(operation, StageDelaySeconds);
        }

        private static void ReportReadProgress(PendingRead operation)
        {
            string backgroundPhase = Volatile.Read(ref operation.BackgroundPhase);
            if (!string.IsNullOrEmpty(backgroundPhase) &&
                !string.Equals(backgroundPhase,
                    operation.LastPublishedBackgroundPhase, StringComparison.Ordinal))
            {
                operation.LastPublishedBackgroundPhase = backgroundPhase;
                operation.Claim.LoadSync?.ReportWorldEntryPhase(backgroundPhase);
            }
            if (!operation.ReportsByteProgress) return;
            float now = Time.realtimeSinceStartup;
            if (now < operation.NextProgressReportAt) return;
            operation.NextProgressReportAt = now + ReadProgressIntervalSeconds;
            long total = operation.Claim?.FileLength ?? 0L;
            if (total < 1L) return;
            long done = Interlocked.Read(ref operation.ReadBytesDone);
            if (done < 0L) done = 0L;
            if (done > total) done = total;
            operation.Claim.LoadSync?.ReportWorldEntryPhase(
                "Reading The Save File (" +
                (done / 1048576.0).ToString("0.0",
                    System.Globalization.CultureInfo.InvariantCulture) + " Of " +
                (total / 1048576.0).ToString("0.0",
                    System.Globalization.CultureInfo.InvariantCulture) + " MB)");
        }

        private static bool TryReadCapturedFile(PendingRead operation)
        {
            LocalHostNativeReadClaim claim = operation.Claim;
            if (!IsPendingReadCurrent(operation) || claim.FileLength < 1 ||
                claim.FileLength > NativeSaveBinaryPreflight.MaxBytes ||
                (operation.NativeReadSource == null && !File.Exists(claim.DataPath)))
                return false;

            if (operation.NativeReadSource != null)
            {
                if (!operation.NativeReadSource.IsCurrent() ||
                    !operation.NativeReadSource.TryReadNativeData(out byte[] committedBytes) ||
                    committedBytes == null || committedBytes.LongLength != claim.FileLength ||
                    !operation.NativeReadSource.IsCurrent() ||
                    !IsPendingReadCurrent(operation))
                    return false;
                operation.Bytes = committedBytes;
                return true;
            }

            var before = new FileInfo(claim.DataPath);
            if (!before.Exists || before.Length != claim.FileLength ||
                before.LastWriteTimeUtc.Ticks != claim.FileWriteTicks)
                return false;

            byte[] candidate = new byte[(int)claim.FileLength];
            using (var stream = new FileStream(claim.DataPath, FileMode.Open,
                FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
            {
                if (stream.Length != candidate.Length) return false;
                int offset = 0;
                while (offset < candidate.Length)
                {
                    // This read runs synchronously on the main thread, so no
                    // callback-capable code can retire the claim while it
                    // proceeds. Rechecking the whole claim per 64 KB chunk was
                    // the multi-second cost of this call; the exact identity
                    // checks before and after the read remain.
                    int count = stream.Read(candidate, offset,
                        Math.Min(65536, candidate.Length - offset));
                    if (count <= 0) return false;
                    offset += count;
                }
                if (stream.ReadByte() != -1 || !IsPendingReadCurrent(operation)) return false;
            }

            var after = new FileInfo(claim.DataPath);
            if (!after.Exists || after.Length != candidate.Length ||
                after.LastWriteTimeUtc.Ticks != claim.FileWriteTicks ||
                !IsPendingReadCurrent(operation))
                return false;
            operation.Bytes = candidate;
            return true;
        }

        private static bool IsPendingReadCurrent(PendingRead operation)
        {
            if (operation == null || Time.realtimeSinceStartup >= operation.Deadline ||
                operation.Claim == null)
                return false;
            lock (Sync)
                if (!ReferenceEquals(pending, operation)) return false;
            return operation.Claim.IsPassiveCurrent();
        }

        private static bool IsPendingReadPassiveForPublication(PendingRead operation)
        {
            if (operation == null || Time.realtimeSinceStartup >= operation.Deadline ||
                operation.Claim == null || !OwnsPendingRead(operation))
                return false;
            return operation.Claim.IsPassiveCurrentForPublication();
        }

        private static bool IsPostDecodeSourcePassiveForPublication(
            PendingRead operation, PostDecodeSource source, GameSave decoded,
            TypedCheckpointCustody admittedTypedCheckpoint,
            CheckpointNativeMaterializationReadSource admittedNativeReadSource,
            PostDecodeSource activeSourceBeforeStart)
        {
            if (operation?.Claim == null || operation.NativeReadSource != null)
                return false;
            if (source == null)
                return operation.Claim.NativeReadReceipt == null &&
                    admittedTypedCheckpoint == null && admittedNativeReadSource == null &&
                    ReferenceEquals(activePostDecodeSource, activeSourceBeforeStart);
            if (!ReferenceEquals(activePostDecodeSource, source)) return false;
            return ReferenceEquals(source.Claim, operation.Claim) &&
                source.IsPassivePublicationCustodyCurrent(decoded,
                    admittedTypedCheckpoint, admittedNativeReadSource);
        }

        private static void TransferNativeReadSource(PendingRead operation,
            PostDecodeSource source)
        {
            if (operation == null || source == null ||
                !ReferenceEquals(operation.NativeReadSource, source.NativeReadSource))
                throw new InvalidOperationException(
                    "the exact selected native source could not transfer to its post-decode owner");
            operation.NativeReadSource = null;
        }

        private static bool IsReceiptForClaim(
            CheckpointNativeMaterializationReadReceipt receipt,
            LocalHostNativeReadClaim claim)
        {
            if (receipt == null || claim == null ||
                !string.Equals(receipt.Basename, claim.Filename,
                    StringComparison.Ordinal)) return false;
            try
            {
                string receiptFolder = Path.GetFullPath(receipt.FolderPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string claimFolder = Path.GetFullPath(claim.Folder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(receiptFolder, claimFolder, comparison) &&
                    string.Equals(Path.GetFullPath(Path.Combine(receipt.FolderPath,
                            receipt.Basename + ".dat")),
                        Path.GetFullPath(claim.DataPath), comparison);
            }
            catch { return false; }
        }

        private static void ScheduleNextStage(PendingRead operation)
        {
#if LOCAL_HOST_NATIVE_READ_TESTS
            // The portable suites drive one native timer callback and assert
            // the whole bounded read inside it; keep every stage in that call.
            Advance(operation);
#else
            ScheduleAdvance(operation, StageDelaySeconds);
#endif
        }

        private static void Advance(PendingRead operation)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(pending, operation)) return;
            }
            if (!operation.ActiveSourceCaptured)
            {
                operation.ActiveSourceBeforeStart = activePostDecodeSource;
                operation.ActiveSourceCaptured = true;
            }
            if (!IsPendingReadCurrent(operation) || !operation.Claim.IsCurrent() ||
                (operation.NativeReadSource != null &&
                 !operation.NativeReadSource.IsSourceLifetimeCurrent()))
            {
                if (!operation.Claim.IsCurrent())
                {
                    RetireStale(operation);
                    return;
                }
                Refuse(operation,
                    "The selected host load changed before native decoding.");
                return;
            }

            switch (operation.Stage)
            {
                case ReadStage.Preflight:
                    AdvancePreflight(operation);
                    return;
                case ReadStage.Decode:
                    AdvanceDecode(operation);
                    return;
                default:
                    AdvanceAdmissionAndPublication(operation);
                    return;
            }
        }

        /// <summary>
        /// Stage one: the bounded native preflight. It owns the process-wide
        /// decode permit until the staged decode consumes it on the next frame.
        /// </summary>
        private static void AdvancePreflight(PendingRead operation)
        {
            NativeSaveDecodePermit permit = null;
            string failure = null;
            long startedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (operation.Claim.IsBinary)
                {
                    NativeSaveBinaryPreflight.Profile profile = null;
                    string preflightError = null;
                    if (!NativeSaveDecodePermit.TryBegin(operation.Bytes,
                            () => IsPendingReadCurrent(operation),
                            () => NativeSaveIngressProfile.TryGetBinaryProfile(
                                out profile, out preflightError) &&
                                NativeSaveBinaryPreflight.TryValidate(
                                    operation.Bytes, profile, out preflightError),
                            out permit, out string permitError))
                        throw new InvalidDataException(string.IsNullOrEmpty(preflightError)
                            ? permitError : preflightError);
                }
                else
                {
                    if (!TryDecodeJson(operation.Bytes, out string json,
                            out string jsonError))
                        throw new InvalidDataException(jsonError);
                    operation.Json = json;
                    NativeSaveBinaryPreflight.TypeShape shape = null;
                    string preflightError = null;
                    if (!NativeSaveDecodePermit.TryBegin(json,
                            () => IsPendingReadCurrent(operation),
                            () => NativeSaveIngressProfile.TryGetLegacyJsonShape(
                                out shape, out preflightError) &&
                                NativeSaveJsonPreflight.TryValidate(
                                    json, shape, out preflightError),
                            out permit, out string permitError))
                        throw new InvalidDataException(string.IsNullOrEmpty(preflightError)
                            ? permitError : preflightError);
                }
            }
            catch (Exception ex)
            {
                failure = "The selected host save could not pass bounded native admission: " +
                    ex.Message;
            }

            if (!string.IsNullOrEmpty(failure))
            {
                permit?.Dispose();
                Refuse(operation, failure);
                return;
            }

            operation.Permit = permit;
            operation.Stage = ReadStage.Decode;
            NoteLoadTiming("host save preflight: " +
                ElapsedMilliseconds(startedTicks) + "ms");
            operation.Claim.LoadSync?.ReportWorldEntryPhase("Reading The World Data");
            ScheduleNextStage(operation);
        }

        /// <summary>Stage two: the native decode itself, on the main thread.</summary>
        private static void AdvanceDecode(PendingRead operation)
        {
            GameSave decoded = null;
            string failure = null;
            long startedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (operation.Claim.IsBinary)
                {
                    decoded = GameSave.FromBinary(operation.Bytes);
                    if (decoded != null)
                        NativeDecodedRootObserver?.Invoke(
                            operation.Claim, operation.Bytes, decoded);
                }
                else
                {
                    decoded = GameSave.FromJSON(operation.Json);
                }
                if (decoded == null)
                    throw new InvalidDataException(
                        "the native decoder returned no save");
            }
            catch (Exception ex)
            {
                failure = "The selected host save could not pass bounded native admission: " +
                    ex.Message;
            }

            if (!string.IsNullOrEmpty(failure))
            {
                Refuse(operation, failure);
                return;
            }

            operation.Decoded = decoded;
            operation.Stage = ReadStage.Admission;
            NoteLoadTiming("host save decode: " +
                ElapsedMilliseconds(startedTicks) + "ms");
            operation.Claim.LoadSync?.ReportWorldEntryPhase("Preparing The World");
            ScheduleNextStage(operation);
        }

        /// <summary>
        /// Stage three: whole-graph admission and publication. The permit is
        /// closed before any post-decode source is bound.
        /// </summary>
        private static void AdvanceAdmissionAndPublication(PendingRead operation)
        {
            GameSave decoded = operation.Decoded;
            NativeSaveDecodePermit permit = operation.Permit;
            PostDecodeSource postDecodeSource = null;
            string failure = null;
            long startedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                string completionError = null;
                if (decoded == null || permit == null ||
                    !permit.TryComplete(decoded, out completionError) ||
                    !CampaignSaveManifestPatches.CanUseSave(decoded) ||
                    !IsPendingReadCurrent(operation) || !operation.Claim.IsCurrent())
                    throw new InvalidDataException(string.IsNullOrEmpty(completionError)
                        ? "decoded host save failed full graph admission" : completionError);
                if (operation.NativeReadSource != null &&
                    !operation.NativeReadSource.IsCurrent())
                    throw new InvalidDataException(
                        "the selected typed checkpoint source changed during native decoding");
            }
            catch (Exception ex)
            {
                failure = "The selected host save could not pass bounded native admission: " +
                    ex.Message;
            }
            finally
            {
                operation.Permit = null;
                permit?.Dispose();
            }
            NoteLoadTiming("host save admission: " +
                ElapsedMilliseconds(startedTicks) + "ms");

            // Every synchronized attempt must own the exact native map/startup
            // callback before publication. If the installed closure contract is
            // absent or unsupported, CreatePostDecodeSource returns null and
            // this load is refused below; never continue through a permissive
            // vanilla completion path.
            if (string.IsNullOrEmpty(failure) && decoded != null &&
                (operation.Claim.Attempt != null || operation.NativeReadSource != null))
            {
                postDecodeSource = CreatePostDecodeSource(operation, decoded);
                if (postDecodeSource == null)
                    failure = "The admitted host load could not bind its exact native completion callback.";
                else if (operation.NativeReadSource == null)
                    InstallPostDecodeSource(postDecodeSource);
            }

            if (string.IsNullOrEmpty(failure) && operation.NativeReadSource != null)
            {
                // Required-route classification is established before typed
                // reads. A mapped modern slot cannot continue through the
                // conservative native-import path if its exact admission fails.
                if (postDecodeSource == null)
                {
                    MarkTypedCheckpointRequired(decoded);
                    failure = "The selected typed checkpoint has no exact post-decode source.";
                }
                else
                {
                    TransferNativeReadSource(operation, postDecodeSource);
                    InstallPostDecodeSource(postDecodeSource);
                    if (!IsPendingReadCurrent(operation) ||
                        !postDecodeSource.NativeReadSource.IsCurrent() ||
                        !postDecodeSource.IsSourceCurrent(decoded))
                    {
                        failure = "The selected typed checkpoint source changed before whole-checkpoint admission.";
                    }
                    else if (!TryAdmitSelectedTypedCheckpointBeforeMapRestore(
                            postDecodeSource.NativeReadSource.SourceSnapshot, decoded,
                            out _, out TypedCheckpointAdmissionFailure admissionFailure))
                    {
                        failure = "The selected typed checkpoint failed exact whole-checkpoint admission (" +
                            admissionFailure + ").";
                    }
                    else if (!postDecodeSource.NativeReadSource.IsCurrent() ||
                        !postDecodeSource.IsSourceCurrent(decoded))
                    {
                        failure = "The selected typed checkpoint changed during whole-checkpoint admission.";
                    }
                }
            }

            if (!string.IsNullOrEmpty(failure))
            {
                if (postDecodeSource != null &&
                    ReferenceEquals(ActivePostDecodeSource, postDecodeSource))
                    RetireUnpublishedPostDecodeSource(postDecodeSource);
                Refuse(operation, failure);
                return;
            }

            TypedCheckpointCustody admittedTypedCheckpoint = postDecodeSource?.TypedCheckpoint;
            CheckpointNativeMaterializationReadSource admittedNativeReadSource =
                postDecodeSource?.NativeReadSource;
            CheckpointNativeMaterializationFinalAdmissionLease finalAdmissionLease = null;
            bool finalAdmissionAcquired = operation.Claim.NativeReadReceipt == null
                ? admittedNativeReadSource == null && admittedTypedCheckpoint == null
                : admittedNativeReadSource != null &&
                    ReferenceEquals(postDecodeSource?.NativeReadSource,
                        admittedNativeReadSource) &&
                    ReferenceEquals(admittedNativeReadSource.Receipt,
                        operation.Claim.NativeReadReceipt) &&
                    admittedNativeReadSource.TryAcquireFinalAdmissionLease(
                        out finalAdmissionLease) && finalAdmissionLease != null;
            if (!finalAdmissionAcquired)
            {
                finalAdmissionLease?.Dispose();
                if (postDecodeSource != null &&
                    ReferenceEquals(ActivePostDecodeSource, postDecodeSource))
                    RetireUnpublishedPostDecodeSource(postDecodeSource);
                Refuse(operation,
                    "The selected checkpoint lost final storage admission before publication.");
                return;
            }

            bool publicationBegan = operation.Claim.TryBeginPublication(
                () => operation.Claim.IsCurrent() &&
                    (finalAdmissionLease == null || finalAdmissionLease.IsCurrent()),
                () => IsPendingReadPassiveForPublication(operation) &&
                    IsPostDecodeSourcePassiveForPublication(operation,
                        postDecodeSource, decoded, admittedTypedCheckpoint,
                        admittedNativeReadSource,
                        operation.ActiveSourceBeforeStart) &&
                    (finalAdmissionLease == null ||
                        finalAdmissionLease.IsCustodyCurrent() &&
                        finalAdmissionLease.IsSourceLifetimeCurrent()));
            if (!publicationBegan)
            {
                finalAdmissionLease?.Dispose();
                if (postDecodeSource != null &&
                    ReferenceEquals(ActivePostDecodeSource, postDecodeSource))
                    RetireUnpublishedPostDecodeSource(postDecodeSource);
                Refuse(operation,
                    "The selected host load lost ownership before publication.");
                return;
            }

            if (!ClearPending(operation))
            {
                finalAdmissionLease?.Dispose();
                if (postDecodeSource != null &&
                    ReferenceEquals(ActivePostDecodeSource, postDecodeSource))
                    RetireUnpublishedPostDecodeSource(postDecodeSource);
                operation.Claim.RetireStale();
                return;
            }
            // No callback-capable operation separates this final captured-root
            // check from native publication. The exact captured callback owns
            // all later map loading and startup work.
            bool publishedRoots = false;
            try
            {
#if LOCAL_HOST_NATIVE_READ_TESTS
                BeforeNativeRootPublicationTestHook?.Invoke();
#endif
                operation.Claim.Slot.linked_save = decoded;
                operation.Claim.Game.save_slot = operation.Claim.Slot;
                publishedRoots = true;
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning(
                    "[LocalHostSave] Native load root publication threw: " + ex.Message); }
                catch { }
            }
            finally
            {
                finalAdmissionLease?.Dispose();
                finalAdmissionLease = null;
            }
            bool privateConversionRead = TryCapturePrivateConversionCycle(
                operation.Claim, postDecodeSource, out object privateConversionCycle);
            if (publishedRoots)
            {
                try
                {
                    // A38/L4: tells the legacy conversion which exact bytes were just decoded. The
                    // observer returns at once with the conversion switch off; a fault there never
                    // reaches the load. Keep its failure isolated from the captured game completion.
                    NativeLoadedObserver?.Invoke(operation.Claim, operation.Bytes, decoded);
                }
                catch (Exception ex)
                {
                    try { CoopMod.Logger.LogWarning(
                        "[LocalHostSave] Native-load observer failed: " + ex.Message); }
                    catch { }
                }
                bool conversionOnly = privateConversionRead;
                try
                {
                    conversionOnly |= NativeConversionOnlyReadObserver?.Invoke(
                        operation.Claim, operation.Bytes, decoded) == true;
                }
                catch (Exception ex)
                {
                    try { CoopMod.Logger.LogWarning(
                        "[LocalHostSave] Conversion-only read observer failed: " + ex.Message); }
                    catch { }
                }

                if (conversionOnly)
                {
                    bool restored = TryRestoreAndRetireConversionOnlySource(
                        operation, postDecodeSource, decoded,
                        out string refusal);
                    if (privateConversionRead)
                        RetireExactPrivateConversionCycle(operation.Claim,
                            privateConversionCycle);
                    try
                    {
                        NativeConversionOnlyReadCompletedObserver?.Invoke(
                            operation.Claim, restored, refusal);
                    }
                    catch (Exception ex)
                    {
                        try { CoopMod.Logger.LogWarning(
                            "[LocalHostSave] Conversion-only handoff failed: " + ex.Message); }
                        catch { }
                    }
                }
                else
                {
                    try
                    {
                        // RestoreScene runs synchronously in the callback the
                        // completion schedules next. Publish this now so the
                        // host's own screen shows real work during that frame.
                        operation.Claim.LoadSync?.ReportWorldEntryPhase(
                            "Building The World");
                        using (new PostDecodeCompletionScope(postDecodeSource))
                            operation.Completion(decoded);
                    }
                    catch (Exception ex)
                    {
                        try { CoopMod.Logger.LogWarning(
                            "[LocalHostSave] Captured native completion threw: " + ex.Message); }
                        catch { }
                    }
                }
            }
            else if (privateConversionRead)
            {
                bool restored = TryRestoreAndRetireConversionOnlySource(
                    operation, postDecodeSource, decoded,
                    out string refusal);
                RetireExactPrivateConversionCycle(operation.Claim,
                    privateConversionCycle);
                string reason = restored
                    ? "the confirmed original save could not be published for conversion"
                    : (refusal ?? "the confirmed original read lost its exact roots");
                if (!HandleConversionOnlyReadFailure(operation.Claim, reason))
                {
                    try
                    {
                        NativeConversionOnlyReadCompletedObserver?.Invoke(
                            operation.Claim, restored, reason);
                    }
                    catch (Exception ex)
                    {
                        try { CoopMod.Logger.LogWarning(
                            "[LocalHostSave] Conversion-only refusal handoff failed: " +
                            ex.Message); }
                        catch { }
                    }
                }
            }

            // A private conversion cycle is not a world start. If its UI
            // continuation failed, was absent, or became stale, retire only
            // the exact captured cycle/attempt still owned here. A successor
            // ordinary attempt has a different object identity and is untouched.
            if (privateConversionRead)
                RetireExactPrivateConversionCycle(operation.Claim,
                    privateConversionCycle);
            SaveSystemPatches.CompleteLocalHostStart(operation.Claim);
        }

        private static bool TryDecodeJson(byte[] bytes, out string json, out string error)
        {
            json = null;
            error = "legacy native JSON bytes are absent or exceed their strict UTF-8 bounds";
            if (bytes == null || bytes.Length == 0 ||
                bytes.Length > NativeSaveBinaryPreflight.MaxBytes) return false;
            int offset = bytes.Length >= 3 && bytes[0] == 0xef &&
                bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            try
            {
                json = new UTF8Encoding(false, true).GetString(bytes, offset,
                    bytes.Length - offset);
                if (string.IsNullOrEmpty(json) ||
                    Encoding.UTF8.GetByteCount(json) > NativeSaveBinaryPreflight.MaxBytes)
                {
                    json = null;
                    return false;
                }
                error = string.Empty;
                return true;
            }
            catch (DecoderFallbackException)
            {
                error = "legacy native JSON is not strict UTF-8";
                return false;
            }
        }

        private static void Refuse(PendingRead operation, string reason)
        {
            LocalHostNativeReadClaim claim = operation?.Claim;
            if (claim == null) return;
            if (!OwnsPendingRead(operation))
            {
                DisposePendingNativeSource(operation);
                claim.RetireStale();
                return;
            }
            if (!claim.IsCurrent())
            {
                RetireStale(operation);
                return;
            }
            if (!ClearPending(operation))
            {
                DisposePendingNativeSource(operation);
                RetireStale(operation);
                return;
            }
            DisposePendingNativeSource(operation);
            bool privateConversionRead = TryCapturePrivateConversionCycle(
                claim, ActivePostDecodeSource, out object privateConversionCycle);
            bool handledConversionFailure = HandleConversionOnlyReadFailure(
                claim, reason);
            if (handledConversionFailure || privateConversionRead)
            {
                if (privateConversionRead)
                    RetireExactPrivateConversionCycle(claim,
                        privateConversionCycle);
                claim.RetireStale();
                SaveSystemPatches.CompleteLocalHostStart(claim);
                return;
            }
            if (!claim.TryRetireCurrentForRecovery())
            {
                claim.RetireStale();
                return;
            }
            SaveSystemPatches.ReportLocalHostNativeReadRefusal(claim, reason);
        }

        private static bool HandleConversionOnlyReadFailure(
            LocalHostNativeReadClaim claim, string reason)
        {
            try
            {
                return NativeConversionOnlyReadFailureObserver?.Invoke(
                    claim, reason) == true;
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning(
                    "[LocalHostSave] Conversion-only refusal handler failed: " +
                    ex.Message); }
                catch { }
                return false;
            }
        }

        private static bool OwnsPendingRead(PendingRead operation)
        {
            lock (Sync)
                return ReferenceEquals(pending, operation);
        }

        private static bool ClearPending(PendingRead operation)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(pending, operation)) return false;
                pending = null;
                return true;
            }
        }

        private static void RetireStale(PendingRead operation)
        {
            if (operation == null) return;
            DisposePendingNativeSource(operation);
            operation.Claim.RetireStale();
            ClearPending(operation);
        }

        private static void DisposePendingNativeSource(PendingRead operation)
        {
            if (operation == null) return;
            // A worker still binding or reading owns its not-yet-published
            // source and retires it itself when it observes this flag.
            Volatile.Write(ref operation.CancelRead, 1);
            NativeSaveDecodePermit permit = operation.Permit;
            operation.Permit = null;
            permit?.Dispose();
            CheckpointNativeMaterializationReadSource source =
                operation.NativeReadSource;
            operation.NativeReadSource = null;
            source?.Dispose();
        }

        private static bool IsPendingPreBeginWait(PreBeginWait wait)
        {
            if (wait == null || Volatile.Read(ref wait.State) != 0 ||
                Time.realtimeSinceStartup >= wait.Deadline) return false;
            lock (Sync) return ReferenceEquals(preBeginWait, wait);
        }

        private static bool ClearPreBeginWait(PreBeginWait wait)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(preBeginWait, wait) ||
                    Interlocked.CompareExchange(ref wait.State, 2, 0) != 0)
                    return false;
                preBeginWait = null;
                return true;
            }
        }

        private static void RefusePreBeginWait(PreBeginWait wait, string reason)
        {
            if (wait == null || !ClearPreBeginWait(wait)) return;
            LocalHostNativeReadClaim claim = wait.Claim;
            if (!claim.IsCurrent())
            {
                claim.RetireStale();
                return;
            }
            bool privateConversionRead = TryCapturePrivateConversionCycle(
                claim, ActivePostDecodeSource, out object privateConversionCycle);
            bool handledConversionFailure = HandleConversionOnlyReadFailure(
                claim, reason);
            if (handledConversionFailure || privateConversionRead)
            {
                if (privateConversionRead)
                    RetireExactPrivateConversionCycle(claim,
                        privateConversionCycle);
                claim.RetireStale();
                SaveSystemPatches.CompleteLocalHostStart(claim);
                return;
            }
            if (!claim.TryRetireCurrentForRecovery())
            {
                claim.RetireStale();
                return;
            }
            SaveSystemPatches.ReportLocalHostNativeReadRefusal(claim, reason);
        }

        private static void RetirePreBeginWait(PreBeginWait wait)
        {
            if (wait == null) return;
            lock (Sync)
            {
                if (ReferenceEquals(preBeginWait, wait)) preBeginWait = null;
                Interlocked.CompareExchange(ref wait.State, 2, 0);
            }
            wait.Claim.RetireStale();
        }
    }
}
