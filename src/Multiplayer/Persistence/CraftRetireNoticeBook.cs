using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The host's retire notices for member payer records (WP-6 stage 2, sub-slice iv-b). A retired member record queues its
    /// custody id with its payer. Each checkpoint attempt takes a cut before it reads the craft custody: the cut holds the ids
    /// queued so far, and it is bound to the digest of the grant ledger bytes that attempt published. A successful publication
    /// of that digest releases the cuts up to and including it, in the order they were taken. Those ids were retired before a
    /// snapshot that the committed head carries, so no later restore can load a record that still holds them.
    /// <para>
    /// Nothing is released on a failed publication: its cut stays, and a later success with a later cut releases it, which is
    /// safe because that later snapshot was taken after the earlier cut. An id retired after a cut waits for the next cut. The
    /// book is bounded: at most <see cref="MaximumPending"/> ids are queued or cut, and at most <see cref="MaximumCuts"/> cuts
    /// are kept. A dropped id is never released, so its payer keeps it unpruned (the cap rule).
    /// </para>
    /// </summary>
    internal sealed class CraftRetireNoticeBook
    {
        internal const int MaximumPending = 4096;
        internal const int MaximumCuts = 64;

        /// <summary>The book of this process. The host's checkpoint attempts and its craft settlements both use it.</summary>
        internal static readonly CraftRetireNoticeBook Shared = new CraftRetireNoticeBook();

        internal sealed class Notice
        {
            internal ulong Payer;
            internal Guid CustodyId;
            internal long UniqueId;
        }

        /// <summary>One checkpoint attempt's cut. It is bound to the digest of its grant ledger bytes once the attempt has them.</summary>
        internal sealed class Cut
        {
            internal byte[] Digest;
            internal readonly List<Notice> Notices = new List<Notice>();
        }

        private readonly object gate = new object();
        private readonly List<Notice> queued = new List<Notice>();
        private readonly List<Cut> cuts = new List<Cut>();
        private readonly List<Notice> released = new List<Notice>();

        internal int QueuedCount { get { lock (gate) return queued.Count; } }
        internal int CutCount { get { lock (gate) return cuts.Count; } }
        internal int ReleasedCount { get { lock (gate) return released.Count; } }

        /// <summary>Queues a retire. A full book, or a retire already queued or cut, changes nothing.</summary>
        internal bool Retired(ulong payer, Guid custodyId, long uniqueId)
        {
            if (payer == 0UL || custodyId == Guid.Empty || uniqueId <= 0L) return false;
            lock (gate)
            {
                if (Holds(queued, payer, custodyId)) return false;
                foreach (Cut cut in cuts)
                    if (Holds(cut.Notices, payer, custodyId)) return false;
                if (PendingCount() >= MaximumPending) return false;
                queued.Add(new Notice { Payer = payer, CustodyId = custodyId, UniqueId = uniqueId });
                return true;
            }
        }

        /// <summary>
        /// Takes the cut of one checkpoint attempt. It is taken before the attempt reads the craft custody, so every id it holds was
        /// retired before that read. A full cut list drops its oldest cut, whose ids are then never released.
        /// </summary>
        internal Cut TakeCut()
        {
            lock (gate)
            {
                if (cuts.Count >= MaximumCuts) cuts.RemoveAt(0);
                var cut = new Cut();
                cut.Notices.AddRange(queued);
                queued.Clear();
                cuts.Add(cut);
                return cut;
            }
        }

        /// <summary>Binds a cut to the grant ledger bytes its attempt read. A cut that was dropped meanwhile binds nothing.</summary>
        internal void Bind(Cut cut, byte[] digest)
        {
            if (cut == null || digest == null) return;
            lock (gate)
            {
                if (cuts.Contains(cut)) cut.Digest = (byte[])digest.Clone();
            }
        }

        /// <summary>
        /// A publication of the head whose grant ledger bytes are <paramref name="digest"/> has committed. Releases the matching cut and
        /// every older one. A digest with no bound cut releases nothing. Returns the number of notices released.
        /// </summary>
        internal int Published(byte[] digest)
        {
            if (digest == null) return 0;
            lock (gate)
            {
                int index = -1;
                for (int i = cuts.Count - 1; i >= 0; i--)
                {
                    if (cuts[i].Digest != null && SameBytes(cuts[i].Digest, digest))
                    {
                        index = i;
                        break;
                    }
                }
                if (index < 0) return 0;
                int count = 0;
                for (int i = 0; i <= index; i++)
                {
                    released.AddRange(cuts[i].Notices);
                    count += cuts[i].Notices.Count;
                }
                cuts.RemoveRange(0, index + 1);
                return count;
            }
        }

        /// <summary>
        /// Returns the released notices for sending, and clears them. A notice whose payer is not present is dropped. Only the host's
        /// game calls it, from its own tick.
        /// </summary>
        internal List<Notice> Drain(Func<ulong, bool> isPayerPresent)
        {
            lock (gate)
            {
                var sent = new List<Notice>(released.Count);
                if (isPayerPresent != null)
                {
                    foreach (Notice notice in released)
                        if (isPayerPresent(notice.Payer)) sent.Add(notice);
                }
                released.Clear();
                return sent;
            }
        }

        /// <summary>Forgets everything: queued, cut and released notices. Called when the host's session ends.</summary>
        internal void Clear()
        {
            lock (gate)
            {
                queued.Clear();
                cuts.Clear();
                released.Clear();
            }
        }

        private int PendingCount()
        {
            int count = queued.Count;
            foreach (Cut cut in cuts) count += cut.Notices.Count;
            return count;
        }

        private static bool Holds(List<Notice> list, ulong payer, Guid custodyId)
        {
            foreach (Notice notice in list)
                if (notice.Payer == payer && notice.CustodyId == custodyId) return true;
            return false;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
