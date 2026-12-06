using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Whether the exact session of an admitted gameplay operation has an active
    /// typed-campaign enrollment.
    /// </summary>
    internal enum CampaignOperationBindingStatus : byte
    {
        /// <summary>
        /// No active typed-campaign enrollment is bound to this exact transport
        /// and session. The operation keeps its context-only validation.
        /// </summary>
        NoTypedCampaign = 0,

        /// <summary>
        /// A typed enrollment is bound to this exact session, and the binding
        /// carries the head authenticated through it.
        /// </summary>
        Bound = 1,

        /// <summary>
        /// A typed enrollment is bound to this session, but its head could not
        /// be authenticated now. This is never <see cref="NoTypedCampaign"/>:
        /// a caller must refuse the campaign mutation rather than fall back to
        /// context-only validation.
        /// </summary>
        Refused = 2
    }

    /// <summary>
    /// The authenticated typed-campaign evidence of one admitted gameplay
    /// operation: the exact enrollment incarnation, the committed head read
    /// through that enrollment when the operation was admitted, and the two
    /// readers the enrollment owns.
    /// <para>
    /// The coordinator builds a binding only from its session-keyed capture, so
    /// the head is reached through the exact transport, session and actor the
    /// operation lease already authenticated. There is no way to build one from
    /// a bare head, and no accessor that returns "the" current head without a
    /// session.
    /// </para>
    /// <para>
    /// The binding is admission evidence, not mutation authority. It is
    /// retained by the operation lease and by the continuing fence that
    /// compares it again around callback-capable readers and immediately
    /// before the mutation sink.
    /// </para>
    /// </summary>
    internal sealed class CampaignOperationBinding
    {
        private readonly Func<CampaignRevisionReference> readHead;
        private readonly Func<bool> passiveCurrent;

        private CampaignOperationBinding(object enrollment,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead, Func<bool> passiveCurrent)
        {
            Enrollment = enrollment;
            AdmittedHead = admittedHead;
            this.readHead = readHead;
            this.passiveCurrent = passiveCurrent;
        }

        /// <summary>The exact enrollment incarnation this binding was captured from.</summary>
        internal object Enrollment { get; }

        /// <summary>
        /// The committed head the enrollment reported when the operation was
        /// admitted. It names the campaign and is the value later reads are
        /// compared with; it is never assumed to still be current.
        /// </summary>
        internal CampaignRevisionReference AdmittedHead { get; }

        internal static bool TryCreate(object enrollment,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead, Func<bool> passiveCurrent,
            out CampaignOperationBinding binding)
        {
            binding = null;
            if (enrollment == null || admittedHead == null ||
                admittedHead.CampaignId == Guid.Empty || readHead == null ||
                passiveCurrent == null)
                return false;
            binding = new CampaignOperationBinding(enrollment, admittedHead,
                readHead, passiveCurrent);
            return true;
        }

        /// <summary>
        /// Callback-free: the exact enrollment is still the registered one,
        /// still bound to the same transport and session, and still lifetime
        /// current. It performs no head read and no Steam or native query. Any
        /// throw is false.
        /// </summary>
        internal bool IsPassiveCurrent()
        {
            try { return passiveCurrent(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Callback-capable: asks the enrollment for its head again. An
        /// unchanged head is returned as the exact admitted instance, so a
        /// consumer that pins the acknowledged reference by identity sees a
        /// stable head as the same object; a different head is returned as
        /// read. Null means the head is unreadable now. Never throws.
        /// </summary>
        internal CampaignRevisionReference ReadCurrentHead()
        {
            // A head read reopens the store under its file leases, so one read
            // costs real disk time. The inventory capture checks currentness
            // once per world object, so it read the head thousands of times in
            // one frame and froze the host for 25-38 s. A read that found the
            // admitted head therefore stands while the memo stamp is unchanged
            // (same Unity main-thread frame, no store write since; see
            // PersistenceHotPathCache) and the enrollment's passive fence still
            // holds. Any other answer is read again every time. Without a stamp
            // source (the harnesses) every call reads.
            Func<object> stampSource = MemoStampSource;
            object stamp = stampSource?.Invoke();
            if (stamp != null && ReferenceEquals(stamp, memoStamp) && IsPassiveCurrent())
                return AdmittedHead;

            memoStamp = null;
            CampaignRevisionReference observed;
            try
            {
                using (MemoCheckScope?.Invoke()) observed = readHead();
            }
            catch (Exception) { return null; }
            if (observed == null) return null;
            if (observed != AdmittedHead) return observed;
            if (stamp != null && ReferenceEquals(stamp, stampSource?.Invoke()))
                memoStamp = stamp;
            return AdmittedHead;
        }

        /// <summary>
        /// Returns a token that stays the same object while a positive check may
        /// be reused, or null when it may not. Set once by the mod at startup.
        /// </summary>
        internal static Func<object> MemoStampSource { get; set; }

        /// <summary>
        /// Opens the scope a check runs in: the check's own maintenance writes
        /// (a same-bytes reaffirm, a missing index) do not count as a store
        /// change, so they cannot void the memo of the read that made them.
        /// Set once by the mod at startup.
        /// </summary>
        internal static Func<IDisposable> MemoCheckScope { get; set; }

        private object memoStamp;
    }
}
