using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The developer fault-injection settings as players compare them: one
    /// profile per fault channel and a seed. A fault changes what every player
    /// sees, so all players of a session must run the same settings, and they
    /// belong to the shared-settings identity. Their text is too long for that
    /// identity, so it carries a fingerprint instead: "off" when every profile is
    /// the default, otherwise eight lowercase hex digits of a 32-bit FNV-1a hash
    /// over the three canonical profiles and the seed. Free of Unity and Steam.
    /// </summary>
    internal sealed class NetworkFaultSettings
    {
        internal const string Off = "off";
        internal const int FingerprintHexDigits = 8;

        private NetworkFaultSettings(NetworkFaultProfile unreliable,
            NetworkFaultProfile reliableControl, NetworkFaultProfile bulk, int seed)
        {
            Unreliable = unreliable;
            ReliableControl = reliableControl;
            Bulk = bulk;
            Seed = seed;
            IsActive = !unreliable.IsDefault || !reliableControl.IsDefault || !bulk.IsDefault;
            Fingerprint = IsActive ? ComputeFingerprint() : Off;
        }

        internal NetworkFaultProfile Unreliable { get; }
        internal NetworkFaultProfile ReliableControl { get; }
        internal NetworkFaultProfile Bulk { get; }
        internal int Seed { get; }

        /// <summary>False when every profile is the default: nothing is injected.</summary>
        internal bool IsActive { get; }

        /// <summary>What the shared-settings identity carries for these settings.</summary>
        internal string Fingerprint { get; }

        /// <summary>
        /// Reads the three profiles (an empty text is the default profile) and the
        /// seed. A profile that cannot be read refuses the whole set, naming the
        /// channel and its setting, so a mistyped setting never runs as something
        /// else.
        /// </summary>
        internal static bool TryParse(string unreliable, string reliableControl, string bulk, int seed,
            out NetworkFaultSettings settings, out string error)
        {
            settings = null;
            error = string.Empty;
            if (!NetworkFaultProfile.TryParse(unreliable ?? string.Empty, out NetworkFaultProfile u))
            {
                error = "the unreliable fault profile (Debug/NetworkFaultUnreliable) cannot be read";
                return false;
            }
            if (!NetworkFaultProfile.TryParse(reliableControl ?? string.Empty, out NetworkFaultProfile r))
            {
                error = "the reliable fault profile (Debug/NetworkFaultReliable) cannot be read";
                return false;
            }
            if (!NetworkFaultProfile.TryParse(bulk ?? string.Empty, out NetworkFaultProfile b))
            {
                error = "the bulk fault profile (Debug/NetworkFaultBulk) cannot be read";
                return false;
            }
            settings = new NetworkFaultSettings(u, r, b, seed);
            return true;
        }

        /// <summary>
        /// The plan this player runs for one session, or null when nothing is
        /// injected. Its streams start from the shared seed mixed with this
        /// player's Steam ID, so two players with the same settings do not lose
        /// the same packets, and every session of the same player replays the
        /// same faults.
        /// </summary>
        internal NetworkFaultPlan CreatePlan(ulong localSteamId)
        {
            if (!IsActive)
                return null;
            return new NetworkFaultPlan(
                NetworkFaultPlan.DeriveSeed(unchecked((ulong)(uint)Seed), localSteamId, 0UL),
                Unreliable, ReliableControl, Bulk);
        }

        /// <summary>
        /// The plan for Steam's own reliable sends, or null when it would inject
        /// nothing. Steam delivers those exactly once and in order, so only the
        /// faults such a stream can show are kept: refusal, delay and the
        /// bandwidth limit of the reliable-control and bulk profiles. Its streams
        /// are seeded apart from the datagram plan's.
        /// </summary>
        internal NetworkFaultPlan CreateSteamReliablePlan(ulong localSteamId)
        {
            NetworkFaultProfile reliable = OrderedLossless(ReliableControl);
            NetworkFaultProfile bulk = OrderedLossless(Bulk);
            if (reliable.IsDefault && bulk.IsDefault)
                return null;
            return new NetworkFaultPlan(
                NetworkFaultPlan.DeriveSeed(unchecked((ulong)(uint)Seed), localSteamId, SteamReliableStream),
                default(NetworkFaultProfile), reliable, bulk);
        }

        // The second node id of the reliable plan's seed; the datagram plan uses zero.
        private const ulong SteamReliableStream = 1UL;

        private static NetworkFaultProfile OrderedLossless(NetworkFaultProfile profile)
        {
            profile.Loss = 0f;
            profile.Duplicate = 0f;
            profile.Reorder = 0f;
            profile.Corrupt = 0f;
            return profile;
        }

        /// <summary>The text the fingerprint is computed over; one line, for a log.</summary>
        internal string Describe() =>
            "unreliable=[" + Unreliable.ToCanonicalString() + "] reliable=[" +
            ReliableControl.ToCanonicalString() + "] bulk=[" + Bulk.ToCanonicalString() +
            "] seed=" + Seed.ToString(CultureInfo.InvariantCulture);

        private string ComputeFingerprint()
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            uint hash = offsetBasis;
            foreach (byte value in Encoding.UTF8.GetBytes(Describe()))
            {
                hash ^= value;
                hash = unchecked(hash * prime);
            }
            return hash.ToString("x8", CultureInfo.InvariantCulture);
        }
    }
}
