using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A counter for one kind of refusal or observed edit on a gameplay lane, and
    /// the rule for which occurrences earn a log line. Phase A (S13e) lanes keep
    /// their pure refusals and their observe-first decisions countable and
    /// bounded with it: the first sixteen occurrences are written in full, then
    /// one line each time the count reaches a power of two, so a flood cannot
    /// fill the log and a persistent gap still shows. It holds no clock and no
    /// reference to the game, so the portable suites run it.
    /// </summary>
    internal sealed class LaneObserver
    {
        /// <summary>Occurrences written in full before the lines thin out.</summary>
        internal const int FullLines = 16;

        /// <summary>The longest name a log line carries.</summary>
        internal const int MaxNameLength = 64;

        private int count;

        /// <summary>Occurrences recorded since the last reset.</summary>
        internal int Count => count;

        /// <summary>
        /// Counts one more occurrence and says whether it earns a log line.
        /// The count stops at the largest int rather than wrapping.
        /// </summary>
        internal bool Record()
        {
            if (count < int.MaxValue) count++;
            return IsLogged(count);
        }

        /// <summary>Starts a new sync session's count.</summary>
        internal void Reset() => count = 0;

        /// <summary>
        /// Whether the occurrence with this running count is written: the
        /// first <see cref="FullLines"/>, then every power of two. A count
        /// below one is a corrupt or unused counter and writes nothing.
        /// </summary>
        internal static bool IsLogged(int occurrence) =>
            occurrence >= 1 && (occurrence <= FullLines || (occurrence & (occurrence - 1)) == 0);

        /// <summary>
        /// A peer-supplied name as one bounded run of printable ASCII (a space
        /// included), so a log line stays one line whatever the name holds.
        /// </summary>
        internal static string Name(string value)
        {
            if (string.IsNullOrEmpty(value)) return "none";
            int length = value.Length < MaxNameLength ? value.Length : MaxNameLength;
            var builder = new StringBuilder(length + 3);
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                builder.Append(c >= ' ' && c <= '~' ? c : '?');
            }
            if (value.Length > MaxNameLength) builder.Append("...");
            return builder.ToString();
        }
    }
}
