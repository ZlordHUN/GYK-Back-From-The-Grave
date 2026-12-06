namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum FloorChestOverflowParentRoute : byte
    {
        Refused = 0,
        Dungeon = 1,
        Surface = 2
    }

    /// <summary>Admission decisions shared by floor drops, world snapshots and floor-chest overflow routing.</summary>
    internal static class FloorDropWorldRoutePolicy
    {
        internal static bool IsFloorOwned(bool belowLoadedFloorRoot, bool registeredFloorKey) =>
            belowLoadedFloorRoot || registeredFloorKey;

        // World snapshot paths must never capture, match, or remove a drop owned by a dungeon floor.
        // Call this at each world-route boundary after the live owner has been resolved.
        internal static bool MayUseWorldSnapshotRoute(bool floorOwnedDrop) => !floorOwnedDrop;

        internal static bool MayReplay(bool bindingUsable) => !bindingUsable;

        internal static bool MayReplaceDestroyedMirror(bool authenticatedHostReplay,
            bool currentFloorOccupant, bool exactDestroyedBinding, bool identityRetired) =>
            authenticatedHostReplay && currentFloorOccupant && exactDestroyedBinding && !identityRetired;

        internal static bool MayUseNativeHostFloorBinding(bool bindingPresent, bool bindingUsable,
            bool knownFloorDrop, bool currentFloorMatches, bool belowCurrentFloorRoot) =>
            bindingPresent && bindingUsable && knownFloorDrop && currentFloorMatches && belowCurrentFloorRoot;

        internal static FloorChestOverflowParentRoute ResolveChestOverflowParent(bool operationCurrent,
            bool actorAdmitted, bool dungeonRootAvailable, bool dungeonLoaded, bool hasDungeonPreset,
            bool loadedFloorMatchesRoot, bool occupantOnLoadedFloor, bool actorHasAnyFloorOccupancy,
            bool dungeonTransformAvailable, bool worldRootAvailable, bool playerUnderWorldRoot)
        {
            if (!operationCurrent || !actorAdmitted || !dungeonRootAvailable) return FloorChestOverflowParentRoute.Refused;
            if (dungeonLoaded && hasDungeonPreset && loadedFloorMatchesRoot && occupantOnLoadedFloor &&
                dungeonTransformAvailable) return FloorChestOverflowParentRoute.Dungeon;
            if (!dungeonLoaded && !hasDungeonPreset && !actorHasAnyFloorOccupancy &&
                worldRootAvailable && playerUnderWorldRoot)
                return FloorChestOverflowParentRoute.Surface;
            return FloorChestOverflowParentRoute.Refused;
        }
    }
}
