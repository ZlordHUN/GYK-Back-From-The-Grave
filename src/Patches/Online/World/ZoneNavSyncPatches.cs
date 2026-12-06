using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class TeleportLockPatches
    {
        [HarmonyPatch(typeof(Item), "SetParam", new System.Type[] { typeof(string), typeof(float) })]
        [HarmonyPrefix]
        internal static void SetParam_Prefix(Item __instance, string param_name, float value)
        {
            if (param_name != "lock_tp" && param_name != "lock_tp_param") return;
            if (__instance != MainGame.me?.player?.data) return;
            // The one-exit door pass-through is not the lock changing: not sent.
            // Any other write replaces the lock the pass-through would put back.
            if (OnlineInteractionPatches.IsApplyingPassThroughLock) return;
            OnlineInteractionPatches.ForgetPassThroughLock();

            var sync = GraveyardKeeperCoop.Multiplayer.ZoneNavSync.Instance;
            if (sync == null) return;
            if (sync.IsApplyingRemoteTeleportLock) return;

            bool currentLocked = __instance.GetParam("lock_tp", 0f) > 0.5f;
            int currentLockParam = (int)__instance.GetParam("lock_tp_param", 0f);

            if (param_name == "lock_tp")
            {
                bool locked = value > 0.5f;
                if (locked == currentLocked) return;
                sync.SendTeleportLockEvent(locked, currentLockParam);
            }
            else if (param_name == "lock_tp_param")
            {
                int lockParam = (int)value;
                if (lockParam == currentLockParam) return;
                sync.SendTeleportLockEvent(currentLocked, lockParam);
            }
        }
    }

}
