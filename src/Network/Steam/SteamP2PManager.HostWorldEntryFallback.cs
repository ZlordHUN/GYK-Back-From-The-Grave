using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Product only. Marks the host as in the world for its current session
        /// when the world is running but the mark was never set (see
        /// GameLoadSync.HostWorldEntryFallback.cs). Uses the ordinary promotion of
        /// a finished load; does nothing for a client, a stale session or a host
        /// that already has the mark.
        /// </summary>
        internal bool TryPromoteMissedHostWorldEntry(string source)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            WorldEntryLoadAttempt attempt = activeWorldEntryAttempt;
            if (session == null || attempt == null ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId ||
                !MainGame.game_started ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                IsWorldPresentationSessionEntered(session))
                return false;

            bool promoted = PromoteWorldEntryToPresentation(attempt);
            if (promoted)
                CoopMod.Logger.LogWarning(
                    "[WorldEntry] The host was never marked as in the world (" + source +
                    "); marked it now so players can join the running game.");
            else
                CoopMod.Logger.LogWarning(
                    "[WorldEntry] The host is not marked as in the world (" + source +
                    ") and could not be marked; running joins stay refused as 'host still loading'.");
            return promoted;
        }

        /// <summary>
        /// Product only. What a running join would be told right now, and the
        /// parts that decide it, for <see cref="RunningJoinAdmissionWatch"/>.
        /// Null when this machine is not hosting a current session.
        /// </summary>
        internal RunningWorldJoinHostAdmissionState? ReadRunningJoinAdmission(
            out bool hostEntered, out string detail)
        {
            hostEntered = false;
            detail = null;
            ActorOperationSessionBinding session = worldEntrySession;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                !IsCurrentWorldEntrySession(session))
                return null;

            RunningWorldJoinHostAdmissionState state = GetNewHostPeerLobbyAdmissionState();
            if (!ReferenceEquals(worldEntrySession, session))
                return null;
            hostEntered = IsWorldPresentationSessionEntered(session);
            GameLoadSync load = GameLoadSync.Instance;
            string slot = MainGame.me?.save_slot?.filename_no_extension;
            detail =
                "status='" + (SteamLobbyManager.Instance?.GetLobbyData("status") ?? "<none>") +
                "', host_in_world=" + hostEntered +
                ", entry_attempt=" + (activeWorldEntryAttempt != null) +
                ", cohort_waiting=" + initialCohortAwaitingStateReceiverReady.Count +
                ", game_started=" + MainGame.game_started +
                ", waiting_for_sync=" + (load?.IsWaitingForSync == true) +
                ", intro=" + (load?.IsInIntroPhase == true) +
                ", slot='" + (string.IsNullOrWhiteSpace(slot) ? "<none>" : slot) + "'";
            return state;
        }
    }

    /// <summary>
    /// Product only, host only. Logs each change of what a running join would be
    /// told, with the parts that decide it: a refused rejoin used to leave no
    /// trace on the host (live 12-06). When the only thing missing is the host's
    /// own in-the-world mark and the world has been running normally for a while,
    /// the mark is set through <see cref="SteamP2PManager.TryPromoteMissedHostWorldEntry"/>.
    /// </summary>
    internal static class RunningJoinAdmissionWatch
    {
        private const float CheckIntervalSeconds = 2f;
        private const float MissedEntryGraceSeconds = 15f;

        private static RunningWorldJoinHostAdmissionState? lastState;
        private static float nextCheckAt;
        private static float missingEntrySince = -1f;
        private static bool markTried;

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < nextCheckAt)
                return;
            nextCheckAt = now + CheckIntervalSeconds;

            SteamP2PManager p2p = SteamP2PManager.Instance;
            bool hostEntered = false;
            string detail = null;
            RunningWorldJoinHostAdmissionState? state = p2p == null
                ? null
                : p2p.ReadRunningJoinAdmission(out hostEntered, out detail);
            if (state == null)
            {
                lastState = null;
                missingEntrySince = -1f;
                markTried = false;
                return;
            }

            if (state != lastState)
            {
                CoopMod.Logger.LogInfo("[WorldEntry] Running joins now get '" + state.Value + "' (" +
                    detail + ")");
                lastState = state;
                markTried = false;
            }

            GameLoadSync load = GameLoadSync.Instance;
            bool worldSteady = MainGame.game_started && load != null &&
                !load.IsWaitingForSync && !load.IsInIntroPhase && !load.IsHostWorldEntryStaged;
            if (markTried || state != RunningWorldJoinHostAdmissionState.Loading || hostEntered ||
                !worldSteady)
            {
                missingEntrySince = -1f;
                return;
            }
            if (missingEntrySince < 0f)
            {
                missingEntrySince = now;
                return;
            }
            if (now - missingEntrySince < MissedEntryGraceSeconds)
                return;
            missingEntrySince = -1f;
            markTried = true; // once per admission state; a failure is logged, not repeated
            p2p.TryPromoteMissedHostWorldEntry("world running for " + MissedEntryGraceSeconds + " s");
        }
    }
}
