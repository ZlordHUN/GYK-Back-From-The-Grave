using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Why a peer-owned record stopped being live. Every release carries exactly
    /// one of these, so the feature that owns the record can tell an ordinary
    /// completion from a teardown without inspecting anyone else's state, and so
    /// "which path cleaned this up" is a logged fact instead of a guess.
    ///
    /// Eight of them are the cleanup causes the per-peer story-state requirement
    /// names: completion, cancellation, timeout, disconnect, scene transition,
    /// load, lobby exit and epoch change. <c>AdmissionChanged</c>,
    /// <c>Superseded</c> and <c>CapacityRefused</c> exist because a store keyed
    /// by admission creates causes of its own. The values are stable so a logged
    /// number keeps its meaning; they are not a wire format.
    /// </summary>
    public enum PeerRecordReleaseReason : byte
    {
        /// <summary>
        /// No reason. Every release entry point that takes a reason refuses it
        /// by throwing, see <c>PeerRecordReleaseReasons.Require</c>.
        /// </summary>
        None = 0,

        /// <summary>The interaction the record tracked finished normally.</summary>
        Completed = 1,

        /// <summary>Its owner, or the host on the owner's behalf, cancelled it.</summary>
        Cancelled = 2,

        /// <summary>Its deadline passed without completion.</summary>
        TimedOut = 3,

        /// <summary>The owning peer left, was kicked or was declared lost.</summary>
        PeerLeft = 4,

        /// <summary>
        /// The owning peer's admission is no longer the one the record was made
        /// for: it was revoked, or the same peer was admitted again.
        /// </summary>
        AdmissionChanged = 5,

        /// <summary>The local scene changed underneath the record.</summary>
        SceneTransition = 6,

        /// <summary>A save load replaced the world the record referred to.</summary>
        Load = 7,

        /// <summary>The local player left the lobby or the session was cleared.</summary>
        LobbyExit = 8,

        /// <summary>A new authority epoch superseded the one the record lived in.</summary>
        EpochChanged = 9,

        /// <summary>The record lost a deterministic arbitration to another claim.</summary>
        Superseded = 10,

        /// <summary>
        /// A dependent store refused the peer for capacity, so what had already
        /// been created for it is withdrawn. A table never raises this for a
        /// record it refused to store: a refused record was never held.
        /// </summary>
        CapacityRefused = 11
    }

    /// <summary>
    /// The closed set of release reasons, as an exhaustive switch rather than a
    /// range check, so adding an enum member without deciding here fails closed.
    /// </summary>
    public static class PeerRecordReleaseReasons
    {
        /// <summary>
        /// True for the named reasons only. <c>None</c> and any byte that is not
        /// a declared member are refused, and a refused reason releases nothing.
        /// </summary>
        public static bool IsDefined(PeerRecordReleaseReason reason)
        {
            switch (reason)
            {
                case PeerRecordReleaseReason.Completed:
                case PeerRecordReleaseReason.Cancelled:
                case PeerRecordReleaseReason.TimedOut:
                case PeerRecordReleaseReason.PeerLeft:
                case PeerRecordReleaseReason.AdmissionChanged:
                case PeerRecordReleaseReason.SceneTransition:
                case PeerRecordReleaseReason.Load:
                case PeerRecordReleaseReason.LobbyExit:
                case PeerRecordReleaseReason.EpochChanged:
                case PeerRecordReleaseReason.Superseded:
                case PeerRecordReleaseReason.CapacityRefused:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Throw for a reason that is not one of the named ones. Every release
        /// entry point that takes a reason calls this before it asks or changes
        /// anything.
        ///
        /// The refusal is loud on purpose. A reason is always chosen by code,
        /// never by a peer, so an unset or undeclared one is a programming
        /// error and not a condition to tolerate at run time. Returning "nothing
        /// released" instead would be indistinguishable from a peer that held
        /// nothing, and on a peer-leave or lobby-exit path it would leave every
        /// record of the departed peer held with nothing to say so. A release
        /// aimed at nobody is different: its target comes from session data, so
        /// it stays a quiet "nothing released".
        /// </summary>
        public static void Require(PeerRecordReleaseReason reason, string parameterName)
        {
            if (IsDefined(reason))
                return;

            throw new ArgumentOutOfRangeException(
                parameterName,
                (byte)reason,
                "A peer record release needs one of the named reasons.");
        }
    }

    /// <summary>
    /// What a registered store's records are tied to. It decides whether a
    /// scene transition reaches the store. A world-root store holds records that
    /// refer to the world root of the scene, so a Single-mode scene load releases
    /// them. A session-scoped store keeps its records for the lobby session, and
    /// a scene transition leaves them alone. A record keyed by peer is still
    /// session-scoped when the session owns it.
    /// </summary>
    public enum PeerRecordScope : byte
    {
        /// <summary>The records belong to the session. A scene transition does not release them.</summary>
        Session = 0,

        /// <summary>The records refer to the world root. A scene transition releases them.</summary>
        WorldRoot = 1
    }

    /// <summary>
    /// What a store of peer-owned records must offer so one place can release a
    /// departed peer, a stale admission or a whole session without knowing what
    /// the records are. Each call returns how many records it released. A store
    /// refuses an unnamed reason by throwing, as
    /// <c>PeerRecordReleaseReasons.Require</c> does; the hub checks first, so a
    /// store asked through the hub is only ever given a named reason.
    /// </summary>
    public interface IPeerSessionRecords
    {
        /// <summary>Release whatever this peer owns, in any incarnation.</summary>
        int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason);

        /// <summary>Release every record.</summary>
        int ReleaseAll(PeerRecordReleaseReason reason);

        /// <summary>
        /// Release every record whose key the caller no longer recognises as a
        /// current admission.
        /// </summary>
        int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason);
    }

    /// <summary>
    /// One fan-out point for releasing peer-owned records across features.
    ///
    /// Without it every teardown path keeps its own hand-written list of
    /// subsystems to clear, and a feature added later is released on a peer
    /// leaving but forgotten on a lobby exit, or the reverse. Features register
    /// their store once; the session code asks the hub.
    ///
    /// Stores are asked in registration order, and every store registered when a
    /// release began is asked exactly once even if an earlier store's cleanup
    /// throws or unregisters it. Faults are collected and reported together
    /// after the last store, so one feature's broken cleanup cannot strand
    /// another feature's records. A release without a named reason, or a stale
    /// sweep without a predicate, is a caller defect and throws before any store
    /// is asked. The hub holds no clock, no thread and no peer state of its own;
    /// it is used from the thread that owns the session.
    ///
    /// <c>ReleasePeer</c> is deliberately blind to the incarnation: it releases
    /// whatever the peer holds in every store at that moment, which is right
    /// when the peer is gone. It is the wrong call from the cleanup of one
    /// admission's record, because the peer may already have been admitted
    /// again and that call would take the new admission's records with it.
    /// Cleanup that belongs to one admission releases by key in its own store.
    ///
    /// A departure needs both halves, because not every store can judge a key.
    /// A table keyed by admission releases the departed admission's records by
    /// <c>ReleaseStale</c>. A store that keeps only a Steam ID has nothing for a
    /// key sweep to match and answers it with zero, so only <c>ReleasePeer</c>
    /// reaches it. <c>ReleaseDepartedPeer</c> runs the keyed half and then the
    /// Steam-ID half, and runs the Steam-ID half only while the caller reports
    /// that the peer holds no admission, checked again before every store.
    /// </summary>
    public sealed class PeerSessionReleaseHub
    {
        /// <summary>
        /// The session's one fan-out point. A feature registers its store when
        /// it creates it; the transport releases a departed peer and both
        /// session boundaries release everything still held. Registration is
        /// idempotent and lasts as long as the store, which is usually the
        /// process, so a feature created once registers once.
        /// </summary>
        public static PeerSessionReleaseHub Shared { get; } =
            new PeerSessionReleaseHub();

        /// <summary>
        /// Registrations come from code, never from peer input; the cap only
        /// keeps a registration leak from growing without bound.
        /// </summary>
        public const int MaxRegisteredStores = 32;

        private const string FaultMessage =
            "One or more peer record stores failed while releasing.";

        private readonly List<IPeerSessionRecords> stores =
            new List<IPeerSessionRecords>();
        private readonly List<PeerRecordScope> scopes =
            new List<PeerRecordScope>();

        /// <summary>Number of registered stores, for diagnostics and tests.</summary>
        public int Count => stores.Count;

        /// <summary>
        /// Add a session-scoped store at the end of the order. False, with
        /// nothing changed, for a missing store, one that is already registered,
        /// or a full hub.
        /// </summary>
        public bool Register(IPeerSessionRecords records)
        {
            return Register(records, PeerRecordScope.Session);
        }

        /// <summary>
        /// Add a store with the scope its records are tied to. The same false
        /// results as <c>Register</c>, and an undeclared scope is refused too.
        /// </summary>
        public bool Register(IPeerSessionRecords records, PeerRecordScope scope)
        {
            if (records == null || IndexOf(records) >= 0)
                return false;
            if (scope != PeerRecordScope.Session && scope != PeerRecordScope.WorldRoot)
                return false;
            if (stores.Count >= MaxRegisteredStores)
                return false;

            stores.Add(records);
            scopes.Add(scope);
            return true;
        }

        /// <summary>
        /// Remove a store. Its records are not released: a feature that shuts
        /// down releases its own records first, with the reason it knows.
        /// </summary>
        public bool Unregister(IPeerSessionRecords records)
        {
            int index = records == null ? -1 : IndexOf(records);
            if (index < 0)
                return false;

            stores.RemoveAt(index);
            scopes.RemoveAt(index);
            return true;
        }

        public bool IsRegistered(IPeerSessionRecords records)
        {
            return records != null && IndexOf(records) >= 0;
        }

        /// <summary>
        /// Release everything one peer owns in every registered store. The null
        /// peer reaches no store; an unnamed reason throws before any is asked.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;

            IPeerSessionRecords[] targets = stores.ToArray();
            List<Exception> faults = null;
            int released = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                try
                {
                    released += targets[i].ReleasePeer(steamId, reason);
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }
            }

            ThrowIfAny(faults);
            return released;
        }

        /// <summary>
        /// Release every record in every registered store. A scene transition
        /// reaches only the world-root stores: a session- or peer-scoped store
        /// keeps its records, because the scene did not end the session. An
        /// unnamed reason throws before any store is asked.
        /// </summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            IPeerSessionRecords[] targets = TargetsFor(reason);
            List<Exception> faults = null;
            int released = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                try
                {
                    released += targets[i].ReleaseAll(reason);
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }
            }

            ThrowIfAny(faults);
            return released;
        }

        /// <summary>
        /// Release, in every registered store, the records whose key the caller
        /// no longer recognises. A missing predicate and an unnamed reason are
        /// caller defects, reported in that order before any store is asked.
        /// </summary>
        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            IPeerSessionRecords[] targets = stores.ToArray();
            List<Exception> faults = null;
            int released = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                try
                {
                    released += targets[i].ReleaseStale(isCurrent, reason);
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }
            }

            ThrowIfAny(faults);
            return released;
        }

        /// <summary>
        /// Release what one departing admission owns: the record filed under
        /// that admission, and any older record of the same Steam ID. A record
        /// of a newer admission of the same peer is kept, and so is every other
        /// peer's record. An incomplete key names no admission and releases
        /// nothing. An unnamed reason throws before any store is asked.
        ///
        /// This is the departure path. <c>ReleasePeer</c> would take the newer
        /// admission's records with the old one, so the transport calls this with
        /// the admission the departure ends. The predicate is handed to
        /// <c>ReleaseStale</c>, which asks every store to release the records the
        /// predicate does not keep.
        /// </summary>
        public int ReleaseDeparture(PeerSessionKey departing, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (!departing.IsValid)
                return 0;

            return ReleaseStale(
                key => !(key.IsSamePeer(departing) && !key.IsNewerIncarnationOf(departing)),
                reason);
        }

        /// <summary>
        /// Release everything a departed peer owned, in both halves. First the
        /// admission the departure ended, when <paramref name="ended"/> names this
        /// peer: its records and any older record of the same Steam ID go through
        /// <see cref="ReleaseDeparture"/>, and a newer admission's records stay.
        /// Then each store's <c>ReleasePeer</c>, in registration order, which is
        /// the only call that reaches a store that keeps a Steam ID and no
        /// admission.
        ///
        /// <c>ReleasePeer</c> is blind to the incarnation, so it runs only while
        /// <paramref name="peerHoldsNoAdmission"/> says the peer holds no
        /// admission. The predicate is asked before every store, and the first
        /// time it says otherwise the remaining stores are not asked: a store's
        /// own cleanup (or the keyed half) may have admitted a successor, and the
        /// successor's records are not the departed admission's. The predicate is
        /// the caller's, read from its own session; the hub holds no admission
        /// state. A predicate that throws counts as "holds an admission".
        ///
        /// A key that names another peer is ambiguous, and so is released as
        /// nothing at all. A zero Steam ID reaches no store. A missing predicate
        /// is a caller defect, reported before an unnamed reason, and both throw
        /// before any store is asked. Faults are collected as in the other
        /// entry points, and every store the first half owes is still asked.
        /// Never call this from a store's own release callback.
        /// </summary>
        public int ReleaseDepartedPeer(
            ulong steamId,
            PeerSessionKey ended,
            PeerRecordReleaseReason reason,
            Func<bool> peerHoldsNoAdmission)
        {
            if (peerHoldsNoAdmission == null)
                throw new ArgumentNullException(nameof(peerHoldsNoAdmission));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;
            if (ended.IsValid && ended.SteamId != steamId)
                return 0;

            IPeerSessionRecords[] targets = stores.ToArray();
            List<Exception> faults = null;
            int released = 0;

            if (ended.IsValid)
            {
                try
                {
                    released += ReleaseDeparture(ended, reason);
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }
            }

            for (int i = 0; i < targets.Length; i++)
            {
                bool noAdmission;
                try
                {
                    noAdmission = peerHoldsNoAdmission();
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                    break;
                }

                if (!noAdmission)
                    break;

                try
                {
                    released += targets[i].ReleasePeer(steamId, reason);
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }
            }

            ThrowIfAny(faults);
            return released;
        }

        private IPeerSessionRecords[] TargetsFor(PeerRecordReleaseReason reason)
        {
            if (reason != PeerRecordReleaseReason.SceneTransition)
                return stores.ToArray();

            var worldRoot = new List<IPeerSessionRecords>();
            for (int i = 0; i < stores.Count; i++)
            {
                if (scopes[i] == PeerRecordScope.WorldRoot)
                    worldRoot.Add(stores[i]);
            }

            return worldRoot.ToArray();
        }

        private int IndexOf(IPeerSessionRecords records)
        {
            // Identity, not Equals: two stores that compare equal are still two
            // sets of records that both need releasing.
            for (int i = 0; i < stores.Count; i++)
            {
                if (object.ReferenceEquals(stores[i], records))
                    return i;
            }

            return -1;
        }

        private static void Collect(ref List<Exception> faults, Exception fault)
        {
            if (faults == null)
                faults = new List<Exception>();

            // A table reports its own per-record callback faults as one
            // aggregate. Unwrap it so the caller sees every failing cleanup at
            // one level instead of a tree shaped like the registration order.
            if (fault is AggregateException aggregate &&
                aggregate.InnerExceptions.Count > 0)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    faults.Add(inner);
                return;
            }

            faults.Add(fault);
        }

        private static void ThrowIfAny(List<Exception> faults)
        {
            if (faults != null)
                throw new AggregateException(FaultMessage, faults);
        }
    }
}
