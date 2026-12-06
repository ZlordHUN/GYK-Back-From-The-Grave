using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's campaign flag for ordinary sermons: prayed_this_week on the
    /// host's own player. The live implementation reads and writes the native
    /// parameter; the tests supply a fake.
    /// </summary>
    internal interface ISermonStartHostFlag
    {
        /// <summary>True when the host's flag is set. False when the host has no player to read.</summary>
        bool TryReadPrayedThisWeek(out bool spent);

        /// <summary>Sets the host's flag to one, as the campaign writer. False when it could not be written.</summary>
        bool TryMarkPrayedThisWeek();

        /// <summary>Clears the host's flag to zero, when the host gives an abandoned start back. False when it could not be written.</summary>
        bool TryClearPrayedThisWeek();
    }

    /// <summary>
    /// The host's live inputs for sermon.start:v1 (decision 78). The composition
    /// reads <see cref="Current"/> when it registers the route. A composition
    /// without them refuses every sermon start.
    /// </summary>
    internal sealed class SermonStartHostSeams
    {
        public static readonly SermonStartHostSeams Unavailable = new SermonStartHostSeams(null, null);

        private static SermonStartHostSeams installed = Unavailable;

        public SermonStartHostSeams(ISermonStartHostFlag flag, Func<float> clockSeconds)
        {
            Flag = flag;
            ClockSeconds = clockSeconds;
        }

        public ISermonStartHostFlag Flag { get; }

        /// <summary>The host clock, in seconds. It bounds how long a winning start holds its church.</summary>
        public Func<float> ClockSeconds { get; }

        public static SermonStartHostSeams Current => installed;

        public static void Install(SermonStartHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
