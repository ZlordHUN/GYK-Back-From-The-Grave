using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Adds a selected compatibility view to the shared peer/session record
    /// table. Selection never owns a second record: it names one exact key in
    /// the table, and releasing that key promotes an already-held current peer.
    /// </summary>
    /// <remarks>
    /// This is useful while older feature APIs still address one selected peer.
    /// It deliberately has no peer-wide release operation. A late callback must
    /// retain the key it captured and cannot release or mutate a newer admission.
    /// The record validator is called on every read and selection as well as
    /// before admission, so a copied key alone never grants access.
    /// </remarks>
    public sealed class PeerSessionRecordSelection<TRecord>
        where TRecord : class
    {
        private readonly PeerSessionRecordTable<TRecord> records;
        private readonly Func<TRecord, PeerSessionKey> getKey;
        private readonly Func<TRecord, bool> isCurrentActor;

        public PeerSessionRecordSelection(
            int maxRecords,
            Func<TRecord, PeerSessionKey> getKey,
            Func<TRecord, bool> isCurrentActor,
            Action<PeerSessionKey, TRecord, PeerRecordReleaseReason> onRelease)
        {
            if (getKey == null)
                throw new ArgumentNullException(nameof(getKey));
            if (isCurrentActor == null)
                throw new ArgumentNullException(nameof(isCurrentActor));

            this.getKey = getKey;
            this.isCurrentActor = isCurrentActor;
            records = new PeerSessionRecordTable<TRecord>(maxRecords, onRelease);
        }

        public int Count => records.Count;
        public PeerSessionKey SelectedKey { get; private set; }

        public void ClearSelection()
        {
            SelectedKey = default(PeerSessionKey);
        }

        public bool TryAdd(
            TRecord record,
            out PeerRecordAddResult result)
        {
            PeerSessionKey key = record == null
                ? default(PeerSessionKey)
                : getKey(record);
            if (record == null || !key.IsValid || !IsCurrentActor(record))
            {
                result = PeerRecordAddResult.RejectedInvalid;
                return false;
            }

            PeerSessionKey previousSelection = SelectedKey;
            bool added = false;
            try
            {
                added = records.TryAdd(
                    key,
                    record,
                    PeerSessionRecordLimits.NeverExpires,
                    out result);
                return added;
            }
            finally
            {
                // TryAdd can invoke cleanup after installing a replacement.
                // Re-read the table after that callback and select only the
                // exact holding this call offered if it survived.
                if (records.TryGet(key, out TRecord current) &&
                    ReferenceEquals(current, record) &&
                    IsCurrentActor(record) &&
                    (!previousSelection.IsValid ||
                     previousSelection.SteamId == key.SteamId))
                {
                    SelectedKey = key;
                }
                else if (!IsSelectedHeldAndCurrent())
                {
                    SelectedKey = default(PeerSessionKey);
                    SelectFirstCurrent();
                }
            }
        }

        public bool TryGet(PeerSessionKey key, out TRecord record)
        {
            if (!records.TryGet(key, out record) ||
                !IsCurrentActor(record) ||
                getKey(record) != key ||
                !records.TryGet(key, out TRecord current) ||
                !ReferenceEquals(current, record))
            {
                record = null;
                return false;
            }

            return true;
        }

        public bool TryGetHeld(PeerSessionKey key, out TRecord record)
        {
            return records.TryGet(key, out record) && getKey(record) == key;
        }

        public bool TryGetBySteamId(
            ulong steamId,
            out PeerSessionKey key,
            out TRecord record)
        {
            if (records.TryGetBySteamId(steamId, out key, out record) &&
                IsCurrentActor(record) &&
                getKey(record) == key &&
                records.TryGet(key, out TRecord current) &&
                ReferenceEquals(current, record))
            {
                return true;
            }

            key = default(PeerSessionKey);
            record = null;
            return false;
        }

        public bool IsCurrent(PeerSessionKey key, TRecord record)
        {
            return record != null &&
                   getKey(record) == key &&
                   records.TryGet(key, out TRecord current) &&
                   ReferenceEquals(current, record) &&
                   IsCurrentActor(record) &&
                   records.TryGet(key, out current) &&
                   ReferenceEquals(current, record);
        }

        public bool IsHeld(PeerSessionKey key, TRecord record)
        {
            return record != null && getKey(record) == key &&
                   records.TryGet(key, out TRecord current) &&
                   ReferenceEquals(current, record);
        }

        public bool Select(PeerSessionKey key)
        {
            if (!TryGet(key, out _))
                return false;
            SelectedKey = key;
            return true;
        }

        public bool SelectBySteamId(ulong steamId)
        {
            return TryGetBySteamId(steamId, out PeerSessionKey key, out _) &&
                   Select(key);
        }

        public bool SelectFirstCurrent(ulong exceptSteamId = 0UL)
        {
            IReadOnlyList<PeerSessionRecordEntry<TRecord>> snapshot =
                records.SnapshotOrdered();
            for (int i = 0; i < snapshot.Count; i++)
            {
                PeerSessionRecordEntry<TRecord> entry = snapshot[i];
                if (entry.Key.SteamId == exceptSteamId ||
                    !IsCurrentActor(entry.Record) ||
                    getKey(entry.Record) != entry.Key ||
                    !records.TryGet(entry.Key, out TRecord current) ||
                    !ReferenceEquals(current, entry.Record))
                {
                    continue;
                }

                SelectedKey = entry.Key;
                return true;
            }

            SelectedKey = default(PeerSessionKey);
            return false;
        }

        public bool Release(
            PeerSessionKey key,
            PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (!records.TryGet(key, out TRecord current))
                return false;
            return ReleaseCurrentHolding(key, current, reason);
        }

        /// <summary>
        /// Release only while the exact object captured by a callback still
        /// occupies this key. A key can be filed again after a re-entrant
        /// release, so delayed work must not use the key-only overload to tear
        /// down a successor object.
        /// </summary>
        public bool Release(
            PeerSessionKey key,
            TRecord expectedRecord,
            PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return expectedRecord != null &&
                   records.TryGet(key, out TRecord current) &&
                   ReferenceEquals(current, expectedRecord) &&
                   ReleaseCurrentHolding(key, expectedRecord, reason);
        }

        private bool ReleaseCurrentHolding(
            PeerSessionKey key,
            TRecord expectedRecord,
            PeerRecordReleaseReason reason)
        {
            // No user predicate runs between this exact reference check and
            // PeerSessionRecordTable.Release's removal. Selection promotion
            // happens only after the old holding has left the table, so a
            // re-entrant validator cannot substitute a same-key successor for
            // the record this call intended to release.
            if (expectedRecord == null ||
                !records.TryGet(key, out TRecord current) ||
                !ReferenceEquals(current, expectedRecord))
            {
                return false;
            }

            bool releasedSelectedRecord = SelectedKey == key;
            if (releasedSelectedRecord)
                SelectedKey = default(PeerSessionKey);

            bool released;
            try
            {
                released = records.Release(key, reason);
            }
            finally
            {
                // The release callback may itself file a same-key successor
                // and select it. Preserve that exact new holding; otherwise
                // promote a current record only after the release has finished.
                if (!IsSelectedHeldAndCurrent())
                {
                    SelectedKey = default(PeerSessionKey);
                    if (!SelectFirstCurrent(
                            releasedSelectedRecord ? key.SteamId : 0UL))
                    {
                        SelectFirstCurrent();
                    }
                }
            }

            return released;
        }

        public int ReleaseStale(
            Func<PeerSessionKey, TRecord, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));

            int released = records.ReleaseStale(
                key => records.TryGet(key, out TRecord record) &&
                       IsCurrentActor(record) &&
                       getKey(record) == key &&
                       isCurrent(key, record),
                reason);
            if (!IsSelectedHeldAndCurrent())
            {
                SelectedKey = default(PeerSessionKey);
                SelectFirstCurrent();
            }
            return released;
        }

        public IReadOnlyList<PeerSessionRecordEntry<TRecord>> SnapshotOrdered()
        {
            return records.SnapshotOrdered();
        }

        public IReadOnlyList<PeerSessionRecordEntry<TRecord>> SnapshotCurrentOrdered()
        {
            IReadOnlyList<PeerSessionRecordEntry<TRecord>> snapshot =
                records.SnapshotOrdered();
            var current = new List<PeerSessionRecordEntry<TRecord>>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++)
            {
                PeerSessionRecordEntry<TRecord> entry = snapshot[i];
                if (IsCurrent(entry.Key, entry.Record))
                    current.Add(entry);
            }
            return current;
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            SelectedKey = default(PeerSessionKey);
            return records.ReleaseAll(reason);
        }

        private bool IsSelectedHeldAndCurrent()
        {
            return SelectedKey.IsValid && TryGet(SelectedKey, out _);
        }

        private bool IsCurrentActor(TRecord record)
        {
            return isCurrentActor(record);
        }
    }
}
