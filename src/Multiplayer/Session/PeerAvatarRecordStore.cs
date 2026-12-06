using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Production ownership adapter for peer avatars and their presentation
    /// artifacts. It combines the shared selected-record table with the
    /// authenticated actor continuation and the owning feature's current
    /// admission/world boundary.
    /// </summary>
    /// <remarks>
    /// <paramref name="isCurrentBoundary"/> must validate the exact handle
    /// supplied by this adapter against the current resolver, lobby, transport,
    /// world and save identities. This class resumes the actor without entering
    /// an ambient actor scope: passive reads of another peer's presentation
    /// must work while a different actor scope is active.
    /// </remarks>
    public sealed class PeerAvatarRecordStore<TRecord>
        where TRecord : class
    {
        private readonly PeerSessionRecordSelection<TRecord> selection;
        private readonly Func<TRecord, CharacterActorContext> getActor;
        private readonly Func<TRecord, SteamIdCharacterHandle, bool>
            isCurrentBoundary;

        public PeerAvatarRecordStore(
            int maxRecords,
            Func<TRecord, PeerSessionKey> getKey,
            Func<TRecord, CharacterActorContext> getActor,
            Func<TRecord, SteamIdCharacterHandle, bool> isCurrentBoundary,
            Action<PeerSessionKey, TRecord, PeerRecordReleaseReason> onRelease)
        {
            if (getKey == null)
                throw new ArgumentNullException(nameof(getKey));
            this.getActor = getActor ??
                throw new ArgumentNullException(nameof(getActor));
            this.isCurrentBoundary = isCurrentBoundary ??
                throw new ArgumentNullException(nameof(isCurrentBoundary));

            selection = new PeerSessionRecordSelection<TRecord>(
                maxRecords,
                getKey,
                IsActorAndBoundaryCurrent,
                onRelease);
            this.getKey = getKey;
        }

        private readonly Func<TRecord, PeerSessionKey> getKey;

        public int Count => selection.Count;
        public PeerSessionKey SelectedKey => selection.SelectedKey;

        public void ClearSelection() => selection.ClearSelection();

        public bool TryAdd(TRecord record, out PeerRecordAddResult result) =>
            selection.TryAdd(record, out result);

        public bool TryGet(PeerSessionKey key, out TRecord record) =>
            selection.TryGet(key, out record);

        /// <summary>Fetch the exact selected holding without admitting it.</summary>
        public bool TryGetHeld(PeerSessionKey key, out TRecord record) =>
            selection.TryGetHeld(key, out record);

        public bool TryGetBySteamId(
            ulong steamId,
            out PeerSessionKey key,
            out TRecord record) =>
            selection.TryGetBySteamId(steamId, out key, out record);

        public bool IsCurrent(PeerSessionKey key, TRecord record) =>
            selection.IsCurrent(key, record);

        public bool IsHeld(PeerSessionKey key, TRecord record) =>
            selection.IsHeld(key, record);

        public bool Select(PeerSessionKey key) => selection.Select(key);

        public bool SelectBySteamId(ulong steamId) =>
            selection.SelectBySteamId(steamId);

        public bool SelectFirstCurrent(ulong exceptSteamId = 0UL) =>
            selection.SelectFirstCurrent(exceptSteamId);

        public bool Release(PeerSessionKey key, PeerRecordReleaseReason reason) =>
            selection.Release(key, reason);

        public bool Release(
            PeerSessionKey key,
            TRecord expectedRecord,
            PeerRecordReleaseReason reason) =>
            selection.Release(key, expectedRecord, reason);

        public int ReleaseStale(
            Func<PeerSessionKey, TRecord, bool> isCurrent,
            PeerRecordReleaseReason reason) =>
            selection.ReleaseStale(isCurrent, reason);

        public IReadOnlyList<PeerSessionRecordEntry<TRecord>> SnapshotOrdered() =>
            selection.SnapshotOrdered();

        public IReadOnlyList<PeerSessionRecordEntry<TRecord>>
            SnapshotCurrentOrdered() => selection.SnapshotCurrentOrdered();

        public int ReleaseAll(PeerRecordReleaseReason reason) =>
            selection.ReleaseAll(reason);

        /// <summary>
        /// Run one callback for the exact current avatar record. If admission,
        /// world identity, the selected table holding, or callback completion
        /// fails, clean only the same object this call captured. Exceptions
        /// retain their original stack after exact cleanup.
        /// </summary>
        public bool RunOwnedCallback(
            PeerSessionKey key,
            TRecord record,
            PeerRecordReleaseReason failureReason,
            Func<TRecord, bool> callback)
        {
            PeerRecordReleaseReasons.Require(
                failureReason,
                nameof(failureReason));
            if (callback == null)
                throw new ArgumentNullException(nameof(callback));

            if (!IsCurrent(key, record))
            {
                ReleaseIfExact(key, record, failureReason);
                return false;
            }

            bool completed;
            try
            {
                completed = callback(record);
            }
            catch
            {
                ReleaseIfExact(key, record, failureReason);
                throw;
            }

            if (completed && IsCurrent(key, record))
                return true;

            ReleaseIfExact(key, record, failureReason);
            return false;
        }

        /// <summary>
        /// Produce one new native artifact while an exact record is current.
        /// Native constructors can re-enter peer teardown before returning; in
        /// that case the record release callback ran before the artifact was
        /// attached to the record, so this method disposes only the returned
        /// orphan and never touches a successor holding the same key.
        /// </summary>
        public bool RunOwnedProducer<TArtifact>(
            PeerSessionKey key,
            TRecord record,
            PeerRecordReleaseReason failureReason,
            Func<TArtifact> producer,
            Action<TArtifact> disposeOrphan,
            out TArtifact artifact)
        {
            PeerRecordReleaseReasons.Require(
                failureReason,
                nameof(failureReason));
            if (producer == null)
                throw new ArgumentNullException(nameof(producer));
            if (disposeOrphan == null)
                throw new ArgumentNullException(nameof(disposeOrphan));

            artifact = default(TArtifact);
            if (!IsCurrent(key, record))
            {
                ReleaseIfExact(key, record, failureReason);
                return false;
            }

            TArtifact produced;
            try
            {
                produced = producer();
            }
            catch
            {
                ReleaseIfExact(key, record, failureReason);
                throw;
            }

            bool stillCurrent;
            try
            {
                stillCurrent = IsCurrent(key, record);
            }
            catch
            {
                // Currentness is itself a boundary callback and may fail after
                // a native factory has returned. Its artifact was never
                // attached to the record, so dispose only that local result.
                try { disposeOrphan(produced); }
                catch { /* Preserve the boundary failure that triggered cleanup. */ }
                try { ReleaseIfExact(key, record, failureReason); }
                catch { /* Preserve the original boundary failure. */ }
                throw;
            }

            if (stillCurrent)
            {
                artifact = produced;
                return true;
            }

            try
            {
                disposeOrphan(produced);
            }
            finally
            {
                ReleaseIfExact(key, record, failureReason);
            }
            return false;
        }

        /// <summary>
        /// Disconnect routing uses the authenticated host identity captured
        /// when this client session was admitted. It intentionally does not
        /// ask whether the host's avatar presentation record is still current:
        /// transport teardown may revoke that actor before its disconnect event.
        /// </summary>
        public static bool MatchesAuthenticatedHostDisconnect(
            ulong disconnectedSteamId,
            PeerSessionKey authenticatedHostKey,
            ulong currentSessionGeneration)
        {
            return disconnectedSteamId != 0UL &&
                   authenticatedHostKey.IsValid &&
                   authenticatedHostKey.SteamId == disconnectedSteamId &&
                   authenticatedHostKey.SessionGeneration != 0UL &&
                   authenticatedHostKey.SessionGeneration ==
                       currentSessionGeneration;
        }

        private bool IsActorAndBoundaryCurrent(TRecord record)
        {
            if (record == null)
                return false;

            PeerSessionKey key = getKey(record);
            CharacterActorContext actor = getActor(record);
            if (!key.IsValid || actor == null ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    actor,
                    out PeerSessionKey actorKey) ||
                actorKey != key ||
                !actor.TryResume(
                    out SteamIdCharacterHandle capturedHandle,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            bool boundaryCurrent = isCurrentBoundary(record, capturedHandle);
            return boundaryCurrent && getKey(record) == key &&
                   ReferenceEquals(getActor(record), actor) &&
                   actor.TryResume(
                       out SteamIdCharacterHandle resumedHandle,
                       out CharacterHandleFailure _) &&
                   ReferenceEquals(resumedHandle, capturedHandle);
        }

        private void ReleaseIfExact(
            PeerSessionKey key,
            TRecord record,
            PeerRecordReleaseReason reason)
        {
            if (record != null && selection.IsHeld(key, record))
                selection.Release(key, record, reason);
        }
    }

    /// <summary>
    /// Executes avatar-record cleanup in isolation. Exact artifacts are
    /// released independently, while peer-wide UI rows are removed only when
    /// no different record object for that Steam ID is currently held.
    /// </summary>
    /// <remarks>
    /// The successor predicate is intentionally queried immediately before
    /// each peer-wide mutation. Earlier cleanup callbacks may re-enter the
    /// record table and install a successor, including a different object at
    /// the same session key. A failed successor query fails closed by keeping
    /// the shared row. Cleanup callbacks are isolated so one faulty presentation
    /// adapter cannot prevent the avatar and remaining exact artifacts from
    /// being released.
    /// </remarks>
    public sealed class PeerAvatarRecordCleanup<TRecord>
        where TRecord : class
    {
        private readonly Func<PeerSessionKey, TRecord, bool> hasSuccessor;
        private readonly Action<PeerSessionKey, TRecord> disableGhost;
        private readonly Action<PeerSessionKey, TRecord> removeCosmetics;
        private readonly Action<PeerSessionKey, TRecord> destroyNameTag;
        private readonly Action<PeerSessionKey, TRecord> removeChatRow;
        private readonly Action<PeerSessionKey, TRecord> removeMapIndicator;
        private readonly Action<PeerSessionKey, TRecord> destroyAvatar;
        private readonly Action<PeerSessionKey, TRecord> resetRecord;
        private readonly Action<string, Exception> reportFailure;

        public PeerAvatarRecordCleanup(
            Func<PeerSessionKey, TRecord, bool> hasSuccessor,
            Action<PeerSessionKey, TRecord> disableGhost,
            Action<PeerSessionKey, TRecord> removeCosmetics,
            Action<PeerSessionKey, TRecord> destroyNameTag,
            Action<PeerSessionKey, TRecord> removeChatRow,
            Action<PeerSessionKey, TRecord> removeMapIndicator,
            Action<PeerSessionKey, TRecord> destroyAvatar,
            Action<PeerSessionKey, TRecord> resetRecord,
            Action<string, Exception> reportFailure)
        {
            this.hasSuccessor = hasSuccessor ??
                throw new ArgumentNullException(nameof(hasSuccessor));
            this.disableGhost = disableGhost ??
                throw new ArgumentNullException(nameof(disableGhost));
            this.removeCosmetics = removeCosmetics ??
                throw new ArgumentNullException(nameof(removeCosmetics));
            this.destroyNameTag = destroyNameTag ??
                throw new ArgumentNullException(nameof(destroyNameTag));
            this.removeChatRow = removeChatRow ??
                throw new ArgumentNullException(nameof(removeChatRow));
            this.removeMapIndicator = removeMapIndicator ??
                throw new ArgumentNullException(nameof(removeMapIndicator));
            this.destroyAvatar = destroyAvatar ??
                throw new ArgumentNullException(nameof(destroyAvatar));
            this.resetRecord = resetRecord ??
                throw new ArgumentNullException(nameof(resetRecord));
            this.reportFailure = reportFailure;
        }

        public void Cleanup(PeerSessionKey key, TRecord record)
        {
            if (!key.IsValid || record == null)
                return;

            Attempt("ghost", key, record, disableGhost);
            Attempt("cosmetics", key, record, removeCosmetics);
            Attempt("name tag", key, record, destroyNameTag);

            if (!HasSuccessor(key, record))
                Attempt("chat row", key, record, removeChatRow);
            if (!HasSuccessor(key, record))
                Attempt("map indicator", key, record, removeMapIndicator);

            Attempt("avatar", key, record, destroyAvatar);
            Attempt("record state", key, record, resetRecord);
        }

        private bool HasSuccessor(PeerSessionKey key, TRecord record)
        {
            try
            {
                return hasSuccessor(key, record);
            }
            catch (Exception error)
            {
                Report("successor lookup", key, error);
                return true;
            }
        }

        private void Attempt(
            string operation,
            PeerSessionKey key,
            TRecord record,
            Action<PeerSessionKey, TRecord> cleanup)
        {
            try
            {
                cleanup(key, record);
            }
            catch (Exception error)
            {
                Report(operation, key, error);
            }
        }

        private void Report(string operation, PeerSessionKey key, Exception error)
        {
            try { reportFailure?.Invoke(operation + " for peer " + key.SteamId, error); }
            catch { /* Cleanup reporting cannot interrupt remaining ownership release. */ }
        }
    }
}
