using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Private custody for the one native producer that establishes the
    /// process-wide default world position. Nothing in this class is an
    /// admission decision for a new game or an online session.
    /// </summary>
    internal static class NativeBootstrapOriginCustody
    {
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const int MaximumSceneCallbackDepth = 8;

        private static readonly object Gate = new object();
        private static readonly Dictionary<int, long> SceneGenerations = new Dictionary<int, long>();
        private static readonly FieldInfo PositionSetField = typeof(World).GetField(
            "_player_default_pos_set", PrivateStatic);
        private static readonly FieldInfo PositionField = typeof(World).GetField(
            "_player_default_pos", PrivateStatic);

        [ThreadStatic]
        private static SceneCallbackScope activeSceneCallback;

        [ThreadStatic]
        private static ProducerFrame activeProducer;

        private static bool installedReady;
        private static bool sceneUnloadSubscribed;
        private static bool nativeOriginWriteSeen;
        private static bool sceneEpochExhausted;
        private static long nextSceneGeneration = 1;
        private static Receipt currentReceipt;

        private sealed class SceneCallbackScope
        {
            internal SceneCallbackScope Previous;
            internal ScenePin EventScene;
            internal Scene EventSceneValue;
            internal MainGame EntryMain;
            internal GameSave EntrySave;
            internal SerializableGameMap EntryMap;
            internal SteamLobbyManager EntryLobby;
            internal OnlineCoopManager EntryOnline;
            internal ulong EntrySessionGeneration;
            internal ulong EntryLobbyId;
            internal bool EntrySessionActive;
            internal bool EntryInLobby;
            internal bool EntryOnlineEnabled;
            internal ProducerFrame Candidate;
            internal int ProducerCallCount;
            internal bool NativeCallbackReturned;
            internal bool Invalid;
            internal bool InitialTemplateBinaryActive;
            internal bool InitialTemplateInvalid;
            internal bool InitialTemplateAttempted;
            internal bool InitialTemplateNormalized;
            internal bool InitialTemplatePreparing;
            internal bool InitialTemplateNativeToBinaryStarted;
            internal int InitialTemplateBinaryCallCount;
            internal int InitialTemplateSaveSceneCallCount;
            internal int InitialTemplateSaveSceneReturnCount;
            internal string InitialTemplateFailure;
            internal SerializableGameMap InitialTemplateMap;
            internal MainGame InitialTemplateMain;
            internal GameSave InitialTemplateSave;
            internal World InitialTemplateWorld;
            internal Transform InitialTemplateRoot;
            internal ScenePin InitialTemplateEventScene;
            internal ScenePin InitialTemplateWorldScene;
            internal SteamLobbyManager InitialTemplateLobby;
            internal OnlineCoopManager InitialTemplateOnline;
            internal ulong InitialTemplateSessionGeneration;
            internal ulong InitialTemplateLobbyId;
            internal bool InitialTemplateSessionActive;
            internal bool InitialTemplateInLobby;
            internal bool InitialTemplateOnlineEnabled;
        }

        private sealed class RootTransitionScope
        {
            internal MainGame Main;
            internal World World;
            internal Transform Root;
            internal Receipt ReceiptAtEntry;
            internal ProducerFrame[] CandidatesAtEntry;
        }

        private sealed class GuiSceneTransitionScope
        {
            internal MainGame MainBefore;
            internal World WorldBefore;
            internal Transform RootBefore;
            internal Receipt ReceiptAtEntry;
            internal ProducerFrame[] CandidatesAtEntry;
        }

        private sealed class ProducerFrame
        {
            internal readonly object Identity = new object();
            internal SceneCallbackScope Callback;
            internal World World;
            internal GameObject WorldObject;
            internal Transform WorldTransform;
            internal MainGame Main;
            internal World MainWorld;
            internal Transform MainWorldRoot;
            internal ScenePin EventScene;
            internal ScenePin WorldScene;
            internal PlayerComponent SelectedComponent;
            internal GameObject SelectedObject;
            internal Transform SelectedTransform;
            internal Vector3 Position;
            internal bool WriteStarted;
            internal bool FlagWritten;
            internal bool ComponentObserved;
            internal bool GameObjectObserved;
            internal bool TransformObserved;
            internal bool PositionObserved;
            internal bool PositionStored;
            internal bool NativeBodyReturned;
            internal bool ProducerCallReturned;
            internal bool Invalid;
        }

        private struct ScenePin
        {
            internal int Handle;
            internal long Generation;
            internal string Name;

            internal bool IsCurrent(Scene scene)
            {
                if (scene.handle != Handle || !scene.IsValid() || !scene.isLoaded ||
                    !string.Equals(scene.name, Name, StringComparison.Ordinal))
                    return false;
                lock (Gate)
                    return SceneGenerations.TryGetValue(Handle, out long generation) &&
                        generation == Generation;
            }

            internal bool SameLifetime(ScenePin other)
            {
                return Handle == other.Handle && Generation == other.Generation &&
                    string.Equals(Name, other.Name, StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// This type has no public constructor and is only created after the
        /// actual native field store, native normal return, producer call
        /// return, and enclosing GameLoader callback normal return.
        /// </summary>
        private sealed class Receipt
        {
            internal readonly object OwnerToken;
            internal readonly World World;
            internal readonly GameObject WorldObject;
            internal readonly Transform WorldTransform;
            internal readonly MainGame Main;
            internal readonly World MainWorld;
            internal readonly Transform MainWorldRoot;
            internal readonly ScenePin EventScene;
            internal readonly Scene EventSceneValue;
            internal readonly ScenePin WorldScene;
            internal readonly PlayerComponent SelectedComponent;
            internal readonly GameObject SelectedObject;
            internal readonly Transform SelectedTransform;
            internal readonly Vector3 Position;
            internal readonly MethodInfo NativeProducer;
            internal readonly FieldInfo NativePositionField;
            internal readonly FieldInfo NativePositionSetField;

            internal Receipt(ProducerFrame frame)
            {
                OwnerToken = frame.Identity;
                World = frame.World;
                WorldObject = frame.WorldObject;
                WorldTransform = frame.WorldTransform;
                Main = frame.Main;
                MainWorld = frame.MainWorld;
                MainWorldRoot = frame.MainWorldRoot;
                EventScene = frame.EventScene;
                EventSceneValue = frame.Callback.EventSceneValue;
                WorldScene = frame.WorldScene;
                SelectedComponent = frame.SelectedComponent;
                SelectedObject = frame.SelectedObject;
                SelectedTransform = frame.SelectedTransform;
                Position = frame.Position;
                NativeProducer = typeof(World).GetMethod("FindAndRemovePlayerPrefab",
                    BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                NativePositionField = PositionField;
                NativePositionSetField = PositionSetField;
            }
        }

        /// <summary>
        /// Opaque lease over one already accepted native origin receipt. It
        /// never manufactures a position or turns a caller supplied flag into
        /// origin authority.
        /// </summary>
        internal sealed class OriginLease
        {
            private readonly Receipt receipt;

            private OriginLease(Receipt exactReceipt)
            {
                receipt = exactReceipt;
            }

            internal static OriginLease Create(object opaqueReceipt)
            {
                return opaqueReceipt is Receipt exactReceipt
                    ? new OriginLease(exactReceipt) : null;
            }

            internal bool IsCurrent => receipt != null &&
                ReferenceEquals(CurrentReceiptSnapshot(), receipt) &&
                IsReceiptCurrent(receipt);

            internal bool IsBoundTo(MainGame main, World world, Transform root)
            {
                return IsCurrent && main != null && world != null && root != null &&
                    ReferenceEquals(receipt.Main, main) &&
                    ReferenceEquals(receipt.World, world) &&
                    ReferenceEquals(receipt.WorldTransform, root) &&
                    ReferenceEquals(main.world, world) &&
                    ReferenceEquals(main.world_root, root) && IsCurrent;
            }

            /// <summary>
            /// Passive final fence for a caller that has already completed its
            /// callback-capable account/session checks. This only reads the
            /// pinned receipt, managed root identities, scene-generation map,
            /// and the native position backing fields; it does not query Unity
            /// scene/component APIs or run patch-readiness validation.
            /// </summary>
            internal bool IsPassivelyBoundTo(MainGame main, World world,
                Transform root, out Vector3 position)
            {
                position = default(Vector3);
                try
                {
                    Receipt exactReceipt = receipt;
                    if (ReferenceEquals(exactReceipt, null) ||
                        ReferenceEquals(main, null) ||
                        ReferenceEquals(world, null) ||
                        ReferenceEquals(root, null) ||
                        !ReferenceEquals(CurrentReceiptSnapshot(),
                            exactReceipt) ||
                        !ReferenceEquals(MainGame.me, main) ||
                        !ReferenceEquals(exactReceipt.Main, main) ||
                        !ReferenceEquals(exactReceipt.World, world) ||
                        !ReferenceEquals(exactReceipt.WorldTransform, root) ||
                        !ReferenceEquals(exactReceipt.MainWorld, world) ||
                        !ReferenceEquals(exactReceipt.MainWorldRoot, root) ||
                        !ReferenceEquals(main.world, world) ||
                        !ReferenceEquals(main.world_root, root) ||
                        exactReceipt.NativePositionField == null ||
                        exactReceipt.NativePositionSetField == null ||
                        !ReferenceEquals(exactReceipt.NativePositionField,
                            PositionField) ||
                        !ReferenceEquals(exactReceipt.NativePositionSetField,
                            PositionSetField))
                        return false;

                    lock (Gate)
                    {
                        if (!installedReady || !sceneUnloadSubscribed ||
                            sceneEpochExhausted ||
                            !SceneGenerations.TryGetValue(
                                exactReceipt.EventScene.Handle,
                                out long eventGeneration) ||
                            eventGeneration != exactReceipt.EventScene.Generation ||
                            !SceneGenerations.TryGetValue(
                                exactReceipt.WorldScene.Handle,
                                out long worldGeneration) ||
                            worldGeneration != exactReceipt.WorldScene.Generation)
                            return false;
                    }

                    if (!(PositionSetField?.GetValue(null) is bool isSet) ||
                        !isSet ||
                        !(PositionField?.GetValue(null) is Vector3 currentPosition) ||
                        !SameVectorBits(currentPosition, exactReceipt.Position))
                        return false;
                    position = exactReceipt.Position;
                    return ReferenceEquals(CurrentReceiptSnapshot(), exactReceipt);
                }
                catch (Exception)
                {
                    position = default(Vector3);
                    return false;
                }
            }

            internal bool TryGetCapturedPosition(out Vector3 position)
            {
                position = default(Vector3);
                if (!IsCurrent) return false;
                position = receipt.Position;
                return IsCurrent;
            }
        }

        internal static bool TryCaptureCurrentOrigin(out OriginLease lease)
        {
            lease = null;
            try
            {
                if (!ObserverHooksReadyNow()) return false;
                Receipt receipt = CurrentReceiptSnapshot();
                if (receipt == null || !IsReceiptCurrent(receipt)) return false;
                OriginLease candidate = OriginLease.Create(receipt);
                if (!candidate.IsCurrent) return false;
                lease = candidate;
                return true;
            }
            catch (Exception)
            {
                lease = null;
                return false;
            }
        }

        internal static object EnterSceneCallback(Scene scene)
        {
            SceneCallbackScope scope = null;
            try
            {
                if (!ObserverHooksReadyNow()) return null;
                int depth = 0;
                for (SceneCallbackScope active = activeSceneCallback;
                     active != null; active = active.Previous)
                    depth++;
                if (depth >= MaximumSceneCallbackDepth)
                {
                    InvalidateActiveSceneCallbacks();
                    ReconcileSceneGenerations();
                    return null;
                }

                MainGame entryMain = MainGame.me;
                GameSave entrySave = entryMain?.save;
                SerializableGameMap entryMap = entrySave?.map;
                SteamLobbyManager entryLobby = SteamLobbyManager.Instance;
                OnlineCoopManager entryOnline = OnlineCoopManager.Instance;
                ulong entrySessionGeneration = SteamIdCharacterResolver.SessionGeneration;
                bool entrySessionActive = SteamIdCharacterResolver.IsSessionActive;
                ulong entryLobbyId = entryLobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                bool entryInLobby = entryLobby?.IsInLobby == true;
                bool entryOnlineEnabled = entryOnline?.IsOnlineCoopEnabled == true;
                if (!TryCaptureScene(scene, out ScenePin eventScene)) return null;
                for (SceneCallbackScope active = activeSceneCallback;
                     active != null; active = active.Previous)
                    if (active.InitialTemplateBinaryActive)
                        RefuseInitialTemplate(active,
                            "a nested native scene callback interrupted the cold initial-map capture");
                scope = new SceneCallbackScope
                {
                    Previous = activeSceneCallback,
                    EventScene = eventScene,
                    EventSceneValue = scene,
                    EntryMain = entryMain,
                    EntrySave = entrySave,
                    EntryMap = entryMap,
                    EntryLobby = entryLobby,
                    EntryOnline = entryOnline,
                    EntrySessionGeneration = entrySessionGeneration,
                    EntryLobbyId = entryLobbyId,
                    EntrySessionActive = entrySessionActive,
                    EntryInLobby = entryInLobby,
                    EntryOnlineEnabled = entryOnlineEnabled
                };
                activeSceneCallback = scope;
            }
            catch (Exception)
            {
                if (scope != null) scope.Invalid = true;
                InvalidateActiveSceneCallbacks();
                ReconcileSceneGenerations();
            }
            return scope;
        }

        internal static void MarkSceneCallbackNormalReturn(Scene scene)
        {
            try
            {
                if (!ObserverHooksReadyNow()) return;
                SceneCallbackScope scope = activeSceneCallback;
                if (scope == null || scope.Invalid || scope.ProducerCallCount != 1 ||
                    scope.Candidate == null || !scope.Candidate.ProducerCallReturned ||
                    !scope.Candidate.NativeBodyReturned ||
                    !scope.EventScene.IsCurrent(scene))
                {
                    if (scope != null) scope.Invalid = true;
                    if (scope?.Candidate != null) scope.Candidate.Invalid = true;
                    return;
                }
                scope.NativeCallbackReturned = true;
            }
            catch (Exception)
            {
                if (activeSceneCallback != null) activeSceneCallback.Invalid = true;
                if (activeSceneCallback?.Candidate != null)
                    activeSceneCallback.Candidate.Invalid = true;
            }
        }

        internal static void ExitSceneCallback(object state, Exception exception)
        {
            SceneCallbackScope scope = state as SceneCallbackScope;
            if (scope == null) return;
            try
            {
                if (ReferenceEquals(activeSceneCallback, scope))
                    activeSceneCallback = scope.Previous;
                if (!ObserverHooksReadyNow() || exception != null || scope.Invalid ||
                    scope.ProducerCallCount != 1 || scope.Candidate == null ||
                    !scope.NativeCallbackReturned)
                {
                    if (scope.Candidate != null) scope.Candidate.Invalid = true;
                    return;
                }

                ProducerFrame frame = scope.Candidate;
                if (!frame.ProducerCallReturned || !frame.NativeBodyReturned ||
                    !HasCompleteProducerEvidence(frame) || !RootsAndScenesMatch(frame))
                {
                    frame.Invalid = true;
                    return;
                }

                lock (Gate)
                {
                    if (!ObserverHooksReadyNow())
                    {
                        frame.Invalid = true;
                        return;
                    }
                    if (frame.Invalid || !HasCompleteProducerEvidence(frame) ||
                        !RootsAndScenesMatch(frame))
                    {
                        frame.Invalid = true;
                        return;
                    }
                    currentReceipt = new Receipt(frame);
                }
            }
            catch (Exception)
            {
                if (scope.Candidate != null) scope.Candidate.Invalid = true;
                InvalidateReceiptForFrame(scope.Candidate);
            }
            finally
            {
                ReconcileSceneGenerations();
            }
        }

        internal static object BeginWorldRootTransition()
        {
            if (!ObserverHooksReadyNow()) return null;
            var scope = new RootTransitionScope
            {
                ReceiptAtEntry = CurrentReceiptSnapshot(),
                CandidatesAtEntry = CaptureActiveCandidates()
            };
            try
            {
                MainGame main = MainGame.me;
                scope.Main = main;
                scope.World = main == null ? null : main.world;
                scope.Root = main == null ? null : main.world_root;
                return scope;
            }
            catch (Exception)
            {
                InvalidateReceiptSnapshot(scope.ReceiptAtEntry);
                InvalidateCandidates(scope.CandidatesAtEntry);
                return null;
            }
        }

        internal static void EndWorldRootTransition(object state,
            Exception exception)
        {
            RootTransitionScope scope = state as RootTransitionScope;
            if (scope == null) return;
            try
            {
                if (!ObserverHooksReadyNow()) return;
                MainGame main = MainGame.me;
                World world = main == null ? null : main.world;
                Transform root = main == null ? null : main.world_root;
                bool changed = !ReferenceEquals(scope.Main, main) ||
                    !ReferenceEquals(scope.World, world) ||
                    !ReferenceEquals(scope.Root, root);
                if (changed || exception != null)
                    InvalidateForRootTransition(scope.Main, main,
                        scope.ReceiptAtEntry, scope.CandidatesAtEntry);
            }
            catch (Exception)
            {
                InvalidateReceiptSnapshot(scope.ReceiptAtEntry);
                InvalidateCandidates(scope.CandidatesAtEntry);
            }
        }

        internal static object BeginGuiSceneTransition(MainGame instance)
        {
            if (!ObserverHooksReadyNow()) return null;
            var scope = new GuiSceneTransitionScope
            {
                ReceiptAtEntry = CurrentReceiptSnapshot(),
                CandidatesAtEntry = CaptureActiveCandidates()
            };
            try
            {
                MainGame main = MainGame.me;
                scope.MainBefore = main;
                scope.WorldBefore = main == null ? null : main.world;
                scope.RootBefore = main == null ? null : main.world_root;
                return scope;
            }
            catch (Exception)
            {
                InvalidateReceiptSnapshot(scope.ReceiptAtEntry);
                InvalidateCandidates(scope.CandidatesAtEntry);
                return null;
            }
        }

        internal static void EndGuiSceneTransition(MainGame instance,
            object state, Exception exception)
        {
            GuiSceneTransitionScope scope = state as GuiSceneTransitionScope;
            if (scope == null) return;
            try
            {
                if (!ObserverHooksReadyNow()) return;
                MainGame main = MainGame.me;
                World world = main == null ? null : main.world;
                Transform root = main == null ? null : main.world_root;
                bool changed = !ReferenceEquals(scope.MainBefore, main) ||
                    !ReferenceEquals(scope.WorldBefore, world) ||
                    !ReferenceEquals(scope.RootBefore, root) ||
                    !ReferenceEquals(instance, scope.MainBefore);
                if (changed || exception != null)
                    InvalidateForRootTransition(scope.MainBefore, main,
                        scope.ReceiptAtEntry, scope.CandidatesAtEntry);
            }
            catch (Exception)
            {
                InvalidateReceiptSnapshot(scope.ReceiptAtEntry);
                InvalidateCandidates(scope.CandidatesAtEntry);
            }
        }

        /// <summary>
        /// Called only by the replacement emitted at the audited
        /// GameLoader.OnSceneLoaded callsite. It always invokes the native
        /// method exactly once, even when observation is unavailable.
        /// </summary>
        internal static void RunWorldProducerFromScene(World world, Scene eventScene)
        {
            SceneCallbackScope callback = activeSceneCallback;
            ProducerFrame previous = activeProducer;
            ProducerFrame frame = null;
            try
            {
                if (previous != null) previous.Invalid = true;
                activeProducer = null;
                if (previous == null && callback != null && !callback.Invalid &&
                    ObserverHooksReadyNow() &&
                    callback.ProducerCallCount == 0 &&
                    callback.EventScene.IsCurrent(eventScene) &&
                    TryBeginProducer(callback, world, eventScene, out frame))
                {
                    callback.Candidate = frame;
                    callback.ProducerCallCount++;
                    activeProducer = frame;
                }
                else if (callback != null)
                {
                    callback.ProducerCallCount++;
                    if (callback.ProducerCallCount != 1) callback.Invalid = true;
                }
                if (previous != null && callback != null) callback.Invalid = true;
            }
            catch (Exception)
            {
                if (frame != null) frame.Invalid = true;
                activeProducer = null;
            }

            bool returned = false;
            try
            {
                world.FindAndRemovePlayerPrefab();
                returned = true;
            }
            finally
            {
                try
                {
                    if (frame != null)
                    {
                        frame.ProducerCallReturned = returned;
                        if (!returned || !frame.NativeBodyReturned ||
                            !HasCompleteProducerEvidence(frame) || !RootsAndScenesMatch(frame))
                            frame.Invalid = true;
                    }
                }
                catch (Exception)
                {
                    if (frame != null) frame.Invalid = true;
                }
                activeProducer = previous;
            }
        }

        /// <summary>
        /// Replacement for the one audited cold GameLoader callsite. It always
        /// invokes the native map codec exactly once and lets its exceptions
        /// escape unchanged; the transient callback context only enables the
        /// separate SaveSceneToMe observer.
        /// </summary>
        internal static byte[] RunInitialMapToBinaryFromScene(
            SerializableGameMap map, bool atGameStart)
        {
            SceneCallbackScope scope = TryBeginInitialTemplateBinary(map, atGameStart);
            if (scope == null) return map.ToBinary(atGameStart);

            bool returned = false;
            try
            {
                scope.InitialTemplateNativeToBinaryStarted = true;
                byte[] result = map.ToBinary(atGameStart);
                returned = true;
                return result;
            }
            finally
            {
                EndInitialTemplateBinary(scope, returned);
            }
        }

        /// <summary>Called by the existing SaveSceneToMe prefix before native callbacks.</summary>
        internal static object BeginInitialTemplateSaveScene(
            SerializableGameMap map, bool atGameStart, bool coldOffline)
        {
            SceneCallbackScope scope = activeSceneCallback;
            if (scope == null || !scope.InitialTemplateBinaryActive) return null;

            scope.InitialTemplateAttempted = true;
            scope.InitialTemplateSaveSceneCallCount++;
            if (!coldOffline || scope.InitialTemplateSaveSceneCallCount != 1 ||
                !scope.InitialTemplateNativeToBinaryStarted ||
                scope.InitialTemplatePreparing ||
                !atGameStart || !ReferenceEquals(scope.InitialTemplateMap, map) ||
                !IsInitialTemplateScopeCurrent(scope))
                RefuseInitialTemplate(scope,
                    !coldOffline
                        ? "native SaveSceneToMe entered an active game, lobby, or character session"
                        : "native SaveSceneToMe did not match its one cold captured-map call");
            return scope;
        }

        /// <summary>Called only by the successful Harmony postfix after the native body.</summary>
        internal static bool TryCompleteInitialTemplateSaveScene(
            object opaqueScope, SerializableGameMap map, bool atGameStart,
            bool originalRan, out string error)
        {
            error = "cold initial-template capture scope is unavailable";
            SceneCallbackScope scope = opaqueScope as SceneCallbackScope;
            if (scope == null) return false;
            if (!originalRan)
            {
                RefuseInitialTemplate(scope,
                    "native SaveSceneToMe was skipped before its original body");
                error = scope.InitialTemplateFailure;
                return false;
            }
            if (scope.InitialTemplateInvalid || !scope.InitialTemplateAttempted ||
                scope.InitialTemplateSaveSceneCallCount != 1 ||
                scope.InitialTemplateSaveSceneReturnCount != 0 || !atGameStart ||
                !ReferenceEquals(scope.InitialTemplateMap, map) ||
                !IsInitialTemplateScopeCurrent(scope))
            {
                RefuseInitialTemplate(scope,
                    "native SaveSceneToMe return was stale, reentrant, or unmatched");
                error = scope.InitialTemplateFailure;
                return false;
            }
            scope.InitialTemplateSaveSceneReturnCount++;
            error = null;
            return true;
        }

        internal static bool IsCurrentInitialTemplateSaveScene(object opaqueScope,
            SerializableGameMap map, bool atGameStart)
        {
            SceneCallbackScope scope = opaqueScope as SceneCallbackScope;
            return scope != null && atGameStart &&
                scope.InitialTemplateSaveSceneCallCount == 1 &&
                scope.InitialTemplateSaveSceneReturnCount == 1 &&
                !scope.InitialTemplateInvalid &&
                ReferenceEquals(scope.InitialTemplateMap, map) &&
                IsInitialTemplateScopeCurrent(scope);
        }

        internal static void CompleteInitialTemplateNormalization(
            object opaqueScope, bool normalized, string error)
        {
            SceneCallbackScope scope = opaqueScope as SceneCallbackScope;
            if (scope == null) return;
            if (!normalized)
            {
                RefuseInitialTemplate(scope, string.IsNullOrEmpty(error)
                    ? "captured initial map did not pass bounded admission"
                    : error);
                return;
            }
            if (scope.InitialTemplateBinaryActive &&
                scope.InitialTemplateSaveSceneCallCount == 1 &&
                scope.InitialTemplateSaveSceneReturnCount == 1 &&
                !scope.InitialTemplateInvalid)
                scope.InitialTemplateNormalized = true;
            else
                RefuseInitialTemplate(scope,
                    "cold initial-template publication did not retain its admitted call scope");
        }

        internal static void RefuseInitialTemplateNormalization(
            object opaqueScope, string error)
        {
            RefuseInitialTemplate(opaqueScope as SceneCallbackScope, error);
        }

        internal static void FailInitialTemplateSaveScene(
            object opaqueScope, Exception exception)
        {
            if (exception != null)
                RefuseInitialTemplate(opaqueScope as SceneCallbackScope,
                    "native SaveSceneToMe threw " + exception.GetType().Name +
                    (string.IsNullOrEmpty(exception.Message) ? string.Empty :
                        ": " + exception.Message));
        }

        private static SceneCallbackScope TryBeginInitialTemplateBinary(
            SerializableGameMap map, bool atGameStart)
        {
            SceneCallbackScope callback = null;
            try
            {
                callback = activeSceneCallback;
                ProducerFrame frame = callback?.Candidate;
                for (SceneCallbackScope parent = callback?.Previous;
                     parent != null; parent = parent.Previous)
                    if (parent.InitialTemplateBinaryActive)
                    {
                        RefuseInitialTemplate(parent,
                            "nested native scene capture cannot continue a cold initial-map attempt");
                        return null;
                    }
                MainGame pinnedMain = MainGame.me;
                GameSave pinnedSave = pinnedMain?.save;
                SerializableGameMap pinnedMap = pinnedSave?.map;
                World pinnedWorld = pinnedMain?.world;
                Transform pinnedRoot = pinnedMain?.world_root;
                SteamLobbyManager pinnedLobby = SteamLobbyManager.Instance;
                OnlineCoopManager pinnedOnline = OnlineCoopManager.Instance;
                ulong pinnedSessionGeneration = SteamIdCharacterResolver.SessionGeneration;
                bool pinnedSessionActive = SteamIdCharacterResolver.IsSessionActive;
                ulong pinnedLobbyId = pinnedLobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                bool pinnedInLobby = pinnedLobby?.IsInLobby == true;
                bool pinnedOnlineEnabled = pinnedOnline?.IsOnlineCoopEnabled == true;
                ScenePin pinnedEventScene = callback == null
                    ? default(ScenePin) : callback.EventScene;
                ScenePin pinnedWorldScene = frame == null
                    ? default(ScenePin) : frame.WorldScene;
                if (callback == null || callback.Invalid || frame == null ||
                    callback.ProducerCallCount != 1 || callback.InitialTemplateBinaryActive ||
                    !atGameStart || MainGame.game_started || map == null ||
                    !ReferenceEquals(pinnedMain, frame.Main) ||
                    !ReferenceEquals(pinnedMain, callback.EntryMain) ||
                    !ReferenceEquals(pinnedSave, frame.Main.save) ||
                    !ReferenceEquals(pinnedSave, callback.EntrySave) ||
                    !ReferenceEquals(pinnedMap, map) ||
                    !ReferenceEquals(pinnedMap, callback.EntryMap) ||
                    !ReferenceEquals(pinnedWorld, frame.World) ||
                    !ReferenceEquals(pinnedRoot, frame.MainWorldRoot) ||
                    !ReferenceEquals(pinnedLobby, callback.EntryLobby) ||
                    !ReferenceEquals(pinnedOnline, callback.EntryOnline) ||
                    pinnedSessionGeneration != callback.EntrySessionGeneration ||
                    pinnedSessionActive != callback.EntrySessionActive ||
                    pinnedLobbyId != callback.EntryLobbyId ||
                    pinnedInLobby != callback.EntryInLobby ||
                    pinnedOnlineEnabled != callback.EntryOnlineEnabled ||
                    pinnedSessionActive || pinnedInLobby || pinnedOnlineEnabled ||
                    !frame.ProducerCallReturned || !frame.NativeBodyReturned ||
                    frame.Invalid || !HasCompleteProducerEvidence(frame) ||
                    !ObserverHooksReadyNow())
                {
                    if (callback?.InitialTemplateBinaryActive == true)
                        RefuseInitialTemplate(callback,
                            "cold initial-map ToBinary reentered its captured callsite");
                    return null;
                }

                callback.InitialTemplateBinaryActive = true;
                callback.InitialTemplatePreparing = true;
                callback.InitialTemplateInvalid = false;
                callback.InitialTemplateAttempted = true;
                callback.InitialTemplateNormalized = false;
                callback.InitialTemplateBinaryCallCount++;
                callback.InitialTemplateSaveSceneCallCount = 0;
                callback.InitialTemplateSaveSceneReturnCount = 0;
                callback.InitialTemplateFailure = null;
                callback.InitialTemplateMap = map;
                callback.InitialTemplateMain = pinnedMain;
                callback.InitialTemplateSave = pinnedSave;
                callback.InitialTemplateWorld = pinnedWorld;
                callback.InitialTemplateRoot = pinnedRoot;
                callback.InitialTemplateEventScene = pinnedEventScene;
                callback.InitialTemplateWorldScene = pinnedWorldScene;
                callback.InitialTemplateLobby = pinnedLobby;
                callback.InitialTemplateOnline = pinnedOnline;
                callback.InitialTemplateSessionGeneration = callback.EntrySessionGeneration;
                callback.InitialTemplateLobbyId = callback.EntryLobbyId;
                callback.InitialTemplateSessionActive = callback.EntrySessionActive;
                callback.InitialTemplateInLobby = callback.EntryInLobby;
                callback.InitialTemplateOnlineEnabled = callback.EntryOnlineEnabled;

                // Root validation may call Unity-facing accessors. Pin the
                // exact source first, then ensure those callbacks did not
                // replace the save/map/root while the callsite was checked.
                if (!RootsAndScenesMatch(frame) || callback.InitialTemplateInvalid ||
                    MainGame.game_started ||
                    !ReferenceEquals(MainGame.me, pinnedMain) ||
                    !ReferenceEquals(pinnedMain.save, pinnedSave) ||
                    !ReferenceEquals(pinnedSave.map, map) ||
                    !ReferenceEquals(pinnedMain.world, pinnedWorld) ||
                    !ReferenceEquals(pinnedMain.world_root, pinnedRoot) ||
                    !InitialTemplateOfflineContextIsCurrent(callback) ||
                    !pinnedEventScene.SameLifetime(frame.EventScene) ||
                    !pinnedWorldScene.SameLifetime(frame.WorldScene))
                {
                    RefuseInitialTemplate(callback,
                        "cold initial-map roots changed while the native source was pinned");
                    return callback;
                }
                callback.InitialTemplatePreparing = false;
                return callback;
            }
            catch (Exception)
            {
                if (callback?.InitialTemplateBinaryActive == true)
                {
                    RefuseInitialTemplate(callback,
                        "cold initial-map source checks failed before native capture");
                    return callback;
                }
                return null;
            }
        }

        private static bool IsInitialTemplateScopeCurrent(SceneCallbackScope scope)
        {
            try
            {
                ProducerFrame frame = scope?.Candidate;
                if (scope == null || !scope.InitialTemplateBinaryActive ||
                    scope.InitialTemplateInvalid || frame == null ||
                    !ReferenceEquals(activeSceneCallback, scope) ||
                    !ReferenceEquals(frame.Callback, scope) ||
                    !ReferenceEquals(scope.InitialTemplateMap, frame.Main?.save?.map) ||
                    !ReferenceEquals(scope.InitialTemplateMain, frame.Main) ||
                    !ReferenceEquals(scope.InitialTemplateMain, MainGame.me) ||
                    !ReferenceEquals(scope.InitialTemplateSave, frame.Main?.save) ||
                    !ReferenceEquals(scope.InitialTemplateWorld, frame.World) ||
                    !ReferenceEquals(scope.InitialTemplateWorld, frame.Main?.world) ||
                    !ReferenceEquals(scope.InitialTemplateRoot, frame.MainWorldRoot) ||
                    !ReferenceEquals(scope.InitialTemplateRoot, frame.Main?.world_root) ||
                    frame.Invalid || !frame.ProducerCallReturned ||
                    !frame.NativeBodyReturned || MainGame.game_started ||
                    scope.InitialTemplateBinaryCallCount != 1 ||
                    !scope.InitialTemplateNativeToBinaryStarted ||
                    scope.InitialTemplatePreparing ||
                    !InitialTemplateOfflineContextIsCurrent(scope) ||
                    !HasCompleteProducerEvidence(frame) ||
                    !scope.InitialTemplateEventScene.SameLifetime(frame.EventScene) ||
                    !scope.InitialTemplateWorldScene.SameLifetime(frame.WorldScene) ||
                    !ScenePinGenerationIsCurrent(scope.InitialTemplateEventScene) ||
                    !ScenePinGenerationIsCurrent(scope.InitialTemplateWorldScene) ||
                    PositionSetField == null || PositionField == null ||
                    !(PositionSetField.GetValue(null) is bool set) || !set ||
                    !(PositionField.GetValue(null) is Vector3 position) ||
                    !SameVectorBits(position, frame.Position))
                    return false;
                return ObserverHooksReadyNow();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ScenePinGenerationIsCurrent(ScenePin pin)
        {
            lock (Gate)
                return SceneGenerations.TryGetValue(pin.Handle, out long generation) &&
                    generation == pin.Generation;
        }

        private static bool InitialTemplateOfflineContextIsCurrent(
            SceneCallbackScope scope)
        {
            try
            {
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                return scope != null && !MainGame.game_started &&
                    ReferenceEquals(MainGame.me, scope.EntryMain) &&
                    ReferenceEquals(scope.EntryMain?.save, scope.EntrySave) &&
                    ReferenceEquals(scope.EntrySave?.map, scope.EntryMap) &&
                    ReferenceEquals(lobby, scope.InitialTemplateLobby) &&
                    ReferenceEquals(online, scope.InitialTemplateOnline) &&
                    SteamIdCharacterResolver.SessionGeneration ==
                        scope.InitialTemplateSessionGeneration &&
                    SteamIdCharacterResolver.IsSessionActive ==
                        scope.InitialTemplateSessionActive &&
                    !scope.InitialTemplateSessionActive &&
                    (lobby?.CurrentLobbyID.m_SteamID ?? 0UL) ==
                        scope.InitialTemplateLobbyId &&
                    (lobby?.IsInLobby == true) == scope.InitialTemplateInLobby &&
                    !scope.InitialTemplateInLobby &&
                    (online?.IsOnlineCoopEnabled == true) ==
                        scope.InitialTemplateOnlineEnabled &&
                    !scope.InitialTemplateOnlineEnabled;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void EndInitialTemplateBinary(
            SceneCallbackScope scope, bool originalReturned)
        {
            if (scope == null) return;
            try
            {
                if (scope.InitialTemplateAttempted && !scope.InitialTemplateNormalized &&
                    string.IsNullOrEmpty(scope.InitialTemplateFailure))
                    RefuseInitialTemplate(scope, !originalReturned
                        ? "native initial-map ToBinary threw before template normalization completed"
                        : scope.InitialTemplateSaveSceneCallCount != 1
                            ? "native initial-map ToBinary did not invoke exactly one SaveSceneToMe"
                            : scope.InitialTemplateSaveSceneReturnCount != 1
                                ? "native SaveSceneToMe did not return successfully exactly once"
                                : "cold initial-template normalization did not publish");

                string failure = scope.InitialTemplateAttempted &&
                    !scope.InitialTemplateNormalized ? scope.InitialTemplateFailure : null;
                scope.InitialTemplateBinaryActive = false;
                scope.InitialTemplateInvalid = false;
                scope.InitialTemplateMap = null;
                scope.InitialTemplateMain = null;
                scope.InitialTemplateSave = null;
                scope.InitialTemplateWorld = null;
                scope.InitialTemplateRoot = null;
                scope.EntryMain = null;
                scope.EntrySave = null;
                scope.EntryMap = null;
                scope.EntryLobby = null;
                scope.EntryOnline = null;
                scope.InitialTemplateLobby = null;
                scope.InitialTemplateOnline = null;
                scope.InitialTemplateEventScene = default(ScenePin);
                scope.InitialTemplateWorldScene = default(ScenePin);
                scope.InitialTemplatePreparing = false;
                scope.InitialTemplateNativeToBinaryStarted = false;
                scope.InitialTemplateFailure = null;
                if (!string.IsNullOrEmpty(failure))
                {
                    try { CoopMod.Logger.LogWarning(
                        "[SaveManifest] Cold initial-map compatibility refused: " + failure); }
                    catch (Exception) { }
                }
            }
            catch (Exception)
            {
                scope.InitialTemplateBinaryActive = false;
                scope.InitialTemplateInvalid = true;
            }
        }

        private static void RefuseInitialTemplate(
            SceneCallbackScope scope, string error)
        {
            if (scope == null || scope.InitialTemplateNormalized) return;
            scope.InitialTemplateInvalid = true;
            if (string.IsNullOrEmpty(scope.InitialTemplateFailure))
                scope.InitialTemplateFailure = string.IsNullOrEmpty(error)
                    ? "cold initial-template capture was refused" : error;
        }

        /// <summary>Injected immediately before the native true flag store.</summary>
        internal static void BeginNativeOriginWrite()
        {
            try
            {
                ProducerFrame frame = activeProducer;
                bool alreadySeen;
                lock (Gate)
                {
                    alreadySeen = nativeOriginWriteSeen;
                    // This marker is injected immediately before the native
                    // static flag store. Preserve that irreversible process
                    // history even when observer readiness has been lost.
                    nativeOriginWriteSeen = true;
                }
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (alreadySeen)
                {
                    if (frame != null) frame.Invalid = true;
                    InvalidateCurrentReceipt();
                    return;
                }
                if (frame == null)
                {
                    InvalidateCurrentReceipt();
                    return;
                }
                bool isSet;
                if (frame.Invalid || frame.WriteStarted ||
                    !TryReadPositionSet(out isSet) || isSet)
                {
                    frame.Invalid = true;
                    return;
                }
                frame.WriteStarted = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Injected immediately after the native true flag store.</summary>
        internal static void ObserveNativeOriginFlagStore()
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.WriteStarted ||
                    !TryReadPositionSet(out bool isSet) || !isSet)
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.FlagWritten = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Duplicates and records the actual getter receiver.</summary>
        internal static void ObserveSelectedComponent(PlayerComponent component)
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.FlagWritten ||
                    frame.ComponentObserved || ReferenceEquals(component, null) || component == null)
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.SelectedComponent = component;
                frame.ComponentObserved = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Records the actual native Component.gameObject result.</summary>
        internal static void ObserveNativeGameObject(GameObject gameObject)
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.ComponentObserved ||
                    frame.GameObjectObserved || gameObject == null ||
                    gameObject.scene.handle != frame.WorldScene.Handle)
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.SelectedObject = gameObject;
                frame.GameObjectObserved = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Records the actual native GameObject.transform result.</summary>
        internal static void ObserveNativeTransform(Transform transform)
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.GameObjectObserved ||
                    frame.TransformObserved || transform == null ||
                    !ReferenceEquals(transform.gameObject, frame.SelectedObject) ||
                    !transform.IsChildOf(frame.WorldTransform))
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.SelectedTransform = transform;
                frame.TransformObserved = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Duplicates the actual localPosition getter result.</summary>
        internal static void ObserveNativeLocalPosition(Vector3 position)
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.ComponentObserved ||
                    frame.PositionObserved)
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.Position = position;
                frame.PositionObserved = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Injected immediately after the native backing-field store.</summary>
        internal static void ObserveNativePositionStore()
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !frame.PositionObserved ||
                    !TryReadPositionSet(out bool isSet) || !isSet ||
                    !TryReadPosition(out Vector3 stored) || !SameVectorBits(frame.Position, stored))
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.PositionStored = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        /// <summary>Injected at each original native normal return.</summary>
        internal static void ObserveNativeBodyNormalReturn(World world)
        {
            try
            {
                ProducerFrame frame = activeProducer;
                if (!ObserverHooksReadyNow())
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                if (frame == null || frame.Invalid || !ReferenceEquals(frame.World, world) ||
                    !frame.PositionStored || frame.NativeBodyReturned)
                {
                    if (frame != null) frame.Invalid = true;
                    return;
                }
                frame.NativeBodyReturned = true;
            }
            catch (Exception)
            {
                if (activeProducer != null) activeProducer.Invalid = true;
            }
        }

        private static bool TryBeginProducer(SceneCallbackScope callback,
            World world, Scene eventScene, out ProducerFrame frame)
        {
            frame = null;
            if (!ObserverHooksReadyNow() || world == null ||
                PositionField == null || PositionSetField == null ||
                !TryReadPositionSet(out bool isSet))
                return false;

            if (currentReceipt != null)
            {
                if (!IsReceiptCurrent(currentReceipt)) currentReceipt = null;
                else if (isSet && ReferenceEquals(currentReceipt.World, world))
                    return false;
                else
                {
                    currentReceipt = null;
                    return false;
                }
            }

            bool nativeWriteWasSeen;
            lock (Gate)
            {
                if (isSet) nativeOriginWriteSeen = true;
                nativeWriteWasSeen = nativeOriginWriteSeen;
            }

            // The native position flag is process-wide and has no supported
            // reset. A set flag without our earlier observation is not origin.
            if (isSet || nativeWriteWasSeen) return false;

            MainGame main = MainGame.me;
            GameObject worldObject = world.gameObject;
            Transform worldTransform = world.transform;
            if (main == null || worldObject == null || worldTransform == null ||
                !ReferenceEquals(main.world, world) ||
                !ReferenceEquals(main.world_root, worldTransform) ||
                !ReferenceEquals(worldTransform.gameObject, worldObject))
                return false;

            Scene worldScene = worldObject.scene;
            if (!TryCaptureScene(worldScene, out ScenePin worldPin)) return false;
            if (!callback.EventScene.IsCurrent(eventScene) ||
                !worldPin.IsCurrent(worldScene))
                return false;
            if (!ObserverHooksReadyNow()) return false;

            frame = new ProducerFrame
            {
                Callback = callback,
                World = world,
                WorldObject = worldObject,
                WorldTransform = worldTransform,
                Main = main,
                MainWorld = main.world,
                MainWorldRoot = main.world_root,
                EventScene = callback.EventScene,
                WorldScene = worldPin
            };
            return true;
        }

        private static bool TryCaptureScene(Scene scene, out ScenePin pin)
        {
            pin = default(ScenePin);
            bool exhausted = false;
            lock (Gate)
            {
                if (sceneEpochExhausted || nextSceneGeneration <= 0 ||
                    nextSceneGeneration == long.MaxValue)
                {
                    LatchSceneEpochExhaustionLocked();
                    exhausted = true;
                }
                else
                {
                    if (!SceneGenerations.TryGetValue(scene.handle, out long generation))
                    {
                        generation = nextSceneGeneration++;
                        SceneGenerations.Add(scene.handle, generation);
                    }
                    pin = new ScenePin
                    {
                        Handle = scene.handle,
                        Generation = generation,
                        Name = scene.name
                    };
                }
            }
            if (exhausted)
            {
                RetireAfterReadinessLoss();
                return false;
            }
            return true;
        }

        private static bool HasCompleteProducerEvidence(ProducerFrame frame)
        {
            return frame != null && !frame.Invalid && frame.WriteStarted &&
                frame.FlagWritten && frame.ComponentObserved &&
                frame.GameObjectObserved && frame.TransformObserved &&
                frame.PositionObserved && frame.PositionStored &&
                frame.NativeBodyReturned;
        }

        private static bool RootsAndScenesMatch(ProducerFrame frame)
        {
            try
            {
                if (!ObserverHooksReadyNow() || frame == null || frame.Invalid || frame.World == null ||
                    frame.WorldObject == null || frame.WorldTransform == null ||
                    frame.Main == null || !ReferenceEquals(MainGame.me, frame.Main) ||
                    !ReferenceEquals(frame.Main.world, frame.MainWorld) ||
                    !ReferenceEquals(frame.MainWorld, frame.World) ||
                    !ReferenceEquals(frame.Main.world_root, frame.MainWorldRoot) ||
                    !ReferenceEquals(frame.MainWorldRoot, frame.WorldTransform) ||
                    !ReferenceEquals(frame.World.gameObject, frame.WorldObject) ||
                    !ReferenceEquals(frame.World.transform, frame.WorldTransform) ||
                    !ReferenceEquals(frame.WorldTransform.gameObject, frame.WorldObject) ||
                    frame.WorldObject.scene.handle != frame.WorldScene.Handle ||
                    frame.Callback == null ||
                    !frame.EventScene.IsCurrent(frame.Callback.EventSceneValue) ||
                    !frame.WorldScene.IsCurrent(frame.WorldObject.scene) ||
                    !TryReadPositionSet(out bool isSet) || !isSet ||
                    !TryReadPosition(out Vector3 stored) || !SameVectorBits(frame.Position, stored))
                    return false;
                return ObserverHooksReadyNow();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsReceiptCurrent(Receipt receipt)
        {
            try
            {
                bool isSet;
                Vector3 position;
                if (!ObserverHooksReadyNow() || receipt == null ||
                    receipt.World == null || receipt.WorldObject == null ||
                    receipt.WorldTransform == null || receipt.Main == null ||
                    !ReferenceEquals(MainGame.me, receipt.Main) ||
                    !ReferenceEquals(receipt.Main.world, receipt.MainWorld) ||
                    !ReferenceEquals(receipt.MainWorld, receipt.World) ||
                    !ReferenceEquals(receipt.Main.world_root, receipt.MainWorldRoot) ||
                    !ReferenceEquals(receipt.MainWorldRoot, receipt.WorldTransform) ||
                    !ReferenceEquals(receipt.World.gameObject, receipt.WorldObject) ||
                    !ReferenceEquals(receipt.World.transform, receipt.WorldTransform) ||
                    !ReferenceEquals(receipt.WorldTransform.gameObject, receipt.WorldObject) ||
                    receipt.WorldObject.scene.handle != receipt.WorldScene.Handle ||
                    !receipt.WorldScene.IsCurrent(receipt.WorldObject.scene) ||
                    !receipt.EventScene.IsCurrent(receipt.EventSceneValue) ||
                    !TryReadPositionSet(out isSet) || !isSet ||
                    !TryReadPosition(out position) || !SameVectorBits(position, receipt.Position))
                    return false;
                return ObserverHooksReadyNow();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void OnSceneUnloaded(Scene scene)
        {
            bool exhausted = false;
            try
            {
                lock (Gate)
                {
                    if (SceneGenerations.ContainsKey(scene.handle))
                    {
                        if (sceneEpochExhausted || nextSceneGeneration <= 0 ||
                            nextSceneGeneration == long.MaxValue)
                        {
                            LatchSceneEpochExhaustionLocked();
                            exhausted = true;
                        }
                        else
                            SceneGenerations[scene.handle] = nextSceneGeneration++;
                    }
                    if (currentReceipt != null &&
                        (currentReceipt.WorldScene.Handle == scene.handle ||
                         currentReceipt.EventScene.Handle == scene.handle))
                        currentReceipt = null;
                }
                InvalidatePendingScene(scene.handle);
                if (exhausted) RetireAfterReadinessLoss();
                else ObserverHooksReadyNow();
                ReconcileSceneGenerations();
            }
            catch (Exception)
            {
                lock (Gate) LatchSceneEpochExhaustionLocked();
                RetireAfterReadinessLoss();
                InvalidateReceiptForScene(scene.handle);
                InvalidatePendingScene(scene.handle);
                ReconcileSceneGenerations();
            }
        }

        private static void InvalidatePendingScene(int handle)
        {
            for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                 scope = scope.Previous)
            {
                if (scope.EventScene.Handle == handle)
                {
                    scope.Invalid = true;
                    if (scope.Candidate != null) scope.Candidate.Invalid = true;
                }
                else if (scope.Candidate != null &&
                    scope.Candidate.WorldScene.Handle == handle)
                    scope.Candidate.Invalid = true;
            }
            if (activeProducer != null &&
                (activeProducer.EventScene.Handle == handle ||
                 activeProducer.WorldScene.Handle == handle))
                activeProducer.Invalid = true;
        }

        private static void InvalidateForRootTransition(MainGame before, MainGame after,
            Receipt receiptAtEntry, ProducerFrame[] candidatesAtEntry)
        {
            try
            {
                Receipt receiptAtExit = CurrentReceiptSnapshot();
                if (receiptAtExit != null &&
                    (ReferenceEquals(receiptAtExit, receiptAtEntry) ||
                     !IsReceiptCurrent(receiptAtExit)))
                    InvalidateReceiptSnapshot(receiptAtExit);
                for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                     scope = scope.Previous)
                    if (scope.Candidate != null && candidatesAtEntry != null &&
                        candidatesAtEntry.Any(candidate =>
                            ReferenceEquals(candidate, scope.Candidate)) &&
                        (ReferenceEquals(scope.Candidate.Main, before) ||
                         ReferenceEquals(scope.Candidate.Main, after) ||
                         !ReferenceEquals(before, after)))
                    {
                        scope.Invalid = true;
                        scope.Candidate.Invalid = true;
                    }
                ReconcileSceneGenerations();
            }
            catch (Exception)
            {
                InvalidateReceiptSnapshot(receiptAtEntry);
                InvalidateCandidates(candidatesAtEntry);
                ReconcileSceneGenerations();
            }
        }

        private static bool TryReadPositionSet(out bool value)
        {
            value = false;
            if (PositionSetField == null || PositionSetField.FieldType != typeof(bool) ||
                !PositionSetField.IsStatic || PositionSetField.DeclaringType != typeof(World))
                return false;
            object raw = PositionSetField.GetValue(null);
            if (!(raw is bool boolean)) return false;
            value = boolean;
            return true;
        }

        private static bool TryReadPosition(out Vector3 value)
        {
            value = default(Vector3);
            if (PositionField == null || PositionField.FieldType != typeof(Vector3) ||
                !PositionField.IsStatic || PositionField.DeclaringType != typeof(World))
                return false;
            object raw = PositionField.GetValue(null);
            if (!(raw is Vector3 vector)) return false;
            value = vector;
            return true;
        }

        private static bool SameVectorBits(Vector3 left, Vector3 right)
        {
            return IsFinite(left) && IsFinite(right) &&
                   BitConverter.ToInt32(BitConverter.GetBytes(left.x), 0) ==
                       BitConverter.ToInt32(BitConverter.GetBytes(right.x), 0) &&
                   BitConverter.ToInt32(BitConverter.GetBytes(left.y), 0) ==
                       BitConverter.ToInt32(BitConverter.GetBytes(right.y), 0) &&
                   BitConverter.ToInt32(BitConverter.GetBytes(left.z), 0) ==
                       BitConverter.ToInt32(BitConverter.GetBytes(right.z), 0);
        }

        private static bool IsFinite(Vector3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void InvalidateCurrentReceipt()
        {
            lock (Gate) currentReceipt = null;
            ReconcileSceneGenerations();
        }

        private static Receipt CurrentReceiptSnapshot()
        {
            lock (Gate) return currentReceipt;
        }

        private static ProducerFrame[] CaptureActiveCandidates()
        {
            var candidates = new List<ProducerFrame>();
            for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                 scope = scope.Previous)
                AddCandidate(candidates, scope.Candidate);
            AddCandidate(candidates, activeProducer);
            return candidates.ToArray();
        }

        private static void AddCandidate(List<ProducerFrame> candidates,
            ProducerFrame candidate)
        {
            if (candidate != null && !candidates.Any(existing =>
                    ReferenceEquals(existing, candidate)))
                candidates.Add(candidate);
        }

        private static void InvalidateReceiptForFrame(ProducerFrame frame)
        {
            if (frame == null) return;
            lock (Gate)
                if (currentReceipt != null &&
                    ReferenceEquals(currentReceipt.OwnerToken, frame.Identity))
                    currentReceipt = null;
            ReconcileSceneGenerations();
        }

        private static void InvalidateReceiptSnapshot(Receipt snapshot)
        {
            if (snapshot == null) return;
            lock (Gate)
                if (ReferenceEquals(currentReceipt, snapshot)) currentReceipt = null;
            ReconcileSceneGenerations();
        }

        private static void InvalidateReceiptForScene(int handle)
        {
            lock (Gate)
                if (currentReceipt != null &&
                    (currentReceipt.WorldScene.Handle == handle ||
                     currentReceipt.EventScene.Handle == handle))
                    currentReceipt = null;
            ReconcileSceneGenerations();
        }

        private static void InvalidateCandidates(ProducerFrame[] candidates)
        {
            if (candidates == null || candidates.Length == 0) return;
            for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                 scope = scope.Previous)
                if (scope.Candidate != null && candidates.Any(candidate =>
                        ReferenceEquals(candidate, scope.Candidate)))
                {
                    scope.Invalid = true;
                    scope.Candidate.Invalid = true;
                }
            if (activeProducer != null && candidates.Any(candidate =>
                    ReferenceEquals(candidate, activeProducer)))
                activeProducer.Invalid = true;
        }

        private static void InvalidateActiveSceneCallbacks()
        {
            for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                 scope = scope.Previous)
            {
                scope.Invalid = true;
                if (scope.Candidate != null) scope.Candidate.Invalid = true;
            }
        }

        private static void ReconcileSceneGenerations()
        {
            var activeHandles = new HashSet<int>();
            Receipt receipt;
            lock (Gate) receipt = currentReceipt;
            if (receipt != null)
            {
                activeHandles.Add(receipt.EventScene.Handle);
                activeHandles.Add(receipt.WorldScene.Handle);
            }
            for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                 scope = scope.Previous)
            {
                activeHandles.Add(scope.EventScene.Handle);
                if (scope.Candidate != null)
                {
                    activeHandles.Add(scope.Candidate.EventScene.Handle);
                    activeHandles.Add(scope.Candidate.WorldScene.Handle);
                }
            }
            if (activeProducer != null)
            {
                activeHandles.Add(activeProducer.EventScene.Handle);
                activeHandles.Add(activeProducer.WorldScene.Handle);
            }
            lock (Gate)
                foreach (int handle in SceneGenerations.Keys
                             .Where(handle => !activeHandles.Contains(handle)).ToArray())
                    SceneGenerations.Remove(handle);
        }

        private static bool ObserverHooksReadyNow()
        {
            bool fieldsReady;
            lock (Gate) fieldsReady = ReadinessFieldsAreCurrentLocked();
            if (fieldsReady && NativeBootstrapOriginPatches.ValidateInstalled(out _))
                return true;

            RetireAfterReadinessLoss();
            return false;
        }

        private static bool ReadinessFieldsAreCurrentLocked()
        {
            return installedReady && sceneUnloadSubscribed && !sceneEpochExhausted;
        }

        private static void RetireAfterReadinessLoss()
        {
            lock (Gate)
            {
                installedReady = false;
                currentReceipt = null;
            }
            InvalidateActiveSceneCallbacks();
            if (activeProducer != null) activeProducer.Invalid = true;
            ReconcileSceneGenerations();
        }

        private static void LatchSceneEpochExhaustionLocked()
        {
            sceneEpochExhausted = true;
            installedReady = false;
            currentReceipt = null;
            SceneGenerations.Clear();
        }

        internal static bool EnableAfterInstalledHooks()
        {
            try
            {
                lock (Gate)
                    if (sceneEpochExhausted)
                        return false;
                if (!NativeBootstrapOriginPatches.ValidateInstalled(out _))
                {
                    RetireAfterReadinessLoss();
                    return false;
                }
                lock (Gate)
                {
                    if (sceneEpochExhausted) return false;
                    if (!sceneUnloadSubscribed)
                    {
                        SceneManager.sceneUnloaded += OnSceneUnloaded;
                        sceneUnloadSubscribed = true;
                    }
                    if (TryReadPositionSet(out bool nativePositionAlreadySet) &&
                        nativePositionAlreadySet)
                        nativeOriginWriteSeen = true;
                    installedReady = true;
                }
                if (NativeBootstrapOriginPatches.ValidateInstalled(out _)) return true;
                RetireAfterReadinessLoss();
                return false;
            }
            catch (Exception)
            {
                RetireAfterReadinessLoss();
                return false;
            }
        }

        internal static void DisableAfterFailedInstall()
        {
            try
            {
                lock (Gate)
                {
                    installedReady = false;
                    currentReceipt = null;
                    SceneGenerations.Clear();
                    if (sceneUnloadSubscribed)
                    {
                        SceneManager.sceneUnloaded -= OnSceneUnloaded;
                        sceneUnloadSubscribed = false;
                    }
                }
                for (SceneCallbackScope scope = activeSceneCallback; scope != null;
                     scope = scope.Previous)
                {
                    scope.Invalid = true;
                    if (scope.Candidate != null) scope.Candidate.Invalid = true;
                }
                ReconcileSceneGenerations();
            }
            catch (Exception)
            {
                installedReady = false;
            }
        }
    }
}
