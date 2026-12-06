using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The frame the crafter sends for one change (subtype 12). The glue builds it from the sequencer's entries.</summary>
    internal sealed class CraftContainerDeltaRequest
    {
        public ulong OperationId;
        public ushort Iteration;
        public uint LeaseRevision;
        public string CraftId;
        public long UniqueId;
        public string ObjId;
        public string CustomTag;
        public float PosX;
        public float PosY;
        public float PosZ;
        public byte Kind;
        public List<CraftContainerEntry> Entries;
    }

    /// <summary>What the crafter's game does with the sequencer's frames and its local copies. The game glue implements it.</summary>
    internal interface ICraftContainerDeltaTransport
    {
        /// <summary>Sends one request. False when the transport refused it; nothing reached the host.</summary>
        bool SendRequest(CraftContainerDeltaRequest request);
        /// <summary>Applies the exact inverse of a refused change to the crafter's local copies.</summary>
        void RestoreLocal(IList<CraftContainerEntry> inverse);
    }

    /// <summary>
    /// The crafter's ordering of one craft container delta (part b). The hold starts at the native start or the native
    /// finish. The consume is sent only after the start claim is sent (the host binds the start first, on the same ordered
    /// channel). The produce is sent only after the completion is sent. A failed start, a change that did not go out, or a
    /// timeout releases the hold without restoring. A refusal restores the exact inverse. Portable: the game glue reads
    /// the containers and calls these steps in order.
    /// </summary>
    internal sealed class CraftContainerDeltaSequencer
    {
        private sealed class Job
        {
            public bool ClaimSent;
            public bool Settled;
        }

        private readonly Dictionary<string, Job> jobs = new Dictionary<string, Job>(StringComparer.Ordinal);
        private readonly CraftContainerHoldTable holds;
        private readonly ICraftContainerDeltaTransport transport;

        internal CraftContainerDeltaSequencer(CraftContainerHoldTable holdTable, ICraftContainerDeltaTransport deltaTransport)
        {
            holds = holdTable ?? throw new ArgumentNullException(nameof(holdTable));
            transport = deltaTransport ?? throw new ArgumentNullException(nameof(deltaTransport));
        }

        internal int PendingCount => jobs.Count;

        /// <summary>The local key of one craft iteration. Its answer names the operation and the iteration, not the sender or the lease.</summary>
        internal static string LocalKey(ulong operationId, ushort iteration) =>
            operationId.ToString() + "|" + iteration.ToString();

        /// <summary>Holds the shared containers from the native start. False for an empty list or a repeated key.</summary>
        internal bool BeginStart(string key, IList<long> sharedUids, double now)
        {
            if (!holds.HoldUids(key, sharedUids, now)) return false;
            jobs[key] = new Job();
            return true;
        }

        /// <summary>The start did not commit: its ingredients went to the ground, so the hold ends without restoring and nothing is sent.</summary>
        internal void StartFailed(string key) => Release(key);

        /// <summary>The start claim is on its way to the host. Only after this may the consume be sent.</summary>
        internal void MarkStartClaimSent(string key)
        {
            if (jobs.TryGetValue(key, out Job job) && !job.Settled) job.ClaimSent = true;
        }

        /// <summary>
        /// Sends the consume for a committed start. False, with the hold released and nothing sent, when the claim was not
        /// sent first, when there is nothing to remove, when an entry is not a removal, or when the transport refuses.
        /// </summary>
        internal bool SendConsume(string key, CraftContainerDeltaRequest identity, IList<CraftContainerEntry> removes)
        {
            if (!jobs.TryGetValue(key, out Job job) || job.Settled) return false;
            if (!job.ClaimSent || removes == null || removes.Count == 0 || identity == null)
            {
                Release(key);
                return false;
            }
            for (int i = 0; i < removes.Count; i++)
                if (!removes[i].Remove)
                {
                    Release(key);
                    return false;
                }
            return SendChange(key, job, identity, removes, CraftContainerDeltaCodec.KindConsume);
        }

        /// <summary>Holds the shared containers from the native finish. False for an empty list or a repeated key.</summary>
        internal bool BeginFinish(string key, IList<long> sharedUids, double now)
        {
            if (!holds.HoldUids(key, sharedUids, now)) return false;
            jobs[key] = new Job();
            return true;
        }

        /// <summary>The completion did not go out, so the outputs are not sent and the hold ends without restoring.</summary>
        internal void FinishNotSent(string key) => Release(key);

        /// <summary>The completion is on its way to the host. Only after this may the produce be sent.</summary>
        internal void MarkCompletionSent(string key)
        {
            if (jobs.TryGetValue(key, out Job job) && !job.Settled) job.ClaimSent = true;
        }

        /// <summary>Sends the produce for a sent completion. Same refusal rules as <see cref="SendConsume"/>, for additions.</summary>
        internal bool SendProduce(string key, CraftContainerDeltaRequest identity, IList<CraftContainerEntry> adds)
        {
            if (!jobs.TryGetValue(key, out Job job) || job.Settled) return false;
            if (!job.ClaimSent || adds == null || adds.Count == 0 || identity == null)
            {
                Release(key);
                return false;
            }
            for (int i = 0; i < adds.Count; i++)
                if (adds[i].Remove)
                {
                    Release(key);
                    return false;
                }
            return SendChange(key, job, identity, adds, CraftContainerDeltaCodec.KindProduce);
        }

        /// <summary>
        /// The host's answer for a sent change. Applied releases the hold. Refused restores the exact inverse to the local
        /// copies and then releases. An answer for a key this crafter does not hold is ignored.
        /// </summary>
        internal void Answer(string key, bool applied)
        {
            if (!jobs.TryGetValue(key, out Job job) || job.Settled) return;
            if (applied)
            {
                holds.Accept(key);
                Settle(key);
                return;
            }
            if (holds.Refuse(key, out List<CraftContainerEntry> inverse) && inverse.Count > 0)
                transport.RestoreLocal(inverse);
            Settle(key);
        }

        /// <summary>The bound passed with no answer: every hold past its bound ends without restoring. Returns the count.</summary>
        internal int Tick(double now)
        {
            var released = new List<string>();
            int count = holds.Expire(now, released);
            for (int i = 0; i < released.Count; i++) jobs.Remove(released[i]);
            return count;
        }

        /// <summary>Session end or a peer leaving: every hold ends, nothing is restored.</summary>
        internal void Clear()
        {
            holds.Clear();
            jobs.Clear();
        }

        private bool SendChange(string key, Job job, CraftContainerDeltaRequest identity,
            IList<CraftContainerEntry> entries, byte kind)
        {
            if (!holds.SetEntries(key, entries))
            {
                Release(key);
                return false;
            }
            var request = new CraftContainerDeltaRequest
            {
                OperationId = identity.OperationId,
                Iteration = identity.Iteration,
                LeaseRevision = identity.LeaseRevision,
                CraftId = identity.CraftId,
                UniqueId = identity.UniqueId,
                ObjId = identity.ObjId,
                CustomTag = identity.CustomTag,
                PosX = identity.PosX,
                PosY = identity.PosY,
                PosZ = identity.PosZ,
                Kind = kind,
                Entries = new List<CraftContainerEntry>(entries),
            };
            if (transport.SendRequest(request))
            {
                // Sent: the answer settles it. The hold stays until the answer or the bound.
                return true;
            }
            // Not sent: nothing reached the host, so nothing is restored and the hold ends.
            Release(key);
            return false;
        }

        private void Release(string key)
        {
            holds.Accept(key);
            Settle(key);
        }

        private void Settle(string key)
        {
            if (jobs.TryGetValue(key, out Job job)) job.Settled = true;
            jobs.Remove(key);
        }
    }
}
