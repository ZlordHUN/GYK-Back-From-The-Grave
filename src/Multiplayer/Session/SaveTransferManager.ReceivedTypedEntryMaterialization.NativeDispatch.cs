using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class SaveTransferManager
    {
        /// <summary>
        /// Closed native-dispatch facade on the privately minted worker result.
        /// It keeps the receiver owner identity encapsulated while allowing
        /// the native route to ask that exact owner to advance its phase.
        /// </summary>
        internal sealed partial class ReceivedTypedEntryMaterialization
        {
            internal bool BeginNativeEntry() => owner != null &&
                owner.BeginNativeEntry(this);

            internal bool IsNativeMaterializationCurrent() => owner != null &&
                owner.IsNativeMaterializationCurrent(this);

            internal bool IsNativeMaterializationPublished() => owner != null &&
                owner.IsNativeMaterializationPublished(this);

            internal bool IsNativeMaterializationDlcCurrent(bool checkAvailability) =>
                owner != null && owner.IsNativeMaterializationDlcCurrent(
                    this, checkAvailability);

            internal bool TryGetNativeDlcAdmission(
                out ReceivedSaveDlcAdmission admission)
            {
                admission = null;
                return owner != null &&
                    owner.TryGetNativeDlcAdmission(this, out admission);
            }

            internal bool MarkNativeHandoff() => owner != null &&
                owner.MarkNativeHandoff(this);

            internal bool MarkNativeLoadAdmitted() => owner != null &&
                owner.MarkNativeLoadAdmitted(this);

            internal bool PromoteNativeWorld(WorldGenerationNativeRoots exactRoots) =>
                owner != null && owner.PromoteNativeWorld(this, exactRoots);

            internal void FailNativeEntryAfterHandoff(
                object expectedCycle, string reason) =>
                owner?.FailNativeEntryAfterHandoff(this, expectedCycle, reason);

            internal void RetireNativeEntryAfterHandoffFailure(
                object expectedCycle) =>
                owner?.RetireNativeEntryAfterHandoffFailure(this, expectedCycle);
        }
    }
}
