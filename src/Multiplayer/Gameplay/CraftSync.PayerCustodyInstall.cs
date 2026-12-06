using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Product wiring of the craft custody source (Phase A WP-6 stage 1). Only the product compiles this file; the portable
    // suites set CraftSync.PayerCustodyInstaller themselves.
    public partial class CraftSync
    {
        static CraftSync()
        {
            PayerCustodyInstaller = CraftPayerCustodyRuntime.Install;
        }
    }
}
