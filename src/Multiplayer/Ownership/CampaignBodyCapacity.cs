using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Repairs the campaign minimum of the mixed body_max scalar without
    /// replacing the locally derived buff contribution.
    /// </summary>
    internal static class CampaignBodyCapacity
    {
        private const double MaximumMagnitude = 1000000000d;

        public static bool TryApplyMinimum(
            float currentValue,
            float personalOverlay,
            float minimum,
            out float result)
        {
            result = currentValue;
            if (!IsBounded(currentValue) || !IsBounded(personalOverlay) ||
                !IsBounded(minimum) || minimum < 0f ||
                minimum != Math.Truncate(minimum))
            {
                return false;
            }

            double residual = (double)currentValue - personalOverlay;
            if (!IsBounded(residual))
                return false;

            double repaired = Math.Max(residual, minimum) + personalOverlay;
            if (!IsBounded(repaired))
                return false;

            float rounded = (float)repaired;
            double roundedResidual = (double)rounded - personalOverlay;
            // Rounding near the float limit must not create a value that fails
            // its next reconciliation or drops below the campaign minimum.
            if (!IsBounded(roundedResidual) || roundedResidual < minimum)
                return false;

            result = rounded;
            return true;
        }

        private static bool IsBounded(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) &&
                   Math.Abs(value) <= MaximumMagnitude;
        }
    }
}
