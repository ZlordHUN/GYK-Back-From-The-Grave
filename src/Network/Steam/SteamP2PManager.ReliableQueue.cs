using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private sealed class QueuedReliablePacket
        {
            public CSteamID Recipient;
            public byte[] Data;
            public int Channel;
            public object NativeFragmentToken = null;
            public Func<bool> IsStillCurrent = null;
            public int NativeFragmentIndex;
            public float NativeFragmentStartedAt;
            public bool NativeFragmentStarted;
            public bool NativeFragmentAbort;
            public byte[] NativeFragmentAbortData;
            // Measurement only (NativeReliableQueueProbe): nothing decides on them.
            public float EnqueuedAt;
            public int ProbeClass;
            public bool ProbeHandedOver;
            public bool ProbeCompleted;
        }

        /// <summary>
        /// The opcode of the message a native fragment was cut from, for a
        /// developer fault plan: a fragment's own bytes do not name it. A whole
        /// message or an abort frame is classified by its own bytes.
        /// </summary>
        private static int QueuedPacketFaultOpcode(QueuedReliablePacket packet) =>
            packet.NativeFragmentToken != null && !packet.NativeFragmentAbort
                ? NetworkFaultPlan.LogicalOpcode(packet.Data, packet.Data.Length)
                : NetworkFaultPlan.NoOpcode;

        private sealed class ReliablePeerQueue
        {
            public CSteamID Recipient;
            public readonly Queue<QueuedReliablePacket> Packets =
                new Queue<QueuedReliablePacket>();
            public long Bytes;
            public float NextRetryAt;
            public bool Active = true;
        }

        private const int MaxReliableSendsPerSecond = 30;
        private const int MaxQueuedReliablePackets = 4000;
        private const int MaxQueuedReliablePacketsPerPeer = 1024;
        private const int MaxQueuedReliablePacketBytes =
            WorldApplicationTransportLimits.MaxReliableMessageBytes;
        private const long MaxQueuedReliableBytes = 64L * 1024L * 1024L;
        private const long MaxQueuedReliableBytesPerPeer = 16L * 1024L * 1024L;
        private const float ReliableQueueFullWarningIntervalSeconds = 1f;
        private const float ReliableQueueRetryDelaySeconds = 0.25f;
        private const float NativeFragmentQueueLifetimeSeconds = 60f;
        private const float NativeQueueProbeLogIntervalSeconds = 30f;
        private const float NativeQueueProbeSampleIntervalSeconds = 1f;

        private readonly Dictionary<ulong, ReliablePeerQueue> reliableQueuesByPeer =
            new Dictionary<ulong, ReliablePeerQueue>();
        private readonly Queue<ReliablePeerQueue> reliablePeerQueueRing =
            new Queue<ReliablePeerQueue>();
        private object reliableQueueSession = new object();
        private float reliableRateWindowStart;
        private int reliableSentThisWindow;
        private int queuedReliablePacketCount;
        private long queuedReliableByteCount;

        // The measurement of this queue (see NativeReliableQueueProbe). It only
        // counts: nothing below reads it back to decide an order, a delay or an
        // admission, and no call into it re-enters the queue. A null probe is a
        // queue that is not measured and behaves identically.
        private NativeReliableQueueProbe nativeQueueProbe =
            new NativeReliableQueueProbe();
        private float nextNativeQueueLogAt = -1f;
        private long nativeQueueLoggedEvents;
        private float nextNativeQueueSampleAt = -1f;
        private float nativeQueueCapWindowStart = -1f;

        /// <summary>
        /// Reads what Steam holds for each queued peer. It runs about once a
        /// second while frames are queued, may only read the queue and report to
        /// the probe, and is implemented where Steam can be called.
        /// </summary>
        partial void SampleNativeQueueSteamState(float now);

        /// <summary>Writes one line of the probe to the log.</summary>
        partial void WriteNativeQueueProbeLine(string line);

        private void CancelReliablePeerQueue(ReliablePeerQueue peerQueue)
        {
            if (peerQueue == null || !peerQueue.Active ||
                !reliableQueuesByPeer.TryGetValue(
                    peerQueue.Recipient.m_SteamID,
                    out ReliablePeerQueue current) ||
                !ReferenceEquals(current, peerQueue))
                return;

            peerQueue.Active = false;
            reliableQueuesByPeer.Remove(peerQueue.Recipient.m_SteamID);
            foreach (QueuedReliablePacket cancelled in peerQueue.Packets)
                NoteNativeQueuePacketLeft(cancelled);
            queuedReliablePacketCount -= peerQueue.Packets.Count;
            queuedReliableByteCount -= peerQueue.Bytes;
            peerQueue.Packets.Clear();
            peerQueue.Bytes = 0L;
        }

        private void ClearReliableQueues()
        {
            reliableQueueSession = new object();
            foreach (ReliablePeerQueue peerQueue in
                     reliableQueuesByPeer.Values)
            {
                peerQueue.Active = false;
                foreach (QueuedReliablePacket cleared in peerQueue.Packets)
                    NoteNativeQueuePacketLeft(cleared);
                peerQueue.Packets.Clear();
                peerQueue.Bytes = 0L;
            }

            reliableQueuesByPeer.Clear();
            reliablePeerQueueRing.Clear();
            queuedReliablePacketCount = 0;
            queuedReliableByteCount = 0L;
            EndNativeQueueProbeSession();
        }

        /// <summary>
        /// The probe's lines: one when a queue session ends (with what it counted),
        /// and one every 30 seconds, queue or no queue, for as long as something new
        /// was counted since the last line. The Steam reading runs about once a
        /// second while frames are queued.
        /// </summary>
        private void TickNativeQueueProbe()
        {
            if (nativeQueueProbe == null)
                return;

            float now = Time.realtimeSinceStartup;
            if (queuedReliablePacketCount <= 0)
            {
                nextNativeQueueSampleAt = -1f;
            }
            else if (now >= nextNativeQueueSampleAt)
            {
                nextNativeQueueSampleAt = now + NativeQueueProbeSampleIntervalSeconds;
                try { SampleNativeQueueSteamState(now); }
                catch (Exception) { /* A measurement never breaks the queue. */ }
            }

            if (nativeQueueProbe.Events == nativeQueueLoggedEvents)
            {
                nextNativeQueueLogAt = -1f;
                return;
            }
            if (nextNativeQueueLogAt < 0f)
                nextNativeQueueLogAt = now + NativeQueueProbeLogIntervalSeconds;
            else if (now >= nextNativeQueueLogAt)
            {
                nextNativeQueueLogAt = now + NativeQueueProbeLogIntervalSeconds;
                nativeQueueLoggedEvents = nativeQueueProbe.Events;
                EmitNativeQueueProbeLine();
            }
        }

        private void EmitNativeQueueProbeLine()
        {
            try { WriteNativeQueueProbeLine(nativeQueueProbe.Describe()); }
            catch (Exception) { /* A measurement never breaks the queue. */ }
        }

        private void EndNativeQueueProbeSession()
        {
            if (nativeQueueProbe == null)
                return;
            if (nativeQueueProbe.HasActivity)
                EmitNativeQueueProbeLine();
            nativeQueueProbe.Reset();
            nativeQueueLoggedEvents = 0L;
            nextNativeQueueLogAt = -1f;
            nextNativeQueueSampleAt = -1f;
            nativeQueueCapWindowStart = -1f;
        }

        // A frame leaves the queue completed only when all of it was handed to
        // Steam; every other way out (stale, revoked, aborted, cancelled with its
        // peer, cleared with the queue) is a cancellation.
        private void NoteNativeQueuePacketLeft(QueuedReliablePacket packet)
        {
            if (nativeQueueProbe == null || packet == null)
                return;
            nativeQueueProbe.OnLeft(packet.ProbeClass,
                packet.Data == null ? 0L : packet.Data.Length,
                packet.ProbeCompleted && !packet.NativeFragmentAbort);
        }

        private void NoteNativeQueueSent(QueuedReliablePacket packet,
            int wireBytes, float now)
        {
            if (nativeQueueProbe == null || packet == null)
                return;
            float firstDataWait = -1f;
            if (!packet.ProbeHandedOver && !packet.NativeFragmentAbort)
                firstDataWait = Math.Max(0f, now - packet.EnqueuedAt);
            packet.ProbeHandedOver = true;
            if (packet.NativeFragmentToken == null && !packet.NativeFragmentAbort)
                packet.ProbeCompleted = true;
            nativeQueueProbe.OnSent(packet.ProbeClass, wireBytes, now,
                firstDataWait);
        }

        private void NoteNativeQueueSendRefused(QueuedReliablePacket packet,
            int wireBytes)
        {
            if (nativeQueueProbe == null || packet == null)
                return;
            nativeQueueProbe.OnSendRefused(packet.ProbeClass, wireBytes);
        }

        private void NoteNativeQueueDrainStoppedByCap()
        {
            if (nativeQueueProbe == null || queuedReliablePacketCount <= 0)
                return;
            bool firstInWindow =
                nativeQueueCapWindowStart != reliableRateWindowStart;
            nativeQueueCapWindowStart = reliableRateWindowStart;
            nativeQueueProbe.OnDrainStoppedByCap(firstInWindow);
        }

        /// <summary>
        /// A frame the queue refused to admit. It is counted with the frames the
        /// queue already counts as dropped.
        /// </summary>
        private void CountReliableAdmissionRefusal(byte[] data, int channel)
        {
            reliableDroppedPackets++;
            if (nativeQueueProbe == null)
                return;
            nativeQueueProbe.OnRefused(
                NativeReliableQueueProbe.ClassOf(channel, data),
                data == null ? 0L : data.Length);
        }

        private void CompactReliablePeerQueueRing()
        {
            int count = reliablePeerQueueRing.Count;
            for (int i = 0; i < count; i++)
            {
                ReliablePeerQueue peerQueue =
                    reliablePeerQueueRing.Dequeue();
                if (peerQueue.Active && peerQueue.Packets.Count > 0)
                    reliablePeerQueueRing.Enqueue(peerQueue);
            }
        }

        private void RemoveQueuedReliablePacketsFor(CSteamID peer)
        {
            ReliablePeerQueue peerQueue;
            if (reliableQueuesByPeer.TryGetValue(
                    peer.m_SteamID,
                    out peerQueue))
            {
                CancelReliablePeerQueue(peerQueue);
                CompactReliablePeerQueueRing();
            }
        }

        private void ResetReliableRateWindowIfNeeded()
        {
            float now = Time.realtimeSinceStartup;
            if (reliableRateWindowStart <= 0f || now - reliableRateWindowStart >= 1f)
            {
                reliableRateWindowStart = now;
                reliableSentThisWindow = 0;
            }
        }

        private bool EnqueueReliable(CSteamID recipientID, byte[] data,
            int channel, Func<bool> isStillCurrent = null,
            Func<bool> isAdmissionCurrent = null)
        {
            object enqueueSession = reliableQueueSession;
            ulong peerId = recipientID.m_SteamID;
            reliableQueuesByPeer.TryGetValue(peerId,
                out ReliablePeerQueue expectedPeerQueue);
            int expectedPeerCount = expectedPeerQueue?.Packets.Count ?? 0;
            long expectedPeerBytes = expectedPeerQueue?.Bytes ?? 0L;
            QueuedReliablePacket expectedPeerHead = expectedPeerCount > 0
                ? expectedPeerQueue.Packets.Peek() : null;
            Func<bool> sendCurrent = () =>
                EvaluateReliableSendGuard(isStillCurrent) &&
                EvaluateReliableSendGuard(isAdmissionCurrent);
            bool rejected = data == null || data.Length == 0 ||
                data.Length > MaxQueuedReliablePacketBytes;
            if (!rejected)
            {
                bool isMember = IsCurrentLobbyMember(recipientID);
                // Membership can run arbitrary host callbacks. Never publish into
                // a replacement queue session using references captured before it.
                if (!ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead) || !sendCurrent())
                    return false;
                rejected = !isMember;
            }

            ReliablePeerQueue peerQueue = null;
            int peerPacketCount = 0;
            long peerByteCount = 0L;
            if (!rejected)
            {
                reliableQueuesByPeer.TryGetValue(peerId, out peerQueue);
                peerPacketCount = peerQueue?.Packets.Count ?? 0;
                peerByteCount = peerQueue?.Bytes ?? 0L;
                rejected = queuedReliablePacketCount >= MaxQueuedReliablePackets ||
                    peerPacketCount >= MaxQueuedReliablePacketsPerPeer ||
                    queuedReliableByteCount > MaxQueuedReliableBytes - data.Length ||
                    peerByteCount > MaxQueuedReliableBytesPerPeer - data.Length;
            }
            if (rejected)
            {
                CountReliableAdmissionRefusal(data, channel);
                float now = Time.realtimeSinceStartup;
                if (now >= nextReliableQueueFullWarningAt)
                {
                    string suppressed = suppressedReliableQueueFullWarnings > 0
                        ? $", suppressed={suppressedReliableQueueFullWarnings}" : "";
                    int byteCount = data?.Length ?? 0;
                    SetLastNetworkError(
                        $"Reliable queue rejected {byteCount} byte packet " +
                        $"(total={queuedReliablePacketCount}/{queuedReliableByteCount}, " +
                        $"peer={peerPacketCount}/{peerByteCount})");
                    CoopMod.Logger.LogWarning(
                        $"[P2P] Reliable queue rejected {byteCount} byte packet " +
                        $"to {recipientID} (total={queuedReliablePacketCount}/" +
                        $"{queuedReliableByteCount}, peer={peerPacketCount}/" +
                        $"{peerByteCount}){suppressed}");
                    suppressedReliableQueueFullWarnings = 0;
                    nextReliableQueueFullWarningAt = now +
                        ReliableQueueFullWarningIntervalSeconds;
                }
                else
                {
                    suppressedReliableQueueFullWarnings++;
                }
                return false;
            }

            byte[] copy = (byte[])data.Clone();
            object nativeFragmentToken = null;
            if (copy.Length >
                WorldApplicationTransportLimits.MaxNativeReliablePacketBytes)
            {
                if (Reliable == null ||
                    !Reliable.TryCaptureNativeFragmentSendToken(recipientID,
                        copy, channel, sendCurrent,
                        out nativeFragmentToken) ||
                    nativeFragmentToken == null ||
                    !ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                bool stillMember = IsCurrentLobbyMember(recipientID);
                if (!ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !stillMember || !sendCurrent() ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                bool callerCurrent = sendCurrent();
                if (!ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !callerCurrent ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                bool preparedCurrent = IsPreparedWorldApplicationPayloadCurrent(copy);
                if (!ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !preparedCurrent || !sendCurrent() ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                bool tokenCurrent = Reliable.IsNativeFragmentSendTokenCurrent(
                    nativeFragmentToken, copy, sendCurrent);
                if (!ReferenceEquals(enqueueSession, reliableQueueSession) ||
                    !tokenCurrent ||
                    !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                // All callbacks are complete. Re-read the intended owner's queue
                // and accounting immediately before committing the message id.
                reliableQueuesByPeer.TryGetValue(peerId, out peerQueue);
                int currentPeerPackets = peerQueue?.Packets.Count ?? 0;
                long currentPeerBytes = peerQueue?.Bytes ?? 0L;
                if (!IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                        expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                        expectedPeerHead) ||
                    queuedReliablePacketCount >= MaxQueuedReliablePackets ||
                    currentPeerPackets >= MaxQueuedReliablePacketsPerPeer ||
                    queuedReliableByteCount > MaxQueuedReliableBytes - copy.Length ||
                    currentPeerBytes > MaxQueuedReliableBytesPerPeer - copy.Length)
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }

                if (!Reliable.CommitNativeFragmentSendToken(nativeFragmentToken,
                        copy) ||
                    !ReferenceEquals(enqueueSession, reliableQueueSession))
                {
                    CountReliableAdmissionRefusal(data, channel);
                    return false;
                }
            }

            if (!ReferenceEquals(enqueueSession, reliableQueueSession))
                return false;
            // Caller predicates can clear/replace this queue, or enqueue a
            // successor reentrantly while returning true. The exact original
            // per-peer owner/head must still be the queue we are extending.
            if ((nativeFragmentToken == null && !sendCurrent()) ||
                !IsReliableQueueSnapshotCurrent(peerId, enqueueSession,
                    expectedPeerQueue, expectedPeerCount, expectedPeerBytes,
                    expectedPeerHead))
                return false;
            if (queuedReliablePacketCount >= MaxQueuedReliablePackets ||
                queuedReliableByteCount > MaxQueuedReliableBytes - copy.Length ||
                (expectedPeerQueue?.Packets.Count ?? 0) >=
                    MaxQueuedReliablePacketsPerPeer ||
                (expectedPeerQueue?.Bytes ?? 0L) >
                    MaxQueuedReliableBytesPerPeer - copy.Length)
                return false;

            // A reentrant same-session enqueue may have created or replaced the
            // peer queue during a caller callback. Resolve the live owner again.
            peerQueue = expectedPeerQueue;

            if (peerQueue == null)
            {
                peerQueue = new ReliablePeerQueue { Recipient = recipientID };
                reliableQueuesByPeer.Add(peerId, peerQueue);
                reliablePeerQueueRing.Enqueue(peerQueue);
            }

            var admitted = new QueuedReliablePacket
            {
                Recipient = recipientID,
                Data = copy,
                Channel = channel,
                NativeFragmentToken = nativeFragmentToken,
                // The pending-queue head belongs only to the admission step.
                // Retain the caller's lifetime predicate after that head has
                // been consumed into this native backpressure queue.
                IsStillCurrent = isStillCurrent,
                EnqueuedAt = Time.realtimeSinceStartup,
                ProbeClass = nativeQueueProbe == null ? 0 :
                    NativeReliableQueueProbe.ClassOf(channel, copy)
            };
            peerQueue.Packets.Enqueue(admitted);
            peerQueue.Bytes += copy.Length;
            queuedReliablePacketCount++;
            queuedReliableByteCount += copy.Length;
            nativeQueueProbe?.OnAdmitted(admitted.ProbeClass, copy.Length,
                queuedReliablePacketCount, queuedReliableByteCount,
                peerQueue.Packets.Count, peerQueue.Bytes);
            return true;
        }

        private bool IsReliableQueueSnapshotCurrent(ulong peerId,
            object session, ReliablePeerQueue expectedPeerQueue,
            int expectedCount, long expectedBytes,
            QueuedReliablePacket expectedHead)
        {
            if (!ReferenceEquals(reliableQueueSession, session)) return false;
            if (expectedPeerQueue == null)
                return !reliableQueuesByPeer.ContainsKey(peerId) &&
                    expectedCount == 0 && expectedBytes == 0L &&
                    expectedHead == null;
            return IsReliableQueueOwnerCurrent(expectedPeerQueue, peerId,
                    session) && expectedPeerQueue.Packets.Count == expectedCount &&
                expectedPeerQueue.Bytes == expectedBytes &&
                (expectedCount == 0 ? expectedHead == null :
                    ReferenceEquals(expectedPeerQueue.Packets.Peek(),
                        expectedHead));
        }

        private void DrainReliableQueue()
        {
            TickNativeQueueProbe();
            object drainSession = reliableQueueSession;
            ResetReliableRateWindowIfNeeded();
            if (reliableSentThisWindow >= MaxReliableSendsPerSecond)
            {
                NoteNativeQueueDrainStoppedByCap();
                return;
            }

            float now = Time.realtimeSinceStartup;
            bool sentInRound;
            do
            {
                sentInRound = false;
                int peersAtRoundStart = reliablePeerQueueRing.Count;
                for (int i = 0;
                     i < peersAtRoundStart &&
                     reliableSentThisWindow < MaxReliableSendsPerSecond;
                     i++)
                {
                    ReliablePeerQueue peerQueue = reliablePeerQueueRing.Dequeue();
                    if (!peerQueue.Active)
                        continue;

                    ulong peerId = peerQueue.Recipient.m_SteamID;
                    if (!IsReliableQueueOwnerCurrent(peerQueue, peerId,
                            drainSession))
                        return;
                    bool isMember = IsCurrentLobbyMember(peerQueue.Recipient);
                    if (!IsReliableQueueOwnerCurrent(peerQueue, peerId,
                            drainSession))
                        return;
                    if (peerQueue.Packets.Count == 0 || !isMember)
                    {
                        CancelReliablePeerQueue(peerQueue);
                        continue;
                    }

                    QueuedReliablePacket packet = peerQueue.Packets.Peek();
                    // A queued frame keeps its caller's exact lifetime. Fragment
                    // packets evaluate the same predicate through their native
                    // token so a partial transfer still emits its abort frame.
                    if (packet.NativeFragmentToken == null &&
                        !EvaluateReliableSendGuard(packet.IsStillCurrent))
                    {
                        if (!RemoveReliableQueueHead(peerQueue, packet,
                                peerId, drainSession))
                            return;
                        sentInRound = true;
                        if (!ScheduleOrRetireReliablePeerQueue(peerQueue,
                                peerId, drainSession))
                            return;
                        continue;
                    }
                    if (!IsReliableQueueHeadCurrent(peerQueue, packet, peerId,
                            drainSession))
                        return;
                    if (!packet.NativeFragmentAbort &&
                        IsPermanentlyStaleWorldGenerationPacket(packet.Data))
                    {
                        if (packet.NativeFragmentToken != null && Reliable != null &&
                            Reliable.TryBuildNativeFragmentAbort(
                                packet.NativeFragmentToken, packet.Data,
                                out byte[] abortData))
                        {
                            packet.NativeFragmentAbort = true;
                            packet.NativeFragmentAbortData = abortData;
                            packet.NativeFragmentStartedAt = 0f;
                            packet.NativeFragmentStarted = false;
                            CoopMod.Logger.LogWarning(
                                "[P2P] Retiring an obsolete native-fragment " +
                                "message before its queued control tail.");
                        }
                        else
                        {
                            if (!RemoveReliableQueueHead(peerQueue, packet,
                                    peerId, drainSession))
                                return;
                            sentInRound = true;
                            if (!ScheduleOrRetireReliablePeerQueue(peerQueue,
                                    peerId, drainSession))
                                return;
                            continue;
                        }
                    }
                    bool outboundAllowed = packet.NativeFragmentAbort ||
                        IsCurrentLobbyOutboundPacketAllowed(
                            packet.Recipient, packet.Data,
                            currentLobbyMember: true);
                    if (!IsReliableQueueHeadCurrent(peerQueue, packet, peerId,
                            drainSession))
                        return;
                    if (!outboundAllowed)
                    {
                        CancelReliablePeerQueue(peerQueue);
                        continue;
                    }

                    if (now < peerQueue.NextRetryAt)
                    {
                        reliablePeerQueueRing.Enqueue(peerQueue);
                        continue;
                    }

                    byte[] sendData = packet.Data;
                    if (packet.NativeFragmentToken != null)
                    {
                        if (packet.NativeFragmentAbort)
                        {
                            sendData = packet.NativeFragmentAbortData;
                        }
                        else
                        {
                            if (!packet.NativeFragmentStarted)
                            {
                                packet.NativeFragmentStarted = true;
                                packet.NativeFragmentStartedAt = now;
                            }

                            bool timedOut = now - packet.NativeFragmentStartedAt >=
                                NativeFragmentQueueLifetimeSeconds;
                            bool current = !timedOut && Reliable != null &&
                                Reliable.IsNativeFragmentSendTokenCurrent(
                                    packet.NativeFragmentToken, packet.Data,
                                    packet.IsStillCurrent);
                            if (!current || !Reliable.TryBuildNativeFragment(
                                    packet.NativeFragmentToken, packet.Data,
                                    packet.NativeFragmentIndex, out sendData))
                            {
                                if (Reliable != null &&
                                    Reliable.TryBuildNativeFragmentAbort(
                                        packet.NativeFragmentToken, packet.Data,
                                        out byte[] abortData))
                                {
                                    packet.NativeFragmentAbort = true;
                                    packet.NativeFragmentAbortData = abortData;
                                    sendData = abortData;
                                    if (timedOut)
                                        NetworkDiagnostics.RecordError("RNET",
                                            "native reliable fragment delivery expired before completion");
                                }
                                else
                                {
                                    if (!RemoveReliableQueueHead(peerQueue,
                                            packet, peerId, drainSession))
                                        return;
                                    sentInRound = true;
                                    if (!ScheduleOrRetireReliablePeerQueue(
                                            peerQueue, peerId, drainSession))
                                        return;
                                    continue;
                                }
                            }
                        }
                    }

                    if (!IsReliableQueueHeadCurrent(peerQueue, packet, peerId,
                            drainSession))
                        return;

                    Func<bool> sendGuard = () =>
                    {
                        if (!IsReliableQueueHeadCurrent(peerQueue, packet,
                                peerId, drainSession))
                            return false;
                        if (packet.NativeFragmentAbort)
                            return true;
                        if (packet.NativeFragmentToken == null)
                        {
                            return EvaluateReliableSendGuard(packet.IsStillCurrent) &&
                                IsReliableQueueHeadCurrent(peerQueue, packet,
                                    peerId, drainSession);
                        }
                        return Reliable != null &&
                            Reliable.IsNativeFragmentSendTokenCurrent(
                                packet.NativeFragmentToken, packet.Data,
                                packet.IsStillCurrent) &&
                            IsReliableQueueHeadCurrent(peerQueue, packet,
                                peerId, drainSession);
                    };
                    if (!EvaluateReliableSendGuard(sendGuard))
                    {
                        if (!IsReliableQueueHeadCurrent(peerQueue, packet,
                                peerId, drainSession))
                            return;
                        if (packet.NativeFragmentToken != null &&
                            !packet.NativeFragmentAbort && Reliable != null &&
                            Reliable.TryBuildNativeFragmentAbort(
                                packet.NativeFragmentToken, packet.Data,
                                out byte[] revokedAbortData))
                        {
                            packet.NativeFragmentAbort = true;
                            packet.NativeFragmentAbortData = revokedAbortData;
                            packet.NativeFragmentStartedAt = 0f;
                            packet.NativeFragmentStarted = false;
                            sendData = revokedAbortData;
                            sendGuard = () => IsReliableQueueHeadCurrent(
                                peerQueue, packet, peerId, drainSession);
                        }
                        else if (packet.NativeFragmentToken == null)
                        {
                            if (!RemoveReliableQueueHead(peerQueue, packet,
                                    peerId, drainSession) ||
                                !ScheduleOrRetireReliablePeerQueue(peerQueue,
                                    peerId, drainSession))
                                return;
                            sentInRound = true;
                            continue;
                        }
                        else
                        {
                            if (!RemoveReliableQueueHead(peerQueue, packet,
                                    peerId, drainSession) ||
                                !ScheduleOrRetireReliablePeerQueue(peerQueue,
                                    peerId, drainSession))
                                return;
                            sentInRound = true;
                            continue;
                        }
                    }

                    bool accepted = SendBinaryImmediate(packet.Recipient,
                        sendData, EP2PSend.k_EP2PSendReliable, packet.Channel,
                        -1, false, QueuedPacketFaultOpcode(packet),
                        packet.NativeFragmentAbort ? null : packet.IsStillCurrent,
                        sendGuard);
                    if (!IsReliableQueueHeadCurrent(peerQueue, packet, peerId,
                            drainSession))
                        return;
                    if (accepted)
                    {
                        peerQueue.NextRetryAt = 0f;
                        reliableSentThisWindow++;
                        sentInRound = true;
                        NoteNativeQueueSent(packet, sendData.Length, now);

                        if (packet.NativeFragmentToken == null ||
                            packet.NativeFragmentAbort)
                        {
                            if (!RemoveReliableQueueHead(peerQueue, packet,
                                    peerId, drainSession))
                                return;
                        }
                        else
                        {
                            packet.NativeFragmentIndex++;
                            bool currentAfterSend = Reliable != null &&
                                Reliable.IsNativeFragmentSendTokenCurrent(
                                    packet.NativeFragmentToken, packet.Data,
                                    packet.IsStillCurrent);
                            int fragmentCount = Reliable == null ? 0 :
                                Reliable.GetNativeFragmentCount(
                                    packet.NativeFragmentToken);
                            packet.ProbeCompleted = currentAfterSend &&
                                fragmentCount > 0 &&
                                packet.NativeFragmentIndex >= fragmentCount;
                            if (!currentAfterSend || fragmentCount == 0 ||
                                packet.NativeFragmentIndex >= fragmentCount)
                            {
                                if (!currentAfterSend && Reliable != null &&
                                    Reliable.TryBuildNativeFragmentAbort(
                                        packet.NativeFragmentToken, packet.Data,
                                        out byte[] abortData))
                                {
                                    packet.NativeFragmentAbort = true;
                                    packet.NativeFragmentAbortData = abortData;
                                }
                                else
                                {
                                    if (!RemoveReliableQueueHead(peerQueue,
                                            packet, peerId, drainSession))
                                        return;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (!packet.NativeFragmentAbort &&
                            !EvaluateReliableSendGuard(sendGuard))
                        {
                            if (!IsReliableQueueHeadCurrent(peerQueue, packet,
                                    peerId, drainSession))
                                return;
                            if (packet.NativeFragmentToken == null)
                            {
                                if (!RemoveReliableQueueHead(peerQueue, packet,
                                        peerId, drainSession) ||
                                    !ScheduleOrRetireReliablePeerQueue(peerQueue,
                                        peerId, drainSession))
                                    return;
                                sentInRound = true;
                                continue;
                            }
                            if (Reliable != null &&
                                Reliable.TryBuildNativeFragmentAbort(
                                    packet.NativeFragmentToken, packet.Data,
                                    out byte[] sendFailureAbortData))
                            {
                                packet.NativeFragmentAbort = true;
                                packet.NativeFragmentAbortData = sendFailureAbortData;
                                packet.NativeFragmentStartedAt = 0f;
                                packet.NativeFragmentStarted = false;
                                peerQueue.NextRetryAt = 0f;
                                if (!ScheduleOrRetireReliablePeerQueue(peerQueue,
                                        peerId, drainSession))
                                    return;
                                continue;
                            }
                        }
                        NoteNativeQueueSendRefused(packet, sendData.Length);
                        peerQueue.NextRetryAt =
                            now + ReliableQueueRetryDelaySeconds;
                    }

                    if (!ScheduleOrRetireReliablePeerQueue(peerQueue,
                            peerId, drainSession))
                        return;
                }
            }
            while (sentInRound &&
                   reliableSentThisWindow < MaxReliableSendsPerSecond &&
                   reliablePeerQueueRing.Count > 0);

            if (ReferenceEquals(drainSession, reliableQueueSession))
            {
                CompactReliablePeerQueueRing();
                if (reliableSentThisWindow >= MaxReliableSendsPerSecond)
                    NoteNativeQueueDrainStoppedByCap();
            }
        }

        private bool IsReliableQueueOwnerCurrent(ReliablePeerQueue peerQueue,
            ulong peerId, object session)
        {
            return ReferenceEquals(reliableQueueSession, session) &&
                peerQueue != null && peerQueue.Active &&
                peerQueue.Recipient.m_SteamID == peerId &&
                reliableQueuesByPeer.TryGetValue(peerId,
                    out ReliablePeerQueue current) &&
                ReferenceEquals(current, peerQueue);
        }

        private bool IsReliableQueueHeadCurrent(ReliablePeerQueue peerQueue,
            QueuedReliablePacket packet, ulong peerId, object session)
        {
            return IsReliableQueueOwnerCurrent(peerQueue, peerId, session) &&
                packet != null && peerQueue.Packets.Count > 0 &&
                ReferenceEquals(peerQueue.Packets.Peek(), packet);
        }

        private bool RemoveReliableQueueHead(ReliablePeerQueue peerQueue,
            QueuedReliablePacket expected, ulong peerId, object session)
        {
            if (expected == null ||
                !IsReliableQueueOwnerCurrent(peerQueue, peerId, session) ||
                peerQueue.Packets.Count == 0 ||
                !ReferenceEquals(peerQueue.Packets.Peek(), expected))
                return false;

            QueuedReliablePacket removed = peerQueue.Packets.Dequeue();
            peerQueue.Bytes -= removed.Data.Length;
            queuedReliablePacketCount--;
            queuedReliableByteCount -= removed.Data.Length;
            NoteNativeQueuePacketLeft(removed);
            return true;
        }

        private bool ScheduleOrRetireReliablePeerQueue(
            ReliablePeerQueue peerQueue, ulong peerId, object session)
        {
            if (!IsReliableQueueOwnerCurrent(peerQueue, peerId, session))
                return false;

            if (peerQueue.Packets.Count == 0)
            {
                peerQueue.Active = false;
                if (reliableQueuesByPeer.TryGetValue(peerId,
                        out ReliablePeerQueue current) &&
                    ReferenceEquals(current, peerQueue))
                    reliableQueuesByPeer.Remove(peerId);
                return true;
            }

            reliablePeerQueueRing.Enqueue(peerQueue);
            return true;
        }

    }
}
