using System.Collections.Generic;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        // Kept in a narrow partial so the movement sweep and the frame target
        // resolution can be executed directly by the source-linked drop
        // identity runtime tests.

        private const float DropPositionSyncIntervalSeconds = 0.2f;
        private const float DropPositionMoveDistance = 0.35f;
        private const int MaxDropPositionsPerTick = 16;

        private void BroadcastMovedDrops()
        {
            if (Time.realtimeSinceStartup - lastDropPositionSyncTime < DropPositionSyncIntervalSeconds)
                return;

            lastDropPositionSyncTime = Time.realtimeSinceStartup;
            if (!IsOnline)
                return;

            List<DropResGameObject> drops = DropsList.me?.drops;
            if (drops == null || drops.Count == 0)
                return;

            int sent = 0;
            var seen = new HashSet<int>();

            for (int i = 0; i < drops.Count && sent < MaxDropPositionsPerTick; i++)
            {
                DropResGameObject drop = drops[i];
                if (drop == null || drop.is_collected || drop.res == null || drop.res.IsEmpty() || drop.res.is_tech_point)
                    continue;
                if (IsFloorOwnedDrop(drop))
                    continue;

                int instanceId = drop.GetInstanceID();
                seen.Add(instanceId);
                Vector3 pos = GetDropPosition(drop);
                if (!lastDropPositions.TryGetValue(instanceId, out Vector3 previous))
                {
                    lastDropPositions[instanceId] = pos;
                    continue;
                }

                if (!DropPositionSyncPolicy.MovedSince(pos.x, pos.y, pos.z,
                        previous.x, previous.y, previous.z, DropPositionMoveDistance))
                    continue;

                lastDropPositions[instanceId] = pos;
                string netId = EnsureDropNetId(drop);
                if (!IsValidDropNetId(netId))
                    continue;
                SendDropPositionEvent(netId, drop.res.id ?? string.Empty, drop.res.value, pos);
                sent++;
            }

            if (lastDropPositions.Count > seen.Count + 16)
            {
                var stale = new List<int>();
                foreach (var pair in lastDropPositions)
                {
                    if (!seen.Contains(pair.Key))
                        stale.Add(pair.Key);
                }

                for (int i = 0; i < stale.Count; i++)
                    lastDropPositions.Remove(stale[i]);
            }
        }

        // The one drop a movement or collect frame may act on, by the rule in
        // DropFrameTargetAdmission. A named id is read from this lifetime's
        // own registry, so it can only be the instance its create registered,
        // never a same-item neighbour.
        private DropResGameObject ResolveDrop(string netId, string itemId, int value, Vector3 pos)
        {
            if (!EnsureDropIdentityLifetimeCurrent())
                return null;
            bool namesAnId = !string.IsNullOrEmpty(netId);
            bool floorOwned = IsFloorDropNetId(netId);
            bool retired = namesAnId && removedDropNetIds.Contains(netId);
            DropResGameObject bound = null;
            bool boundDropUsable = false;
            if (namesAnId && !floorOwned && !retired &&
                dropsByNetId.TryGetValue(netId, out DropResGameObject tracked))
            {
                bound = tracked;
                // A known but unusable binding is stale: it stays as an
                // identity tombstone for this session, never a redirect.
                boundDropUsable = IsUsableDrop(tracked);
            }

            switch (DropFrameTargetAdmission.Decide(
                namesAnId, floorOwned, retired, bound != null, boundDropUsable))
            {
                case DropFrameTargetVerdict.Exact:
                    return bound;
                case DropFrameTargetVerdict.Refuse:
                    return null;
            }

            DropResGameObject fallback = FindMatchingDrop(
                itemId,
                value,
                pos,
                GetDropMatchDistance(itemId, DropFallbackMatchDistance));
            if (fallback != null)
                RegisterDrop(netId, fallback);

            return fallback;
        }

        // A movement frame that names an id this machine has no drop for (its
        // create is still in flight, or the id is retired) is dropped by
        // ResolveDrop. That is ordinary, but it is still a peer-controlled
        // stream: at most this many lines while sync is on, so a live session
        // can show whether it happens and a peer cannot flood the log. An
        // observer only; no outcome reads the count.
        private const int MaxRefusedDropMovementWarnings = 16;
        private int refusedDropMovementWarnings;

        // The one line a refused named movement frame may leave. A frame that
        // was answered, or one that names no id (the legacy approximate match),
        // logs nothing.
        private void LogRefusedDropMovement(
            CSteamID sender, string netId, string itemId, DropResGameObject resolved)
        {
            if (resolved != null || string.IsNullOrEmpty(netId) ||
                refusedDropMovementWarnings >= MaxRefusedDropMovementWarnings)
                return;
            refusedDropMovementWarnings++;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Dropped DropPosition from {sender} for a drop this machine has no drop for " +
                $"(net_id='{netId}', item='{itemId}')");
        }

        private void ResetDropMovementWarnings() => refusedDropMovementWarnings = 0;
    }

    /// <summary>What the drop id of a movement or collect frame names on this machine.</summary>
    internal enum DropFrameTargetVerdict : byte
    {
        /// <summary>
        /// No drop. The id names a drop this machine does not have, or no
        /// longer has. The zero value, so an unset verdict never names one.
        /// </summary>
        Refuse = 0,

        /// <summary>The one drop the id is bound to, exactly.</summary>
        Exact = 1,

        /// <summary>A frame that names no id: the approximate match it always had.</summary>
        Approximate = 2
    }

    /// <summary>
    /// Pure rule for the drop a movement or collect frame (combat sub-types 8
    /// and 3) may act on. A frame that names an id resolves that id exactly or
    /// not at all: an id this machine has never seen (its create is still in
    /// flight) and an id it has retired name no drop here. The nearest drop
    /// with the same item lying near the frame's position is a different drop,
    /// often another player's, so it is never taken in its place. Only a frame
    /// that names no id keeps the approximate match.
    /// </summary>
    internal static class DropFrameTargetAdmission
    {
        internal static DropFrameTargetVerdict Decide(
            bool namesAnId,
            bool floorOwned,
            bool retired,
            bool bound,
            bool boundDropUsable)
        {
            if (!namesAnId)
                return DropFrameTargetVerdict.Approximate;
            if (floorOwned || retired || !bound)
                return DropFrameTargetVerdict.Refuse;
            return boundDropUsable
                ? DropFrameTargetVerdict.Exact
                : DropFrameTargetVerdict.Refuse;
        }
    }

    /// <summary>
    /// Pure rule of the movement sweep's threshold. A drop is announced when
    /// it lies at least <paramref name="maxDistance"/> from the position last
    /// recorded for it; a drop still at that position, a replica that was just
    /// placed there, is not.
    /// </summary>
    internal static class DropPositionSyncPolicy
    {
        internal static bool MovedSince(
            float ax, float ay, float az,
            float bx, float by, float bz,
            float maxDistance)
        {
            float dx = ax - bx;
            float dy = ay - by;
            float dz = az - bz;
            return dx * dx + dy * dy + dz * dz >= maxDistance * maxDistance;
        }
    }
}
