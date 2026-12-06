using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What the host's script ledger asks the running game about. The game
    /// supplies one (the lobby installs it before the host command path
    /// begins); the tests supply a fake. It reads facts only: the active native
    /// world's generation and the admission one player holds now. It grants no
    /// authority and mutates nothing.
    /// </summary>
    internal interface IScriptOperationAuthority
    {
        /// <summary>The active native world's generation, zero while no world is active.</summary>
        ulong GetWorldGeneration();

        /// <summary>
        /// The admission the player holds now, as the session registry names it,
        /// or the default key when the player holds none.
        /// </summary>
        PeerSessionKey GetCurrentAdmission(ulong actorSteamId);
    }

    /// <summary>
    /// The one place the host's <see cref="IScriptOperationAuthority"/> is
    /// installed. The composition reads <see cref="Current"/> when it builds the
    /// host's script operations. Without an installed authority the host reads
    /// no world and no admission, so nothing can be tracked and every
    /// continuation is refused (fail closed).
    /// </summary>
    internal static class ScriptOperationHostSeams
    {
        private sealed class UnavailableAuthority : IScriptOperationAuthority
        {
            public ulong GetWorldGeneration()
            {
                return 0UL;
            }

            public PeerSessionKey GetCurrentAdmission(ulong actorSteamId)
            {
                return default(PeerSessionKey);
            }
        }

        private static readonly IScriptOperationAuthority Unavailable = new UnavailableAuthority();
        private static IScriptOperationAuthority installed = Unavailable;

        public static IScriptOperationAuthority Current => installed;

        /// <summary>Install the live authority. Null restores the unavailable one.</summary>
        public static void Install(IScriptOperationAuthority authority)
        {
            installed = authority ?? Unavailable;
        }
    }

    /// <summary>
    /// The host session's script operations: one <see cref="ScriptOperationLedger"/>
    /// for one session epoch, the authority snapshot that reads the live
    /// admission and world, and the departure, world and epoch hooks that close
    /// the scripts those changes make obsolete. It holds no clock, sends nothing,
    /// runs no script and mutates no game state.
    ///
    /// <para>The host session builds it with its composition and ends it with
    /// it. Nothing opens a root yet: a later slice opens roots through
    /// <see cref="Ledger"/> and must call <see cref="TryTrackRoot(ScriptOperationScope, PeerSessionKey)"/>
    /// for each one at once, because only a tracked root can be closed by
    /// admission when a departure names an admission that is not the player's
    /// newest. A root that is not tracked is still closed when the player is
    /// released by Steam ID, when the world or the epoch changes, and it cannot
    /// be resumed once the player's admission differs.</para>
    ///
    /// <para>Ledger threading: the ledger binds to the thread that constructs it
    /// and poisons itself on a call from another thread. This type is built and
    /// used on that thread. A release, a world activation or an end that arrives
    /// from another thread changes nothing here and leaves the ledger's own mark:
    /// the owner thread's next call closes every script (the ledger's rule).</para>
    /// </summary>
    internal sealed class ScriptOperationHost
    {
        /// <summary>The most roots tracked at once: the ledger's own table bound.</summary>
        public const int MaxTrackedRoots = ScriptOperationLedger.MaxOpenScripts;

        private sealed class TrackedRoot
        {
            public readonly ScriptOperationScope Scope;
            public readonly PeerSessionKey Key;

            public TrackedRoot(ScriptOperationScope scope, PeerSessionKey key)
            {
                Scope = scope;
                Key = key;
            }
        }

        private readonly ScriptOperationLedger ledger = new ScriptOperationLedger();
        private readonly ulong sessionEpoch;
        private readonly Func<ulong> worldGeneration;
        private readonly Func<ulong, PeerSessionKey> currentAdmission;
        private readonly List<TrackedRoot> tracked = new List<TrackedRoot>();
        private readonly PeerRecords records;
        private int ended;

        /// <summary>
        /// Build the host's script operations for one session epoch on the
        /// calling thread. A missing delegate reads as unavailable: world zero,
        /// no admission.
        /// </summary>
        public ScriptOperationHost(
            ulong sessionEpoch,
            Func<ulong> worldGeneration,
            Func<ulong, PeerSessionKey> currentAdmission)
        {
            if (sessionEpoch == 0UL)
                throw new ArgumentOutOfRangeException(nameof(sessionEpoch), "A session epoch is never zero.");

            this.sessionEpoch = sessionEpoch;
            this.worldGeneration = worldGeneration;
            this.currentAdmission = currentAdmission;
            records = new PeerRecords(this);
        }

        /// <summary>The ledger of this session. Roots are opened on it and tracked here.</summary>
        public ScriptOperationLedger Ledger => ledger;

        public ulong SessionEpoch => sessionEpoch;

        /// <summary>True once <see cref="End"/> ran. An ended host tracks nothing and resumes nothing.</summary>
        public bool IsEnded => Volatile.Read(ref ended) != 0;

        /// <summary>
        /// The host's entry in the shared peer-record hub. The composition
        /// registers it beside its own and removes it when the session ends.
        /// </summary>
        public IPeerSessionRecords Records => records;

        /// <summary>
        /// Open scripts' roots this host tracks by admission, or
        /// <see cref="ScriptOperationLedger.WrongThreadResult"/> from another
        /// thread. Roots the ledger already closed are not counted.
        /// </summary>
        public int TrackedRootCount
        {
            get
            {
                if (!Settle())
                    return ScriptOperationLedger.WrongThreadResult;
                return tracked.Count;
            }
        }

        /// <summary>
        /// What the authority says is true now: this host's session epoch, the
        /// live world generation, and a resolver from a Steam ID to the
        /// admission generation that player holds now (zero when none). The
        /// resolver is read when a continuation wants to resume, and it answers
        /// zero for a Steam ID the live admission does not name. After the host
        /// ended the snapshot is the default value, which resumes nothing.
        /// </summary>
        public ScriptAuthoritySnapshot CaptureSnapshot()
        {
            if (IsEnded)
                return default(ScriptAuthoritySnapshot);

            return new ScriptAuthoritySnapshot(sessionEpoch, ReadWorld(), ReadAdmissionGeneration);
        }

        /// <summary>
        /// Record one root's admission so a departure of that admission can close
        /// it. The scope must be an open root of this ledger, of this host's
        /// session epoch, opened for the exact admission the key names, and
        /// that admission and the world the root was opened for must still be
        /// the live ones. A root of this ledger that fails one of these
        /// staleness checks is closed, so the caller is never left holding a
        /// root this host would not release; a scope that is not a root of this
        /// ledger, a child and a root that is already closed are refused and left
        /// as they are. Tracking the same root again changes nothing. Owner
        /// thread only.
        /// </summary>
        public bool TryTrackRoot(ScriptOperationScope scope, PeerSessionKey admission)
        {
            return TryTrackRoot(scope, admission, out ScriptLineageFailure _);
        }

        public bool TryTrackRoot(
            ScriptOperationScope scope,
            PeerSessionKey admission,
            out ScriptLineageFailure failure)
        {
            if (!Settle())
            {
                failure = ScriptLineageFailure.WrongThread;
                return false;
            }
            if (scope == null || !scope.IsOwnedBy(ledger))
            {
                failure = ScriptLineageFailure.UnknownScope;
                return false;
            }
            if (!scope.IsRoot)
            {
                failure = ScriptLineageFailure.InvalidKind;
                return false;
            }
            if (!scope.IsOpen)
            {
                failure = scope.ClosedBy;
                return false;
            }
            if (IsEnded || scope.SessionEpoch != sessionEpoch)
                return CloseUntracked(scope, ScriptLineageFailure.EpochChanged, out failure);
            if (!admission.IsValid ||
                admission.SteamId != scope.ActorSteamId ||
                admission.AdmissionGeneration != scope.ActorAdmissionGeneration)
            {
                return CloseUntracked(scope, ScriptLineageFailure.ActorAdmissionChanged, out failure);
            }

            // The readers are game code and may run callbacks that close the
            // root, end the session or change the player's admission: read them,
            // then decide from the state as it is after they returned. The
            // admission is read last, because it is the value a departure or a
            // rejoin changes while the world reader runs.
            ulong world = ReadWorld();
            PeerSessionKey live = ReadAdmission(scope.ActorSteamId);
            if (!scope.IsOpen)
            {
                failure = scope.ClosedBy;
                return false;
            }
            if (IsEnded)
                return CloseUntracked(scope, ScriptLineageFailure.EpochChanged, out failure);
            if (!live.IsValid || live.SteamId != scope.ActorSteamId)
                return CloseUntracked(scope, ScriptLineageFailure.ActorReleased, out failure);
            if (live != admission)
                return CloseUntracked(scope, ScriptLineageFailure.ActorAdmissionChanged, out failure);
            if (world == 0UL || world != scope.WorldGeneration)
                return CloseUntracked(scope, ScriptLineageFailure.WorldReplaced, out failure);

            for (int i = 0; i < tracked.Count; i++)
            {
                if (ReferenceEquals(tracked[i].Scope, scope))
                {
                    failure = ScriptLineageFailure.None;
                    return true;
                }
            }

            if (tracked.Count >= MaxTrackedRoots)
                return CloseUntracked(scope, ScriptLineageFailure.CapacityExceeded, out failure);

            tracked.Add(new TrackedRoot(scope, admission));
            failure = ScriptLineageFailure.None;
            return true;
        }

        /// <summary>
        /// A native world became the active one. Every script authorized for any
        /// other world is closed; zero means no world and closes everything.
        /// Returns the number of scripts closed, zero from another thread (the
        /// ledger then closes everything on its next owner-thread call) and zero
        /// after the host ended.
        /// </summary>
        public int OnWorldActivated(ulong generation)
        {
            if (IsEnded)
                return 0;

            return SettledCount(ledger.InvalidateWorld(generation));
        }

        /// <summary>
        /// End the host's session: close every script and clear the tracking.
        /// Later calls track nothing and release nothing. Returns the number of
        /// scripts closed, and zero when already ended or called from another
        /// thread (the ledger then closes everything on its next owner-thread
        /// call).
        /// </summary>
        public int End()
        {
            if (Interlocked.Exchange(ref ended, 1) != 0)
                return 0;

            int closed = ledger.InvalidateEpoch(0UL);
            if (closed < 0)
                return 0;

            tracked.Clear();
            return closed;
        }

        /// <summary>
        /// Close every script one player initiated, in any admission: the player
        /// holds no admission any more. This is the Steam-ID half of a departure.
        /// </summary>
        internal int ReleaseActor(ulong actorSteamId)
        {
            if (actorSteamId == 0UL || IsEnded)
                return 0;

            return SettledCount(ledger.InvalidateActor(actorSteamId));
        }

        private int ReleaseAll(PeerRecordReleaseReason reason)
        {
            if (IsEnded)
                return 0;

            // A save load replaced the world the scripts were authorized for;
            // every other reason is a session boundary. Either way nothing the
            // old session or world authorized may continue.
            int closed = reason == PeerRecordReleaseReason.Load
                ? ledger.InvalidateWorld(0UL)
                : ledger.InvalidateEpoch(0UL);
            return SettledCount(closed);
        }

        /// <summary>
        /// Close each tracked root whose key the caller no longer recognises as
        /// a current admission, and the scripts under it. The predicate is asked
        /// about every tracked root before anything is closed, so a predicate
        /// that throws releases nothing and its exception reaches the caller
        /// unchanged. The predicate is other code running in the middle of the
        /// sweep: only a root that was asked about and is still tracked is
        /// closed afterwards, and a root tracked while the sweep was asking is
        /// kept and not counted.
        /// </summary>
        private int ReleaseStale(Func<PeerSessionKey, bool> isCurrent)
        {
            if (IsEnded)
                return 0;
            if (!Settle())
            {
                // Another thread: leave the ledger's mark, touch nothing else.
                ledger.InvalidateEpoch(sessionEpoch);
                return 0;
            }

            TrackedRoot[] asked = tracked.ToArray();
            var victims = new List<TrackedRoot>();
            for (int i = 0; i < asked.Length; i++)
            {
                if (!isCurrent(asked[i].Key))
                    victims.Add(asked[i]);
            }

            int closed = 0;
            for (int i = 0; i < victims.Count; i++)
            {
                if (IsEnded)
                    break;
                if (!tracked.Remove(victims[i]))
                    continue;

                int before = ledger.OpenScriptCount;
                ledger.Close(victims[i].Scope);
                int after = ledger.OpenScriptCount;
                if (before >= 0 && after >= 0 && before > after)
                    closed += before - after;
            }

            Prune();
            return closed;
        }

        /// <summary>
        /// The ledger's thread check, then the removal of tracked roots the
        /// ledger has closed. False from another thread, where the list must not
        /// be touched.
        /// </summary>
        private bool Settle()
        {
            if (ledger.OpenScriptCount < 0)
                return false;

            Prune();
            return true;
        }

        private void Prune()
        {
            for (int i = tracked.Count - 1; i >= 0; i--)
            {
                if (!tracked[i].Scope.IsOpen)
                    tracked.RemoveAt(i);
            }
        }

        private int SettledCount(int closed)
        {
            if (closed < 0)
                return 0;

            Prune();
            return closed;
        }

        private bool CloseUntracked(
            ScriptOperationScope scope,
            ScriptLineageFailure reason,
            out ScriptLineageFailure failure)
        {
            if (scope.IsOpen)
                ledger.Close(scope);
            failure = reason;
            return false;
        }

        private ulong ReadWorld()
        {
            Func<ulong> read = worldGeneration;
            if (read == null)
                return 0UL;

            try
            {
                return read();
            }
            catch (Exception)
            {
                // A reader that fails says nothing is true: no world.
                return 0UL;
            }
        }

        private PeerSessionKey ReadAdmission(ulong actorSteamId)
        {
            Func<ulong, PeerSessionKey> read = currentAdmission;
            if (read == null || actorSteamId == 0UL)
                return default(PeerSessionKey);

            try
            {
                return read(actorSteamId);
            }
            catch (Exception)
            {
                // A reader that fails says nothing is true: no admission.
                return default(PeerSessionKey);
            }
        }

        private ulong ReadAdmissionGeneration(ulong actorSteamId)
        {
            if (IsEnded || actorSteamId == 0UL)
                return 0UL;

            PeerSessionKey key = ReadAdmission(actorSteamId);

            // A key that names another player is not this player's admission.
            return key.IsValid && key.SteamId == actorSteamId ? key.AdmissionGeneration : 0UL;
        }

        /// <summary>
        /// This host's entry in the shared hub: the departure, epoch and world
        /// halves of the release, as the hub's two-half departure expects them.
        /// </summary>
        private sealed class PeerRecords : IPeerSessionRecords
        {
            private readonly ScriptOperationHost host;

            public PeerRecords(ScriptOperationHost host)
            {
                this.host = host;
            }

            /// <summary>The Steam-ID half: close what the player started, in any admission.</summary>
            public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                return host.ReleaseActor(steamId);
            }

            public int ReleaseAll(PeerRecordReleaseReason reason)
            {
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                return host.ReleaseAll(reason);
            }

            /// <summary>The keyed half: close each tracked root the predicate rejects.</summary>
            public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
            {
                if (isCurrent == null)
                    throw new ArgumentNullException(nameof(isCurrent));
                PeerRecordReleaseReasons.Require(reason, nameof(reason));
                return host.ReleaseStale(isCurrent);
            }
        }
    }
}
