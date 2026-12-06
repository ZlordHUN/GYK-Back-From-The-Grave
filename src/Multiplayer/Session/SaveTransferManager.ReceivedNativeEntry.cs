using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        private static ReceivedCheckpointEntryOwner activeReceivedNativeEntry;
        private static readonly object receivedEntryCleanupOwnersSync = new object();
        private static readonly ConditionalWeakTable<GameSave,
            ReceivedNativeEntryCleanupOwner> receivedEntryCleanupOwners =
                new ConditionalWeakTable<GameSave, ReceivedNativeEntryCleanupOwner>();

        private sealed class ReceivedNativeEntryCleanupOwner
        {
            internal readonly ReceivedCheckpointEntryOwner Owner;
            internal readonly GameSave Save;

            internal ReceivedNativeEntryCleanupOwner(
                ReceivedCheckpointEntryOwner owner, GameSave save)
            {
                Owner = owner;
                Save = save;
            }
        }
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
        internal static Action BeforeReceivedTypedMaterializationPublishForTest;
#endif

        /// <summary>
        /// The actual worker-materialization completion is the only entry to
        /// this native route. The token has a private constructor and is minted
        /// by the receiver completion consumer after its final storage fence.
        /// </summary>
        private static partial void BeginReceivedNativeEntry(
            ReceivedTypedEntryMaterialization exactMaterialization)
        {
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            ReceivedNativeEntryBeginCountForTest++;
            LastReceivedNativeEntryForTest = exactMaterialization;
#endif
            exactMaterialization?.BeginNativeEntry();
        }

        internal static bool IsReceivedTypedMaterializationCurrent(
            ReceivedTypedEntryMaterialization exactMaterialization)
        {
            return exactMaterialization?.IsNativeMaterializationCurrent() == true;
        }

        internal static bool IsReceivedTypedMaterializationPublished(
            ReceivedTypedEntryMaterialization exactMaterialization)
        {
#if CHECKPOINT_TRANSFER_RUNTIME_TESTS
            Action beforePublishCheck = BeforeReceivedTypedMaterializationPublishForTest;
            BeforeReceivedTypedMaterializationPublishForTest = null;
            beforePublishCheck?.Invoke();
#endif
            return exactMaterialization?.IsNativeMaterializationPublished() == true;
        }

#if NATIVE_BOOTSTRAP_H2_INTEGRATION_TEST
        // Stands in for an exact received native entry that admitted this
        // binding's load; the entrant fixture has no native reader.
        internal static INativeBootstrapEntrantH2Binding AdmittedBootstrapForTest;
