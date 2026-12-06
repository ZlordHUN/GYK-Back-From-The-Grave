using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class OnlineInteractionPatches
    {
        // The teleport lock (lock_tp) follows the shared story: when one player
        // leaves the house, lock_tps locks the doors for everyone ("Not yet...").
        // A player still inside would be trapped, so an inside door lets the
        // player out once: the lock is lifted for that one exit and put back
        // when the exit teleport finishes. The house door outside then answers
        // "Not yet..." like it does for the player who left first.
        //
        // Neither write is the lock changing, so neither is sent to the other
        // players. Any other write to the lock (a story script, a lock from the
        // other players) replaces the remembered lock, so nothing is put back.
        private const float PassThroughRestoreWindowSeconds = 15f;

        private static bool applyingPassThroughLock;
        private static bool passThroughRestorePending;
        private static float passThroughLockTp;
        private static float passThroughLockParam;
        private static float passThroughRestoreUntil;
        private static string passThroughDoor;

        internal static bool IsApplyingPassThroughLock => applyingPassThroughLock;

        /// <summary>
        /// Something other than the pass-through wrote the local player's lock:
        /// that value stands and the remembered lock is not put back.
        /// </summary>
        internal static void ForgetPassThroughLock()
        {
            if (!passThroughRestorePending)
                return;
            passThroughRestorePending = false;
            CoopMod.Logger.LogInfo(
                $"[OnlineInteraction] The teleport lock changed after leaving through '{passThroughDoor}'; the new lock stands");
        }

        private static void LiftTeleportLockForExit(Item playerData, string door)
        {
            float lockTp = playerData.GetParam("lock_tp", 0f);
            float lockParam = playerData.GetParam("lock_tp_param", 0f);
            WritePassThroughLock(playerData, 0f, 0f);
            passThroughLockTp = lockTp;
            passThroughLockParam = lockParam;
            passThroughDoor = door ?? string.Empty;
            passThroughRestoreUntil = Time.realtimeSinceStartup + PassThroughRestoreWindowSeconds;
            passThroughRestorePending = true;
            CoopMod.Logger.LogInfo(
                $"[OnlineInteraction] Lifted the teleport lock for one exit through '{passThroughDoor}'; it is put back after the exit");
        }

        private static void RestorePassThroughTeleportLock(string when)
        {
            if (!passThroughRestorePending)
                return;
            passThroughRestorePending = false;
            if (Time.realtimeSinceStartup > passThroughRestoreUntil)
                return;

            Item playerData = MainGame.me?.player?.data;
            if (playerData == null || playerData.GetParam("lock_tp", 0f) > 0.5f)
                return;

            WritePassThroughLock(playerData, passThroughLockTp, passThroughLockParam);
            CoopMod.Logger.LogInfo(
                $"[OnlineInteraction] Put the teleport lock back {when} through '{passThroughDoor}' " +
                $"(lock_tp={passThroughLockTp}, param={passThroughLockParam})");
        }

        private static void WritePassThroughLock(Item playerData, float lockTp, float lockParam)
        {
            // Only this machine's own player is let through or locked again.
            if (!IsLocalPlayerData(playerData))
                return;
            applyingPassThroughLock = true;
            try
            {
                playerData.SetParam("lock_tp", lockTp);
                playerData.SetParam("lock_tp_param", lockParam);
            }
            finally
            {
                applyingPassThroughLock = false;
            }
        }

        private static bool IsLocalPlayerData(Item playerData)
        {
            WorldGameObject player = MainGame.me?.player;
            return playerData != null && player != null && ReferenceEquals(player.data, playerData);
        }

        /// <summary>
        /// The exit teleport of the local player: the lock goes back on before the
        /// door's flow continues, so the flow's own later lock writes still win.
        /// Every TeleportWithFade overload ends in this one.
        /// </summary>
        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.TeleportWithFade),
            new System.Type[] { typeof(Vector2), typeof(GJCommons.VoidDelegate), typeof(GJCommons.VoidDelegate) })]
        [HarmonyPrefix]
        public static void TeleportWithFade_Prefix(
            BaseCharacterComponent __instance,
            ref GJCommons.VoidDelegate finished_delegate)
        {
            if (!passThroughRestorePending || __instance == null ||
                __instance != MainGame.me?.player_char)
                return;

            GJCommons.VoidDelegate continuation = finished_delegate;
            finished_delegate = () =>
            {
                RestorePassThroughTeleportLock("after leaving");
                continuation?.Invoke();
            };
        }
    }
}
