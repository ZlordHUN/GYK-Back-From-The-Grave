using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What the host's ledger says about a start's operation id before the start binds it.</summary>
    internal enum CraftStartOperationVerdict : byte
    {
        /// <summary>A new id for a start the ledger does not hold yet: it may be bound.</summary>
        Fresh = 0,
        /// <summary>The same payer sent the same start again: the id already names this start.</summary>
        Repeat = 1,
        /// <summary>The payer already used this id for a different start of the session: refused.</summary>
        Reused = 2,
        /// <summary>The ledger is full: refused, and nothing is bound.</summary>
        Full = 3,
        /// <summary>No payer, no id, no station or no craft: refused, and nothing is bound.</summary>
        Invalid = 4
    }

    /// <summary>
    /// Phase B STORY-03 (B3): the host's session record of the operation ids that craft starts were bound to. An id
    /// names one start for the rest of the session. Its payer may repeat that same start, and no other. The ledger is
    /// cleared with the session and is bounded: a full ledger refuses new ids.
    /// </summary>
    internal sealed class CraftStartOperationLedger
    {
        internal const int MaxBindings = 16384;

        private sealed class Binding
        {
            internal long UniqueId;
            internal string CraftId;
        }

        // The same ids by themselves, for a completion, which names its operation and not its payer. An id that two payers bound
        // to different stations or crafts is marked ambiguous, and a completion under it is refused (fail closed).
        private sealed class ById
        {
            internal long UniqueId;
            internal string CraftId;
            internal bool Ambiguous;
        }

        private readonly Dictionary<ulong, Dictionary<ulong, Binding>> byPayer = new Dictionary<ulong, Dictionary<ulong, Binding>>();
        private readonly Dictionary<ulong, ById> byId = new Dictionary<ulong, ById>();
        private int count;

        internal int Count
        {
            get { return count; }
        }

        internal CraftStartOperationVerdict Examine(ulong payer, ulong operationId, long uniqueId, string craftId)
        {
            if (payer == 0UL || operationId == 0UL || uniqueId <= 0L || string.IsNullOrEmpty(craftId))
                return CraftStartOperationVerdict.Invalid;
            Binding bound = null;
            Dictionary<ulong, Binding> ids;
            if (byPayer.TryGetValue(payer, out ids)) ids.TryGetValue(operationId, out bound);
            if (bound == null)
                return count >= MaxBindings ? CraftStartOperationVerdict.Full : CraftStartOperationVerdict.Fresh;
            return bound.UniqueId == uniqueId && bound.CraftId == craftId
                ? CraftStartOperationVerdict.Repeat
                : CraftStartOperationVerdict.Reused;
        }

        /// <summary>Binds a fresh id to its start. Binds nothing, and returns false, for any other verdict.</summary>
        internal bool Bind(ulong payer, ulong operationId, long uniqueId, string craftId)
        {
            if (Examine(payer, operationId, uniqueId, craftId) != CraftStartOperationVerdict.Fresh) return false;
            Dictionary<ulong, Binding> ids;
            if (!byPayer.TryGetValue(payer, out ids))
            {
                ids = new Dictionary<ulong, Binding>();
                byPayer[payer] = ids;
            }
            ids[operationId] = new Binding { UniqueId = uniqueId, CraftId = craftId };
            ById known;
            if (!byId.TryGetValue(operationId, out known)) byId[operationId] = new ById { UniqueId = uniqueId, CraftId = craftId };
            else if (known.UniqueId != uniqueId || known.CraftId != craftId) known.Ambiguous = true;
            count++;
            return true;
        }

        /// <summary>
        /// True only when the id is bound to this station and craft, by one payer or by payers that agree. A completion
        /// names an operation, not its payer, so the payer is judged by the caller where the settlement needs it.
        /// </summary>
        internal bool IsBound(ulong operationId, long uniqueId, string craftId)
        {
            ById known;
            return operationId != 0UL && uniqueId > 0L && !string.IsNullOrEmpty(craftId) &&
                byId.TryGetValue(operationId, out known) && !known.Ambiguous &&
                known.UniqueId == uniqueId && known.CraftId == craftId;
        }

        /// <summary>True only when the payer's own start bound this id to this station and craft. The payer is the owner of its start.</summary>
        internal bool IsBoundTo(ulong payer, ulong operationId, long uniqueId, string craftId)
        {
            Dictionary<ulong, Binding> ids;
            Binding bound;
            return payer != 0UL && operationId != 0UL && uniqueId > 0L && !string.IsNullOrEmpty(craftId) &&
                byPayer.TryGetValue(payer, out ids) && ids.TryGetValue(operationId, out bound) &&
                bound.UniqueId == uniqueId && bound.CraftId == craftId;
        }

        internal void Clear()
        {
            byPayer.Clear();
            byId.Clear();
            count = 0;
        }
    }
}
