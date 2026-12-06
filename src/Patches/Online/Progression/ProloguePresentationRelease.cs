using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Hands back what the Bishop's prologue scenes leave behind in the worlds of
    /// players who did not play them.
    ///
    /// HUD and clock: the opening scene turns off every player's HUD and the game
    /// clock. Vanilla turns both back on at the end of the Bishop's intro talk, but
    /// that talk only plays in the world of the player who talks to him. The other
    /// players kept a hidden HUD (no time or energy display) and, when the host only
    /// watched, the clock stayed stopped for the rest of the session: no days, no
    /// nights, and the tutorial Bishop never left. Once the campaign shows the intro
    /// happened, this turns the HUD (each player) and the clock (host; clients follow
    /// the host's clock) back on as soon as the local player is free. It acts at most
    /// once per loaded game and never after it has seen both on, so later scenes keep
    /// full control of them.
    ///
    /// Bishop arrival (host): the first-burial scene sets on_the_way_now on the Bishop
    /// while he walks to his graveyard spot. His own script clears it in
    /// on_came_to_finish when the walk ends. When another player ran the scene, this
    /// world's Bishop can stand on his spot with the walk over and the flag still set;
    /// his script then answers every talk with "on my way". When he has stood idle on
    /// the spot for a while with the flag set, the arrival is completed here.
    /// on_came_to_finish is not fired, so nothing is replayed.
    /// </summary>
    internal static class ProloguePresentationRelease
    {
        private const string BishopObjId = "npc_bishop";
        private const string BishopFinishPoint = "gd_finish_bishop";
        private const string OnTheWayParam = "on_the_way_now";
        private const string BishopInGraveyardParam = "bishop_in_graveyard";
        private const float FinishSpotRadius = 16f;
        private const float FreeSettleSeconds = 1.5f;
        private const float ArrivalIdleSeconds = 2f;
        private const float CheckIntervalSeconds = 0.5f;
        private static readonly Vector2 BishopFinishPosition = new Vector2(1800f, -1450f);

        private static GameSave settledFor;
        private static GameSave observedSave;
        private static float freeSince = -1f;
        private static float staleArrivalSince = -1f;
        private static int staleArrivalBishop;
        private static float nextCheckAt;

        internal static void Tick()
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !MainGame.game_started)
                return;

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            if (save == null || game.player == null)
                return;
            if (!ReferenceEquals(observedSave, save))
            {
                observedSave = save;
                freeSince = -1f;
                staleArrivalSince = -1f;
            }

            float realtime = Time.realtimeSinceStartup;
            if (realtime < nextCheckAt)
                return;
            nextCheckAt = realtime + CheckIntervalSeconds;

            try
            {
                CheckHudAndClock(online, game, save, realtime);
            }
            catch (Exception ex)
            {
                settledFor = save;
                CoopMod.Logger.LogWarning(
                    "[PrologueRelease] HUD and clock check failed; it will not run again this game: " +
                    ex.Message);
            }

            if (!online.IsHost)
                return;
            try
            {
                CheckBishopArrival(realtime);
            }
            catch (Exception ex)
            {
                staleArrivalSince = -1f;
                CoopMod.Logger.LogWarning("[PrologueRelease] Bishop arrival check failed: " + ex.Message);
            }
        }

        private static void CheckHudAndClock(OnlineCoopManager online, MainGame game, GameSave save,
            float realtime)
        {
            if (ReferenceEquals(settledFor, save))
                return;
            if (!NpcInteractionSyncPatches.HasCompletedFirstBishopIntro())
            {
                freeSince = -1f;
                return;
            }

            GUIElements gui = GUIElements.me;
            EnvironmentEngine environment = EnvironmentEngine.me;
            if (gui?.hud == null || environment == null)
                return;

            bool hudOff = !gui.hud_enabled;
            bool clockOff = online.IsHost && !environment.auto_adjust_time;
            if (!hudOff && !clockOff)
            {
                // Already on: the intro ran here, or the game was loaded after it.
                settledFor = save;
                freeSince = -1f;
                return;
            }

            if (!IsLocalPlayerFree(game))
            {
                freeSince = -1f;
                return;
            }
            if (freeSince < 0f)
            {
                freeSince = realtime;
                return;
            }
            if (realtime - freeSince < FreeSettleSeconds)
                return;

            settledFor = save;
            freeSince = -1f;
            if (hudOff)
            {
                gui.EnableHUD(true);
                GUIElements.ChangeHUDAlpha(true, false);
            }
            if (clockOff)
                environment.EnableTime(true);
            CoopMod.Logger.LogWarning(
                "[PrologueRelease] The Bishop's intro played in another player's game; turned " +
                (hudOff && clockOff ? "the HUD and the game clock" : hudOff ? "the HUD" : "the game clock") +
                " back on here");
        }

        private static bool IsLocalPlayerFree(MainGame game)
        {
            return game.player_char != null &&
                   game.player_char.control_enabled &&
                   !MainGame.paused &&
                   BaseGUI.all_guis_closed &&
                   !CutsceneSyncPatches.IsApplyingRemotePresentation &&
                   !CutsceneSyncPatches.HasLocalObservedControlLease &&
                   DialogueSync.Instance?.IsInSyncedDialogue != true;
        }

        private static void CheckBishopArrival(float realtime)
        {
            WorldGameObject bishop = FindStaleArrivalBishop();
            if (bishop == null)
            {
                staleArrivalSince = -1f;
                return;
            }

            int id = bishop.GetInstanceID();
            if (staleArrivalSince < 0f || staleArrivalBishop != id)
            {
                staleArrivalSince = realtime;
                staleArrivalBishop = id;
                return;
            }
            if (realtime - staleArrivalSince < ArrivalIdleSeconds)
                return;
            staleArrivalSince = -1f;

            string previousPoint = bishop.cur_gd_point;
            if (!string.Equals(previousPoint, BishopFinishPoint, StringComparison.Ordinal))
            {
                GDPoint finish = WorldMap.GetGDPointByGDTag(BishopFinishPoint, true, true);
                if (finish != null)
                    bishop.OnCameToGDPoint(finish);
            }
            bishop.SetParam(BishopInGraveyardParam, 1f);
            bishop.SetParam(OnTheWayParam, 0f);
            CoopMod.Logger.LogWarning(
                "[PrologueRelease] Completed the Bishop's arrival at the graveyard: he stood on his " +
                $"spot with the on-the-way flag still set (uid={bishop.unique_id}, " +
                $"previous_point={previousPoint ?? "<null>"}); he can be talked to again");
        }

        private static WorldGameObject FindStaleArrivalBishop()
        {
            if (MainGame.paused ||
                !NpcInteractionSyncPatches.HasCompletedFirstBishopIntro() ||
                CutsceneSyncPatches.IsApplyingRemotePresentation ||
                CutsceneSyncPatches.IsNpcNetworkPuppetWindowActive() ||
                NpcInteractionSyncPatches.IsNpcNetworkPuppetWindowActive() ||
                DialogueSync.Instance?.IsInSyncedDialogue == true)
                return null;

            List<WorldGameObject> matches = WorldMap.GetWorldGameObjectsByObjId(BishopObjId);
            if (matches == null)
                return null;
            WorldGameObject found = null;
            for (int i = 0; i < matches.Count; i++)
            {
                WorldGameObject candidate = matches[i];
                MovementComponent movement = candidate?.components?.character;
                if (candidate == null || candidate.is_removed ||
                    candidate.GetParam(OnTheWayParam, 0f) < 0.5f ||
                    Vector2.Distance(candidate.transform.position, BishopFinishPosition) > FinishSpotRadius ||
                    movement == null ||
                    movement.movement_state != MovementComponent.MovementState.None ||
                    movement.astar?.finding == true)
                    continue;
                if (found != null)
                    return null; // two Bishops on the spot: leave them alone
                found = candidate;
            }
            return found;
        }
    }
}
