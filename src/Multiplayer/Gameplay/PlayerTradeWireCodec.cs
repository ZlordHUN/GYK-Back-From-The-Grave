using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable decoded application-session namespace. None of these claims
    /// authenticate the sender or establish the receiver's current binding.
    /// </summary>
    internal sealed class PlayerTradeWireHeader
    {
        public byte Phase { get; }
        public bool FromHost { get; }
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }

        internal static bool EnsureRecordTypeCoverage() =>
            PlayerTradeWireProtocolVocabulary.EnsureAllCoverage();

        internal PlayerTradeWireHeader(
            byte phase, bool fromHost, ulong lobbyId, ulong hostSteamId, ulong epoch)
        {
            if (!PlayerTradeWireCodec.EnsureWireFieldCoverage())
                throw new System.InvalidOperationException("Trade wire header record coverage is unavailable.");
            Phase = phase;
            FromHost = fromHost;
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            Epoch = epoch;
        }
    }

    /// <summary>
    /// Fixed little-endian envelope for trade protocol 7. This envelope version
    /// is independent of trade capability negotiation. The outer Op byte and
    /// phase-specific body are not part of the header; the caller must bound the
    /// complete frame before copying and parse the body through exact EOF.
    /// </summary>
    internal static class PlayerTradeWireCodec
    {
        public const uint Magic = 0x44525447; // ASCII GTRD, little endian.
        public const byte WireVersion = 1;
        public const int HeaderBytes = 31;

        // Includes the outer Op byte. A maximal Offer contains 256 Ki UTF-16
        // inventory characters plus 384 Ki offer characters: at most three
        // UTF-8 bytes per code unit, with room for headers and length prefixes.
        public const int MaxFrameBytes = 2 * 1024 * 1024;

        internal static bool EnsureWireFieldCoverage() =>
            PlayerTradeWireHeader.EnsureRecordTypeCoverage();

        public static bool TryEncode(
            byte phase, bool fromHost, ulong lobbyId, ulong hostSteamId,
            ulong epoch, out byte[] header)
        {
            header = null;
            if (!EnsureWireFieldCoverage() || lobbyId == 0 || hostSteamId == 0 || epoch == 0 ||
                !IsValidDirection(phase, fromHost))
                return false;

            using (var stream = new MemoryStream(HeaderBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(WireVersion);
                writer.Write(phase);
                writer.Write(fromHost ? (byte)1 : (byte)0);
                writer.Write(lobbyId);
                writer.Write(hostSteamId);
                writer.Write(epoch);
                header = stream.ToArray();
                return true;
            }
        }

        public static bool TryDecode(
            byte[] header, out PlayerTradeWireHeader decoded)
        {
            decoded = null;
            if (!EnsureWireFieldCoverage() || header == null || header.Length != HeaderBytes)
                return false;

            using (var stream = new MemoryStream(header, false))
            using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadUInt32() != Magic || reader.ReadByte() != WireVersion)
                    return false;

                byte phase = reader.ReadByte();
                byte direction = reader.ReadByte();
                ulong lobbyId = reader.ReadUInt64();
                ulong hostSteamId = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                if (direction > 1 || lobbyId == 0 || hostSteamId == 0 ||
                    epoch == 0 || !IsValidDirection(phase, direction == 1))
                    return false;

                decoded = new PlayerTradeWireHeader(
                    phase, direction == 1, lobbyId, hostSteamId, epoch);
                return true;
            }
        }

        /// <summary>
        /// Compare against an independently resolved live session, authenticated
        /// transport sender and current lobby membership. Host loopback is an
        /// explicit private-dispatch permission, never a packet-supplied flag.
        /// This does not authorize a trade, item mutation or terminal decision.
        /// </summary>
        public static bool IsAdmitted(
            PlayerTradeWireHeader header,
            ulong expectedLobby, ulong expectedHost, ulong expectedEpoch,
            ulong localActor, bool localIsHost, ulong sender,
            bool senderIsMember, bool allowHostLoopback)
        {
            if (!EnsureWireFieldCoverage() || header == null || expectedLobby == 0 || expectedHost == 0 ||
                expectedEpoch == 0 || localActor == 0 || sender == 0 ||
                !senderIsMember || localIsHost != (localActor == expectedHost) ||
                header.LobbyId != expectedLobby ||
                header.HostSteamId != expectedHost ||
                header.Epoch != expectedEpoch ||
                !IsValidDirection(header.Phase, header.FromHost))
                return false;

            if (localIsHost)
            {
                // Local host participation uses the same validated envelope as
                // remote participants, but cannot be injected over the network.
                if (sender == localActor)
                    return allowHostLoopback;
                return !header.FromHost;
            }

            return header.FromHost && sender == expectedHost;
        }

        private static bool IsValidDirection(byte phase, bool fromHost)
        {
            // Values match Network.TradePhase without a Unity/network dependency.
            switch (phase)
            {
                case 0: // Request
                case 2: // Accept
                case 3: // Decline
                case 9: // CommitAck
                case 10: // CancelSettled (WP-14)
                    return !fromHost;
                case 1: // Invite
                case 4: // Begin
                case 8: // Commit
                    return fromHost;
                case 5: // Offer
                case 6: // Ready
                case 7: // Cancel
                    return true;
                default:
                    return false;
            }
        }
    }
}
