using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        /// <summary>
        /// The host checkpoint command is known only while the default-off
        /// <c>[Debug] EnableHostCheckpoint</c> setting is on. With it off the command
        /// is not in the command list, not completed, not in /help and not routed, so
        /// the chat behaves exactly as it did before the command existed.
        /// </summary>
        private static bool IsCheckpointCommandAvailable()
        {
            return HostCheckpointProduction.IsEnabled;
        }

        /// <summary>
        /// Host-only: asks the coordinator for one checkpoint of the running campaign and
        /// prints the answer, accepted, busy, rejected or failed, with the reason or the
        /// stage. A client is refused before anything else happens. It is not a cheat and
        /// does not depend on <c>EnableCheats</c>.
        /// </summary>
        private static void ExecuteCheckpointCommand(List<string> args, Action<string> respond)
        {
            if (args.Count != 1)
            {
                respond("Usage: /checkpoint — host-only: save one campaign checkpoint (testing)");
                return;
            }

            HostCheckpointOperatorReport report = HostCheckpointProduction.Run();
            string[] lines = report.Lines();
            for (int i = 0; i < lines.Length; i++)
            {
                CoopMod.Logger.LogInfo("[HostCheckpoint] " + lines[i]);
                respond(lines[i]);
            }
        }
    }
}
