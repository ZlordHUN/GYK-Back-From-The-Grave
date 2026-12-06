using System;
using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    // OnlineZonePatches admits the exact local actor first, and local co-op
    // records its marker before this last known native-entry fence. Preserve
    // ordinary native transitions, but close a player call whose lease became
    // stale in an earlier Harmony observer.
    [HarmonyPatch]
    internal static class LocalGDZoneTransitionPatches
    {
        private sealed class ZoneAdmissionProof
        {
            private readonly Collider2D collision;
            private readonly OnlineCoopManager manager;
            private readonly bool onlineEnabledAtEntry;
            private readonly OnlineLocalActivityLease lease;
            private readonly WorldGameObject expectedPlayer;
            private bool evaluated;
            private bool passed;
            private bool collisionProofRequired;
            private Collider2D capturedCollision;
            private GameObject collisionObject;
            private WorldGameObject collisionOwner;
            private WorldGameObject localPlayer;

            internal ZoneAdmissionProof(
                Collider2D collision,
                OnlineCoopManager manager,
                bool onlineEnabledAtEntry,
                OnlineLocalActivityLease lease,
                WorldGameObject expectedPlayer)
            {
                this.collision = collision;
                this.manager = manager;
                this.onlineEnabledAtEntry = onlineEnabledAtEntry;
                this.lease = lease;
                this.expectedPlayer = expectedPlayer;
            }

            internal bool IsCurrent()
            {
                if (evaluated)
                    return passed && ClosePinnedProof();

                evaluated = true;
                passed = CaptureAndCloseProof();
                return passed;
            }

            private bool EntryModeIsCurrent()
            {
                OnlineCoopManager current = OnlineCoopManager.Instance;
                return ReferenceEquals(current, manager) &&
                    (manager == null
                        ? !onlineEnabledAtEntry
                        : manager.IsOnlineCoopEnabled == onlineEnabledAtEntry);
            }

            private bool LeaseIsCurrent()
            {
                if (lease == null)
                    return expectedPlayer == null;

                return expectedPlayer != null &&
                    ReferenceEquals(MainGame.me?.player, expectedPlayer) &&
                    lease.IsCurrent(expectedPlayer);
            }

            private bool CaptureAndCloseProof()
            {
                if (!EntryModeIsCurrent() || !LeaseIsCurrent())
                    return false;

                // Offline native transitions retain their ordinary pass-through.
                // The manager/mode pin closes an offline-to-online re-entrant switch.
                if (!onlineEnabledAtEntry && lease == null)
                    return EntryModeIsCurrent();

                // Only a managed null collider has no Unity wrapper to validate.
                // A captured/destroyed collider fails closed.
                if (ReferenceEquals(collision, null))
                    return lease == null && EntryModeIsCurrent();
                if (collision == null)
                    return false;

                localPlayer = MainGame.me?.player;
                if (lease != null && !ReferenceEquals(localPlayer, expectedPlayer))
                    return false;

                capturedCollision = collision;
                collisionObject = collision.gameObject;
                if (collisionObject == null || !LeaseIsCurrent())
                    return false;

                collisionOwner = collisionObject
                    .GetComponentInParent<WorldGameObject>();
                if (!LeaseIsCurrent())
                    return false;

                if (lease != null)
                {
                    if (collisionOwner == null || !collisionOwner.is_player ||
                        !ReferenceEquals(collisionOwner, expectedPlayer))
                    {
                        return false;
                    }
                }
                else if (collisionOwner != null && collisionOwner.is_player)
                {
                    // Online player collisions need the upstream exact-local
                    // invocation; ordinary nonplayer collisions remain native.
                    return false;
                }

                collisionProofRequired = true;
                return ClosePinnedProof();
            }

            private bool ClosePinnedProof()
            {
                if (!EntryModeIsCurrent() || !LeaseIsCurrent())
                    return false;

                if (!collisionProofRequired)
                    return true;

                if (!ReferenceEquals(collision, capturedCollision) || collision == null ||
                    !ReferenceEquals(MainGame.me?.player, localPlayer) ||
                    !ReferenceEquals(collision.gameObject, collisionObject) ||
                    !LeaseIsCurrent())
                {
                    return false;
                }

                WorldGameObject currentOwner = collisionObject
                    .GetComponentInParent<WorldGameObject>();
                if (!ReferenceEquals(currentOwner, collisionOwner) ||
                    !LeaseIsCurrent())
                {
                    return false;
                }

                // The passive context fence follows the final callback-capable
                // owner lookup; close against the captured owner, never a successor.
                return EntryModeIsCurrent() && LeaseIsCurrent();
            }
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerEnter2D")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        internal static bool Enter_Prefix(GDZone __instance, Collider2D collision,
            out ZoneNavSync.LocalGDZoneTransition __state,
            bool __runOriginal)
        {
            return CaptureIfAdmitted(
                __instance, collision, true, __runOriginal, out __state);
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerEnter2D")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        internal static void Enter_Postfix(ZoneNavSync.LocalGDZoneTransition __state, bool __runOriginal) =>
            ZoneNavSync.CompleteLocalGDZoneTransition(__state, __runOriginal);

        [HarmonyPatch(typeof(GDZone), "OnTriggerExit2D")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        internal static bool Exit_Prefix(GDZone __instance, Collider2D collision,
            out ZoneNavSync.LocalGDZoneTransition __state,
            bool __runOriginal)
        {
            return CaptureIfAdmitted(
                __instance, collision, false, __runOriginal, out __state);
        }

        [HarmonyPatch(typeof(GDZone), "OnTriggerExit2D")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        internal static void Exit_Postfix(ZoneNavSync.LocalGDZoneTransition __state, bool __runOriginal) =>
            ZoneNavSync.CompleteLocalGDZoneTransition(__state, __runOriginal);

        private static bool CaptureIfAdmitted(
            GDZone zone,
            Collider2D collision,
            bool entering,
            bool runOriginal,
            out ZoneNavSync.LocalGDZoneTransition state)
        {
            state = null;
            if (!runOriginal)
            {
                // Earlier prefixes already refused the call. Harmony still
                // invokes this observer, but it must not revive native behavior.
                return true;
            }

            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            bool hasInvocation = OnlineLocalActivityLease.HasCurrentInvocation;
            bool onlineEnabledAtEntry = onlineCoop != null &&
                onlineCoop.IsOnlineCoopEnabled;
            OnlineLocalActivityLease lease = null;
            WorldGameObject expectedPlayer = null;
            if (hasInvocation)
            {
                if (!onlineEnabledAtEntry || collision == null ||
                    !OnlineLocalActivityLease.TryGetCurrentInvocation(
                        null, null, null, out lease))
                {
                    return false;
                }

                expectedPlayer = lease.WorldObject;
            }

            var proof = new ZoneAdmissionProof(
                collision, onlineCoop, onlineEnabledAtEntry, lease, expectedPlayer);
            state = ZoneNavSync.CaptureLocalGDZoneTransition(
                zone, collision, entering, proof.IsCurrent, out bool allowOriginal);
            return allowOriginal;
        }
    }
}
