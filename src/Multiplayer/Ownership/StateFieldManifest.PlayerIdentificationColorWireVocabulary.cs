using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the PlayerIdentificationColor frame (opcode 116): the exact seven rules,
    /// the route of each kind (0 a member's claim the host judges, 1 and 2 the host's) and the method-local
    /// pins that keep it true. A host keeps a claim only under the sender's own Steam id; a client takes the
    /// claim request and the assignment only from the lobby owner.
    /// </summary>
    internal static class PlayerIdentificationColorWireVocabulary
    {
        private const string Sync = "Multiplayer/Players/PlayerIdentificationColorSync.cs";
        private const string Codec = "Multiplayer/Players/PlayerIdentificationColorProtocol.cs";

        private static readonly LaneVocabulary Lane = new LaneVocabulary(
            StateFieldManifest.PlayerIdentificationColorFramePayloadId, StateFieldAnchor.PlayerIdentificationColorWireField, "Kind == {}",
            // The kinds, in order, and who may author each.
            new[] { "0", "1", "2" },
            new[] { "MemberToHost", "HostToClient", "HostToClient" },
            new[] { "host-validated", "host-authored", "host-authored" },
            null,
            new string[0], new[] { "HostToClient" },
            new[]
            {
                new LaneField("Opcode", 'F'),
                new LaneField("Kind", 'F'),
                new LaneField("Claim.HasColor", 'S', "0"),
                new LaneField("Claim.ColorIndex", 'S', "0"),
                new LaneField("Assignment.Count", 'F', "2"),
                new LaneField("Assignment.SteamId", 'H', "2"),
                new LaneField("Assignment.ColorIndex", 'H', "2")
            },
            // method-local pins: file, method marker, token
            new[]
            {
                // The receiver: a bounded body, read whole, then the kind picks the handler.
                new[] { Sync, "public void HandleMessage(", "if (!IsSyncEnabled || !IsOnline)" },
                new[] { Sync, "public void HandleMessage(", "remaining > PlayerIdentificationColorCodec.MaxAssignmentBodyBytes" },
                new[] { Sync, "public void HandleMessage(", "byte[] body = reader.ReadRawBytes(remaining);" },
                new[] { Sync, "public void HandleMessage(", "body == null || body.Length != remaining || reader.Remaining != 0)" },
                new[] { Sync, "public void HandleMessage(", "var kind = (PlayerIdentificationMessageKind)body[0];" },
                new[] { Sync, "public void HandleMessage(", "HandleClaim(senderID, body);" },
                new[] { Sync, "public void HandleMessage(", "HandleClaimRequest(senderID, body);" },
                new[] { Sync, "public void HandleMessage(", "HandleAssignment(senderID, body);" },
                // A claim: only a host, only from an admitted peer, kept under the sender's id and never a reroll.
                new[] { Sync, "private void HandleClaim(", "if (!IsHost || senderID == CSteamID.Nil)" },
                new[] { Sync, "private void HandleClaim(", "if (!IsAdmittedPeer(senderID))" },
                new[] { Sync, "private void HandleClaim(", "PlayerIdentificationColorCodec.TryDecodeClaim(" },
                new[] { Sync, "private void HandleClaim(", "negotiations[senderID.m_SteamID] = negotiation;" },
                new[] { Sync, "private void HandleClaim(", "campaign.TryGetIndex(senderID.m_SteamID, out _) &&" },
                new[] { Sync, "private void HandleClaim(", "campaign.TryReplaceColor(senderID.m_SteamID, colorIndex, out bool replaced))" },
                // A claim request and an assignment: only a client, only from the lobby owner.
                new[] { Sync, "private void HandleClaimRequest(", "if (IsHost) return; if (!IsExpectedHost(senderID)) return;" },
                new[] { Sync, "private void HandleClaimRequest(", "PlayerIdentificationColorCodec.TryDecodeClaimRequest(body)" },
                new[] { Sync, "private void HandleAssignment(", "if (IsHost) return; if (!IsExpectedHost(senderID)) return;" },
                new[] { Sync, "private void HandleAssignment(", "PlayerIdentificationColorCodec.TryDecodeAssignment(" },
                new[] { Sync, "private void HandleAssignment(", "if (!AllEntriesAreLobbyMembers(entries))" },
                new[] { Sync, "private void HandleAssignment(", "PlayerIdentificationColors.ReplaceAll(entries);" },
                new[] { Sync, "private bool IsExpectedHost(", "lobby.GetLobbyOwner() != senderID" },
                new[] { Sync, "private bool IsExpectedHost(", "return IsAdmittedPeer(senderID);" },
                new[] { Sync, "private bool IsAdmittedPeer(", "transport.IsCurrentLobbyMember(peer) &&" },
                new[] { Sync, "private bool IsAdmittedPeer(", "lobby.IsPeerCompatibilityValidated(peer);" },
                // Writers.
                new[] { Sync, "private void BroadcastAssignmentIfChanged(", "PlayerIdentificationColorCodec.EncodeAssignment(snapshot);" },
                new[] { Sync, "private void BroadcastAssignmentIfChanged(", "transport.BroadcastBinary(" },
                new[] { Sync, "private void SendLocalClaim(", "if (IsHost) return; SteamP2PManager transport = SteamP2PManager.Instance;" },
                new[] { Sync, "private void SendLocalClaim(", "PlayerIdentificationColorCodec.EncodeClaim(" },
                new[] { Sync, "private void SendLocalClaim(", "transport.SendToHost(" },
                new[] { Sync, "private void SendClaimRequest(", "PlayerIdentificationColorCodec.EncodeClaimRequest()" },
                new[] { Sync, "private void SendClaimRequest(", "transport.SendBinary(" },
                // The codec: exact lengths, canonical order, unique ids and hues.
                new[] { Codec, "public static bool TryDecodeClaim(", "body.Length != ClaimBodyBytes ||" },
                new[] { Codec, "public static bool TryDecodeClaim(", "if (body[1] > 1)" },
                new[] { Codec, "public static bool TryDecodeClaim(", "PlayerIdentificationPalette.IsValidIndex(body[2])" },
                new[] { Codec, "public static bool TryDecodeAssignment(", "body.Length > MaxAssignmentBodyBytes ||" },
                new[] { Codec, "public static bool TryDecodeAssignment(", "if (body.Length != 2 + count * 9)" },
                new[] { Codec, "public static bool TryDecodeAssignment(", "steamId == 0UL || steamId <= previousId" },
                new[] { Codec, "public static bool TryDecodeAssignment(", "!seenColors.Add(colorIndex)" },
                new[] { Codec, "public static byte[] EncodeAssignment(", "sorted.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));" }
            },
            // exact counts: file, method marker, token, count
            new[]
            {
                new[] { Sync, "public void HandleMessage(", "case PlayerIdentificationMessageKind", "3" },
                new[] { Codec, "public static byte[] EncodeClaim(", "PlayerIdentificationMessageKind", "1" },
                new[] { Codec, "public static bool TryDecodeAssignment(", "ReadUInt64", "1" }
            },
            // absent from the method: file, method marker, tokens
            new[]
            {
                // A receiver never relays or answers an identification frame itself; the claim request goes out through the claim path.
                new[] { Sync, "public void HandleMessage(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Sync, "private void HandleClaim(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" },
                new[] { Sync, "private void HandleAssignment(", "BroadcastBinary", "SendBinary", "SendToHost", "TryBroadcastBinary" }
            },
            // file pins
            new[]
            {
                new[] { "Network/Steam/SteamP2PManager.cs", "case Op.PlayerIdentificationColor: Multiplayer.PlayerIdentificationColorSync.Instance?.HandleMessage(" },
                new[] { Codec, "public const int ClaimBodyBytes = 3;" },
                new[] { Codec, "public const int ClaimRequestBodyBytes = 1;" },
                new[] { Codec, "Claim = 0," },
                new[] { Codec, "ClaimRequest = 1," },
                new[] { Codec, "Assignment = 2" }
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
