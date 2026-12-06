using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Scheduling only. No snapshot, actor identity, revision or authority is
    // cached here; every publication captures and validates current state.
    internal sealed class CoalescedParityResponse
    {
        private object pending;
        private float dueAt;
        internal object Pending => pending;
        internal bool IsDue(float now) => pending != null && now >= dueAt;
        internal void Request(float now)
        {
            // New receipts update the cumulative ACK, but cannot postpone an
            // already scheduled reply forever under a sustained packet stream.
            if (pending == null) dueAt = now + 0.1f;
            pending = new object();
        }
        internal void Accepted(object captured)
        {
            // A callback may have accepted a newer receipt after capture. An old
            // send cannot consume that newly pending cumulative acknowledgement.
            if (ReferenceEquals(captured, pending)) pending = null;
        }
        internal void Failed(float now)
        {
            if (pending != null) dueAt = now + 1f;
        }
        internal void Reset() { pending = null; dueAt = 0f; }
    }
}
