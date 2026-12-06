using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pure serial arithmetic for canonical "&lt;steamid&gt;:&lt;serial&gt;" drop
    /// ids: the parse every id route shares, the highest serial one account
    /// reached among known ids, and the raise-only comparison a seed obeys.
    /// </summary>
    internal static class DropSerialRule
    {
        // The highest serial the account reached among the ids; 0 when none
        // names it. Ids of other accounts and non-canonical strings are skipped.
        internal static uint HighestSerial(IEnumerable<string> netIds, ulong accountSteamId)
        {
            uint highest = 0U;
            if (netIds == null || accountSteamId == 0UL)
                return 0U;
            foreach (string netId in netIds)
                if (TryParseNetId(netId, out ulong actor, out uint serial) &&
                    actor == accountSteamId && serial > highest)
                    highest = serial;
            return highest;
        }

        // Raise-only: the serial never falls, and an equal or lower proposal
        // changes nothing. False when the proposal did not raise it.
        internal static bool TryRaise(uint current, uint proposed, out uint raised)
        {
            raised = proposed > current ? proposed : current;
            return proposed > current;
        }

        internal static bool TryParseNetId(string netId, out ulong actor, out uint serial)
        {
            actor = 0UL;
            serial = 0U;
            if (string.IsNullOrEmpty(netId) || netId.Length > 32)
                return false;
            int colon = netId.IndexOf(':');
            if (colon <= 0 || colon == netId.Length - 1 ||
                !ulong.TryParse(netId.Substring(0, colon), NumberStyles.None,
                    CultureInfo.InvariantCulture, out actor) || actor == 0UL ||
                !uint.TryParse(netId.Substring(colon + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out serial) || serial == 0U)
                return false;
            return string.Equals(netId,
                actor.ToString(CultureInfo.InvariantCulture) + ":" +
                serial.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The host's serial high-water mark for one admitted account, held for the
    /// exact session object it was admitted under. A drop lifetime of that
    /// session continues the account's serial from it, so a returning player's
    /// first id lies past everything any machine saw in the earlier visit. The
    /// entry is weak in the session: it lives no longer than the session it
    /// belongs to, and no other session can read it.
    /// </summary>
    internal static class DropSerialAdmission
    {
        private static readonly object Sync = new object();
        private static readonly ConditionalWeakTable<object, Mark> Marks =
            new ConditionalWeakTable<object, Mark>();

        private sealed class Mark
        {
            internal readonly ulong ActorSteamId;
            internal uint HighWaterSerial;

            internal Mark(ulong actorSteamId) => ActorSteamId = actorSteamId;
        }

        // The mark names one account of one session. Another account's mark is
        // refused here, so no lifetime ever reads it. Raise-only, so a
        // repeated or older admission for the same session changes nothing.
        internal static bool TryRemember(
            object session,
            ulong sessionActorSteamId,
            ulong admittedActorSteamId,
            uint highWaterSerial)
        {
            if (session == null || sessionActorSteamId == 0UL ||
                admittedActorSteamId != sessionActorSteamId || highWaterSerial == 0U)
                return false;
            lock (Sync)
            {
                if (!Marks.TryGetValue(session, out Mark mark))
                {
                    mark = new Mark(admittedActorSteamId);
                    Marks.Add(session, mark);
                }
                if (mark.ActorSteamId != admittedActorSteamId)
                    return false;
                if (DropSerialRule.TryRaise(mark.HighWaterSerial, highWaterSerial, out uint raised))
                    mark.HighWaterSerial = raised;
                return true;
            }
        }

        // The mark of this actor's admitted session; false for another session,
        // another account, or a session that was admitted without one.
        internal static bool TryGet(
            object session,
            ulong actorSteamId,
            out uint highWaterSerial)
        {
            highWaterSerial = 0U;
            lock (Sync)
            {
                if (session == null || actorSteamId == 0UL ||
                    !Marks.TryGetValue(session, out Mark mark) ||
                    mark.ActorSteamId != actorSteamId || mark.HighWaterSerial == 0U)
                    return false;
                highWaterSerial = mark.HighWaterSerial;
                return true;
            }
        }
    }

    /// <summary>
    /// Exact application, native-world, actor, and session ownership for the
    /// process-local drop identity ledger. Collection references are operation
    /// pins only; replacing a native collection inside the same world must not
    /// restart the ID allocator or discard its tombstones.
    /// </summary>
    internal sealed class DropIdentityLifetimeScope
    {
        internal readonly object Application;
        internal readonly object Save;
        internal readonly object WorldRoot;
        internal readonly object WorldObjects;
        internal readonly object DropList;
        internal readonly object DropObjects;
        internal readonly object SessionTransport;
        internal readonly object OnlineManager;
        internal readonly bool OnlineEnabled;
        internal readonly object Session;
        internal readonly ulong LocalActorSteamId;
        internal readonly ulong SessionLobbyId;
        internal readonly ulong SessionLocalActorSteamId;
        internal readonly ulong SessionHostSteamId;
        internal readonly ulong SessionEpoch;
        internal readonly int SessionRole;

        internal DropIdentityLifetimeScope(
            object application,
            object save,
            object worldRoot,
            object worldObjects,
            object dropList,
            object dropObjects,
            object session,
            ulong localActorSteamId,
            object sessionTransport = null,
            object onlineManager = null,
            bool onlineEnabled = false,
            ulong sessionLobbyId = 0UL,
            ulong sessionLocalActorSteamId = 0UL,
            ulong sessionHostSteamId = 0UL,
            ulong sessionEpoch = 0UL,
            int sessionRole = 0)
        {
            Application = application;
            Save = save;
            WorldRoot = worldRoot;
            WorldObjects = worldObjects;
            DropList = dropList;
            DropObjects = dropObjects;
            SessionTransport = sessionTransport;
            OnlineManager = onlineManager;
            OnlineEnabled = onlineEnabled;
            Session = session;
            LocalActorSteamId = localActorSteamId;
            SessionLobbyId = sessionLobbyId;
            SessionLocalActorSteamId = sessionLocalActorSteamId;
            SessionHostSteamId = sessionHostSteamId;
            SessionEpoch = sessionEpoch;
            SessionRole = sessionRole;
        }

        internal bool IsUsable => Application != null && Save != null &&
            WorldRoot != null && LocalActorSteamId != 0UL;
        internal bool HasOperationPins => WorldObjects != null || DropList != null ||
            DropObjects != null || SessionTransport != null || OnlineManager != null;

        internal DropIdentityLifetimeScope WithoutOperationPins() =>
            new DropIdentityLifetimeScope(Application, Save, WorldRoot,
                null, null, null, Session, LocalActorSteamId);

        internal bool Matches(DropIdentityLifetimeScope other) => other != null &&
            IsUsable && other.IsUsable &&
            ReferenceEquals(Application, other.Application) &&
            ReferenceEquals(Save, other.Save) &&
            ReferenceEquals(WorldRoot, other.WorldRoot) &&
            ReferenceEquals(Session, other.Session) &&
            LocalActorSteamId == other.LocalActorSteamId;

        internal bool MatchesOperationContext(DropIdentityLifetimeScope other) =>
            Matches(other) &&
            ReferenceEquals(WorldObjects, other.WorldObjects) &&
            ReferenceEquals(DropList, other.DropList) &&
            ReferenceEquals(DropObjects, other.DropObjects) &&
            ReferenceEquals(SessionTransport, other.SessionTransport) &&
            ReferenceEquals(OnlineManager, other.OnlineManager) &&
            OnlineEnabled == other.OnlineEnabled &&
            SessionLobbyId == other.SessionLobbyId &&
            SessionLocalActorSteamId == other.SessionLocalActorSteamId &&
            SessionHostSteamId == other.SessionHostSteamId &&
            SessionEpoch == other.SessionEpoch && SessionRole == other.SessionRole;
    }

    /// <summary>
    /// Retains exact drop registrations and their non-wrapping local serial for
    /// one native world/session. Leases make stale component callbacks inert
    /// after a reset, recreation, or scope replacement.
    /// </summary>
    internal sealed class DropIdentityLifetimeState<TDrop> where TDrop : class
    {
        internal const int MaximumRetiredScopes = 1024;
        private static readonly object Sync = new object();
        private static readonly List<RetiredScope> RetiredScopes = new List<RetiredScope>();
        private static DropIdentityLifetimeState<TDrop> current;

        private sealed class RetiredScope
        {
            private readonly WeakReference application;
            private readonly WeakReference save;
            private readonly WeakReference worldRoot;
            private readonly WeakReference session;
            private readonly bool hasSession;
            private readonly ulong localActorSteamId;

            internal RetiredScope(DropIdentityLifetimeScope scope)
            {
                application = new WeakReference(scope.Application);
                save = new WeakReference(scope.Save);
                worldRoot = new WeakReference(scope.WorldRoot);
                hasSession = scope.Session != null;
                session = hasSession ? new WeakReference(scope.Session) : null;
                localActorSteamId = scope.LocalActorSteamId;
            }

            internal bool IsExpired => application.Target == null || save.Target == null ||
                worldRoot.Target == null || (hasSession && session.Target == null);

            internal bool Matches(DropIdentityLifetimeScope scope) =>
                scope != null && !IsExpired &&
                ReferenceEquals(application.Target, scope.Application) &&
                ReferenceEquals(save.Target, scope.Save) &&
                ReferenceEquals(worldRoot.Target, scope.WorldRoot) &&
                (hasSession
                    ? ReferenceEquals(session.Target, scope.Session)
                    : scope.Session == null) &&
                localActorSteamId == scope.LocalActorSteamId;
        }

        private readonly DropIdentityLifetimeScope scope;
        private object currentOwner;
        private object currentLease;
        private uint nextLocalSerial;

        internal readonly Dictionary<int, string> DropNetIdsByInstance =
            new Dictionary<int, string>();
        internal readonly Dictionary<int, TDrop> DropsByInstance =
            new Dictionary<int, TDrop>();
        // Drop rank ordinal (decision AX): assigned by this host when it binds a drop object
        // for the first time in this lifetime, from its own counter. A client cannot choose it,
        // and no wire frame carries it. It follows the arrival of create frames, not of claims.
        internal readonly Dictionary<int, ulong> RankOrdinalsByInstance =
            new Dictionary<int, ulong>();
        private ulong lastRankOrdinal;
        internal readonly Dictionary<string, TDrop> DropsByNetId =
            new Dictionary<string, TDrop>(StringComparer.Ordinal);
        internal readonly Dictionary<string, object> RegistrationTokens =
            new Dictionary<string, object>(StringComparer.Ordinal);
        internal readonly HashSet<string> SeenNetIds =
            new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> RemovedNetIds =
            new HashSet<string>(StringComparer.Ordinal);

        // Feature-local state whose lifetime is the same authenticated drop
        // session (for example pending claim custody and exact host proofs).
        internal object SessionData;

        private DropIdentityLifetimeState(DropIdentityLifetimeScope scope)
        {
            // Retain only the stable lifetime tuple. Collection references are
            // captured and rechecked around an operation, but must not keep an
            // obsolete collection alive for the whole world/session lifetime.
            this.scope = scope.WithoutOperationPins();
        }

        internal static DropIdentityLifetimeState<TDrop> Acquire(
            DropIdentityLifetimeScope requestedScope)
        {
            if (requestedScope == null || !requestedScope.IsUsable)
                return null;

            lock (Sync)
            {
                for (int i = RetiredScopes.Count - 1; i >= 0; i--)
                    if (RetiredScopes[i].IsExpired)
                        RetiredScopes.RemoveAt(i);

                if (current != null && current.scope.Matches(requestedScope))
                {
                    current.ContinueFromAdmittedSerialUnderLock(requestedScope.Session);
                    return current;
                }

                // A world/session tuple that was replaced earlier in this
                // process is ambiguous if it reappears (A→B→A). Refuse that
                // scope instead of constructing a zero allocator that could
                // accept an old actor:serial identity again.
                for (int i = 0; i < RetiredScopes.Count; i++)
                    if (RetiredScopes[i].Matches(requestedScope))
                        return null;

                // Retired exact tuples are evidence that their serial space
                // already existed. Refuse a new scope when that evidence is
                // full; never evict reachable tuples and silently permit ABA.
                if (current != null && RetiredScopes.Count >= MaximumRetiredScopes)
                    return null;

                if (current != null)
                    RetiredScopes.Add(new RetiredScope(current.scope));
                current = new DropIdentityLifetimeState<TDrop>(requestedScope);
                // A readmission is created after its admission was received, so
                // its serial continues from that admission before any lease exists.
                current.ContinueFromAdmittedSerialUnderLock(requestedScope.Session);
                return current;
            }
        }

        // The highest serial the account reached among every id this ledger has
        // seen, retired, or still binds. A host reads it for an account about to
        // be readmitted: every peer that stayed refuses those ids as known.
        internal uint GetKnownSerialHighWater(ulong accountSteamId)
        {
            lock (Sync)
                return Math.Max(DropSerialRule.HighestSerial(SeenNetIds, accountSteamId),
                    Math.Max(DropSerialRule.HighestSerial(RemovedNetIds, accountSteamId),
                        DropSerialRule.HighestSerial(DropsByNetId.Keys, accountSteamId)));
        }

        // Continues this lifetime's serial from the mark admitted for its exact
        // session and own actor. Raise-only and idempotent, so an older or
        // repeated mark changes nothing; a mark of another account or another
        // session is never read. It runs under the lifetime's lock, before the
        // lease of the acquisition that calls it can allocate.
        internal bool TryContinueFromAdmittedSerial(
            object session,
            object owner,
            object lease)
        {
            lock (Sync)
            {
                return IsCurrentLeaseUnderLock(owner, lease) &&
                    ContinueFromAdmittedSerialUnderLock(session);
            }
        }

        private bool ContinueFromAdmittedSerialUnderLock(object session)
        {
            if (!ReferenceEquals(current, this) || session == null ||
                !ReferenceEquals(scope.Session, session) ||
                !DropSerialAdmission.TryGet(session, scope.LocalActorSteamId,
                    out uint highWaterSerial) ||
                !DropSerialRule.TryRaise(nextLocalSerial, highWaterSerial, out uint raised))
                return false;
            nextLocalSerial = raised;
            return true;
        }

        internal static int RetiredScopeCount
        {
            get { lock (Sync) return RetiredScopes.Count; }
        }

        internal object Attach(object owner)
        {
            if (owner == null)
                return null;

            lock (Sync)
            {
                if (!ReferenceEquals(current, this))
                    return null;
                currentOwner = owner;
                currentLease = new object();
                return currentLease;
            }
        }

        internal bool Release(object owner, object lease)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(current, this) ||
                    !ReferenceEquals(currentOwner, owner) ||
                    !ReferenceEquals(currentLease, lease) || lease == null)
                    return false;
                currentOwner = null;
                currentLease = null;
                return true;
            }
        }

        internal bool IsCurrentLease(object owner, object lease)
        {
            lock (Sync)
            {
                return ReferenceEquals(current, this) && owner != null && lease != null &&
                    ReferenceEquals(currentOwner, owner) &&
                    ReferenceEquals(currentLease, lease);
            }
        }

        internal bool IsCurrentScope(DropIdentityLifetimeScope currentScope)
        {
            return scope.Matches(currentScope);
        }

        internal ulong LocalActorSteamId => scope.LocalActorSteamId;
        internal bool RetainsOperationPins => scope.HasOperationPins;
        internal uint NextLocalSerial
        {
            get { lock (Sync) return nextLocalSerial; }
        }

        internal object GetSessionData()
        {
            lock (Sync)
                return ReferenceEquals(current, this) ? SessionData : null;
        }

        internal bool SetSessionDataIfEmpty(object value)
        {
            if (value == null)
                return false;
            lock (Sync)
            {
                if (!ReferenceEquals(current, this))
                    return false;
                if (SessionData == null)
                    SessionData = value;
                return ReferenceEquals(SessionData, value);
            }
        }

        internal bool TryAllocateNext(
            ulong actorSteamId,
            object owner,
            object lease,
            out string netId)
        {
            lock (Sync)
            {
                return TryAllocateNextUnderLock(actorSteamId, owner, lease,
                    expectedSerial: nextLocalSerial, requireExpectedSerial: false,
                    out netId);
            }
        }

        internal bool TryCommitNext(
            uint expectedSerial,
            ulong actorSteamId,
            object owner,
            object lease,
            out string netId)
        {
            lock (Sync)
            {
                return TryAllocateNextUnderLock(actorSteamId, owner, lease,
                    expectedSerial, requireExpectedSerial: true, out netId);
            }
        }

        private bool TryAllocateNextUnderLock(
            ulong actorSteamId,
            object owner,
            object lease,
            uint expectedSerial,
            bool requireExpectedSerial,
            out string netId)
        {
            netId = string.Empty;
            if (!ReferenceEquals(current, this) || actorSteamId == 0UL ||
                actorSteamId != scope.LocalActorSteamId ||
                !ReferenceEquals(currentOwner, owner) || owner == null ||
                !ReferenceEquals(currentLease, lease) || lease == null ||
                (requireExpectedSerial && nextLocalSerial != expectedSerial) ||
                nextLocalSerial == uint.MaxValue)
                return false;

            uint next = nextLocalSerial + 1U;
            string candidate = actorSteamId.ToString(CultureInfo.InvariantCulture) + ":" +
                next.ToString(CultureInfo.InvariantCulture);
            if (!IsCanonicalNetId(candidate) || SeenNetIds.Contains(candidate) ||
                RemovedNetIds.Contains(candidate) ||
                DropsByNetId.ContainsKey(candidate))
                return false;

            nextLocalSerial = next;
            netId = candidate;
            return true;
        }

        internal bool TryRegisterDrop(
            int instanceId,
            string netId,
            TDrop drop,
            object owner,
            object lease,
            out string previousNetId,
            out object registrationToken)
        {
            previousNetId = string.Empty;
            registrationToken = null;
            if (drop == null || !IsCanonicalNetId(netId))
                return false;

            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease) ||
                    RemovedNetIds.Contains(netId) ||
                    (SeenNetIds.Contains(netId) && !DropsByNetId.ContainsKey(netId)) ||
                    (DropsByNetId.TryGetValue(netId, out TDrop existingById) &&
                     !ReferenceEquals(existingById, drop)))
                    return false;

                bool hasInstance = DropNetIdsByInstance.TryGetValue(
                    instanceId, out string existingInstanceId);
                TDrop existingInstance = null;
                hasInstance = hasInstance &&
                    DropsByInstance.TryGetValue(instanceId, out existingInstance);
                bool sameInstance = hasInstance && ReferenceEquals(existingInstance, drop);

                // Unity instance IDs can be recycled after native destruction.
                // Keep the old logical binding, but never transfer its ID to a
                // different object that happens to get the same integer ID.
                if (hasInstance && !sameInstance)
                {
                    existingInstanceId = null;
                    existingInstance = null;
                }

                if (sameInstance && IsCanonicalNetId(existingInstanceId) &&
                    !string.Equals(existingInstanceId, netId, StringComparison.Ordinal))
                {
                    if (!RemovedNetIds.Contains(existingInstanceId) &&
                        (!DropsByNetId.TryGetValue(existingInstanceId, out TDrop aliasTarget) ||
                         ReferenceEquals(aliasTarget, drop)))
                    {
                        SetBindingUnderLock(existingInstanceId, drop, out _);
                        previousNetId = existingInstanceId;
                    }
                }

                if (!SetBindingUnderLock(netId, drop, out registrationToken))
                    return false;
                if (!sameInstance)
                    RankOrdinalsByInstance[instanceId] = ++lastRankOrdinal;
                DropNetIdsByInstance[instanceId] = netId;
                DropsByInstance[instanceId] = drop;
                ObserveLocalSerialUnderLock(netId);
                return true;
            }
        }

        private bool SetBindingUnderLock(string netId, TDrop drop, out object token)
        {
            token = null;
            if (!IsCanonicalNetId(netId) || drop == null || RemovedNetIds.Contains(netId) ||
                (SeenNetIds.Contains(netId) && !DropsByNetId.ContainsKey(netId)) ||
                (DropsByNetId.TryGetValue(netId, out TDrop currentDrop) &&
                 !ReferenceEquals(currentDrop, drop)))
                return false;

            bool sameTarget = DropsByNetId.TryGetValue(netId, out currentDrop) &&
                ReferenceEquals(currentDrop, drop);
            DropsByNetId[netId] = drop;
            if (!sameTarget || !RegistrationTokens.TryGetValue(netId, out token) || token == null)
            {
                token = new object();
                RegistrationTokens[netId] = token;
            }
            SeenNetIds.Add(netId);
            ObserveLocalSerialUnderLock(netId);
            return true;
        }

        internal bool TrySetBinding(
            string netId,
            TDrop drop,
            object owner,
            object lease,
            out object token)
        {
            token = null;
            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease))
                    return false;
                return SetBindingUnderLock(netId, drop, out token);
            }
        }

        internal bool TryRemoveBinding(
            string netId,
            object owner,
            object lease)
        {
            if (string.IsNullOrEmpty(netId))
                return false;
            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease))
                    return false;
                bool removed = DropsByNetId.Remove(netId);
                RegistrationTokens.Remove(netId);
                return removed;
            }
        }

        // An authenticated floor replay may re-materialize an id only when its exact old native binding was
        // destroyed and the id was not tombstoned. Ordinary world creates never call this path: a live binding,
        // removed id, or replaced instance mapping refuses before it can transfer identity.
        internal bool TryReplaceDestroyedBinding(
            int instanceId,
            string netId,
            TDrop expectedDestroyedDrop,
            TDrop replacementDrop,
            object owner,
            object lease,
            out object registrationToken)
        {
            registrationToken = null;
            if (ReferenceEquals(expectedDestroyedDrop, null) || replacementDrop == null || !IsCanonicalNetId(netId))
                return false;
            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease) || RemovedNetIds.Contains(netId) ||
                    !DropsByNetId.TryGetValue(netId, out TDrop current) ||
                    !ReferenceEquals(current, expectedDestroyedDrop))
                    return false;

                if (DropsByInstance.TryGetValue(instanceId, out TDrop mappedDrop) &&
                    !ReferenceEquals(mappedDrop, expectedDestroyedDrop) &&
                    !ReferenceEquals(mappedDrop, replacementDrop))
                    return false;

                int oldInstanceId = 0;
                bool foundOldInstance = false;
                foreach (KeyValuePair<int, TDrop> pair in DropsByInstance)
                {
                    if (ReferenceEquals(pair.Value, expectedDestroyedDrop))
                    {
                        oldInstanceId = pair.Key;
                        foundOldInstance = true;
                        break;
                    }
                }
                if (foundOldInstance && oldInstanceId != instanceId)
                {
                    if (DropNetIdsByInstance.TryGetValue(oldInstanceId, out string oldId) &&
                        string.Equals(oldId, netId, StringComparison.Ordinal))
                        DropNetIdsByInstance.Remove(oldInstanceId);
                    DropsByInstance.Remove(oldInstanceId);
                    if (RankOrdinalsByInstance.TryGetValue(oldInstanceId, out ulong oldRank))
                    {
                        RankOrdinalsByInstance.Remove(oldInstanceId);
                        RankOrdinalsByInstance[instanceId] = oldRank;
                    }
                }

                DropsByNetId[netId] = replacementDrop;
                registrationToken = new object();
                RegistrationTokens[netId] = registrationToken;
                DropNetIdsByInstance[instanceId] = netId;
                DropsByInstance[instanceId] = replacementDrop;
                if (!RankOrdinalsByInstance.ContainsKey(instanceId))
                    RankOrdinalsByInstance[instanceId] = ++lastRankOrdinal;
                SeenNetIds.Add(netId);
                ObserveLocalSerialUnderLock(netId);
                return true;
            }
        }

        internal bool TryMarkRemoved(
            string netId,
            object owner,
            object lease)
        {
            if (!IsCanonicalNetId(netId))
                return false;
            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease))
                    return false;
                ObserveLocalSerialUnderLock(netId);
                DropsByNetId.TryGetValue(netId, out TDrop removedDrop);
                SeenNetIds.Add(netId);
                DropsByNetId.Remove(netId);
                RegistrationTokens.Remove(netId);
                if (removedDrop != null)
                {
                    var staleInstances = new List<int>();
                    foreach (KeyValuePair<int, string> pair in DropNetIdsByInstance)
                    {
                        if (string.Equals(pair.Value, netId, StringComparison.Ordinal) &&
                            DropsByInstance.TryGetValue(pair.Key, out TDrop instanceDrop) &&
                            ReferenceEquals(instanceDrop, removedDrop))
                            staleInstances.Add(pair.Key);
                    }
                    for (int i = 0; i < staleInstances.Count; i++)
                    {
                        DropNetIdsByInstance.Remove(staleInstances[i]);
                        DropsByInstance.Remove(staleInstances[i]);
                    }
                }
                return RemovedNetIds.Add(netId);
            }
        }

        internal bool TryForgetDropInstance(
            int instanceId,
            TDrop expectedDrop,
            object owner,
            object lease,
            out string netId)
        {
            netId = string.Empty;
            lock (Sync)
            {
                if (!IsCurrentLeaseUnderLock(owner, lease) || expectedDrop == null ||
                    !DropsByInstance.TryGetValue(instanceId, out TDrop currentDrop) ||
                    !ReferenceEquals(currentDrop, expectedDrop) ||
                    !DropNetIdsByInstance.TryGetValue(instanceId, out netId))
                    return false;
                DropsByInstance.Remove(instanceId);
                DropNetIdsByInstance.Remove(instanceId);
                RankOrdinalsByInstance.Remove(instanceId);
                return true;
            }
        }

        internal bool TryGetDropNetId(int instanceId, TDrop expectedDrop, out string netId)
        {
            netId = string.Empty;
            return expectedDrop != null &&
                DropsByInstance.TryGetValue(instanceId, out TDrop currentDrop) &&
                ReferenceEquals(currentDrop, expectedDrop) &&
                DropNetIdsByInstance.TryGetValue(instanceId, out netId) &&
                IsCanonicalNetId(netId) && !RemovedNetIds.Contains(netId);
        }

        // The host's rank ordinal for the bound drop object. False for an unbound or recycled instance.
        internal bool TryGetRankOrdinal(int instanceId, TDrop expectedDrop, out ulong ordinal)
        {
            ordinal = 0UL;
            lock (Sync)
            {
                return expectedDrop != null &&
                    DropsByInstance.TryGetValue(instanceId, out TDrop currentDrop) &&
                    ReferenceEquals(currentDrop, expectedDrop) &&
                    RankOrdinalsByInstance.TryGetValue(instanceId, out ordinal) &&
                    ordinal != 0UL;
            }
        }

        internal bool TryGetBinding(string netId, out TDrop drop, out object token)
        {
            drop = null;
            token = null;
            if (!IsCanonicalNetId(netId) || RemovedNetIds.Contains(netId) ||
                !DropsByNetId.TryGetValue(netId, out drop) || drop == null ||
                !RegistrationTokens.TryGetValue(netId, out token) || token == null)
                return false;
            return true;
        }

        // Floor replay needs the exact old Unity reference after Unity's overloaded == null reports a destroyed
        // native object as null. This deliberately preserves TryGetBinding's live-object-only contract for all other
        // callers and still refuses tombstoned or genuinely-null bindings.
        internal bool TryGetBindingIncludingDestroyed(string netId, out TDrop drop, out object token)
        {
            drop = null;
            token = null;
            if (!IsCanonicalNetId(netId) || RemovedNetIds.Contains(netId) ||
                !DropsByNetId.TryGetValue(netId, out drop) || ReferenceEquals(drop, null) ||
                !RegistrationTokens.TryGetValue(netId, out token) || token == null)
                return false;
            return true;
        }

        internal bool HasSeenNetId(string netId)
        {
            if (!IsCanonicalNetId(netId))
                return false;
            lock (Sync)
                return SeenNetIds.Contains(netId);
        }

        private bool IsCurrentLeaseUnderLock(object owner, object lease) =>
            ReferenceEquals(current, this) && owner != null && lease != null &&
            ReferenceEquals(currentOwner, owner) && ReferenceEquals(currentLease, lease);

        private void ObserveLocalSerialUnderLock(string netId)
        {
            if (!TryParseNetId(netId, out ulong actor, out uint serial) ||
                actor != scope.LocalActorSteamId ||
                !DropSerialRule.TryRaise(nextLocalSerial, serial, out uint raised))
                return;
            nextLocalSerial = raised;
        }

        internal static bool IsCanonicalNetId(string netId) =>
            TryParseNetId(netId, out _, out _);

        private static bool TryParseNetId(string netId, out ulong actor, out uint serial) =>
            DropSerialRule.TryParseNetId(netId, out actor, out serial);
    }
}
