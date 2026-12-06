using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a GD zone entry does with the script it starts (note FB, slice f-zonestarts).</summary>
    internal enum ZoneStartAction : byte
    {
        /// <summary>Not a catalog-bound script. The native start runs untouched and nothing is recorded.</summary>
        PassThrough = 0,

        /// <summary>The native start runs. The caller records it first, as the RunFlowScript path does.</summary>
        Run = 1,

        /// <summary>A guest's start of a lobby-host script is held and the host is asked (scene.start:v1).</summary>
        HoldForHost = 2
    }

    /// <summary>
    /// The policy a zone entry applies, which mirrors the lobby-host check of the RunFlowScript prefix
    /// (CutsceneSyncPatches.RunFlowScript_Prefix). Portable: the caller reads the catalog and the session and passes
    /// plain values in. The one-use host token is consumed only where the RunFlowScript path consumes it, so a
    /// zone start on a host, on a single-player game or of a script with no lobby-host policy never touches it.
    /// </summary>
    internal static class ZoneStartPolicy
    {
        /// <param name="catalogBound">The started name is a trigger of some catalog cutscene.</param>
        /// <param name="lobbyHostScript">That cutscene's execution policy is lobby_host.</param>
        /// <param name="onlineCoop">Online co-op is enabled.</param>
        /// <param name="isHost">This peer is the lobby host.</param>
        /// <param name="tryConsumeToken">Consumes the host's one-use approval for the name. Called only for a guest.</param>
        internal static ZoneStartAction Decide(bool catalogBound, bool lobbyHostScript, bool onlineCoop, bool isHost,
            Func<bool> tryConsumeToken)
        {
            if (!catalogBound)
                return ZoneStartAction.PassThrough;
            if (lobbyHostScript && onlineCoop && !isHost)
            {
                bool approved = tryConsumeToken != null && tryConsumeToken();
                return approved ? ZoneStartAction.Run : ZoneStartAction.HoldForHost;
            }
            return ZoneStartAction.Run;
        }
    }
}
