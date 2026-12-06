using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Local death compatibility, not host combat authority or a durable death
    // receipt. The native caller supplies the actual victim before losing it
    // through MainGame.OnPlayerDied's parameterless singleton API.
    internal static partial class PlayerDeathTransition
    {
        private static readonly FieldInfo DialogButtons = typeof(DialogGUI).GetField(
            "_dialog_buttons", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo PlayingTransition = typeof(CameraTools).GetField(
            "_playing_transition", BindingFlags.Static | BindingFlags.NonPublic);
        // A death that started and then lost its owner (a foreign control, fade or dialog write, an exception, a replaced
        // callback) with the same player, save, world and session still live. The watchdog finishes it once, after the
        // same 45-second bound it uses for stuck control; see TickInterrupted. Never persisted: a restart is another path.
        private const float InterruptedBoundSeconds = 45f;
        private static Entry active;
        private static Entry interrupted;
        private static Entry playerEnableOwner;
        private static int threadId, dispatchDepth;

        internal static void Dispatch(MainGame game, WorldGameObject victim)
        {
            if (dispatchDepth != 0 && (active == null || !active.IsImmediateSuccessorDeath(game, victim))) return;
            if (active == null && OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
            {
                game.OnPlayerDied();
                return;
            }
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if (expected != 0 && expected != thread) return;
            dispatchDepth++;
            try
            {
                if (active != null)
                {
                    if (active.Current()) return;
                    // No longer current: a death that had started stays recorded as interrupted until a new one is
                    // admitted below, which supersedes it.
                    active.Retire();
                }
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                {
                    game.OnPlayerDied();
                    return;
                }
                if (SyncBehaviour.GlobalRemoteApplyActive || PlayingTransition?.FieldType != typeof(bool) ||
                    game == null || victim == null ||
                    !victim.is_player || !ReferenceEquals(game, MainGame.me) ||
                    !ReferenceEquals(game.player, victim)) return;
                // A second death notice for the character an interrupted death still holds (same context, still dead) is a
                // duplicate: admitting it would charge the penalty and send a receipt again. The watchdog finishes the
                // first death. Once that context no longer holds, a new death supersedes it below.
                Entry holding = interrupted;
                if (holding != null && holding.ResumeCurrent())
                {
                    Debug.LogWarning("[PlayerDeath] A second death notice for a character an interrupted death still holds is ignored.");
                    return;
                }
                var entry = new Entry(game, victim);
                if (!entry.TryAdmit()) return;
                active = entry;
                interrupted = null;
                entry.RunStep(entry.Start);
            }
            finally { dispatchDepth--; }
        }

        // Read-only, no per-frame Steam calls. A replaced world/actor/UI or
        // control takeover immediately stops exempting the generic watchdog.
        internal static bool IsLocalDeathPending => active != null && active.Current() &&
            active.controlAcquired && !active.expectedControl && active.expectedDead &&
            (active.waitingForFloor || active.phase != Phase.Dialog || (active.buttonsBound && active.dialog.is_shown));

        // True while a started death has lost its owner and waits to be finished or forgotten. Read-only and cheap: the
        // watchdog asks it on every tick.
        internal static bool HasInterruptedDeath => interrupted != null || (active != null && active.LostOwner);

        // Called by the ordinary dungeon update after it has processed the current occupancy frame. A live retained
        // entry resumes only on this game tick and only while its original session, world, actor and floor still match.
        internal static void TickFloorWait()
        {
            if (dispatchDepth != 0) return;
            active?.TickFloorWait();
        }

        // The stuck-control watchdog calls this, after its own exemptions (a live death dialog, the joiner hold, a live
        // cutscene or dialogue) and before its control check. A death that lost its owner, with the same player, actor,
        // save, world and session, is finished once after the bound: health only if still at or below zero, the death
        // counted once, its quest keys fired once, control back, the orphaned dialog closed. The penalty is never charged
        // again. A replaced world, session, player or actor finishes nothing and the entry is forgotten.
        internal static void TickInterrupted(float now)
        {
            if (dispatchDepth != 0) return;
            Entry entry = active;
            if (entry != null)
            {
                // A live death keeps its own lease and finishes itself.
                if (!entry.LostOwner) return;
                entry.Retire();
            }
            entry = interrupted;
            if (entry == null) return;
            entry.TryFinishInterrupted(now);
        }

        internal static void ClearInterrupted()
        {
            if (dispatchDepth == 0) interrupted = null;
        }

        internal static void ObserveControlWrite(BaseCharacterComponent character)
        {
            Entry entry = active;
            if (entry == null || !ReferenceEquals(entry.character, character)) return;
            if (entry.controlPermit) entry.controlPermit = false;
            else entry.ownershipLost = true;
        }

        internal static void ObserveFade()
        {
            Entry entry = active;
            if (entry == null)
            {
                // A retired death still waiting to be finished must not clear a screen another owner faded.
                Entry waiting = interrupted;
                if (waiting != null && !waiting.fadePermit && !(bool)PlayingTransition.GetValue(null)) waiting.fadeForeign = true;
                return;
            }
            if (entry.fadePermit) entry.fadePermit = false;
            // A busy native request invokes its callback but acquires no fade.
            // Its callback's actual control/dialog/world writes remain guarded.
            else if (!(bool)PlayingTransition.GetValue(null)) { entry.ownershipLost = true; entry.fadeForeign = true; }
        }

        internal static void ObservePlayerEnableCall()
        {
            Entry entry = playerEnableOwner;
            if (entry == null || !entry.playerEnableActive) return;
            if (entry.playerEnablePermit) entry.playerEnablePermit = false;
            else entry.ownershipLost = true;
        }

        // Inserted around native GS effect calls, not a replacement for GS or
        // its existing Harmony hooks. Only this death's scoped call is guarded.
        internal static void ValidatePlayerEnableStep()
        {
            // Keep the lexical GS owner even if a reentrant callback retires
            // active. The remainder of that old native call must still stop.
            Entry entry = playerEnableOwner;
            if (entry == null || !entry.playerEnableActive) return;
            if (entry.playerEnablePermit) throw new Expired();
            entry.RequireCurrent();
        }

        private enum Phase { Starting, WaitingForFloor, Dialog, DialogClosing, Fade, Delay, UnFade, Finished }
        private sealed class Expired : InvalidOperationException { }

        private sealed partial class Entry
        {
            private readonly MainGame game;
            private readonly WorldGameObject player;
            internal readonly BaseCharacterComponent character;
            private readonly GameSave save;
            private readonly object map, quests, registry, playerData, components, objects, worldToken;
            private readonly Transform playerTransform, worldRoot, floorTransform;
            private readonly TextureDrawer floor;
            private readonly GUIElements gui;
            internal readonly DialogGUI dialog;
            internal readonly DialogButtonsGUI buttons;
            private readonly UnityEngine.Object camera, fadeFx;
            private readonly EnvironmentEngine environment;
            private readonly object environmentData;
            private readonly SmartAudioEngine music;
            private readonly OnlineCoopManager online = OnlineCoopManager.Instance;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly int thread = Thread.CurrentThread.ManagedThreadId;
            private readonly bool host = OnlineCoopManager.Instance?.IsHost == true;
            private CharacterActorContext actor;
            private ActorOperationSessionBinding session;
            private object floorToken, savedFloor, dungeon;
            private DungeonPreset preset;
            private int floorLevel, deathFloorLevel;
            private ulong admittedSteamId, deathSnapshotRevision;
            private GameObject entrance, target;
            private Transform entranceTransform, targetTransform, targetParent;
            private Vector3 destination;
            private bool loaded, deathHadLoadedFloor, releasedFloor, targetBound, deathStarted, finished;
            private bool deathLeaveAttempted, floorSaveAttempted, floorSaveSucceeded, floorSaveLogged;
            private bool penaltyApplied, deathTextRead, deathCounterRead, receiptSubmitted;
            private bool lossTextRead, penaltyMessageBuilt;
            private readonly int[] penaltyAmounts = new int[3];
            private readonly bool[] penaltyAmountRead = new bool[3];
            private readonly bool[] penaltyDebited = new bool[3];
            private int deathCounter;
            private string localizedLosses;
            private string penaltyLosses;
            internal bool waitingForFloor;
            private FloorWaitContinuation floorWaitContinuation;
            internal bool expectedDead, expectedControl, controlAcquired, controlPermit, fadePermit, ownershipLost;
            internal bool playerEnableActive, playerEnablePermit;
            internal Phase phase;
            private enum FloorWaitContinuation { None, ContinueStart, Respawn, FinishRespawn }
            // The interrupted-death bookkeeping. Each flag is set immediately before the step it names runs, so a finish
            // never repeats a step that may already have run (at most once, never twice).
            internal bool startDone, completed, resumed, resumeAttempted, dialogForeign, fadeForeign;
            internal float interruptedAt;
            private bool healthRestored, deathCounted, deadKeyFired, deadKeyNumberedFired, cameraMoved, cameraFollowing;
            private bool deathCleared, controlRestored, respawnKeyFired, respawnKeyNumberedFired;
            private bool fadeBegun, fadeDone, unfadeBegun;

            internal Entry(MainGame game, WorldGameObject player)
            {
                this.game = game; this.player = player;
                save = game.save; map = save?.map; quests = save?.quests; registry = save?.dungeons;
                playerData = player.data; components = player.components; character = player.components?.character;
                playerTransform = player.transform; worldRoot = game.world_root; objects = WorldMap.objs;
                worldToken = DungeonFloorCallbacks.GetWorldLifetimeToken();
                floor = game.dungeon_root; floorTransform = floor == null ? null : floor.transform;
                gui = GUIElements.me; dialog = gui == null ? null : gui.dialog;
                buttons = dialog == null ? null : DialogButtons?.GetValue(dialog) as DialogButtonsGUI;
                camera = CameraTools.pro_cam; fadeFx = CameraTools.transitions_fx;
                environment = EnvironmentEngine.me; environmentData = environment == null ? null : environment.data;
                music = SmartAudioEngine.me;
                RebindFloor();
                deathHadLoadedFloor = loaded;
                deathFloorLevel = floorLevel;
            }

            internal bool TryAdmit()
            {
                SteamIdCharacterHandle handle;
                CharacterHandleFailure failure;
                if (!CharacterActorScope.TryGetCurrent(out handle, out failure) &&
                    (failure != CharacterHandleFailure.MissingActorContext ||
                     !SteamIdCharacterResolver.TryResolveLocal(out handle, out failure))) return false;
                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var local, out failure) ||
                    !ReferenceEquals(local, player) ||
                    !SteamIdCharacterResolver.TryCaptureActorContext(handle, out actor, out failure) ||
                    transport == null || !transport.TryGetStateReceiverSession(out session) ||
                    session == null || session.LocalActorSteamId != handle.SteamId || !IdentityCurrent() ||
                    !FloorCurrent()) return false;
                admittedSteamId = handle.SteamId; // Local leaver for the occupancy unload gate.
                deathHadLoadedFloor = loaded;
                deathFloorLevel = floorLevel;
                deathSnapshotRevision = host ? 0UL :
                    DungeonOccupancyLedger.Shared.CurrentHostOccupancyRevision(session.HostSteamId, session.Epoch);
                // The dying-animation path already set is_dead=true. Positive
                // HP, however, means this is no longer a zero-HP death admission.
                float hp = player.hp;
                return Finite(hp) && hp <= 0f && IdentityCurrent() && FloorCurrent();
            }

            // A death that got as far as its dialog and whose owner is gone: a foreign control, fade or dialog write.
            internal bool LostOwner => startDone && !finished && ownershipLost;

            // resume: the finish of an interrupted death proves the same context except that the owner is lost, the entry
            // is retired and another owner may have changed control; the character must still be dead as it was left.
            private bool IdentityCurrent(bool resume = false)
            {
                return (resume || (!finished && !ownershipLost)) && thread == Thread.CurrentThread.ManagedThreadId &&
                    !SyncBehaviour.GlobalRemoteApplyActive && actor != null && actor.TryResume(out var handle, out _) &&
                    session != null && handle.SteamId == session.LocalActorSteamId && online != null &&
                    online.IsOnlineCoopEnabled && online.IsHost == host && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                    transport.IsStateReceiverSessionBound(session) && game != null && MainGame.game_started &&
                    ReferenceEquals(MainGame.me, game) && save != null && ReferenceEquals(game.save, save) &&
                    map != null && ReferenceEquals(save.map, map) && quests != null && ReferenceEquals(save.quests, quests) &&
                    (!loaded || releasedFloor || (registry != null && ReferenceEquals(save.dungeons, registry))) &&
                    worldRoot != null && ReferenceEquals(game.world_root, worldRoot) && objects != null &&
                    ReferenceEquals(WorldMap.objs, objects) &&
                    ReferenceEquals(DungeonFloorCallbacks.GetWorldLifetimeToken(), worldToken) && player != null &&
                    player.is_player && ReferenceEquals(game.player, player) && playerData != null &&
                    ReferenceEquals(player.data, playerData) && components != null && ReferenceEquals(player.components, components) &&
                    character != null && ReferenceEquals(player.components.character, character) &&
                    ReferenceEquals(game.player_char, character) && playerTransform != null &&
                    ReferenceEquals(player.transform, playerTransform) &&
                    (!deathStarted || player.is_dead == expectedDead) &&
                    (resume || !controlAcquired || playerEnableActive || character.control_enabled == expectedControl) &&
                    floor != null && floorTransform != null && ReferenceEquals(game.dungeon_root, floor) &&
                    ReferenceEquals(floor.transform, floorTransform) && gui != null && ReferenceEquals(GUIElements.me, gui) &&
                    dialog != null && ReferenceEquals(gui.dialog, dialog) && buttons != null &&
                    ReferenceEquals(DialogButtons?.GetValue(dialog), buttons) && camera != null &&
                    ReferenceEquals(CameraTools.pro_cam, camera) && ReferenceEquals(CameraTools.transitions_fx, fadeFx) &&
                    (ReferenceEquals(fadeFx, null) || fadeFx != null) && environment != null &&
                    ReferenceEquals(EnvironmentEngine.me, environment) && environmentData != null &&
                    ReferenceEquals(environment.data, environmentData) && ReferenceEquals(SmartAudioEngine.me, music) &&
                    (!targetBound || (target != null && targetTransform != null &&
                        ReferenceEquals(target.transform, targetTransform) && ReferenceEquals(targetTransform.parent, targetParent) &&
                        (ReferenceEquals(targetParent, null) || targetParent != null)));
            }

            private bool FloorCurrent() => floor != null &&
                DungeonFloorCallbacks.IsFloorLifetimeCurrent(floor, floorToken) && floor.dungeon_is_loaded_now == loaded &&
                ReferenceEquals(floor.cur_dungeon_preset, preset) &&
                (ReferenceEquals(preset, null) || (preset != null && preset.dungeon_level == floorLevel)) &&
                ReferenceEquals(floor.cur_saved_dungeon, savedFloor) && ReferenceEquals(floor.cur_dungeon, dungeon) &&
                // Native unload destroys the old entrance at frame end but
                // retains its field. Respawn uses the captured overworld point,
                // not that dead child; only the released generation is relevant.
                (!loaded || releasedFloor || (ReferenceEquals(floor.enter_to_dunge, entrance) &&
                    (ReferenceEquals(entrance, null) || (entrance != null && entranceTransform != null &&
                        ReferenceEquals(entrance.transform, entranceTransform)))));

            internal bool Current() => ReferenceEquals(active, this) && IdentityCurrent() && FloorCurrent();

            internal bool IsImmediateSuccessorDeath(MainGame candidateGame, WorldGameObject candidatePlayer) =>
                !finished && deathStarted && !expectedDead && ReferenceEquals(game, candidateGame) &&
                ReferenceEquals(player, candidatePlayer) && ReferenceEquals(candidateGame, MainGame.me) &&
                ReferenceEquals(candidateGame?.player, candidatePlayer) && candidatePlayer != null &&
                candidatePlayer.is_player && candidatePlayer.is_dead && Finite(candidatePlayer.hp) && candidatePlayer.hp <= 0f;

            private bool DeathFloorIsEmpty()
            {
                if (!deathHadLoadedFloor) return true;
                return session != null && admittedSteamId != 0UL &&
                    DungeonOccupancyLedger.Shared.IsDeathFloorEmpty(deathFloorLevel, admittedSteamId,
                        session.HostSteamId, session.Epoch, host, deathSnapshotRevision);
            }

            private bool WaitForFloor(FloorWaitContinuation continuation)
            {
                if (DeathFloorIsEmpty())
                {
                    waitingForFloor = false;
                    floorWaitContinuation = FloorWaitContinuation.None;
                    return true;
                }
                RetainForFloor(continuation);
                return false;
            }

            private void RetainForFloor(FloorWaitContinuation continuation)
            {
                waitingForFloor = true;
                floorWaitContinuation = continuation;
                phase = Phase.WaitingForFloor;
            }

            private bool RunFloorEffect(Action action, FloorWaitContinuation continuation)
            {
                RequireCurrent();
                if (!DeathFloorIsEmpty())
                {
                    RetainForFloor(continuation);
                    return false;
                }
                action();
                RequireCurrent();
                return true;
            }

            internal void TickFloorWait()
            {
                if (!waitingForFloor || thread != Thread.CurrentThread.ManagedThreadId) return;
                if (!Current()) { Retire(); return; }
                RunStep(ResumeAfterFloorWait);
            }

            private void ResumeAfterFloorWait()
            {
                if (!waitingForFloor || floorWaitContinuation == FloorWaitContinuation.None || !DeathFloorIsEmpty()) return;
                FloorWaitContinuation continuation = floorWaitContinuation;
                waitingForFloor = false;
                floorWaitContinuation = FloorWaitContinuation.None;
                if (continuation == FloorWaitContinuation.ContinueStart) ContinueAfterDeathLeave();
                else if (continuation == FloorWaitContinuation.Respawn)
                {
                    AfterFade();
                    if (resumed && !waitingForFloor && !finished)
                    {
                        RestoreFade();
                        Finish();
                    }
                }
                else if (continuation == FloorWaitContinuation.FinishRespawn) Finish();
            }

            // The same context as Current(), for an entry that is no longer the active one (see IdentityCurrent).
            internal bool ResumeCurrent() => IdentityCurrent(true) && FloorCurrent();

            internal void RequireCurrent()
            {
                // Do not query authority for an already-expired native context;
                // the query itself may run callbacks and must not rebind us.
                if (!Current()) throw new Expired();
                if (!transport.TryGetStateReceiverSession(out var fresh) || !ReferenceEquals(fresh, session) || !Current())
                    throw new Expired();
            }

            private void RebindFloor()
            {
                if (floor == null) return;
                floorToken = DungeonFloorCallbacks.GetFloorLifetimeToken(floor);
                loaded = floor.dungeon_is_loaded_now; preset = floor.cur_dungeon_preset;
                floorLevel = preset == null ? 0 : preset.dungeon_level;
                savedFloor = floor.cur_saved_dungeon; dungeon = floor.cur_dungeon;
                entrance = floor.enter_to_dunge; entranceTransform = entrance == null ? null : entrance.transform;
            }

            internal void RunStep(Action action)
            {
                if (finished || !ReferenceEquals(active, this)) return;
                dispatchDepth++;
                try
                {
                    RequireCurrent();
                    if (!actor.TryEnter(out var scope, out _)) throw new Expired();
                    using (scope) { RequireCurrent(); action(); }
                }
                catch (Expired) { Retire(); }
                catch { Retire(); throw; }
                finally { dispatchDepth--; }
            }

            private void Effect(Action action) { RequireCurrent(); action(); RequireCurrent(); }

            internal void Retire()
            {
                // No rollback or best-guess cleanup on a replaced world or a
                // newer cinematic owner's state. Original native errors escape.
                bool already = finished;
                finished = true; phase = Phase.Finished;
                if (ReferenceEquals(active, this)) active = null;
                // A death that reached its dialog and never reached its end waits for the watchdog, once. One cut off
                // earlier (placement, penalty, floor release) is not finished here: those steps are not repeatable.
                if (!already && startDone && !completed && !resumeAttempted)
                {
                    interruptedAt = Time.realtimeSinceStartup;
                    interrupted = this;
                }
            }

            private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
