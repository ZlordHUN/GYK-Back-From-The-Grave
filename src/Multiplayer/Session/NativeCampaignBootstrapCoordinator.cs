using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pins the real native new-game ingress and its two timers. Until a
    /// durable H2 and own-install continuation exists, it refuses the native
    /// completion action and visibly fails the exact load owner.
    /// </summary>
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        internal enum BeginResult
        {
            NotApplicable,
            Started,
            Refused
        }

        private sealed class NativeBootstrapRefusalException : Exception
        {
            internal static readonly NativeBootstrapRefusalException Instance =
                new NativeBootstrapRefusalException();

            private NativeBootstrapRefusalException()
                : base("The owned native bootstrap was refused before story/save continuation.") { }
        }

        internal sealed partial class Attempt
        {
            private const BindingFlags PriorRootFields = BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private const BindingFlags NativeSingletonFields = BindingFlags.Static |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private const BindingFlags NativeUnityObjectFields = BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private static readonly FieldInfo NativePlayerInventoryField =
                typeof(WorldGameObject).GetField("_data", PriorRootFields);
            private static readonly FieldInfo NativeSaveInventoryField =
                typeof(GameSave).GetField("_inventory", PriorRootFields);
            private static readonly FieldInfo NativeGuiElementsInstanceField =
                typeof(GUIElements).GetField("_instance", NativeSingletonFields);
            private static readonly FieldInfo NativeEnvironmentEngineInstanceField =
                typeof(EnvironmentEngine).GetField("_me", NativeSingletonFields);
            private static readonly FieldInfo NativeUnityObjectCachedPointerField =
                typeof(UnityEngine.Object).GetField("m_CachedPtr",
                    NativeUnityObjectFields);
            private static readonly bool NativeGuiElementsInstanceFieldValid =
                HasExpectedNativeFieldShape(NativeGuiElementsInstanceField,
                    typeof(GUIElements), typeof(GUIElements), isStatic: true,
                    "_instance");
            private static readonly bool NativeEnvironmentEngineInstanceFieldValid =
                HasExpectedNativeFieldShape(NativeEnvironmentEngineInstanceField,
                    typeof(EnvironmentEngine), typeof(EnvironmentEngine), isStatic: true,
                    "_me");
            private static readonly bool NativeUnityObjectCachedPointerFieldValid =
                HasExpectedNativeFieldShape(NativeUnityObjectCachedPointerField,
                    typeof(UnityEngine.Object), typeof(IntPtr), isStatic: false,
                    "m_CachedPtr");
            private static AccessTools.FieldRef<GUIElements>
                NativeGuiElementsInstanceReader =
                    CreateNativeGuiElementsInstanceReader();
            private static AccessTools.FieldRef<EnvironmentEngine>
                NativeEnvironmentEngineInstanceReader =
                    CreateNativeEnvironmentEngineInstanceReader();
            private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>
                NativeUnityObjectCachedPointerReader =
                    CreateNativeUnityObjectCachedPointerReader();
            private readonly SaveSlotsMenuGUI menu;
            private readonly MainGame game;
            private readonly GameSave priorSave;
            private readonly SaveSlotData priorSlot;
            private readonly SteamLobbyManager lobby;
            private readonly ulong lobbyId;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldEntryLoadAttempt loadAttempt;
            private readonly ulong worldGenerationId;
            private readonly GameLoadSync loadSync;
            private readonly object cycle;
            private readonly World world;
            private readonly Transform worldRoot;
            private readonly object player;
            private readonly object playerCharacter;
            private readonly GUIElements gui;
            private readonly SaveSlotsMenuGUI guiSaveMenu;
            private readonly MainMenuGUI mainMenu;
            private readonly DialogGUI dialog;
            private readonly LobbyGUI lobbyGui;
            private readonly JoinerProfileManager profiles;
            private readonly object profileAttempt;
            private readonly object profilePreparation;
            private readonly OnlineCoopManager online;
            private readonly CosmeticsSync cosmetics;
            private readonly EnvironmentEngine environment;
            private string saveFolder;
            internal NativeBootstrapOriginCustody.OriginLease origin;
            private readonly GJCommons.VoidDelegate originalLoaded;
            private Action originalCompletion;
            private Action wrappedCompletion;
            private GJCommons.VoidDelegate effectiveLoaded;
            private int worldGenerationBindingCaptured;
            private GameSave newSave;
            private Item freshInventory;
            private FieldInfo freshInventoryField;
            private FieldInfo priorPlayerInventoryField;
            private FieldInfo priorSaveInventoryField;
            private Item priorPlayerInventory;
            private Item priorSaveInventory;
            private int priorInventoryRootsCaptured;
            private NativeBootstrapFreshSourceSnapshot freshSourceSnapshot;
            private SteamIdCharacterHandle freshProfileHandle;
            private CharacterHandleContinuation freshProfileContinuation;
            private CosmeticsSync.NativeBootstrapAppearanceCapture freshProfileAppearance;
            private NativeBootstrapProfileBodyContent freshProfileContent;
            private ulong freshProfileRegistryGeneration;
            private int retired;
            private int createNewSaveReturned;
            private int inventoryCaptured;
            private int secondTimerScheduled;
            private int nativeCompletionBoundaryReached;
            private int lobbyRetirementStarted;
            private int capturedPreparationRetired;
            private int freshProfileCaptureStarted;
            private int freshProfileCaptureActive;
            private string nativeBootstrapFailureReason;

#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            private static int nativeBootstrapH1IdentityFenceCallsForTest;
            internal static int NativeBootstrapH1IdentityFenceCallsForTest =>
                Volatile.Read(ref nativeBootstrapH1IdentityFenceCallsForTest);
#endif

            [System.Diagnostics.Conditional("NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST")]
            private static void RecordNativeBootstrapH1IdentityFenceForTest()
            {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                Interlocked.Increment(ref nativeBootstrapH1IdentityFenceCallsForTest);
#endif
            }

            private static bool HasExpectedNativeFieldShape(FieldInfo field,
                Type declaringType, Type fieldType, bool isStatic, string name)
            {
                try
                {
                    return field != null && declaringType != null &&
                        field.Name == name &&
                        ReferenceEquals(field.DeclaringType, declaringType) &&
                        ReferenceEquals(field.ReflectedType, declaringType) &&
                        ReferenceEquals(field.Module, declaringType.Module) &&
                        ReferenceEquals(field.FieldType, fieldType) &&
                        field.IsPrivate && field.IsStatic == isStatic &&
                        !field.IsLiteral && field.MetadataToken > 0;
                }
                catch (Exception) { return false; }
            }

            private static AccessTools.FieldRef<GUIElements>
                CreateNativeGuiElementsInstanceReader()
            {
                try
                {
                    return NativeGuiElementsInstanceFieldValid
                        ? AccessTools.StaticFieldRefAccess<GUIElements>(
                            NativeGuiElementsInstanceField)
                        : null;
                }
                catch (Exception) { return null; }
            }

            private static AccessTools.FieldRef<EnvironmentEngine>
                CreateNativeEnvironmentEngineInstanceReader()
            {
                try
                {
                    return NativeEnvironmentEngineInstanceFieldValid
                        ? AccessTools.StaticFieldRefAccess<EnvironmentEngine>(
                            NativeEnvironmentEngineInstanceField)
                        : null;
                }
                catch (Exception) { return null; }
            }

            private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>
                CreateNativeUnityObjectCachedPointerReader()
            {
                try
                {
                    return NativeUnityObjectCachedPointerFieldValid
                        ? AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>(
                            NativeUnityObjectCachedPointerField)
                        : null;
                }
                catch (Exception) { return null; }
            }

            private static object ReadNativeSingletonRoot<T>(FieldInfo rootField,
                AccessTools.FieldRef<T> reader)
                where T : class
            {
                if (reader != null)
                {
                    try { return reader(); }
                    catch (Exception) { }
                }

                return rootField.GetValue(null);
            }

            private static bool TryReadNativeUnityObjectLiveness(object value,
                out bool isLive)
            {
                isLive = false;
                if (ReferenceEquals(value, null)) return true;
                if (!(value is UnityEngine.Object) ||
                    !NativeUnityObjectCachedPointerFieldValid)
                    return false;

                try
                {
                    IntPtr pointer;
                    AccessTools.FieldRef<UnityEngine.Object, IntPtr> reader =
                        NativeUnityObjectCachedPointerReader;
                    if (reader != null)
                    {
                        try { pointer = reader((UnityEngine.Object)value); }
                        catch (Exception)
                        {
                            object rawPointer = NativeUnityObjectCachedPointerField
                                .GetValue(value);
                            if (!(rawPointer is IntPtr reflectedPointer))
                                return false;
                            pointer = reflectedPointer;
                        }
                    }
                    else
                    {
                        object rawPointer = NativeUnityObjectCachedPointerField
                            .GetValue(value);
                        if (!(rawPointer is IntPtr reflectedPointer))
                            return false;
                        pointer = reflectedPointer;
                    }

                    isLive = pointer != IntPtr.Zero;
                    return true;
                }
                catch (Exception) { return false; }
            }

            private static bool RawUnitySingletonMatches<T>(FieldInfo rootField,
                bool exactMetadata, AccessTools.FieldRef<T> reader,
                object expected)
                where T : class
            {
                if (!exactMetadata || ReferenceEquals(expected, null))
                    return false;

                try
                {
                    object current = ReadNativeSingletonRoot(rootField, reader);
                    return ReferenceEquals(current, expected) &&
                        TryReadNativeUnityObjectLiveness(expected,
                            out bool isLive) && isLive;
                }
                catch (Exception) { return false; }
            }

            private bool NativePayloadOwnerRawSingletonIdentityCurrent()
            {
                return RawUnitySingletonMatches(NativeGuiElementsInstanceField,
                        NativeGuiElementsInstanceFieldValid,
                        NativeGuiElementsInstanceReader, gui) &&
                    RawUnitySingletonMatches(NativeEnvironmentEngineInstanceField,
                        NativeEnvironmentEngineInstanceFieldValid,
                        NativeEnvironmentEngineInstanceReader, environment) &&
                    ReferenceEquals(SteamLobbyManager.ExistingInstance, lobby) &&
                    ReferenceEquals(SteamP2PManager.ExistingInstance, transport);
            }

#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            internal bool IsNativePayloadOwnerPassiveIdentityForH1StorageSnapshotCurrent(
                NativePayloadOwner candidate, GameSave save, Item inventory,
                bool requireEncoderEvidence)
            {
                RecordNativeBootstrapH1IdentityFenceForTest();
                return IsNativePayloadOwnerPassiveIdentityCurrent(candidate,
                    save, inventory, requireEncoderEvidence);
            }
