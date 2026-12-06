using System.Threading;
using FlowCanvas;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class DungeonPickerTransition
    {
        internal static bool RunNext(DungeonNextFloorSource.Registration registration, Flow flow)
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
                var entry = new Entry(0, null, source);
                if (!entry.TryAdmit()) return false;
                active = entry;
                entry.RunStep(entry.StartNext);
                return false;
            }
            finally { dispatchDepth--; }
        }

        private sealed partial class Entry
        {
            internal void StartNext()
            {
                if (!InitiallyLoaded)
                {
                    Debug.LogError("Calling \"Flow_TryLoadNextDungeonLevel\" not from dungeon!");
                    RequireCurrent();
                    Cancel();
                    return;
                }
                if (preset == null || Floor.cur_saved_dungeon == null) throw new ExpiredTransition();
                // Freeze the source level before completion's Stats/quest
                // callbacks. This is native progression, not guest approval.
                Level = unchecked(preset.dungeon_level + 1);
                Floor.UpdateDungeonState();
                RequireCurrent();
                if (!Floor.cur_saved_dungeon.is_completed)
                {
                    Debug.Log("Can not load next dungeon level: current is not completed.");
                    RequireCurrent();
                    finished = true;
                    active = null;
                    next.Continue(false);
                    return;
                }

                // Incomplete floors need neither GUI nor camera presentation.
                // The accepted path keeps the native caller's existing control
                // lock; its Yes branch owns re-enabling the player, not us.
                // Keep identity checks active even for a live refusal with
                // intentionally absent camera/Fx, including warning callbacks.
                nextPresentationBound = true;
                RequireCurrent();
                if (camera == null || fadeFx == null || (bool)PlayingTransition.GetValue(null))
                {
                    RefuseNextPresentation();
                    return;
                }
                nextPresentation = true;
                RequireCurrent();
                GJTimer.AddTimer(0.01f, Once(() =>
                {
                    RequireCurrent();
                    if ((bool)PlayingTransition.GetValue(null)) throw new ExpiredTransition();
                    hidden = true;
                    GUIElements.ChangeBubblesVisibility(false);
                    RequireCurrent();
                    BeginFade();
                }));
                RequireCurrent();
            }

            private void RefuseNextPresentation()
            {
                Debug.LogWarning("Dungeon next-floor presentation is unavailable; staying on the current floor. Please retry.");
                RequireCurrent();
                // Native Yes also runs on a missing destination: it is the
                // caller's cleanup path, not a receipt proving a teleport.
                // A live refusal must not leave that caller's controls locked.
                Complete();
            }
        }
    }
}
