using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Native glue for the scene teleport (decisions 86-88). Every decision is made by SceneTeleportState and
    // SceneTeleportPolicy (src/Multiplayer/Progression/SceneTeleportPolicy.cs), which the portable suites compile;
    // this partial only reads and writes game state. It is parsed, not compiled, by the suites.
    //
    // Hooks into existing code (each is one call; cited where it is made):
    //   - CutsceneSyncPatches.cs, Disable(): ResetSceneTeleport; Enable(): InstallSceneTeleportSeams and the receiver.
    //   - CutsceneSyncPatches.cs, TickRemoteCutsceneSession(): TickSceneTeleportFollowPoint.
    //   - CutsceneSyncPatches.RemotePresentation.cs, the four "session.IsParticipating = true" joins: SceneTeleportSeams.NotifyParticipantJoined.
    //   - CutsceneSyncPatches.RemotePresentation.cs, the three "session.IsParticipating = false" ends: SceneTeleportSeams.NotifySceneEnded.
    //   - CutsceneSyncPatches.RemotePresentation.cs, TryActivateSelectedRemoteCutscene: SceneTeleportSeams.AdmitsRemoteStart.
    //   - ZoneNavSync.ScenePartyInstall.cs: TeleportLockObserved = RecordSceneTeleportLock.
    //   - PresentationShadowTeleportPatches.cs: the teleport node's native call calls EmitSceneTeleport.
    public static partial class CutsceneSyncPatches
    {
        private static readonly SceneTeleportState sceneTeleport = new SceneTeleportState();

        private static readonly System.Collections.Generic.HashSet<string> unscopedRefusalsLogged =
            new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);

        // The session epoch of the bound session, from the neutral accessor (the kill accessor is not used here).
        private static bool TryGetSceneTeleportEpoch(out ulong epoch)
        {
            epoch = 0UL;
            SteamP2PManager p2p = SteamP2PManager.Instance;
            return p2p != null && p2p.TryGetSessionEpoch(out epoch) && epoch != 0UL;
        }

        private static ulong LocalSceneSteamId()
        {
            return SteamUser.GetSteamID().m_SteamID;
        }

        internal static void ResetSceneTeleport()
        {
            sceneTeleport.Close();
            unscopedRefusalsLogged.Clear();
        }

        // Installed by Enable(): the presentation code reaches the glue only through these seams (SceneTeleportSeams.cs).
        internal static void InstallSceneTeleportSeams()
        {
            SceneTeleportSeams.AdmitsRemoteStartHook = AdmitsRemoteStart;
            SceneTeleportSeams.ParticipantJoinedHook = OnParticipantJoined;
            SceneTeleportSeams.SceneEndedHook = OnSceneEnded;
        }

        /// <summary>
        /// Decision 87, for a cutscene that is not mirrored and has no scope: the runner's live position is its scope.
        /// Nobody is admitted while that position is unknown; a receiver is admitted within the activation distance.
        /// A mirrored cutscene and a scoped one keep today's path. The refusal is logged once per script.
        /// </summary>
        private static bool AdmitsRemoteStart(string scriptName, bool hasScope, bool mirrored, bool runnerKnown,
            float distanceToRunner)
        {
            StoryCatalogCutscene cutscene = null;
            bool storyCutscene = !string.IsNullOrEmpty(scriptName) &&
                StoryCatalogRuntime.TryGetCutsceneForScript(scriptName, out cutscene);
            // The prologue is exempt from the unscoped rule (catalogId set at load, StoryCatalogRuntime.cs).
            bool prologue = storyCutscene && cutscene != null &&
                cutscene.catalogId == SceneTeleportPolicy.PrologueCatalogId;
            if (SceneTeleportPolicy.AdmitsRemoteStart(
                    storyCutscene, hasScope, mirrored, runnerKnown, distanceToRunner, CUTSCENE_ACTIVATION_DISTANCE,
                    prologue))
            {
                return true;
            }

            if (unscopedRefusalsLogged.Add(scriptName ?? string.Empty))
            {
                CoopMod.Logger.LogInfo(
                    $"[SceneTeleport] Unscoped story cutscene '{scriptName}': " +
                    (runnerKnown
                        ? $"the runner is {distanceToRunner:F1} away, beyond {CUTSCENE_ACTIVATION_DISTANCE:F1}; "
                        : "the runner's live position is unknown; ") +
                    "no remote participant is admitted (decision 87).");
            }

            return false;
        }

        /// <summary>
        /// Receives one scene-teleport frame (opcode 136) from the authenticated sender (subscribed in Enable). Every
        /// machine records it and opens or moves its follow point; only a machine whose own player participates moves it.
        /// </summary>
        internal static void ReceiveSceneTeleportFrame(CSteamID sender, byte[] body)
        {
            try
            {
                SceneTeleportFrame.Frame frame;
                SceneTeleportFrame.Fault fault;
                if (!SceneTeleportFrame.TryDecode(body, out frame, out fault))
                {
                    CoopMod.Logger.LogInfo($"[SceneTeleport] Refused a frame from {sender.m_SteamID}: {fault}");
                    return;
                }

                ulong epoch;
                TryGetSceneTeleportEpoch(out epoch);
                RemoteCutsceneSession running = SelectedRemoteCutscene;
                bool sceneRunning = running != null && IsSelectedRemoteCutsceneCurrent(running);
                SceneTeleportAcceptance judged = sceneTeleport.Accept(
                    sender.m_SteamID,
                    epoch,
                    sceneRunning,
                    sceneRunning ? running.SenderID.m_SteamID : 0UL,
                    sceneRunning ? running.ScriptName : null,
                    frame);
                if (judged != SceneTeleportAcceptance.Accepted)
                {
                    CoopMod.Logger.LogInfo($"[SceneTeleport] Ignored the frame of {sender.m_SteamID}: {judged}");
                    return;
                }

                bool participant = IsScenePartyMemberOf(sender.m_SteamID);
                if (SceneTeleportPolicy.MovesLocalPlayer(judged, participant))
                {
                    sceneTeleport.MarkMovedParticipant(LocalSceneSteamId());
                    // Known behaviour: this native teleport runs MainGame.me.save.quests.CheckKeyQuests("teleport")
                    // on this machine (BaseCharacterComponent.cs:256). Any teleport a player makes on its own machine
                    // runs the same call today.
                    TeleportLocalPlayerWithFade(new Vector2(frame.DestinationX, frame.DestinationY), null);
                    CoopMod.Logger.LogInfo("[SceneTeleport] Moved this player with the scene's teleport (participant).");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SceneTeleport] The frame was not applied: {ex.Message}");
            }
        }

        // The native teleport with its fade, the same call the game's teleport node makes for a character. The
        // finished callback runs after the fade; a null callback is allowed.
        private static void TeleportLocalPlayerWithFade(Vector2 destinationGrid, Action finished)
        {
            BaseCharacterComponent character = MainGame.me?.player?.components?.character;
            if (character == null)
            {
                CoopMod.Logger.LogWarning("[SceneTeleport] The local character is missing; the teleport is not applied.");
                return;
            }

            character.TeleportWithFade(
                destinationGrid,
                delegate() { },
                delegate()
                {
                    if (finished != null) finished();
                });
        }

        /// <summary>
        /// The runner's side: called by the teleport node's native call (PresentationShadowTeleportPatches.cs) for the
        /// character it moves. Sends one frame when the runner's own player is teleported inside its open shadow.
        /// </summary>
        internal static void EmitSceneTeleport(WorldGameObject teleported, Vector3 originWorldPos, Vector2 destinationGrid)
        {
            if (presentationShadowRecord == null) return;
            try
            {
                bool online = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
                bool ownPlayer = teleported != null && ReferenceEquals(teleported, MainGame.me?.player);
                bool intro = GameLoadSync.Instance?.IsInIntroPhase == true;
                if (!SceneTeleportPolicy.EmitsTeleport(online, true, ownPlayer, intro, IsApplyingRemotePresentation) ||
                    !IsPresentationShadowEmitting())
                {
                    return;
                }

                ulong epoch;
                if (!TryGetSceneTeleportEpoch(out epoch)) return;
                byte[] body = SceneTeleportFrame.Encode(
                    epoch,
                    LocalSceneSteamId(),
                    originWorldPos.x,
                    originWorldPos.y,
                    GetLocalPlayerZoneId(),
                    presentationShadowRecord.ScriptName,
                    destinationGrid.x,
                    destinationGrid.y);
                if (body == null)
                {
                    CoopMod.Logger.LogWarning("[SceneTeleport] The teleport has no valid frame (zone or scene missing); nothing is sent.");
                    return;
                }

                SteamP2PManager.Instance?.SendSceneTeleport(body);
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("teleport", ex);
            }
        }

        /// <summary>
        /// Decision 88, the follow point. Each tick, while the scene runs and this player is not a participant: the
        /// player must be free (see IsFreeToFollowNow), inside the zone and the activation distance of the origin, and
        /// the observed join's checks must pass before anything moves. A player who is not free stays armed and is
        /// checked again on the next tick.
        /// </summary>
        internal static void TickSceneTeleportFollowPoint()
        {
            if (!sceneTeleport.IsOpen) return;
            try
            {
                WorldGameObject self = MainGame.me?.player;
                if (self == null || self.transform == null) return;
                RemoteCutsceneSession session = SelectedRemoteCutscene;
                if (session == null || session.IsParticipating || session.SenderID.m_SteamID != sceneTeleport.Runner ||
                    !IsSelectedRemoteCutsceneCurrent(session))
                {
                    return;
                }

                ulong local = LocalSceneSteamId();
                string zone = GetLocalPlayerZoneId();
                Vector3 position = self.transform.position;
                Vector3 origin = new Vector3(sceneTeleport.OriginX, sceneTeleport.OriginY, 0f);
                bool zoneMatches = string.Equals(zone, sceneTeleport.OriginZone, StringComparison.OrdinalIgnoreCase);
                bool inRange = Distance2D(position, origin) <= CUTSCENE_ACTIVATION_DISTANCE;
                if (!SceneTeleportPolicy.MayFollow(IsFreeToFollowNow(self), inRange, zoneMatches,
                        sceneTeleport.IsParticipant(local)))
                {
                    return;
                }

                // The observed join's checks run before the move: a refused check means no move.
                if (!CanJoinObservedScene(session)) return;

                ulong epoch;
                if (!TryGetSceneTeleportEpoch(out epoch)) return;
                Vector3 destination = new Vector3(sceneTeleport.DestinationX * 96f, sceneTeleport.DestinationY * 96f, 0f);
                bool atDestination = Distance2D(position, destination) < 1f;
                SceneFollowPoint.Outcome outcome = sceneTeleport.AdmitAtOrigin(local, epoch, zone, true, atDestination);
                if (outcome == SceneFollowPoint.Outcome.Refused) return;

                if (outcome == SceneFollowPoint.Outcome.Moved)
                {
                    CoopMod.Logger.LogInfo("[SceneTeleport] A free player at the follow point is teleported to the scene (decision 88).");
                    TeleportLocalPlayerWithFade(
                        new Vector2(sceneTeleport.DestinationX, sceneTeleport.DestinationY),
                        delegate() { JoinAfterSceneTeleport(session); });
                }
                else
                {
                    JoinAfterSceneTeleport(session);
                }
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("follow point", ex);
            }
        }

        // Free means: no window open (BaseGUI.all_guis_closed, which also covers the dialogue windows), not asleep
        // (GameTimeSync.IsLocalSleeping), not under script control (MovementComponent.player_controlled_by_script on the
        // character), not in a cutscene (this machine's open shadow presentation, or a selected remote cutscene) and not
        // already teleporting (WorldGameObject.dont_update, set by BaseCharacterComponent.TeleportWithFade).
        private static bool IsFreeToFollowNow(WorldGameObject self)
        {
            BaseCharacterComponent character = self.components?.character;
            return SceneTeleportPolicy.IsFreeToFollow(
                !BaseGUI.all_guis_closed,
                GameTimeSync.Instance?.IsLocalSleeping == true,
                character != null && character.player_controlled_by_script,
                presentationShadowRecord != null || SelectedRemoteCutscene != null,
                self.dont_update);
        }

        // The checks the observed join runs (TryJoinObservedRemoteCutscene is preceded by them in
        // TryActivateSelectedRemoteCutscene): the sender is a current remote player, the scene is the selected one,
        // and the actor is still admitted (RetainedCutsceneActorAdmission, as in RemotePresentation.cs).
        private static bool CanJoinObservedScene(RemoteCutsceneSession session)
        {
            return SceneTeleportPolicy.MayMoveForJoin(
                OnlineCoopManager.Instance?.IsRemotePlayer(session.SenderID) == true,
                IsSelectedRemoteCutsceneCurrent(session),
                RetainedCutsceneActorAdmission.IsCurrent(
                    session.Actor,
                    steamId => TryCaptureRemoteActor(
                            new CSteamID(steamId),
                            "scene teleport follow point",
                            out CharacterActorContext currentActor)
                        ? currentActor
                        : null));
        }

        // The existing join path, after the follow point's move. The checks run again, because the fade took time.
        private static void JoinAfterSceneTeleport(RemoteCutsceneSession session)
        {
            if (session == null || session.IsParticipating) return;
            if (!CanJoinObservedScene(session))
            {
                WarnJoinFailedOnce();
                return;
            }

            if (TryJoinObservedRemoteCutscene(
                    session,
                    "scene teleport follow point",
                    false,
                    CreateRemoteCutscenePresentationHooks()))
            {
                OnParticipantJoined(session.SenderID.m_SteamID);
                return;
            }

            WarnJoinFailedOnce();
        }

        private static void WarnJoinFailedOnce()
        {
            if (sceneTeleport.TakeJoinWarning())
            {
                CoopMod.Logger.LogWarning(
                    "[SceneTeleport] The join after the follow-point teleport failed; the player stays moved and is not joined for this scene.");
            }
        }

        /// <summary>
        /// A player who has just become a participant of a running scene takes the runner's current teleport lock
        /// (decision 86). After a runner's teleport it is also recorded as moved, so the follow point never moves it again.
        /// </summary>
        private static void OnParticipantJoined(ulong runner)
        {
            RemoteCutsceneSession session = SelectedRemoteCutscene;
            if (session == null || !session.IsParticipating || session.SenderID.m_SteamID != runner) return;
            try
            {
                if (sceneTeleport.IsOpen && sceneTeleport.Runner == runner)
                    sceneTeleport.MarkMovedParticipant(LocalSceneSteamId());

                SceneTeleportState.RunnerLock recorded;
                bool known = sceneTeleport.TryGetLock(runner, out recorded);
                if (!SceneTeleportPolicy.TakesLockOnJoin(true, known)) return;
                ZoneNavSync.Instance?.ApplyRecordedSceneLock(runner, recorded.Locked, recorded.Param);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SceneTeleport] The lock on joining was not applied: {ex.Message}");
            }
        }

        /// <summary>The end of a remote scene: when its runner's session ends, the follow point and the locks close.</summary>
        private static void OnSceneEnded(ulong runner)
        {
            // Decisions 89-92: the runner's approved scene ends here too, so its approvals close (SceneStartSend).
            Multiplayer.SceneStartSend.OnRemoteSceneEnded(runner);
            if (!sceneTeleport.IsOpen || sceneTeleport.Runner != runner) return;
            sceneTeleport.Close();
            CoopMod.Logger.LogInfo("[SceneTeleport] The scene ended; its follow point and locks are closed.");
        }

        /// <summary>The runner's teleport lock as ZoneNavSync heard it (decision 86), kept per runner for the join.</summary>
        internal static void RecordSceneTeleportLock(ulong runner, bool locked, int param)
        {
            sceneTeleport.RecordLock(runner, locked, param);
        }
    }
}
