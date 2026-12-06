using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        /// <summary>
        /// Installed-image allocation leaf used only after an H1 constructor
        /// frame has been established. Portable boundary tests select their
        /// existing emitted-constructor implementation for this leaf.
        /// </summary>
        internal static GameSave AllocateNativeBootstrapH1GameSave()
        {
            return new GameSave();
        }
    }
}
