using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Refuses received host-command frames (opcodes 130 and 131) until a receiver
    /// is wired. A refusal decodes nothing and changes no state. It logs the first
    /// refusal from each peer, so a peer that repeats the frame costs one line.
    /// The table of logged peers is capped; a peer beyond the cap is still
    /// refused, only not logged.
    /// </summary>
    public sealed class HostCommandIngressRefusal
    {
        public const int MaximumLoggedPeers = 64;

        private readonly HashSet<ulong> loggedPeers = new HashSet<ulong>();
        private readonly Action<string> write;
        private int refused;

        public HostCommandIngressRefusal(Action<string> sink)
        {
            write = sink ?? throw new ArgumentNullException(nameof(sink));
        }

        /// <summary>Frames refused since the refusal was made.</summary>
        public int Refused => refused;

        /// <summary>Peers that have been logged, at most <see cref="MaximumLoggedPeers"/>.</summary>
        public int LoggedPeers => loggedPeers.Count;

        /// <summary>
        /// Refuses one frame. Always returns false, so a caller can return the
        /// result directly and never dispatch the frame.
        /// </summary>
        public bool Refuse(Op op, ulong senderSteamId)
        {
            refused++;
            if (loggedPeers.Count < MaximumLoggedPeers && loggedPeers.Add(senderSteamId))
            {
                try
                {
                    write("[HostCommand] Refused opcode " + (byte)op +
                        " from peer " + senderSteamId +
                        ": no host-command receiver is wired in this protocol slice");
                }
                catch (Exception)
                {
                }
            }
            return false;
        }
    }
}
