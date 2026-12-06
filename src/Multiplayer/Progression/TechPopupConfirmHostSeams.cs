using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The live confirmation sources. The host's open popups and its commit
    /// are the running <see cref="TechSync"/>'s; a route that arrives with no
    /// running sync refuses it.
    /// </summary>
    internal static class TechPopupConfirmHostSeams
    {
        internal static TechPopupConfirmRouteSources Live()
        {
            return new TechPopupConfirmRouteSources(new LivePopups(), new LiveEffects());
        }

        private sealed class LivePopups : ITechPopupConfirmHost
        {
            public bool IsConfirmable(string presentationKind, string popupId)
            {
                TechSync sync = TechSync.Instance;
                return sync != null && sync.IsPopupConfirmable(presentationKind, popupId);
            }
        }

        private sealed class LiveEffects : ITechPopupConfirmEffects
        {
            public void ApplyConfirmed(string presentationKind, string popupId)
            {
                TechSync.Instance?.ApplyHostPopupConfirmation(presentationKind, popupId);
            }
        }
    }
}
