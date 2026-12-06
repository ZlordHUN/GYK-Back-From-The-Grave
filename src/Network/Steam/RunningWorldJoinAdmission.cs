using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    internal enum LobbyJoinStatusReadiness
    {
        Waiting,
        Unknown,
        Running
    }

    internal enum RunningWorldJoinHostAdmissionState
    {
        Unavailable,
        WaitingLobby,
        Loading,
        RunningWorld
    }

    /// <summary>
    /// Shared status parsing and conservative host admission policy for the
    /// Ready -> Join Game running-world route. Advertised status is only a hint;
    /// host admission also requires local world-entry/session state.
    /// </summary>
    internal static class RunningWorldJoinAdmission
    {
        internal const string HostLoadingMessage =
            "The host or party is still loading the world. Please wait a moment and retry.";
        internal const string HostNotReadyMessage =
            "The host cannot accept a running-game join right now. Please wait and retry.";

        internal static LobbyJoinStatusReadiness Readiness(string status)
        {
            if (string.IsNullOrWhiteSpace(status))
                return LobbyJoinStatusReadiness.Unknown;

            string normalized = status.Trim();
            if (string.Equals(
                    normalized,
                    "In Lobby",
                    StringComparison.OrdinalIgnoreCase))
            {
                return LobbyJoinStatusReadiness.Waiting;
            }

            return status.IndexOf("in game", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   status.IndexOf("playing", StringComparison.OrdinalIgnoreCase) >= 0
                ? LobbyJoinStatusReadiness.Running
                : LobbyJoinStatusReadiness.Unknown;
        }

        internal static bool IsRunningStatus(string status) =>
            Readiness(status) == LobbyJoinStatusReadiness.Running;

        internal static RunningWorldJoinHostAdmissionState HostAdmissionState(
            bool hostLocalAdmissionOpen,
            bool hostWorldRunning,
            bool initialCohortReady,
            string advertisedStatus)
        {
            LobbyJoinStatusReadiness readiness = Readiness(advertisedStatus);
            if (hostWorldRunning)
                return readiness == LobbyJoinStatusReadiness.Running && initialCohortReady
                    ? RunningWorldJoinHostAdmissionState.RunningWorld
                    : RunningWorldJoinHostAdmissionState.Loading;
            if (hostLocalAdmissionOpen && readiness == LobbyJoinStatusReadiness.Waiting)
                return RunningWorldJoinHostAdmissionState.WaitingLobby;
            return hostLocalAdmissionOpen ||
                   readiness == LobbyJoinStatusReadiness.Waiting ||
                   readiness == LobbyJoinStatusReadiness.Running
                ? RunningWorldJoinHostAdmissionState.Loading
                : RunningWorldJoinHostAdmissionState.Unavailable;
        }
    }

    /// <summary>
    /// Tracks only fully completed current lobby peer admissions. Compatibility
    /// metadata can be provisional while character/session callbacks are still
    /// running, so it must not be used as the duplicate-callback exemption.
    /// </summary>
    internal sealed class CompletedLobbyPeerAdmissions
    {
        private readonly HashSet<ulong> completed = new HashSet<ulong>();

        internal bool Contains(ulong peerSteamId) =>
            peerSteamId != 0UL && completed.Contains(peerSteamId);

        internal int Count => completed.Count;

        /// <summary>The admitted peers, ascending, copied out. Passive: nothing is asked of Steam.</summary>
        internal ulong[] CopyAscending()
        {
            var copy = new ulong[completed.Count];
            completed.CopyTo(copy);
            Array.Sort(copy);
            return copy;
        }

        internal void MarkCompleted(ulong peerSteamId)
        {
            if (peerSteamId != 0UL)
                completed.Add(peerSteamId);
        }

        internal void Remove(ulong peerSteamId) => completed.Remove(peerSteamId);

        internal void Clear() => completed.Clear();
    }
}
