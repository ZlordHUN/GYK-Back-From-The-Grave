using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        internal sealed partial class Attempt
        {
            partial void AfterNativePayloadActionForH1(NativePayloadOwner owner)
            {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                NativeBootstrapH1Publication.StageForTest(
                    "post-unwind H1 coordinator hook");
#endif
                // The native capture stack has unwound. Its later phases run
                // on the next frame, so the host's loading screen repaints and
                // the Steam callbacks run between the capture and the H1
                // publication. Everything they need is this Attempt and its
                // owner, and the held native completion stays held. The
                // deferred callback begins with the fence this transition
                // already ran before the hook.
                ReportLoadPhaseAt("Writing The World Checkpoint");
                GJTimer handoff = null;
                try { handoff = GJTimer.AddTimer(0f, () => RunPostCapturePhases(owner)); }
                catch (Exception) { handoff = null; }
                if (handoff != null)
                {
                    Volatile.Write(ref nativeBootstrapH1PostActionHookDeferred, 1);
                    return;
                }
                // No timer could be scheduled: the phases stay in this frame.
                RunPostCapturePhases(owner);
            }

            /// <summary>
            /// H1 publication and, from a published H1, the H2 begin. In the
            /// deferred case this is the first code of the later frame: the
            /// readiness fence the timer callback ran before the hook comes
            /// first, then the H1 entry fence inside the publication.
            /// </summary>
            private void RunPostCapturePhases(NativePayloadOwner owner)
            {
                // A scheduling exception can leave a queued timer behind even
                // when the caller also runs the phases inline. Exactly one
                // execution owns them; a second delivery returns silently.
                if (Interlocked.CompareExchange(
                        ref nativeBootstrapH1PostActionPhasesStarted, 1, 0) != 0)
                    return;
                bool continued = false;
                try
                {
                    if (owner == null || !owner.IsReadyForH1())
                    {
                        owner?.Refuse("the exact native delay timer did not unwind into a complete H1 boundary");
                        return;
                    }
                    using (NativeSaveStepTimer.Start("H1 publication", "Writing The World Checkpoint"))
                    {
                        continued = TryPublishNativeBootstrapH1(owner);
                    }
                    // H2 begins only from an exactly published and reopened H1.
                    // Builds without the H2 partial keep the H1-only hold.
                    if (continued)
                        using (NativeSaveStepTimer.Start("H2 begin after H1", "Preparing The Keeper's Data"))
                        {
                            BeginNativeBootstrapH2AfterH1(owner, ref continued);
                        }
                }
                finally
                {
                    NativeCampaignBootstrapCoordinator.ReportLoadFenceCountersAt(
                        "after post-capture phases");
                    MarkNativeBootstrapH1PostActionHookResult(continued);
                    if (!continued && owner != null)
                        owner.Refuse("the exact post-unwind H1 publication hook was unavailable or did not commit and reopen H1");
                }
            }

            partial void BeginNativeBootstrapH2AfterH1(NativePayloadOwner owner,
                ref bool continued);
        }
    }
}
