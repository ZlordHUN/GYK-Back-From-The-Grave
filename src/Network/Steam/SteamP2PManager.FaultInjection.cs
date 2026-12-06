using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // The developer fault plans of the current lobby session, both null when
        // no fault is configured, which is the default. Built when a session
        // begins from the shared fault settings and dropped with the session.
        // Datagrams, which are native unreliable sends and every RNET frame, go
        // through faultPlan. Steam's own reliable sends arrive exactly once and in
        // order, so they go through reliableFaultPlan, which may only refuse or
        // delay them, and never leave ahead of an earlier one to the same peer.
        private NetworkFaultPlan faultPlan;
        private NetworkFaultPlan reliableFaultPlan;

        private sealed class ReliableFaultFloor
        {
            internal readonly float ReleaseAt;
            internal ReliableFaultFloor(float releaseAt) => ReleaseAt = releaseAt;
        }

        // Per peer, the release time of the last Steam-reliable packet held for it.
        private readonly Dictionary<ulong, ReliableFaultFloor> reliableFaultFloor =
            new Dictionary<ulong, ReliableFaultFloor>();

        // Held packets that Steam refused when they were due, per plan; their
        // senders had already been told they were sent.
        private long datagramRefusedWhenDue;
        private long reliableRefusedWhenDue;

        // A held packet keeps in its lane how it is sent and counted: the send
        // type, the Steam channel, whether it repeats an earlier attempt and its
        // traffic kind plus one (zero when unknown).
        private const int FaultLaneChannels = 256;
        private const int FaultLaneRepeated = 1 << 12;
        private const int FaultLaneKindShift = 13;

        /// <summary>Starts injecting the configured faults for a new session, or nothing.</summary>
        private void BeginFaultInjection(NetworkFaultSettings settings, ulong localSteamId)
        {
            EndFaultInjection();
            if (settings == null || !settings.IsActive)
                return;
            faultPlan = settings.CreatePlan(localSteamId);
            reliableFaultPlan = settings.CreateSteamReliablePlan(localSteamId);
            CoopMod.Logger.LogWarning(
                "[P2P] TESTING: injecting network faults into traffic to lobby members: " +
                settings.Describe() + " (fingerprint " + settings.Fingerprint + ")");
        }

        /// <summary>
        /// Stops injecting and forgets every held packet, after logging what the
        /// plans did this session, so a test run can be read from the log.
        /// </summary>
        private void EndFaultInjection()
        {
            NetworkFaultPlan plan = faultPlan;
            NetworkFaultPlan reliablePlan = reliableFaultPlan;
            long datagramsRefused = datagramRefusedWhenDue;
            long reliableRefused = reliableRefusedWhenDue;
            faultPlan = null;
            reliableFaultPlan = null;
            datagramRefusedWhenDue = 0;
            reliableRefusedWhenDue = 0;
            reliableFaultFloor.Clear();
            if (plan == null)
                return;
            CoopMod.Logger.LogWarning(
                "[P2P] TESTING: network faults injected this session: " +
                DescribeFaultCounters(plan, datagramsRefused, reliablePlan, reliableRefused));
            plan.Clear();
            reliablePlan?.Clear();
        }

        /// <summary>Forgets the held packets addressed to a released peer.</summary>
        private void DiscardFaultPackets(CSteamID peer)
        {
            faultPlan?.DiscardPeer(peer.m_SteamID);
            reliableFaultPlan?.DiscardPeer(peer.m_SteamID);
            reliableFaultFloor.Remove(peer.m_SteamID);
        }

        /// <summary>Sends the held packets that are due, on real time; called every frame.</summary>
        private void ReleaseDueFaultPackets()
        {
            float now = Time.realtimeSinceStartup;
            faultPlan?.Release(now, SendReleasedDatagram);
            reliableFaultPlan?.Release(now, SendReleasedReliable);
        }

        private static int FaultLane(EP2PSend sendType, int channel, int trafficKind, bool repeated) =>
            ((int)sendType & 0xF) | (channel << 4) | (repeated ? FaultLaneRepeated : 0) |
            ((trafficKind >= 0 && trafficKind < NetworkTrafficCounters.KindCount ? trafficKind + 1 : 0)
                << FaultLaneKindShift);

        private void SendReleasedDatagram(ulong peer, int lane, byte[] data)
        {
            if (!SendReleasedFaultPacket(peer, lane, data))
                datagramRefusedWhenDue++;
        }

        private void SendReleasedReliable(ulong peer, int lane, byte[] data)
        {
            if (!SendReleasedFaultPacket(peer, lane, data))
                reliableRefusedWhenDue++;
        }

        /// <summary>Sends one held packet as it was held; false when Steam refuses it.</summary>
        private bool SendReleasedFaultPacket(ulong peer, int lane, byte[] data)
        {
            var recipient = new CSteamID(peer);
            var sendType = (EP2PSend)(lane & 0xF);
            int channel = (lane >> 4) & (FaultLaneChannels - 1);
            int kind = (lane >> FaultLaneKindShift) - 1;
            if (kind < 0)
                kind = NetworkTrafficCounters.ClassifyWire(channel, data, data.Length);
            bool success = SteamNetworking.SendP2PPacket(recipient, data, (uint)data.Length, sendType, channel);
            Traffic.Record(peer, kind,
                success ? NetworkTrafficMetric.WireSent : NetworkTrafficMetric.WireRefused, data.Length);
            if ((lane & FaultLaneRepeated) != 0)
                Traffic.Record(peer, kind,
                    success ? NetworkTrafficMetric.RepeatSent : NetworkTrafficMetric.RepeatRefused, data.Length);
            if (!success)
                return false;
            sessionPeers.Add(peer);
            RecordPacketSent(data.Length);
            return true;
        }

        /// <summary>
        /// Applies the fault plans to one outbound packet. True when a plan
        /// decided its fate, lost, refused or held, with <paramref name="result"/>
        /// the value the send returns; false when the caller sends
        /// <paramref name="wire"/> now, which may be a corrupted copy, followed by
        /// one clean copy when <paramref name="duplicate"/> is set. The caller's
        /// buffer is never changed: a reliable sender retransmits from it. Only
        /// traffic to current lobby members, who joined with the same fault
        /// settings, is judged; an invite or a lobby-lookup reply to anyone else
        /// is sent as it is, except that a Steam-reliable packet still waits
        /// behind one held for the same peer.
        /// </summary>
        private bool TryApplyFault(CSteamID recipient, byte[] data, EP2PSend sendType, int channel,
            int faultOpcode, int trafficKind, bool repeated,
            Func<bool> isStillCurrent, Func<bool> isAdmissionCurrent,
            out bool result, out byte[] wire, out bool duplicate)
        {
            result = true;
            wire = data;
            duplicate = false;
            NetworkFaultPlan plan = faultPlan;
            if (plan == null || channel < 0 || channel >= FaultLaneChannels)
                return false;

            NetworkFaultPlan reliablePlan = reliableFaultPlan;
            Func<bool> admissionCurrent = () =>
                IsReliableSendCurrent(isStillCurrent, isAdmissionCurrent) &&
                ReferenceEquals(faultPlan, plan) &&
                ReferenceEquals(reliableFaultPlan, reliablePlan);

            int lane = FaultLane(sendType, channel, trafficKind, repeated);
            bool steamReliable = sendType == EP2PSend.k_EP2PSendReliable ||
                sendType == EP2PSend.k_EP2PSendReliableWithBuffering;
            bool currentLobbyMember = IsCurrentLobbyMember(recipient);
            // Membership lookup can run host callbacks. Refuse before any
            // decision, hold or corruption if it retired the admission owner.
            if (!admissionCurrent())
            {
                result = false;
                return true;
            }
            if (!currentLobbyMember)
                return steamReliable && TryApplySteamReliableFault(recipient.m_SteamID,
                    data, lane, faultOpcode, false, admissionCurrent, out result);
            if (steamReliable)
                return TryApplySteamReliableFault(recipient.m_SteamID, data, lane,
                    faultOpcode, true, admissionCurrent, out result);

            NetworkFaultChannel faultChannel = NetworkFaultPlan.Classify(false, data, data.Length, faultOpcode);
            NetworkFaultDecision decision = plan.Decide(faultChannel, data.Length, Time.realtimeSinceStartup);
            if (!admissionCurrent())
            {
                result = false;
                return true;
            }
            switch (decision.Action)
            {
                case NetworkFaultAction.Drop:
                    Traffic.Record(recipient.m_SteamID, trafficKind,
                        NetworkTrafficMetric.SimulatedDrop, data.Length);
                    return true;
                case NetworkFaultAction.RefuseSend:
                    result = false;
                    return true;
                case NetworkFaultAction.Hold:
                    // Publishing a simulated hold is the transport commit:
                    // after this point the sender consumes its queue head and
                    // the accepted frame must remain deliverable.
                    if (!admissionCurrent())
                    {
                        result = false;
                        return true;
                    }
                    plan.TryHold(recipient.m_SteamID, lane, data,
                        decision.ReleaseAt, decision.CorruptBitIndex);
                    if (decision.Duplicate)
                        plan.TryHold(recipient.m_SteamID, lane, data,
                            decision.ReleaseAt);
                    return true;
                default:
                    if (decision.CorruptBitIndex >= 0)
                    {
                        wire = (byte[])data.Clone();
                        NetworkFaultPlan.ApplyCorruption(wire, decision.CorruptBitIndex);
                    }
                    duplicate = decision.Duplicate;
                    return false;
            }
        }

        /// <summary>
        /// One Steam-reliable send: refused, held or sent now, and never ahead of
        /// an earlier reliable packet to the same peer that is still held. A
        /// decision that would lose it, or a hold the full queue cannot take, is
        /// reported as a refused send, so the sender keeps the packet and retries.
        /// A held packet has crossed the send commit boundary and stays accepted.
        /// A packet that is not <paramref name="judged"/>, to a player outside the
        /// lobby, only keeps that order.
        /// </summary>
        private bool TryApplySteamReliableFault(ulong peer, byte[] data, int lane, int faultOpcode,
            bool judged, Func<bool> admissionCurrent, out bool result)
        {
            result = true;
            NetworkFaultPlan plan = reliableFaultPlan;
            if (plan == null)
                return false;

            float now = Time.realtimeSinceStartup;
            bool waiting = reliableFaultFloor.TryGetValue(peer,
                out ReliableFaultFloor floorOwner);
            float floor = waiting ? floorOwner.ReleaseAt : 0f;
            if (waiting && floor <= now)
            {
                // Everything held for this peer is due: it leaves before this packet.
                plan.Release(now, SendReleasedReliable);
                // The release sink attempts the native send. That call can
                // reenter this manager and install a newer same-peer floor, or
                // replace the plan. Retire only the exact floor observed above.
                if (!ReferenceEquals(reliableFaultPlan, plan) ||
                    !admissionCurrent())
                {
                    result = false;
                    return true;
                }
                if (reliableFaultFloor.TryGetValue(peer,
                        out ReliableFaultFloor currentFloor))
                {
                    if (ReferenceEquals(currentFloor, floorOwner))
                    {
                        reliableFaultFloor.Remove(peer);
                        waiting = false;
                    }
                    else
                    {
                        floorOwner = currentFloor;
                        floor = currentFloor.ReleaseAt;
                        waiting = true;
                    }
                }
                else
                {
                    waiting = false;
                }
            }

            float releaseAt;
            if (!judged)
            {
                if (!waiting)
                    return false;
                releaseAt = floor;
            }
            else
            {
                NetworkFaultChannel channel = NetworkFaultPlan.Classify(true, data, data.Length, faultOpcode);
                NetworkFaultDecision decision = plan.Decide(channel, data.Length, now);
                if (decision.Action == NetworkFaultAction.Pass)
                {
                    if (!waiting)
                        return false;
                    releaseAt = floor;
                }
                else if (decision.Action == NetworkFaultAction.Hold)
                {
                    releaseAt = waiting && floor > decision.ReleaseAt ? floor : decision.ReleaseAt;
                }
                else
                {
                    result = false;
                    return true;
                }
            }

            // The final liveness callback may reenter this reliable lane and
            // publish a newer same-peer hold. Snapshot the floor before the
            // callback, then passively prove it is unchanged before committing
            // this packet or replacing that floor.
            bool expectedFloorExists = reliableFaultFloor.TryGetValue(peer,
                out ReliableFaultFloor expectedFloorOwner);
            if (expectedFloorExists != waiting ||
                (waiting && !ReferenceEquals(expectedFloorOwner, floorOwner)) ||
                !admissionCurrent())
            {
                result = false;
                return true;
            }
            bool currentFloorExists = reliableFaultFloor.TryGetValue(peer,
                out ReliableFaultFloor currentFloorOwner);
            if (!ReferenceEquals(reliableFaultPlan, plan) ||
                currentFloorExists != expectedFloorExists ||
                (currentFloorExists &&
                    !ReferenceEquals(currentFloorOwner, expectedFloorOwner)))
            {
                result = false;
                return true;
            }
            if (!plan.TryHold(peer, lane, data, releaseAt,
                    corruptBitIndex: -1))
            {
                result = false;
                return true;
            }
            reliableFaultFloor[peer] = new ReliableFaultFloor(releaseAt);
            return true;
        }

        /// <summary>
        /// One line with every counter: each datagram channel's decisions and the
        /// datagram queue, then the same for Steam's reliable sends when that plan
        /// exists. In a queue, heldAtEnd counts the packets still waiting, which
        /// the end of the session loses, and refusedWhenDue the held packets Steam
        /// refused when they were due.
        /// </summary>
        internal static string DescribeFaultCounters(NetworkFaultPlan plan, long datagramsRefusedWhenDue,
            NetworkFaultPlan reliablePlan, long reliableRefusedWhenDue)
        {
            var text = new StringBuilder();
            AppendFaultCounters(text, "unreliable", plan.GetCounters(NetworkFaultChannel.Unreliable));
            AppendFaultCounters(text, " reliable", plan.GetCounters(NetworkFaultChannel.ReliableControl));
            AppendFaultCounters(text, " bulk", plan.GetCounters(NetworkFaultChannel.BulkTransfer));
            AppendQueueCounters(text, " queue", plan, datagramsRefusedWhenDue);
            if (reliablePlan != null)
            {
                AppendFaultCounters(text, " steamReliable",
                    reliablePlan.GetCounters(NetworkFaultChannel.ReliableControl));
                AppendFaultCounters(text, " steamBulk", reliablePlan.GetCounters(NetworkFaultChannel.BulkTransfer));
                AppendQueueCounters(text, " steamQueue", reliablePlan, reliableRefusedWhenDue);
            }
            return text.ToString();
        }

        private static void AppendFaultCounters(StringBuilder text, string name, NetworkFaultCounters counters)
        {
            text.Append(name).Append("[decided=").Append(Count(counters.Decided))
                .Append(" passed=").Append(Count(counters.Passed))
                .Append(" held=").Append(Count(counters.Held))
                .Append(" dropped=").Append(Count(counters.Dropped))
                .Append(" refused=").Append(Count(counters.Refused))
                .Append(" duplicated=").Append(Count(counters.Duplicated))
                .Append(" corrupted=").Append(Count(counters.Corrupted))
                .Append(" reordered=").Append(Count(counters.Reordered))
                .Append(" bwDeferred=").Append(Count(counters.BandwidthDeferred))
                .Append(" bwRejected=").Append(Count(counters.BandwidthRejected))
                .Append(" bwOversized=").Append(Count(counters.BandwidthOversized))
                .Append(" bwDuplicatesSkipped=").Append(Count(counters.BandwidthDuplicatesSkipped))
                .Append(']');
        }

        private static void AppendQueueCounters(StringBuilder text, string name, NetworkFaultPlan plan,
            long refusedWhenDue)
        {
            text.Append(name).Append("[heldAtEnd=").Append(Count(plan.HeldPackets))
                .Append(" holdDrops=").Append(Count(plan.HoldDrops))
                .Append(" released=").Append(Count(plan.ReleasedPackets))
                .Append(" discarded=").Append(Count(plan.DiscardedPackets))
                .Append(" refusedWhenDue=").Append(Count(refusedWhenDue)).Append(']');
        }

        private static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
