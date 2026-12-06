using System;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Native glue for the scene facing lane (opcode 139). A scene turns the player that runs it with the game's
    // "Set Character Direction" node (Gerry's graph turns the player toward him when he reaches the cemetery, for
    // one). Only the runner's machine runs that node, so a participant kept facing wherever it stood. The runner
    // reports each such turn of its own player; a participant turns its own player the same way, toward the same
    // world point from where it stands when the node named something to face.
    //
    // Hooks into existing code (each is one call):
    //   - NpcVisualSync.cs, CutsceneFlowActorRegistration.RegisterResolvedActor: NoteFlowNodeActor.
    //   - CutsceneSyncPatches.cs, Enable()/Disable(): the receiver, and ResetSceneFacing.
    public static partial class CutsceneSyncPatches
    {
        // The frame in which a "Set Character Direction" node resolved this machine's own player as the character
        // it turns. The node turns it right after, in the same call, so the next turn of the player in that frame
        // is the scene's.
        private static int scriptedPlayerTurnFrame = -1;
        private static int sceneFacingSends;
        private const int MaxSceneFacingSendLogs = 32;

        internal static void ResetSceneFacing()
        {
            scriptedPlayerTurnFrame = -1;
            sceneFacingSends = 0;
        }

        /// <summary>Called for each character a flow node resolves (the node's WGO input, or itself).</summary>
        internal static void NoteFlowNodeActor(MyFlowNode node, WorldGameObject actor)
        {
            if (presentationShadowRecord == null || !(node is Flow_SetCharacterDirection) || actor == null ||
                !ReferenceEquals(actor, MainGame.me?.player))
            {
                return;
            }

            scriptedPlayerTurnFrame = Time.frameCount;
        }

        /// <summary>Called after the game turned a character (each LookAt overload).</summary>
        internal static void NotifyCharacterTurned(BaseCharacterComponent character, SceneFacingFrame.Kind kind,
            Vector2 value)
        {
            if (scriptedPlayerTurnFrame != Time.frameCount || character == null)
                return;
            WorldGameObject player = MainGame.me?.player;
            if (player == null || !ReferenceEquals(character.wgo, player))
                return;
            scriptedPlayerTurnFrame = -1;
            EmitSceneFacing(kind, value);
        }

        private static void EmitSceneFacing(SceneFacingFrame.Kind kind, Vector2 value)
        {
            LocalSyncedCutscene record = presentationShadowRecord;
            if (record == null) return;
            try
            {
                bool online = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
                bool intro = GameLoadSync.Instance?.IsInIntroPhase == true;
                if (!online || intro || IsApplyingRemotePresentation || !IsPresentationShadowEmitting())
                    return;

                ulong epoch;
                if (!TryGetSceneTeleportEpoch(out epoch)) return;
                byte[] body = SceneFacingFrame.Encode(epoch, LocalSceneSteamId(), kind, value.x, value.y,
                    record.ScriptName);
                if (body == null)
                {
                    CoopMod.Logger.LogWarning(
                        $"[SceneFacing] The scene's turn of this player has no valid frame ({kind}); nothing is sent.");
                    return;
                }

                if (SteamP2PManager.Instance?.SendSceneFacing(body) == true &&
                    sceneFacingSends++ < MaxSceneFacingSendLogs)
                {
                    CoopMod.Logger.LogInfo(
                        $"[SceneFacing] Sent the scene's turn of this player to its participants: {kind} " +
                        $"({value.x:F1}, {value.y:F1}) in \"{record.ScriptName}\"");
                }
            }
            catch (Exception ex)
            {
                ReportPresentationShadowFault("facing", ex);
            }
        }

        /// <summary>
        /// Receives one scene-facing frame (opcode 139) from the authenticated sender (subscribed in Enable). Only a
        /// machine whose own player participates in that sender's running scene, with its controls held by it,
        /// turns its player.
        /// </summary>
        internal static void ReceiveSceneFacingFrame(CSteamID sender, byte[] body)
        {
            try
            {
                SceneFacingFrame.Frame frame;
                SceneFacingFrame.Fault fault;
                if (!SceneFacingFrame.TryDecode(body, out frame, out fault))
                {
                    CoopMod.Logger.LogInfo($"[SceneFacing] Refused a frame from {sender.m_SteamID}: {fault}");
                    return;
                }

                ulong epoch;
                if (frame.Runner != sender.m_SteamID || !TryGetSceneTeleportEpoch(out epoch) ||
                    frame.SessionEpoch != epoch)
                {
                    CoopMod.Logger.LogInfo(
                        $"[SceneFacing] Ignored the frame of {sender.m_SteamID}: not its own turn in this session");
                    return;
                }

                RemoteCutsceneSession running = SelectedRemoteCutscene;
                if (running == null || running.SenderID != sender || !IsSelectedRemoteCutsceneCurrent(running) ||
                    !string.Equals(running.ScriptName, frame.Scene, StringComparison.Ordinal))
                {
                    CoopMod.Logger.LogInfo(
                        $"[SceneFacing] Ignored the frame of {sender.m_SteamID}: \"{frame.Scene}\" is not the scene running here");
                    return;
                }

                // A player who only watches, or who has its controls back, keeps its own facing.
                if (!IsScenePartyMemberOf(sender.m_SteamID))
                    return;
                WorldGameObject self = MainGame.me?.player;
                BaseCharacterComponent character = self?.components?.character;
                if (character == null || character.control_enabled)
                    return;

                Vector2 direction = frame.TurnKind == SceneFacingFrame.Kind.Point
                    ? self.DirTo(new Vector2(frame.X, frame.Y))
                    : new Vector2(frame.X, frame.Y);
                if (direction.sqrMagnitude < 0.0001f)
                    return;

                character.LookAt(direction);
                // The scene's turn stands: the walk's facing hold must not turn the player back.
                OnlineCoopManager.Instance?.EndObservedWalkFacingHold();
                CoopMod.Logger.LogInfo(
                    $"[SceneFacing] Turned this player with the scene \"{frame.Scene}\" ({frame.TurnKind})");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SceneFacing] The frame was not applied: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Reports each turn of a character to the scene facing glue, which sends only the scene's turn of the runner's
    /// own player (see CutsceneSyncPatches.SceneFacing.cs). Nothing here changes the turn.
    /// </summary>
    [HarmonyPatch]
    internal static class SceneFacingTurnPatches
    {
        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.LookAt),
            new[] { typeof(WorldGameObject) })]
        [HarmonyPostfix]
        private static void LookAtObject(BaseCharacterComponent __instance, WorldGameObject wobj)
        {
            if (wobj != null)
                CutsceneSyncPatches.NotifyCharacterTurned(__instance, SceneFacingFrame.Kind.Point, wobj.pos);
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.LookAt),
            new[] { typeof(GameObject) })]
        [HarmonyPostfix]
        private static void LookAtGameObject(BaseCharacterComponent __instance, GameObject go)
        {
            if (go != null)
            {
                CutsceneSyncPatches.NotifyCharacterTurned(__instance, SceneFacingFrame.Kind.Point,
                    go.transform.position);
            }
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.LookAt),
            new[] { typeof(Direction) })]
        [HarmonyPostfix]
        private static void LookAtDirection(BaseCharacterComponent __instance, Direction dir)
        {
            CutsceneSyncPatches.NotifyCharacterTurned(__instance, SceneFacingFrame.Kind.Direction, dir.ToVec());
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.LookAt),
            new[] { typeof(Vector2) })]
        [HarmonyPostfix]
        private static void LookAtVector(BaseCharacterComponent __instance, Vector2 dir)
        {
            CutsceneSyncPatches.NotifyCharacterTurned(__instance, SceneFacingFrame.Kind.Direction, dir);
        }
    }
}
