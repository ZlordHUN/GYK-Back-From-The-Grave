using System;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Passive, main-thread diagnostics. Neither recording nor formatting can
        // participate in transport admission or stand in for a delivery receipt.
        internal NetworkTrafficCounters Traffic { get; private set; } =
            new NetworkTrafficCounters(Time.realtimeSinceStartup);

        private void ResetNetworkTraffic()
        {
            // Replace, rather than clear in place: an in-flight native send keeps
            // its old collector if teardown occurs during its call.
            Traffic = new NetworkTrafficCounters(Time.realtimeSinceStartup);
        }

        private void UpdateNetworkTraffic()
        {
            Traffic.Advance(Time.realtimeSinceStartup);
        }

        private void RecordWireReceived(CSteamID peer, byte[] data, int length, int lane)
        {
            Traffic.Record(peer.m_SteamID,
                NetworkTrafficCounters.ClassifyWire(lane, data, length),
                NetworkTrafficMetric.WireReceived, length);
        }

        internal void RecordNativeLobbyWireRead(CSteamID peer, byte[] data, int length)
        {
            // Called at the actual read, before chat length/admission filters.
            // Dispatch (including RNET reassembly) must not count the wire again.
            RecordPacketReceived(length);
            RecordWireReceived(peer, data, length, 1);
        }

        private void RecordApplicationDispatch(CSteamID peer, byte[] data, int length, int lane)
        {
            Traffic.Record(peer.m_SteamID,
                NetworkTrafficCounters.ClassifyApplication(lane, data, length),
                NetworkTrafficMetric.ApplicationDispatched, length);
        }

        internal void RecordSimulatedWireDrop(CSteamID peer, byte[] data, int kind)
        {
            Traffic.Record(peer.m_SteamID,
                kind >= 0 ? kind : NetworkTrafficCounters.ClassifyWire(0, data, data?.Length ?? 0),
                NetworkTrafficMetric.SimulatedDrop, data?.Length ?? 0);
        }

        // Kept with the traffic partial so boundary tests that link the real
        // native-send entry point also compile its fail-closed callback gate.
        private static bool EvaluateReliableSendGuard(Func<bool> guard)
        {
            if (guard == null) return true;
            try { return guard(); }
            catch (Exception) { return false; }
        }

        private static bool IsReliableSendCurrent(Func<bool> isStillCurrent,
            Func<bool> isAdmissionCurrent) =>
            EvaluateReliableSendGuard(isStillCurrent) &&
            EvaluateReliableSendGuard(isAdmissionCurrent);

        private bool SendBinaryImmediate(CSteamID recipientID, byte[] data, EP2PSend sendType,
            int channel, int trafficKind = -1, bool repeated = false,
            int faultOpcode = NetworkFaultPlan.NoOpcode,
            Func<bool> isStillCurrent = null,
            Func<bool> isAdmissionCurrent = null)
        {
            if (!SteamManager.Initialized || data == null || data.Length == 0 ||
                data.Length > WorldApplicationTransportLimits.MaxNativeReliablePacketBytes ||
                !IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;

            if (!TryPrepareWorldApplicationPayload(data, out byte[] preparedData) ||
                preparedData == null || preparedData.Length == 0 ||
                !IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                !IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;

            NetworkTrafficCounters stats = Traffic;
            int kind = trafficKind >= 0 ? trafficKind :
                NetworkTrafficCounters.ClassifyWire(channel, preparedData, preparedData.Length);
            // A configured developer fault plan may lose, refuse, hold, corrupt or
            // duplicate this packet; with none (the default) it goes out as is.
            byte[] wire = preparedData;
            bool duplicate = false;
            if (faultPlan != null &&
                TryApplyFault(recipientID, preparedData, sendType, channel, faultOpcode, kind, repeated,
                    isStillCurrent, isAdmissionCurrent,
                    out bool faultResult, out wire, out duplicate))
                return faultResult;

            // Payload preparation and fault-plan handling may call code that
            // retires the operation. This is the final caller-lifetime gate
            // immediately before the native Steam send.
            if (!IsPreparedWorldApplicationPayloadCurrent(preparedData) ||
                !IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent))
                return false;
            bool success = SteamNetworking.SendP2PPacket(recipientID, wire,
                (uint)wire.Length, sendType, channel);
            if (success && duplicate &&
                SteamNetworking.SendP2PPacket(recipientID, preparedData, (uint)preparedData.Length,
                    sendType, channel))
            {
                stats.Record(recipientID.m_SteamID, kind, NetworkTrafficMetric.WireSent, preparedData.Length);
                RecordPacketSent(preparedData.Length);
            }

            // Count only a real Steam API attempt here, not a queue admission,
            // simulated loss, handler success, ACK or inferred remote delivery.
            stats.Record(recipientID.m_SteamID, kind,
                success ? NetworkTrafficMetric.WireSent : NetworkTrafficMetric.WireRefused, preparedData.Length);
            if (repeated)
                stats.Record(recipientID.m_SteamID, kind,
                    success ? NetworkTrafficMetric.RepeatSent : NetworkTrafficMetric.RepeatRefused, preparedData.Length);

            if (!success)
            {
                RecordSendFailure(recipientID, preparedData, sendType, channel);
            }
            else
            {
                sessionPeers.Add(recipientID.m_SteamID);
                RecordPacketSent(preparedData.Length);
            }

            return success;
        }
    }
}
