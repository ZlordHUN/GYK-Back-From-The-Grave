namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string SleepSyncSenderFile = "Multiplayer/Environment/GameTimeSync.cs";
        private const string SleepSyncWakeAdmissionFile = "Multiplayer/Environment/GameTimeSync.WakeAdmission.cs";
        private const string SleepSyncClockFile = "Multiplayer/Environment/GameTimeSync.Clock.cs";
        private const string SleepSyncTransportFile = "Network/Steam/SteamP2PManager.cs";

        // The SleepSync frame (opcode 108) is the opcode, a message-type byte and a body that depends on the
        // type: 0 a member's own sleeping and ready-to-wake flags (member to host), 1 the host's party snapshot
        // (sleeping and total counts, fast-forward flag, wake cycle and an optional roster tail of sleeping
        // Steam ids), 2 the host's wake-all notice (the cycle and the host's wake clock) and 3 a member's
        // report that its own wake transition is finished (the cycle, member to host). A host keeps a member's
        // flags and completion only under the member's own identity; a client takes the snapshot only from the
        // lobby owner and the wake-all clock only through the clock lane's own sender checks. The clock body
        // is governed by the time-sync payloads; this frame row only says who writes it and where it is installed.
        // Choice not settled by the lane engine: the sleep roster is session-runtime state, so the values the
        // host stores for a member and the values a client takes from the host are S (sender session) rows;
        // only the wake clock is a campaign value (H).
        private static PayloadDefinition[] CreateSleepSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = SleepSyncFramePayloadId, PrimaryFile = SleepSyncSenderFile,
                CaptureSiteToken = "private void SubmitLocalSleepState(",
                CodecSiteToken = "public void HandleSleepSyncMessage(",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime, StateFieldLane.SharedCampaign
                },
                BuildRules = BuildSleepSyncRules
            }
        };

        private static StateFieldRule[] BuildSleepSyncRules() => Rules(
            // ---- Frame header, every message
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Opcode", 'F', "Always",
                "private void SubmitLocalSleepState(", SleepSyncSenderFile,
                "Multiplayer.GameTimeSync.Instance?.HandleSleepSyncMessage(senderID, ref reader);", SleepSyncTransportFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "MessageType", 'F', "Always",
                "writer.Write(SleepMessageState);", SleepSyncSenderFile,
                "byte messageType = reader.ReadByte();", SleepSyncSenderFile),
            // ---- 0: a member's own flags, kept by the host under the sender's identity
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "State.Version", 'F', "MessageType == 0",
                "writer.Write(SleepSyncAdmissionPolicy.StateVersion);", SleepSyncSenderFile,
                "if (reader.ReadByte() != SleepStateFrameVersion ||", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "State.Clock", 'S', "MessageType == 0",
                "TimeSyncCodec.WriteBody(writer, body);", SleepSyncSenderFile,
                "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage stateBody)", SleepSyncSenderFile,
                "if (!TryAdmitMemberSleepBody(senderID, stateBody))", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "State.Sleeping", 'S', "MessageType == 0",
                "writer.Write(localSleeping);", SleepSyncSenderFile,
                "bool sleeping = reader.ReadBool();", SleepSyncSenderFile,
                "state.Sleeping = true;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "State.ReadyToWake", 'S', "MessageType == 0",
                "writer.Write(localReadyToWake);", SleepSyncSenderFile,
                "bool readyToWake = reader.ReadBool();", SleepSyncSenderFile,
                "state.ReadyToWake = readyToWake;", SleepSyncSenderFile),
            // ---- 1: the host's party snapshot, taken by a client from the lobby owner only
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.Version", 'F', "MessageType == 1",
                "writer.Write(SleepSyncAdmissionPolicy.SnapshotVersion);", SleepSyncSenderFile,
                "if (reader.ReadByte() != SleepSnapshotFrameVersion ||", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.Clock", 'S', "MessageType == 1",
                "TimeSyncCodec.WriteBody(writer, body);", SleepSyncSenderFile,
                "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage snapshotBody)", SleepSyncSenderFile,
                "!TryAdmitSnapshotSleepBody(senderID, snapshotBody)", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.Sleeping", 'S', "MessageType == 1",
                "writer.Write(sleeping);", SleepSyncSenderFile,
                "int sleeping = reader.ReadInt32();", SleepSyncSenderFile,
                "lastAnnouncedSleeping = sleeping;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.Total", 'S', "MessageType == 1",
                "writer.Write(total);", SleepSyncSenderFile,
                "int total = reader.ReadInt32();", SleepSyncSenderFile,
                "lastAnnouncedTotal = total;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.FastForward", 'S', "MessageType == 1",
                "writer.Write(fastForward);", SleepSyncSenderFile,
                "bool fastForward = reader.ReadBool();", SleepSyncSenderFile,
                "fastForwardAuthorized = fastForward && localSleeping;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.Cycle", 'S', "MessageType == 1",
                "writer.Write(sleepCycle);", SleepSyncSenderFile,
                "uint cycle = reader.ReadUInt32();", SleepSyncSenderFile,
                "sleepCycle = cycle;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.RosterVersion", 'F', "MessageType == 1",
                "writer.Write(SleepRosterTailVersion);", SleepSyncSenderFile,
                "byte version = reader.ReadByte();", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.RosterCount", 'F', "MessageType == 1",
                "writer.Write((byte)rosterCount);", SleepSyncSenderFile,
                "int count = reader.ReadByte();", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "Snapshot.RosterMember", 'S', "MessageType == 1",
                "writer.Write(orderedPeers[i]);", SleepSyncSenderFile,
                "ulong steamId = reader.ReadUInt64();", SleepSyncSenderFile,
                "sleepingPeerRoster.Add(steamId);", SleepSyncSenderFile),
            // ---- 2: the host's wake-all notice; the clock body is the time-sync lane's
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "WakeAll.Cycle", 'S', "MessageType == 2",
                "writer.Write(publishedCycle);", SleepSyncSenderFile,
                "uint cycle = reader.ReadUInt32();", SleepSyncWakeAdmissionFile,
                "wakeCompletionCycle = cycle;", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "WakeAll.Clock", 'H', "MessageType == 2",
                "TimeSyncCodec.WriteBody(writer, finalClock);", SleepSyncSenderFile,
                "if (!TimeSyncCodec.TryRead(ref reader, out var message)) return true;", SleepSyncClockFile,
                "if (!clockCatchUp.Request(target, message.Day, message.TimeK, () =>", SleepSyncClockFile),
            // ---- 3: a member's report that its own wake transition is finished
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "WakeComplete.Version", 'F', "MessageType == 3",
                "writer.Write(SleepSyncAdmissionPolicy.WakeCompleteVersion);", SleepSyncSenderFile,
                "if (reader.ReadByte() != SleepWakeCompleteFrameVersion ||", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "WakeComplete.Clock", 'S', "MessageType == 3",
                "TimeSyncCodec.WriteBody(writer, body);", SleepSyncSenderFile,
                "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage completeBody)", SleepSyncSenderFile,
                "if (!TryAdmitMemberSleepBody(senderID, completeBody))", SleepSyncSenderFile),
            FrameLaneRule(StateFieldAnchor.SleepSyncWireField, "WakeComplete.Cycle", 'S', "MessageType == 3",
                "writer.Write(cycle);", SleepSyncSenderFile,
                "uint completedCycle = reader.ReadUInt32();", SleepSyncSenderFile,
                "pendingWakeCompletionPeers.Remove(senderID.m_SteamID)", SleepSyncSenderFile));
    }
}
