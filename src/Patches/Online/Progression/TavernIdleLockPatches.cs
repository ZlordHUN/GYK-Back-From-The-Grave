using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Note FG part 3: a guest's talk to a tavern visitor locks an idle point on the guest's own copy. The native node
    /// <c>typeof(FlowCanvas.Nodes.Flow_TavernEngineGetIdlePoint)</c> body runs as before. After a locked pick on a guest's real node run, this postfix
    /// sends the same lock to the host once as tavern.idle-lock:v1, and the host decides. It sends nothing on the host, on a
    /// replayed run (note FD), when the pick took no lock, or outside the idle-point node. The host's tavern snapshot
    /// replaces the guest's copy with the host's result.
    /// </summary>
    [HarmonyPatch(typeof(PlayersTavernEngine))]
    internal static class TavernIdleLockPatches
    {
        [HarmonyPatch(typeof(PlayersTavernEngine), nameof(PlayersTavernEngine.TryGetAvailablePoint))]
        [HarmonyPostfix]
        internal static void TryGetAvailablePoint_Postfix(PlayersTavernEngine __instance, long lock_by, bool __result)
        {
            Safely(() => SendGuestLock(__instance, lock_by, __result));
        }

        private static void SendGuestLock(PlayersTavernEngine engine, long lockBy, bool locked)
        {
            if (!locked || engine == null || lockBy <= 0L || engine.locks == null)
                return;
            if (!SceneWriteLive.IsGuestRun() || ObserverReplayMarks.ReplayCausedNow())
                return;

            SceneWriteNodeFrame frame = SceneWriteGuestLive.CurrentFrame();
            if (frame.Node == null || frame.Node.GetType() != typeof(FlowCanvas.Nodes.Flow_TavernEngineGetIdlePoint))
                return;

            // The native call has just locked exactly one row for this visitor on the guest's copy. That row is the point to send.
            foreach (PlayersTavernEngine.GDPointLock row in engine.locks)
            {
                if (row != null && row.locker_unique_id == lockBy)
                {
                    TavernIdleLockSend.Send(frame.Graph, frame.NodeIndex, row.num, lockBy);
                    return;
                }
            }
        }

        private static void Safely(Action action)
        {
            try
            {
                action();
            }
            catch (Exception)
            {
            }
        }
    }
}
