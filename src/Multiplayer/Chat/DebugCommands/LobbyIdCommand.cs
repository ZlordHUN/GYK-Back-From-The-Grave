using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        private static void ExecuteLobbyIdCommand(List<string> args, Action<string> respond)
        {
            if (args.Count != 1)
            {
                respond("Usage: /lobbyid — show and copy your hosted lobby code for sharing");
                return;
            }

            if (!SteamLobbyManager.Instance.TryGetHostedLobbyJoinCode(out string lobbyCode, out string failure))
            {
                respond(failure);
                return;
            }

            try
            {
                UnityEngine.GUIUtility.systemCopyBuffer = lobbyCode;
                // A successful setter does not guarantee a working OS clipboard.
                // Always display the code locally, never broadcast it to chat.
                respond("Your Lobby Code is: " + lobbyCode + ". Copy requested; use Join Game > Join by Code. " +
                        "Friends access still requires friendship with the host.");
            }
            catch (Exception)
            {
                // Only local command feedback; never broadcast the code to chat.
                respond("Clipboard unavailable. Your Lobby Code is: " + lobbyCode +
                        ". Use Join Game > Join by Code.");
            }
        }
    }
}
