using System;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>The outcome of asking whether the lobby may delete one save slot.</summary>
    internal enum SaveSlotDeletionDecision
    {
        Allowed,
        /// <summary>The slot is the selected slot of a host start that is still current.</summary>
        HeldByHostStart,
        /// <summary>A start is waiting for the keepers of new players to be published.</summary>
        NewcomerEnrollment,
        /// <summary>The slot is the one a started game was loaded from.</summary>
        LoadedGame,
        /// <summary>The slot has no usable filename, so what it names cannot be told.</summary>
        Invalid
    }

    /// <summary>
    /// Decides whether the host's lobby may delete a save slot that something
    /// may be using. Pure: the caller reads the live state and passes it in, once
    /// when the confirmation is requested and again right before the delete.
    /// What a delete removes is not decided here.
    /// </summary>
    internal static class SaveSlotDeletionPolicy
    {
        internal static SaveSlotDeletionDecision Decide(string filename,
            bool heldByHostStart, bool newcomerEnrollmentActive, bool gameStarted,
            string loadedFilename)
        {
            if (string.IsNullOrEmpty(filename))
                return SaveSlotDeletionDecision.Invalid;
            if (heldByHostStart)
                return SaveSlotDeletionDecision.HeldByHostStart;
            // An enrollment publishes into the selected slot, and the lobby cannot
            // tell from here which one it is, so every delete waits for it.
            if (newcomerEnrollmentActive)
                return SaveSlotDeletionDecision.NewcomerEnrollment;
            // A started game with no loaded filename cannot be told apart from
            // this slot: refuse rather than guess.
            if (gameStarted && (string.IsNullOrEmpty(loadedFilename) ||
                    string.Equals(filename, loadedFilename, StringComparison.Ordinal)))
                return SaveSlotDeletionDecision.LoadedGame;
            return SaveSlotDeletionDecision.Allowed;
        }

        /// <summary>The chat line that tells the host why a delete was refused.</summary>
        internal static string RefusalMessage(SaveSlotDeletionDecision decision)
        {
            switch (decision)
            {
                case SaveSlotDeletionDecision.HeldByHostStart:
                    return "[System] This save is being used to start the game, so it cannot be deleted.";
                case SaveSlotDeletionDecision.NewcomerEnrollment:
                    return "[System] Keepers for new players are still being created; saves cannot be deleted until that finishes.";
                case SaveSlotDeletionDecision.LoadedGame:
                    return "[System] This save belongs to the game that is running, so it cannot be deleted.";
                case SaveSlotDeletionDecision.Invalid:
                    return "[System] This save could not be identified, so it was not deleted.";
                default:
                    return string.Empty;
            }
        }
    }
}
