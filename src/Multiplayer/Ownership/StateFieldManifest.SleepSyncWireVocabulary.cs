using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the SleepSync frame (opcode 108): the exact fourteen rules, the route
    /// of each message type (0 and 3 a member's report the host judges, 1 and 2 the host's) and the
    /// method-local pins that keep it true. A host keeps a member's flags only under the sender's identity;
    /// a client takes the snapshot only from the lobby owner.
    /// </summary>
    internal static class SleepSyncWireVocabulary
    {
        private const string Sender = "Multiplayer/Environment/GameTimeSync.cs";
        private const string WakeAdmission = "Multiplayer/Environment/GameTimeSync.WakeAdmission.cs";
        private const string Clock = "Multiplayer/Environment/GameTimeSync.Clock.cs";
        private const string Policy = "Multiplayer/Environment/SleepSyncAdmissionPolicy.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.SleepSyncFramePayloadId, StateFieldAnchor.SleepSyncWireField, "MessageType == {}",
            // The message types, in order, and who may author each.
            new[] { "0", "1", "2", "3" },
            new[] { "MemberToHost", "HostToClient", "HostToClient", "MemberToHost" },
            new[] { "host-validated", "host-authored", "host-authored", "host-validated" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("MessageType", 'F'),
                new LaneField("State.Version", 'F', "0"),
                new LaneField("State.Clock", 'S', "0"),
                new LaneField("State.Sleeping", 'S', "0"),
                new LaneField("State.ReadyToWake", 'S', "0"),
                new LaneField("Snapshot.Version", 'F', "1"),
                new LaneField("Snapshot.Clock", 'S', "1"),
                new LaneField("Snapshot.Sleeping", 'S', "1"),
                new LaneField("Snapshot.Total", 'S', "1"),
                new LaneField("Snapshot.FastForward", 'S', "1"),
                new LaneField("Snapshot.Cycle", 'S', "1"),
                new LaneField("Snapshot.RosterVersion", 'F', "1"),
                new LaneField("Snapshot.RosterCount", 'F', "1"),
                new LaneField("Snapshot.RosterMember", 'S', "1"),
                new LaneField("WakeAll.Cycle", 'S', "2"),
                new LaneField("WakeAll.Clock", 'H', "2"),
                new LaneField("WakeComplete.Version", 'F', "3"),
                new LaneField("WakeComplete.Clock", 'S', "3"),
                new LaneField("WakeComplete.Cycle", 'S', "3")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                // The receiver reads the type first, then asks the admission table before it changes anything.
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (!IsSyncEnabled || !IsOnline || reader.Remaining < 1)" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "byte messageType = reader.ReadByte();" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "SleepSyncAdmissionPolicy.AdmitsState(" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "SleepSyncAdmissionPolicy.AdmitsWakeComplete(" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "HandleWakeAllMessageAdmission(senderID, ref reader);" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "SleepSyncAdmissionPolicy.AdmitsSnapshot(" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "IsHost, IsExpectedHost(senderID), reader.Remaining))" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "OnlineCoopManager.Instance?.IsRemotePlayer(senderID) == true," },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (SetHostSleepState(senderID, sleeping, readyToWake))" },
                // A state frame that changes nothing sends nothing (S13i); WakeAll uses its callback-free accepted-session identity before reading its cycle.
                new[] { Sender, "private bool SetHostSleepState(", "SleepSyncAdmissionPolicy.StateFrameChangesHostState(" },
                new[] { Sender, "private void ApplySleepSnapshot(", "SleepSyncAdmissionPolicy.AcceptsSnapshotCycle(sleepCycle, cycle)" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "HandleRemoteWakeCompletion(" },
                new[] { WakeAdmission, "private void HandleWakeAllMessageAdmission(", "SleepSyncAdmissionPolicy.AdmitsWakeAll(" },
                new[] { WakeAdmission, "private bool IsAcceptedHostSession(", "ActorOperationSession.TryGetLobbyBinding(lobbyId," },
                new[] { WakeAdmission, "private void HandleWakeAllMessageAdmission(", "TryHandleClockedWake(senderID, cycle, ref reader);" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "ActorOperationSessionRole.Client," },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (!IsSleepSessionAuthorityCurrent(authority) ||" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "!TryAdmitSnapshotSleepBody(senderID, snapshotBody)" },
                // Every changed frame reads its own version byte, then the sequenced body, before any field.
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (reader.ReadByte() != SleepStateFrameVersion ||" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage stateBody)" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (!TryAdmitMemberSleepBody(senderID, stateBody))" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (reader.ReadByte() != SleepWakeCompleteFrameVersion ||" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage completeBody)" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (!TryAdmitMemberSleepBody(senderID, completeBody))" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "if (reader.ReadByte() != SleepSnapshotFrameVersion ||" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "!TimeSyncCodec.TryReadBody(ref reader, out TimeSyncMessage snapshotBody)" },
                // The sender's floor is advanced only by the admission helpers, after the session body is checked.
                new[] { Sender, "private bool TryAdmitMemberSleepBody(", "SleepSyncAdmissionPolicy.BodyBelongsToSession(" },
                new[] { Sender, "private bool TryAdmitMemberSleepBody(", "return sequences.TryAcceptFrom(sender.m_SteamID, body.Sequence);" },
                new[] { Sender, "private bool TryAdmitSnapshotSleepBody(", "return sequences.TryAcceptFrom(host.m_SteamID, body.Sequence);" },
                new[] { Sender, "private static bool TryBuildSleepClockBody(", "sequences.TryReserveSend(out uint sequence)" },
                new[] { Sender, "private void SubmitLocalSleepState(", "if (!TryBuildSleepClockBody(ActorOperationSessionRole.Client, out TimeSyncMessage body))" },
                new[] { Sender, "private void BroadcastSleepSnapshot(", "if (!TryBuildSleepClockBody(ActorOperationSessionRole.Host, out TimeSyncMessage body))" },
                new[] { Sender, "private void SendWakeCompletion(", "if (!TryBuildSleepClockBody(ActorOperationSessionRole.Client, out TimeSyncMessage body))" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "HashSet<ulong> sleepingPeers =" },
                // The host keeps a member's flags under the sender's identity, and a member's completion only for the live cycle.
                new[] { Sender, "private bool SetHostSleepState(", "if (player == CSteamID.Nil)" },
                new[] { Sender, "private bool SetHostSleepState(", "hostSleepStates.Remove(player.m_SteamID);" },
                new[] { Sender, "private bool SetHostSleepState(", "state.Sleeping = true;" },
                new[] { Sender, "private bool SetHostSleepState(", "state.ReadyToWake = readyToWake;" },
                new[] { Sender, "private void HandleRemoteWakeCompletion(", "cycle != wakeCompletionCycle" },
                new[] { Sender, "private void HandleRemoteWakeCompletion(", "!pendingWakeCompletionPeers.Remove(senderID.m_SteamID)" },
                // The roster tail is bounded by the lobby: a count that disagrees, an unknown member or a repeat voids it.
                new[] { Sender, "private HashSet<ulong> TryReadSleepRosterTail(", "count > MaxSleepRosterMembers || count != sleeping ||" },
                new[] { Sender, "private HashSet<ulong> TryReadSleepRosterTail(", "steamId == 0 || !lobbyMembers.Contains(steamId) ||" },
                new[] { Sender, "private HashSet<ulong> TryReadSleepRosterTail(", "!roster.Add(steamId))" },
                new[] { Sender, "private void ApplySleepSnapshot(", "if (sleeping < 0 || total <= 0 || sleeping > total)" },
                // Writers.
                new[] { Sender, "private void SubmitLocalSleepState(", "SteamP2PManager.Instance?.SendToHost(writer.ToArray());" },
                new[] { Sender, "private void BroadcastSleepSnapshot(", "SteamP2PManager.Instance?.BroadcastBinary(writer.ToArray());" },
                new[] { Sender, "private void BroadcastSleepSnapshot(", "writer.Write(SleepMessageSnapshot);" },
                new[] { Sender, "private void SendWakeCompletion(", "SteamP2PManager.Instance?.SendToHost(writer.ToArray());" },
                new[] { Sender, "private void HostWakeEveryone(", "writer.Write(SleepMessageWakeAll);" },
                new[] { Sender, "private void HostWakeEveryone(", "TimeSyncCodec.WriteBody(writer, finalClock);" },
                new[] { Sender, "private void HostWakeEveryone(", "SteamP2PManager.Instance?.BroadcastBinary(writer.ToArray());" },
                // The wake clock is read and accepted through the clock lane's own sender checks.
                new[] { Clock, "private bool TryHandleClockedWake(", "TimeSyncCodec.TryRead(ref reader, out var message)" },
                new[] { Clock, "private bool TryHandleClockedWake(", "!transport.TryAcceptWakeTime(sender, message, out wakeLease)" },
                new[] { Clock, "private bool TryHandleClockedWake(", "sleepCycle = cycle;" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Sender, "public void HandleSleepSyncMessage(", "SleepSyncAdmissionPolicy", "3" },
                new[] { Sender, "public void HandleSleepSyncMessage(", "reader.Read", "11" },
                new[] { Sender, "private HashSet<ulong> TryReadSleepRosterTail(", "reader.Read", "3" },
                new[] { Sender, "private void SubmitLocalSleepState(", "writer.Write", "4" },
                new[] { Sender, "private void BroadcastSleepSnapshot(", "writer.Write", "9" },
                new[] { Sender, "private void SendWakeCompletion(", "writer.Write", "3" },
                new[] { Sender, "private void HostWakeEveryone(", "writer.Write", "2" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays, answers or forwards a sleep frame.
                new[] { Sender, "public void HandleSleepSyncMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                // A host never takes the host's snapshot or wake notice from a peer.
                new[] { Sender, "private bool SetHostSleepState(", "BroadcastBinary", "SendToHost" }
            },
            // file pins
            new[]
            {
                new[] { "Network/Steam/SteamP2PManager.cs", "case Op.SleepSync: Multiplayer.GameTimeSync.Instance?.HandleSleepSyncMessage(senderID, ref reader); break;" },
                new[] { Sender, "private const byte SleepMessageState = 0;" },
                new[] { Sender, "private const byte SleepMessageSnapshot = 1;" },
                new[] { WakeAdmission, "private const byte SleepMessageWakeAll = 2;" },
                new[] { Sender, "private const byte SleepMessageWakeComplete = 3;" },
                new[] { Sender, "private const int MaxSleepRosterMembers = 4;" },
                new[] { Policy, "internal const int StateBytes = 1 + SleepClockBytes + 2;" },
                new[] { Policy, "internal const int WakeCompleteBytes = 1 + SleepClockBytes + 4;" },
                new[] { Policy, "internal const int WakeAllBytes = 4;" },
                new[] { Policy, "internal const int SnapshotBytes = 1 + SleepClockBytes + 13;" },
                new[] { Policy, "localIsHost && senderIsRemotePlayer && remaining == StateBytes;" },
                new[] { Policy, "localIsHost && senderIsRemotePlayer && remaining == WakeCompleteBytes;" },
                new[] { Policy, "!localIsHost && senderIsAcceptedSessionHost && remaining == WakeAllFrameBytes;" },
                new[] { Policy, "internal const int WakeAllFrameBytes = WakeAllBytes + TimeSyncCodec.BodyBytes;" },
                new[] { Policy, "!localIsHost && senderIsExpectedHost && remaining >= SnapshotBytes;" }
            },
            // transport members in SteamP2PManager.cs: none beyond the dispatch case above
            new string[0]);

        internal static bool IsPayload(string payload) => Lane.IsPayload(payload);
        internal static bool IsField(string name) => Lane.IsField(name);
        internal static bool IsPeerEditField(string payload, string name, StateFieldAnchor anchor) =>
            Lane.IsPeerEditField(payload, name, anchor);
        internal static string RouteOf(string key) => Lane.RouteOf(key);
        internal static string ValidationOf(string key) => Lane.ValidationOf(key);
        internal static StateFieldDiagnostic[] ValidateManifest(string payload, IList<StateFieldRule> rules) =>
            Lane.ValidateManifest(payload, rules);
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> read) =>
            Lane.ValidateSourceEvidence(read);
        internal static LaneVocabulary Description => Lane;
    }
}
