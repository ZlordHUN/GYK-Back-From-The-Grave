using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Pure ordering and lease rules shared by native AI and combat tests.</summary>
    internal static class MobTargetPolicy
    {
        internal const float LeaseSeconds = 3f;
        internal const float RefreshSeconds = 1f;
        internal const int MaximumTargets = 256;

        internal static bool Prefer(ulong candidate, float distanceSquared,
            ulong selected, float selectedDistanceSquared)
        {
            if (candidate == 0UL || float.IsNaN(distanceSquared) ||
                float.IsInfinity(distanceSquared) || distanceSquared < 0f)
                return false;
            return selected == 0UL || distanceSquared < selectedDistanceSquared ||
                (distanceSquared == selectedDistanceSquared && candidate < selected);
        }

        internal static bool HasLiveLease(float now, float receivedAt) =>
            !float.IsNaN(now) && !float.IsInfinity(now) &&
            now >= receivedAt && now - receivedAt < LeaseSeconds;

        // AI aim is not collision ownership. Native radial attacks/crossfire
        // may hit any current local owner; targeting changes and packet latency
        // must not grant immunity to a projectile already in flight.
        internal static bool AllowsDamage(ulong localActor, ulong victim,
            bool currentBinding, bool alive, bool sameZone) =>
            localActor != 0UL && victim == localActor && currentBinding && alive && sameZone;

        internal static bool AcceptsEnvelope(ulong sender, ulong currentHost,
            ulong lobby, ulong currentLobby, ulong epoch, ulong currentEpoch,
            long mobId, uint sequence, uint previousSequence, bool hasPrevious) =>
            sender != 0UL && sender == currentHost && lobby != 0UL &&
            lobby == currentLobby && epoch != 0UL && epoch == currentEpoch && mobId > 0L &&
            (!hasPrevious || sequence > previousSequence);
    }
}
