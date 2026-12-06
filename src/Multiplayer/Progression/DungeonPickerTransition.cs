using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // One local transition owns this machine's placement, not a party-wide floor
    // or entry permission. A picker owns UI; a scripted entry leaves UI to its graph.
    internal static partial class DungeonPickerTransition
    {
        private static readonly FieldInfo PlayingTransition = typeof(CameraTools).GetField(
            "_playing_transition", BindingFlags.Static | BindingFlags.NonPublic);
        private static Entry active;
        private static int threadId;
        private static int dispatchDepth;

        internal static bool Run(DungeonLevelGUIItem item)
        {
            if (dispatchDepth != 0) return false; // Never replace an in-flight admission/callback.
            if (active == null && OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if (expected != 0 && expected != thread) return false;
            dispatchDepth++;
            try
            {
                if (active != null)
                {
                    if (active.RetainsAdmission()) return false; // Only one local transition at a time.
                    active = null; // Old callbacks cannot acquire this new invocation's UI.
                }
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
                if (item == null || PlayingTransition?.FieldType != typeof(bool) ||
                    (bool)PlayingTransition.GetValue(null) || SyncBehaviour.GlobalRemoteApplyActive) return false;
                // A guest asks the host first. The floor is entered only when the host approves
                // this request, through RunApproved. Closing the window destroys item, so only the level is kept.
                if (OnlineCoopManager.Instance.IsHost != true)
                {
                    DungeonEntryRelay.TryRequest(item.dungeon_level);
                    return false;
                }
                StartEntry(item.dungeon_level);
                return false;
            }
            finally { dispatchDepth--; }
        }

        // The host approved this guest's own request. Starts the same ordinary entry the picker
        // starts. Returns false when the entry did not start, so the caller can tell the host.
        internal static bool RunApproved(int level)
        {
            if (dispatchDepth != 0) return false;
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return false;
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if (expected != 0 && expected != thread) return false;
            dispatchDepth++;
            try
            {
                if (active != null)
                {
                    if (active.RetainsAdmission()) return false;
                    active = null;
                }
                return StartEntry(level);
            }
            finally { dispatchDepth--; }
        }

        private static bool StartEntry(int level)
        {
            // RunApproved is transport driven and may arrive while the native
            // one-shot dungeon root getter is still unsafe to query.
            if (!MainGame.game_started || MainGame.me == null ||
                PlayingTransition?.FieldType != typeof(bool) || (bool)PlayingTransition.GetValue(null) ||
                SyncBehaviour.GlobalRemoteApplyActive) return false;
            var entry = new Entry(level);
            if (!entry.TryAdmit() || (bool)PlayingTransition.GetValue(null)) return false;
            active = entry;
            entry.RunStep(entry.Start);
            return true;
        }

        internal static void ObserveControlWrite(BaseCharacterComponent character)
        {
            var entry = active;
            if (entry == null || !ReferenceEquals(entry.Character, character)) return;
            if (entry.controlPermit) entry.controlPermit = false;
            else entry.controlLost = true; // Same-value writes still belong to another caller.
        }

        internal static void ObserveFade()
        {
            var entry = active;
            if (entry == null) return;
            if (entry.fadePermit) entry.fadePermit = false;
            // Vanilla does not acquire the camera when a transition is already
            // playing; it only invokes that caller's completion synchronously.
            else if (!(bool)PlayingTransition.GetValue(null)) entry.cameraLost = true;
        }

        internal static void ObserveDontUpdateWrite(WorldGameObject player)
        {
            var entry = active;
            if (entry?.exit == null || !ReferenceEquals(entry.Player, player)) return;
            if (entry.dontUpdatePermit) entry.dontUpdatePermit = false;
            else entry.dontUpdateLost = true;
        }

        private sealed class ExpiredTransition : InvalidOperationException { }

        private sealed partial class Entry
        {
            internal int Level;
            internal readonly MainGame Game = MainGame.me;
            internal readonly WorldGameObject Player;
            internal readonly TextureDrawer Floor;
            internal readonly BaseCharacterComponent Character;
            internal readonly bool InitiallyLoaded;
            private readonly DungeonScriptedEntrySource scripted;
            private readonly DungeonLoadSource loadSource;
            private readonly DungeonNextFloorSource next;
            internal readonly DungeonExitSource exit;
            private readonly GameSave save;
            private readonly object map, registry, objects, playerData, components, worldToken;
            private readonly Transform worldRoot, playerTransform, floorTransform;
            private readonly GUIElements gui;
            private readonly DungeonWindowGUI window;
            private readonly UnityEngine.Object camera, fadeFx;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private readonly bool originalControl;
            private readonly int thread = Thread.CurrentThread.ManagedThreadId;
            private CharacterActorContext actor;
            private ActorOperationSessionBinding session;
            private object floorToken, savedFloor, dungeon;
            private DungeonPreset preset;
            private GameObject entranceObject;
            private Transform entranceTransform;
            private bool loaded, nextPresentationBound, nextPresentation, nextHandoff;
            private int floorLevel;
            private ulong admittedSteamId;
            internal bool controlPermit, fadePermit, controlLost, cameraLost;
            private bool locked, hidden, faded, ending, finished, authorityLost;

            internal Entry(int level, DungeonScriptedEntrySource scripted = null, DungeonNextFloorSource next = null,
                DungeonExitSource exit = null, DungeonLoadSource loadSource = null)
            {
                Level = level; this.scripted = scripted; this.next = next; this.exit = exit;
                this.loadSource = loadSource;
                save = Game?.save; map = save?.map; registry = save?.dungeons;
                worldRoot = Game?.world_root; objects = WorldMap.objs;
                worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
                Player = Game?.player; playerData = Player?.data; components = Player?.components;
                playerTransform = Player == null ? null : Player.transform;
                Character = Player?.components?.character;
                originalControl = Character != null && Character.control_enabled;
                Floor = Game?.dungeon_root;
                floorTransform = Floor == null ? null : Floor.transform;
                InitiallyLoaded = Floor != null && Floor.dungeon_is_loaded_now;
                gui = GUIElements.me; window = gui == null ? null : gui.dungeon_window;
                camera = CameraTools.pro_cam; fadeFx = CameraTools.transitions_fx;
                RebindFloor();
                if (exit != null) CaptureExitServices();
            }

            internal bool TryAdmit()
            {
                SteamIdCharacterHandle handle;
                CharacterHandleFailure failure;
                if (!CharacterActorScope.TryGetCurrent(out handle, out failure))
                {
                    if (failure != CharacterHandleFailure.MissingActorContext ||
                        !SteamIdCharacterResolver.TryResolveLocal(out handle, out failure)) return false;
                }
                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var player, out failure) ||
                    !ReferenceEquals(player, Player) ||
                    !SteamIdCharacterResolver.TryCaptureActorContext(handle, out actor, out failure) ||
                    transport == null || !transport.TryGetStateReceiverSession(out session) ||
                    session == null || session.LocalActorSteamId != handle.SteamId) return false;
                admittedSteamId = handle.SteamId; // Local leaver for the occupancy unload gate.
                if (!IdentityCurrent() || registry == null || !ReferenceEquals(save.dungeons, registry) ||
                    Floor == null || !ReferenceEquals(Game.dungeon_root, Floor)) return false;
                if (exit != null) return exit.IsCurrent() && ReferenceEquals(exit.OwnerFloor, Floor) && Player.is_player;
                if (next != null) return next.IsCurrent() && ReferenceEquals(next.OwnerFloor, Floor);
                if (camera == null || !ReferenceEquals(CameraTools.pro_cam, camera)) return false;
                if (loadSource != null) return LoadSourceCurrent();
                return scripted != null ? scripted.IsCurrent() : fadeFx != null &&
                    ReferenceEquals(CameraTools.transitions_fx, fadeFx) &&
                    window != null && ReferenceEquals(gui.dungeon_window, window);
            }

            internal bool RetainsAdmission() => IdentityCurrent() &&
                // After next-door Yes the caller owns controls/UI again. A new
                // invocation must reach its own refusal/No cleanup while our
                // native UnFade finishes, not silently swallow its control lock.
                !(next != null && nextHandoff && ending) && (scripted == null || scripted.IsCurrent()) &&
                (loadSource == null || loadSource.IsCurrent());

            internal bool IdentityCurrent()
            {
                return !finished && !authorityLost && thread == Thread.CurrentThread.ManagedThreadId && !SyncBehaviour.GlobalRemoteApplyActive &&
                    actor != null && actor.TryResume(out var handle, out _) && session != null &&
                    handle.SteamId == session.LocalActorSteamId && online != null && online.IsOnlineCoopEnabled &&
                    online.IsHost == host && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                    transport.IsStateReceiverSessionBound(session) && Game != null && MainGame.game_started &&
                    ReferenceEquals(MainGame.me, Game) && save != null && ReferenceEquals(Game.save, save) &&
                    map != null && ReferenceEquals(save.map, map) && worldRoot != null &&
                    ReferenceEquals(Game.world_root, worldRoot) && objects != null && ReferenceEquals(WorldMap.objs, objects) &&
                    ReferenceEquals(worldToken, DungeonFloorCallbacks.GetWorldLifetimeToken()) && Player != null &&
                    ReferenceEquals(Game.player, Player) && playerData != null && ReferenceEquals(Player.data, playerData) &&
                    components != null && ReferenceEquals(Player.components, components) && Character != null &&
                    ReferenceEquals(Player.components.character, Character) && ReferenceEquals(Game.player_char, Character) &&
                    playerTransform != null && ReferenceEquals(Player.transform, playerTransform) &&
                    (scripted != null || loadSource != null || next != null || exit != null ||
                        (gui != null && ReferenceEquals(GUIElements.me, gui)));
            }

            private void RequireWorld()
            {
                if (!ReferenceEquals(active, this) || ending || !IdentityCurrent() ||
                    (loadSource == null && (controlLost || cameraLost)) ||
                    !ReferenceEquals(save.dungeons, registry) || Floor == null || floorTransform == null ||
                    !ReferenceEquals(Floor.transform, floorTransform) || !ReferenceEquals(Game.dungeon_root, Floor))
                    throw new ExpiredTransition();
                if (exit != null) RequireExitWorld();
                else if (loadSource != null)
                {
                    if (camera == null || !ReferenceEquals(CameraTools.pro_cam, camera) || !LoadSourceCurrent())
                        throw new ExpiredTransition();
                }
                else if (next != null)
                {
                    if (!nextHandoff && (!next.IsCurrent() || !ReferenceEquals(next.OwnerFloor, Floor)))
                        throw new ExpiredTransition();
                    if (nextPresentationBound && (gui == null || !ReferenceEquals(GUIElements.me, gui) ||
                        !ReferenceEquals(CameraTools.pro_cam, camera) || !ReferenceEquals(CameraTools.transitions_fx, fadeFx)))
                        throw new ExpiredTransition();
                    if (nextPresentation && (camera == null || fadeFx == null))
                        throw new ExpiredTransition();
                }
                else if (camera == null || !ReferenceEquals(CameraTools.pro_cam, camera) ||
                    (scripted == null ? fadeFx == null || !ReferenceEquals(CameraTools.transitions_fx, fadeFx)
                        : !scripted.IsCurrent())) throw new ExpiredTransition();
            }

            private void RequireCurrent()
            {
                RequireWorld();
                RequireFloorIdentity();
                if (loadSource == null) return;
                // Ordinary Load can run the whole entry synchronously. Unlike
                // delayed callers it cannot rely on the next timer to notice
                // account/lobby/owner changes made by a value/effect callback.
                // Check even floor generation before and after querying Steam;
                // the query itself must not select a replacement native context.
                if (!RefreshAuthority()) throw new ExpiredTransition();
                RequireWorld();
                RequireFloorIdentity();
            }

            private void RequireFloorIdentity()
            {
                if (!DungeonFloorCallbacks.IsFloorLifetimeCurrent(Floor, floorToken) ||
                    Floor.dungeon_is_loaded_now != loaded || !ReferenceEquals(Floor.cur_dungeon_preset, preset) ||
                    (!ReferenceEquals(preset, null) && (preset == null || preset.dungeon_level != floorLevel)) ||
                    !ReferenceEquals(Floor.cur_saved_dungeon, savedFloor) || !ReferenceEquals(Floor.cur_dungeon, dungeon) ||
                    !ReferenceEquals(Floor.enter_to_dunge, entranceObject) ||
                    (!ReferenceEquals(entranceObject, null) && (entranceObject == null || entranceTransform == null ||
                        !ReferenceEquals(entranceObject.transform, entranceTransform))))
                    throw new ExpiredTransition();
            }

            private void RebindFloor()
            {
                if (Floor == null) return;
                floorToken = DungeonFloorCallbacks.GetFloorLifetimeToken(Floor);
                loaded = Floor.dungeon_is_loaded_now; preset = Floor.cur_dungeon_preset;
                floorLevel = preset == null ? 0 : preset.dungeon_level;
                savedFloor = Floor.cur_saved_dungeon; dungeon = Floor.cur_dungeon;
                entranceObject = Floor.enter_to_dunge;
                entranceTransform = entranceObject == null ? null : entranceObject.transform;
            }

            internal void Start()
            {
                Debug.Log("Enter to dungeon #" + Level.ToString()); RequireCurrent();
                hidden = true;
                GUIElements.ChangeBubblesVisibility(false); RequireCurrent();
                locked = true;
                SetControl(false); RequireCurrent();
                if (Character.control_enabled) throw new ExpiredTransition();
                if (window == null || !ReferenceEquals(gui.dungeon_window, window)) throw new ExpiredTransition();
                window.OnClosePressed(); RequireCurrent();
                BeginFade();
            }

            private void BeginFade()
            {
                faded = true;
                bool called = false;
                fadePermit = true;
                try
                {
                    CameraTools.Fade(() =>
                    {
                        if (called) return;
                        called = true;
                        RunStep(exit == null ? (Action)Teleport : ExitTeleport);
                    }, exit == null ? (float?)0.5f : null, null);
                }
                finally { fadePermit = false; }
                if (!called && !(bool)PlayingTransition.GetValue(null))
                {
                    faded = false; // Native call was refused without a callback.
                    if (exit != null) { RefuseExitPresentation(); return; }
                    if (next != null) { RefuseNextPresentation(); return; }
                    throw new ExpiredTransition();
                }
                // If a real fade started, its guarded completion owns cleanup.
                // UnFade while it is still playing would invoke completion
                // synchronously without removing the eventual black screen.
            }

            internal void RunStep(Action action)
            {
                if (ending || finished || !ReferenceEquals(active, this)) return;
                dispatchDepth++;
                try
                {
                    if (loadSource != null)
                    {
                        RequireWorld();
                        RequireFloorIdentity();
                    }
                    if (!RefreshAuthority()) { Cancel(); return; }
                    if (!actor.TryEnter(out var scope, out _)) { Cancel(); return; }
                    using (scope) { RequireCurrent(); action(); }
                }
                catch (ExpiredTransition) { Cancel(); }
                catch (DungeonScriptedEntrySource.ExpiredSourceException) { Cancel(); }
                catch (DungeonNextFloorSource.ExpiredSourceException) { Cancel(); }
                catch (DungeonExitSource.ExpiredSourceException) { Cancel(); }
                catch (DungeonLoadSource.ExpiredSourceException) { Cancel(); }
                catch { try { Cancel(); } catch { } throw; }
                finally { dispatchDepth--; }
            }

            private GJTimer.VoidDelegate Once(Action action)
            {
                bool called = false;
                return () => { if (called) return; called = true; RunStep(action); };
            }

            private void SetControl(bool value)
            {
                controlPermit = true;
                try { Character.control_enabled = value; }
                finally { controlPermit = false; }
            }

            private void Complete()
            {
                if (loadSource != null)
                {
                    RequireCurrent();
                    finished = true;
                    active = null;
                    loadSource.Continue();
                    return;
                }
                if (next != null)
                {
                    RequireCurrent();
                    // The caller belongs to the old door, which native teardown
                    // destroys at frame end. Deliver its cleanup after placement
                    // while still alive; only actor/world-owned presentation
                    // remains after the graph's intentional EndScript/Pause.
                    nextHandoff = true;
                    next.Continue(true);
                    Cancel();
                    return;
                }
                if (scripted == null) { Cancel(); return; }
                RequireCurrent();
                // Placement is finished before the graph can begin its next
                // wait/fade. It owns those effects, so retire our observers first.
                finished = true;
                active = null;
                scripted.Continue();
            }

            private bool RefreshAuthority()
            {
                // Freeze native/actor identity before callback-capable Steam
                // admission. A callback cannot select a different world for us.
                if (!IdentityCurrent()) return false;
                if (!transport.TryGetStateReceiverSession(out var current) || !ReferenceEquals(current, session))
                {
                    authorityLost = true;
                    return false;
                }
                return IdentityCurrent();
            }

            private void Cancel()
            {
                if (ending || finished || !ReferenceEquals(active, this)) return;
                ending = true;
                if (scripted != null || loadSource != null)
                {
                    // We never acquired cinematic control, bubbles or a fade.
                    // An expired graph must not run Out or release another owner.
                    finished = true;
                    active = null;
                    return;
                }
                try
                {
                    if (RefreshAuthority() && faded && !cameraLost && camera != null && fadeFx != null &&
                        ReferenceEquals(CameraTools.pro_cam, camera) && ReferenceEquals(CameraTools.transitions_fx, fadeFx))
                    {
                        bool called = false;
                        fadePermit = true;
                        try
                        {
                            CameraTools.UnFade(() =>
                            {
                                if (called) return;
                                called = true;
                                Restore();
                            }, exit == null ? (float?)0.5f : null, null);
                        }
                        catch { try { Restore(); } catch { } throw; }
                        finally { fadePermit = false; }
                        if (!called && !(bool)PlayingTransition.GetValue(null)) Restore();
                    }
                    else Restore();
                }
                catch
                {
                    // An exception in cleanup must not leave a permanent busy
                    // token, or replace the original native failure in RunStep.
                    finished = true;
                    if (ReferenceEquals(active, this)) active = null;
                    throw;
                }
            }

            private void Restore()
            {
                if (finished || !ReferenceEquals(active, this)) return;
                dispatchDepth++;
                try
                {
                    if (!RefreshAuthority() || !actor.TryEnter(out var scope, out _)) return;
                    using (scope)
                    {
                        if (exit != null) { RestoreExit(); return; }
                        if (locked && !controlLost)
                        {
                            SetControl(originalControl);
                            if (!IdentityCurrent() || controlLost || Character.control_enabled != originalControl) return;
                        }
                        if (hidden && !controlLost && !cameraLost && IdentityCurrent() && camera != null && fadeFx != null &&
                            gui != null && ReferenceEquals(GUIElements.me, gui) &&
                            ReferenceEquals(CameraTools.pro_cam, camera) && ReferenceEquals(CameraTools.transitions_fx, fadeFx))
                            GUIElements.ChangeBubblesVisibility(Character.control_enabled && BaseGUI.all_guis_closed);
                    }
                }
                finally
                {
                    finished = true;
                    if (ReferenceEquals(active, this)) active = null;
                    dispatchDepth--;
                }
            }
        }
    }
}
