using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Receiver-side rules for an object whose death another game claimed.
    /// That game runs the object's zero-health activity; its drops reach every
    /// game through the drop channel and its direct awards go to its own
    /// player. This game plays the presentation only: its own copy of the
    /// object must not run the activity again, drop items, or award its work
    /// and player parameters to this game's player.
    /// </summary>
    internal static class RemoteDeathDropPolicy
    {
        internal static bool MayRunPreZeroActivity(bool recordedRemoteDeath) =>
            !recordedRemoteDeath;

        internal static bool MayAwardWork(bool recordedRemoteDeath) =>
            !recordedRemoteDeath;

        internal static bool MayApplyPlayerReward(bool duringRecordedRemoteDeath, bool isLocalPlayer) =>
            !(duringRecordedRemoteDeath && isLocalPlayer);

        // This game's copy of a recorded object drops nothing: not from the
        // zero-health activity, not from the destroy that ends it, and not
        // from a script that runs for it.
        internal static bool MayDrop(bool recordedRemoteDeath) =>
            !recordedRemoteDeath;
    }

    /// <summary>
    /// Bounded record of the object states whose death another game claimed,
    /// one per unique id, keyed with the object id so a replacement under the
    /// same unique id and a different object id is not covered. A replacement
    /// with the same object id remains indistinguishable until lifecycle
    /// release. A record lives until the object is destroyed or replaced, the
    /// sync is disabled, or the world changes; the oldest record is evicted first.
    /// </summary>
    internal sealed class RemoteDeathRecordStore
    {
        private readonly DeathRecordMap<RemoteDeathRecord> records;

        internal RemoteDeathRecordStore(int capacity)
        {
            records = new DeathRecordMap<RemoteDeathRecord>(capacity);
        }

        internal int Count => records.Count;

        internal bool Add(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;

            if (records.TryGet(uniqueId, out RemoteDeathRecord existing) &&
                string.Equals(existing.ObjId, objId, StringComparison.Ordinal))
                return records.Put(uniqueId, existing);

            return records.Put(uniqueId, new RemoteDeathRecord(objId, new object()));
        }

        internal bool Contains(long uniqueId, string objId) =>
            records.TryGet(uniqueId, out RemoteDeathRecord record) &&
            string.Equals(record.ObjId, objId, StringComparison.Ordinal);

        internal bool TryCaptureIdentity(long uniqueId, string objId, out object identity)
        {
            identity = null;
            if (!records.TryGet(uniqueId, out RemoteDeathRecord record) ||
                !string.Equals(record.ObjId, objId, StringComparison.Ordinal))
                return false;
            identity = record.Identity;
            return true;
        }

        internal bool RemoveIfCurrent(long uniqueId, string objId, object identity)
        {
            return identity != null &&
                records.TryGet(uniqueId, out RemoteDeathRecord record) &&
                string.Equals(record.ObjId, objId, StringComparison.Ordinal) &&
                ReferenceEquals(record.Identity, identity) &&
                records.Remove(uniqueId);
        }

        internal void Remove(long uniqueId) => records.Remove(uniqueId);

        internal void Clear() => records.Clear();

        private readonly struct RemoteDeathRecord
        {
            internal RemoteDeathRecord(string objId, object identity)
            {
                ObjId = objId ?? string.Empty;
                Identity = identity;
            }

            internal string ObjId { get; }
            internal object Identity { get; }
        }
    }
}
