using System.Collections.Generic;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    // What the text event lane checks beyond "a remote player sent this"
    // (Phase A, S13e). Two rules are pure refusals, because a real sender never
    // trips them: a craft id that names no craft definition, and a
    // presentation-advance body that names neither a technology nor a tutorial
    // popup, or carries no well-formed popup ID. Two things are observed and
    // still applied, because a legitimate path can trip them: a technology
    // unlock whose parents are not all unlocked on the host (story scripts
    // unlock technologies without their prerequisites), and an advance for a
    // popup this game has not got open, or for a popup other than the one open
    // (an earlier one, or one with another ID).
    // Each is counted and writes its first sixteen log lines and then one per
    // power of two. The cost of a technology cannot be checked here, because
    // technology points are each player's own.
    public partial class TechSync
    {
        private readonly LaneObserver refusedCrafts = new LaneObserver();
        private readonly LaneObserver refusedAdvances = new LaneObserver();
        private readonly LaneObserver missingPrerequisites = new LaneObserver();
        private readonly LaneObserver unmatchedAdvances = new LaneObserver();
        // Peers whose presentation-advance frame was refused for not being the
        // host's, by steam id. Cleared with the other observers at each session.
        private readonly HashSet<ulong> peersRefusedAsAdvanceSender = new HashSet<ulong>();

        internal int RefusedCraftCount => refusedCrafts.Count;
        internal int RefusedAdvanceCount => refusedAdvances.Count;
        internal int MissingPrerequisiteCount => missingPrerequisites.Count;
        internal int UnmatchedAdvanceCount => unmatchedAdvances.Count;

        private void ResetEventObservers()
        {
            refusedCrafts.Reset();
            refusedAdvances.Reset();
            missingPrerequisites.Reset();
            unmatchedAdvances.Reset();
            peersRefusedAsAdvanceSender.Clear();
        }

        // A craft the game defines: a craft definition or an object (build)
        // craft definition. Every unlock a native script or a technology makes
        // names one of them, so any other id is not a craft unlock.
        private static bool IsRealCraftDefinition(string craftId)
        {
            GameBalance balance = GameBalance.me;
            return balance != null &&
                (balance.GetDataOrNull<CraftDefinition>(craftId) != null ||
                 balance.GetDataOrNull<ObjectCraftDefinition>(craftId) != null);
        }

        private void NoteRefusedCraft(CSteamID sender, string craftId)
        {
            if (!refusedCrafts.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused craft unlock event from {sender}: no craft definition has the id " +
                $"'{LaneObserver.Name(craftId)}' (refused crafts so far: {refusedCrafts.Count})");
        }

        // The host applies a technology unlock a remote peer reports. When a
        // parent of the technology is not unlocked on the host, the host notes
        // it and still applies the unlock.
        private void ObserveTechPrerequisites(CSteamID sender, TechDefinition tech, GameSave save)
        {
            if (tech?.parents == null || save?.unlocked_techs == null) return;
            for (int i = 0; i < tech.parents.Count; i++)
            {
                TechDefinition parent = tech.parents[i];
                if (parent == null || save.unlocked_techs.Contains(parent.id)) continue;
                if (!missingPrerequisites.Record()) return;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Observed technology unlock '{LaneObserver.Name(tech.id)}' from {sender} " +
                    $"while its parent '{LaneObserver.Name(parent.id)}' is not unlocked on the host; " +
                    $"applied, not enforced (so far: {missingPrerequisites.Count})");
                return;
            }
        }

        private void NoteRefusedAdvance(CSteamID sender, string presentationKind)
        {
            if (!refusedAdvances.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused presentation advance from {sender}: '{LaneObserver.Name(presentationKind)}' " +
                $"names neither a technology nor a tutorial popup with a well-formed popup id " +
                $"(refused advances so far: {refusedAdvances.Count})");
        }

        // The host's steam id, which only a member's host command path knows. A
        // host, or a member with no path open, is not the authoritative host.
        private static bool IsAuthoritativeHost(CSteamID sender)
        {
            return TechPopupConfirmSend.IsAuthoritativeHost(sender);
        }

        // A presentation-advance from a peer that is not the host decides nothing.
        // It is logged once per peer for the session.
        private void NoteAdvanceFromNonHost(CSteamID sender)
        {
            if (!peersRefusedAsAdvanceSender.Add(sender.m_SteamID)) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused presentation advance from {sender}: only the host announces a " +
                "confirmed popup; nothing is applied (logged once per peer for this session)");
        }

        // A confirmation for a popup this game does not have open: counted with the
        // unmatched advances, and it commits nothing.
        private void NoteUnmatchedConfirmation(string presentationKind)
        {
            if (!unmatchedAdvances.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused confirmation of '{LaneObserver.Name(presentationKind)}': this game has no " +
                $"such popup open; nothing is committed (so far: {unmatchedAdvances.Count})");
        }

        private void ObserveUnmatchedAdvance(CSteamID sender, string presentationKind)
        {
            if (!unmatchedAdvances.Record()) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Observed presentation advance '{presentationKind}' from {sender} while this game " +
                $"has no such popup open; nothing is committed (so far: {unmatchedAdvances.Count})");
        }
    }
}