#endif

            // Source-linked capture-only suites must opt into their explicitly
            // bounded legacy test seam. Product/default builds fail closed
            // unless the H1 publication partial reserves its namespace first.
            partial void BeforeNativeCreationForH1(ref bool mayContinue);
            partial void DisposeNativeBootstrapH1AttemptResources();
            partial void ValidateNativeFreshInventoryForH1(
                InventoryInitScope scope, GameSave save,
                object previousInventory, bool originalRan, Item candidate,
                ref bool accepted);
            partial void PreserveNativeBootstrapReleaseAdmission(
                SteamIdCharacterHandle handle,
                CharacterHandleContinuation continuation,
                ulong registryGeneration);

            internal bool MayStartNativeCreationForH1()
            {
#if NATIVE_BOOTSTRAP_CAPTURE_ONLY_BOUNDARY_TEST
                bool mayContinue = true;
#else
                bool mayContinue = false;
#endif
                BeforeNativeCreationForH1(ref mayContinue);
                return mayContinue;
            }

            internal Attempt(SaveSlotsMenuGUI ownedMenu, MainGame ownedGame,
                SteamLobbyManager ownedLobby, ulong ownedLobbyId,
                SteamP2PManager ownedTransport,
                ActorOperationSessionBinding ownedSession,
                WorldEntryLoadAttempt ownedAttempt, GameLoadSync ownedLoadSync,
                object ownedCycle, World ownedWorld, Transform ownedWorldRoot,
                string ownedSaveFolder,
                NativeBootstrapOriginCustody.OriginLease ownedOrigin,
                GJCommons.VoidDelegate ownedLoaded)
            {
                menu = ownedMenu;
                game = ownedGame;
                priorSave = ownedGame?.save;
                priorSlot = ownedGame?.save_slot;
                lobby = ownedLobby;
                lobbyId = ownedLobbyId;
                transport = ownedTransport;
                session = ownedSession;
                loadAttempt = ownedAttempt;
                worldGenerationId = ownedAttempt.WorldGenerationId;
                loadSync = ownedLoadSync;
                cycle = ownedCycle;
                world = ownedWorld;
                worldRoot = ownedWorldRoot;
                player = ownedGame?.player;
                playerCharacter = ownedGame?.player_char;
                gui = GUIElements.me;
                guiSaveMenu = gui?.saves;
                mainMenu = gui?.main_menu;
                dialog = gui?.dialog;
                lobbyGui = LobbyGUI.Instance;
                profiles = JoinerProfileManager.Instance;
                profileAttempt = profiles?.PreparedCharacterLoadAttempt;
                profilePreparation = profiles?.PendingCharacterLoadPreparation;
                online = OnlineCoopManager.Instance;
                cosmetics = CosmeticsSync.Instance;
                environment = EnvironmentEngine.me;
                saveFolder = ownedSaveFolder;
                origin = ownedOrigin;
                originalLoaded = ownedLoaded;
                priorInventoryRootsCaptured =
                    CapturePriorInventoryRootsAtAttemptStart() ? 1 : 0;
            }

            internal GameSave NewSave => newSave;
            internal Item FreshInventory => freshInventory;
            internal NativeBootstrapFreshSourceSnapshot FreshProfileSourceSnapshot =>
                freshSourceSnapshot;
            internal CosmeticsSync.NativeBootstrapAppearanceCapture FreshBootstrapAppearance =>
                freshProfileAppearance;
            internal NativeBootstrapProfileBodyContent FreshBootstrapProfileContent =>
                freshProfileContent;
            internal SaveSlotsMenuGUI Menu => menu;
            internal Action WrappedCompletion => wrappedCompletion;
            internal bool HasFreshNativeBoundaryCapture =>
                Volatile.Read(ref nativeCompletionBoundaryReached) != 0 &&
                Volatile.Read(ref inventoryCaptured) != 0 && IsCurrent;
            internal string NativeBootstrapFailureReason => nativeBootstrapFailureReason;

            private bool RootsAndSessionCurrent()
            {
                return ReferenceEquals(MainGame.me, game) && !MainGame.game_started &&
                    ReferenceEquals(game.world, world) &&
                    ReferenceEquals(game.world_root, worldRoot) &&
                    ReferenceEquals(game.player, player) &&
                    ReferenceEquals(game.player_char, playerCharacter) &&
                    ReferenceEquals(GUIElements.me, gui) &&
                    ReferenceEquals(gui?.saves, guiSaveMenu) &&
                    ReferenceEquals(gui?.main_menu, mainMenu) &&
                    ReferenceEquals(gui?.dialog, dialog) &&
                    ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
                    ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                    ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                        profileAttempt) &&
                    ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                        profilePreparation) &&
                    ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
                    ReferenceEquals(EnvironmentEngine.me, environment) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    lobby.IsInLobby && lobby.IsHost &&
                    lobby.CurrentLobbyID.m_SteamID == lobbyId && lobbyId != 0UL &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                    loadAttempt.WorldGenerationId == worldGenerationId &&
                    session.Role == ActorOperationSessionRole.Host &&
                    session.LocalActorSteamId != 0UL &&
                    session.LocalActorSteamId == session.HostSteamId &&
                    session.LobbyId == lobbyId && loadAttempt.IsNewGame &&
                    loadAttempt.MatchesSession(session) &&
                    transport.IsCurrentWorldEntryAdmissionSession(session) &&
                    transport.IsCurrentWorldEntryAttempt(loadAttempt) &&
                    ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                    loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) &&
                    origin != null && origin.IsBoundTo(game, world, worldRoot);
            }

            private bool CapturedProfileStateCurrent =>
                ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                    profileAttempt) &&
                (ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                    profilePreparation) ||
                 (profilePreparation != null &&
                  Volatile.Read(ref capturedPreparationRetired) != 0 &&
                  profiles?.PendingCharacterLoadPreparation == null));

            internal bool IsCapturedIngressOwnerCurrent
            {
                get
                {
                    try
                    {
                        if (Volatile.Read(ref retired) != 0 ||
                            !ReferenceEquals(CurrentSnapshot(), this) ||
                            !ReferenceEquals(MainGame.me, game) ||
                            MainGame.game_started ||
                            !ReferenceEquals(game?.world, world) ||
                            !ReferenceEquals(game?.world_root, worldRoot) ||
                            !ReferenceEquals(game?.player, player) ||
                            !ReferenceEquals(game?.player_char, playerCharacter) ||
                            !ReferenceEquals(GUIElements.me, gui) ||
                            !ReferenceEquals(gui?.saves, guiSaveMenu) ||
                            !ReferenceEquals(gui?.main_menu, mainMenu) ||
                            !ReferenceEquals(gui?.dialog, dialog) ||
                            !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                            !CapturedProfileStateCurrent ||
                            !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                            !ReferenceEquals(CosmeticsSync.Instance, cosmetics) ||
                            !ReferenceEquals(EnvironmentEngine.me, environment) ||
                            !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                            !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                            !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                            !ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) ||
                            loadAttempt.WorldGenerationId != worldGenerationId)
                            return false;
                        bool roleMatches = session.Role == ActorOperationSessionRole.Host
                            ? lobby.IsHost && session.LocalActorSteamId == session.HostSteamId
                            : session.Role == ActorOperationSessionRole.Client &&
                              !lobby.IsHost && session.LocalActorSteamId != session.HostSteamId;
                        return roleMatches && lobby.IsInLobby && lobbyId != 0UL &&
                            lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                            session.LocalActorSteamId != 0UL &&
                            session.HostSteamId != 0UL && session.LobbyId == lobbyId &&
                            loadAttempt.IsNewGame && loadAttempt.MatchesSession(session) &&
                            transport.IsCurrentWorldEntryAdmissionSession(session) &&
                            transport.IsCurrentWorldEntryAttempt(loadAttempt) &&
                            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                            loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) &&
                            Volatile.Read(ref retired) == 0 &&
                            ReferenceEquals(CurrentSnapshot(), this);
                    }
                    catch (Exception) { return false; }
                }
            }

            /// <summary>
            /// Callback-free terminal check used after active identity and
            /// save-folder reads. Installed-graph inspection must be followed
            /// by this exact owner check before the next native effect.
            /// </summary>
            internal bool IsNativeBoundaryPassiveCurrent
            {
                get
                {
                    try
                    {
                        GameSave expectedSave = newSave ?? priorSave;
                        return Volatile.Read(ref retired) == 0 &&
                            game != null && world != null && worldRoot != null &&
                            gui != null && lobby != null && transport != null &&
                            session != null && loadAttempt != null && loadSync != null &&
                            ReferenceEquals(CurrentSnapshot(), this) &&
                            ReferenceEquals(MainGame.me, game) && !MainGame.game_started &&
                            ReferenceEquals(game?.world, world) &&
                            ReferenceEquals(game?.world_root, worldRoot) &&
                            ReferenceEquals(game?.player, player) &&
                            ReferenceEquals(game?.player_char, playerCharacter) &&
                            ReferenceEquals(GUIElements.me, gui) &&
                            ReferenceEquals(gui?.saves, guiSaveMenu) &&
                            ReferenceEquals(gui?.main_menu, mainMenu) &&
                            ReferenceEquals(gui?.dialog, dialog) &&
                            ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
                            CapturedProfileStateCurrent &&
                            ReferenceEquals(OnlineCoopManager.Instance, online) &&
                            ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
                            ReferenceEquals(EnvironmentEngine.me, environment) &&
                            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                            lobby.IsInLobby && lobby.IsHost && lobbyId != 0UL &&
                            lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                            ReferenceEquals(SteamP2PManager.Instance, transport) &&
                            ReferenceEquals(transport?.WorldEntryAdmissionSession, session) &&
                            ReferenceEquals(transport?.ActiveWorldEntryAttempt, loadAttempt) &&
                            session.Role == ActorOperationSessionRole.Host &&
                            session.LocalActorSteamId != 0UL &&
                            session.LocalActorSteamId == session.HostSteamId &&
                            session.LobbyId == lobbyId &&
                            loadAttempt.WorldGenerationId == worldGenerationId &&
                            loadAttempt.IsNewGame &&
                            ActorOperationSession.TryGetCurrent(session.LobbyId,
                                session.LocalActorSteamId, session.HostSteamId,
                                out ActorOperationSessionBinding currentSession, out _) &&
                            ReferenceEquals(currentSession, session) &&
                            ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                                session.LocalActorSteamId,
                                out ActorOperationSessionBinding localSession) &&
                            ReferenceEquals(localSession, session) &&
                            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                            ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) &&
                            ReferenceEquals(loadSync.CurrentWorldEntryAttempt, loadAttempt) &&
                            loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) &&
                            ReferenceEquals(game.save, expectedSave) &&
                            ReferenceEquals(game.save_slot, priorSlot) &&
                            (origin == null || origin.IsPassivelyBoundTo(
                                game, world, worldRoot, out _));
                    }
                    catch (Exception) { return false; }
                }
            }

            internal bool TryBindIngressInputs(string folder,
                NativeBootstrapOriginCustody.OriginLease capturedOrigin)
            {
                if (string.IsNullOrWhiteSpace(folder) || capturedOrigin == null ||
                    !capturedOrigin.IsBoundTo(game, world, worldRoot) ||
                    !IsCapturedIngressOwnerCurrent) return false;
                saveFolder = folder;
                origin = capturedOrigin;
                return IsCurrentBeforeAssignment;
            }

            internal bool IsCurrent
            {
                get
                {
                    try
                    {
                        if (Volatile.Read(ref retired) != 0 ||
                            !ReferenceEquals(CurrentSnapshot(), this) ||
                            !RootsAndSessionCurrent()) return false;
                        string liveFolder = PlatformSpecific.GetSaveFolder();
                        if (!string.Equals(saveFolder, liveFolder,
                                StringComparison.Ordinal) ||
                            !RootsAndSessionCurrent())
                            return false;
                        GameSave expected = newSave ?? priorSave;
                        return ReferenceEquals(game.save, expected) &&
                            ReferenceEquals(game.save_slot, priorSlot) &&
                            Volatile.Read(ref retired) == 0 &&
                            ReferenceEquals(CurrentSnapshot(), this);
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                }
            }

            internal bool IsCurrentBeforeAssignment =>
                IsCurrent && newSave == null &&
                ReferenceEquals(game.save, priorSave) &&
                ReferenceEquals(game.save_slot, priorSlot);

            internal bool IsCapturedInputsBeforeAssignment
            {
                get
                {
                    try
                    {
                        if (Volatile.Read(ref retired) != 0 ||
                            !RootsAndSessionCurrent() ||
                            !ReferenceEquals(game.save, priorSave) ||
                            !ReferenceEquals(game.save_slot, priorSlot))
                            return false;
                        string liveFolder = PlatformSpecific.GetSaveFolder();
                        return string.Equals(saveFolder, liveFolder,
                                StringComparison.Ordinal) &&
                            RootsAndSessionCurrent() &&
                            ReferenceEquals(game.save, priorSave) &&
                            ReferenceEquals(game.save_slot, priorSlot);
                    }
                    catch (Exception) { return false; }
                }
            }

            internal bool IsBoundToNewSave(GameSave save) =>
                save != null && newSave != null && ReferenceEquals(newSave, save) &&
                IsCurrent && ReferenceEquals(game.save, save);

            internal bool TryBeginInventoryInit(GameSave save,
                NativeCampaignBootstrapIngress.NativeShapes shapes,
                out object previousInventory)
            {
                previousInventory = null;
                TimerRecord timer = CurrentTimer;
                // Pin the retained actor/save Item roots before the first
                // callback-capable timer/session checks. These raw identities
                // are only exclusion evidence; the admitted Attempt and
                // session still provide capture authority.
                if (!ReferenceEquals(timer?.Owner, this) || timer.Ordinal != 1 ||
                    !ReferenceEquals(save, newSave) ||
                    !ReferenceEquals(game?.save, save) ||
                    Volatile.Read(ref inventoryCaptured) != 0 ||
                    !TryPinPriorInventoryRoots(shapes))
                    return Fail("Native inventory initialization did not belong to the exact first timer and save.");
                if (!IsExactFirstTimer(timer) ||
                    !PriorInventoryRootsCurrent(null) ||
                    !IsBoundToNewSave(save) ||
                    !PriorInventoryRootsCurrent(null))
                    return Fail("The retained prior Item roots changed before native inventory initialization.");
                try
                {
                    previousInventory = shapes.GameSaveInventory.GetValue(save);
                    if (!PriorInventoryRootsCurrent(previousInventory as Item) ||
                        !IsCurrent ||
                        !PriorInventoryRootsCurrent(previousInventory as Item) ||
                        !ReferenceEquals(CurrentTimer, timer))
                        return Fail("The retained prior Item roots changed before native inventory initialization.");
                    return true;
                }
                catch (Exception)
                {
                    return Fail("The fresh native inventory field could not be read before its producer ran.");
                }
            }

            private bool TryPinPriorInventoryRoots(
                NativeCampaignBootstrapIngress.NativeShapes shapes)
            {
                try
                {
                    return Volatile.Read(ref priorInventoryRootsCaptured) == 1 &&
                        shapes?.MainGamePlayer != null &&
                        shapes.WorldGameObjectInventory != null &&
                        shapes.GameSaveInventory != null &&
                        ReferenceEquals(shapes.WorldGameObjectInventory,
                            priorPlayerInventoryField) &&
                        ReferenceEquals(shapes.GameSaveInventory,
                            priorSaveInventoryField) &&
                        ReferenceEquals(shapes.MainGamePlayer.GetValue(game), player) &&
                        PriorInventoryRootsCurrent(null);
                }
                catch (Exception) { return false; }
            }

            private bool CapturePriorInventoryRootsAtAttemptStart()
            {
                try
                {
                    if (game == null ||
                        NativePlayerInventoryField?.FieldType != typeof(Item) ||
                        !NativePlayerInventoryField.IsPrivate ||
                        NativePlayerInventoryField.IsStatic ||
                        NativeSaveInventoryField?.FieldType != typeof(Item) ||
                        !NativeSaveInventoryField.IsPrivate ||
                        NativeSaveInventoryField.IsStatic ||
                        !ReferenceEquals(game?.player, player) ||
                        !ReferenceEquals(game?.save, priorSave))
                        return false;

                    Item playerItem = player == null ? null :
                        NativePlayerInventoryField.GetValue(player) as Item;
                    Item saveItem = priorSave == null ? null :
                        NativeSaveInventoryField.GetValue(priorSave) as Item;
                    priorPlayerInventoryField = NativePlayerInventoryField;
                    priorSaveInventoryField = NativeSaveInventoryField;
                    priorPlayerInventory = playerItem;
                    priorSaveInventory = saveItem;
                    return true;
                }
                catch (Exception) { return false; }
            }

            private bool PriorInventoryRootsCurrent(Item candidate)
            {
                try
                {
                    if (Volatile.Read(ref priorInventoryRootsCaptured) != 1 ||
                        priorPlayerInventoryField == null ||
                        priorSaveInventoryField == null ||
                        (!ReferenceEquals(candidate, null) &&
                         (ReferenceEquals(candidate, priorPlayerInventory) ||
                          ReferenceEquals(candidate, priorSaveInventory))))
                        return false;

                    // These are exclusion roots captured from the managed
                    // prior game state. The player is deliberately held as
                    // object: Unity may destroy its prefab before the native
                    // inventory timer while leaving the managed _data value
                    // intact. Match the original CLR-null/field-read
                    // semantics; cached native liveness is only relevant to
                    // the GUI/environment singleton roots above.
                    Item livePlayerInventory = ReferenceEquals(player, null)
                        ? null : priorPlayerInventoryField.GetValue(player) as Item;
                    Item livePriorSaveInventory = ReferenceEquals(priorSave, null) ? null :
                        priorSaveInventoryField.GetValue(priorSave) as Item;
                    return ReferenceEquals(livePlayerInventory,
                            priorPlayerInventory) &&
                        ReferenceEquals(livePriorSaveInventory, priorSaveInventory);
                }
                catch (Exception) { return false; }
            }

            internal void CompleteInventoryInit(InventoryInitScope scope, GameSave save,
                object previousInventory, bool originalRan,
                NativeCampaignBootstrapIngress.NativeShapes shapes)
            {
                // This is the normal-return edge of the exact native inventory
                // producer. Pin the full raw source before any currentness,
                // account, lobby, or cosmetics query can call back into native
                // code and change values that would otherwise be sampled late.
                if (!originalRan || save == null || shapes?.GameSaveInventory == null)
                {
                    Fail("The native inventory producer did not return a capturable save field.");
                    return;
                }

                Item createdAtReturn = null;
                if (originalRan && save != null && shapes?.GameSaveInventory != null)
                {
                    try { createdAtReturn = shapes.GameSaveInventory.GetValue(save) as Item; }
                    catch (Exception) { createdAtReturn = null; }
                }
                bool h1RecipeAccepted = true;
                ValidateNativeFreshInventoryForH1(scope, save, previousInventory,
                    originalRan, createdAtReturn, ref h1RecipeAccepted);
                if (createdAtReturn == null ||
                    ReferenceEquals(createdAtReturn, previousInventory) ||
                    !h1RecipeAccepted ||
                    !PriorInventoryRootsCurrent(createdAtReturn) ||
                    Interlocked.CompareExchange(ref inventoryCaptured, 1, 0) != 0 ||
                    !NativeBootstrapFreshSourceSnapshot.TryCapture(
                        save, createdAtReturn, shapes.GameSaveInventory, origin,
                        out NativeBootstrapFreshSourceSnapshot sourceSnapshot))
                {
                    Fail("Native InitPlayersInventory returned without one exact, supported fresh source snapshot.");
                    return;
                }

                freshInventory = createdAtReturn;
                freshInventoryField = shapes.GameSaveInventory;
                freshSourceSnapshot = sourceSnapshot;

                // IsExactFirstTimer reaches the active transport/folder graph.
                // At this raw-snapshot boundary use only the pinned timer
                // identity, then the callback-free owner/source proof; active
                // identity reads below are individually fenced.
                TimerRecord timer = CurrentTimer;
                if (!ReferenceEquals(timer?.Owner, this) ||
                    timer.Ordinal != 1 ||
                    !ReferenceEquals(firstTimer, timer) ||
                    !ReferenceEquals(CurrentTimer, timer) ||
                    !IsFreshCaptureAttemptPassiveCurrent(save, createdAtReturn))
                {
                    Fail("The native inventory method did not complete under its exact first-timer owner.");
                    return;
                }
                if (!TryCaptureFreshBootstrapProfileContent(createdAtReturn))
                    Fail("The exact pre-quest native profile content could not be frozen safely.");
            }

            private bool TryCaptureFreshBootstrapProfileContent(Item created)
            {
                if (created == null || !ReferenceEquals(created, freshInventory) ||
                    Interlocked.CompareExchange(ref freshProfileCaptureStarted, 1, 0) != 0 ||
                    !IsFreshCaptureAttemptPassiveCurrent(newSave, created))
                    return false;

                ulong registryGeneration = SteamIdCharacterResolver.SessionGeneration;
                if (!SteamIdCharacterResolver.IsSessionActive ||
                    registryGeneration != SteamIdCharacterResolver.SessionGeneration)
                    return false;
                bool localResolved = SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle handle, out _);
                if (!IsFreshCaptureAttemptPassiveCurrent(newSave, created) ||
                    !localResolved || registryGeneration !=
                        SteamIdCharacterResolver.SessionGeneration ||
                    handle == null || handle.SteamId == 0UL ||
                    handle.SteamId != session.LocalActorSteamId ||
                    handle.SteamId != session.HostSteamId ||
                    session.Role != ActorOperationSessionRole.Host ||
                    session.LobbyId != lobbyId)
                    return false;
                if (!SteamIdCharacterResolver.TryCapture(handle,
                        out CharacterHandleContinuation continuation,
                        out _) ||
                    !IsFreshCaptureAttemptPassiveCurrent(newSave, created) ||
                    registryGeneration != SteamIdCharacterResolver.SessionGeneration)
                    return false;
                if (!SteamIdCharacterResolver.TryResume(continuation,
                        out SteamIdCharacterHandle resumed,
                        out _) ||
                    !IsFreshCaptureAttemptPassiveCurrent(newSave, created) ||
                    !ReferenceEquals(handle, resumed) ||
                    registryGeneration != SteamIdCharacterResolver.SessionGeneration)
                    return false;

                freshProfileHandle = handle;
                freshProfileContinuation = continuation;
                freshProfileRegistryGeneration = registryGeneration;
                PreserveNativeBootstrapReleaseAdmission(handle, continuation,
                    registryGeneration);
                Volatile.Write(ref freshProfileCaptureActive, 1);
                try
                {
                    if (!IsFreshProfileCaptureActiveCurrent(newSave, created, null))
                        return false;
                    if (cosmetics == null || profiles == null ||
                        !cosmetics.TryCaptureNativeBootstrapDefaultAppearance(
                            handle.SteamId,
                            () => IsFreshProfileCapturePassiveOwnerCurrent(
                                newSave, created),
                            out CosmeticsSync.NativeBootstrapAppearanceCapture appearance,
                            out _) || appearance == null ||
                        !IsFreshCaptureAttemptPassiveCurrent(newSave, created) ||
                        !appearance.IsPassivelyCurrent())
                        return false;

                    freshProfileAppearance = appearance;
                    if (!IsFreshProfileCaptureActiveCurrent(newSave, created,
                            appearance) ||
                        !profiles.TryCaptureNativeBootstrapFreshProfileBody(
                            this,
                            out NativeBootstrapProfileBodyContent content,
                            out INativeBootstrapProfileSourceEvidence sourceEvidence,
                            out _) ||
                        content == null || content.OwnerSteamId != handle.SteamId ||
                        !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(content.ProfileFormatVersion) ||
                        sourceEvidence == null ||
                        !IsFreshProfileCaptureActiveCurrent(newSave, created, appearance))
                        return false;

                    // All external account/folder/lobby checks finish before
                    // the final callback-free source and appearance fences.
                    if (!IsFreshProfileCaptureActiveCurrent(newSave, created, appearance) ||
                        !sourceEvidence.NativeBootstrapSourceStillMatches(
                            this, appearance))
                        return false;

                    freshProfileContent = content;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
                finally
                {
                    Volatile.Write(ref freshProfileCaptureActive, 0);
                    freshProfileHandle = null;
                    freshProfileContinuation = null;
                    freshProfileAppearance = null;
                }
            }

            internal bool TryGetFreshProfileCaptureInputs(
                out GameSave save,
                out Item inventory,
                out SteamIdCharacterHandle handle,
                out CosmeticsSync.NativeBootstrapAppearanceCapture appearance,
                out UnityEngine.Vector3 position)
            {
                save = newSave;
                inventory = freshInventory;
                handle = freshProfileHandle;
                appearance = freshProfileAppearance;
                position = freshSourceSnapshot?.Position ?? default(UnityEngine.Vector3);
                return Volatile.Read(ref freshProfileCaptureActive) != 0 &&
                    freshSourceSnapshot != null &&
                    IsFreshProfileCapturePassiveCurrent(save, inventory, appearance);
            }

            internal bool IsFreshProfileCaptureOwnerCurrent(GameSave save, Item inventory)
            {
                return IsFreshProfileCapturePassiveOwnerCurrent(save, inventory);
            }

            internal bool IsFreshProfileCaptureCurrent(GameSave save, Item inventory,
                CosmeticsSync.NativeBootstrapAppearanceCapture appearance)
            {
                return IsFreshProfileCapturePassiveCurrent(save, inventory, appearance);
            }

            private bool IsFreshCaptureAttemptPassiveCurrent(GameSave save,
                Item inventory)
            {
                try
                {
                    UnityEngine.Vector3 originPosition;
                    if (Volatile.Read(ref retired) != 0 ||
                        !ReferenceEquals(CurrentSnapshot(), this) ||
                        !ReferenceEquals(MainGame.me, game) || MainGame.game_started ||
                        !ReferenceEquals(game?.world, world) ||
                        !ReferenceEquals(game?.world_root, worldRoot) ||
                        !ReferenceEquals(game?.player, player) ||
                        !ReferenceEquals(game?.player_char, playerCharacter) ||
                        !ReferenceEquals(GUIElements.me, gui) ||
                        !ReferenceEquals(gui?.saves, guiSaveMenu) ||
                        !ReferenceEquals(gui?.main_menu, mainMenu) ||
                        !ReferenceEquals(gui?.dialog, dialog) ||
                        !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                        !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                        !CapturedProfileStateCurrent ||
                        !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                        !ReferenceEquals(CosmeticsSync.Instance, cosmetics) ||
                        !ReferenceEquals(EnvironmentEngine.me, environment) ||
                        !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                        !lobby.IsInLobby || !lobby.IsHost ||
                        lobby.CurrentLobbyID.m_SteamID != lobbyId ||
                        !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        !ReferenceEquals(transport?.WorldEntryAdmissionSession, session) ||
                        !ReferenceEquals(transport?.ActiveWorldEntryAttempt, loadAttempt) ||
                        !ReferenceEquals(game.save, save) ||
                        !ReferenceEquals(game.save_slot, priorSlot) ||
                        !PriorInventoryRootsCurrent(inventory) ||
                        !ReferenceEquals(newSave, save) ||
                        !ReferenceEquals(freshInventory, inventory) ||
                        freshInventoryField == null || freshSourceSnapshot == null ||
                        !freshSourceSnapshot.Matches(save, inventory,
                            freshInventoryField) ||
                        session.Role != ActorOperationSessionRole.Host ||
                        session.LocalActorSteamId == 0UL ||
                        session.LocalActorSteamId != session.HostSteamId ||
                        session.LobbyId != lobbyId || lobbyId == 0UL ||
                        loadAttempt == null ||
                        loadAttempt.WorldGenerationId != worldGenerationId ||
                        !loadAttempt.IsNewGame || !loadAttempt.MatchesSession(session) ||
                        !ActorOperationSession.TryGetCurrent(session.LobbyId,
                            session.LocalActorSteamId, session.HostSteamId,
                            out ActorOperationSessionBinding currentSession, out _) ||
                        !ReferenceEquals(currentSession, session) ||
                        !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                            session.LocalActorSteamId,
                            out ActorOperationSessionBinding localSession) ||
                        !ReferenceEquals(localSession, session) ||
                        !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                        !loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) ||
                        origin == null || !origin.IsPassivelyBoundTo(
                            game, world, worldRoot, out originPosition) ||
                        !SameVectorBits(originPosition, freshSourceSnapshot.Position) ||
                        !SameVectorBits(save.player_position, freshSourceSnapshot.Position))
                        return false;
                    return Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                        ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                        PriorInventoryRootsCurrent(inventory) &&
                        freshSourceSnapshot.Matches(save, inventory,
                            freshInventoryField);
                }
                catch (Exception) { return false; }
            }

            private bool IsFreshProfileCapturePassiveOwnerCurrent(GameSave save,
                Item inventory)
            {
                return Volatile.Read(ref freshProfileCaptureActive) != 0 &&
                    Volatile.Read(ref retired) == 0 &&
                    ReferenceEquals(save, newSave) &&
                    ReferenceEquals(inventory, freshInventory) &&
                    freshProfileHandle != null && freshProfileContinuation != null &&
                    freshProfileRegistryGeneration != 0UL &&
                    SteamIdCharacterResolver.IsPassivelyCurrent(
                        freshProfileHandle, freshProfileContinuation,
                        freshProfileRegistryGeneration) &&
                    IsFreshCaptureAttemptPassiveCurrent(save, inventory);
            }

            /// <summary>
            /// Active external identity checks are deliberately one at a time.
            /// Each native/account/config read is followed immediately by the
            /// full callback-free source and owner comparison, so a changed
            /// source is rejected before another callback can restore it.
            /// </summary>
            private bool IsFreshProfileCaptureActiveCurrent(GameSave save,
                Item inventory,
                CosmeticsSync.NativeBootstrapAppearanceCapture appearance)
            {
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance))
                    return false;

                bool localResolved = SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle localHandle, out _);
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    !localResolved || !ReferenceEquals(localHandle, freshProfileHandle))
                    return false;

                bool inLobby = lobby.IsInLobby;
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    !inLobby)
                    return false;

                bool isHost = lobby.IsHost;
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    !isHost)
                    return false;

                ulong currentLobbyId = lobby.CurrentLobbyID.m_SteamID;
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    currentLobbyId != lobbyId)
                    return false;

                ulong currentHostId = lobby.GetLobbyOwner().m_SteamID;
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    currentHostId != freshProfileHandle.SteamId)
                    return false;

                string currentFolder = PlatformSpecific.GetSaveFolder();
                if (!IsFreshProfileCapturePassiveCurrent(save, inventory, appearance) ||
                    !string.Equals(currentFolder, saveFolder, StringComparison.Ordinal))
                    return false;

                return SteamIdCharacterResolver.TryResume(freshProfileContinuation,
                        out SteamIdCharacterHandle resumed, out _) &&
                    ReferenceEquals(resumed, freshProfileHandle) &&
                    IsFreshProfileCapturePassiveCurrent(save, inventory, appearance);
            }

            internal bool IsFreshProfileCapturePassiveCurrent(GameSave save, Item inventory,
                CosmeticsSync.NativeBootstrapAppearanceCapture appearance)
            {
                try
                {
                    return IsFreshProfileCapturePassiveOwnerCurrent(save, inventory) &&
                        (appearance == null ||
                         (ReferenceEquals(appearance, freshProfileAppearance) &&
                          appearance.IsPassivelyCurrent()));
                }
                catch (Exception) { return false; }
            }

            internal void FailInventoryInit(Exception exception)
            {
                if (exception != null)
                    Fail("The exact native InitPlayersInventory call threw before returning.");
            }

            internal bool MarkCreateNewSaveReturned()
            {
                if (!IsCurrent || newSave == null ||
                    Volatile.Read(ref firstTimerScheduled) == 0 ||
                    Interlocked.Exchange(ref createNewSaveReturned, 1) != 0)
                    return Fail("CreateNewSave returned without its exact stored save and first timer.");
                return IsCurrent || Fail("The native bootstrap owner changed as CreateNewSave returned.");
            }

            internal bool DidCreateNewSaveReturn =>
                Volatile.Read(ref createNewSaveReturned) != 0;

            internal bool BindCompletion(Action nativeAction,
                NativeCampaignBootstrapIngress.NativeShapes shapes)
            {
                if (!IsCurrentBeforeAssignment || nativeAction == null ||
                    originalCompletion != null ||
                    Volatile.Read(ref worldGenerationBindingCaptured) != 1 ||
                    effectiveLoaded == null)
                    return Fail("CreateNewSave did not receive the exact OnNewGame completion action.");

                if (!NativeCampaignBootstrapIngress.IsExactOnNewGameAction(
                        shapes, nativeAction, originalLoaded, loadSync, transport,
                        session, loadAttempt, cycle, game, priorSave, priorSlot,
                        out GJCommons.VoidDelegate capturedLoaded))
                    return Fail("CreateNewSave did not retain the exact native on_loaded callback or current world-generation binding.");

                if (!ReferenceEquals(capturedLoaded, effectiveLoaded))
                    return Fail("CreateNewSave replaced the exact pretransition world-generation completion binding.");

                originalCompletion = nativeAction;
                wrappedCompletion = RefuseNativeCompletionBoundary;
                return IsCurrentBeforeAssignment ||
                    Fail("The native completion binding changed before CreateNewSave could begin.");
            }

            internal bool CaptureWorldGenerationCompletionBinding(
                GJCommons.VoidDelegate candidate,
                GJCommons.VoidDelegate nativeCompletion)
            {
                if (!IsCurrentBeforeAssignment || candidate == null ||
                    nativeCompletion == null ||
                    !ReferenceEquals(nativeCompletion, originalLoaded) ||
                    Volatile.Read(ref worldGenerationBindingCaptured) != 0 ||
                    !SaveSlotsMenuWorldGenerationActivationPatch
                        .IsExactBootstrapContinuationCallback(candidate,
                            originalLoaded, loadSync, transport, session,
                            loadAttempt, cycle, game, priorSave, priorSlot))
                    return Fail("The native final callback lacked exact pretransition world-generation wrapper provenance.");

                effectiveLoaded = candidate;
                if (Interlocked.CompareExchange(
                        ref worldGenerationBindingCaptured, 1, 0) != 0 ||
                    !IsCurrentBeforeAssignment ||
                    !ReferenceEquals(effectiveLoaded, candidate))
                    return Fail("The exact world-generation completion binding changed during capture.");
                GC.KeepAlive(effectiveLoaded);
                return true;
            }

            internal void StoreNewSave(MainGame target, GameSave candidate,
                NativeCampaignBootstrapIngress.NativeShapes shapes)
            {
                if (!IsCurrentBeforeAssignment || !ReferenceEquals(target, game) ||
                    candidate == null || ReferenceEquals(candidate, priorSave) ||
                    originalCompletion == null || shapes == null ||
                    !origin.TryGetCapturedPosition(out Vector3 capturedOrigin) ||
                    !SameVectorBits(candidate.player_position, capturedOrigin))
                {
                    Fail("The native new-save assignment did not match the exact owned origin and pre-assignment roots.");
                    return;
                }

                // This is the replacement for the one audited native stfld.
                // It establishes candidate ownership before performing the
                // same field store and records the exact object afterward.
                target.save = candidate;
                if (!ReferenceEquals(target.save, candidate) ||
                    !ReferenceEquals(target.save_slot, priorSlot) ||
                    !RootsAndSessionCurrent())
                {
                    Fail("The native new-save field store lost its exact owner.");
                    return;
                }

                newSave = candidate;
                if (!IsCurrent || !ReferenceEquals(newSave, candidate))
                    Fail("The assigned native save was replaced before timer ownership.");
            }

            internal bool TryMakeTimer(GJTimer.VoidDelegate nativeCallback,
                int ordinal, NativeCampaignBootstrapIngress.NativeShapes shapes,
                out GJTimer.VoidDelegate wrapped)
            {
                wrapped = null;
                Action exactCompletion = wrappedCompletion;
                if (!IsCurrent || nativeCallback == null ||
                    nativeCallback.GetInvocationList().Length != 1 ||
                    exactCompletion == null ||
                    !NativeCampaignBootstrapIngress.IsOwnedTimerCallback(
                        shapes, nativeCallback.Method, nativeCallback.Target,
                        exactCompletion, ordinal))
                    return Fail("A native new-game timer did not match its exact closure and delegate owner (ordinal " +
                        ordinal + ", callback " + nativeCallback.Method + ", target " +
                        (nativeCallback.Target?.GetType().FullName ?? "null") +
                        ", expected target " +
                        (exactCompletion?.GetType().FullName ?? "null") +
                        ", exact target " +
                        ReferenceEquals(nativeCallback.Target, exactCompletion) +
                        ", exact method " +
                        (nativeCallback.Method.Equals(shapes?.ActionTryInvoke)) + ").");

                var record = new TimerRecord(this, nativeCallback, ordinal);
                if (ordinal == 1)
                {
                    if (firstTimer != null || newSave == null ||
                        Interlocked.CompareExchange(ref firstTimerScheduled, 1, 0) != 0)
                        return Fail("The exact first native timer was scheduled more than once.");
                    firstTimer = record;
                }
                else
                {
                    if (!ReferenceEquals(CurrentTimer?.Owner, this) ||
                        CurrentTimer.Ordinal != 1 || Volatile.Read(ref inventoryCaptured) == 0 ||
                        Interlocked.CompareExchange(ref secondTimerScheduled, 1, 0) != 0)
                        return Fail("The completion timer was not scheduled after this save's native inventory return.");
                    secondTimer = record;
                }

                wrapped = record.Invoke;
                return IsCurrent || Fail("The native timer wrapper lost its exact owner before return.");
            }

            private int firstTimerScheduled;
            private TimerRecord firstTimer;
            private TimerRecord secondTimer;

            private bool IsExactFirstTimer(TimerRecord record) =>
                record != null && ReferenceEquals(firstTimer, record) &&
                record.Ordinal == 1 && IsBoundToNewSave(newSave);

            private bool IsExactCompletionTimer(TimerRecord record) =>
                record != null && ReferenceEquals(secondTimer, record) &&
                record.Ordinal == 2 && Volatile.Read(ref inventoryCaptured) != 0 &&
                IsBoundToNewSave(newSave);

            internal void InvokeTimer(TimerRecord record)
            {
                if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                {
                    Fail("A native new-game timer entered an active native-read callback scope.");
                    return;
                }
                bool allowed = record.Ordinal == 1
                    ? IsExactFirstTimer(record)
                    : IsExactCompletionTimer(record);
                if (!allowed || !IsCurrent)
                {
                    Fail("A native new-game timer became stale before invocation.");
                    return;
                }
                if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                    !IsNativeCallbackGraphCurrent(out _) ||
                    !IsNativeBoundaryPassiveCurrent)
                {
                    Fail("The exact native callback graph or owner changed before a queued native timer body.");
                    return;
                }

                TimerRecord previous = CurrentTimer;
                CurrentTimer = record;
                try
                {
                    if (!IsCurrent)
                    {
                        Fail("The exact native new-game owner changed before its timer body.");
                        return;
                    }
                    if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                        !IsNativeCallbackGraphCurrent(out _) ||
                        !IsNativeBoundaryPassiveCurrent)
                    {
                        Fail("A native new-game timer lost its exact graph, owner, or native-read scope before callback entry.");
                        return;
                    }
