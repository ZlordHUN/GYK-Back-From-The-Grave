using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Utils;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member side of the multiplayer save, bound to the running game (Phase A slice NP4). The
    /// game-independent rules live in <see cref="MultiplayerSaveClientRuntime"/>; this class only names
    /// the game reads it is given: the member session and the stream to the host, this member's own
    /// character body, the lobby's names and the chat. The host's <c>EnableMultiplayerTypedSave</c> setting
    /// decides whether a save happens: this peer's own setting is never read here, a member always answers
    /// an ask from its bound host and may always send its save request.
    /// </summary>
    internal static class MultiplayerSaveClientProduction
    {
        private static readonly System.Diagnostics.Stopwatch clock =
            System.Diagnostics.Stopwatch.StartNew();

        private static MultiplayerSaveClientRuntime runtime;

        private static long Milliseconds() => clock.ElapsedMilliseconds;

        /// <summary>The one member runtime of this process, built on first use.</summary>
        internal static MultiplayerSaveClientRuntime Runtime
        {
            get
            {
                MultiplayerSaveClientRuntime made = runtime;
                if (made != null) return made;
                made = new MultiplayerSaveClientRuntime(new ClientPort(),
                    HostCheckpointProduction.NewLocalWorldFreeze(), Milliseconds, null);
                runtime = made;
                return made;
            }
        }

        /// <summary>
        /// A member's own save action. The host's setting decides, so this peer's own setting is not read: it
        /// always may ask, and a host with the setting off refuses in words. False when the lane is not
        /// available to this peer (it is not a member of an accepted session): the caller keeps its
        /// older behaviour. Otherwise <paramref name="completed"/> is called once, later or at once, and the chat has said
        /// how it ended.
        /// </summary>
        internal static bool TryRequestSave(Action<MultiplayerSaveClientOutcome> completed)
        {
            return Runtime.TryRequestSave(completed);
        }

        /// <summary>Once a frame, from the transport's pump.</summary>
        internal static void Pump()
        {
            if (runtime != null) runtime.Pump();
        }

        internal static void NotifyPeerLeft(ulong steamId)
        {
            if (runtime != null) runtime.OnPeerLeft(steamId);
        }

        /// <summary>A session ended or was replaced: a frozen member is thawed, a waiting request ends.</summary>
        internal static void EndSession()
        {
            if (runtime != null) runtime.EndSession();
        }

        private sealed class ClientPort : IMultiplayerSaveClientPort
        {
            public bool TryReadSession(out MultiplayerSaveSession session, out ulong localActorSteamId)
            {
                session = null;
                localActorSteamId = 0UL;
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                return transport != null &&
                       transport.TryReadMemberMultiplayerSaveSession(out session, out localActorSteamId);
            }

            public bool TrySendToHost(byte[] frame, Func<bool> stillCurrent)
            {
                SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                return transport != null &&
                       TryReadSession(out MultiplayerSaveSession session, out _) &&
                       transport.TrySendMultiplayerSave(session.HostSteamId, frame, stillCurrent);
            }

            public bool TryProduceBody(ulong expectedRevision, Func<bool> stillCurrent, out byte[] body,
                out string refusal)
            {
                body = null;
                // A player whose trade items are parked gives no body: the round then fails at its deadline.
                // The member reads one line in the chat saying why (nothing is sent: the host learns of it only
                // by the deadline, so the host's and the requester's lines say who did not answer).
                if (!PlayerTradeManager.TryPrepareLocalSaveAsk(out refusal))
                    return NoBody(SaveAskBlock.TradeItemsHeld);
                // A member whose own chest move waits for the host's verdict gives no body either (WP-14, decision 29).
                // The round then fails at its deadline, and the next round asks again.
                if (!InventorySync.TryPrepareLocalChestMoveSaveAsk(out refusal))
                    return NoBody(SaveAskBlock.ChestMoveWaiting);
                // A member whose building waits for the host, or whose paid placement has no answer yet, gives no
                // body: the cost is held only in memory until then (decision 75, the decision 29 rule).
                if (!GraveyardKeeperCoop.Multiplayer.SpawnSync.TryPrepareLocalBuildingSaveAsk(out refusal))
                    return NoBody(SaveAskBlock.Other);
                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                if (profiles == null)
                {
                    refusal = "the character profile is not available";
                    return false;
                }
                return profiles.TryProduceClientCheckpointBody(expectedRevision, stillCurrent, out body,
                    out refusal);
            }

            // This member's own lane refused to give a body: one chat line says which kind of thing is not settled,
            // and no body is produced. Called at most once for an ask, so a round says it once.
            private bool NoBody(SaveAskBlock block)
            {
                Chat(MultiplayerSaveWording.MemberCannotAnswer(block));
                return false;
            }

            public string NameOf(ulong steamId)
            {
                try
                {
                    return SteamManager.Initialized
                        ? SteamFriends.GetFriendPersonaName(new CSteamID(steamId))
                        : null;
                }
                catch (Exception) { return null; }
            }

            public void Chat(string line)
            {
                try { ChatManager.AddMessage("[System] " + line); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning("[MultiplayerSave] Chat line: " + ex.Message);
                }
            }

            public void Log(string line) => CoopMod.Logger.LogInfo(line);
        }
    }
}
