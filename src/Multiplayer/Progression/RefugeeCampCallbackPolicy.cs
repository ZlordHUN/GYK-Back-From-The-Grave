using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The camp's quality callback, RefugeesCampEngine.WorldZoneComputed (decompiled RefugeesCampEngine.cs:420), runs on
    /// every machine each time a zone's quality is computed. Its native body writes campaign state through
    /// UpdateRefugeeCampValues (the happiness value and the physical happiness items) and checks the paradise key quest.
    /// The camp is a host simulation (StateOwnershipPolicy, CampaignHostSimulationRule), so a member does not run that
    /// body. The host's run is the authoritative one, and members get its results through the camp and quest sync.
    /// </summary>
    internal static class RefugeeCampCallbackPolicy
    {
        /// <summary>The zone whose quality the camp reads (RefugeesCampEngine.cs:422).</summary>
        internal const string CampZoneId = "refugees_camp";

        /// <summary>The exact quality of the paradise achievement (RefugeesCampEngine.cs:426). Not a rounded or greater value.</summary>
        internal const float ParadiseQuality = 16f;

        /// <summary>
        /// True when this peer must skip the native callback body: a member of an online session. The host, and any state
        /// outside an online session, run it as native.
        /// </summary>
        internal static bool HoldsNativeBody(bool online, bool host)
            => online && !host;

        /// <summary>
        /// The paradise condition, read from the callback's own arguments and the camp's living flag. It does not run the
        /// item reconciliation, so it can be read on the host before or after the native body.
        /// </summary>
        internal static bool ParadiseHolds(string zoneId, bool campLiving, float quality)
            => zoneId == CampZoneId && campLiving && quality == ParadiseQuality;
    }

    /// <summary>
    /// The host's edge detector for the paradise start. <see cref="Observe"/> answers true once when the paradise condition
    /// first holds after it did not hold. A camp-zone evaluation where the condition does not hold re-arms it, so a quality
    /// that falls back below sixteen and returns starts the scene again. Evaluations of other zones never move it.
    /// <see cref="Reset"/> clears it when the camp starts, stops, initializes or is torn down, because the last evaluation
    /// before such a change says nothing about the first one after it.
    /// </summary>
    internal sealed class ParadiseStartLatch
    {
        private bool armed;

        internal bool IsArmed => armed;

        internal bool Observe(string zoneId, bool campLiving, float quality)
        {
            if (!string.Equals(zoneId, RefugeeCampCallbackPolicy.CampZoneId, StringComparison.Ordinal))
                return false;
            if (!RefugeeCampCallbackPolicy.ParadiseHolds(zoneId, campLiving, quality))
            {
                armed = false;
                return false;
            }
            if (armed)
                return false;
            armed = true;
            return true;
        }

        internal void Reset()
        {
            armed = false;
        }
    }
}
