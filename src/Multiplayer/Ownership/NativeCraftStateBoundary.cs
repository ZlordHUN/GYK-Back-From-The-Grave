using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Shared with the full WGO lane, without calling native craft serialization
    // or lazy Item getters from the passive sparse-capture path.
    internal static class NativeCraftStateBoundary
    {
        internal static bool EnsureCoverage() => WgoStateSchema.EnsureCoverage(out _);

        internal static bool TryValidate(SerializableWGO.SerializableCraft state) =>
            EnsureCoverage() && WgoStateSchema.ValidateNativeValue(state,
                typeof(SerializableWGO.SerializableCraft), out _);

        internal static bool TryValidateObject(object value, Type declared) =>
            WgoStateSchema.ValidateNativeValue(value, declared, out _);

        internal static bool TryValidateItemShape(Item item, GameRes parameters) =>
            item != null && parameters != null && NativeItemStateBoundary.EnsureCoverage(
                ItemOwnershipContext.CampaignWorldState, item.GetType(), parameters.GetType(), out _);
    }
}
