using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    public static class OnlineZonePatches
    {
        // Ownership: this is the suppressing online-zone gate. It runs before local
        // co-op zone ownership and ZoneNavSync observers so remote proxy players do
        // not drive local zone scripts or navigation sync.
        [HarmonyPatch(typeof(GDZone), "OnTriggerEnter2D")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool GDZone_OnTriggerEnter2D_Prefix(
            Collider2D collision,
            out OnlineLocalActivityInvocation __state)
        {
            return TryBeginLocalZoneInvocation(collision, out __state);
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerExit2D")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool GDZone_OnTriggerExit2D_Prefix(
            Collider2D collision,
            out OnlineLocalActivityInvocation __state)
        {
            return TryBeginLocalZoneInvocation(collision, out __state);
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerEnter2D")]
        [HarmonyFinalizer]
        internal static System.Exception GDZone_OnTriggerEnter2D_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerExit2D")]
        [HarmonyFinalizer]
        internal static System.Exception GDZone_OnTriggerExit2D_Finalizer(
            System.Exception __exception,
            OnlineLocalActivityInvocation __state)
        {
            OnlineLocalActivityLease.EndInvocation(__state);
            return __exception;
        }

        private static bool TryBeginLocalZoneInvocation(
            Collider2D collision,
            out OnlineLocalActivityInvocation state)
        {
            state = null;
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            if (hasInvocation &&
                (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                 collision == null))
            {
                return false;
            }

            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (collision == null)
                return false;

            GameObject collisionObject = collision.gameObject;
            if (collisionObject == null)
                return false;
            Collider2D capturedCollision = collision;

            OnlineLocalActivityLease lease = null;
            bool capturedLocal = false;
            if (hasInvocation)
            {
                if (!OnlineLocalActivityLease.TryGetCurrentInvocation(
                        null, null, null, out lease))
                {
                    return false;
                }
            }
            else
            {
                // Capture the currently registered local actor before asking
                // Unity for the collision owner. A re-entrant/replaced collider
                // must not let that lookup choose the actor whose lease is made.
                WorldGameObject expectedLocalPlayer = MainGame.me?.player;
                if (expectedLocalPlayer != null)
                {
                    capturedLocal = OnlineLocalActivityLease.TryCapture(
                        onlineCoop, expectedLocalPlayer, null, null, out lease);
                }
            }

            WorldGameObject wgo = collisionObject.GetComponentInParent<WorldGameObject>();
            if (wgo == null || !wgo.is_player)
                return !hasInvocation;

            if (!capturedLocal && !hasInvocation)
                return false;

            if (wgo == null || !wgo.is_player ||
                !ReferenceEquals(wgo, lease.WorldObject) ||
                !lease.IsCurrent(wgo) || collision == null ||
                !ReferenceEquals(collision, capturedCollision) ||
                !ReferenceEquals(collision.gameObject, collisionObject) ||
                collisionObject == null ||
                !ReferenceEquals(
                    collisionObject.GetComponentInParent<WorldGameObject>(), wgo) ||
                !lease.IsCurrent(wgo))
            {
                return false;
            }

            state = OnlineLocalActivityLease.BeginInvocation(lease);
            return true;
        }
    }
}
