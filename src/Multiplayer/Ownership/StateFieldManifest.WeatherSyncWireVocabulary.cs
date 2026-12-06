using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the WeatherSync frame (opcode 22): the exact three rules, the one
    /// host-to-client route and the method-local pins that keep it true. Nothing but the host writes
    /// the frame, and a receiver binds the sender to its session's host before it reads the record.
    /// </summary>
    internal static class WeatherSyncWireVocabulary
    {
        private const string Transport = "Network/Steam/SteamP2PManager.Weather.cs";
        private const string Receiver = "Multiplayer/Environment/WeatherSync.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.WeatherSyncFramePayloadId, StateFieldAnchor.WeatherSyncWireField, null,
            new[] { "frame" },
            new[] { "HostToClient" },
            new[] { "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("PayloadLength", 'F'),
                new LaneField("Snapshot", 'H')
            },
            // method-local pins: file, method marker, token
            new[]
            {
                new[] { Transport, "public bool BroadcastWeatherSync(", "session.Role != ActorOperationSessionRole.Host) return false;" },
                new[] { Transport, "public bool BroadcastWeatherSync(", "payload.Length < WeatherSnapshotCodec.MinimumPayloadBytes" },
                new[] { Transport, "public bool BroadcastWeatherSync(", "payload.Length > WeatherSnapshotCodec.MaxPayloadBytes" },
                new[] { Transport, "public bool BroadcastWeatherSync(", "using (var writer = new MsgWriter(Op.WeatherSync, payload.Length + 5))" },
                new[] { Transport, "public bool BroadcastWeatherSync(", "if (isStillCurrent != null && !isStillCurrent()) return false;" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "!receiver.CanReceiveFrom(sender)" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "reader.Remaining < sizeof(int)) return;" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "length < WeatherSnapshotCodec.MinimumPayloadBytes" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "length > WeatherSnapshotCodec.MaxPayloadBytes || length != reader.Remaining" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "byte[] payload = reader.ReadRawBytes(length);" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "handler(sender, payload);" },
                new[] { Receiver, "private bool TryGetAuthorizedSender(", "TryGetSession(ActorOperationSessionRole.Client, out binding)" },
                new[] { Receiver, "private bool TryGetAuthorizedSender(", "sender.m_SteamID != binding.HostSteamId" },
                new[] { Receiver, "private bool TryGetAuthorizedSender(", "lobby.IsPeerCompatibilityValidated(sender)" },
                new[] { Receiver, "internal bool CanReceiveFrom(", "TryGetAuthorizedSender(sender, out _)" },
                new[] { Receiver, "private void OnWeatherSyncReceived(", "ApplyWeather(sender, payload, null)" },
                new[] { Receiver, "private WeatherBaselineApplyResult ApplyWeather(", "TryGetAuthorizedSender(sender, out var binding)" },
                new[] { Receiver, "private WeatherBaselineApplyResult ApplyWeather(", "WeatherSnapshotCodec.TryDecode(payload, binding.LobbyId, binding.HostSteamId," },
                new[] { Receiver, "private WeatherBaselineApplyResult ApplyWeather(", "if (snapshot.Sequence <= lastAppliedSequence)" },
                new[] { Receiver, "private WeatherBaselineApplyResult ApplyWeather(", "if (!prepared.Apply(() =>" },
                new[] { Receiver, "private WeatherBaselineApplyResult ApplyWeather(", "lastAppliedSequence = snapshot.Sequence;" },
                new[] { Receiver, "private void Update(", "OnlineCoopManager.Instance?.IsHost != true" },
                new[] { Receiver, "public void SendWeatherSync(", "TryGetSession(ActorOperationSessionRole.Host, out var binding)" },
                new[] { Receiver, "public void SendWeatherSync(", "WeatherSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch," },
                new[] { Receiver, "public void SendWeatherSync(", "transport.BroadcastWeatherSync(payload, () =>" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Transport, "public bool BroadcastWeatherSync(", "writer.Write", "1" },
                new[] { Transport, "private void HandleWeatherSyncMessage(", "reader.Read", "2" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays or answers a weather frame.
                new[] { Transport, "private void HandleWeatherSyncMessage(", "BroadcastBinary", "SendBinary", "TryBroadcastBinary", "MainGame" }
            },
            // file pins
            new[]
            {
                new[] { "Network/Steam/SteamP2PManager.cs", "case Op.WeatherSync: HandleWeatherSyncMessage(senderID, ref reader); break;" },
                new[] { "Multiplayer/Environment/WeatherSnapshotCodec.cs", "public const int MinimumPayloadBytes = 84;" },
                new[] { "Multiplayer/Environment/WeatherSnapshotCodec.cs", "public const int MaxPayloadBytes = 512 * 1024;" }
            },
            // transport members in SteamP2PManager.cs: this lane's writer and reader are in SteamP2PManager.Weather.cs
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
