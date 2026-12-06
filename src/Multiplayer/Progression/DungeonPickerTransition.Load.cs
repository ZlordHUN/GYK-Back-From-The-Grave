using System.Threading;
using FlowCanvas;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class DungeonPickerTransition
    {
        // Ordinary scripted entry, not the custom silent node. Its original
        // handler reads the level and calls MainGame before immediately calling
        // Out, even when MainGame has only queued loaded-floor placement.
        internal static bool RunLoad(DungeonLoadSource.Registration registration, Flow flow)
        {
            if (dispatchDepth != 0) return false;
            if (active == null && OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if (expected != 0 && expected != thread) return false;
            dispatchDepth++;
            try
            {
                if (active != null)
                {
                    if (active.RetainsAdmission()) return false;
                    active = null;
                }
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
                if (SyncBehaviour.GlobalRemoteApplyActive || PlayingTransition?.FieldType != typeof(bool) ||
                    registration == null || !registration.TryCapture(flow, out var source)) return false;
                var entry = new Entry(0, loadSource: source);
                if (!entry.TryAdmit()) return false;
                active = entry;
                entry.RunStep(entry.StartLoad);
                return false;
            }
            finally { dispatchDepth--; }
        }

        private sealed partial class Entry
        {
            private bool LoadSourceCurrent() => loadSource.IsCurrent() &&
                (ReferenceEquals(loadSource.OwnerFloor, null) || ReferenceEquals(loadSource.OwnerFloor, Floor));

            internal void StartLoad()
            {
                Level = loadSource.ReadLevel();
                RequireCurrent();
                // No initial timer and no cinematic acquisition: first entry
                // is synchronous. The ordinary engine retains its one .01
                // loaded-floor timer and emits Out after actual placement.
                // A caller's CameraFade.Middle may start its own UnFade as soon
                // as we return. That is not ownership lost by this operation;
                // live source/world/camera identity is still required throughout.
                Teleport();
            }
        }
    }
}
