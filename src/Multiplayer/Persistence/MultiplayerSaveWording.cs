using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The plain words of a multiplayer save (Phase A slice NP3): what the host and the player who asked
    /// for it are told, named by the names the lobby shows and never by Steam ids. A reason is a clause
    /// that follows "The save was cancelled: " and carries no full stop, so it also fits inside the entry's
    /// "... (reason); this save went to a separate co-op save instead." line. Nothing here reads the
    /// game, the lobby or a clock: the names come in as a function, and an unknown name, or one that is
    /// only a number the way an id is, is "a player".
    /// </summary>
    internal static class MultiplayerSaveWording
    {
        internal const string UnknownPlayer = "a player";

        internal const int MaximumNameCharacters = 32;

        // A SteamID64 is seventeen digits; a name that is only fifteen or more digits is an id that
        // was written where a name should be.
        private const int IdLikeDigits = 15;

        // ------------------------------------------------------------------------
        // Names

        /// <summary>One player's name for a chat line; never the id, never empty, never a control character.</summary>
        internal static string NameOf(Func<ulong, string> nameOf, ulong steamId)
        {
            string name = null;
            try { name = nameOf == null ? null : nameOf(steamId); }
            catch (Exception) { name = null; }
            return Clean(name);
        }

        /// <summary>
        /// "Alex", "Alex and Maria", "Alex, Maria and Sam"; "a player" for none, and "2 players" when the
        /// lobby has a name for none of several.
        /// </summary>
        internal static string NamesOf(Func<ulong, string> nameOf, ulong[] members)
        {
            if (members == null || members.Length == 0) return UnknownPlayer;
            var names = new List<string>(members.Length);
            bool anyKnown = false;
            for (int i = 0; i < members.Length; i++)
            {
                string name = NameOf(nameOf, members[i]);
                if (name != UnknownPlayer) anyKnown = true;
                names.Add(name);
            }
            if (names.Count == 1) return names[0];
            // Players the lobby has no name for are counted, not listed one by one.
            if (!anyKnown)
                return names.Count.ToString(CultureInfo.InvariantCulture) + " players";
            var text = new StringBuilder();
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0) text.Append(i == names.Count - 1 ? " and " : ", ");
                text.Append(names[i]);
            }
            return text.ToString();
        }

        private static string Clean(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return UnknownPlayer;
            var clean = new StringBuilder(Math.Min(name.Length, MaximumNameCharacters));
            bool onlyDigits = true;
            for (int i = 0; i < name.Length && clean.Length < MaximumNameCharacters; i++)
            {
                char c = name[i];
                if (char.IsControl(c)) c = ' ';
                if (c < '0' || c > '9') onlyDigits = false;
                clean.Append(c);
            }
            string text = clean.ToString().Trim();
            if (text.Length == 0) return UnknownPlayer;
            if (onlyDigits && text.Length >= IdLikeDigits) return UnknownPlayer;
            // Steam answers "[unknown]" for a player whose name it does not have.
            if (string.Equals(text, "[unknown]", StringComparison.OrdinalIgnoreCase)) return UnknownPlayer;
            return text;
        }

        // ------------------------------------------------------------------------
        // Why a save did not happen

        /// <summary>
        /// Why a record round failed on its own, before or instead of the coordinator: a clause. The
        /// players it concerns (the ones that did not answer, could not be reached, have a trade or station work
        /// that is not settled, or hold tracked story items) are named from <paramref name="affected"/>.
        /// <paramref name="block"/> is what a lane found when it refused to prepare a player (the host's own
        /// line has it; the wire does not carry it, so a requester's line passes none). Without it the trade and
        /// station causes say only what is true of every kind they cover (a trade, or station work, "that is not
        /// settled yet"); with it the host's line is exact ("has a trade open", "is working at a work station",
        /// "has trade items that are still held"), and it sharpens the "could not be reached" clause of
        /// <see cref="HostCheckpointRoundCause.AskRefused"/>.
        /// </summary>
        internal static string RoundFailure(HostCheckpointRoundCause cause, ulong[] affected,
            Func<ulong, string> nameOf, SaveAskBlock block = SaveAskBlock.None)
        {
            bool several = affected != null && affected.Length > 1;
            switch (cause)
            {
                case HostCheckpointRoundCause.Disabled:
                    return "saving with other players is not available yet";
                case HostCheckpointRoundCause.FreezeRefused:
                    return "the game could not be paused for the save";
                case HostCheckpointRoundCause.AskRefused:
                    return AskRefusedClause(affected, nameOf, block, several);
                case HostCheckpointRoundCause.MemberNotEnrolled:
                    return NamesOf(nameOf, affected) + (several ? " have" : " has") +
                        " not been added to this save yet";
                case HostCheckpointRoundCause.ParentUnavailable:
                    return "the last save of this campaign could not be read";
                case HostCheckpointRoundCause.Deadline:
                    return NamesOf(nameOf, affected) + " did not answer in time";
                case HostCheckpointRoundCause.CensusChanged:
                    return "players joined or left during the save";
                case HostCheckpointRoundCause.AuthorityLost:
                    return "the session changed during the save";
                case HostCheckpointRoundCause.HeadChanged:
                    return "the campaign moved on during the save";
                case HostCheckpointRoundCause.Cancelled:
                    return TypedHostSaveAnswer.CancelledReason;
                case HostCheckpointRoundCause.IntervalPresent:
                    return "this game has an unfinished record of player actions that this version " +
                        "cannot save around yet";
                case HostCheckpointRoundCause.IntervalUnreadable:
                    return "this game's record of player actions could not be read";
                case HostCheckpointRoundCause.ArtifactCustody:
                    if (affected == null || affected.Length == 0)
                        return "a keeper holds a tracked story item this version cannot save yet";
                    return several
                        ? "the keepers of " + NamesOf(nameOf, affected) +
                            " hold tracked story items this version cannot save yet"
                        : NameOf(nameOf, affected[0]) + "'s keeper holds a tracked story item " +
                            "this version cannot save yet";
                case HostCheckpointRoundCause.RecoveryRequired:
                    return "an earlier save was interrupted and may have been written; restart the " +
                        "game to recover it";
                case HostCheckpointRoundCause.TradeOpen:
                    return TradeClause(affected, nameOf, block, several);
                case HostCheckpointRoundCause.StationInUse:
                    return StationClause(affected, nameOf, block, several);
                default:
                    return "something unexpected happened inside the game (see the log)";
            }
        }

        // The wire never names the host (it is never asked), so a failure that names nobody and is about a
        // player's own trade or station is the host's own. The host's own line has the host named by the lobby.
        private static string TheHostOrNames(Func<ulong, string> nameOf, ulong[] affected)
            => affected == null || affected.Length == 0 ? "the host" : NamesOf(nameOf, affected);

        // The cause covers an open trade, a trade whose commit or cancellation is still on the way and trade items
        // still held (a parked refund can last the whole session), so the clause the wire carries is only the
        // one that is true of all three. The host's own line has the kind and says it exactly.
        private static string TradeClause(ulong[] affected, Func<ulong, string> nameOf, SaveAskBlock block,
            bool several)
        {
            string who = TheHostOrNames(nameOf, affected);
            switch (block)
            {
                case SaveAskBlock.TradeOpen:
                    return who + (several ? " have" : " has") + " a trade open";
                case SaveAskBlock.TradeItemsHeld:
                    return who + (several ? " have" : " has") + " trade items that are still held";
                default:
                    return several
                        ? who + " have trades that are not settled yet"
                        : who + " has a trade that is not settled yet";
            }
        }

        // The cause covers a live station lease and the seconds after one ends, a kept item boundary and a craft
        // settlement whose order is out (which concerns a payer who may be elsewhere). The clause the wire carries
        // is the one that is true of all of them; the host's own line says "working at a work station" only for
        // a live lease.
        private static string StationClause(ulong[] affected, Func<ulong, string> nameOf, SaveAskBlock block,
            bool several)
        {
            string who = TheHostOrNames(nameOf, affected);
            if (block == SaveAskBlock.StationInUse)
                return several ? who + " are working at work stations" : who + " is working at a work station";
            return several
                ? who + " have work at stations that are not settled yet"
                : who + " has work at a station that is not settled yet";
        }

        // "could not be reached" is the clause for a player the host could not ask. A lane that found why (a
        // chest move, an item use or a pickup not settled yet) sharpens it for the host's own line, which has
        // the kind; the requester's line has none.
        private static string AskRefusedClause(ulong[] affected, Func<ulong, string> nameOf, SaveAskBlock block,
            bool several)
        {
            string who = NamesOf(nameOf, affected);
            switch (block)
            {
                case SaveAskBlock.ChestMoveWaiting:
                    return who + (several ? " have" : " has") + " a chest move that has not settled yet";
                case SaveAskBlock.PersonalUseWaiting:
                    return who + (several ? " are still using items" : " is still using an item");
                case SaveAskBlock.PickupWaiting:
                    return who + (several ? " have" : " has") + " a pickup that is not collected yet";
                default:
                    return who + " could not be reached";
            }
        }

        /// <summary>
        /// The line a member reads when this game cannot answer the host's ask because a lane of the member's
        /// own is not settled (Phase A P2A-S2): why no character is sent, in the member's own words. The save
        /// is then cancelled when the host's time is up, and the host and the requester read who did not
        /// answer. Never an id, never a payload.
        /// </summary>
        internal static string MemberCannotAnswer(SaveAskBlock block)
        {
            string why;
            switch (block)
            {
                case SaveAskBlock.TradeOpen:
                    why = "you have a trade open";
                    break;
                case SaveAskBlock.TradeInTransit:
                    why = "a trade of yours has not finished settling";
                    break;
                case SaveAskBlock.TradeItemsHeld:
                    why = "items of a trade of yours are still held and not in your bag yet";
                    break;
                case SaveAskBlock.StationInUse:
                    why = "you are working at a work station";
                    break;
                case SaveAskBlock.CraftSettling:
                    why = "a craft of yours has not finished settling";
                    break;
                case SaveAskBlock.ChestMoveWaiting:
                    why = "a chest move of yours is waiting for the host";
                    break;
                case SaveAskBlock.PersonalUseWaiting:
                    why = "an item you used is still being confirmed";
                    break;
                case SaveAskBlock.PickupWaiting:
                    why = "an item you picked up is still being confirmed";
                    break;
                default:
                    why = "something of yours is still being settled";
                    break;
            }
            return "Your game could not answer the host's save: " + why + ".";
        }

        /// <summary>Why a checkpoint the coordinator started stopped, at the step it stopped at: a clause.</summary>
        internal static string CoordinatorFailure(HostCheckpointStage stage, HostCheckpointCause cause)
        {
            switch (cause)
            {
                case HostCheckpointCause.CensusChanged:
                    return "players joined or left during the save";
                case HostCheckpointCause.AuthorityLost:
                    return "the session changed during the save";
                case HostCheckpointCause.HeadChanged:
                    return "the campaign moved on during the save";
                case HostCheckpointCause.Aborted:
                    return TypedHostSaveAnswer.CancelledReason;
                case HostCheckpointCause.Fault:
                case HostCheckpointCause.InvalidOutput:
                    return "something unexpected happened inside the game (see the log)";
            }
            switch (stage)
            {
                case HostCheckpointStage.Parent:
                    return "the last save of this campaign could not be read";
                case HostCheckpointStage.Cut:
                case HostCheckpointStage.Reserve:
                    return "the game could not be held still for the save";
                case HostCheckpointStage.Records:
                    return "a character could not be saved";
                case HostCheckpointStage.Capture:
                    return "the world could not be captured";
                case HostCheckpointStage.GrantTip:
                case HostCheckpointStage.Receipts:
                    return "the campaign's records could not be put together";
                case HostCheckpointStage.Positions:
                    return "the players' positions could not be saved";
                case HostCheckpointStage.Compose:
                case HostCheckpointStage.Seal:
                    return "the save could not be put together";
                case HostCheckpointStage.Publish:
                    return "the save could not be written";
                case HostCheckpointStage.Materialize:
                    return "the save was made, but the host's save file could not be refreshed yet";
                default:
                    return "the save did not go through";
            }
        }

        /// <summary>Why a request was answered Busy or Rejected without starting anything: a clause.</summary>
        internal static string RefusalReason(HostCheckpointReason reason, long retryAfterMilliseconds)
        {
            switch (reason)
            {
                case HostCheckpointReason.InFlight:
                    return "another save is running";
                case HostCheckpointReason.OtherCutOpen:
                    return "another save is holding the game";
                case HostCheckpointReason.InvalidRequest:
                    return "the request was not valid";
                case HostCheckpointReason.CensusUnavailable:
                    return "the players could not be read";
                case HostCheckpointReason.NotHost:
                    return "only the host can save the campaign";
                case HostCheckpointReason.SessionMismatch:
                    return "the request is for another session";
                case HostCheckpointReason.RequesterNotAdmitted:
                    return "the requester is not an admitted player";
                case HostCheckpointReason.NoCampaignHead:
                    return "this game has no campaign save to continue";
                case HostCheckpointReason.SavingDisabled:
                    return "saving with other players is turned off on the host";
                case HostCheckpointReason.RateLimited:
                    return "too soon after the last save; try again in " + Seconds(retryAfterMilliseconds);
                default:
                    return "the save was refused";
            }
        }

        private static string Seconds(long milliseconds)
        {
            long seconds = milliseconds <= 0L ? 1L : (milliseconds + 999L) / 1000L;
            return seconds.ToString(CultureInfo.InvariantCulture) + (seconds == 1L ? " second" : " seconds");
        }

        // ------------------------------------------------------------------------
        // The lines

        /// <summary>The clause for a finished round (no leading "The save was cancelled"); empty for an accepted one.</summary>
        internal static string Reason(HostCheckpointRoundResult result, Func<ulong, string> nameOf)
        {
            if (result == null) return "the save did not go through";
            if (result.Kind == HostCheckpointRoundResultKind.Failed)
                return RoundFailure(result.Cause, result.CopyMissingMembers(), nameOf, result.AskBlock);
            HostCheckpointResult answer = result.Coordinator;
            if (answer == null) return "the save did not go through";
            switch (answer.Kind)
            {
                case HostCheckpointResultKind.Accepted:
                    return string.Empty;
                case HostCheckpointResultKind.Busy:
                case HostCheckpointResultKind.Rejected:
                    return RefusalReason(answer.Reason, answer.RetryAfterMilliseconds);
                default:
                    return CoordinatorFailure(answer.Stage, answer.Cause);
            }
        }

        /// <summary>
        /// The line the host reads when a round another player asked for ended: who saved, or why
        /// the save did not happen. The requester is named by the lobby's name.
        /// </summary>
        internal static string ForHost(string requesterName, HostCheckpointRoundResult result,
            Func<ulong, string> nameOf)
        {
            string who = string.IsNullOrWhiteSpace(requesterName) ? UnknownPlayer : requesterName;
            if (result != null && result.Kind == HostCheckpointRoundResultKind.Answered &&
                result.Coordinator != null)
            {
                HostCheckpointResult answer = result.Coordinator;
                if (answer.IsAccepted) return who + " saved the game.";
                if (answer.Kind == HostCheckpointResultKind.Failed &&
                    answer.Stage == HostCheckpointStage.Materialize && answer.Head != null)
                    return who + " saved the game, but the save file could not be refreshed yet.";
                if (answer.Kind == HostCheckpointResultKind.Busy ||
                    answer.Kind == HostCheckpointResultKind.Rejected)
                    return "Save not started for " + who + ": " +
                        RefusalReason(answer.Reason, answer.RetryAfterMilliseconds) + ".";
            }
            return TypedHostSaveAnswer.CancelledLine(Reason(result, nameOf));
        }

        /// <summary>
        /// The line the player who asked for a save reads when the host answered, or null when the answer
        /// only says the save has begun. The wire result names members by id; the lobby's names replace
        /// them here.
        /// </summary>
        internal static string ForRequester(MultiplayerSaveResult result, Func<ulong, string> nameOf)
        {
            if (result == null) return null;
            switch (result.Status)
            {
                case MultiplayerSaveResultStatus.Started:
                    return null;
                case MultiplayerSaveResultStatus.Accepted:
                    return "The game is saved.";
                case MultiplayerSaveResultStatus.Busy:
                case MultiplayerSaveResultStatus.Rejected:
                    return "Save not started: " + RefusalReason(result.Reason, result.RetryAfterMilliseconds) + ".";
                default:
                    if (result.Stage == HostCheckpointStage.Materialize &&
                        result.RoundCause == HostCheckpointRoundCause.None)
                        return "The game is saved, but the host's save file could not be refreshed yet.";
                    string clause = result.RoundCause != HostCheckpointRoundCause.None
                        ? RoundFailure(result.RoundCause, result.CopyMissing(), nameOf)
                        : CoordinatorFailure(result.Stage, result.Cause);
                    return TypedHostSaveAnswer.CancelledLine(clause);
            }
        }
    }
}