#if NATIVE_BOOTSTRAP_FIRST_TIMER_DISPATCH_TEST
                    if (record.Ordinal == 1)
                    {
                        GJTimer.VoidDelegate exactNativeCallback =
                            record.NativeCallback;
                        NativeBootstrapRuntimeTestBoundary.DispatchFirstTimerCallback(
                            exactNativeCallback);
                        if (!ReferenceEquals(exactNativeCallback,
                                record.NativeCallback) ||
                            !exactNativeCallback.Method.Equals(
                                record.NativeCallback.Method) ||
                            !ReferenceEquals(exactNativeCallback.Target,
                                record.NativeCallback.Target))
                            Fail("The modeled first-timer dispatch changed the original delegate identity.");
                    }
                    else
                        record.NativeCallback();
#else
                    record.NativeCallback();
#endif
                    if (!IsCurrent)
                    {
                        Fail("The exact native new-game owner changed during its timer body.");
                        return;
                    }
                    if (record.Ordinal == 1 &&
                        (Volatile.Read(ref inventoryCaptured) == 0 ||
                         Volatile.Read(ref secondTimerScheduled) == 0))
                        Fail("The first native timer returned without the inventory and exact completion timer.");
                    if (record.Ordinal == 2 &&
                        Volatile.Read(ref nativeCompletionBoundaryReached) == 0)
                        Fail("The second native timer did not reach the exact native completion boundary.");
                }
                catch
                {
                    Fail("A callback in the owned native new-game timer threw.");
                    throw;
                }
                finally
                {
                    if (ReferenceEquals(CurrentTimer, record))
                        CurrentTimer = previous;
                }
            }

            private void RefuseNativeCompletionBoundary()
            {
                if (!TryCaptureOnlyNativePayloadBoundary())
                    return;

                // The native Action, slot, and metadata are now privately held
                // by this exact Attempt. Native startup and its success callback
                // remain stopped until a later H1/H2 owner exists.
                GC.KeepAlive(originalLoaded);
                GC.KeepAlive(effectiveLoaded);
                GC.KeepAlive(menu);
            }

            internal bool CanContinueNativeBoundary() => IsCurrent ||
                Fail("The exact native new-game owner changed at a callback fence.");

            internal bool IsExactSessionTeardownOwnerCurrent(
                SteamP2PManager capturedTransport,
                ActorOperationSessionBinding capturedSession,
                WorldEntryLoadAttempt capturedAttempt)
            {
                try
                {
                    return Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        ReferenceEquals(transport, capturedTransport) &&
                        capturedTransport != null &&
                        ReferenceEquals(session, capturedSession) &&
                        capturedSession != null &&
                        ReferenceEquals(loadAttempt, capturedAttempt) &&
                        capturedAttempt != null &&
                        ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                        ReferenceEquals(SteamP2PManager.Instance, capturedTransport) &&
                        ReferenceEquals(capturedTransport.WorldEntryAdmissionSession,
                            capturedSession) &&
                        ReferenceEquals(capturedTransport.ActiveWorldEntryAttempt,
                            capturedAttempt) &&
                        ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                        lobby != null && lobby.IsInLobby &&
                        lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                        capturedAttempt.WorldGenerationId == worldGenerationId &&
                        capturedAttempt.IsNewGame &&
                        capturedSession.Role == ActorOperationSessionRole.Host &&
                        capturedSession.LocalActorSteamId != 0UL &&
                        capturedSession.LocalActorSteamId ==
                            capturedSession.HostSteamId &&
                        capturedSession.LobbyId == lobbyId &&
                        capturedAttempt.MatchesSession(capturedSession) &&
                        loadSync.IsCurrentNativeReadOwner(cycle, capturedAttempt);
                }
                catch (Exception) { return false; }
            }

            internal bool Fail(string reason)
            {
                bool reportFailure = IsExactCurrentLoadOwnerForFailure;
                bool firstFailure = Interlocked.Exchange(ref retired, 1) == 0;
                if (firstFailure) nativeBootstrapFailureReason = reason;
                try { DisposeNativeBootstrapH1AttemptResources(); }
                catch (Exception)
                {
                    // A retired H1 receipt may report its post-close fence as
                    // revoked after it has already invalidated and closed the
                    // owned snapshot. Resource disposal must not interrupt
                    // capture clearing or exact-owner retirement.
                }
                ClearNativePayloadCapture();
                RetireExact(this);
                if (firstFailure && reportFailure)
                {
                    if (loadSync.TryBeginNativeBootstrapFailure(this, transport,
                            session, loadAttempt, cycle, worldGenerationId, reason))
                        RunOwnedFailureCleanup(reason);
                }
                try
                {
                    CoopMod.Logger.LogError("[NativeBootstrap] " + reason);
                }
                catch (Exception) { }
                return false;
            }

            private bool IsExactCurrentLoadOwnerForFailure
            {
                get
                {
                    try
                    {
                        return Volatile.Read(ref retired) == 0 &&
                            ReferenceEquals(CurrentSnapshot(), this) &&
                            ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                            loadAttempt.WorldGenerationId == worldGenerationId &&
                            loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt);
                    }
                    catch (Exception) { return false; }
                }
            }

            private bool IsFailureLoadOwner => loadSync != null &&
                loadSync.IsNativeBootstrapFailureOwner(this, transport, session,
                    loadAttempt, cycle, worldGenerationId, lobby, lobbyId,
                    Volatile.Read(ref lobbyRetirementStarted) != 0);

            private bool RunFailureStep(string name, Func<bool> targetsCurrent,
                Action action)
            {
                if (!IsFailureLoadOwner) return false;
                if (!IsFailureCleanupContextCurrent)
                {
                    FinishOwnedFailureState();
                    return false;
                }
                if (targetsCurrent != null && !targetsCurrent()) return true;
                try { action?.Invoke(); }
                catch (Exception exception)
                {
                    try
                    {
                        CoopMod.Logger.LogWarning("[NativeBootstrap] Could not " +
                            name + ": " + exception.Message);
                    }
                    catch (Exception) { }
                }
                if (!IsFailureLoadOwner) return false;
                if (!IsFailureCleanupContextCurrent)
                {
                    FinishOwnedFailureState();
                    return false;
                }
                return true;
            }

            private bool IsFailureCleanupContextCurrent
            {
                get
                {
                    try
                    {
                        bool originalSessionCurrent =
                            ReferenceEquals(SteamP2PManager.Instance, transport) &&
                            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                            ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                            ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                            lobby.IsInLobby &&
                            lobby.CurrentLobbyID.m_SteamID == lobbyId;
                        bool ownedSessionRetired =
                            Volatile.Read(ref lobbyRetirementStarted) != 0 &&
                            ReferenceEquals(SteamP2PManager.Instance, transport) &&
                            ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                            transport.WorldEntryAdmissionSession == null &&
                            transport.ActiveWorldEntryAttempt == null && !lobby.IsInLobby &&
                            lobby.CurrentLobbyID.m_SteamID == 0UL;
                        return (originalSessionCurrent || ownedSessionRetired) &&
                            ReferenceEquals(MainGame.me, game) &&
                            ReferenceEquals(game?.world, world) &&
                            ReferenceEquals(game?.world_root, worldRoot) &&
                            ReferenceEquals(game?.save, newSave ?? priorSave) &&
                            ReferenceEquals(game?.save_slot, priorSlot) &&
                            ReferenceEquals(game?.player, player) &&
                            ReferenceEquals(game?.player_char, playerCharacter) &&
                            ReferenceEquals(GUIElements.me, gui) &&
                            ReferenceEquals(gui?.saves, guiSaveMenu) &&
                            ReferenceEquals(gui?.main_menu, mainMenu) &&
                            ReferenceEquals(gui?.dialog, dialog) &&
                            ReferenceEquals(LobbyGUI.Instance, lobbyGui) &&
                            CapturedProfileStateCurrent &&
                            ReferenceEquals(OnlineCoopManager.Instance, online) &&
                            ReferenceEquals(CosmeticsSync.Instance, cosmetics) &&
                            ReferenceEquals(EnvironmentEngine.me, environment);
                    }
                    catch (Exception) { return false; }
                }
            }

            private void FinishOwnedFailureState()
            {
                loadSync.FinishNativeBootstrapFailure(this, transport, session,
                    loadAttempt, cycle, worldGenerationId, lobby, lobbyId,
                    Volatile.Read(ref lobbyRetirementStarted) != 0);
            }

            private void RunOwnedFailureCleanup(string reason)
            {
                if (!IsFailureLoadOwner) return;
                if (!IsFailureCleanupContextCurrent)
                {
                    FinishOwnedFailureState();
                    return;
                }
                bool IsProfileCurrent() =>
                    ReferenceEquals(JoinerProfileManager.Instance, profiles) &&
                    ReferenceEquals(profiles?.PreparedCharacterLoadAttempt,
                        profileAttempt) &&
                    ReferenceEquals(profiles?.PendingCharacterLoadPreparation,
                        profilePreparation);
                bool IsGuiCurrent() => ReferenceEquals(GUIElements.me, gui);
                bool IsGameCurrent() => ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game?.world, world) &&
                    ReferenceEquals(game?.world_root, worldRoot) &&
                    ReferenceEquals(game?.save, newSave ?? priorSave) &&
                    ReferenceEquals(game?.save_slot, priorSlot) &&
                    ReferenceEquals(game?.player, player) &&
                    ReferenceEquals(game?.player_char, playerCharacter);

                if (!RunFailureStep("cancel the captured character preparation",
                        IsProfileCurrent, () =>
                        {
                            if (profiles != null && profileAttempt != null &&
                                profiles.TryCancelPreparedCharacterLoad(
                                    "native campaign bootstrap failed",
                                    profilePreparation, profileAttempt) &&
                                profilePreparation != null)
                                Volatile.Write(ref capturedPreparationRetired, 1);
                        })) return;
                if (!RunFailureStep("clear the captured lobby UI session",
                        () => lobbyGui != null &&
                            ReferenceEquals(LobbyGUI.Instance, lobbyGui),
                        LobbyGUI.ClearMultiplayerSession)) return;
                if (!RunFailureStep("disable the captured online co-op manager",
                        () => online != null &&
                            ReferenceEquals(OnlineCoopManager.Instance, online),
                        () => online?.DisableOnlineCoop())) return;

                if (!IsFailureLoadOwner) return;
                if (ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                    ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                    lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == lobbyId)
                {
                    Interlocked.Exchange(ref lobbyRetirementStarted, 1);
                    try { lobby.LeaveLobby("world_entry_failed"); }
                    catch (Exception exception)
                    {
                        try { CoopMod.Logger.LogWarning(
                            "[NativeBootstrap] Could not leave the captured lobby: " +
                            exception.Message); }
                        catch (Exception) { }
                    }
                    if (!IsFailureLoadOwner) return;
                }

                if (!RunFailureStep("stop the captured partial native world",
                        () => IsGuiCurrent() && IsGameCurrent() &&
                            ReferenceEquals(gui?.saves, guiSaveMenu),
                        () => guiSaveMenu?.StopPlayingGame())) return;
                if (!RunFailureStep("hide the captured loading presentation",
                        IsGuiCurrent, LoadingGUI.HideImmediate)) return;
                if (!RunFailureStep("hide the captured loading background",
                        IsGuiCurrent,
                        () => LoadingGUI.ShowBlackBackground(false, false))) return;
                if (!RunFailureStep("resume the captured environment clock",
                        () => ReferenceEquals(EnvironmentEngine.me, environment),
                        () => environment?.EnableTime(true))) return;
                if (!RunFailureStep("finish captured loading cosmetics",
                        () => ReferenceEquals(CosmeticsSync.Instance, cosmetics),
                        () => cosmetics?.CompleteLoadingSynchronization())) return;
                if (!RunFailureStep("restore the captured loading presentation",
                        () => ReferenceEquals(GameLoadSync.Instance, loadSync),
                        loadSync.ReleaseNativeBootstrapFailurePresentation)) return;
                if (!RunFailureStep("open the captured main menu",
                        () => IsGuiCurrent() &&
                            ReferenceEquals(gui?.main_menu, mainMenu),
                        () => mainMenu?.Open(true))) return;
                if (!RunFailureStep("show the captured load failure",
                        () => IsGuiCurrent() &&
                            ReferenceEquals(gui?.dialog, dialog),
                        () => dialog?.OpenOK(
                            "Could not start the shared game. " + reason))) return;

                FinishOwnedFailureState();
            }

            internal void Retire() => Fail("The exact native new-game owner was retired.");
        }

        internal sealed class OnNewGameBodyScope : IDisposable
        {
            internal readonly object OwnerToken;
            private readonly OnNewGameBodyScope previous;
            private int disposed;

            internal OnNewGameBodyScope(object owner, OnNewGameBodyScope prior)
            {
                OwnerToken = owner;
                previous = prior;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0 &&
                    ReferenceEquals(CurrentOnNewGame, this))
                {
                    if (OwnerToken is Attempt owner &&
                        !owner.DidCreateNewSaveReturn)
                        owner.Fail("The native OnNewGame body was skipped or returned before its exact CreateNewSave call completed.");
                    CurrentOnNewGame = previous;
                }
            }
        }

        internal sealed class InventoryInitScope
        {
            internal readonly object OwnerToken;
            internal readonly GameSave Save;
            internal readonly object PreviousInventory;
            internal readonly H1InventoryFrame H1Frame;

            internal InventoryInitScope(object owner, GameSave save,
                object previousInventory, H1InventoryFrame h1Frame)
            {
                OwnerToken = owner;
                Save = save;
                PreviousInventory = previousInventory;
                H1Frame = h1Frame;
            }
        }

        internal sealed class CreateNewSaveScope : IDisposable
        {
            internal readonly object OwnerToken;
            private readonly Attempt owner;
            private readonly CreateNewSaveScope previous;
            private int completed;
            private int disposed;

            internal CreateNewSaveScope(Attempt exactOwner, CreateNewSaveScope prior)
            {
                owner = exactOwner;
                OwnerToken = exactOwner;
                previous = prior;
            }

            internal bool Complete()
            {
                if (Interlocked.Exchange(ref completed, 1) != 0) return false;
                return owner.MarkCreateNewSaveReturned();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (Volatile.Read(ref completed) == 0)
                    owner.Fail("CreateNewSave did not return through its exact owned call.");
                if (ReferenceEquals(CurrentCreateNewSave, this))
                    CurrentCreateNewSave = previous;
            }

            internal Exception CompleteFinalization(Exception exception)
            {
                Dispose();
                return ReferenceEquals(exception,
                        NativeBootstrapRefusalException.Instance)
                    ? null : exception;
            }
        }

        internal sealed class TimerRecord
        {
            internal readonly Attempt Owner;
            internal readonly GJTimer.VoidDelegate NativeCallback;
            internal readonly int Ordinal;
            private int invoked;

            internal TimerRecord(Attempt owner,
                GJTimer.VoidDelegate nativeCallback, int ordinal)
            {
                Owner = owner;
                NativeCallback = nativeCallback;
                Ordinal = ordinal;
            }

            internal void Invoke()
            {
                if (Interlocked.Exchange(ref invoked, 1) != 0)
                {
                    Owner.Fail("The exact native bootstrap timer was delivered more than once.");
                    return;
                }
                if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                {
                    Owner.Fail("The exact native bootstrap timer entered an active native-read callback scope.");
                    return;
                }
                if (!Owner.IsNativeCallbackGraphCurrent(out _))
                {
                    Owner.Fail("The exact native callback graph changed before a queued bootstrap timer body.");
                    return;
                }
                Owner.InvokeTimer(this);
            }
        }

        private static readonly object Gate = new object();
        private static Attempt current;
        [ThreadStatic] private static OnNewGameBodyScope CurrentOnNewGame;
        [ThreadStatic] private static CreateNewSaveScope CurrentCreateNewSave;
        [ThreadStatic] private static TimerRecord CurrentTimer;
        private static NativeCampaignBootstrapIngress.NativeShapes nativeShapes;

        internal static bool TryResolveShapes(out NativeCampaignBootstrapIngress.NativeShapes shapes,
            out string error)
        {
            if (NativeCampaignBootstrapIngress.TryResolveSupportedShapes(
                    out shapes, out error))
            {
                nativeShapes = shapes;
                return true;
            }
            nativeShapes = null;
            return false;
        }

        internal static BeginResult TryBeginOnNewGame(SaveSlotsMenuGUI menu,
            GJCommons.VoidDelegate loaded, bool nativeFencesSupported,
            string nativeFenceFailure, out OnNewGameBodyScope scope,
            out string error)
        {
            scope = null;
            error = "the exact host new-game owner could not be established";
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby?.IsInLobby != true) return BeginResult.NotApplicable;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
            {
                error = "native new-game admission overlapped an active native-read callback scope";
                return BeginResult.Refused;
            }

            // Snapshot and publish the exact load owner before shape/origin/save-
            // folder diagnostics. Those boundaries can call user/native code; a
            // refusal after them may only fail this already captured owner.
            SteamP2PManager transport = SteamP2PManager.Instance;
            GameLoadSync loadSync = GameLoadSync.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            WorldEntryLoadAttempt attempt = transport?.ActiveWorldEntryAttempt;
            object cycle = loadSync?.CurrentWorldEntryCycle;
            MainGame game = MainGame.me;
            World world = game?.world;
            Transform root = game?.world_root;
            ulong lobbyId = lobby.CurrentLobbyID.m_SteamID;
            if (transport == null || loadSync == null || session == null ||
                attempt == null || cycle == null || game == null || world == null ||
                root == null || lobbyId == 0UL)
            {
                error = "no complete native load owner was captured before ingress checks";
                return BeginResult.Refused;
            }

            lock (Gate)
            {
                if (current != null)
                {
                    error = "another native bootstrap owner is already active";
                    return BeginResult.Refused;
                }
                var candidate = new Attempt(menu, game, lobby, lobbyId, transport,
                    session, attempt, loadSync, cycle, world, root, null, null, loaded);
                current = candidate;
            }

            Attempt owner = CurrentSnapshot();
            if (owner == null || !ReferenceEquals(owner.Menu, menu))
            {
                error = "the captured native ingress owner could not be published";
                return BeginResult.Refused;
            }
            string graphError = string.Empty;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                return RefuseIngress(owner,
                    "native new-game ingress overlapped an active native-read callback scope",
                    out error);
            if (!owner.IsCapturedIngressOwnerCurrent)
                return RefuseIngress(owner, "the captured native load owner changed before ingress validation", out error);
            if (!TryResolveShapes(out NativeCampaignBootstrapIngress.NativeShapes shapes,
                    out string shapeError))
                return RefuseIngress(owner, shapeError ??
                    "the exact retained native callback graph is unavailable", out error);
            GC.KeepAlive(shapes);
            if (!nativeFencesSupported)
                return RefuseIngress(owner, nativeFenceFailure ??
                    "the exact native callback fences are unavailable", out error);
            if (menu == null || !ReferenceEquals(GUIElements.me?.saves, menu) ||
                loaded == null || loaded.GetInvocationList().Length != 1 ||
                loaded.Method == null || loaded.Method.ReturnType != typeof(void) ||
                loaded.Method.GetParameters().Length != 0)
                return RefuseIngress(owner,
                    "the native OnNewGame menu or completion delegate shape was refused",
                    out error);
            if (session.Role != ActorOperationSessionRole.Host || !lobby.IsHost ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId)
                return RefuseIngress(owner, "native full new-game bootstrap is host-only",
                    out error);
            if (!owner.IsCapturedIngressOwnerCurrent)
                return RefuseIngress(owner,
                    "the captured native load owner changed during shape validation",
                    out error);

            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception ex)
            {
                return RefuseIngress(owner,
                    "the exact native save folder could not be captured: " +
                    ex.Message, out error);
            }
            if (!owner.IsCapturedIngressOwnerCurrent)
                return RefuseIngress(owner,
                    "the captured native load owner changed while reading the save folder",
                    out error);

            if (!NativeBootstrapOriginCustody.TryCaptureCurrentOrigin(
                    out NativeBootstrapOriginCustody.OriginLease origin) ||
                origin == null || !origin.IsBoundTo(game, world, root))
                return RefuseIngress(owner,
                    "new-game ingress lacks a positive native default-position receipt",
                    out error);
            if (!owner.TryBindIngressInputs(folder, origin))
                return RefuseIngress(owner,
                    "native roots changed while origin and save-folder ownership were captured",
                    out error);

            if (!owner.TryInitializeNativeBootstrapH1PayloadAdmission(
                    out graphError))
                return RefuseIngress(owner,
                    "the exact native H1 callback, raw-backing, or serializer graph was not admitted" +
                    (string.IsNullOrEmpty(graphError) ? string.Empty : ": " + graphError),
                    out error);

            if (!owner.MayStartNativeCreationForH1())
                return RefuseIngress(owner,
                    "the exact native NewCampaign H1 identity and managed store could not be durably reserved before native creation",
                    out error);

            graphError = string.Empty;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                !owner.IsNativeCallbackGraphCurrent(out graphError) ||
                !owner.IsNativeBoundaryPassiveCurrent)
                return RefuseIngress(owner,
                    "the exact native callback graph or load owner changed during ingress checks" +
                    (string.IsNullOrEmpty(graphError) ? string.Empty : ": " + graphError),
                    out error);

            scope = new OnNewGameBodyScope(owner, CurrentOnNewGame);
            CurrentOnNewGame = scope;
            error = string.Empty;
            return BeginResult.Started;
        }

        private static BeginResult RefuseIngress(Attempt owner, string reason,
            out string error)
        {
            error = reason;
            owner?.Fail(reason);
            return BeginResult.Refused;
        }

        internal static bool TryEnterCreateNewSave(ref Action callback,
            out CreateNewSaveScope scope)
        {
            scope = null;
            Attempt owner = CurrentOnNewGame?.OwnerToken as Attempt;
            if (owner == null) return false;
            if (CurrentCreateNewSave != null ||
                !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                !owner.IsNativeCallbackGraphCurrent(out string graphError) ||
                !owner.BindCompletion(callback, nativeShapes))
                return owner.Fail("CreateNewSave lost its exact OnNewGame callback owner.");
            callback = owner.WrappedCompletion;
            var candidate = new CreateNewSaveScope(owner, CurrentCreateNewSave);
            CurrentCreateNewSave = candidate;
            scope = candidate;
            if (!owner.IsCurrentBeforeAssignment ||
                !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                !owner.IsNativeCallbackGraphCurrent(out graphError) ||
                !owner.IsNativeBoundaryPassiveCurrent)
                return owner.Fail("CreateNewSave lost its exact installed native graph or load owner before its body.");
            return true;
        }

        internal static bool IsCurrentOnNewGamePermit(SaveSlotsMenuGUI menu)
        {
            Attempt owner = CurrentOnNewGame?.OwnerToken as Attempt;
            return owner != null && ReferenceEquals(owner.Menu, menu) &&
                owner.IsCurrentBeforeAssignment;
        }

        internal static bool CaptureWorldGenerationCompletionBinding(
            GJCommons.VoidDelegate candidate,
            GJCommons.VoidDelegate nativeCompletion)
        {
            Attempt owner = CurrentOnNewGame?.OwnerToken as Attempt;
            return owner == null || owner.CaptureWorldGenerationCompletionBinding(
                candidate, nativeCompletion);
        }

        internal static bool IsCurrentCreateNewSavePermit() =>
            CurrentCreateNewSave != null &&
            ReferenceEquals(CurrentCreateNewSave.OwnerToken,
                CurrentOnNewGame?.OwnerToken) &&
            (CurrentCreateNewSave.OwnerToken as Attempt)?.IsCurrent == true;

        internal static void StoreNativeNewSave(MainGame target, GameSave candidate)
        {
            Attempt owner = CurrentCreateNewSave?.OwnerToken as Attempt;
            if (owner == null)
            {
                if (SteamLobbyManager.Instance?.IsInLobby == true) return;
                if (target != null) target.save = candidate;
                return;
            }
            owner.StoreNewSave(target, candidate, nativeShapes);
        }

        internal static Vector3 ReadOwnedDefaultPosition()
        {
            Attempt owner = CurrentCreateNewSave?.OwnerToken as Attempt;
            if (owner == null)
            {
                if (SteamLobbyManager.Instance?.IsInLobby == true)
                    return default(Vector3);
                return World.player_default_pos;
            }
            Vector3 position = default(Vector3);
            if (!owner.IsCurrent || owner.origin == null ||
                !owner.origin.TryGetCapturedPosition(out position))
            {
                owner.Fail("The native default-position read lost its exact positive origin receipt.");
                throw NativeBootstrapRefusalException.Instance;
            }
            return position;
        }

        internal static GJTimer ScheduleFirstTimer(float seconds,
            GJTimer.VoidDelegate callback)
        {
            Attempt owner = CurrentCreateNewSave?.OwnerToken as Attempt;
            if (owner == null)
                return SteamLobbyManager.Instance?.IsInLobby == true
                    ? null : GJTimer.AddTimer(seconds, callback);
            if (seconds != 0f || owner.NewSave == null || !owner.IsCurrent)
            {
                owner.Fail("The native first timer lost its exact zero-delay save owner.");
                return null;
            }
            if (!owner.TryMakeTimer(callback, 1, nativeShapes,
                    out GJTimer.VoidDelegate wrapped)) return null;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
            {
                owner.Fail("The native first timer overlapped an active native-read callback scope.");
                return null;
            }
            if (!owner.IsNativeCallbackGraphCurrent(out _) ||
                !owner.IsNativeBoundaryPassiveCurrent)
            {
                owner.Fail("The exact native callback graph or owner changed before the first timer was queued.");
                return null;
            }
            try { return GJTimer.AddTimer(seconds, wrapped); }
            catch
            {
                owner.Fail("The native first timer could not be scheduled.");
                throw;
            }
        }

        internal static GJTimer ScheduleCompletionTimer(float seconds,
            GJTimer.VoidDelegate callback)
        {
            Attempt owner = CurrentTimer?.Owner;
            if (owner == null)
                return SteamLobbyManager.Instance?.IsInLobby == true
                    ? null : GJTimer.AddTimer(seconds, callback);
            if (seconds != 0f || !owner.IsCurrent)
            {
                owner.Fail("The native completion timer lost its exact zero-delay owner.");
                return null;
            }
            if (!owner.TryMakeTimer(callback, 2, nativeShapes,
                    out GJTimer.VoidDelegate wrapped)) return null;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
            {
                owner.Fail("The native completion timer overlapped an active native-read callback scope.");
                return null;
            }
            if (!owner.IsNativeCallbackGraphCurrent(out _) ||
                !owner.IsNativeBoundaryPassiveCurrent)
            {
                owner.Fail("The exact native callback graph or owner changed before the completion timer was queued.");
                return null;
            }
            try { return GJTimer.AddTimer(seconds, wrapped); }
            catch
            {
                owner.Fail("The native completion timer could not be scheduled.");
                throw;
            }
        }

        internal static bool TryBeginNativeInventoryInit(GameSave save,
            out InventoryInitScope scope)
        {
            scope = null;
            Attempt owner = CurrentTimer?.Owner;
            if (owner == null)
                return true;
            // Capture the exact native max-stat inputs before the first
            // callback-capable owner/session/currentness check. The owned
            // write frame later requires each native argument to match these
            // pre-fence values and the admitted fresh recipe.
            int maximumHealth = save == null ? 0 : save.max_hp;
            int maximumSanity = save == null ? 0 : save.max_sanity;
            int maximumEnergy = save == null ? 0 : save.max_energy;
            bool h1AttemptAtEntry = owner.IsNativeBootstrapH1Attempt;
            if (!owner.TryBeginInventoryInit(save, nativeShapes,
                    out object previousInventory))
                return false;
            if (!TryAttachNativeBootstrapH1InventoryFrame(owner, save,
                    previousInventory, maximumHealth, maximumSanity,
                    maximumEnergy, out H1InventoryFrame h1Frame))
                return false;
            if (h1AttemptAtEntry && (save.max_hp != maximumHealth ||
                    save.max_sanity != maximumSanity ||
                    save.max_energy != maximumEnergy))
            {
                CloseNativeBootstrapH1InventoryFrame(
                    new InventoryInitScope(owner, save, previousInventory,
                        h1Frame));
                return owner.Fail("the H1 inventory max-stat inputs changed while its callback-capable owner was being checked");
            }
            scope = new InventoryInitScope(owner, save, previousInventory,
                h1Frame);
            return true;
        }

        internal static void CompleteNativeInventoryInit(GameSave save,
            InventoryInitScope scope, bool originalRan)
        {
            Attempt owner = scope?.OwnerToken as Attempt;
            if (owner == null) return;
            if (!ReferenceEquals(scope.Save, save))
            {
                owner.Fail("The native inventory postfix observed a different GameSave instance.");
                return;
            }
            owner.CompleteInventoryInit(scope, save, scope.PreviousInventory,
                originalRan, nativeShapes);
        }

        internal static void FailCurrentNativeInventoryInit()
        {
            Attempt owner = CurrentTimer?.Owner;
            if (owner != null)
                owner.Fail("A prior Harmony prefix skipped the owned native inventory producer.");
        }

        internal static void FinalizeNativeInventoryInit(
            InventoryInitScope scope, Exception exception)
        {
            Attempt owner = scope?.OwnerToken as Attempt;
            CloseNativeBootstrapH1InventoryFrame(scope);
            owner?.FailInventoryInit(exception);
        }

        internal static bool CanContinueCurrentNativeBoundary()
        {
            Attempt owner = CurrentTimer?.Owner ??
                CurrentCreateNewSave?.OwnerToken as Attempt ??
                CurrentOnNewGame?.OwnerToken as Attempt;
            if (owner == null)
                return SteamLobbyManager.Instance?.IsInLobby != true;
            if (!owner.CanContinueNativeBoundary()) return false;
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                !owner.IsNativeCallbackGraphCurrent(out _) ||
                !owner.IsNativeBoundaryPassiveCurrent)
                return owner.Fail(
                    "the exact native callback graph or load owner changed at a native effect fence");
            return true;
        }

        internal static AttemptSnapshot CaptureCurrentSnapshot()
        {
            Attempt owner = CurrentSnapshot();
            return owner == null || !owner.IsCurrent || owner.NewSave == null ||
                owner.FreshInventory == null || !owner.HasFreshNativeBoundaryCapture
                ? null : new AttemptSnapshot(owner, owner.NewSave,
                    owner.FreshInventory, owner.origin);
        }

        internal sealed class AttemptSnapshot
        {
            private readonly Attempt owner;
            internal readonly GameSave Save;
            internal readonly Item FreshInventory;
            internal readonly NativeBootstrapOriginCustody.OriginLease Origin;

            internal AttemptSnapshot(Attempt exactOwner, GameSave save,
                Item inventory, NativeBootstrapOriginCustody.OriginLease origin)
            {
                owner = exactOwner;
                Save = save;
                FreshInventory = inventory;
                Origin = origin;
            }

            internal bool IsCurrent => owner != null && owner.HasFreshNativeBoundaryCapture &&
                ReferenceEquals(owner.NewSave, Save) &&
                ReferenceEquals(owner.FreshInventory, FreshInventory) &&
                ReferenceEquals(owner.origin, Origin);
        }

        private static bool SameVectorBits(Vector3 left, Vector3 right) =>
            SameFloatBits(left.x, right.x) && SameFloatBits(left.y, right.y) &&
            SameFloatBits(left.z, right.z);

        private static bool SameFloatBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static Attempt CurrentSnapshot()
        {
            lock (Gate) return current;
        }

        internal static bool TryHandleSessionTeardown(
            SteamP2PManager capturedTransport,
            ActorOperationSessionBinding capturedSession,
            WorldEntryLoadAttempt capturedAttempt, string reason)
        {
            if (capturedTransport == null || capturedSession == null ||
                capturedAttempt == null)
                return false;

            // The ordinary capture snapshot is not available before the first
            // native timer. Teardown must still revoke that exact queued Attempt,
            // so inspect only the private current owner and passive root identity.
            Attempt owner = CurrentSnapshot();
            if (owner == null || !owner.IsExactSessionTeardownOwnerCurrent(
                    capturedTransport, capturedSession, capturedAttempt))
                return false;

            owner.Fail(string.IsNullOrWhiteSpace(reason)
                ? "the exact host session ended during native new-game bootstrap"
                : reason);

            // Failure cleanup can invoke callback-capable code and install a
            // successor. Once this owner matched, the caller must never resume
            // stale teardown and clear that successor's session/UI state.
            return true;
        }

        private static void RetireExact(Attempt candidate)
        {
            lock (Gate)
                if (ReferenceEquals(current, candidate)) current = null;
        }
    }
}
