using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Phase B STORY-03 (B4, B-Q3): the operation id of the job each station runs, as this game knows it. A start this game sent or
    // recorded sets it. A continuing player learns it from the station state, and echoes it with its completions. The record is
    // read by the completion sender, the station state publisher and the settlement lane; it is not a grant and no tie rule reads it.
    public partial class CraftSync
    {
        private const int MaxJobOperations = 4096;

        private sealed class JobOperation
        {
            internal ulong OperationId;
            internal string CraftId;
        }

        private readonly Dictionary<long, JobOperation> jobOperations = new Dictionary<long, JobOperation>();
        // The iteration index of the last completion this game sent under each operation (bounded like the station record).
        private readonly Dictionary<ulong, ushort> completionIterations = new Dictionary<ulong, ushort>();

        // A start of this station under this operation. Its iterations begin again.
        private void RememberJobOperation(long uniqueId, ulong operationId, string craftId)
        {
            if (uniqueId <= 0L) return;
            if (operationId == 0UL || string.IsNullOrEmpty(craftId))
            {
                jobOperations.Remove(uniqueId);
                return;
            }
            JobOperation known;
            if (jobOperations.TryGetValue(uniqueId, out known))
            {
                if (known.OperationId == operationId && known.CraftId == craftId) return;
            }
            else if (jobOperations.Count >= MaxJobOperations) return;
            jobOperations[uniqueId] = new JobOperation { OperationId = operationId, CraftId = craftId };
        }

        // The operation a station's running job of this craft carries, or 0 when this game knows none.
        private ulong JobOperationOf(long uniqueId, string craftId)
        {
            JobOperation known;
            return jobOperations.TryGetValue(uniqueId, out known) && known.CraftId == craftId ? known.OperationId : 0UL;
        }

        // The iteration index of this game's next completion under the operation, or 0 when no index is left for it. A
        // completion keeps the operation its job had when it was observed, so a later start does not change its index.
        private ushort NextCompletionIteration(ulong operationId)
        {
            ushort last;
            // A revision-zero completion that names no operation keeps the legacy path: its index is 1 and the host does not read it.
            if (operationId == 0UL) return 1;
            completionIterations.TryGetValue(operationId, out last);
            if (last >= CraftEventCodec.MaxCompletionIteration) return 0;
            if (last == 0 && completionIterations.Count >= MaxJobOperations) return 0;
            completionIterations[operationId] = ++last;
            return last;
        }

        // A remote station entry that runs a job names the operation it carries. An entry that runs a job with no operation
        // leaves this game without one for the job, so it sends no completion under the previous one.
        private void RememberRemoteJobOperation(CraftStateEntry entry)
        {
            if (entry == null || entry.UniqueId <= 0L || !entry.IsCrafting) return;
            RememberJobOperation(entry.UniqueId, entry.OperationId, entry.CurrentCraftId);
        }
    }
}
