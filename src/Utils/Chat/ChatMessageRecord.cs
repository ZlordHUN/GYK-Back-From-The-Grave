using System;

namespace GraveyardKeeperCoop.Utils
{
    /// <summary>
    /// Where a retained chat line came from. The default value carries no
    /// identity, so a record that was never classified can never be treated as
    /// a player's line.
    /// </summary>
    public enum ChatMessageKind : byte
    {
        /// <summary>
        /// A line whose sender is unknown: locally posted text without the
        /// system prefix, or a line replayed from the host's history, whose
        /// wire form carries no sender.
        /// </summary>
        Unattributed = 0,

        /// <summary>A line carrying the reserved system prefix.</summary>
        System = 1,

        /// <summary>
        /// A line whose sender Steam ID was supplied by the caller from the
        /// local Steam account or from the transport-authenticated sender.
        /// </summary>
        Player = 2,
    }

    /// <summary>
    /// One retained lobby/Chat-tab line. The lobby and Chat-tab histories were
    /// plain strings, so the sender that the transport had authenticated was
    /// dropped before any view could use it and a later view could only guess
    /// an owner from the display name. This record keeps the sender beside the
    /// exact legacy string, so identity never has to be recovered from text.
    ///
    /// The sender Steam ID is only ever a value the caller passes in. No
    /// factory derives it from a name or a body, and two senders with the same
    /// display name stay distinct. The record is presentation state: it is
    /// never sent and never saved; the history wire still carries
    /// <see cref="LegacyText"/> only.
    /// </summary>
    public sealed class ChatMessageRecord
    {
        /// <summary>
        /// The prefix the lobby views and the unchanged history wire use to
        /// mark a system line.
        /// </summary>
        public const string SystemPrefix = "[System]";

        private ChatMessageRecord(
            ChatMessageKind kind,
            ulong senderSteamId,
            string senderName,
            string body,
            string legacyText)
        {
            Kind = kind;
            SenderSteamId = senderSteamId;
            SenderName = senderName;
            Body = body;
            LegacyText = legacyText;
        }

        /// <summary>The origin of the line.</summary>
        public ChatMessageKind Kind { get; }

        /// <summary>
        /// The sender's Steam ID. Nonzero exactly when <see cref="Kind"/> is
        /// <see cref="ChatMessageKind.Player"/>.
        /// </summary>
        public ulong SenderSteamId { get; }

        /// <summary>
        /// The name shown for a player line. It is a claim made by the sender
        /// and is presentation only; it may be empty when an authenticated
        /// line carried no name. Always empty for other kinds.
        /// </summary>
        public string SenderName { get; }

        /// <summary>
        /// The text after the name (player), after the system prefix (system),
        /// or the whole line (unattributed).
        /// </summary>
        public string Body { get; }

        /// <summary>
        /// The exact string the legacy views showed and the history wire
        /// carries. Kept verbatim so retaining identity changes no byte that
        /// leaves this machine.
        /// </summary>
        public string LegacyText { get; }

        /// <summary>True when a player line carries a name to present.</summary>
        public bool HasSenderName
        {
            get { return SenderName.Length != 0; }
        }

        /// <summary>
        /// A line typed by, or attributed by the caller to, the given Steam
        /// account. A zero Steam ID is not an identity: the result is then an
        /// ordinary legacy line, exactly what was stored before identity was
        /// retained, so a missing identity can never be presented as one.
        /// </summary>
        public static ChatMessageRecord Player(ulong senderSteamId, string name, string body)
        {
            name = name ?? string.Empty;
            body = body ?? string.Empty;
            string legacyText = LobbyChatLine.Compose(name, body);
            if (senderSteamId == 0UL)
                return FromLegacy(legacyText);

            return new ChatMessageRecord(
                ChatMessageKind.Player, senderSteamId, name, body, legacyText);
        }

        /// <summary>
        /// A live line received from a lobby member. The Steam ID is the
        /// transport sender; the name is only what that sender wrote before
        /// the first colon. The legacy text is the received line verbatim.
        ///
        /// A line carrying the system prefix stays a system line: other peers
        /// broadcast their ready notices that way, and the wire has no field
        /// that would tell such a notice from a typed line. A line without a
        /// usable name is still attributed to its sender, with an empty name.
        /// </summary>
        public static ChatMessageRecord FromPeerLine(ulong senderSteamId, string line)
        {
            line = line ?? string.Empty;
            if (senderSteamId == 0UL || IsSystemLine(line))
                return FromLegacy(line);

            string claimedName;
            string body;
            if (LobbyChatLine.TrySplitClaimedPlayerLine(line, out claimedName, out body))
            {
                return new ChatMessageRecord(
                    ChatMessageKind.Player, senderSteamId, claimedName, body, line);
            }

            return new ChatMessageRecord(
                ChatMessageKind.Player, senderSteamId, string.Empty, line, line);
        }

        /// <summary>
        /// A line that arrives as text only: a local notice, or a line replayed
        /// from the host's history. It never yields an identity, even when the
        /// text looks like "Name: message": a display name is not an owner.
        /// </summary>
        public static ChatMessageRecord FromLegacy(string text)
        {
            text = text ?? string.Empty;
            if (IsSystemLine(text))
            {
                return new ChatMessageRecord(
                    ChatMessageKind.System,
                    0UL,
                    string.Empty,
                    text.Substring(SystemPrefix.Length).TrimStart(),
                    text);
            }

            return new ChatMessageRecord(
                ChatMessageKind.Unattributed, 0UL, string.Empty, text, text);
        }

        /// <summary>True when the text carries the reserved system prefix.</summary>
        public static bool IsSystemLine(string text)
        {
            return text != null && text.StartsWith(SystemPrefix, StringComparison.Ordinal);
        }
    }
}
