using System.Threading;
using FlowCanvas;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class DungeonPickerTransition
    {
        // The Game of Crone refugee scene uses this custom node before its own
        // wait/fade/cinematic sequence. Do not close the picker or acquire UI here.
        internal static bool RunCustom(Flow_CustomTeleportToDungeonLvl node, Flow flow)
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
                    !DungeonScriptedEntrySource.TryCapture(node, flow, out var source)) return false;
                var entry = new Entry(0, source);
                if (!entry.TryAdmit()) return false;
                active = entry;
                entry.RunStep(entry.StartCustom);
                return false;
            }
            finally { dispatchDepth--; }
        }

        private sealed partial class Entry
        {
            internal void StartCustom()
            {
                // Bind graph, world, actor and floor BEFORE a callback-capable
                // input. Its single value belongs to this invocation, not a timer.
                Level = scripted.ReadLevel();
                RequireCurrent();
                GJTimer.AddTimer(0.01f, Once(Teleport));
                RequireCurrent();
            }
        }
    }
}
