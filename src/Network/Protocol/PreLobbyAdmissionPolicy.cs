namespace GraveyardKeeperCoop.Network
{
    /// <summary>The outcome for one frame from a player outside this player's lobby.</summary>
    internal enum PreLobbyVerdict : byte
    {
        /// <summary>Pre-lobby control from a sender that may send it.</summary>
        Admit = 0,

        /// <summary>Not a binary frame: a player outside the lobby has no text lane.</summary>
        NotBinary = 1,

        /// <summary>An opcode outside the pre-lobby control set.</summary>
        NotAllowlisted = 2,

        /// <summary>A LobbyInfo reply that no pending lookup of this player expects from this sender.</summary>
        UnsolicitedLobbyInfo = 3,

        /// <summary>Pre-lobby control from a sender this player does not accept it from.</summary>
        SenderNotAllowed = 4
    }

    /// <summary>
    /// What a player outside this player's lobby may send: the pre-lobby control
    /// of a Steam invite and a Rich Presence join, and nothing else. A LobbyInfo
    /// reply is admitted only from the host of this player's pending lookup; Ping,
    /// Pong, Invite and LobbyRequest only from a sender the transport accepts (the
    /// host of a pending lookup, an immediate friend, or a player inside its short
    /// admission window). Every other frame is refused before the application
    /// funnel. Pure: the transport supplies the two facts, and asks for each only
    /// when <see cref="NeedsPendingLookup"/> or <see cref="NeedsAllowedSender"/>
    /// says the frame needs it, so a flood of other frames costs no lookup.
    /// </summary>
    internal static class PreLobbyAdmissionPolicy
    {
        /// <summary>True for a LobbyInfo reply, which needs a pending lookup from its sender.</summary>
        internal static bool NeedsPendingLookup(byte[] data, int length) =>
            BinaryProtocolExtensions.IsBinaryMessage(data, length) && data[0] == (byte)Op.LobbyInfo;

        /// <summary>True for the other pre-lobby control frames, which need a sender the transport accepts.</summary>
        internal static bool NeedsAllowedSender(byte[] data, int length) =>
            BinaryProtocolExtensions.IsBinaryMessage(data, length) && IsSenderGated((Op)data[0]);

        /// <summary>The pre-lobby control opcodes other than the lookup reply.</summary>
        internal static bool IsSenderGated(Op op) =>
            op == Op.Ping || op == Op.Pong || op == Op.Invite || op == Op.LobbyRequest;

        /// <summary>
        /// Judges one frame from a player outside the lobby, given whether this
        /// player's pending lookup expects a reply from the sender and whether the
        /// transport accepts pre-lobby control from it.
        /// </summary>
        internal static PreLobbyVerdict Judge(byte[] data, int length, bool lookupPendingFromSender,
            bool senderAllowed)
        {
            if (!BinaryProtocolExtensions.IsBinaryMessage(data, length))
                return PreLobbyVerdict.NotBinary;
            Op op = (Op)data[0];
            if (op == Op.LobbyInfo)
                return lookupPendingFromSender ? PreLobbyVerdict.Admit : PreLobbyVerdict.UnsolicitedLobbyInfo;
            if (!IsSenderGated(op))
                return PreLobbyVerdict.NotAllowlisted;
            return senderAllowed ? PreLobbyVerdict.Admit : PreLobbyVerdict.SenderNotAllowed;
        }
    }
}
