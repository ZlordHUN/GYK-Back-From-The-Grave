using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapIngress
    {
        /// <summary>
        /// Source-selected boundary for the H1 raw-image provider. Production
        /// always delegates to the audited image admission contract; portable
        /// source-linked suites replace only this leaf with an explicitly
        /// labeled fixture provider while retaining the real H1 coordinator,
        /// receipt, cache, frame, and currentness paths.
        /// </summary>
        internal static bool TryValidateNativeH1Backing(
            Assembly nativeAssembly,
            out NativeBootstrapH1ConstructionBackingEvidence evidence,
            out string error) =>
            NativeBootstrapNativeConstructionContracts.TryValidateH1Backing(
                nativeAssembly, out evidence, out error);
    }
}
