using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        internal sealed class LocalWorkerPauseTransition
        {
            internal object Context, Target;
            internal bool Before, Requested, Consumed;
        }

        internal LocalWorkerPauseTransition CaptureLocalWorkerPauseTransition(CraftComponent craft, bool requested)
        {
            if (!IsStateReceiverReady || !IsOnline || isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive || craft == null ||
                !CraftNativeWorkerPause.TryRead(craft, out bool before) || before == requested ||
                !TryCaptureCraftSessionContext(CSteamID.Nil, out var context, authenticate: false) ||
                !CraftEventTarget.TryCapture(context, craft.wgo, craft, out var target) ||
                IsDynamicMobCraft(craft) || !target.IsCurrent() ||
                !CraftNativeWorkerPause.TryRead(craft, out bool checkedBefore) || checkedBefore != before)
                return null;

            // This observes the already installed session only. Marking native
            // work dirty does not need live Steam queries or a station lookup;
            // normal sparse capture still decides who may publish the station.
            return new LocalWorkerPauseTransition
            {
                Context = context, Target = target, Before = before, Requested = requested
            };
        }

        internal void NotifyLocalWorkerPauseTransition(CraftComponent craft, LocalWorkerPauseTransition transition)
        {
            if (transition == null || transition.Consumed) return;
            transition.Consumed = true;
            var context = transition.Context as CraftSnapshotContext;
            var target = transition.Target as CraftEventTarget;
            if (!IsStateReceiverReady || !IsOnline || isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive ||
                context == null || target == null || !ReferenceEquals(context.Receiver, this) ||
                !ReferenceEquals(target.Craft, craft) || !target.IsCurrent() ||
                !CraftNativeWorkerPause.TryRead(craft, out bool after) ||
                after != transition.Requested || after == transition.Before || !target.IsCurrent()) return;

            MarkCraftDirtyId(target.UniqueId);
            ForceNextSend = true;
        }
    }
}