#endif

        /// <summary>
        /// The bound entrant's native entry has handed the load to the native
        /// reader: from here its received native-read owner, not the entrant
        /// route, holds failure custody.
        /// </summary>
        internal static bool IsBootstrapNativeLoadAdmitted(
            INativeBootstrapEntrantH2Binding binding)
        {
#if NATIVE_BOOTSTRAP_H2_INTEGRATION_TEST
            if (binding != null && ReferenceEquals(AdmittedBootstrapForTest, binding))
                return true;
#endif
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            return binding != null && owner != null &&
                owner.IsNativeLoadAdmittedFor(binding);
        }

        internal static bool IsReceivedNativeEntryCurrentForExactSave(
            GameSave exactSave)
        {
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            return owner != null &&
                owner.IsCurrentReceivedNativeEntryForExactSave(exactSave);
        }

        /// <summary>
        /// The authenticated member's received campaign slot is not present in
        /// the host's save-discovery table. Resolve its typed status through the
        /// exact live receiver owner and native slot instead. This answer is
        /// intentionally uncached so a replacement slot or world-entry session
        /// cannot inherit the prior character's grant policy.
        /// </summary>
        internal static bool IsCurrentReceivedTypedCampaignSlot(
            MainGame exactGame, GameSave exactSave, SaveSlotData exactSlot)
        {
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            return owner != null && owner.IsCurrentReceivedTypedCampaignSlot(
                exactGame, exactSave, exactSlot);
        }

        /// <summary>
        /// Captures the exact received-entry owner for rejection cleanup. This
        /// is only an ownership token: it does not admit a read, installed
        /// character, or world. It lets cleanup distinguish a stale received
        /// save from a successor attempt even after the latter replaced the
        /// transport and loading-cycle globals.
        /// </summary>
        internal static object CaptureReceivedNativeEntryCleanupOwner(
            GameSave exactSave)
        {
            if (exactSave == null) return null;
            lock (receivedEntryCleanupOwnersSync)
                return receivedEntryCleanupOwners.TryGetValue(exactSave,
                    out ReceivedNativeEntryCleanupOwner owner) ? owner : null;
        }

        internal static bool HasReceivedNativeEntryCleanupOwnerForExactSave(
            GameSave exactSave)
        {
            return CaptureReceivedNativeEntryCleanupOwner(exactSave) != null;
        }

        internal static bool IsReceivedNativeEntryCleanupOwnerCurrent(
            object cleanupOwner, GameSave exactSave)
        {
            return cleanupOwner is ReceivedNativeEntryCleanupOwner captured &&
                ReferenceEquals(captured.Save, exactSave) &&
                IsReceivedNativeEntryCleanupOwnerIdentityCurrent(captured,
                    exactSave) &&
                ReferenceEquals(activeReceivedNativeEntry, captured.Owner) &&
                captured.Owner.IsCurrentReceivedNativeEntryForExactSave(exactSave);
        }

        // Allows only the exact captured source identity after its scoped
        // presentation abort has reset that source's cycle. This is not an
        // admission/currentness check and must not be used before the owner has
        // passed IsReceivedNativeEntryCleanupOwnerCurrent.
        internal static bool IsReceivedNativeEntryCleanupOwnerIdentityCurrent(
            object cleanupOwner, GameSave exactSave)
        {
            if (!(cleanupOwner is ReceivedNativeEntryCleanupOwner captured) ||
                !ReferenceEquals(captured.Save, exactSave) || exactSave == null)
                return false;
            lock (receivedEntryCleanupOwnersSync)
                return receivedEntryCleanupOwners.TryGetValue(exactSave,
                    out ReceivedNativeEntryCleanupOwner current) &&
                    ReferenceEquals(current, captured);
        }

        internal static bool IsReceivedTypedMaterializationDlcCurrent(
            ReceivedTypedEntryMaterialization exactMaterialization,
            bool checkAvailability)
        {
            return exactMaterialization?.IsNativeMaterializationDlcCurrent(
                checkAvailability) == true;
        }

        internal static bool TryGetReceivedTypedMaterializationDlcAdmission(
            ReceivedTypedEntryMaterialization exactMaterialization,
            out ReceivedSaveDlcAdmission admission)
        {
            admission = null;
            return exactMaterialization != null &&
                exactMaterialization.TryGetNativeDlcAdmission(out admission);
        }

        internal static bool MarkReceivedNativeHandoff(
            ReceivedTypedEntryMaterialization exactMaterialization)
        {
            return exactMaterialization?.MarkNativeHandoff() == true;
        }

        internal static bool MarkReceivedNativeLoadAdmitted(
            ReceivedTypedEntryMaterialization exactMaterialization)
        {
            return exactMaterialization?.MarkNativeLoadAdmitted() == true;
        }

        internal static bool PromoteReceivedNativeWorld(
            ReceivedTypedEntryMaterialization exactMaterialization,
            WorldGenerationNativeRoots exactRoots)
        {
            return exactMaterialization != null &&
                exactMaterialization.PromoteNativeWorld(exactRoots);
        }

        internal static void FailReceivedNativeEntryAfterHandoff(
            ReceivedTypedEntryMaterialization exactMaterialization,
            object expectedCycle, string reason)
        {
            exactMaterialization?.FailNativeEntryAfterHandoff(
                expectedCycle, reason);
        }

        internal static void RetireReceivedNativeEntryAfterHandoffFailure(
            ReceivedTypedEntryMaterialization exactMaterialization,
            object expectedCycle)
        {
            exactMaterialization?.RetireNativeEntryAfterHandoffFailure(
                expectedCycle);
        }

        internal static bool TryGetPromotedReceivedTypedCheckpoint(
            GameSave exactSave, out TypedCheckpointCustody custody,
            out object activeWorldCustody, out WorldGenerationNativeRoots roots)
        {
            custody = null;
            activeWorldCustody = null;
            roots = null;
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            if (owner == null || !owner.TryGetPromotedTypedCheckpoint(
                    exactSave, out TypedCheckpointCustody capturedCustody,
                    out ReceivedCheckpointEntryOwner.NativeWorldSnapshotRetention retention,
                    out WorldGenerationNativeRoots capturedRoots))
                return false;
            custody = capturedCustody;
            activeWorldCustody = retention;
            roots = capturedRoots;
            return true;
        }

        internal static bool IsPromotedReceivedTypedWorldCurrent(
            object exactWorldCustody, GameSave exactSave,
            TypedCheckpointCustody exactCustody,
            WorldGenerationNativeRoots exactRoots = null)
        {
            return exactWorldCustody is
                    ReceivedCheckpointEntryOwner.NativeWorldSnapshotRetention retention &&
                activeReceivedNativeEntry != null &&
                activeReceivedNativeEntry.IsPromotedTypedWorldCurrent(
                    retention, exactSave, exactCustody, exactRoots);
        }

        internal static bool IsReceivedEntryTypedSourceCurrent(
            object exactOwner, GameSave exactSave, byte[] exactDigest,
            int exactLength)
        {
            return exactOwner is ReceivedCheckpointEntryOwner owner &&
                owner.IsReceivedTypedSourceCurrent(
                    exactSave, exactDigest, exactLength);
        }

        internal static bool IsReceivedTypedNativeWorldRequired(GameSave exactSave)
        {
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            return owner != null && owner.IsExactNativeSave(exactSave);
        }

        internal static void RetireReceivedNativeWorldForLifecycleTeardown()
        {
            ReceivedCheckpointEntryOwner owner = activeReceivedNativeEntry;
            if (owner != null) owner.RetireNativeWorldForLifecycleTeardown();
        }

        private sealed partial class ReceivedCheckpointEntryOwner
        {
            private sealed class NativeRecoveryRootSnapshot
            {
                internal readonly SteamLobbyManager Lobby;
                internal readonly ulong LobbyId;
                internal readonly bool InLobby;
                internal readonly ActorOperationSessionBinding ApplicationSession;

                internal NativeRecoveryRootSnapshot(SteamLobbyManager lobby,
                    ulong lobbyId, bool inLobby,
                    ActorOperationSessionBinding applicationSession)
                {
                    Lobby = lobby;
                    LobbyId = lobbyId;
                    InLobby = inLobby;
                    ApplicationSession = applicationSession;
                }
            }

            private sealed class NativePreparationFailureScope
            {
                internal readonly ReceivedCheckpointEntryOwner Owner;
                internal readonly ReceivedTypedEntryMaterialization Materialization;
                internal readonly JoinerProfileManager Profiles;
                internal readonly object PreviousProfileAttempt;
                internal readonly SteamP2PManager Transport;
                internal readonly ActorOperationSessionBinding Session;
                internal readonly WorldEntryLoadAttempt Attempt;
                internal readonly GameLoadSync LoadSync;
                internal readonly object Cycle;
                internal readonly MainGame Game;
                internal readonly SaveSlotsMenuGUI Menu;
                internal readonly GameSave PriorSave;
                internal readonly SaveSlotData PriorSlot;
                internal readonly object PriorWorldRoot;
                internal readonly NativeRecoveryRootSnapshot RecoveryRoots;

                internal NativePreparationFailureScope(
                    ReceivedCheckpointEntryOwner owner,
                    ReceivedTypedEntryMaterialization materialization,
                    JoinerProfileManager profiles, object previousProfileAttempt,
                    SteamP2PManager transport, ActorOperationSessionBinding session,
                    WorldEntryLoadAttempt attempt, GameLoadSync loadSync, object cycle,
                    MainGame game, SaveSlotsMenuGUI menu, GameSave priorSave,
                    SaveSlotData priorSlot, object priorWorldRoot,
                    NativeRecoveryRootSnapshot recoveryRoots)
                {
                    Owner = owner;
                    Materialization = materialization;
                    Profiles = profiles;
                    PreviousProfileAttempt = previousProfileAttempt;
                    Transport = transport;
                    Session = session;
                    Attempt = attempt;
                    LoadSync = loadSync;
                    Cycle = cycle;
                    Game = game;
                    Menu = menu;
                    PriorSave = priorSave;
                    PriorSlot = priorSlot;
                    PriorWorldRoot = priorWorldRoot;
                    RecoveryRoots = recoveryRoots;
                }
            }

            private ReceivedTypedEntryMaterialization nativeMaterialization;
            private ReceivedSaveLoadCallbackBinding nativeBinding;
            private SaveSlotsMenuGUI nativeMenu;
            private SaveSlotData nativeSlot;
            private MainGame nativeGame;
            private GameLoadSync nativeLoadSync;
            private GameSave nativePriorSave;
            private SaveSlotData nativePriorSaveSlot;
            private object nativePriorWorldRoot;
            private object nativeWorldEntryCycle;
            private JoinerProfileManager nativeProfiles;
            private Characters.CharacterHandleContinuation nativeProfilePreparation;
            private object nativeProfileAttempt;
            private WorldGenerationNativeRoots nativeActivatedRoots;
            private int nativeEntryState;
            private NativePreparationFailureScope nativeReturningScope;
            private bool returningDecisionResumed;
            private bool returningWaitHeld;

            internal bool BeginNativeEntry(
                ReceivedTypedEntryMaterialization exactMaterialization,
                JoinerProfileManager.ReturningEntryMode? resumePhase = null)
            {
                if (!IsNativeMaterializationStartCurrent(exactMaterialization) ||
                    (activeReceivedNativeEntry != null &&
                     !ReferenceEquals(activeReceivedNativeEntry, this)))
                {
                    RejectCurrentNativeEntry(exactMaterialization,
                        "The received checkpoint native entry was superseded.");
                    return false;
                }

                MainGame game = MainGame.me;
                SaveSlotsMenuGUI menu = GUIElements.me?.saves;
                GameLoadSync loadSync = GameLoadSync.Instance;
                SteamP2PManager currentTransport = SteamP2PManager.Instance;
                ActorOperationSessionBinding currentSession =
                    currentTransport?.WorldEntryAdmissionSession;
                WorldEntryLoadAttempt currentAttempt =
                    currentTransport?.ActiveWorldEntryAttempt;
                object cycle = loadSync?.CurrentWorldEntryCycle;
                ulong localActor = currentSession?.LocalActorSteamId ?? 0UL;
                if (game == null || menu == null || loadSync == null ||
                    currentTransport == null || currentSession == null ||
                    currentAttempt == null || cycle == null ||
                    !ReferenceEquals(currentAttempt, attempt) ||
                    !ReferenceEquals(currentSession, session) ||
                    !currentAttempt.MatchesSession(currentSession) ||
                    !loadSync.IsCurrentNativeReadOwner(cycle, currentAttempt) ||
                    (currentAttempt.IsNewGame &&
                     !IsBootstrapNativeEntryAdmissible(currentAttempt,
                         exactMaterialization)) ||
                    localActor == 0UL || localActor != exactMaterialization.ActorSteamId ||
                    !currentAttempt.Contains(localActor) ||
                    request?.Actor.m_SteamID != localActor ||
                    !ReferenceEquals(currentTransport, transport) ||
                    !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                    !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                    !ReferenceEquals(MainGame.me, game) || MainGame.game_started ||
                    string.IsNullOrWhiteSpace(exactMaterialization.MaterializedBasename) ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        exactMaterialization.MaterializedBasename) ||
                    exactMaterialization.MaterializationReceipt == null ||
                    !string.Equals(exactMaterialization.MaterializedFolderPath,
                        exactMaterialization.MaterializationReceipt.FolderPath,
                        StringComparison.Ordinal) ||
                    !string.Equals(exactMaterialization.MaterializedBasename,
                        exactMaterialization.MaterializationReceipt.Basename,
                        StringComparison.Ordinal) ||
                    !IsNativeMaterializationStartCurrent(exactMaterialization))
                {
                    RejectCurrentNativeEntry(exactMaterialization,
                        "The received checkpoint no longer owns the accepted world-entry target.");
                    return false;
                }

                if (resumePhase == null)
                {
                    // An entrant's route must still own this exact load; it keeps
                    // pre-handoff failure custody until the native load is admitted.
                    if (currentAttempt.IsNewGame && !request.Bootstrap.TryBeginNativeEntry())
                    {
                        RejectCurrentNativeEntry(exactMaterialization,
                            "The new-game entrant no longer owns this world entry.");
                        return false;
                    }

                    nativeMaterialization = exactMaterialization;
                    nativeMenu = menu;
                    nativeGame = game;
                    nativeLoadSync = loadSync;
                    nativePriorSave = game.save;
                    nativePriorSaveSlot = game.save_slot;
                    nativePriorWorldRoot = game.world_root;
                    nativeWorldEntryCycle = cycle;
                    nativeEntryState = 1;
                    activeReceivedNativeEntry = this;
                    var cleanupOwner = new ReceivedNativeEntryCleanupOwner(this,
                        exactMaterialization.DecodedSave);
                    lock (receivedEntryCleanupOwnersSync)
                    {
                        receivedEntryCleanupOwners.Remove(
                            exactMaterialization.DecodedSave);
                        receivedEntryCleanupOwners.Add(exactMaterialization.DecodedSave,
                            cleanupOwner);
                    }

                }

                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                object previousProfileAttempt = profiles?.PreparedCharacterLoadAttempt;
                NativePreparationFailureScope preparationFailureScope = profiles == null
                    ? null
                    : CaptureNativePreparationFailureScope(exactMaterialization,
                        profiles, previousProfileAttempt);
                if (profiles != null && preparationFailureScope == null)
                {
                    RejectCurrentNativeEntry(exactMaterialization,
                        "The received checkpoint preparation scope was superseded.");
                    return false;
                }

                bool routeMarked;
                try
                {
                    routeMarked = profiles != null &&
                        LocalHostNativeReadCoordinator.MarkReceivedTypedCheckpointRequired(
                            exactMaterialization);
                }
                catch (Exception ex)
                {
                    FailNativeEntryBeforeRead(
                        "The received checkpoint could not retain its typed native route: " +
                        ex.Message, preparationFailureScope);
                    return false;
                }
                if (!routeMarked ||
                    !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                    !IsNativeMaterializationStartCurrent(exactMaterialization))
                {
                    FailNativeEntryBeforeRead(
                        "The received checkpoint could not retain its typed native route.",
                        preparationFailureScope);
                    return false;
                }

                if (profiles == null)
                {
                    FailNativeEntryBeforeRead(
                        "The Steam-ID character manager is unavailable.");
                    return false;
                }

                string profileError = string.Empty;
                bool prepared;
                PendingCheckpointTransferRequest pendingRow = pendingCheckpointTransferRequest;
                JoinerProfileManager.ReturningEntryMode phase = resumePhase ??
                    (currentAttempt.IsNewGame
                        ? JoinerProfileManager.ReturningEntryMode.SinglePhase
                        : JoinerProfileManager.ReturningEntryMode.Probe);
                ReturningClaimDecisionGate resumedGate = null;
                if (phase == JoinerProfileManager.ReturningEntryMode.LocalInstall)
                {
                    resumedGate = pendingRow?.ReturningGate;
                    if (resumedGate == null ||
                        resumedGate.State != ReturningClaimDecisionGate.GateStep.Installable)
                        phase = JoinerProfileManager.ReturningEntryMode.Capsule;
                }
                JoinerProfileManager.ReturningEntryProbe probe = null;
                if (phase == JoinerProfileManager.ReturningEntryMode.Probe)
                    probe = new JoinerProfileManager.ReturningEntryProbe();
                else if (phase == JoinerProfileManager.ReturningEntryMode.LocalInstall)
                    probe = new JoinerProfileManager.ReturningEntryProbe
                    {
                        ExpectedClaimPayload = resumedGate.ClaimPayload
                    };
                try
                {
                    prepared = profiles.TryPrepareReceivedNativeEntry(
                        exactMaterialization, phase, probe,
                        out Characters.CharacterHandleContinuation preparation,
                        out object profileAttempt,
                        out object leftAttempt,
                        out Characters.CharacterHandleContinuation leftPreparation,
                        out profileError);
                    if (prepared)
                    {
                        nativeProfiles = profiles;
                        nativeProfilePreparation = preparation;
                        nativeProfileAttempt = profileAttempt;
                        request?.Bootstrap?.AdoptNativeEntryPreparation(profileAttempt,
                            preparation);
                        // An existing-save client's pre-handoff owner cancels
                        // exactly this preparation if world entry fails first.
                        loadSync.TrackPreHandoffReceivedSavePreparation(currentAttempt,
                            profileAttempt, preparation);
                    }
                    else if (leftAttempt != null)
                    {
                        // A refused entrant preparation may leave its own
                        // attempt installed; the route's cleanup cancels
                        // exactly that.
                        request?.Bootstrap?.AdoptNativeEntryPreparation(leftAttempt,
                            leftPreparation);
                        loadSync.TrackPreHandoffReceivedSavePreparation(currentAttempt,
                            leftAttempt, leftPreparation);
                    }
                }
                catch (Exception ex)
                {
                    FailNativeEntryBeforeRead(
                        "The Steam-ID character profile could not be prepared: " +
                        ex.Message, preparationFailureScope);
                    return false;
                }

                if (phase == JoinerProfileManager.ReturningEntryMode.Probe && !prepared &&
                    probe != null && probe.Candidate)
                {
                    // Phase A found a local candidate: nothing is installed. The
                    // native entry waits for the host's verified decision.
                    return StartReturningDecisionWait(exactMaterialization, profiles,
                        preparationFailureScope, probe);
                }
                if (phase == JoinerProfileManager.ReturningEntryMode.Probe && !prepared &&
                    string.IsNullOrEmpty(profileError))
                {
                    // No local candidate, including a local record that fails the
                    // admit: an explicit no-claim, then the exact capsule phase at
                    // once. The host's answer is never awaited.
                    TrySendReturningClaimFrame(pendingRow, null);
                    return BeginNativeEntry(exactMaterialization,
                        JoinerProfileManager.ReturningEntryMode.Capsule);
                }
                if (!prepared || nativeProfilePreparation == null ||
                    nativeProfileAttempt == null ||
                    !profiles.OwnsPreparedCharacterLoad(
                        nativeProfilePreparation, nativeProfileAttempt) ||
                    !IsNativeMaterializationStartCurrent(exactMaterialization))
                {
                    if (nativeProfilePreparation != null && nativeProfileAttempt != null)
                        profiles.CancelPreparedCharacterLoad(
                            "received typed checkpoint preparation was superseded",
                            nativeProfilePreparation, nativeProfileAttempt);
                    FailNativeEntryBeforeRead(string.IsNullOrEmpty(profileError)
                        ? "The Steam-ID character profile could not be prepared."
                        : profileError,
                        !prepared || nativeProfilePreparation == null ||
                            nativeProfileAttempt == null
                            ? preparationFailureScope : null);
                    return false;
                }

                CheckpointNativeMetadataEvidence evidence =
                    exactMaterialization.NativeMetadataEvidence;
                SaveSlotData slot;
                try
                {
                    slot = new SaveSlotData
                    {
                        filename_no_extension = exactMaterialization.MaterializedBasename,
                        stats = evidence?.Stats,
                        real_time = evidence?.RealTime,
                        game_time = evidence?.GameTime ?? float.NaN,
                        version = evidence?.Version ?? float.NaN
                    };
                }
                catch (Exception ex)
                {
                    profiles.CancelPreparedCharacterLoad(
                        "received typed slot metadata could not be installed",
                        nativeProfilePreparation, nativeProfileAttempt);
                    FailNativeEntryBeforeRead(
                        "The received save metadata could not be bound to its exact slot: " +
                        ex.Message);
                    return false;
                }
                nativeSlot = slot;

                bool IsTargetCurrent()
                {
                    try
                    {
                        string folder = SaveSystemPatches.NormalizeLoadFolder(
                            PlatformSpecific.GetSaveFolder());
                        return IsNativeEntryTargetCurrent(exactMaterialization) &&
                            ReferenceEquals(GUIElements.me?.saves, menu) &&
                            ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                            string.Equals(folder,
                                exactMaterialization.MaterializedFolderPath,
                                StringComparison.Ordinal);
                    }
                    catch { return false; }
                }

                bool IsRecoveryTargetCurrent()
                {
                    try
                    {
                        string folder = SaveSystemPatches.NormalizeLoadFolder(
                            PlatformSpecific.GetSaveFolder());
                        return ReferenceEquals(GUIElements.me?.saves, menu) &&
                            ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                            string.Equals(folder,
                                exactMaterialization.MaterializedFolderPath,
                                StringComparison.Ordinal) &&
                            (IsNativeEntryTargetCurrent(exactMaterialization) ||
                             nativeEntryState == 3 &&
                             IsNativeEntryRestoredTargetCurrentPassive(
                                 exactMaterialization));
                    }
                    catch { return false; }
                }

                bool OwnsPreparation() =>
                    ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                    profiles.OwnsPreparedCharacterLoad(
                        nativeProfilePreparation, nativeProfileAttempt);
                bool IsPublished() => IsNativeMaterializationPublished(
                    exactMaterialization) && IsTargetCurrent();
                bool IsRecoveryOwner()
                {
                    if (!IsNativeMaterializationFailureRecoveryOwner(
                            exactMaterialization, cycle,
                            out NativeRecoveryRootSnapshot recoveryRoots) ||
                        !IsRecoveryTargetCurrent())
                        return false;

                    return IsNativeMaterializationFailureRecoveryOwnerPassive(
                        exactMaterialization, cycle, profiles,
                        nativeProfileAttempt, menu, recoveryRoots,
                        allowRestoredPreActivationTarget:
                            nativeEntryState == 3 &&
                            IsNativeEntryRestoredTargetCurrentPassive(
                                exactMaterialization));
                }

                nativeBinding = new ReceivedSaveLoadCallbackBinding(
                    exactMaterialization, menu, slot,
                    exactMaterialization.MaterializedBasename,
                    exactMaterialization.MaterializedFolderPath,
                    OwnsPreparation, IsTargetCurrent, IsPublished,
                    () => profiles.CancelPreparedCharacterLoad(
                        "received typed checkpoint load was cancelled",
                        nativeProfilePreparation, nativeProfileAttempt),
                    (targetCurrent, reason) => ReportNativeEntryFailure(
                        exactMaterialization, cycle, targetCurrent, reason),
                    loadSync, attempt, cycle, IsRecoveryOwner,
                    (targetCurrent, reason) => ReportNativeEntryFailure(
                        exactMaterialization, cycle, targetCurrent, reason));

                if (!loadSync.IsCurrentNativeReadOwner(cycle, attempt) ||
                    !IsNativeMaterializationStartCurrent(exactMaterialization) ||
                    !IsTargetCurrent() || !OwnsPreparation())
                {
                    nativeBinding.FailIfCurrent(
                        "The received checkpoint target changed before native loading.");
                    return false;
                }

                try
                {
                    loadSync.PrepareForReceivedSaveLoad();
                    if (!IsNativeMaterializationStartCurrent(exactMaterialization) ||
                        !IsTargetCurrent() || !OwnsPreparation())
                    {
                        nativeBinding.FailIfCurrent(
                            "The received checkpoint changed before the save menu opened.");
                        return false;
                    }

                    using (ReceivedSaveLoadCallbackBinding.EnterDispatch(nativeBinding))
                        menu.OnSelectSlotPressed(slot);

                    if (!nativeBinding.NativeLoadAdmitted)
                    {
                        if (nativeBinding.CallbackBindings == 0)
                            nativeBinding.FailIfCurrent(
                                "The game did not schedule the received checkpoint load callback.");
                        else if (!nativeBinding.IsCurrentAndPublished())
                            nativeBinding.FailIfCurrent(
                                "The received checkpoint is no longer admitted for loading.");
                        return false;
                    }
                    if (nativeBinding.NativeLoadAdmitted)
                        nativeEntryState = 2;
                    return true;
                }
                catch (Exception ex)
                {
                    nativeBinding.FailIfCurrent(
                        "The received checkpoint could not start native loading: " + ex.Message);
                    return false;
                }
            }

            // A new-game native entry exists only for the bound entrant's
            // exact announced H2 on its own bootstrap row.
            private bool IsBootstrapNativeEntryAdmissible(
                WorldEntryLoadAttempt currentAttempt,
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                INativeBootstrapEntrantH2Binding binding = request?.Bootstrap;
                return binding != null && currentAttempt != null &&
                    currentAttempt.IsNewGame &&
                    string.IsNullOrEmpty(currentAttempt.SaveSlotName) &&
                    ReferenceEquals(binding.Attempt, currentAttempt) &&
                    binding.H2Reference != null && row?.ExpectedReference != null &&
                    row.ExpectedReference.Equals(binding.H2Reference) &&
                    exactMaterialization?.Reference != null &&
                    exactMaterialization.Reference.Equals(binding.H2Reference) &&
                    binding.IsPassiveCurrent();
            }

            internal bool IsNativeLoadAdmittedFor(INativeBootstrapEntrantH2Binding binding) =>
                binding != null && ReferenceEquals(request?.Bootstrap, binding) &&
                nativeEntryState < 5 &&
                (nativeEntryState >= 2 || nativeBinding?.NativeLoadAdmitted == true);

            private bool IsNativeMaterializationStartCurrent(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                return exactMaterialization != null &&
                    ReferenceEquals(nativeMaterialization ?? exactMaterialization,
                        exactMaterialization) &&
                    exactMaterialization.IsCurrent() &&
                    exactMaterialization.IsPassiveCurrent() &&
                    ReferenceEquals(exactMaterialization.Preparation?.Custody,
                        typedAdmission?.Custody) &&
                    exactMaterialization.Preparation?.IsOriginalSourceLifetimeCurrent() == true &&
                    ReferenceEquals(attempt, exactMaterialization.Attempt) &&
                    ReferenceEquals(session, exactMaterialization.Session) &&
                    exactMaterialization.ActorSteamId == request?.Actor.m_SteamID;
            }

            private NativeRecoveryRootSnapshot CaptureNativeRecoveryRootSnapshot()
            {
                ActorOperationSessionBinding expectedSession = session;
                SteamLobbyManager expectedLobby = SteamLobbyManager.Instance;
                if (expectedSession == null || expectedLobby == null ||
                    !expectedLobby.IsInLobby ||
                    expectedLobby.CurrentLobbyID.m_SteamID != expectedSession.LobbyId ||
                    !ActorOperationSession.TryGetLocalBinding(expectedSession.LobbyId,
                        expectedSession.LocalActorSteamId,
                        out ActorOperationSessionBinding applicationSession) ||
                    !ReferenceEquals(applicationSession, expectedSession))
                    return null;

                return new NativeRecoveryRootSnapshot(expectedLobby,
                    expectedLobby.CurrentLobbyID.m_SteamID, expectedLobby.IsInLobby,
                    applicationSession);
            }

            private bool IsNativeRecoveryRootSnapshotCurrentPassive(
                NativeRecoveryRootSnapshot expectedRoots)
            {
                ActorOperationSessionBinding expectedSession = session;
                if (expectedRoots == null || expectedSession == null ||
                    expectedRoots.Lobby == null ||
                    !ReferenceEquals(SteamLobbyManager.Instance, expectedRoots.Lobby) ||
                    expectedRoots.LobbyId != expectedSession.LobbyId ||
                    !expectedRoots.InLobby ||
                    expectedRoots.Lobby.CurrentLobbyID.m_SteamID != expectedRoots.LobbyId ||
                    expectedRoots.Lobby.IsInLobby != expectedRoots.InLobby ||
                    !ReferenceEquals(expectedRoots.ApplicationSession, expectedSession) ||
                    !ActorOperationSession.TryGetLocalBinding(expectedSession.LobbyId,
                        expectedSession.LocalActorSteamId,
                        out ActorOperationSessionBinding currentApplicationSession) ||
                    !ReferenceEquals(currentApplicationSession,
                        expectedRoots.ApplicationSession))
                    return false;

                return true;
            }

            private NativePreparationFailureScope CaptureNativePreparationFailureScope(
                ReceivedTypedEntryMaterialization exactMaterialization,
                JoinerProfileManager expectedProfiles, object previousProfileAttempt)
            {
                NativeRecoveryRootSnapshot recoveryRoots =
                    CaptureNativeRecoveryRootSnapshot();
                SteamP2PManager expectedTransport = transport;
                GameLoadSync expectedLoadSync = nativeLoadSync;
                MainGame expectedGame = nativeGame;
                SaveSlotsMenuGUI expectedMenu = nativeMenu;
                object expectedCycle = nativeWorldEntryCycle;
                WorldEntryLoadAttempt expectedAttempt = attempt;
                ActorOperationSessionBinding expectedSession = session;
                if (exactMaterialization == null || expectedProfiles == null ||
                    expectedTransport == null || expectedLoadSync == null ||
                    expectedGame == null || expectedMenu == null || expectedCycle == null ||
                    expectedAttempt == null || expectedSession == null ||
                    recoveryRoots == null ||
                    !ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) || nativeEntryState != 1 ||
                    !ReferenceEquals(JoinerProfileManager.Instance, expectedProfiles) ||
                    !ReferenceEquals(expectedProfiles.PreparedCharacterLoadAttempt,
                        previousProfileAttempt) || nativeProfiles != null ||
                    nativeProfilePreparation != null || nativeProfileAttempt != null ||
                    !ReferenceEquals(SteamP2PManager.Instance, expectedTransport) ||
                    !ReferenceEquals(expectedTransport.WorldEntryAdmissionSession,
                        expectedSession) ||
                    !ReferenceEquals(expectedTransport.ActiveWorldEntryAttempt,
                        expectedAttempt) || !expectedAttempt.MatchesSession(expectedSession) ||
                    !ReferenceEquals(GameLoadSync.Instance, expectedLoadSync) ||
                    !ReferenceEquals(expectedLoadSync.CurrentWorldEntryCycle, expectedCycle) ||
                    !expectedLoadSync.IsCurrentNativeReadOwner(expectedCycle, expectedAttempt) ||
                    !ReferenceEquals(MainGame.me, expectedGame) || MainGame.game_started ||
                    !ReferenceEquals(expectedGame.save, nativePriorSave) ||
                    !ReferenceEquals(expectedGame.save_slot, nativePriorSaveSlot) ||
                    !ReferenceEquals(expectedGame.world_root, nativePriorWorldRoot) ||
                    !ReferenceEquals(GUIElements.me?.saves, expectedMenu) || nativeSlot != null ||
                    !exactMaterialization.IsPassiveCurrent())
                    return null;

                return new NativePreparationFailureScope(this, exactMaterialization,
                    expectedProfiles, previousProfileAttempt, expectedTransport,
                    expectedSession, expectedAttempt, expectedLoadSync, expectedCycle,
                    expectedGame, expectedMenu, nativePriorSave, nativePriorSaveSlot,
                    nativePriorWorldRoot, recoveryRoots);
            }

            private bool IsNativePreparationFailureScopeCurrent(
                NativePreparationFailureScope scope)
            {
                if (!IsNativePreparationFailureScopePassive(scope) ||
                    !scope.Transport.IsWorldEntryNativeReadRecoveryOwner(
                        scope.Attempt, scope.Session))
                    return false;

                string currentFolder;
                try
                {
                    currentFolder = SaveSystemPatches.NormalizeLoadFolder(
                        PlatformSpecific.GetSaveFolder());
                }
                catch { return false; }

                return string.Equals(currentFolder,
                        scope.Materialization.MaterializedFolderPath,
                        StringComparison.Ordinal) &&
                    IsNativePreparationFailureScopePassive(scope);
            }

            private bool IsNativePreparationFailureScopePassive(
                NativePreparationFailureScope scope)
            {
                if (scope == null || !ReferenceEquals(scope.Owner, this) ||
                    scope.Materialization == null || scope.Profiles == null ||
                    scope.Transport == null || scope.Session == null ||
                    scope.Attempt == null || scope.LoadSync == null || scope.Cycle == null ||
                    scope.Game == null || scope.Menu == null ||
                    scope.RecoveryRoots == null ||
                    !ReferenceEquals(nativeMaterialization, scope.Materialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) || nativeEntryState != 1 ||
                    !ReferenceEquals(nativeProfiles, null) ||
                    !ReferenceEquals(nativeProfilePreparation, null) ||
                    !ReferenceEquals(nativeProfileAttempt, null) ||
                    !ReferenceEquals(JoinerProfileManager.Instance, scope.Profiles) ||
                    !ReferenceEquals(scope.Profiles.PreparedCharacterLoadAttempt,
                        scope.PreviousProfileAttempt) ||
                    !ReferenceEquals(transport, scope.Transport) ||
                    !ReferenceEquals(SteamP2PManager.Instance, scope.Transport) ||
                    !ReferenceEquals(scope.Transport.WorldEntryAdmissionSession,
                        scope.Session) ||
                    !ReferenceEquals(scope.LoadSync, nativeLoadSync) ||
                    !ReferenceEquals(GameLoadSync.Instance, scope.LoadSync) ||
                    !ReferenceEquals(nativeWorldEntryCycle, scope.Cycle) ||
                    !ReferenceEquals(scope.LoadSync.CurrentWorldEntryCycle, scope.Cycle) ||
                    !scope.LoadSync.IsCurrentNativeReadOwner(scope.Cycle, scope.Attempt) ||
                    !scope.Attempt.MatchesSession(scope.Session) ||
                    !scope.Transport.IsWorldEntryNativeReadRecoveryOwnerPassive(
                        scope.Attempt, scope.Session,
                        scope.RecoveryRoots.Lobby, scope.RecoveryRoots.LobbyId,
                        scope.RecoveryRoots.InLobby,
                        scope.RecoveryRoots.ApplicationSession) ||
                    !IsNativeRecoveryRootSnapshotCurrentPassive(scope.RecoveryRoots) ||
                    !ReferenceEquals(MainGame.me, scope.Game) || MainGame.game_started ||
                    !ReferenceEquals(scope.Game.save, scope.PriorSave) ||
                    !ReferenceEquals(scope.Game.save_slot, scope.PriorSlot) ||
                    !ReferenceEquals(scope.Game.world_root, scope.PriorWorldRoot) ||
                    !ReferenceEquals(GUIElements.me?.saves, scope.Menu) || nativeSlot != null ||
                    row == null || row.Retired ||
                    !ReferenceEquals(pendingCheckpointTransferRequest, row) ||
                    !ReferenceEquals(row.EntryOwner, this) ||
                    !ReferenceEquals(row.EntryMaterialization,
                        scope.Materialization))
                    return false;

                return true;
            }

            internal bool IsNativeMaterializationCurrent(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState < 1 || nativeEntryState >= 5)
                    return false;
                if (promotedSnapshotRetention != null)
                    return promotedSnapshotRetention.IsPassiveCurrent() &&
                        IsNativeEntryTargetCurrent(exactMaterialization);
                return IsNativeMaterializationStartCurrent(exactMaterialization) &&
                    nativeProfiles != null && nativeProfilePreparation != null &&
                    nativeProfileAttempt != null &&
                    ReferenceEquals(JoinerProfileManager.Instance, nativeProfiles) &&
                    nativeProfiles.OwnsPreparedCharacterLoad(
                        nativeProfilePreparation, nativeProfileAttempt);
            }

            // Failure/recovery custody survives the exact cancellation performed
            // by the captured callback binding. It is not live-load authority:
            // strict materialization and OwnsPreparedCharacterLoad checks remain
            // in every read, handoff, and install path.
            private bool IsNativeMaterializationFailureRecoveryOwner(
                ReceivedTypedEntryMaterialization exactMaterialization,
                object expectedCycle,
                out NativeRecoveryRootSnapshot recoveryRoots)
            {
                recoveryRoots = null;
                JoinerProfileManager capturedProfiles = nativeProfiles;
                object capturedProfileAttempt = nativeProfileAttempt;
                SteamP2PManager currentTransport = SteamP2PManager.Instance;
                GameLoadSync currentLoadSync = GameLoadSync.Instance;
                recoveryRoots = CaptureNativeRecoveryRootSnapshot();
                if (exactMaterialization == null || expectedCycle == null ||
                    !ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState < 1 || nativeEntryState >= 5 ||
                    !ReferenceEquals(nativeWorldEntryCycle, expectedCycle) ||
                    capturedProfiles == null || nativeProfilePreparation == null ||
                    capturedProfileAttempt == null ||
                    currentTransport == null || currentLoadSync == null ||
                    !ReferenceEquals(JoinerProfileManager.Instance, capturedProfiles) ||
                    !ReferenceEquals(capturedProfiles.PreparedCharacterLoadAttempt,
                        capturedProfileAttempt) ||
                    !ReferenceEquals(currentTransport, transport) ||
                    !ReferenceEquals(currentLoadSync, nativeLoadSync) ||
                    !ReferenceEquals(currentTransport?.WorldEntryAdmissionSession, session) ||
                    recoveryRoots == null ||
                    !ReferenceEquals(currentLoadSync?.CurrentWorldEntryCycle,
                        expectedCycle) || attempt == null || session == null ||
                    !attempt.MatchesSession(session) ||
                    !currentLoadSync.IsCurrentNativeReadOwner(expectedCycle, attempt) ||
                    !currentTransport.IsWorldEntryNativeReadRecoveryOwner(attempt, session))
                    return false;

                // The transport recovery query can enter actor/lobby code. Close
                // over the retained profile-attempt marker and exact session/cycle
                // after that query so a replacement cannot inherit this failure.
                return ReferenceEquals(nativeMaterialization, exactMaterialization) &&
                    ReferenceEquals(activeReceivedNativeEntry, this) &&
                    nativeEntryState >= 1 && nativeEntryState < 5 &&
                    ReferenceEquals(nativeWorldEntryCycle, expectedCycle) &&
                    ReferenceEquals(JoinerProfileManager.Instance, capturedProfiles) &&
                    ReferenceEquals(capturedProfiles.PreparedCharacterLoadAttempt,
                        capturedProfileAttempt) &&
                    ReferenceEquals(SteamP2PManager.Instance, currentTransport) &&
                    ReferenceEquals(currentTransport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(GameLoadSync.Instance, currentLoadSync) &&
                    ReferenceEquals(currentLoadSync.CurrentWorldEntryCycle,
                        expectedCycle) &&
                    currentLoadSync.IsCurrentNativeReadOwner(expectedCycle, attempt) &&
                    IsNativeRecoveryRootSnapshotCurrentPassive(recoveryRoots) &&
                    currentTransport.IsWorldEntryNativeReadRecoveryOwnerPassive(
                        attempt, session, recoveryRoots.Lobby, recoveryRoots.LobbyId,
                        recoveryRoots.InLobby, recoveryRoots.ApplicationSession);
            }

            // Callback-free close used only after the full recovery-owner and
            // target queries above have run. This preserves the exact captured
            // profile/attempt, active-or-revoked transport owner, native target,
            // and load cycle without re-entering Steam or path providers.
            private bool IsNativeMaterializationFailureRecoveryOwnerPassive(
                ReceivedTypedEntryMaterialization exactMaterialization,
                object expectedCycle, JoinerProfileManager expectedProfiles,
                object expectedProfileAttempt, SaveSlotsMenuGUI expectedMenu,
                NativeRecoveryRootSnapshot recoveryRoots,
                bool allowRestoredPreActivationTarget = false)
            {
                SteamP2PManager expectedTransport = transport;
                GameLoadSync expectedLoadSync = nativeLoadSync;
                return exactMaterialization != null && expectedCycle != null &&
                    expectedProfiles != null && expectedProfileAttempt != null &&
                    expectedTransport != null && expectedLoadSync != null &&
                    ReferenceEquals(nativeMaterialization, exactMaterialization) &&
                    ReferenceEquals(activeReceivedNativeEntry, this) &&
                    nativeEntryState >= 1 && nativeEntryState < 5 &&
                    ReferenceEquals(nativeWorldEntryCycle, expectedCycle) &&
                    ReferenceEquals(nativeProfiles, expectedProfiles) &&
                    ReferenceEquals(nativeProfileAttempt, expectedProfileAttempt) &&
                    ReferenceEquals(JoinerProfileManager.Instance, expectedProfiles) &&
                    ReferenceEquals(expectedProfiles.PreparedCharacterLoadAttempt,
                        expectedProfileAttempt) &&
                    ReferenceEquals(SteamP2PManager.Instance, expectedTransport) &&
                    ReferenceEquals(expectedTransport.WorldEntryAdmissionSession, session) &&
                    recoveryRoots != null &&
                    expectedTransport.IsWorldEntryNativeReadRecoveryOwnerPassive(
                        attempt, session, recoveryRoots.Lobby, recoveryRoots.LobbyId,
                        recoveryRoots.InLobby, recoveryRoots.ApplicationSession) &&
                    IsNativeRecoveryRootSnapshotCurrentPassive(recoveryRoots) &&
                    ReferenceEquals(GameLoadSync.Instance, expectedLoadSync) &&
                    ReferenceEquals(expectedLoadSync.CurrentWorldEntryCycle,
                        expectedCycle) &&
                    expectedLoadSync.IsCurrentNativeReadOwner(expectedCycle, attempt) &&
                    (expectedMenu == null ||
                     ReferenceEquals(GUIElements.me?.saves, expectedMenu)) &&
                    (IsNativeEntryTargetCurrent(exactMaterialization) ||
                     allowRestoredPreActivationTarget && nativeEntryState == 3 &&
                     IsNativeEntryRestoredTargetCurrentPassive(exactMaterialization));
            }

            private bool IsNativeEntryRestoredTargetCurrentPassive(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                return exactMaterialization != null && nativeGame != null &&
                    nativeSlot != null && nativeActivatedRoots == null &&
                    ReferenceEquals(MainGame.me, nativeGame) &&
                    ReferenceEquals(nativeGame.save, nativePriorSave) &&
                    ReferenceEquals(nativeGame.save_slot, nativePriorSaveSlot) &&
                    ReferenceEquals(nativeGame.world_root, nativePriorWorldRoot) &&
                    ReferenceEquals(nativeSlot.linked_save, null) &&
                    string.Equals(nativeSlot.filename_no_extension,
                        exactMaterialization.MaterializedBasename,
                        StringComparison.Ordinal) &&
                    (nativeMenu == null ||
                     ReferenceEquals(GUIElements.me?.saves, nativeMenu));
            }

            internal bool IsCurrentReceivedNativeEntryForExactSave(
                GameSave exactSave)
            {
                ReceivedTypedEntryMaterialization exactMaterialization =
                    nativeMaterialization;
                if (nativeEntryState < 2 || nativeEntryState >= 5 ||
                    exactMaterialization == null ||
                    !ReferenceEquals(exactMaterialization.DecodedSave, exactSave) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    !ReferenceEquals(exactMaterialization.Attempt, attempt) ||
                    !ReferenceEquals(exactMaterialization.Session, session))
                    return false;

                SteamP2PManager currentTransport = SteamP2PManager.Instance;
                GameLoadSync currentLoadSync = GameLoadSync.Instance;
                object currentCycle = currentLoadSync?.CurrentWorldEntryCycle;
                bool ownerCurrent = currentTransport != null &&
                    currentLoadSync != null &&
                    ReferenceEquals(currentTransport, transport) &&
                    ReferenceEquals(currentTransport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(currentTransport.ActiveWorldEntryAttempt, attempt) &&
                    attempt != null && session != null && attempt.MatchesSession(session) &&
                    ReferenceEquals(currentLoadSync, nativeLoadSync) &&
                    ReferenceEquals(currentCycle, nativeWorldEntryCycle) &&
                    currentLoadSync.IsCurrentNativeReadOwner(currentCycle, attempt);

                // The native/session query above can reenter. Finish with the
                // exact captured objects and primitive owner fields only.
                return ownerCurrent &&
                    ReferenceEquals(activeReceivedNativeEntry, this) &&
                    ReferenceEquals(transport, SteamP2PManager.Instance) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                    ReferenceEquals(GameLoadSync.Instance, nativeLoadSync) &&
                    ReferenceEquals(nativeLoadSync?.CurrentWorldEntryCycle,
                        nativeWorldEntryCycle) &&
                    ReferenceEquals(exactMaterialization, nativeMaterialization) &&
                    ReferenceEquals(exactMaterialization.DecodedSave, exactSave);
            }

            internal bool IsCurrentReceivedTypedCampaignSlot(
                MainGame exactGame, GameSave exactSave, SaveSlotData exactSlot)
            {
                ReceivedTypedEntryMaterialization exactMaterialization =
                    nativeMaterialization;
                CheckpointNativeMaterializationReadReceipt receipt =
                    exactMaterialization?.MaterializationReceipt;
                CheckpointNativeMaterializationRecord record = receipt?.Record;
                if (exactGame == null || exactSave == null || exactSlot == null ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    !ReferenceEquals(nativeGame, exactGame) ||
                    !ReferenceEquals(nativeSlot, exactSlot) ||
                    !ReferenceEquals(exactGame.save, exactSave) ||
                    !ReferenceEquals(exactGame.save_slot, exactSlot) ||
                    !ReferenceEquals(exactSlot.linked_save, exactSave) ||
                    exactMaterialization == null || receipt == null || record == null ||
                    exactMaterialization.Reference == null ||
                    !receipt.SourceReference.Equals(exactMaterialization.Reference) ||
                    record.CampaignId != exactMaterialization.Selection?.CampaignId ||
                    record.StoreId != exactMaterialization.SelectedStoreId ||
                    record.SelectionGeneration != exactMaterialization.SelectionGeneration ||
                    !string.Equals(exactSlot.filename_no_extension,
                        exactMaterialization.MaterializedBasename,
                        StringComparison.Ordinal))
                    return false;

                // Once the exact received world has been promoted, transfer
                // retirement detaches its row and startup-only read owner. The
                // retained native-world owner remains the authority for this
                // exact character/save/slot/world until world teardown.
                if (nativeEntryState == 4 && promotedSnapshotRetention != null)
                {
                    if (!ReferenceEquals(exactMaterialization, nativeMaterialization) ||
                        !IsPromotedNativeWorldLifetimeCurrentPassive(
                            promotedSnapshotRetention))
                        return false;

                    ActorOperationSessionBinding promotedSession =
                        transport?.WorldEntryAdmissionSession;
                    if (promotedSession == null ||
                        !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                        !ReferenceEquals(promotedSession, session) ||
                        promotedSession.LocalActorSteamId !=
                            exactMaterialization.ActorSteamId ||
                        exactMaterialization.ActorSteamId !=
                            request?.Actor.m_SteamID ||
                        SteamUser.GetSteamID().m_SteamID !=
                            exactMaterialization.ActorSteamId ||
                        !Characters.SteamIdCharacterResolver
                            .TryResolveCurrentLocalWorldObject(
                                out Characters.SteamIdCharacterHandle promotedHandle,
                                out WorldGameObject promotedPlayer, out _) ||
                        promotedHandle == null || promotedPlayer == null ||
                        promotedHandle.SteamId != exactMaterialization.ActorSteamId ||
                        !ReferenceEquals(exactGame.player, promotedPlayer))
                        return false;

                    return ReferenceEquals(activeReceivedNativeEntry, this) &&
                        ReferenceEquals(nativeMaterialization,
                            exactMaterialization) &&
                        ReferenceEquals(exactGame.save, exactSave) &&
                        ReferenceEquals(exactGame.save_slot, exactSlot) &&
                        IsPromotedNativeWorldLifetimeCurrentPassive(
                            promotedSnapshotRetention);
                }

                // Before promotion retain all startup admission and passive
                // materialization guards. In particular, a transfer row alone
                // does not establish an installed typed character.
                if (!IsCurrentReceivedNativeEntryForExactSave(exactSave) ||
                    !IsNativeEntryTargetCurrent(exactMaterialization))
                    return false;

                // The materialization must still belong to the currently
                // authenticated local actor and the exact spawned character.
                ActorOperationSessionBinding currentSession =
                    transport?.WorldEntryAdmissionSession;
                WorldEntryLoadAttempt currentAttempt =
                    transport?.ActiveWorldEntryAttempt;
                if (currentSession == null || currentAttempt == null ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                    !ReferenceEquals(currentSession, session) ||
                    !ReferenceEquals(currentAttempt, attempt) ||
                    !currentAttempt.MatchesSession(currentSession) ||
                    currentSession.LocalActorSteamId != exactMaterialization.ActorSteamId ||
                    exactMaterialization.ActorSteamId != request?.Actor.m_SteamID ||
                    !currentAttempt.Contains(exactMaterialization.ActorSteamId) ||
                    !Characters.SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                        out Characters.SteamIdCharacterHandle handle,
                        out WorldGameObject player, out _) ||
                    handle == null || player == null ||
                    handle.SteamId != exactMaterialization.ActorSteamId ||
                    !ReferenceEquals(exactGame.player, player))
                    return false;

                return ReferenceEquals(activeReceivedNativeEntry, this) &&
                    ReferenceEquals(nativeMaterialization, exactMaterialization) &&
                    ReferenceEquals(exactGame.save, exactSave) &&
                    ReferenceEquals(exactGame.save_slot, exactSlot) &&
                    exactMaterialization.IsPassiveCurrent();
            }

            internal bool IsNativeMaterializationPublished(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this)) return false;
                if (promotedSnapshotRetention != null)
                    return promotedSnapshotRetention.IsPassiveCurrent() &&
                        exactMaterialization.MaterializationReceipt != null &&
                        exactMaterialization.MaterializationReceipt.SourceReference.Equals(
                            exactMaterialization.Reference);
                return exactMaterialization.IsPassiveCurrent() &&
                    IsNativeMaterializationStartCurrent(exactMaterialization);
            }

            private bool IsNativeEntryTargetCurrent(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                if (exactMaterialization == null || nativeGame == null ||
                    nativeSlot == null ||
                    !ReferenceEquals(MainGame.me, nativeGame) ||
                    !string.Equals(nativeSlot.filename_no_extension,
                        exactMaterialization.MaterializedBasename,
                        StringComparison.Ordinal) ||
                    (nativeActivatedRoots == null &&
                     !ReferenceEquals(nativeGame.world_root, nativePriorWorldRoot)))
                    return false;
                if (nativeActivatedRoots != null)
                    return ReferenceEquals(nativeGame.save,
                            exactMaterialization.DecodedSave) &&
                        ReferenceEquals(nativeGame.save_slot, nativeSlot) &&
                        ReferenceEquals(nativeSlot.linked_save,
                            exactMaterialization.DecodedSave) &&
                        nativeActivatedRoots.IsCurrent() &&
                        transport.IsActiveWorldGenerationCurrent(session,
                            attempt.WorldGenerationId, nativeActivatedRoots);
                if (nativeMenu == null ||
                    !ReferenceEquals(GUIElements.me?.saves, nativeMenu))
                    return false;
                if (nativeEntryState < 3)
                    return ReferenceEquals(nativeGame.save, nativePriorSave) &&
                        ReferenceEquals(nativeGame.save_slot, nativePriorSaveSlot) &&
                        nativeSlot.linked_save == null;
                return (ReferenceEquals(nativeGame.save, nativePriorSave) ||
                        ReferenceEquals(nativeGame.save,
                            exactMaterialization.DecodedSave)) &&
                    ReferenceEquals(nativeGame.save_slot, nativeSlot) &&
                    ReferenceEquals(nativeSlot.linked_save,
                        exactMaterialization.DecodedSave);
            }

            internal bool MarkNativeHandoff(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState != 2 || nativeGame == null || nativeSlot == null ||
                    !ReferenceEquals(nativeGame.save, nativePriorSave) ||
                    !ReferenceEquals(nativeGame.save_slot, nativePriorSaveSlot) ||
                    !ReferenceEquals(nativeGame.world_root, nativePriorWorldRoot) ||
                    nativeSlot.linked_save != null ||
                    !exactMaterialization.IsPassiveCurrent())
                    return false;
                nativeEntryState = 3;
                return true;
            }

            internal bool MarkNativeLoadAdmitted(
                ReceivedTypedEntryMaterialization exactMaterialization)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState != 1 || !IsNativeMaterializationCurrent(
                        exactMaterialization)) return false;
                nativeEntryState = 2;
                // Failure custody is now this owner's, whether the native
                // callback ran inside dispatch or later; an entrant route
                // latches that and hands its binding to native startup.
                try { request?.Bootstrap?.OnNativeLoadAdmitted(); }
                catch (Exception) { }
                return true;
            }

            // Until the received world is promoted into play (state 4) the
            // admitted phrase list must stay exactly as captured: native
            // load callbacks run in that window. Once in play, unlocking
            // phrases is normal and the host's technology snapshot replaces
            // the list, so only the admitted DLC markers must stay unlocked.
            private bool IsNativeDlcAdmissionHeld() =>
                nativeEntryState == 4
                    ? nativeDlcAdmission.IsDlcSetHeldDuringPlay(nativeDecodedSave)
                    : nativeDlcAdmission.IsUnchanged(nativeDecodedSave);

            internal bool IsNativeMaterializationDlcCurrent(
                ReceivedTypedEntryMaterialization exactMaterialization,
                bool checkAvailability)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    nativeDlcAdmission == null ||
                    !ReferenceEquals(nativeDecodedSave,
                        exactMaterialization.DecodedSave) ||
                    !ReferenceEquals(nativeDecodedMap,
                        exactMaterialization.DecodedMap) ||
                    !IsNativeDlcAdmissionHeld() ||
                    !ReferenceEquals(nativeDecodedSave.map, nativeDecodedMap))
                    return false;
                if (checkAvailability)
                {
                    for (int i = 0; i < nativeDlcAdmission.RequirementCount; i++)
                    {
                        bool available;
                        try
                        {
                            available = DLCEngine.IsDLCAvailable(
                                nativeDlcAdmission.RequirementAt(i));
                        }
                        catch { return false; }
                        if (!available ||
                            !IsNativeDlcAdmissionHeld() ||
                            !ReferenceEquals(nativeDecodedSave.map, nativeDecodedMap))
                            return false;
                    }
                }
                return true;
            }

            internal bool PromoteNativeWorld(
                ReceivedTypedEntryMaterialization exactMaterialization,
                WorldGenerationNativeRoots exactRoots)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState != 3 || exactRoots == null ||
                    !exactRoots.IsCurrent() ||
                    !ReferenceEquals(MainGame.me, nativeGame) ||
                    !ReferenceEquals(nativeGame.save, exactMaterialization.DecodedSave) ||
                    !ReferenceEquals(nativeGame.save_slot, nativeSlot) ||
                    !ReferenceEquals(nativeSlot.linked_save,
                        exactMaterialization.DecodedSave) ||
                    !transport.IsActiveWorldGenerationCurrent(session,
                        attempt.WorldGenerationId, exactRoots) ||
                    !IsNativeMaterializationDlcCurrent(exactMaterialization,
                        checkAvailability: false) ||
                    !exactMaterialization.IsCurrent() ||
                    !exactMaterialization.IsPassiveCurrent())
                    return false;

                nativeActivatedRoots = exactRoots;
                nativeEntryState = 4;
                if (!TryRetainPromotedSnapshot(exactMaterialization,
                        out NativeWorldSnapshotRetention retention) ||
                    retention == null || !retention.IsPassiveCurrent())
                {
                    nativeActivatedRoots = null;
                    nativeEntryState = 3;
                    return false;
                }
                return true;
            }

            private bool IsPromotedNativeWorldLifetimeCurrentPassive(
                NativeWorldSnapshotRetention exactHandle)
            {
                ReceivedTypedEntryMaterialization exactMaterialization =
                    exactHandle?.MaterializationIdentity;
                WorldGenerationNativeRoots roots = nativeActivatedRoots;
                TypedCheckpointCustody custody =
                    exactMaterialization?.Preparation?.Custody;
                byte[] custodyDigest = custody?.GetNativeDataDigest();
                byte[] materializationDigest =
                    exactMaterialization?.GetNativeDataDigest();
                return exactHandle != null &&
                    ReferenceEquals(promotedSnapshotRetention, exactHandle) &&
                    ReferenceEquals(nativeMaterialization, exactMaterialization) &&
                    ReferenceEquals(activeReceivedNativeEntry, this) &&
                    nativeEntryState == 4 && roots != null && roots.IsCurrent() &&
                    custody != null && typedAdmission != null &&
                    ReferenceEquals(typedAdmission.Custody, custody) &&
                    ReferenceEquals(entrySnapshot?.Manifest,
                        exactMaterialization.Preparation.Manifest) &&
                    ReferenceEquals(entrySnapshot?.Reference,
                        exactMaterialization.Preparation.Reference) &&
                    entrySnapshot != null && entrySnapshot.IsOpen &&
                    nativeDataDigest != null && custodyDigest != null &&
                    materializationDigest != null &&
                    nativeDataLength == exactMaterialization.Preparation.NativeDataByteLength &&
                    TypedCheckpointReader.BytesEqual(nativeDataDigest, custodyDigest) &&
                    TypedCheckpointReader.BytesEqual(nativeDataDigest, materializationDigest) &&
                    ReferenceEquals(custody.DecodedSave,
                        exactMaterialization.DecodedSave) &&
                    ReferenceEquals(custody.DecodedMap,
                        exactMaterialization.DecodedMap) &&
                    ReferenceEquals(MainGame.me, nativeGame) &&
                    ReferenceEquals(nativeGame?.save,
                        exactMaterialization.DecodedSave) &&
                    ReferenceEquals(nativeGame?.save_slot, nativeSlot) &&
                    ReferenceEquals(nativeSlot?.linked_save,
                        exactMaterialization.DecodedSave) &&
                    string.Equals(nativeSlot?.filename_no_extension,
                        exactMaterialization.MaterializedBasename,
                        StringComparison.Ordinal) &&
                    ReferenceEquals(transport, SteamP2PManager.Instance) &&
                    ReferenceEquals(transport?.WorldEntryAdmissionSession, session) &&
                    attempt != null && session != null &&
                    attempt.MatchesSession(session) &&
                    exactMaterialization.ActorSteamId == session.LocalActorSteamId &&
                    exactMaterialization.ActorSteamId == request?.Actor.m_SteamID &&
                    transport.IsActiveWorldGenerationCurrent(session,
                        attempt.WorldGenerationId, roots) &&
                    exactMaterialization.MaterializationReceipt != null &&
                    exactMaterialization.Reference != null &&
                    exactMaterialization.MaterializationReceipt.SourceReference.Equals(
                        exactMaterialization.Reference) &&
                    IsNativeMaterializationDlcCurrent(exactMaterialization,
                        checkAvailability: false);
            }

            internal bool TryGetPromotedTypedCheckpoint(
                GameSave exactSave, out TypedCheckpointCustody custody,
                out NativeWorldSnapshotRetention retention,
                out WorldGenerationNativeRoots roots)
            {
                custody = null;
                retention = null;
                roots = null;
                ReceivedTypedEntryMaterialization exactMaterialization =
                    nativeMaterialization;
                NativeWorldSnapshotRetention captured = promotedSnapshotRetention;
                TypedCheckpointCustody selected =
                    exactMaterialization?.Preparation?.Custody;
                WorldGenerationNativeRoots capturedRoots = nativeActivatedRoots;
                if (captured == null || selected == null || capturedRoots == null ||
                    !ReferenceEquals(selected.DecodedSave, exactSave) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    !captured.IsForCustody(this, selected) ||
                    !captured.IsPassiveCurrent() || !capturedRoots.IsCurrent())
                    return false;
                custody = selected;
                retention = captured;
                roots = capturedRoots;
                return true;
            }

            internal bool IsPromotedTypedWorldCurrent(
                NativeWorldSnapshotRetention exactWorldCustody,
                GameSave exactSave, TypedCheckpointCustody exactCustody,
                WorldGenerationNativeRoots exactRoots = null)
            {
                return ReferenceEquals(promotedSnapshotRetention, exactWorldCustody) &&
                    exactWorldCustody != null &&
                    exactWorldCustody.IsForCustody(this, exactCustody) &&
                    nativeActivatedRoots != null &&
                    (exactRoots == null ||
                     ReferenceEquals(nativeActivatedRoots, exactRoots)) &&
                    ReferenceEquals(exactCustody?.DecodedSave, exactSave) &&
                    exactWorldCustody.IsPassiveCurrent();
            }

            internal bool IsReceivedTypedSourceCurrent(
                GameSave exactSave, byte[] exactDigest, int exactLength)
            {
                ReceivedTypedEntryMaterialization exactMaterialization =
                    nativeMaterialization;
                TypedCheckpointCustody custody =
                    exactMaterialization?.Preparation?.Custody;
                return exactMaterialization != null && custody != null &&
                    ReferenceEquals(custody.DecodedSave, exactSave) &&
                    exactLength == custody.NativeDataByteLength &&
                    TypedCheckpointReader.BytesEqual(
                        custody.GetNativeDataDigest(), exactDigest) &&
                    (promotedSnapshotRetention != null
                        ? promotedSnapshotRetention.IsPassiveCurrent()
                        : custody.IsSourceLifetimeCurrent() &&
                            exactMaterialization.IsPassiveCurrent());
            }

            internal bool TryGetNativeDlcAdmission(
                ReceivedTypedEntryMaterialization exactMaterialization,
                out ReceivedSaveDlcAdmission admission)
            {
                admission = null;
                ReceivedSaveDlcAdmission captured = nativeDlcAdmission;
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    captured == null ||
                    !ReferenceEquals(nativeDecodedSave,
                        exactMaterialization?.DecodedSave) ||
                    !ReferenceEquals(nativeDecodedMap,
                        exactMaterialization?.DecodedMap) ||
                    !ReferenceEquals(nativeDecodedSave?.map, nativeDecodedMap) ||
                    !captured.IsUnchanged(nativeDecodedSave) ||
                    !exactMaterialization.IsPassiveCurrent())
                    return false;
                admission = captured;
                return true;
            }

            internal bool IsExactNativeSave(GameSave exactSave) =>
                exactSave != null && nativeMaterialization != null &&
                ReferenceEquals(nativeMaterialization.DecodedSave, exactSave) &&
                (promotedSnapshotRetention != null
                    ? promotedSnapshotRetention.IsPassiveCurrent()
                    : nativeMaterialization.IsPassiveCurrent());

            /// <summary>
            /// Starts the returning wait after a probe found a local candidate.
            /// The gate is created from the probe's claim and served source, the
            /// first claim is sent now, and nothing is installed. The one-time
            /// setup already made stays in place; the wait holds it.
            /// <para>
            /// Deviations, by design: the claim is built here, at the probe, and
            /// not after SelectedHeadAccepted, because the receiver's dungeon seed
            /// exists only on the decoded save (SaveTransferManager.ReceivedEntry.cs,
            /// NativeWorldSeed). The wait is a fixed <see cref="WorldEntryWaitBudget.ReleaseSeconds"/>
            /// (45 s) from the first send: no readiness budget runs before the native
            /// load (GameLoadSync.WorldEntry.cs starts readyWaitTimer after it), so
            /// the wait is not capped by a remaining readiness budget.
            /// </para>
            /// </summary>
            private bool StartReturningDecisionWait(
                ReceivedTypedEntryMaterialization exactMaterialization,
                JoinerProfileManager profiles,
                NativePreparationFailureScope preparationFailureScope,
                JoinerProfileManager.ReturningEntryProbe probe)
            {
                PendingCheckpointTransferRequest row = pendingCheckpointTransferRequest;
                if (row == null || probe == null || probe.ClaimPayload == null ||
                    probe.ServedDigest == null || row.SelectionAgreement == null ||
                    row.Support == null || row.Attempt == null ||
                    !ReferenceEquals(row.EntryMaterialization, exactMaterialization) ||
                    !row.IsCurrent() || !row.SelectionAgreement.IsPassiveCurrent() ||
                    !ReferenceEquals(profiles, JoinerProfileManager.Instance))
                {
                    FailNativeEntryBeforeRead(
                        "The returning decision could not be awaited.",
                        preparationFailureScope);
                    return false;
                }

                var gate = new ReturningClaimDecisionGate(row.Attempt.HostSteamId,
                    row.TransferId, row.SelectionAgreement.GetDigest(),
                    row.Support.Reference, probe.ClaimPayload, probe.ServedRevision,
                    probe.ServedDigest, Time.realtimeSinceStartup,
                    WorldEntryWaitBudget.ReleaseSeconds);
                if (gate.State != ReturningClaimDecisionGate.GateStep.Waiting)
                {
                    FailNativeEntryBeforeRead(
                        "The returning decision gate could not start.",
                        preparationFailureScope);
                    return false;
                }

                row.ReturningGate = gate;
                nativeReturningScope = preparationFailureScope;
                returningWaitHeld = true;
                if (gate.TryTakeSend(Time.realtimeSinceStartup))
                    TrySendReturningClaimFrame(row, gate.ClaimPayload);
                return true;
            }

            /// <summary>
            /// Releases a native entry that waits for its returning decision when its
            /// row is retired. The wait installed nothing and loaded nothing, so only
            /// the active entry and its state are released: a stale entry would make
            /// the next native entry look superseded.
            /// </summary>
            internal void ReleaseReturningWaitForRetiredRow(PendingCheckpointTransferRequest row)
            {
                if (!returningWaitHeld) return;
                returningWaitHeld = false;
                returningDecisionResumed = true;
                row?.ReturningGate?.Cancel("the row was retired while it awaited the host decision");
                if (ReferenceEquals(activeReceivedNativeEntry, this) &&
                    promotedSnapshotRetention == null)
                {
                    nativeEntryState = 5;
                    activeReceivedNativeEntry = null;
                }
            }

            /// <summary>
            /// Runs each pump tick while a returning entry waits. It resends the
            /// claim on the gate's schedule and resumes the native entry exactly
            /// once: in LocalInstall after a verified Current or CarryForward, and
            /// in Capsule for every other outcome, including the deadline. A row
            /// that is no longer current drops the wait and installs nothing.
            /// </summary>
            internal void TickReturningDecision(PendingCheckpointTransferRequest row,
                double now)
            {
                ReturningClaimDecisionGate gate = row?.ReturningGate;
                if (gate == null || returningDecisionResumed ||
                    !ReferenceEquals(row.EntryOwner, this) ||
                    nativeMaterialization == null) return;

                bool current = row.IsCurrent() &&
                    ReferenceEquals(pendingCheckpointTransferRequest, row) &&
                    ReferenceEquals(row.EntryMaterialization, nativeMaterialization) &&
                    IsNativeMaterializationStartCurrent(nativeMaterialization);
                if (!current)
                {
                    gate.Cancel("the native entry was cancelled while it awaited the host decision");
                    FailNativeEntryBeforeRead(
                        "The returning entry was cancelled before its local record could install.",
                        nativeReturningScope);
                    return;
                }

                gate.Expire(now);
                if (gate.State == ReturningClaimDecisionGate.GateStep.Waiting)
                {
                    if (gate.TryTakeSend(now))
                        TrySendReturningClaimFrame(row, gate.ClaimPayload);
                    return;
                }

                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                if (profiles == null)
                {
                    FailNativeEntryBeforeRead(
                        "The Steam-ID character manager is unavailable.",
                        nativeReturningScope);
                    return;
                }
                // The decision is resolved: resume exactly once. A later tick must not
                // re-enter the entry, even though the gate keeps its verdict.
                returningDecisionResumed = true;
                returningWaitHeld = false;
                BeginNativeEntry(nativeMaterialization,
                    gate.State == ReturningClaimDecisionGate.GateStep.Installable
                        ? JoinerProfileManager.ReturningEntryMode.LocalInstall
                        : JoinerProfileManager.ReturningEntryMode.Capsule);
            }

            private void FailNativeEntryBeforeRead(string reason,
                NativePreparationFailureScope preparationFailureScope = null)
            {
                if (nativeBinding != null)
                    nativeBinding.FailIfCurrent(reason);
                else if (preparationFailureScope != null)
                    ReportNativePreparationFailure(preparationFailureScope, reason);
                else if (nativeProfileAttempt != null)
                    ReportNativeEntryFailure(nativeMaterialization,
                        nativeWorldEntryCycle, null, reason);
                RejectCurrentNativeEntry(nativeMaterialization, reason);
            }

            private bool ReportNativePreparationFailure(
                NativePreparationFailureScope scope, string reason)
            {
                try
                {
                    if (scope == null || !ReferenceEquals(scope.Owner, this) ||
                        !IsNativePreparationFailureScopeCurrent(scope))
                        return false;
                    return scope.LoadSync.FailNativeWorldGenerationActivation(
                        scope.Attempt, scope.Cycle, reason);
                }
                catch { return false; }
            }

            private void RejectCurrentNativeEntry(
                ReceivedTypedEntryMaterialization exactMaterialization,
                string reason)
            {
                if (exactMaterialization == null ||
                    !ReferenceEquals(nativeMaterialization ?? exactMaterialization,
                        exactMaterialization) ||
                    !exactMaterialization.IsPassiveCurrent()) return;
                PendingCheckpointTransferRequest exactRow = row;
                if (exactRow != null && !exactRow.Retired &&
                    ReferenceEquals(pendingCheckpointTransferRequest, exactRow) &&
                    ReferenceEquals(exactRow.EntryMaterialization,
                        exactMaterialization))
                    RejectModernCheckpointTransfer(exactRow, reason);
                if (ReferenceEquals(activeReceivedNativeEntry, this) &&
                    promotedSnapshotRetention == null)
                {
                    nativeEntryState = 5;
                    activeReceivedNativeEntry = null;
                }
            }

            internal void FailNativeEntryAfterHandoff(
                ReceivedTypedEntryMaterialization exactMaterialization,
                object expectedCycle, string reason)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState < 2 || nativeEntryState >= 5 ||
                    !ReferenceEquals(nativeWorldEntryCycle, expectedCycle))
                    return;
                ReportNativeEntryFailure(exactMaterialization, expectedCycle,
                    null, reason);
                RetireNativeWorldForLifecycleTeardown();
            }

            internal void RetireNativeEntryAfterHandoffFailure(
                ReceivedTypedEntryMaterialization exactMaterialization,
                object expectedCycle)
            {
                if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                    !ReferenceEquals(activeReceivedNativeEntry, this) ||
                    nativeEntryState < 2 || nativeEntryState >= 5 ||
                    !ReferenceEquals(nativeWorldEntryCycle, expectedCycle))
                    return;
                RetireNativeWorldForLifecycleTeardown();
            }

            private bool ReportNativeEntryFailure(
                ReceivedTypedEntryMaterialization exactMaterialization,
                object expectedCycle, Func<bool> additionalTargetCurrent,
                string reason)
            {
                try
                {
                    if (!ReferenceEquals(nativeMaterialization, exactMaterialization) ||
                        !ReferenceEquals(activeReceivedNativeEntry, this) ||
                        nativeLoadSync == null ||
                        !ReferenceEquals(GameLoadSync.Instance, nativeLoadSync) ||
                        !ReferenceEquals(nativeWorldEntryCycle, expectedCycle) ||
                        !nativeLoadSync.IsCurrentNativeReadOwner(expectedCycle, attempt))
                        return false;
                    JoinerProfileManager expectedProfiles = nativeProfiles;
                    object expectedProfileAttempt = nativeProfileAttempt;
                    SaveSlotsMenuGUI expectedMenu = nativeMenu;
                    NativeRecoveryRootSnapshot recoveryRoots = null;
                    if (expectedProfileAttempt != null &&
                        !IsNativeMaterializationFailureRecoveryOwner(
                            exactMaterialization, expectedCycle, out recoveryRoots))
                        return false;
                    bool additionalCurrent = additionalTargetCurrent == null ||
                        additionalTargetCurrent();
                    if (!additionalCurrent)
                        return false;
                    bool allowRestoredTarget =
                        additionalTargetCurrent != null && nativeEntryState == 3;
                    bool passiveRecoveryOwner = expectedProfileAttempt == null ||
                        IsNativeMaterializationFailureRecoveryOwnerPassive(
                            exactMaterialization, expectedCycle, expectedProfiles,
                            expectedProfileAttempt, expectedMenu, recoveryRoots,
                            allowRestoredPreActivationTarget: allowRestoredTarget);
                    if (!passiveRecoveryOwner)
                        return false;
                    return nativeLoadSync.FailNativeWorldGenerationActivation(
                        attempt, expectedCycle, reason);
                }
                catch { return false; }
            }

            internal void RetireNativeWorldForLifecycleTeardown()
            {
                NativeWorldSnapshotRetention retention = promotedSnapshotRetention;
                if (retention != null)
                    retention.TryRetireExact();
                else if (nativeMaterialization != null &&
                    ReferenceEquals(activeReceivedNativeEntry, this))
                    RetireExact();
                nativeEntryState = 5;
                if (ReferenceEquals(activeReceivedNativeEntry, this))
                    activeReceivedNativeEntry = null;
                nativeBinding = null;
                nativeMaterialization = null;
                nativeMenu = null;
                nativeSlot = null;
                nativeGame = null;
                nativeLoadSync = null;
                nativeProfiles = null;
                nativeProfilePreparation = null;
                nativeProfileAttempt = null;
                nativeActivatedRoots = null;
            }
        }
    }
}
