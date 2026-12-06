using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // One coalesced field update: the newest value seen for a WGO.
    internal struct WgoFieldUpdate
    {
        internal long WgoUniqueId;
        internal float Value;
    }

    /// <summary>
    /// Pending-field queue that keeps the newest value per WGO in first-seen
    /// order. A batch is peeked, broadcast, and only then committed, so
    /// entries beyond the per-batch limit stay pending instead of being
    /// discarded, and a failed broadcast keeps its batch available for a
    /// later retry. Main-thread only, like the rest of <c>CombatSync</c>.
    /// </summary>
    internal sealed class WgoFieldUpdateQueue
    {
        private readonly Dictionary<long, float> latestByWgo;
        private readonly Queue<long> pendingOrder;
        private readonly int capacity;

        internal WgoFieldUpdateQueue(int capacity)
        {
            this.capacity = capacity;
            latestByWgo = new Dictionary<long, float>(capacity);
            pendingOrder = new Queue<long>(capacity);
        }

        internal int Count => latestByWgo.Count;

        // Newest value wins for a WGO that is already waiting; its first-seen
        // position is kept. A brand-new WGO is refused once the queue is at
        // capacity, matching the drop-on-overload behavior of the dictionary
        // queues this replaced.
        internal bool TryEnqueue(long wgoUniqueId, float value)
        {
            if (wgoUniqueId <= 0L)
                return false;

            if (latestByWgo.ContainsKey(wgoUniqueId))
            {
                latestByWgo[wgoUniqueId] = value;
                return true;
            }

            if (latestByWgo.Count >= capacity)
                return false;

            latestByWgo.Add(wgoUniqueId, value);
            pendingOrder.Enqueue(wgoUniqueId);
            return true;
        }

        // Copies the first maxCount pending entries with their latest values
        // without removing them; CommitBatch finalizes what was sent.
        internal int PeekBatch(int maxCount, List<WgoFieldUpdate> buffer)
        {
            buffer.Clear();
            if (maxCount <= 0)
                return 0;

            foreach (long wgoUniqueId in pendingOrder)
            {
                if (buffer.Count >= maxCount)
                    break;

                buffer.Add(new WgoFieldUpdate
                {
                    WgoUniqueId = wgoUniqueId,
                    Value = latestByWgo[wgoUniqueId]
                });
            }

            return buffer.Count;
        }

        // Removes exactly the batch that was peeked. Nothing may enqueue
        // between PeekBatch and this call, so the front of the order queue is
        // still the peeked set; the count guard only protects against a
        // commit larger than the queue, which would be a caller bug.
        internal void CommitBatch(List<WgoFieldUpdate> batch)
        {
            for (int i = 0; i < batch.Count && pendingOrder.Count > 0; i++)
            {
                pendingOrder.Dequeue();
                latestByWgo.Remove(batch[i].WgoUniqueId);
            }
        }

        internal void Clear()
        {
            latestByWgo.Clear();
            pendingOrder.Clear();
        }
    }
}
