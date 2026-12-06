using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared receiver-side rules for single-value WGO combat effects (hit
    /// reactions, death presentation) on the combat channel. Unlike batched
    /// field updates, an effect re-runs a vanilla presentation path, so
    /// admission covers both the target's state and the effect parameter's
    /// domain. Senders and receivers use the same bounds so a value this
    /// build can produce always passes the gate on the other side.
    /// </summary>
    internal static class WgoEffectAdmissionPolicy
    {
        // Damage direction is degrees, not radians: vanilla callers derive it
        // as Mathf.Atan2(y, x) * 57.29578f, whose extreme float(pi) product
        // rounds to exactly 180, and the FlowCanvas damage node only ever
        // emits -90/0/90/180. The bound keeps one degree of slack on top of
        // that compass domain so producer-side float drift across atan2
        // implementations can never reject a legitimate direction.
        internal const float MaxDamageDirectionDegrees = 181f;

        // Hit reactions, death animations, and death handling may only land
        // on existing, living, non-player WGOs. A player belongs to the
        // CharacterBody path, and a late effect must never override a dying
        // WGO's presentation or re-register HP bars for a corpse.
        internal static bool AllowsEffectApplication(bool found, bool isPlayer, bool isDead) =>
            found && !isPlayer && !isDead;

        // The dying presentation, and the dead flag that goes with it, belong
        // only to objects the game itself lets die that way. In
        // WorldGameObject.DoPreZeroHPActivity a living non-player object that
        // is not a Default-type object and whose animator has a "do_dying"
        // trigger plays it and is marked dead; any other object reaching zero
        // health goes straight to its zero-health activity, is replaced or
        // destroyed, and is never marked dead. A receiver installs the host's
        // replacement on the same object without clearing the flag, so
        // marking such an object dead would leave its replacement frozen.
        internal static bool UsesDyingPresentation(bool isDefaultType, bool hasDyingTrigger) =>
            !isDefaultType && hasDyingTrigger;

        // The damage direction must be finite and inside the vanilla
        // atan2-derived domain before it reaches the animator's
        // was_damaged_direction float. Legal values pass through unchanged:
        // vanilla snaps to compass quarters itself, and re-snapping here
        // would fight that. net46 has no float.IsFinite, so test both.
        internal static bool TryNormalizeDamageDirection(float value, out float normalized)
        {
            normalized = 0f;
            if (float.IsNaN(value) || float.IsInfinity(value))
                return false;

            if (value > MaxDamageDirectionDegrees || value < -MaxDamageDirectionDegrees)
                return false;

            normalized = value;
            return true;
        }
    }
}
