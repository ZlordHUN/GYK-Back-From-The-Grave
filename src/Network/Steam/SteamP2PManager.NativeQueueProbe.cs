using System;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The two edges of the native queue's measurement that need the game's own
    /// log and Steam. The counting itself lives in NativeReliableQueueProbe and
    /// the cadence in SteamP2PManager.ReliableQueue.cs, which the portable suites
    /// compile; this file is not linked by any of them.
    /// </summary>
    public partial class SteamP2PManager
    {
        private bool nativeQueueSteamSamplingFailed;

        partial void WriteNativeQueueProbeLine(string line)
        {
            CoopMod.Logger.LogInfo("[NATIVEQ] " + line);
        }

        /// <summary>
        /// What Steam itself still holds for each peer that has frames in the
        /// native queue: bytes and packets it has not sent, whether the session
        /// goes through a relay, and whether it reports a problem. It only reads.
        /// It touches neither the queue nor any session, and a failure of the
        /// reading ends the sampling for the rest of the run instead of reaching
        /// the send path.
        /// </summary>
        partial void SampleNativeQueueSteamState(float now)
        {
            NativeReliableQueueProbe probe = nativeQueueProbe;
            if (probe == null || nativeQueueSteamSamplingFailed || !SteamManager.Initialized)
                return;

            try
            {
                foreach (ReliablePeerQueue peerQueue in reliableQueuesByPeer.Values)
                {
                    if (peerQueue == null || !peerQueue.Active || peerQueue.Packets.Count == 0)
                        continue;

                    if (SteamNetworking.GetP2PSessionState(peerQueue.Recipient,
                            out P2PSessionState_t state))
                    {
                        probe.OnSteamSample(state.m_nBytesQueuedForSend,
                            state.m_nPacketsQueuedForSend,
                            state.m_bUsingRelay != 0,
                            state.m_eP2PSessionError != 0 ||
                            (state.m_bConnectionActive == 0 &&
                             state.m_bConnecting == 0));
                    }
                    else
                    {
                        probe.OnSteamSampleUnavailable();
                    }
                }
            }
            catch (Exception ex)
            {
                nativeQueueSteamSamplingFailed = true;
                CoopMod.Logger.LogWarning(
                    "[NATIVEQ] Steam session sampling stopped: " + ex.Message);
            }
        }
    }
}
