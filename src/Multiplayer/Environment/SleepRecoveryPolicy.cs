using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Rate basis of a personal recovery. Only the local player's own character
    /// recovers while it is in bed. Its energy and hp rise through the native
    /// SleepGUI loop, which adds <c>Time.deltaTime * rate</c> each update
    /// (SleepGUI.cs:75, 85), so the gain scales with the machine's
    /// <c>Time.timeScale</c>. The local machine runs at 1 while the party has not
    /// authorized fast-forward, and at 10 only once it has.
    /// </summary>
    internal enum RecoveryRate
    {
        /// <summary>Not a personal recovery: a remote character, or not asleep.</summary>
        None = 0,

        /// <summary>The local sleeper waits for the party at ordinary game time.</summary>
        Ordinary = 1,

        /// <summary>The party authorized unanimous fast-forward on this machine.</summary>
        FastForward = 2,
    }

    /// <summary>
    /// Decision 70: a resting character recovers at ordinary game time while the
    /// others keep playing. Fast-forward changes only the time scale and the rate
    /// basis; it does not hold or grant any recovery.
    /// </summary>
    internal static class SleepRecoveryPolicy
    {
        /// <summary>
        /// Personal recovery belongs to the local player's own character only.
        /// A remote character never recovers through this rule, whether or not
        /// its owner is asleep.
        /// </summary>
        internal static RecoveryRate PersonalRecoveryRate(
            bool targetIsLocalCharacter, bool localSleeping, bool fastForwardAuthorized)
        {
            if (!targetIsLocalCharacter || !localSleeping)
                return RecoveryRate.None;

            return fastForwardAuthorized
                ? RecoveryRate.FastForward
                : RecoveryRate.Ordinary;
        }

        /// <summary>
        /// A gain is held only when it is a personal recovery and the ledger
        /// refuses its credit. Ordinary-time rest is never held for waiting.
        /// </summary>
        internal static bool AdmitsGain(RecoveryRate rate, bool ledgerAdmitsCredit)
        {
            return rate == RecoveryRate.None || ledgerAdmitsCredit;
        }
    }

    /// <summary>
    /// Records at most one personal recovery credit per character, stat and sleep
    /// session on each frame. A new sleep session for a character replaces that
    /// character's earlier record, so a stale session cannot block a new one. An
    /// unknown character, a zero session or an empty stat is refused.
    /// </summary>
    internal sealed class SleepRecoveryLedger
    {
        private sealed class Entry
        {
            internal ulong Session;
            internal readonly Dictionary<string, int> LastFrameByStat =
                new Dictionary<string, int>();
        }

        private readonly Dictionary<string, Entry> entries =
            new Dictionary<string, Entry>();

        internal int TrackedCharacters => entries.Count;

        internal bool TryAdmit(string character, ulong session, string stat, int frame)
        {
            if (string.IsNullOrEmpty(character) || string.IsNullOrEmpty(stat) || session == 0)
                return false;

            Entry entry;
            if (!entries.TryGetValue(character, out entry) || entry.Session != session)
            {
                entry = new Entry { Session = session };
                entries[character] = entry;
            }

            int lastFrame;
            if (entry.LastFrameByStat.TryGetValue(stat, out lastFrame) && frame <= lastFrame)
                return false;

            entry.LastFrameByStat[stat] = frame;
            return true;
        }

        internal void Forget(string character)
        {
            if (!string.IsNullOrEmpty(character))
                entries.Remove(character);
        }
    }
}
