using System;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Where a player with no keeper starts: the keeper's house, at the point
    /// the game itself names for it. The host reads that point once for one
    /// set of newcomer facts and freezes it there; the newcomer's fresh body,
    /// the host's byte-equal re-derivation and the published position row all
    /// use that one frozen value. The saved host's position and the host's own
    /// position play no part, so a newcomer never spawns in a dungeon or at a
    /// far-away host, and a session whose host is not the saved host places a
    /// newcomer exactly as any other session does.
    /// </summary>
    internal static class CampaignNewcomerStartPoint
    {
        /// <summary>
        /// The game's own tag for the house spawn point. After a game starts,
        /// <c>SaveSlotsMenuGUI.StartPlayingGame</c> teleports the player to it
        /// (appending the bed number only for a player whose
        /// <c>sleep_bed_number</c> is above zero, which a new character's is
        /// not), and <c>MainGame.OnPlayerDied</c> respawns the player there
        /// with the inside environment state.
        /// </summary>
        internal const string GameTag = "gd_player_respawn";

        /// <summary>
        /// Reads the point on the Unity main thread, in the space a character's
        /// saved position uses: the local position under the world root, which
        /// is where the game leaves a player it teleports to the point.
        /// </summary>
        internal static bool TryRead(
            out CampaignNewcomerEnrollmentPublication.NewcomerStartPoint point,
            out string refusal)
        {
            point = null;
            refusal = "the keeper's house is not loaded, so a new player cannot be placed";
            try
            {
                MainGame game = MainGame.me;
                Transform root = game == null ? null : game.world_root;
                if (game == null || root == null) return false;
                GDPoint house = FindHouse(game);
                if (house == null)
                {
                    refusal = "the game has no enabled '" + GameTag +
                        "' point, so a new player cannot be placed";
                    return false;
                }
                Vector3 local = root.InverseTransformPoint(house.transform.position);
                // The game's own GD point cache treats an origin position as "not set yet".
                if (local.x == 0f && local.y == 0f && local.z == 0f)
                {
                    refusal = "the game's '" + GameTag +
                        "' point is still at the world origin, so a new player cannot be placed";
                    return false;
                }
                if (!CampaignNewcomerEnrollmentPublication.NewcomerStartPoint.TryCreate(
                        local.x, local.y, local.z, out point) || point == null)
                {
                    point = null;
                    refusal = "the game's '" + GameTag +
                        "' point is not a usable position, so a new player cannot be placed";
                    return false;
                }
                Log("a new player starts at the game's '" + GameTag + "' point, " +
                    point.X.ToString(CultureInfo.InvariantCulture) + ", " +
                    point.Y.ToString(CultureInfo.InvariantCulture) + ", " +
                    point.Z.ToString(CultureInfo.InvariantCulture));
                refusal = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                point = null;
                refusal = "reading the keeper's house point failed safely: " +
                    exception.GetType().Name;
                return false;
            }
        }

        // The game's own lookup first, as the respawn uses it. Its list is built
        // when a game starts, so before that (a host start from the lobby) the
        // loaded world is searched for the same tag instead, disabled parents
        // skipped as the game's lookup skips them.
        private static GDPoint FindHouse(MainGame game)
        {
            GDPoint house = null;
            try { house = WorldMap.GetGDPointByGDTag(GameTag, false, true); }
            catch (Exception) { house = null; }
            if (house != null) return house;

            World world = game.world;
            if (world == null) return null;
            foreach (GDPoint candidate in world.GetComponentsInChildren<GDPoint>(true))
                if (candidate != null && candidate.gd_tag == GameTag && !candidate.IsDisabled())
                    return candidate;
            return null;
        }

        private static void Log(string message)
        {
            try { CoopMod.Logger.LogInfo("[Newcomer] " + message); }
            catch (Exception) { }
        }
    }
}
