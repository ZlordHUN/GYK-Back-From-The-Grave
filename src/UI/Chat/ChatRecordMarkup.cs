using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// NGUI markup for one retained chat line in the lobby panel and the
    /// pause-menu Chat tab. It is kept apart from the two panel components so
    /// the rule can be executed without the game engine.
    ///
    /// System and unattributed lines produce exactly the markup the panels
    /// built from plain strings, so retaining identity changes nothing a
    /// player already sees. A player line is split by its record, never by
    /// searching the text for a colon, and its name and body are neutralised
    /// with <see cref="ChatHistoryEntry.Literal"/> so neither can inject
    /// formatting or imitate the system prefix.
    ///
    /// The panels draw the entry forms, which add the sender-only outline
    /// mask; the string forms remain the definition of the colours and of
    /// every line that has no recorded sender.
    /// </summary>
    internal static class ChatRecordMarkup
    {
        private const string NameHex = "DFAA6C";
        private const string BodyHex = "A4A2AC";
        private const string NameOpen = "[" + NameHex + "]";
        private const string BodyOpen = "[" + BodyHex + "]";
        private const string Close = "[-]";
        private const string NameSeparator = ": ";

        /// <summary>
        /// The text the lobby panel word-wraps for a record. A player line is
        /// neutralised before wrapping so the wrapped lines need no further
        /// escaping; other kinds wrap their legacy string unchanged.
        /// </summary>
        public static string WrapSource(ChatMessageRecord record)
        {
            if (record == null)
                return string.Empty;
            if (record.Kind != ChatMessageKind.Player)
                return record.LegacyText;

            string name = PlayerName(record);
            string body = ChatHistoryEntry.Literal(record.Body);
            return name.Length == 0 ? body : name + NameSeparator + body;
        }

        /// <summary>
        /// Appends the coloured display lines for a record whose
        /// <see cref="WrapSource"/> text was wrapped into the given lines.
        /// </summary>
        public static void AppendLobbyLines(
            ChatMessageRecord record, string[] wrappedLines, List<string> lines)
        {
            if (record == null || wrappedLines == null || lines == null)
                return;

            if (record.Kind == ChatMessageKind.System)
            {
                for (int i = 0; i < wrappedLines.Length; i++)
                {
                    string line = wrappedLines[i];
                    if (i == 0)
                    {
                        int prefix = ChatMessageRecord.SystemPrefix.Length;
                        string body = line.Length > prefix
                            ? line.Substring(prefix).TrimStart()
                            : string.Empty;
                        lines.Add(NameOpen + ChatMessageRecord.SystemPrefix + Close + " " +
                            BodyOpen + body + Close);
                    }
                    else
                    {
                        lines.Add(BodyOpen + line + Close);
                    }
                }
                return;
            }

            if (record.Kind == ChatMessageKind.Player)
            {
                // The name is known from the record. Only the first wrapped
                // line can begin with it; a colon later in the body is text.
                string name = PlayerName(record);
                for (int i = 0; i < wrappedLines.Length; i++)
                {
                    string line = wrappedLines[i];
                    if (i == 0 && name.Length != 0 &&
                        line.StartsWith(name + ":", StringComparison.Ordinal))
                    {
                        lines.Add(NameOpen + name + Close + BodyOpen +
                            line.Substring(name.Length) + Close);
                    }
                    else
                    {
                        lines.Add(BodyOpen + line + Close);
                    }
                }
                return;
            }

            // Unattributed text has no recorded name, so it keeps the legacy
            // first-colon colouring. That is colour only: it assigns no owner.
            for (int i = 0; i < wrappedLines.Length; i++)
                lines.Add(LegacyColonLine(wrappedLines[i]));
        }

        /// <summary>The single display line the in-game Chat tab shows for a record.</summary>
        public static string InGameLine(ChatMessageRecord record)
        {
            if (record == null)
                return BodyOpen + Close;

            if (record.Kind == ChatMessageKind.System)
            {
                return NameOpen + ChatMessageRecord.SystemPrefix + Close + " " + BodyOpen +
                    record.LegacyText.Substring(ChatMessageRecord.SystemPrefix.Length) + Close;
            }

            if (record.Kind == ChatMessageKind.Player)
            {
                string name = PlayerName(record);
                string body = ChatHistoryEntry.Literal(record.Body);
                return name.Length == 0
                    ? BodyOpen + body + Close
                    : NameOpen + name + Close + BodyOpen + NameSeparator + body + Close;
            }

            return LegacyColonLine(record.LegacyText);
        }

        /// <summary>
        /// The entries the lobby panel draws for a record whose
        /// <see cref="WrapSource"/> text was wrapped into the given lines: one
        /// entry per wrapped line, so the panel's line-window scrolling is
        /// unchanged.
        ///
        /// Only the first wrapped line of a player record that still begins
        /// with the recorded name becomes a sender entry, and only that entry
        /// can carry an outline. Every continuation line, and every line of a
        /// system or unattributed record, is ordinary rich text whose mask is
        /// transparent, whatever outline the caller passed: a line without a
        /// recorded sender must never be drawn in a player's tone.
        /// </summary>
        public static void AppendLobbyEntries(
            ChatMessageRecord record,
            string outlineHex,
            string[] wrappedLines,
            List<ChatHistoryEntry> entries)
        {
            if (record == null || wrappedLines == null || entries == null)
                return;

            var lines = new List<string>(wrappedLines.Length);
            AppendLobbyLines(record, wrappedLines, lines);
            string name = record.Kind == ChatMessageKind.Player
                ? PlayerName(record)
                : string.Empty;
            for (int i = 0; i < lines.Count; i++)
            {
                string wrapped = wrappedLines[i];
                if (i == 0 && name.Length != 0 &&
                    wrapped.StartsWith(name + ":", StringComparison.Ordinal))
                {
                    entries.Add(ChatHistoryEntry.PlayerLine(
                        name, wrapped.Substring(name.Length), NameHex, outlineHex, BodyHex));
                }
                else
                {
                    entries.Add(ChatHistoryEntry.RichText(lines[i]));
                }
            }
        }

        /// <summary>
        /// The single entry the in-game Chat tab draws for a record. Only a
        /// player record with a name yields a sender entry; the outline is
        /// ignored for every other kind, for the reason given on
        /// <see cref="AppendLobbyEntries"/>.
        /// </summary>
        public static ChatHistoryEntry InGameEntry(ChatMessageRecord record, string outlineHex)
        {
            if (record != null && record.Kind == ChatMessageKind.Player)
            {
                string name = PlayerName(record);
                if (name.Length != 0)
                {
                    return ChatHistoryEntry.PlayerLine(
                        name, NameSeparator + record.Body, NameHex, outlineHex, BodyHex);
                }
            }

            return ChatHistoryEntry.RichText(InGameLine(record));
        }

        private static string PlayerName(ChatMessageRecord record)
        {
            return ChatHistoryEntry.Literal(record.SenderName)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
        }

        private static string LegacyColonLine(string line)
        {
            line = line ?? string.Empty;
            int colonIndex = line.IndexOf(':');
            if (colonIndex > 0)
            {
                return NameOpen + line.Substring(0, colonIndex) + Close +
                    BodyOpen + line.Substring(colonIndex) + Close;
            }

            return BodyOpen + line + Close;
        }
    }
}
