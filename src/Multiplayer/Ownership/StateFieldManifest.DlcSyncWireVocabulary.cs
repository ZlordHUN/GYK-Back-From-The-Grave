using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the DLCSync frame (opcode 97): the exact five rules, the sub-types
    /// each is written for and the route of every sub-type. The host writes both sub-types and nothing
    /// else does; every other value is refused.
    /// </summary>
    internal static class DlcSyncWireVocabulary
    {
        private const string Sync = "Multiplayer/Progression/DLCSync.cs";
        private const string Refugee = "Multiplayer/Progression/DLCSync.RefugeeReceiving.cs";
        private const string Tavern = "Multiplayer/Progression/DLCSync.TavernReceiving.cs";
        private const string Transport = "Network/Steam/SteamP2PManager.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.DlcSyncFramePayloadId, StateFieldAnchor.DlcSyncWireField, "SubType == {}",
            // The sub-type values, in order, and who may author each.
            new[] { "0", "1" },
            new[] { "HostToClient", "HostToClient" },
            new[] { "host-authored", "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Version", 'F'),
                new LaneField("SubType", 'F'),
                new LaneField("Sequence", 'F', "0", "1"),
                new LaneField("RefugeeCamp.Snapshot", 'H', "0"),
                new LaneField("TavernEngine.Snapshot", 'H', "1")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { Sync, "private void OnDLCSyncReceived(", "if (!IsFromBoundHost(senderID))" },
                new[] { Sync, "internal static bool IsFromBoundHost(", "senderID.m_SteamID == binding.HostSteamId" },
                new[] { Sync, "private void OnDLCSyncReceived(", "TryReadPayloadWithSubtype(body, PayloadVersion, (reader, subType) =>" },
                new[] { Sync, "private void OnDLCSyncReceived(", "case SubRefugeeCampSync:" },
                new[] { Sync, "private void OnDLCSyncReceived(", "case SubTavernEngineSync:" },
                new[] { Sync, "private void OnDLCSyncReceived(", "HandleRefugeeCampSync(reader, senderID);" },
                new[] { Sync, "private void OnDLCSyncReceived(", "HandleTavernEngineSync(reader, senderID);" },
                new[] { Sync, "private void OnDLCSyncReceived(", "if (SessionAuthorityConfig.EnableDlcRefugees)" },
                new[] { Sync, "private void OnDLCSyncReceived(", "if (SessionAuthorityConfig.EnableDlcStories)" },
                new[] { Sync, "private void OnDLCSyncReceived(", "ReportDlcResult(subType, outcome, payload);" },
                new[] { Sync, "private static void ReportDlcResult(", "if (outcome == DlcReceiptOutcome.None || payload == null || payload.Length < 6) return;" },
                new[] { Sync, "private static void ReportDlcResult(", "online.NoteDlcSnapshotResult(" },
                new[] { Sync, "protected override void BroadcastPayload(byte[] payload, Func<bool> isStillCurrent)", "SteamP2PManager.Instance?.BroadcastDLCSync(payload, isStillCurrent);" },
                new[] { Sync, "protected override bool ShouldSend()", "IsHost" },
                new[] { Sync, "private byte[] CaptureRefugeeCamp(", "bw.Write(SubRefugeeCampSync);" },
                new[] { Sync, "private byte[] CaptureTavernEngine(", "bw.Write(SubTavernEngineSync);" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "RefugeeCampSnapshot.TryRead(reader, out var snapshot)" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "if (!scope.IsStillBound()) return;" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "snapshot.Sequence <= lastRefugeeSequence" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "RefugeeSnapshotApplication.TryApply(scope.Data, snapshot, current, out string error)" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "lastRefugeeSequence = snapshot.Sequence;" },
                new[] { Refugee, "internal bool IsStillBound()", "sender == binding.HostSteamId" },
                new[] { Refugee, "internal bool IsStillBound()", "!sync.IsHost" },
                new[] { Refugee, "internal bool IsStillBound()", "binding.Role == ActorOperationSessionRole.Client" },
                new[] { Refugee, "internal bool IsAuthorized()", "owner != sender || actor == owner" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "TavernEngineSnapshot.TryRead(reader, out var snapshot)" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "if (!scope.IsStillBound()) return;" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "snapshot.Sequence <= lastTavernSequence" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "TavernSnapshotApplication.TryApply(scope.Engine, snapshot, current, out string error)" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "lastTavernSequence = snapshot.Sequence;" },
                new[] { Tavern, "internal bool IsStillBound()", "sender == binding.HostSteamId" },
                new[] { Tavern, "internal bool IsStillBound()", "!sync.IsHost" },
                new[] { Tavern, "internal bool IsStillBound()", "binding.Role == ActorOperationSessionRole.Client" },
                new[] { Tavern, "internal bool IsAuthorized()", "owner != sender || actor == owner" },
                new[] { Transport, "private void HandleDLCSyncMessage(", "=> HandleSyncPayload(senderID, ref reader, OnDLCSyncReceived);" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Sync, "private void OnDLCSyncReceived(", "case Sub", "2" },
                new[] { Sync, "private byte[] CaptureRefugeeCamp(", "PayloadVersion", "1" },
                new[] { Sync, "private byte[] CaptureTavernEngine(", "PayloadVersion", "1" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays or answers a DLC frame.
                new[] { Sync, "private void OnDLCSyncReceived(", "BroadcastDLCSync", "SendBinary", "BroadcastBinary" },
                new[] { Refugee, "private void HandleRefugeeCampSync(", "BroadcastDLCSync", "SendBinary", "BroadcastBinary" },
                new[] { Tavern, "private void HandleTavernEngineSync(", "BroadcastDLCSync", "SendBinary", "BroadcastBinary" }
            },
            // file pins
            new[]
            {
                new[] { Sync, "internal const byte SubRefugeeCampSync = 0;" },
                new[] { Sync, "internal const byte SubTavernEngineSync = 1;" },
                new[] { Sync, "private const byte PayloadVersion = 2;" },
                new[] { Transport, "case Op.DLCSync: HandleDLCSyncMessage(senderID, ref reader); break;" }
            },
            // transport members in SteamP2PManager.cs
            new[]
            {
                "public bool BroadcastDLCSync(byte[] payload, Func<bool> isStillCurrent) =>",
                "public void BroadcastDLCSync(byte[] payload, CSteamID? except = null)"
            });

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
