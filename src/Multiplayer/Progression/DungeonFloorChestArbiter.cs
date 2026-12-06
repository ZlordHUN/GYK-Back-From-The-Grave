using System;
using System.Collections.Generic;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The holder's policy for a floor chest move (decision 108, decision 101, slice d-floor4 parts a, b and the fix round).
    // The holder runs it on its own copy of the chest. The caller supplies every fact, so the policy is pure.
    //
    // Each operation is keyed by (requester, operation id). Its final answer is kept under that key, so a resend gets the
    // same answer and never moves the chest twice. An accepted move is recorded as applied only after the native move has
    // moved exactly the decided count (Settle). A failed or partial native move is recorded as refused, and the chest's
    // revision does not move. The caller rolls a partial move back before it answers.
    //
    // The state is cleared per requester (DropRequester), per floor (ClearFloor, when this machine is no longer the floor's
    // holder) and in full (ClearAll, at a session reset).
    internal sealed class DungeonFloorChestArbiter
    {
        internal const int MaxProcessedOperations = 8192;
        internal const int MaxItemCount = 100000;
        internal const string NativeFailureReason = "container could not be changed";
        internal const string DepositReservationUnavailableReason =
            "remote floor chest deposits are paused until exact personal-item escrow and a durable recovery receipt are available";

        internal enum Verdict
        {
            Accepted = 0,
            Refused = 1
        }

        internal sealed class Facts
        {
            // The requester's Steam id, as the authenticated sender.
            internal ulong Requester;
            // Deposits are safe in this lane only when the requester is the local holder and their personal item can be
            // debited synchronously with the native chest mutation.
            internal bool RequesterIsLocalActor;
            internal uint OperationId;
            internal string FloorKey = string.Empty;
            internal uint ExpectedRevision;
            internal string ExpectedToken = string.Empty;
            internal bool ToChest;
            internal int Count;
            // The item JSON passed the bounded item validation.
            internal bool ItemValid;
            // This machine holds the floor and therefore decides the move.
            internal bool LocalIsHolder;
            // The requester is an admitted occupant of the floor (DungeonOccupancyLedger.IsOccupant).
            internal bool SenderIsOccupant;
            // The chest is registered on this machine under the floor key.
            internal bool ChestRegistered;
            // The token the holder computed from its own copy of the chest.
            internal string HolderToken = string.Empty;
        }

        internal sealed class Decision
        {
            internal Verdict Verdict;
            internal string Reason = string.Empty;
            // The chest's revision after this decision. A refused decision reports the current revision.
            internal uint Revision;
            // True when the answer was already recorded for this operation (a resend).
            internal bool Duplicate;
        }

        private sealed class Answer
        {
            internal Decision Decision;
            internal string FloorKey;
            internal ulong Requester;
        }

        private readonly Dictionary<string, uint> revisions = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly Dictionary<string, Answer> answers = new Dictionary<string, Answer>(StringComparer.Ordinal);
        private readonly HashSet<int> servedLevels = new HashSet<int>();

        internal int ProcessedCount => answers.Count;

        // The floor levels this machine has decided a move for.
        internal IList<int> ServedLevels => new List<int>(servedLevels);

        internal uint RevisionOf(string floorKey) =>
            revisions.TryGetValue(floorKey ?? string.Empty, out uint revision) ? revision : 0U;

        // The policy checks only. An accepted decision is not recorded: Settle records it after the native move.
        // Refusals that depend on this machine's state (holder, occupancy, registration, key form) are not recorded,
        // so a resend is decided again once that state is known.
        internal Decision Decide(Facts facts)
        {
            if (facts == null) return Refuse("missing move facts", 0U, null, null, 0UL, false);
            uint current = RevisionOf(facts.FloorKey);
            string operation = OperationKey(facts);
            if (operation != null && answers.TryGetValue(operation, out Answer recorded))
                return Repeat(recorded.Decision);
            if (!DungeonFloorChestKey.IsWellFormed(facts.FloorKey))
                return Refuse(DungeonFloorChestRouting.InvalidKeyReason, current, null, null, 0UL, false);
            if (!facts.LocalIsHolder)
                return Refuse("this machine is not the floor's holder", current, null, null, 0UL, false);
            if (!facts.SenderIsOccupant)
                return Refuse("requester is not on this floor", current, null, null, 0UL, false);
            if (!facts.ChestRegistered)
                return Refuse(DungeonFloorChestRouting.UnknownChestReason, current, null, null, 0UL, false);
            if (operation == null || facts.Requester == 0UL)
                return Refuse("missing requester", current, null, null, 0UL, false);
            if (answers.Count >= MaxProcessedOperations)
                return Refuse("holder operation quarantine capacity exhausted", current, null, null, 0UL, false);
            if (facts.Count <= 0 || facts.Count > MaxItemCount)
                return Refuse("invalid item count", current, operation, facts.FloorKey, facts.Requester, false);
            if (!facts.ItemValid)
                return Refuse("invalid item", current, operation, facts.FloorKey, facts.Requester, false);
            if (facts.ToChest && !facts.RequesterIsLocalActor)
                return Refuse(DepositReservationUnavailableReason, current, operation, facts.FloorKey,
                    facts.Requester, false);
            if (facts.ExpectedRevision != current ||
                !string.Equals(facts.ExpectedToken ?? string.Empty, facts.HolderToken ?? string.Empty, StringComparison.Ordinal))
                return Refuse("container changed before the operation reached the holder", current, operation, facts.FloorKey, facts.Requester, false);

            return new Decision
            {
                Verdict = Verdict.Accepted,
                Reason = string.Empty,
                Revision = unchecked(current + 1U),
                Duplicate = false
            };
        }

        // Decides, runs the native move once when the policy accepts, and records the final answer. The native move
        // returns true only when it moved exactly the requested count and rolled back anything it moved otherwise.
        internal Decision Settle(Facts facts, Func<bool> applyNative)
        {
            if (applyNative == null) throw new ArgumentNullException(nameof(applyNative));
            Decision decided = Decide(facts);
            if (decided.Duplicate || decided.Verdict == Verdict.Refused) return decided;

            string operation = OperationKey(facts);
            bool moved = applyNative();
            if (!moved)
                return Record(operation, facts.FloorKey, facts.Requester,
                    Refuse(NativeFailureReason, RevisionOf(facts.FloorKey), null, null, 0UL, false));
            uint next = CommitAccepted(facts.FloorKey);
            return Record(operation, facts.FloorKey, facts.Requester, new Decision
            {
                Verdict = Verdict.Accepted,
                Reason = string.Empty,
                Revision = next,
                Duplicate = false
            });
        }

        // A requester has left: its recorded answers are dropped with it.
        internal void DropRequester(ulong requester)
        {
            var doomed = new List<string>();
            foreach (KeyValuePair<string, Answer> pair in answers)
                if (pair.Value.Requester == requester) doomed.Add(pair.Key);
            for (int i = 0; i < doomed.Count; i++) answers.Remove(doomed[i]);
        }

        // This machine is no longer the floor's holder: its revisions and answers for that floor are cleared, so a later
        // holder change starts from the new holder's own state.
        internal void ClearFloor(int level)
        {
            var doomedRevisions = new List<string>();
            foreach (string key in revisions.Keys)
                if (LevelOf(key) == level) doomedRevisions.Add(key);
            for (int i = 0; i < doomedRevisions.Count; i++) revisions.Remove(doomedRevisions[i]);

            var doomedAnswers = new List<string>();
            foreach (KeyValuePair<string, Answer> pair in answers)
                if (LevelOf(pair.Value.FloorKey) == level) doomedAnswers.Add(pair.Key);
            for (int i = 0; i < doomedAnswers.Count; i++) answers.Remove(doomedAnswers[i]);

            servedLevels.Remove(level);
        }

        // A session reset: nothing this machine decided before it is kept.
        internal void ClearAll()
        {
            revisions.Clear();
            answers.Clear();
            servedLevels.Clear();
        }

        private uint CommitAccepted(string floorKey)
        {
            if (!DungeonFloorChestKey.IsWellFormed(floorKey))
                throw new InvalidOperationException("Floor chest commit needs a well-formed key.");
            uint next = unchecked(RevisionOf(floorKey) + 1U);
            revisions[floorKey] = next;
            return next;
        }

        private Decision Record(string operation, string floorKey, ulong requester, Decision decision)
        {
            if (operation != null)
            {
                answers[operation] = new Answer { Decision = decision, FloorKey = floorKey, Requester = requester };
                int level;
                if (DungeonFloorChestKey.TryParseLevel(floorKey, out level)) servedLevels.Add(level);
            }
            return decision;
        }

        private static Decision Repeat(Decision recorded) => new Decision
        {
            Verdict = recorded.Verdict,
            Reason = recorded.Reason,
            Revision = recorded.Revision,
            Duplicate = true
        };

        private static string OperationKey(Facts facts)
        {
            if (facts == null) return null;
            return facts.Requester.ToString(CultureInfo.InvariantCulture) + ":" +
                facts.OperationId.ToString(CultureInfo.InvariantCulture);
        }

        private static int LevelOf(string floorKey)
        {
            int level;
            return DungeonFloorChestKey.TryParseLevel(floorKey, out level) ? level : -1;
        }

        // A final refusal is recorded only when the operation is known (operation != null).
        private Decision Refuse(string reason, uint revision, string operation, string floorKey, ulong requester, bool duplicate)
        {
            var decision = new Decision
            {
                Verdict = Verdict.Refused,
                Reason = reason ?? string.Empty,
                Revision = revision,
                Duplicate = duplicate
            };
            if (operation != null && answers.Count < MaxProcessedOperations)
                return Record(operation, floorKey, requester, decision);
            return decision;
        }
    }
}
