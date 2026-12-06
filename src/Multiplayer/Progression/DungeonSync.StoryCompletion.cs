using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class DungeonSync
    {
        private InstalledStoryProjection installedStoryProjection;

        // A guest's native SavedDungeon may be edited by local generation. Story
        // queries must use only the immutable, authenticated installed values.
        // This is not a receiver-baseline ACK or permission to enter a floor.
        internal bool TryReadStoryCompletion(GameSave expectedSave,
            ActorOperationSessionBinding expectedSession, int level, out bool completed)
        {
            completed = false;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage())
            {
                installedStoryProjection = null;
                return false;
            }
            InstalledStoryProjection projection = installedStoryProjection;
            if (projection == null) return false;
            if (!projection.IsCurrent(this))
            {
                // Observing a lost lifetime is terminal for these installed
                // values; restoring old native references cannot revive them.
                installedStoryProjection = null;
                return false;
            }
            if (expectedSave == null || expectedSession == null ||
                expectedSession.Role != ActorOperationSessionRole.Client ||
                !ReferenceEquals(expectedSave, projection.Save) ||
                !SameSession(expectedSession, projection.Session)) return false;
            if (GlobalRemoteApplyActive) return false;
            // Preserve vanilla's incomplete default without calling its
            // allocating GetSavedDungeon helper, even for invalid level values.
            if (level < 1 || level > projection.Snapshot.Count) return true;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
            DungeonFloorSnapshot floor = projection.Snapshot.GetFloor(level - 1);
            if (floor == null) return false;
            completed = floor.IsCompleted;
            return DungeonSnapshotCodec.EnsureWireFieldCoverage();
        }

        private InstalledStoryProjection PrepareStoryProjection(WorldTarget target,
            ActorOperationSessionBinding session, DungeonRegistrySnapshot snapshot,
            SavedDungeonsList registry, object registryIdentity) => new InstalledStoryProjection
            {
                World = new WorldPin(target), Save = target.Save, Registry = registry,
                RegistryIdentity = registryIdentity, Cycle = receiverCycle,
                Subscription = StateReceiverSubscriptionCycle, Session = session,
                Transport = target.Transport, Snapshot = snapshot
            };

        private sealed class InstalledStoryProjection
        {
            internal WorldPin World;
            internal GameSave Save;
            internal SavedDungeonsList Registry;
            internal object RegistryIdentity, Cycle, Subscription;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal DungeonRegistrySnapshot Snapshot;

            internal bool IsCurrent(DungeonSync owner) =>
                DungeonSnapshotCodec.EnsureWireFieldCoverage() &&
                owner.IsReceiverCycleCurrent(Cycle, Subscription) && World.IsCurrent() &&
                owner.WorldIsCurrent() && owner.IsPassiveSessionBound(Session) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(Save.dungeons, Registry) && RegistryIdentity != null &&
                ReferenceEquals(DungeonRegistryState.RegistryIdentity(Registry), RegistryIdentity) &&
                Snapshot != null && Snapshot.Sequence == owner.lastAppliedSequence;
            // Intentionally no NativeDungeonReleased requirement: loaded local
            // floors do not make their mutable rows canonical story authority.
        }
    }
}
