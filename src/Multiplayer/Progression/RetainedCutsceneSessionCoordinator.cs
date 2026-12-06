using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// One live remote cutscene retained for an exact peer admission and active
    /// world. The selected record is only the one physical local presentation;
    /// retaining another record does not grant NPC or campaign mutation authority.
    /// The run number is the sender's number for this one run of the script: a finish
    /// ends the record only when it names the same run.
    /// </summary>
    internal sealed class RetainedCutsceneSessionRecord
    {
        internal RetainedCutsceneSessionRecord(
            PeerSessionKey owner,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            bool ownerIsHost,
            string target,
            object origin,
            string originZone,
            uint runId,
            object payload,
            float startedAt,
            ulong lifetime)
        {
            Owner = owner;
            Actor = actor;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            OwnerIsHost = ownerIsHost;
            Target = target;
            Origin = origin;
            OriginZone = originZone ?? string.Empty;
            RunId = runId;
            Payload = payload;
            StartedAt = startedAt;
            Lifetime = lifetime;
        }

        internal PeerSessionKey Owner { get; }
        internal object Actor { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal bool OwnerIsHost { get; }
        internal string Target { get; }
        internal object Origin { get; }
        internal string OriginZone { get; }
        internal uint RunId { get; }
        internal object Payload { get; }
        internal float StartedAt { get; }
        internal ulong Lifetime { get; }
        internal bool IsReleased { get; set; }
    }

    /// <summary>
    /// The run numbers this machine puts on its own scene starts and finishes (frames 70 and 76).
    /// Each call takes the machine's counter, which the caller owns and never resets, and returns a
    /// number no earlier call returned, never zero, so a late finish of one run of a script names
    /// that run and no later one. Main thread only.
    /// </summary>
    internal static class CutsceneRunNumbers
    {
        internal static uint Next(ref uint last)
        {
            last = last == uint.MaxValue ? 1U : last + 1U;
            return last;
        }
    }

    internal enum RetainedCutsceneReceiveOutcome : byte
    {
        Refused = 0,
        Accepted = 1,
        Duplicate = 2,
        StaleAdmission = 3,
        Capacity = 4
    }

    internal sealed class RetainedCutsceneWorldIdentity
    {
        internal RetainedCutsceneWorldIdentity(
            object worldNamespace,
            ulong worldGeneration)
        {
            Namespace = worldNamespace;
            Generation = worldGeneration;
        }

        internal object Namespace { get; }
        internal ulong Generation { get; }
    }

    internal static class RetainedCutsceneActorAdmission
    {
        /// <summary>
        /// Passive liveness requires the exact context to match a fresh capture
        /// from the current production resolver. A context resuming against a
        /// foreign registry with coincidentally equal numeric generations is
        /// not current production admission.
        /// </summary>
        internal static bool IsCurrent(
            CharacterActorContext actor,
            Func<ulong, CharacterActorContext> resolveCurrentActor)
        {
            if (actor == null || resolveCurrentActor == null ||
                !actor.TryResume(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                handle == null || handle.SteamId != actor.SteamId)
            {
                return false;
            }

            CharacterActorContext current = resolveCurrentActor(actor.SteamId);
            return current != null && actor.IsSameCurrentAdmissionAs(current);
        }
    }

    internal static class RetainedCutsceneEngineProtection
    {
        internal static bool IsNativeEngineProtected(
            bool mirrorsRemoteExecution,
            bool remoteExecutionProtectionActive,
            object exactRemoteSession)
        {
            return mirrorsRemoteExecution &&
                   remoteExecutionProtectionActive &&
                   exactRemoteSession != null;
        }

        internal static bool BlocksAnotherRemotePresentation(
            bool mirrorsRemoteExecution,
            bool remoteExecutionProtectionActive,
            object exactRemoteSession,
            object candidateRemoteSession)
        {
            return IsNativeEngineProtected(
                       mirrorsRemoteExecution,
                       remoteExecutionProtectionActive,
                       exactRemoteSession) &&
                   !ReferenceEquals(exactRemoteSession, candidateRemoteSession);
        }
    }

    /// <summary>
    /// Production owner store and one-owner presentation selector for received
    /// cutscenes. Authentication, catalog policy and target permission are all
    /// inputs to Receive and are checked before any previous owner record is
    /// detached. Actor liveness uses TryResume, never actor-scope entry.
    /// </summary>
    internal sealed class RetainedCutsceneSessionCoordinator
    {
        internal const int MaxRecords = 16;

        private readonly List<RetainedCutsceneSessionRecord> records =
            new List<RetainedCutsceneSessionRecord>();
        private readonly Func<object, PeerSessionKey> getOwner;
        private readonly Func<object, bool> isActorCurrent;
        private readonly Func<object, object, bool> isSameActor;
        private readonly Func<object, ulong, bool> isWorldCurrent;
        private readonly Func<object, object, bool> isSameOrigin;
        private RetainedCutsceneSessionRecord selected;
        private ulong nextLifetime;

        internal RetainedCutsceneSessionCoordinator(
            Func<object, PeerSessionKey> getOwner,
            Func<object, bool> isActorCurrent,
            Func<object, object, bool> isSameActor,
            Func<object, ulong, bool> isWorldCurrent,
            Func<object, object, bool> isSameOrigin)
        {
            this.getOwner = getOwner ?? throw new ArgumentNullException(nameof(getOwner));
            this.isActorCurrent = isActorCurrent ?? throw new ArgumentNullException(nameof(isActorCurrent));
            this.isSameActor = isSameActor ?? throw new ArgumentNullException(nameof(isSameActor));
            this.isWorldCurrent = isWorldCurrent ?? throw new ArgumentNullException(nameof(isWorldCurrent));
            this.isSameOrigin = isSameOrigin ?? throw new ArgumentNullException(nameof(isSameOrigin));
        }

        internal int Count => records.Count;
        internal RetainedCutsceneSessionRecord Selected =>
            IsCurrent(selected) ? selected : null;

        internal IReadOnlyList<RetainedCutsceneSessionRecord> Snapshot() =>
            records.ToArray();

        internal RetainedCutsceneReceiveOutcome Receive(
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            bool catalogAllowed,
            bool hostAllowed,
            bool targetAllowed,
            bool ownerIsHost,
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            object payload,
            float startedAt,
            out RetainedCutsceneSessionRecord record,
            out RetainedCutsceneSessionRecord replaced)
        {
            record = null;
            replaced = null;

            // Complete admission and policy validation precedes lookup or removal.
            if (!catalogAllowed || !hostAllowed || !targetAllowed || actor == null ||
                worldNamespace == null || worldGeneration == 0UL ||
                string.IsNullOrWhiteSpace(target) || target.Length > 256 ||
                runId == 0U ||
                origin == null || payload == null || !IsActorCurrent(actor) ||
                !isWorldCurrent(worldNamespace, worldGeneration))
            {
                return RetainedCutsceneReceiveOutcome.Refused;
            }

            PeerSessionKey owner = getOwner(actor);
            if (!owner.IsValid || owner.SteamId == 0UL ||
                authenticatedSenderSteamId == 0UL ||
                owner.SteamId != authenticatedSenderSteamId)
                return RetainedCutsceneReceiveOutcome.Refused;

            RetainedCutsceneSessionRecord previous = FindRawBySteamId(owner.SteamId);
            if ((previous == null && records.Count >= MaxRecords) ||
                nextLifetime == ulong.MaxValue)
            {
                return RetainedCutsceneReceiveOutcome.Capacity;
            }
            if (previous != null)
            {
                if (IsCurrent(previous) && previous.Owner == owner &&
                    isSameActor(previous.Actor, actor) &&
                    ReferenceEquals(previous.WorldNamespace, worldNamespace) &&
                    previous.WorldGeneration == worldGeneration &&
                    string.Equals(previous.Target, target, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(previous.OriginZone, originZone ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                    isSameOrigin(previous.Origin, origin) &&
                    previous.RunId == runId)
                {
                    // Only the same run is a duplicate. A start of the same script at the same
                    // origin with another run number is the owner's next run: it replaces this one.
                    record = previous;
                    return RetainedCutsceneReceiveOutcome.Duplicate;
                }

                if (previous.Owner != owner &&
                    !owner.IsNewerIncarnationOf(previous.Owner))
                {
                    return RetainedCutsceneReceiveOutcome.StaleAdmission;
                }

                Detach(previous);
                replaced = previous;
            }
            record = new RetainedCutsceneSessionRecord(
                owner,
                actor,
                worldNamespace,
                worldGeneration,
                ownerIsHost,
                target,
                origin,
                originZone,
                runId,
                payload,
                startedAt,
                ++nextLifetime);
            records.Add(record);
            return RetainedCutsceneReceiveOutcome.Accepted;
        }

        internal RetainedCutsceneSessionRecord Find(object actor)
        {
            if (actor == null || !IsActorCurrent(actor))
                return null;

            PeerSessionKey owner = getOwner(actor);
            RetainedCutsceneSessionRecord record = FindBySteamId(owner.SteamId);
            return record != null && record.Owner == owner &&
                   isSameActor(record.Actor, actor) && IsCurrent(record)
                ? record
                : null;
        }

        internal RetainedCutsceneSessionRecord FindBySteamId(ulong steamId)
        {
            if (steamId == 0UL)
                return null;

            for (int i = 0; i < records.Count; i++)
            {
                RetainedCutsceneSessionRecord candidate = records[i];
                if (candidate.Owner.SteamId == steamId && IsCurrent(candidate))
                    return candidate;
            }

            return null;
        }

        private RetainedCutsceneSessionRecord FindRawBySteamId(ulong steamId)
        {
            for (int i = 0; i < records.Count; i++)
            {
                if (records[i].Owner.SteamId == steamId)
                    return records[i];
            }

            return null;
        }

        internal bool IsCurrent(RetainedCutsceneSessionRecord record)
        {
            if (record == null || record.IsReleased ||
                !records.Contains(record) || !IsActorCurrent(record.Actor) ||
                getOwner(record.Actor) != record.Owner ||
                !isWorldCurrent(record.WorldNamespace, record.WorldGeneration))
            {
                return false;
            }

            return true;
        }

        internal bool IsLiveForOwner(ulong steamId) =>
            FindBySteamId(steamId) != null;

        internal bool SelectIfVacant(RetainedCutsceneSessionRecord exactRecord)
        {
            if (selected != null && IsCurrent(selected))
                return ReferenceEquals(selected, exactRecord);
            selected = null;
            if (!IsCurrent(exactRecord))
                return false;
            selected = exactRecord;
            return true;
        }

        internal RetainedCutsceneSessionRecord SelectBestIfVacant(
            bool protectedLocalPresentation = false)
        {
            return SelectBestIfVacant(
                protectedLocalPresentation,
                candidate => true);
        }

        internal RetainedCutsceneSessionRecord SelectBestIfVacant(
            bool protectedLocalPresentation,
            Func<RetainedCutsceneSessionRecord, bool> candidateAllowed)
        {
            if (selected != null && IsCurrent(selected))
                return selected;
            selected = null;
            if (protectedLocalPresentation)
                return null;

            RetainedCutsceneSessionRecord best = null;
            for (int i = records.Count - 1; i >= 0; i--)
            {
                RetainedCutsceneSessionRecord candidate = records[i];
                if (!IsCurrent(candidate) ||
                    (candidateAllowed != null && !candidateAllowed(candidate)))
                    continue;

                if (best == null || RanksBefore(candidate, best))
                    best = candidate;
            }

            selected = best;
            return best;
        }

        internal bool IsSelected(RetainedCutsceneSessionRecord record) =>
            record != null && ReferenceEquals(selected, record) && IsCurrent(record);

        internal bool Release(RetainedCutsceneSessionRecord exactRecord)
        {
            if (exactRecord == null || !records.Contains(exactRecord))
                return false;
            Detach(exactRecord);
            return true;
        }

        /// <summary>
        /// Detaches every held record the predicate picks. The predicate is asked
        /// about every record before anything is detached, so a predicate that
        /// throws releases nothing.
        /// </summary>
        internal int ReleaseWhere(Func<RetainedCutsceneSessionRecord, bool> isVictim)
        {
            IReadOnlyList<RetainedCutsceneSessionRecord> snapshot = Snapshot();
            var victims = new List<RetainedCutsceneSessionRecord>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (isVictim(snapshot[i]))
                    victims.Add(snapshot[i]);
            }

            int released = 0;
            for (int i = 0; i < victims.Count; i++)
            {
                if (!records.Contains(victims[i]))
                    continue;
                Detach(victims[i]);
                released++;
            }

            return released;
        }

        /// <summary>
        /// Claims one exact completion and detaches its holding before callers
        /// invoke game or UI callbacks. A delayed completion cannot release a
        /// same-owner successor with a different target, origin or run number.
        /// </summary>
        internal bool TryBeginCompletion(
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord completed)
        {
            if (!TryFindExactCompletion(
                    authenticatedSenderSteamId,
                    actor,
                    worldNamespace,
                    worldGeneration,
                    target,
                    origin,
                    originZone,
                    runId,
                    out completed))
            {
                return false;
            }

            Detach(completed);
            return true;
        }

        internal bool TryFindExactCompletion(
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord matched)
        {
            matched = null;
            if (authenticatedSenderSteamId == 0UL || actor == null || runId == 0U ||
                !IsActorCurrent(actor) || worldNamespace == null ||
                worldGeneration == 0UL ||
                !isWorldCurrent(worldNamespace, worldGeneration))
            {
                return false;
            }

            PeerSessionKey owner = getOwner(actor);
            if (!owner.IsValid || owner.SteamId != authenticatedSenderSteamId)
                return false;

            RetainedCutsceneSessionRecord record = FindBySteamId(owner.SteamId);
            if (record == null || record.Owner != owner ||
                !isSameActor(record.Actor, actor) ||
                !ReferenceEquals(record.WorldNamespace, worldNamespace) ||
                record.WorldGeneration != worldGeneration ||
                record.RunId != runId ||
                !string.Equals(record.Target, target, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.OriginZone, originZone ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                !isSameOrigin(record.Origin, origin))
            {
                return false;
            }

            matched = record;
            return true;
        }

        internal bool TryBeginCompletionExact(
            RetainedCutsceneSessionRecord expectedRecord,
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord completed)
        {
            if (expectedRecord == null ||
                !TryFindExactCompletion(
                    authenticatedSenderSteamId,
                    actor,
                    worldNamespace,
                    worldGeneration,
                    target,
                    origin,
                    originZone,
                    runId,
                    out RetainedCutsceneSessionRecord matched) ||
                !ReferenceEquals(matched, expectedRecord))
            {
                completed = null;
                return false;
            }

            completed = expectedRecord;
            Detach(expectedRecord);
            return true;
        }

        /// <summary>
        /// Detaches expired, stale-admission and stale-world holdings before
        /// returning their exact identities for caller-owned cleanup.
        /// </summary>
        internal IReadOnlyList<RetainedCutsceneSessionRecord> Expire(
            float now,
            float timeoutSeconds)
        {
            var expired = new List<RetainedCutsceneSessionRecord>();
            for (int i = records.Count - 1; i >= 0; i--)
            {
                RetainedCutsceneSessionRecord record = records[i];
                if (IsCurrent(record) &&
                    now - record.StartedAt < timeoutSeconds)
                {
                    continue;
                }

                Detach(record);
                expired.Add(record);
            }

            return expired.ToArray();
        }

        internal void Reset()
        {
            for (int i = records.Count - 1; i >= 0; i--)
                Detach(records[i]);
            selected = null;
        }

        private bool IsActorCurrent(object actor)
        {
            return actor is CharacterActorContext context &&
                   context.TryResume(out SteamIdCharacterHandle handle, out _) &&
                   handle != null && handle.SteamId == context.SteamId &&
                   isActorCurrent(actor);
        }

        private void Detach(RetainedCutsceneSessionRecord record)
        {
            if (record == null)
                return;
            record.IsReleased = true;
            records.Remove(record);
            if (ReferenceEquals(selected, record))
                selected = null;
        }

        private static bool RanksBefore(
            RetainedCutsceneSessionRecord candidate,
            RetainedCutsceneSessionRecord current)
        {
            if (candidate.OwnerIsHost != current.OwnerIsHost)
                return candidate.OwnerIsHost;
            return candidate.Owner.SteamId < current.Owner.SteamId;
        }
    }

    /// <summary>
    /// Shipped receive/lifecycle boundary for remote cutscene holdings. The
    /// Harmony receiver uses this wrapper directly, while tests link the same
    /// implementation with only world/catalog/game-effect boundaries supplied
    /// by the harness.
    /// </summary>
    internal sealed class RetainedCutsceneSessionRuntime : IPeerSessionRecords
    {
        private readonly RetainedCutsceneSessionCoordinator coordinator;

        internal RetainedCutsceneSessionRuntime(
            Func<object, PeerSessionKey> getOwner,
            Func<object, bool> isActorCurrent,
            Func<object, object, bool> isSameActor,
            Func<object, ulong, bool> isWorldCurrent,
            Func<object, object, bool> isSameOrigin)
        {
            coordinator = new RetainedCutsceneSessionCoordinator(
                getOwner,
                isActorCurrent,
                isSameActor,
                isWorldCurrent,
                isSameOrigin);
        }

        internal int Count => coordinator.Count;
        internal RetainedCutsceneSessionRecord Selected => coordinator.Selected;
        internal IReadOnlyList<RetainedCutsceneSessionRecord> Snapshot() =>
            coordinator.Snapshot();

        internal RetainedCutsceneReceiveOutcome Receive(
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            bool catalogAllowed,
            bool hostAllowed,
            bool targetAllowed,
            bool ownerIsHost,
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            object payload,
            float startedAt,
            out RetainedCutsceneSessionRecord record,
            out RetainedCutsceneSessionRecord replaced) =>
            coordinator.Receive(
                actor,
                worldNamespace,
                worldGeneration,
                catalogAllowed,
                hostAllowed,
                targetAllowed,
                ownerIsHost,
                authenticatedSenderSteamId,
                target,
                origin,
                originZone,
                runId,
                payload,
                startedAt,
                out record,
                out replaced);

        internal bool TrySelectIfVacant(
            bool protectedLocalPresentation,
            out RetainedCutsceneSessionRecord selected)
        {
            return TrySelectIfVacant(
                protectedLocalPresentation,
                null,
                out selected);
        }

        internal bool TrySelectIfVacant(
            bool protectedLocalPresentation,
            Func<RetainedCutsceneSessionRecord, bool> candidateAllowed,
            out RetainedCutsceneSessionRecord selected)
        {
            selected = coordinator.SelectBestIfVacant(
                protectedLocalPresentation,
                candidateAllowed);
            return selected != null;
        }

        internal bool IsCurrent(RetainedCutsceneSessionRecord record) =>
            coordinator.IsCurrent(record);

        internal bool IsSelected(RetainedCutsceneSessionRecord record) =>
            coordinator.IsSelected(record);

        internal RetainedCutsceneSessionRecord FindBySteamId(ulong steamId) =>
            coordinator.FindBySteamId(steamId);

        internal bool IsLiveForOwner(ulong steamId) =>
            coordinator.IsLiveForOwner(steamId);

        internal bool Release(RetainedCutsceneSessionRecord exactRecord) =>
            coordinator.Release(exactRecord);

        internal bool TryBeginCompletion(
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord completed) =>
            coordinator.TryBeginCompletion(
                authenticatedSenderSteamId,
                actor,
                worldNamespace,
                worldGeneration,
                target,
                origin,
                originZone,
                runId,
                out completed);

        internal bool TryFindExactCompletion(
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord matched) =>
            coordinator.TryFindExactCompletion(
                authenticatedSenderSteamId,
                actor,
                worldNamespace,
                worldGeneration,
                target,
                origin,
                originZone,
                runId,
                out matched);

        internal bool TryBeginCompletionExact(
            RetainedCutsceneSessionRecord expectedRecord,
            ulong authenticatedSenderSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string target,
            object origin,
            string originZone,
            uint runId,
            out RetainedCutsceneSessionRecord completed) =>
            coordinator.TryBeginCompletionExact(
                expectedRecord,
                authenticatedSenderSteamId,
                actor,
                worldNamespace,
                worldGeneration,
                target,
                origin,
                originZone,
                runId,
                out completed);

        internal IReadOnlyList<RetainedCutsceneSessionRecord> Expire(
            float now,
            float timeoutSeconds) =>
            coordinator.Expire(now, timeoutSeconds);

        internal IReadOnlyList<RetainedCutsceneSessionRecord> ExpireAndCleanup(
            float now,
            float timeoutSeconds,
            Action<RetainedCutsceneSessionRecord> cleanupExact)
        {
            IReadOnlyList<RetainedCutsceneSessionRecord> expired =
                coordinator.Expire(now, timeoutSeconds);
            if (cleanupExact != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    try
                    {
                        cleanupExact(expired[i]);
                    }
                    catch
                    {
                        // Every detached holding owns independent exact
                        // presentation resources. One broken cleanup callback
                        // must not strand the remaining expired owners.
                    }
                }
            }

            return expired;
        }

        internal void Reset() => coordinator.Reset();

        /// <summary>
        /// Hub release for one peer: every holding whose owner has this Steam ID,
        /// in any admission. Every departure reaches it, after the keyed half
        /// (<c>ReleaseDeparture</c>, which reaches this store by <c>ReleaseStale</c>),
        /// and only while the peer holds no admission, so no newer admission can be
        /// hit.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;
            return coordinator.ReleaseWhere(record => record.Owner.SteamId == steamId);
        }

        /// <summary>Hub release for the epoch change and lobby exit: every holding.</summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return coordinator.ReleaseWhere(record => true);
        }

        /// <summary>
        /// Release every holding whose owner the caller no longer recognises as
        /// a current admission.
        /// </summary>
        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return coordinator.ReleaseWhere(record => !isCurrent(record.Owner));
        }
    }

    /// <summary>
    /// Network receive/completion wrapper used by the shipped Harmony event
    /// path. It resolves an actor and active world from the authenticated sender,
    /// validates target shape and catalog host policy, then delegates exact
    /// admission/lifecycle mutation to the runtime.
    /// </summary>
    internal sealed class RetainedCutsceneSessionReceiver
    {
        private readonly RetainedCutsceneSessionRuntime runtime;
        private readonly Func<ulong, object> resolveActor;
        private readonly Func<RetainedCutsceneWorldIdentity> captureWorld;
        private readonly Func<string, object, string, bool> targetAllowed;
        private readonly Func<string, bool> requiresLobbyHost;
        // Decision 93 and note CK: an open-route guest scene is observed here, by the location rule in targetAllowed.
        private readonly Func<string, bool> isOpenStartScene;

        // Decisions 89-92: a guest runner of a lobby-host scene is admitted only while the host has approved it.
        private readonly Func<ulong, string, bool> isApprovedSceneRunner;
        private readonly Func<ulong, bool> isLobbyHost;
        private readonly Func<ulong, string, object, string, uint, object, bool>
            isPreviouslyCompleted;
        // Decisions 93 and CI: told about each guest's lobby-host announce (admitted or not). It only observes.
        private readonly Action<ulong, string, bool> observeGuestLobbyHostAnnounce;

        internal RetainedCutsceneSessionReceiver(
            RetainedCutsceneSessionRuntime runtime,
            Func<ulong, object> resolveActor,
            Func<RetainedCutsceneWorldIdentity> captureWorld,
            Func<string, object, string, bool> targetAllowed,
            Func<string, bool> requiresLobbyHost,
            Func<ulong, bool> isLobbyHost,
            Func<ulong, string, object, string, uint, object, bool> isPreviouslyCompleted = null,
            Func<ulong, string, bool> isApprovedSceneRunner = null,
            Action<ulong, string, bool> observeGuestLobbyHostAnnounce = null,
            Func<string, bool> isOpenStartScene = null)
        {
            this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            this.observeGuestLobbyHostAnnounce = observeGuestLobbyHostAnnounce;
            this.resolveActor = resolveActor ?? throw new ArgumentNullException(nameof(resolveActor));
            this.captureWorld = captureWorld ?? throw new ArgumentNullException(nameof(captureWorld));
            this.targetAllowed = targetAllowed ?? throw new ArgumentNullException(nameof(targetAllowed));
            this.requiresLobbyHost = requiresLobbyHost ?? throw new ArgumentNullException(nameof(requiresLobbyHost));
            this.isLobbyHost = isLobbyHost ?? throw new ArgumentNullException(nameof(isLobbyHost));
            this.isPreviouslyCompleted = isPreviouslyCompleted;
            this.isApprovedSceneRunner = isApprovedSceneRunner ?? ((runner, scene) => false);
            this.isOpenStartScene = isOpenStartScene ?? (scene => false);
        }

        internal RetainedCutsceneSessionRuntime Runtime => runtime;

        internal RetainedCutsceneReceiveOutcome Receive(
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            object payload,
            float startedAt,
            out object actor,
            out RetainedCutsceneSessionRecord record,
            out RetainedCutsceneSessionRecord replaced)
        {
            actor = null;
            record = null;
            replaced = null;
            if (authenticatedSenderSteamId == 0UL || payload == null || runId == 0U ||
                !targetAllowed(target, origin, originZone))
            {
                return RetainedCutsceneReceiveOutcome.Refused;
            }

            bool hostRequired = requiresLobbyHost(target);
            bool senderIsHost = isLobbyHost(authenticatedSenderSteamId);
            // Decisions 89-92: a member runner of an approved lobby-host scene is admitted; no other member is.
            bool approvedGuest = hostRequired && !senderIsHost &&
                isApprovedSceneRunner(authenticatedSenderSteamId, target);
            bool openObservation = hostRequired && !senderIsHost && !approvedGuest &&
                isOpenStartScene(target);
            if (hostRequired && !senderIsHost)
                observeGuestLobbyHostAnnounce?.Invoke(
                    authenticatedSenderSteamId, target, approvedGuest || openObservation);
            if (hostRequired && !senderIsHost && !approvedGuest && !openObservation)
                return RetainedCutsceneReceiveOutcome.Refused;

            actor = resolveActor(authenticatedSenderSteamId);
            RetainedCutsceneWorldIdentity world = captureWorld();
            if (actor == null || world?.Namespace == null ||
                world.Generation == 0UL)
            {
                actor = null;
                return RetainedCutsceneReceiveOutcome.Refused;
            }

            if (isPreviouslyCompleted != null &&
                isPreviouslyCompleted(
                    authenticatedSenderSteamId,
                    target,
                    origin,
                    originZone,
                    runId,
                    actor))
            {
                actor = null;
                return RetainedCutsceneReceiveOutcome.Refused;
            }

            RetainedCutsceneReceiveOutcome outcome = runtime.Receive(
                actor,
                world.Namespace,
                world.Generation,
                catalogAllowed: true,
                hostAllowed: !hostRequired || senderIsHost || approvedGuest || openObservation,
                targetAllowed: true,
                ownerIsHost: senderIsHost,
                authenticatedSenderSteamId,
                target,
                origin,
                originZone,
                runId,
                payload,
                startedAt,
                out record,
                out replaced);
            if (outcome != RetainedCutsceneReceiveOutcome.Accepted &&
                outcome != RetainedCutsceneReceiveOutcome.Duplicate)
            {
                actor = null;
            }

            return outcome;
        }

        internal bool TryBeginCompletion(
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            out object actor,
            out RetainedCutsceneSessionRecord completed)
        {
            actor = null;
            completed = null;
            if (authenticatedSenderSteamId == 0UL || runId == 0U ||
                !targetAllowed(target, origin, originZone))
            {
                return false;
            }

            bool hostRequired = requiresLobbyHost(target);
            bool senderIsHost = isLobbyHost(authenticatedSenderSteamId);
            // Decisions 89-92: a member runner of an approved lobby-host scene is admitted; no other member is.
            bool approvedGuest = hostRequired && !senderIsHost &&
                isApprovedSceneRunner(authenticatedSenderSteamId, target);
            bool openObservation = hostRequired && !senderIsHost && !approvedGuest &&
                isOpenStartScene(target);
            if (hostRequired && !senderIsHost && !approvedGuest && !openObservation)
                return false;

            actor = resolveActor(authenticatedSenderSteamId);
            RetainedCutsceneWorldIdentity world = captureWorld();
            if (actor == null || world?.Namespace == null ||
                world.Generation == 0UL ||
                !runtime.TryBeginCompletion(
                    authenticatedSenderSteamId,
                    actor,
                    world.Namespace,
                    world.Generation,
                    target,
                    origin,
                    originZone,
                    runId,
                    out completed))
            {
                actor = null;
                return false;
            }

            return true;
        }

        internal bool TryBeginCompletionExact(
            RetainedCutsceneSessionRecord expectedRecord,
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            out object actor,
            out RetainedCutsceneSessionRecord completed)
        {
            actor = null;
            completed = null;
            if (expectedRecord == null ||
                authenticatedSenderSteamId == 0UL || runId == 0U ||
                !targetAllowed(target, origin, originZone))
            {
                return false;
            }

            bool hostRequired = requiresLobbyHost(target);
            bool senderIsHost = isLobbyHost(authenticatedSenderSteamId);
            // Decisions 89-92: a member runner of an approved lobby-host scene is admitted; no other member is.
            bool approvedGuest = hostRequired && !senderIsHost &&
                isApprovedSceneRunner(authenticatedSenderSteamId, target);
            bool openObservation = hostRequired && !senderIsHost && !approvedGuest &&
                isOpenStartScene(target);
            if (hostRequired && !senderIsHost && !approvedGuest && !openObservation)
                return false;

            actor = resolveActor(authenticatedSenderSteamId);
            RetainedCutsceneWorldIdentity world = captureWorld();
            if (actor == null || world?.Namespace == null ||
                world.Generation == 0UL ||
                !runtime.TryBeginCompletionExact(
                    expectedRecord,
                    authenticatedSenderSteamId,
                    actor,
                    world.Namespace,
                    world.Generation,
                    target,
                    origin,
                    originZone,
                    runId,
                    out completed))
            {
                actor = null;
                return false;
            }

            return true;
        }

        internal bool TryCaptureCompletion(
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            out object actor,
            out RetainedCutsceneSessionRecord matched)
        {
            actor = null;
            matched = null;
            if (authenticatedSenderSteamId == 0UL || runId == 0U ||
                !targetAllowed(target, origin, originZone))
            {
                return false;
            }

            bool hostRequired = requiresLobbyHost(target);
            bool senderIsHost = isLobbyHost(authenticatedSenderSteamId);
            // Decisions 89-92: a member runner of an approved lobby-host scene is admitted; no other member is.
            bool approvedGuest = hostRequired && !senderIsHost &&
                isApprovedSceneRunner(authenticatedSenderSteamId, target);
            bool openObservation = hostRequired && !senderIsHost && !approvedGuest &&
                isOpenStartScene(target);
            if (hostRequired && !senderIsHost && !approvedGuest && !openObservation)
                return false;

            actor = resolveActor(authenticatedSenderSteamId);
            RetainedCutsceneWorldIdentity world = captureWorld();
            if (actor == null || world?.Namespace == null ||
                world.Generation == 0UL ||
                !runtime.TryFindExactCompletion(
                    authenticatedSenderSteamId,
                    actor,
                    world.Namespace,
                    world.Generation,
                    target,
                    origin,
                    originZone,
                    runId,
                    out matched))
            {
                actor = null;
                return false;
            }

            return true;
        }

        internal bool TrySelectIfVacant(
            bool protectedLocalPresentation,
            out RetainedCutsceneSessionRecord selected) =>
            runtime.TrySelectIfVacant(
                protectedLocalPresentation,
                out selected);

        internal bool TrySelectIfVacant(
            bool protectedLocalPresentation,
            Func<RetainedCutsceneSessionRecord, bool> candidateAllowed,
            out RetainedCutsceneSessionRecord selected) =>
            runtime.TrySelectIfVacant(
                protectedLocalPresentation,
                candidateAllowed,
                out selected);

        internal IReadOnlyList<RetainedCutsceneSessionRecord> Expire(
            float now,
            float timeoutSeconds) => runtime.Expire(now, timeoutSeconds);

        internal IReadOnlyList<RetainedCutsceneSessionRecord> ExpireAndCleanup(
            float now,
            float timeoutSeconds,
            Action<RetainedCutsceneSessionRecord> cleanupExact) =>
            runtime.ExpireAndCleanup(now, timeoutSeconds, cleanupExact);

        internal bool IsCurrent(RetainedCutsceneSessionRecord record) =>
            runtime.IsCurrent(record);

        internal bool IsSelected(RetainedCutsceneSessionRecord record) =>
            runtime.IsSelected(record);

        internal bool Release(RetainedCutsceneSessionRecord exactRecord) =>
            runtime.Release(exactRecord);

        internal void Reset() => runtime.Reset();
    }

    internal sealed class RetainedCutsceneCompletionTicket
    {
        internal RetainedCutsceneCompletionTicket(
            RetainedCutsceneSessionRecord exactRecord,
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            object actor,
            float receivedAt)
        {
            ExactRecord = exactRecord;
            AuthenticatedSenderSteamId = authenticatedSenderSteamId;
            Target = target;
            Origin = origin;
            OriginZone = originZone ?? string.Empty;
            RunId = runId;
            Actor = actor;
            ReceivedAt = receivedAt;
        }

        internal RetainedCutsceneSessionRecord ExactRecord { get; }
        internal ulong AuthenticatedSenderSteamId { get; }
        internal string Target { get; }
        internal object Origin { get; }
        internal string OriginZone { get; }
        internal uint RunId { get; }
        internal object Actor { get; }
        internal float ReceivedAt { get; }
    }

    /// <summary>
    /// Bounded queue for a completion deferred by a conflicting synchronous
    /// actor scope. A ticket is tied to the exact admitted holding, so replacing
    /// that owner can never transfer an old completion to its successor.
    /// </summary>
    internal sealed class RetainedCutsceneCompletionQueue
    {
        internal const int MaxTickets = 32;
        private readonly List<RetainedCutsceneCompletionTicket> tickets =
            new List<RetainedCutsceneCompletionTicket>();

        internal int Count => tickets.Count;

        internal bool TryEnqueue(
            RetainedCutsceneSessionRecord exactRecord,
            ulong authenticatedSenderSteamId,
            string target,
            object origin,
            string originZone,
            uint runId,
            object actor,
            float receivedAt)
        {
            if (exactRecord == null || exactRecord.IsReleased || actor == null ||
                authenticatedSenderSteamId == 0UL || runId == 0U ||
                exactRecord.RunId != runId ||
                exactRecord.Owner.SteamId != authenticatedSenderSteamId ||
                string.IsNullOrWhiteSpace(target) || origin == null)
            {
                return false;
            }

            for (int i = 0; i < tickets.Count; i++)
            {
                if (ReferenceEquals(tickets[i].ExactRecord, exactRecord))
                    return true;
            }

            if (tickets.Count >= MaxTickets)
                return false;

            tickets.Add(new RetainedCutsceneCompletionTicket(
                exactRecord,
                authenticatedSenderSteamId,
                target,
                origin,
                originZone,
                runId,
                actor,
                receivedAt));
            return true;
        }

        internal bool TryPeek(out RetainedCutsceneCompletionTicket ticket)
        {
            ticket = tickets.Count == 0 ? null : tickets[0];
            return ticket != null;
        }

        internal bool Remove(RetainedCutsceneCompletionTicket exactTicket)
        {
            if (exactTicket == null)
                return false;
            int index = tickets.IndexOf(exactTicket);
            if (index < 0)
                return false;
            tickets.RemoveAt(index);
            return true;
        }

        internal void Prune(
            float now,
            float timeoutSeconds,
            Func<RetainedCutsceneSessionRecord, bool> isCurrent)
        {
            for (int i = tickets.Count - 1; i >= 0; i--)
            {
                RetainedCutsceneCompletionTicket ticket = tickets[i];
                if (now - ticket.ReceivedAt >= timeoutSeconds ||
                    isCurrent == null || !isCurrent(ticket.ExactRecord))
                {
                    tickets.RemoveAt(i);
                }
            }
        }

        internal void Clear() => tickets.Clear();
    }

    /// <summary>
    /// Exact originating retained dialogue lifetime captured at mirrored FlowScript
    /// start. Completion consumes this token once; it never looks up a successor.
    /// </summary>
    internal sealed class MirroredCutsceneDialogueLifetime
    {
        private readonly object originatingRecord;
        private bool completionNotified;

        internal MirroredCutsceneDialogueLifetime(object originatingRecord)
        {
            this.originatingRecord = originatingRecord;
        }

        internal object OriginatingRecord => originatingRecord;
        internal bool CompletionNotified => completionNotified;

        internal bool NotifyCompletion(Action<object> releaseExactRecord)
        {
            if (completionNotified || originatingRecord == null ||
                releaseExactRecord == null)
            {
                return false;
            }

            completionNotified = true;
            releaseExactRecord(originatingRecord);
            return true;
        }
    }

    /// <summary>
    /// One completed deferred remote cutscene, kept for the owner that performed it.
    /// The owner is the exact admission the record was made under, so a rejoiner
    /// with a new admission never matches the old record. The run number keeps the
    /// owner's next run of the same script at the same origin from reading as done.
    /// </summary>
    internal sealed class RetainedCutsceneCompletionRecord
    {
        internal RetainedCutsceneCompletionRecord(
            PeerSessionKey owner,
            ulong ownerSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            float completedAt)
        {
            Owner = owner;
            OwnerSteamId = ownerSteamId;
            Actor = actor;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            ScriptName = scriptName;
            OriginWorldPos = originWorldPos;
            OriginZoneId = originZoneId ?? string.Empty;
            RunId = runId;
            CompletedAt = completedAt;
        }

        internal PeerSessionKey Owner { get; }
        internal ulong OwnerSteamId { get; }
        internal object Actor { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal string ScriptName { get; }
        internal Vector3 OriginWorldPos { get; }
        internal string OriginZoneId { get; }
        internal uint RunId { get; }
        internal float CompletedAt { get; private set; }

        internal void Touch(float completedAt)
        {
            CompletedAt = completedAt;
        }
    }

    /// <summary>
    /// Completed deferred remote cutscenes, one record per owner admission and
    /// cutscene. It replaces the single shared list the cutscene partial kept.
    /// Records expire by age, by world and by admission, and the oldest record
    /// goes first when the bound is reached. The shared hub releases a departed
    /// owner's records (ReleaseStale or ReleasePeer), every record on the epoch
    /// change (ReleaseAll), and the world root on a scene load.
    /// </summary>
    internal sealed class RetainedCutsceneCompletionMemory : IPeerSessionRecords
    {
        private readonly List<RetainedCutsceneCompletionRecord> records =
            new List<RetainedCutsceneCompletionRecord>();
        private readonly float ttlSeconds;
        private readonly int maxRecords;
        private readonly Func<RetainedCutsceneWorldIdentity> captureWorld;
        private readonly Func<object, bool> actorCurrent;
        private readonly Func<object, object, bool> sameAdmission;
        private readonly Func<object, PeerSessionKey> ownerOf;

        internal RetainedCutsceneCompletionMemory(
            float ttlSeconds,
            int maxRecords,
            Func<RetainedCutsceneWorldIdentity> captureWorld,
            Func<object, bool> actorCurrent,
            Func<object, object, bool> sameAdmission,
            Func<object, PeerSessionKey> ownerOf)
        {
            if (ttlSeconds <= 0f)
                throw new ArgumentOutOfRangeException(nameof(ttlSeconds));
            if (maxRecords <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxRecords));
            this.ttlSeconds = ttlSeconds;
            this.maxRecords = maxRecords;
            this.captureWorld = captureWorld ?? throw new ArgumentNullException(nameof(captureWorld));
            this.actorCurrent = actorCurrent ?? throw new ArgumentNullException(nameof(actorCurrent));
            this.sameAdmission = sameAdmission ?? throw new ArgumentNullException(nameof(sameAdmission));
            this.ownerOf = ownerOf ?? throw new ArgumentNullException(nameof(ownerOf));
        }

        internal int Count => records.Count;

        /// <summary>
        /// Records one completed cutscene run for an owner. The caller has already
        /// checked that the actor belongs to the sender and that the world is current.
        /// </summary>
        internal void Remember(
            ulong ownerSteamId,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            float now)
        {
            PruneWithWorld(now, captureWorld());

            for (int i = 0; i < records.Count; i++)
            {
                RetainedCutsceneCompletionRecord completed = records[i];
                if (completed.OwnerSteamId == ownerSteamId &&
                    completed.Actor != null &&
                    sameAdmission(completed.Actor, actor) &&
                    ReferenceEquals(completed.WorldNamespace, worldNamespace) &&
                    completed.WorldGeneration == worldGeneration &&
                    completed.RunId == runId &&
                    IsSameCutscene(completed.ScriptName, completed.OriginWorldPos, completed.OriginZoneId, scriptName, originWorldPos, originZoneId))
                {
                    completed.Touch(now);
                    return;
                }
            }

            records.Add(new RetainedCutsceneCompletionRecord(
                ownerOf(actor),
                ownerSteamId,
                actor,
                worldNamespace,
                worldGeneration,
                scriptName,
                originWorldPos,
                originZoneId,
                runId,
                now));

            while (records.Count > maxRecords)
            {
                int oldestIndex = 0;
                for (int i = 1; i < records.Count; i++)
                {
                    if (records[i].CompletedAt < records[oldestIndex].CompletedAt)
                        oldestIndex = i;
                }
                records.RemoveAt(oldestIndex);
            }
        }

        /// <summary>
        /// Whether this owner's exact admission completed this cutscene at this origin
        /// in the current world. A non-zero run number matches only a record of that
        /// run; zero asks about any run (the walk frames carry no script name and no
        /// run number). No current world means no completed record.
        /// </summary>
        internal bool WasCompleted(
            ulong ownerSteamId,
            object actor,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            float now)
        {
            RetainedCutsceneWorldIdentity world = captureWorld();
            if (world == null)
                return false;

            PruneWithWorld(now, world);
            for (int i = 0; i < records.Count; i++)
            {
                RetainedCutsceneCompletionRecord completed = records[i];
                if (completed.OwnerSteamId == ownerSteamId &&
                    completed.Actor != null &&
                    sameAdmission(completed.Actor, actor) &&
                    ReferenceEquals(completed.WorldNamespace, world.Namespace) &&
                    completed.WorldGeneration == world.Generation &&
                    (runId == 0U || completed.RunId == runId) &&
                    IsSameCutscene(completed.ScriptName, completed.OriginWorldPos, completed.OriginZoneId, scriptName, originWorldPos, originZoneId))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Drops every record that has expired or no longer matches the current world and admission.</summary>
        internal void Prune(float now)
        {
            PruneWithWorld(now, captureWorld());
        }

        /// <summary>Hub release for one peer, in any admission.</summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;
            return RemoveWhere(record => record.OwnerSteamId == steamId);
        }

        /// <summary>Hub release for the epoch change and lobby exit: every record.</summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return RemoveWhere(record => true);
        }

        /// <summary>
        /// Hub release for every record whose owner the caller no longer recognises as
        /// a current admission. An owner without a valid key is released too (fail closed).
        /// </summary>
        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return RemoveWhere(record => !record.Owner.IsValid || !isCurrent(record.Owner));
        }

        /// <summary>Session end: every record goes.</summary>
        internal void Reset()
        {
            records.Clear();
        }

        private void PruneWithWorld(float now, RetainedCutsceneWorldIdentity world)
        {
            for (int i = records.Count - 1; i >= 0; i--)
            {
                RetainedCutsceneCompletionRecord completed = records[i];
                if (now - completed.CompletedAt > ttlSeconds ||
                    world == null ||
                    !ReferenceEquals(completed.WorldNamespace, world.Namespace) ||
                    completed.WorldGeneration != world.Generation ||
                    completed.Actor == null ||
                    !actorCurrent(completed.Actor))
                {
                    records.RemoveAt(i);
                }
            }
        }

        private int RemoveWhere(Func<RetainedCutsceneCompletionRecord, bool> isVictim)
        {
            int removed = 0;
            for (int i = records.Count - 1; i >= 0; i--)
            {
                if (!isVictim(records[i]))
                    continue;
                records.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        private static bool IsSameCutscene(
            string knownScriptName,
            Vector3 knownOriginWorldPos,
            string knownOriginZoneId,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId)
        {
            bool hasScriptName = !string.IsNullOrEmpty(scriptName);
            if (hasScriptName &&
                !string.IsNullOrEmpty(knownScriptName) &&
                !string.Equals(knownScriptName, scriptName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool hasKnownZone = !string.IsNullOrEmpty(knownOriginZoneId);
            bool hasZone = !string.IsNullOrEmpty(originZoneId);
            if (hasKnownZone && hasZone &&
                !string.Equals(knownOriginZoneId, originZoneId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool hasKnownOrigin = knownOriginWorldPos != Vector3.zero;
            bool hasOrigin = originWorldPos != Vector3.zero;
            if (hasKnownOrigin && hasOrigin)
            {
                return PlanarDistance(knownOriginWorldPos, originWorldPos) <= CutsceneOriginMatchTolerance;
            }

            return hasScriptName;
        }

        // Same arithmetic as UnityEngine.Vector2.Distance on the x and y components.
        private static float PlanarDistance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            return (float)Math.Sqrt(dx * dx + dy * dy);
        }

        // Matches CUTSCENE_ORIGIN_MATCH_TOLERANCE in the cutscene partial.
        private const float CutsceneOriginMatchTolerance = 24f;
    }
}
