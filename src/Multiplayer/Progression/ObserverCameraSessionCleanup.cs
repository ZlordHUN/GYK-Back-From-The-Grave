using System;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Separates mutable session registration from the exact local cleanup
    /// authority retained by a camera lease. A native camera call may still be
    /// unwinding when a presentation ends, so registration must be detached
    /// before the owner can invoke cleanup callbacks.
    /// </summary>
    internal static class ObserverCameraSessionCleanup
    {
        internal static void ReleaseAndDetach(
            ObserverCameraLeaseOwner owner,
            ObserverCameraPresentationToken token,
            Action detachRegistration,
            Func<bool> mayRestoreLocally,
            string reason)
        {
            detachRegistration?.Invoke();
            if (owner == null || token == null)
                return;

            owner.Release(token, mayRestoreLocally, reason);
        }
    }
}
