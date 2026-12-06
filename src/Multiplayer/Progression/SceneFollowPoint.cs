using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision 88: while a cutscene that teleported its participants runs, the spot they left is a follow point. A
    // player who reaches it by the cutscene's location rule (zone, then the activation distance, decided by the caller)
    // is moved once to the teleport's destination and joins the scene. Pure policy: the native glue supplies the
    // distance and zone facts and performs the fade. Wired by SceneTeleportState (SceneTeleportPolicy.cs) and the native
    // glue (CutsceneSyncPatches.SceneTeleport.cs); the native fade and join are not exercised by the portable suites.
    internal sealed class SceneFollowPoint
    {
        internal enum Outcome : byte
        {
            Refused = 0,
            Moved = 1,
            JoinedWithoutMove = 2
        }

        private readonly HashSet<ulong> participants = new HashSet<ulong>();
        private bool open;
        private ulong runner;
        private ulong sessionEpoch;
        private string originZone = string.Empty;
        private string script = string.Empty;

        internal bool IsOpen => open;
        internal ulong Runner => runner;
        internal int ParticipantCount => participants.Count;
        internal bool IsParticipant(ulong player) => participants.Contains(player);

        // Opens for one scene when its runner teleports its participants. The runner is its first participant.
        internal bool TryOpen(ulong runnerSteamId, ulong epoch, string sceneScript, string zone)
        {
            if (runnerSteamId == 0UL || epoch == 0UL || string.IsNullOrEmpty(sceneScript)) return false;
            Close();
            open = true;
            runner = runnerSteamId;
            sessionEpoch = epoch;
            script = sceneScript;
            originZone = zone ?? string.Empty;
            participants.Add(runnerSteamId);
            return true;
        }

        // Closes the follow point: the scene ended, the session reset, or the runner left.
        internal void Close()
        {
            open = false;
            runner = 0UL;
            sessionEpoch = 0UL;
            script = string.Empty;
            originZone = string.Empty;
            participants.Clear();
        }

        // A participant moved by the scene's own teleport is recorded here, so the follow point never moves it again.
        internal void MarkParticipant(ulong player)
        {
            if (open && player != 0UL) participants.Add(player);
        }

        // A later teleport of the same scene moves the follow point to the new origin. The participants stay recorded.
        internal bool Relocate(ulong epoch, string zone)
        {
            if (!open || epoch != sessionEpoch) return false;
            originZone = zone ?? string.Empty;
            return true;
        }

        // The runner leaving closes the follow point; any other departure only removes that player.
        internal void OnPlayerLeft(ulong player)
        {
            if (!open) return;
            if (player == runner) { Close(); return; }
            participants.Remove(player);
        }

        // Admits one player reaching the spot. The caller decides the location rule (zone equal and in activation range
        // at the live position) and whether the player already stands at the destination.
        internal Outcome TryAdmit(ulong player, ulong epoch, string zone, bool inActivationRange, bool atDestination)
        {
            if (!open || player == 0UL || epoch != sessionEpoch) return Outcome.Refused;
            // A participant (including one already moved here) is never moved again.
            if (participants.Contains(player)) return Outcome.Refused;
            if (!string.Equals(zone ?? string.Empty, originZone, StringComparison.OrdinalIgnoreCase)) return Outcome.Refused;
            if (!inActivationRange) return Outcome.Refused;
            participants.Add(player);
            return atDestination ? Outcome.JoinedWithoutMove : Outcome.Moved;
        }
    }
}
