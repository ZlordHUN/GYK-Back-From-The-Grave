using System;

namespace GraveyardKeeperCoop.Utils
{
    /// <summary>
    /// The text shape of a lobby chat line, "Name: message". The wire carries
    /// only this string, so the name in it is a claim written by the sender and
    /// nothing more. Splitting it lives here, away from the Steam-bound
    /// receiver, so the rule can be executed by a portable harness and so no
    /// caller is tempted to treat the claimed name as the sender's identity.
    /// </summary>
    public static class LobbyChatLine
    {
        /// <summary>
        /// The longest line the lobby lane accepts; the receiver refuses longer
        /// content before it reaches this class.
        /// </summary>
        public const int MaxLineCharacters = 2048;

        /// <summary>
        /// The longest claimed name that is presented as a name. Steam persona
        /// names are far shorter; a longer prefix is ordinary message text that
        /// happens to contain a colon.
        /// </summary>
        public const int MaxClaimedNameCharacters = 64;

        private const string NameSeparator = ": ";

        /// <summary>
        /// The legacy line for a name and a message, exactly as the three local
        /// senders have always built it.
        /// </summary>
        public static string Compose(string name, string body)
        {
            return (name ?? string.Empty) + NameSeparator + (body ?? string.Empty);
        }

        /// <summary>
        /// Splits a received line at its first colon into the name the sender
        /// claims and the message. Refused, with both outputs empty, when the
        /// line is missing, over the lane bound, carries the system prefix, has
        /// no colon after its first character, or claims an empty or over-long
        /// name. A refusal is not an error: the line is simply one without a
        /// presentable name.
        /// </summary>
        public static bool TrySplitClaimedPlayerLine(
            string content, out string claimedName, out string body)
        {
            claimedName = string.Empty;
            body = string.Empty;
            if (string.IsNullOrEmpty(content) || content.Length > MaxLineCharacters)
                return false;
            if (ChatMessageRecord.IsSystemLine(content))
                return false;

            int colonIndex = content.IndexOf(':');
            if (colonIndex <= 0)
                return false;

            string name = content.Substring(0, colonIndex).Trim();
            if (name.Length == 0 || name.Length > MaxClaimedNameCharacters)
                return false;

            claimedName = name;
            body = content.Substring(colonIndex + 1).Trim();
            return true;
        }
    }
}
