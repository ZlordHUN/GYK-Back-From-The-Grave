using System;
using System.Collections.Generic;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Native-target operations shared by SpawnSync receivers. A binding pins the
    /// same WGO reference and native identity across callbacks that can re-enter
    /// the world.
    /// </summary>
    internal static class SpawnSyncNativeTargetPolicy
    {
        internal static bool TryResolveInteractionOptionsTarget(
            long uniqueId,
            string objId,
            string customTag,
            out WorldGameObject target,
            out NativeWgoIdResolver.Binding binding)
        {
            return NativeWgoIdResolver.TryResolveExact(
                uniqueId, objId, customTag, out target, out binding);
        }

        internal static bool TryResolveFlowPlacementTarget(
            long uniqueId,
            string objId,
            string customTag,
            out WorldGameObject target,
            out NativeWgoIdResolver.Binding binding)
        {
            return NativeWgoIdResolver.TryResolveExact(
                uniqueId, objId, customTag, out target, out binding);
        }

        internal static bool IsCurrent(
            NativeWgoIdResolver.Binding binding,
            WorldGameObject target)
        {
            return NativeWgoIdResolver.IsCurrentTarget(binding, target);
        }

        internal static bool ApplyInteractionOptions(
            WorldGameObject target,
            ref NativeWgoIdResolver.Binding binding,
            List<string> events)
        {
            if (!Refresh(ref binding, target)) return false;

            target.custom_interaction_events = events == null
                ? new List<string>()
                : new List<string>(events);
            if (!Refresh(ref binding, target)) return false;

            target.RedrawBubble(null);
            return Refresh(ref binding, target);
        }

        internal static bool ApplyFlowPlacement(
            WorldGameObject target,
            ref NativeWgoIdResolver.Binding binding,
            GDPoint gdPoint,
            bool active,
            Func<WorldGameObject, GDPoint, bool> observeStockArrival,
            Action<WorldGameObject> confirmStockPlacement,
            Action<WorldGameObject, Vector3> acceptNpcVisual,
            Action<WorldGameObject, Vector3> acceptTransformVisual,
            Func<bool> operationIsCurrent = null)
        {
            if (!Refresh(ref binding, target, operationIsCurrent) || gdPoint == null) return false;
            Vector3 destination = gdPoint.transform.position;
            target.transform.position = destination;
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            target.RefreshPositionCache();
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            target.gameObject.SetActive(active);
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            target.OnCameToGDPoint(gdPoint);
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;

            bool reachedStock = observeStockArrival != null &&
                observeStockArrival(target, gdPoint);
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            if (reachedStock)
            {
                confirmStockPlacement?.Invoke(target);
                if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            }

            ChunkedGameObject chunk = target.GetComponent<ChunkedGameObject>();
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            if (chunk != null)
            {
                // Flow_GoTo normally releases this in its local completion
                // callback. Observers do not run that callback, so a client-owned
                // route otherwise leaves the host NPC permanently chunk-active.
                // An interrupted route also leaves that flag set. The canonical
                // placement replaces the movement either way.
                chunk.active_now_because_of_movement = false;
                if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            }
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            chunk?.RecalculateChunk();
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            acceptNpcVisual?.Invoke(target, destination);
            if (!Refresh(ref binding, target, operationIsCurrent)) return false;
            acceptTransformVisual?.Invoke(target, destination);
            return Refresh(ref binding, target, operationIsCurrent);
        }

        private static bool Refresh(
            ref NativeWgoIdResolver.Binding binding,
            WorldGameObject target,
            Func<bool> operationIsCurrent = null)
        {
            if ((operationIsCurrent != null && !operationIsCurrent()) ||
                !NativeWgoIdResolver.TryRefreshBinding(
                    binding, out NativeWgoIdResolver.Binding current) ||
                !System.Object.ReferenceEquals(current.Target, target))
                return false;
            binding = current;
            return operationIsCurrent == null || operationIsCurrent();
        }
    }
}
