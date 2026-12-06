using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What host-settled object deaths need from one game: its identity and
    /// role, the session, the live objects, the transport and the native
    /// zero-health activity. The combat sync implements it over the game and
    /// Steam; tests implement it over a modeled lobby.
    /// </summary>
    internal interface IObjectDeathPort
    {
        ulong LocalSteamId { get; }
        bool IsHost { get; }

        // The current session, which the round ranks under; false without one.
        bool TryGetSession(out object session, out ulong epoch);
        bool IsSessionCurrent(object session);

        // Whether the actor is a current member of the lobby.
        bool IsActorPresent(ulong actor);

        // The host's live ordinary object of this state, captured with its
        // world; null when there is none.
        object ResolveTarget(long uniqueId, string objId);

        // Whether a capture is still the same live object state in the same
        // world.
        bool IsTargetCurrent(object target);
        // The local claimant still holds the same object at zero HP. The host
        // deliberately does not require this of a remote request target: its
        // copy may not have received the claimant's health update yet.
        bool IsLocalTargetDown(object target);

        void SendRequest(object session, ulong attempt, long uniqueId, string objId);
        bool SendDecision(ulong actor, ulong attempt, long uniqueId, string objId,
            ObjectDeathOutcome outcome, ulong winner, object session, ulong revision,
            Func<bool> isStillCurrent);

        // Run a granted claim's zero-health activity once, with the deferral
        // bypassed, under the attempt and host revision of its grant; true
        // when it completed.
        bool RunGranted(object target, object session, CombatDeathBinding binding);

        // A claim that lost: the copy keeps zero health with its zero-health
        // latch cleared, and nothing is recorded.
        void ApplyLoss(object target, object session);

        // Whether a shared ordinary object admits this claimant: an object the host
        // tracks as shared work is granted only to its finisher, once its sum is zero.
        bool MayAdmitSharedWorkFinish(long uniqueId, string objId, ulong actor);

        void Log(string message);
    }

    /// <summary>
    /// The event object of the zero-health start that runs now (decision 106, note ET). The death round's granted
    /// run sets it around the native zero-health activity, so the guest's start request can name the object.
    /// </summary>
    internal static class SceneStartObjectEventContext
    {
        public struct State
        {
            public long UniqueId;
            public string ObjId;
        }

        private static State current;

        public static State Current => current;

        /// <summary>Sets the event object and returns the state it replaces, for <see cref="End"/>.</summary>
        public static State Begin(long uniqueId, string objId)
        {
            State previous = current;
            current = new State { UniqueId = uniqueId, ObjId = objId };
            return previous;
        }

        public static void End(State previous)
        {
            current = previous;
        }
    }
    /// <summary>
    /// Host-settled deaths of ordinary objects on one game (see the design
    /// note): a local hit that brings an ordinary object to zero becomes a
    /// pending claim instead of running the zero-health activity; a client
    /// asks the host, the host queues its own hits and the clients' requests
    /// in one round on its next update, and only the winner runs the activity,
    /// once, from its next update. The coordinator is pure state over the
    /// port; the caller supplies the attempts and the time.
    /// </summary>
    internal sealed class ObjectDeathCoordinator
    {
        // At most this many claimants keep a membership token; a session has
        // at most four players.
        internal const int MaxActorLifetimes = 16;

        // The host sweeps expired grants at most this often.
        internal const float GrantSweepSeconds = 1f;

        private sealed class Entry
        {
            internal ulong Actor;
            internal ulong Attempt;
            internal long UniqueId;
            internal string ObjId;
            internal object Target;
            internal object Session;
            internal object ActorLifetime;
            internal bool Local;
        }

        /// <summary>What a destroy or replacement hook captures.</summary>
        internal sealed class RetireScope
        {
            internal RetireScope(
                ObjectDeathStateCapture grant,
                long uniqueId,
                string objId,
                ObjectDeathPendingClaim claim)
            {
                Grant = grant;
                UniqueId = uniqueId;
                ObjId = objId;
                Claim = claim;
            }

            internal ObjectDeathStateCapture Grant { get; }
            internal long UniqueId { get; }
            internal string ObjId { get; }
            internal ObjectDeathPendingClaim Claim { get; }
        }

        private readonly IObjectDeathPort port;
        private readonly ObjectDeathPendingClaims claims = new ObjectDeathPendingClaims();
        private readonly ObjectDeathRound round = new ObjectDeathRound();
        private readonly ObjectDeathGrantTable grants = new ObjectDeathGrantTable();
        private readonly ObjectDeathAnswerMemory answers = new ObjectDeathAnswerMemory();

        // Current membership token per claimant. A peer release removes it;
        // a queued claim keeps the old token and is neither admitted nor
        // answered after the release.
        private readonly Dictionary<ulong, object> actorLifetimes = new Dictionary<ulong, object>();
        private float nextGrantSweep;
        private object currentSession;
        private bool hasCurrentSession;

        internal ObjectDeathCoordinator(IObjectDeathPort port)
        {
            this.port = port ?? throw new ArgumentNullException(nameof(port));
        }

        internal int PendingCount => claims.Count;
        internal int RoundCount => round.Count;
        internal int GrantCount => grants.Count;

        // The winner of the live or settled grant of one object state; false when no grant stands.
        internal bool TryGetGrantWinner(long uniqueId, string objId, float now, out ulong winner) =>
            grants.TryGetGrantOrRetiredWinner(uniqueId, objId, now, out winner);
        internal int SeenDeadCount => claims.SeenDeadCount;
        internal int AnsweredActorCount => answers.ActorCount;
        internal int ActorLifetimeCount => actorLifetimes.Count;

        internal object CaptureTargetLifetime(long uniqueId, string objId) =>
            grants.CaptureLifetime(uniqueId, objId);

        internal bool IsTargetLifetimeCurrent(long uniqueId, string objId, object lifetime) =>
            grants.IsLifetimeCurrent(uniqueId, objId, lifetime);

        internal void PrepareSession() => EnsureCurrentSession();

        internal bool IsPending(long uniqueId, string objId) => claims.IsPending(uniqueId, objId);

        /// <summary>
        /// Whether a hit on a state standing at zero with its latch spent may
        /// claim it: this game's own claim on it was refused, went
        /// unanswered, or lost to a winner that showed nothing for twenty
        /// seconds; or this game holds nothing of the unique id at all, as
        /// after a save was loaded with the object at zero (implementer's
        /// choice: otherwise nobody could ever break it again). A state seen
        /// dead waits for its destroy or replacement.
        /// </summary>
        internal bool MayClaimAgain(long uniqueId, string objId, float now) =>
            DeathClaimPolicy.IsValidObjectState(uniqueId, objId) &&
            (claims.MayClaimAgain(uniqueId, objId, now) || !claims.Tracks(uniqueId));

        /// <summary>
        /// A local hit brought an ordinary object to zero. True when the hit
        /// is deferred: the native activity must not run now. A new zero of a
        /// state already pending is skipped and sends nothing; a hit beyond the
        /// pending bound is skipped, logged and left retryable.
        /// </summary>
        internal bool TryDefer(long uniqueId, string objId, object target, ulong attempt, float now)
        {
            EnsureCurrentSession();
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId) || target == null)
                return false;
            if (claims.IsPending(uniqueId, objId))
                return true;
            // A claim left by an earlier state of the unique id belongs to an
            // object state that is gone.
            if (claims.TryGet(uniqueId, out ObjectDeathPendingClaim stale) &&
                !string.Equals(stale.ObjId, objId, StringComparison.Ordinal))
                claims.ForgetObject(uniqueId);

            object session = TryCaptureSession(out _);
            ulong actor = port.LocalSteamId;
            bool isHost = port.IsHost;
            if (!claims.TryBegin(attempt, uniqueId, objId, target, now, session, actor, isHost))
            {
                claims.MarkRetryable(uniqueId, objId);
                port.Log("object death claim skipped for uid=" + uniqueId + ": too many pending claims");
                return true;
            }

            if (!port.IsHost)
            {
                port.SendRequest(session, attempt, uniqueId, objId);
                return true;
            }

            if (session == null || !port.IsSessionCurrent(session) ||
                !round.TryAdd(port.LocalSteamId, attempt, uniqueId, objId, new Entry
                {
                    Actor = port.LocalSteamId,
                    Attempt = attempt,
                    UniqueId = uniqueId,
                    ObjId = objId,
                    Target = target,
                    Session = session,
                    Local = true,
                }))
            {
                claims.Decide(attempt, uniqueId, objId, ObjectDeathOutcome.Refused, 0UL, 0UL,
                    port.LocalSteamId, now, out _);
                port.Log("object death claim of the host refused for uid=" + uniqueId +
                    ": no session or the round is full");
            }
            return true;
        }

        /// <summary>
        /// A later hit on an object standing at zero: claim it again when
        /// <see cref="MayClaimAgain"/> allows it.
        /// </summary>
        internal bool TryClaimAgain(long uniqueId, string objId, object target, ulong attempt, float now)
        {
            if (!MayClaimAgain(uniqueId, objId, now))
                return false;
            return TryDefer(uniqueId, objId, target, attempt, now);
        }

        /// <summary>
        /// The host receives a client's request: a repeated attempt gets its
        /// first answer again; a request without a session, from a departed
        /// claimant, beyond the round's bounds, or for an object the host does
        /// not hold as an ordinary live object is refused at once; any other
        /// waits for the round of the host's next update. The bounds are
        /// checked before the target is searched for, and nothing a client
        /// sends is logged, so a member's requests cannot flood the log.
        /// </summary>
        internal void OnRequest(ulong sender, ulong attempt, long uniqueId, string objId, float now)
        {
            EnsureCurrentSession();
            if (!port.IsHost || sender == 0UL || sender == port.LocalSteamId || attempt == 0UL)
                return;
            object session = TryCaptureSession(out _);
            // Taken first, before anything that could release the sender.
            object lifetime = LifetimeOf(sender);
            if (answers.TryGet(sender, attempt, out ObjectDeathAnswer previous))
            {
                if (previous.UniqueId == uniqueId &&
                    string.Equals(previous.ObjId, objId, StringComparison.Ordinal))
                    Answer(sender, attempt, uniqueId, objId, previous.Outcome, previous.Winner,
                        previous.Revision, session, lifetime);
                return;
            }
            if (lifetime == null || !DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
            {
                Answer(sender, attempt, uniqueId, objId, ObjectDeathOutcome.Refused, 0UL, 0UL, session, lifetime);
                return;
            }
            // A copy of an attempt already queued costs nothing more: the
            // round answers it, and a copy that names another state is
            // refused at once.
            if (round.IsQueued(sender, attempt, uniqueId, objId, out bool sameState))
            {
                if (!sameState)
                    Answer(sender, attempt, uniqueId, objId, ObjectDeathOutcome.Refused, 0UL, 0UL, session, lifetime);
                return;
            }

            object target = null;
            bool queued = session != null && port.IsSessionCurrent(session) &&
                port.IsActorPresent(sender) &&
                IsLifetimeCurrent(sender, lifetime) &&
                round.HasRoomFor(sender) &&
                (target = port.ResolveTarget(uniqueId, objId)) != null &&
                port.IsSessionCurrent(session) &&
                IsLifetimeCurrent(sender, lifetime) &&
                round.TryAdd(sender, attempt, uniqueId, objId, new Entry
                {
                    Actor = sender,
                    Attempt = attempt,
                    UniqueId = uniqueId,
                    ObjId = objId,
                    Target = target,
                    Session = session,
                    ActorLifetime = lifetime,
                });
            if (!queued && IsLifetimeCurrent(sender, lifetime))
                Answer(sender, attempt, uniqueId, objId, ObjectDeathOutcome.Refused, 0UL, 0UL, session, lifetime);
        }

        /// <summary>
        /// A client receives the host's decision for one of its claims. A run
        /// waits for the next update; a loss leaves the copy at zero with
        /// nothing recorded; a refusal leaves the state retryable.
        /// </summary>
        internal ObjectDeathClaimResult OnDecision(
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathOutcome outcome,
            ulong winner,
            ulong revision,
            float now)
        {
            EnsureCurrentSession();
            if (port.IsHost || !claims.TryGet(uniqueId, out ObjectDeathPendingClaim pending) ||
                pending.Attempt != attempt || pending.Actor != port.LocalSteamId || pending.IsHost ||
                pending.Session == null || !port.IsSessionCurrent(pending.Session))
                return ObjectDeathClaimResult.Ignored;
            if (!port.IsTargetCurrent(pending.Identity) ||
                (outcome == ObjectDeathOutcome.Run && !port.IsLocalTargetDown(pending.Identity)))
            {
                outcome = ObjectDeathOutcome.Refused;
                winner = 0UL;
                revision = 0UL;
            }
            ObjectDeathClaimResult result = claims.Decide(
                attempt, uniqueId, objId, outcome, winner, revision, port.LocalSteamId, now,
                out ObjectDeathPendingClaim claim);
            if (result != ObjectDeathClaimResult.Ignored)
                LogResult("this game's claim", uniqueId, objId, result, winner);
            if (result == ObjectDeathClaimResult.Lost && claim != null)
                port.ApplyLoss(claim.Identity, claim.Session);
            return result;
        }

        /// <summary>
        /// Another game's death frame for an object state: that game ran the
        /// activity, so this game's claim on the state, and its retry or wait,
        /// end. On the host it settles the sender's own grant, and only when
        /// the frame carries the attempt and revision of that grant.
        /// </summary>
        internal void OnDeathFrame(ulong sender, long uniqueId, string objId, CombatDeathBinding binding,
            float now)
        {
            EnsureCurrentSession();
            if (sender == 0UL || sender == port.LocalSteamId || !port.IsActorPresent(sender))
                return;
            claims.LoseToRemoteDeath(uniqueId, objId, out _);
            if (port.IsHost)
                grants.TrySettleRemote(sender, uniqueId, objId, binding.Bound, binding.Attempt,
                    binding.Revision, now);
        }

        // A member's health update that raises an object above zero.
        internal void OnPositiveHealth(ulong sender, long uniqueId, string objId, float now)
        {
            EnsureCurrentSession();
            if (port.IsHost && sender != port.LocalSteamId && port.IsActorPresent(sender))
                grants.EndSettledOnWinnerHealth(sender, uniqueId, objId, now);
        }

        /// <summary>
        /// The update: the host decides its round; every game runs its granted
        /// claims, drops the claims past their deadline, and the host sweeps
        /// its ended grants.
        /// </summary>
        internal void Tick(float now)
        {
            EnsureCurrentSession();
            if (round.Count > 0)
            {
                if (port.IsHost)
                    ResolveRound(now);
                else
                    round.Clear();
            }
            if (claims.Count > 0)
            {
                var runnable = new List<ObjectDeathPendingClaim>();
                claims.TakeGranted(now, runnable, null);
                for (int i = 0; i < runnable.Count; i++)
                    RunClaim(runnable[i], now);
                claims.Sweep(now, null);
            }
            if (port.IsHost && grants.Count > 0 &&
                ObjectDeathArbitrationPolicy.IsUsableTime(now) && !(now < nextGrantSweep))
            {
                grants.Sweep(now);
                nextGrantSweep = now + GrantSweepSeconds;
            }
        }

        // Before a native destroy or replacement; null when nothing of the
        // state is held.
        internal RetireScope Capture(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return null;
            ObjectDeathStateCapture grant = grants.Capture(uniqueId, objId);
            claims.TryGet(uniqueId, out ObjectDeathPendingClaim claim);
            if (claim != null && !string.Equals(claim.ObjId, objId, StringComparison.Ordinal))
                claim = null;
            return new RetireScope(grant, uniqueId, objId, claim);
        }

        // After the native destroy or replacement of the captured state ran.
        internal bool Retire(RetireScope scope, float now)
        {
            if (scope == null)
                return false;
            bool changed = grants.Retire(scope.Grant, now);
            if (!changed)
                return false;
            changed |= claims.ForgetObjectState(scope.UniqueId, scope.ObjId, scope.Claim);
            return changed;
        }

        // A released peer: its queued claims leave the round unanswered, its
        // unsettled grants end, and its answers and token are forgotten.
        internal void ReleaseActor(ulong actor)
        {
            EnsureCurrentSession();
            if (actor == 0UL)
                return;
            actorLifetimes.Remove(actor);
            round.WithdrawActor(actor);
            grants.ReleaseActor(actor);
            answers.ForgetActor(actor);
        }

        internal void Clear()
        {
            claims.Clear();
            round.Clear();
            grants.Clear();
            answers.Clear();
            actorLifetimes.Clear();
            nextGrantSweep = 0f;
            currentSession = null;
            hasCurrentSession = false;
        }

        private void ResolveRound(float now)
        {
            if (!port.TryGetSession(out object session, out ulong epoch))
            {
                // Without a session nothing can be ranked: every claim is
                // refused at once rather than left to time out.
                session = null;
                epoch = 0UL;
            }
            try
            {
                round.Resolve(grants, epoch, now,
                    tag => Admit(tag as Entry, session),
                    (tag, decision) => Publish(tag as Entry, decision, now));
            }
            catch (InvalidOperationException ex)
            {
                port.Log("object death round callback failed: " +
                    (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
            }
        }

        private bool Admit(Entry entry, object session)
        {
            if (entry == null || session == null || !ReferenceEquals(entry.Session, session) ||
                !port.IsSessionCurrent(session) || !port.IsHost)
                return false;
            // The token is read again after the membership query, which may
            // release the claimant.
            if (!entry.Local &&
                (!IsLifetimeCurrent(entry.Actor, entry.ActorLifetime) || !port.IsActorPresent(entry.Actor) ||
                 !IsLifetimeCurrent(entry.Actor, entry.ActorLifetime)))
                return false;
            if (!port.IsTargetCurrent(entry.Target) || (entry.Local && !port.IsLocalTargetDown(entry.Target)))
                return false;
            if (!port.MayAdmitSharedWorkFinish(entry.UniqueId, entry.ObjId, entry.Actor))
                return false;
            return IsEntrySessionCurrent(entry, session);
        }

        private void Publish(Entry entry, ObjectDeathDecision decision, float now)
        {
            if (entry == null)
                return;
            if (!IsEntrySessionCurrent(entry, entry.Session) ||
                !port.IsTargetCurrent(entry.Target))
            {
                if (decision.Grant != null)
                    grants.Cancel(decision.Grant);
                if (entry.Local && IsEntrySessionCurrent(entry, entry.Session))
                    DecideLocal(entry, ObjectDeathDecision.Refused(), now);
                return;
            }
            if (entry.Local)
            {
                if (!port.IsLocalTargetDown(entry.Target))
                {
                    if (decision.Grant != null)
                        grants.Cancel(decision.Grant);
                    DecideLocal(entry, ObjectDeathDecision.Refused(), now);
                    return;
                }
                DecideLocal(entry, decision, now);
                return;
            }
            // A departed claimant is not answered; its grant ends with the
            // release.
            if (!IsLifetimeCurrent(entry.Actor, entry.ActorLifetime) ||
                !port.IsActorPresent(entry.Actor) ||
                !IsLifetimeCurrent(entry.Actor, entry.ActorLifetime) ||
                !IsEntrySessionCurrent(entry, entry.Session))
            {
                if (decision.Grant != null)
                    grants.Cancel(decision.Grant);
                return;
            }
            if (!Answer(entry.Actor, entry.Attempt, entry.UniqueId, entry.ObjId,
                decision.Outcome, decision.Winner, RevisionOf(decision), entry.Session,
                entry.ActorLifetime, entry.Target) &&
                decision.Grant != null)
                grants.Cancel(decision.Grant);
        }

        private void RunClaim(ObjectDeathPendingClaim claim, float now)
        {
            if (claim.Session == null || claim.Actor != port.LocalSteamId || claim.IsHost != port.IsHost ||
                !port.IsSessionCurrent(claim.Session))
                return;
            // A claim whose object is gone or replaced runs nothing; the host's
            // grant for it runs out.
            if (!port.IsTargetCurrent(claim.Identity))
                return;
            if (!port.IsLocalTargetDown(claim.Identity))
            {
                claims.RejectGranted(claim);
                grants.Cancel(claim.Grant);
                return;
            }
            // A run that did not happen settles nothing; its claim is gone and
            // nothing else of the state is held, so a later hit may claim it.
            bool ran = port.IsSessionCurrent(claim.Session) && port.IsTargetCurrent(claim.Identity) &&
                port.IsLocalTargetDown(claim.Identity) &&
                port.RunGranted(claim.Identity, claim.Session,
                    new CombatDeathBinding(claim.Attempt, claim.Revision));
            if (ran && claim.Grant != null)
                grants.TrySettleLocal(claim.Grant, now);
            else if (!ran && port.IsSessionCurrent(claim.Session) && port.IsTargetCurrent(claim.Identity) &&
                !port.IsLocalTargetDown(claim.Identity))
            {
                claims.RejectGranted(claim);
                grants.Cancel(claim.Grant);
            }
        }

        // One line per claim of this game's own that was decided, for live
        // checks: granted, lost (to whom) or refused. A client's claims are
        // logged by that client, so a member's requests cannot flood the
        // host's log.
        private void LogResult(string claim, long uniqueId, string objId,
            ObjectDeathClaimResult result, ulong winner)
        {
            string what = result == ObjectDeathClaimResult.Granted ? "granted"
                : result == ObjectDeathClaimResult.Lost ? "lost to " + winner
                : "refused";
            port.Log("object death of uid=" + uniqueId + " obj=" + objId + ": " + claim + " " + what);
        }

        // The revision a decision names: the host revision of a run's grant,
        // and zero for a loss or a refusal.
        private static ulong RevisionOf(ObjectDeathDecision decision) =>
            decision.Outcome == ObjectDeathOutcome.Run && decision.Grant != null
                ? decision.Grant.Revision
                : 0UL;

        private bool Answer(ulong actor, ulong attempt, long uniqueId, string objId,
            ObjectDeathOutcome outcome, ulong winner, ulong revision, object session,
            object actorLifetime, object target = null)
        {
            if (!IsAnswerCurrent(actor, actorLifetime, session, target))
                return false;
            if (!port.SendDecision(actor, attempt, uniqueId, objId, outcome, winner, session, revision,
                () => IsAnswerCurrent(actor, actorLifetime, session, target)))
                return false;
            if (IsLifetimeCurrent(actor, actorLifetime))
                answers.Remember(actor, new ObjectDeathAnswer(attempt, uniqueId, objId, outcome, winner, revision));
            // A send callback may release the actor after accepting this
            // frame. Its result stays published, but release still wins the
            // passive answer-memory check above.
            return true;
        }

        private bool IsAnswerCurrent(ulong actor, object actorLifetime, object session, object target)
        {
            if (session == null || !port.IsHost || !IsLifetimeCurrent(actor, actorLifetime) ||
                !port.IsSessionCurrent(session) || !port.IsActorPresent(actor) ||
                !port.IsSessionCurrent(session) || (target != null && !port.IsTargetCurrent(target)))
                return false;
            // Session and target checks can call native or transport code. The
            // original token is deliberately the final membership proof.
            return IsLifetimeCurrent(actor, actorLifetime);
        }

        private void DecideLocal(Entry entry, ObjectDeathDecision decision, float now)
        {
            ObjectDeathClaimResult result = claims.DecideLocal(
                entry.Attempt, entry.UniqueId, entry.ObjId, decision, port.LocalSteamId, now,
                out ObjectDeathPendingClaim claim);
            if (result != ObjectDeathClaimResult.Ignored)
                LogResult("the host's claim", entry.UniqueId, entry.ObjId, result, decision.Winner);
            if (result == ObjectDeathClaimResult.Lost && claim != null)
                port.ApplyLoss(claim.Identity, claim.Session);
        }

        private bool IsEntrySessionCurrent(Entry entry, object session) =>
            entry != null && session != null && ReferenceEquals(entry.Session, session) &&
            port.IsHost && entry.Local == (entry.Actor == port.LocalSteamId) &&
            port.IsSessionCurrent(session);

        private object TryCaptureSession(out ulong epoch)
        {
            return port.TryGetSession(out object session, out epoch) ? session : null;
        }

        private void EnsureCurrentSession()
        {
            if (!port.TryGetSession(out object session, out _) || session == null)
            {
                if (hasCurrentSession)
                    Clear();
                return;
            }
            if (!hasCurrentSession || !ReferenceEquals(currentSession, session))
            {
                Clear();
                currentSession = session;
                hasCurrentSession = true;
            }
        }

        private object LifetimeOf(ulong actor)
        {
            if (actorLifetimes.TryGetValue(actor, out object lifetime))
                return lifetime;
            if (actorLifetimes.Count >= MaxActorLifetimes)
                return null;
            lifetime = new object();
            actorLifetimes.Add(actor, lifetime);
            return lifetime;
        }

        private bool IsLifetimeCurrent(ulong actor, object lifetime) =>
            lifetime != null &&
            actorLifetimes.TryGetValue(actor, out object current) &&
            ReferenceEquals(current, lifetime);
    }
}
