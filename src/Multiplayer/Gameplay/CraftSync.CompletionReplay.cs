namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        private bool PruneCraftCompletionReplay(CraftSnapshotContext context)
        {
            if (context == null || !ReferenceEquals(context.Receiver, this) ||
                !context.Host || context.Sequences == null || !context.IsCurrent()) return false;
            // Entirely passive: no Steam, native getters, expiry maintenance or
            // logging callbacks between this proof and the retained-ledger edit.
            context.Sequences.CompletionReplay.Prune(KeepCraftCompletionReplay);
            return context.IsCurrent();
        }

        private bool KeepCraftCompletionReplay(CraftCompletionReplayKey key)
        {
            // Revision-zero keys are not in this table: they sit in the state's own bounded window (CraftCompletionReplayState).
            // Missing/backward identity history cannot prove retirement.
            if (!stationLeaseRevisions.TryGetValue(key.UniqueId, out uint revision) ||
                revision < key.Revision) return true;
            if (revision == key.Revision &&
                remoteCraftAuthority.TryGetValue(key.UniqueId, out ulong owner) &&
                owner == key.ActorSteamId && !remoteUnversionedCraftAuthority.Contains(key.UniqueId))
                return true;
            if (revision == key.Revision + 1 &&
                recentlyReleasedRemoteLeases.TryGetValue(key.UniqueId, out var released) &&
                released.OwnerSteamId == key.ActorSteamId && released.Revision == key.Revision &&
                !released.Unversioned) return true;
            // Do not use elapsed deadlines to prune: expiration can itself
            // create the matching released allowance. Once both authority paths
            // are absent, a fresh owner must advance the retained generation.
            return false;
        }
    }
}
