namespace GraveyardKeeperCoop.Multiplayer
{
    // The two stale checks a receiver applies to a host removal before it destroys anything (slice d-wgo4).
    // Pure logic, shared by WGOStateSync.ApplyRemovedKey and the portable suite.
    public static class WgoRemovalStampPolicy
    {
        // A removal at or below the revision held for its key is stale: a later creation or removal already
        // holds that key, so the removal must not end it.
        public static bool IsStaleRevision(bool holdsStamp, uint heldStamp, uint revision) =>
            holdsStamp && revision <= heldStamp;

        // A removal that names an older incarnation than the machine holds ends an object that was already
        // replaced. The newer object stays.
        public static bool IsStaleIncarnation(bool holdsIncarnation, uint heldIncarnation, uint incarnation) =>
            holdsIncarnation && incarnation < heldIncarnation;
    }
}
