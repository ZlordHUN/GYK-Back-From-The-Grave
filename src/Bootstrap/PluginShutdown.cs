using System;
using BepInEx.Logging;

namespace GraveyardKeeperCoop
{
    /// <summary>
    /// What the plugin releases when the game quits: the local-network discovery
    /// threads and sockets, and the Steam <c>Callback&lt;T&gt;</c> registrations of
    /// the join flow and the long-lived lobby and P2P managers. It runs once per
    /// process, from <c>OnApplicationQuit</c>, which Unity sends before it destroys
    /// any object, so the game's SteamManager is still running and no Steam call
    /// here can re-create it. Each step runs on its own: one that throws is logged
    /// and the others still run. Nothing here leaves a lobby, saves or sends a
    /// packet, and no manager is created just to be shut down; Steam ends the
    /// lobby membership and the P2P sessions when the process exits. Pending
    /// <c>CallResult&lt;T&gt;</c> requests are not cancelled.
    /// </summary>
    internal static class PluginShutdown
    {
        private static bool released;

        /// <param name="trigger">The hook that ran it, "quit" or "destroy", for the log.</param>
        internal static void Run(string trigger)
        {
            if (released)
                return;
            released = true;

            Step("local-network discovery", () => Network.LanDiscoveryService.Instance.Dispose());
            Step("Steam join flow", Network.SteamJoinFlow.Shutdown);
            Step("P2P callbacks", Network.SteamP2PManager.ReleaseSteamCallbacksIfCreated);
            Step("lobby callbacks", Network.SteamLobbyManager.ReleaseSteamCallbacksIfCreated);
            Step("log", () =>
            {
                CoopMod.Logger?.LogInfo(
                    $"[Shutdown] Released local-network discovery and Steam callbacks ({trigger})");
                // BepInEx flushes its log file on a two-second timer, which a quit
                // usually outruns; flush it so this and the last lines reach disk.
                foreach (ILogListener listener in BepInEx.Logging.Logger.Listeners)
                    (listener as DiskLogListener)?.LogWriter?.Flush();
            });
        }

        private static void Step(string name, Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex)
            {
                CoopMod.Logger?.LogWarning($"[Shutdown] Could not release the {name}: {ex.Message}");
            }
        }
    }
}
