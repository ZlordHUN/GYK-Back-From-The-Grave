using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// How one typed host save ended, in the only terms the host's save entry needs:
    /// whether the caller's save landed, whether the interim co-op save must still
    /// carry it, and whether a head committed.
    /// </summary>
    internal enum TypedHostSaveKind : byte
    {
        /// <summary>
        /// The typed route did not try (it is off, or the roster is not the host alone).
        /// The interim redirect saves this call and says nothing about it.
        /// </summary>
        NotAttempted = 0,

        /// <summary>
        /// The checkpoint head is published and its native slot is materialized. The
        /// caller's save is done; nothing else is written.
        /// </summary>
        Saved = 1,

        /// <summary>
        /// Nothing was committed by this call (the request was refused, was busy, or
        /// stopped before the head moved). For the host alone the interim redirect still
        /// saves this call; a record round of more than the host cancels the save instead
        /// (its entry decides, see <see cref="CancelledLine"/>).
        /// </summary>
        NotSaved = 2,

        /// <summary>
        /// The publish may have committed: its journal is on disk. This call's head is
        /// not known, so for the host alone the interim redirect still saves this call (a
        /// record round of more than the host cancels the save instead); only a restart
        /// recovers the interrupted checkpoint.
        /// </summary>
        CommitUncertain = 3,

        /// <summary>
        /// No fallback: the caller fails once and nothing else is written. A head may or may not
        /// have committed. Mostly the head committed but its native slot is not refreshed (the head
        /// is the save, and the next save or a restart refreshes the slot). It is also the answer
        /// of a call that made nothing because an earlier head's slot is still owed, or because a
        /// record round holds the writers and would refuse the fallback write; the message says which.
        /// </summary>
        CommittedSlotOwed = 4
    }

    /// <summary>One typed host save answer: its kind and one bounded plain line.</summary>
    internal sealed class TypedHostSaveAnswer
    {
        internal const int MaximumMessageCharacters = 640;

        private TypedHostSaveAnswer(TypedHostSaveKind kind, string message, string plainMessage = null)
        {
            Kind = kind;
            Message = Bound(message);
            PlainMessage = string.IsNullOrEmpty(plainMessage) ? Message : Bound(plainMessage);
        }

        internal TypedHostSaveKind Kind { get; }

        /// <summary>
        /// Why the typed route did not save, or what is owed after a commit. Plain words,
        /// never payload content; empty for <see cref="TypedHostSaveKind.Saved"/> and
        /// <see cref="TypedHostSaveKind.NotAttempted"/>.
        /// </summary>
        internal string Message { get; }

        /// <summary>
        /// The same cause as one plain clause for the chat: no stage or cause names, and the players it
        /// concerns named by the lobby's names. It is the message itself when nothing plainer was given.
        /// The log keeps <see cref="Message"/>.
        /// </summary>
        internal string PlainMessage { get; }

        /// <summary>
        /// True when the caller's save of the host alone must still be written by the interim redirect.
        /// The entry of a record round of more than the host does not ask: such a round that committed
        /// nothing cancels the save.
        /// </summary>
        internal bool NeedsRedirect => Kind == TypedHostSaveKind.NotAttempted ||
            Kind == TypedHostSaveKind.NotSaved || Kind == TypedHostSaveKind.CommitUncertain;

        /// <summary>The plain clause of a save that was cancelled, as the round words it.</summary>
        internal const string CancelledReason = "the save was cancelled";

        /// <summary>
        /// The chat line for a multiplayer save that was cancelled, from the plain reason (a clause the
        /// lobby's names are already in): "The save was cancelled: Alex did not answer in time." A reason
        /// that only says the same thing, or none, is not repeated: "The save was cancelled."
        /// </summary>
        internal static string CancelledLine(string plainReason)
        {
            string reason = plainReason == null ? string.Empty : plainReason.Trim();
            if (reason.Length == 0 ||
                string.Equals(reason.TrimEnd('.'), CancelledReason, StringComparison.OrdinalIgnoreCase))
                return "The save was cancelled.";
            return "The save was cancelled: " + reason +
                (reason.EndsWith(".", StringComparison.Ordinal) ? string.Empty : ".");
        }

        internal static TypedHostSaveAnswer NotAttempted { get; } =
            new TypedHostSaveAnswer(TypedHostSaveKind.NotAttempted, null);

        internal static TypedHostSaveAnswer Saved { get; } =
            new TypedHostSaveAnswer(TypedHostSaveKind.Saved, null);

        internal static TypedHostSaveAnswer NotSaved(string reason, string plainReason = null)
            => new TypedHostSaveAnswer(TypedHostSaveKind.NotSaved, reason, plainReason);

        internal static TypedHostSaveAnswer CommitUncertain(string reason, string plainReason = null)
            => new TypedHostSaveAnswer(TypedHostSaveKind.CommitUncertain, reason, plainReason);

        internal static TypedHostSaveAnswer CommittedSlotOwed(string reason)
            => new TypedHostSaveAnswer(TypedHostSaveKind.CommittedSlotOwed, reason);

        private static string Bound(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            char[] clean = new char[Math.Min(text.Length, MaximumMessageCharacters)];
            for (int i = 0; i < clean.Length; i++)
                clean[i] = char.IsControl(text[i]) ? ' ' : text[i];
            return new string(clean);
        }
    }
}
