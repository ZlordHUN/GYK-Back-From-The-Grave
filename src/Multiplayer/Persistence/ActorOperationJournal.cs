using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Bounded immutable-intent journal. It keeps original identities and bases
    /// indefinitely within its capacity; it never evicts old replay evidence.
    /// A Started or Uncertain entry blocks replay and checkpoint promotion until
    /// a separately verified coordinator resolves it.
    /// </summary>
    public sealed class ActorOperationJournal
    {
        public const int MaximumIntents = 1024;
        public const int MaximumAggregatePayloadBytes = 16 * 1024 * 1024;

        private readonly ActorOperationIntent[] intents;
        private readonly ActorOperationProgress[] progress;

        private ActorOperationJournal(ActorOperationIntent[] ownedIntents,
            ActorOperationProgress[] ownedProgress)
        {
            intents = ownedIntents;
            progress = ownedProgress;
        }

        public int Count => intents.Length;
        public ActorOperationIntent GetIntent(int index) => intents[index];

        public ActorOperationIntent GetIntent(ActorOperationKey key)
        {
            int index = IndexOf(key);
            return index < 0 ? null : intents[index];
        }

        public bool TryGetProgress(ActorOperationKey key, out ActorOperationProgress value)
        {
            int index = IndexOf(key);
            if (index < 0)
            {
                value = default(ActorOperationProgress);
                return false;
            }
            value = progress[index];
            return true;
        }

        public static ActorOperationJournal CreateEmpty() =>
            new ActorOperationJournal(new ActorOperationIntent[0], new ActorOperationProgress[0]);

        public bool TryAddPrepared(ActorOperationIntent intent,
            out ActorOperationJournal next, out DurableOperationFailure failure)
        {
            next = null;
            failure = DurableOperationFailure.InvalidKey;
            if (intent == null || intent.Key == null) return false;
            failure = DurableOperationFailure.DuplicateKey;
            if (IndexOf(intent.Key) >= 0) return false;
            failure = DurableOperationFailure.TooManyRecords;
            if (intents.Length >= MaximumIntents) return false;
            failure = DurableOperationFailure.TooManyBytes;
            if (intent.PayloadLength > MaximumAggregatePayloadBytes - GetAggregatePayloadBytes()) return false;
            if (intent.Parent != null)
            {
                int parentIndex = IndexOf(intent.Parent);
                if (parentIndex < 0)
                {
                    failure = DurableOperationFailure.MissingParent;
                    return false;
                }
                if (!HasValidParentTemporal(intents[parentIndex], intent))
                {
                    failure = DurableOperationFailure.ParentMismatch;
                    return false;
                }
                ActorOperationProgressState parentState = progress[parentIndex].State;
                if (parentState == ActorOperationProgressState.Started ||
                    parentState == ActorOperationProgressState.Uncertain)
                {
                    failure = DurableOperationFailure.ParentMismatch;
                    return false;
                }
            }

            var newIntents = new ActorOperationIntent[intents.Length + 1];
            var newProgress = new ActorOperationProgress[progress.Length + 1];
            int insert = 0;
            while (insert < intents.Length && intents[insert].Key.CompareTo(intent.Key) < 0) insert++;
            Array.Copy(intents, 0, newIntents, 0, insert);
            Array.Copy(progress, 0, newProgress, 0, insert);
            newIntents[insert] = intent;
            newProgress[insert] = new ActorOperationProgress(ActorOperationProgressState.Prepared, 1U);
            Array.Copy(intents, insert, newIntents, insert + 1, intents.Length - insert);
            Array.Copy(progress, insert, newProgress, insert + 1, progress.Length - insert);
            next = new ActorOperationJournal(newIntents, newProgress);
            failure = DurableOperationFailure.None;
            return true;
        }

        public bool TryTransition(ActorOperationKey key,
            ActorOperationProgressState expected, ActorOperationProgressState nextState,
            out ActorOperationJournal next, out DurableOperationFailure failure)
        {
            next = null;
            failure = DurableOperationFailure.InvalidKey;
            int index = IndexOf(key);
            if (index < 0) return false;
            ActorOperationProgress current = progress[index];
            failure = DurableOperationFailure.ConflictingState;
            if (current.State != expected) return false;
            failure = DurableOperationFailure.InvalidProgress;
            if (!ActorOperationProgress.IsTransitionAllowed(current.State, nextState) ||
                current.Sequence == uint.MaxValue) return false;
            var nextProgress = (ActorOperationProgress[])progress.Clone();
            nextProgress[index] = new ActorOperationProgress(nextState, current.Sequence + 1U);
            next = new ActorOperationJournal((ActorOperationIntent[])intents.Clone(), nextProgress);
            failure = DurableOperationFailure.None;
            return true;
        }

        internal static bool TryCreate(ActorOperationIntent[] sortedIntents,
            ActorOperationProgress[] matchingProgress, out ActorOperationJournal journal,
            out DurableOperationFailure failure)
        {
            journal = null;
            failure = DurableOperationFailure.MalformedPayload;
            if (sortedIntents == null || matchingProgress == null ||
                sortedIntents.Length != matchingProgress.Length) return false;
            failure = DurableOperationFailure.TooManyRecords;
            if (sortedIntents.Length > MaximumIntents) return false;
            int aggregate = 0;
            var positions = new Dictionary<ActorOperationKey, int>();
            for (int i = 0; i < sortedIntents.Length; i++)
            {
                ActorOperationIntent intent = sortedIntents[i];
                if (intent == null || intent.Key == null) { failure = DurableOperationFailure.InvalidKey; return false; }
                if (i > 0)
                {
                    int order = sortedIntents[i - 1].Key.CompareTo(intent.Key);
                    if (order == 0) { failure = DurableOperationFailure.DuplicateKey; return false; }
                    if (order > 0) { failure = DurableOperationFailure.NonCanonicalOrder; return false; }
                }
                if (intent.PayloadLength > MaximumAggregatePayloadBytes - aggregate)
                {
                    failure = DurableOperationFailure.TooManyBytes;
                    return false;
                }
                aggregate += intent.PayloadLength;
                ActorOperationProgress p = matchingProgress[i];
                if (!IsValidProgress(p)) { failure = DurableOperationFailure.InvalidProgress; return false; }
                positions.Add(intent.Key, i);
            }
            for (int i = 0; i < sortedIntents.Length; i++)
            {
                ActorOperationKey parent = sortedIntents[i].Parent;
                if (parent != null && !positions.ContainsKey(parent))
                {
                    failure = DurableOperationFailure.MissingParent;
                    return false;
                }
                if (parent != null)
                {
                    int parentIndex = positions[parent];
                    if (!HasValidParentTemporal(sortedIntents[parentIndex], sortedIntents[i]))
                    {
                        failure = DurableOperationFailure.ParentMismatch;
                        return false;
                    }
                }
            }
            if (HasParentCycle(sortedIntents, positions))
            {
                failure = DurableOperationFailure.ParentMismatch;
                return false;
            }
            journal = new ActorOperationJournal((ActorOperationIntent[])sortedIntents.Clone(),
                (ActorOperationProgress[])matchingProgress.Clone());
            failure = DurableOperationFailure.None;
            return true;
        }

        private int IndexOf(ActorOperationKey key)
        {
            if (key == null) return -1;
            int low = 0, high = intents.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                int order = intents[middle].Key.CompareTo(key);
                if (order == 0) return middle;
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }

        private int GetAggregatePayloadBytes()
        {
            int total = 0;
            for (int i = 0; i < intents.Length; i++) total += intents[i].PayloadLength;
            return total;
        }

        /// <summary>
        /// Enforces only necessary order for one semantic actor/campaign chain.
        /// Equal head revisions must name the exact same head and owner revision;
        /// a later base must follow at least the parent's one-step character
        /// result. This does not prove that different heads are ancestors.
        /// </summary>
        internal static bool HasValidParentTemporal(ActorOperationIntent parent,
            ActorOperationIntent child)
        {
            if (parent == null || child == null || parent.Key == null || child.Key == null ||
                parent.Key.OriginCampaignId != child.Key.OriginCampaignId ||
                parent.Key.ActorSteamId != child.Key.ActorSteamId ||
                parent.BaseHead.CampaignId != child.BaseHead.CampaignId) return false;
            if (child.BaseHead.Revision < parent.BaseHead.Revision) return false;
            if (child.BaseHead.Revision == parent.BaseHead.Revision)
                return parent.BaseHead.Equals(child.BaseHead) &&
                    parent.ExpectedCharacterRevision == child.ExpectedCharacterRevision;
            if (parent.ExpectedCharacterRevision == ulong.MaxValue) return false;
            return child.ExpectedCharacterRevision >= parent.ExpectedCharacterRevision + 1UL;
        }

        private static bool IsValidProgress(ActorOperationProgress value)
        {
            switch (value.State)
            {
                case ActorOperationProgressState.Prepared: return value.Sequence == 1U;
                case ActorOperationProgressState.Started: return value.Sequence == 2U;
                case ActorOperationProgressState.AppliedProvisional:
                case ActorOperationProgressState.Uncertain: return value.Sequence == 3U;
                case ActorOperationProgressState.RejectedProvisional:
                    return value.Sequence == 2U || value.Sequence == 3U;
                default: return false;
            }
        }

        private static bool HasParentCycle(ActorOperationIntent[] values,
            Dictionary<ActorOperationKey, int> positions)
        {
            var colors = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
                if (Visit(i, values, positions, colors)) return true;
            return false;
        }

        private static bool Visit(int index, ActorOperationIntent[] values,
            Dictionary<ActorOperationKey, int> positions, byte[] colors)
        {
            if (colors[index] == 1) return true;
            if (colors[index] == 2) return false;
            colors[index] = 1;
            ActorOperationKey parent = values[index].Parent;
            if (parent != null && positions.TryGetValue(parent, out int parentIndex) &&
                Visit(parentIndex, values, positions, colors)) return true;
            colors[index] = 2;
            return false;
        }
    }
}
