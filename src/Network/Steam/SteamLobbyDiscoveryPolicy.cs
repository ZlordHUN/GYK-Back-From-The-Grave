using System;
using System.Globalization;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Browser-only checks. Advertised identities are untrusted discovery hints,
    /// never lobby ownership, membership, compatibility or gameplay authority.
    /// Actual ownership and admission are checked after Steam LobbyEnter.
    /// </summary>
    internal static class SteamLobbyDiscoveryPolicy
    {
        internal const int MaximumSearchResults = 50;

        internal static bool TryReadAdvertisedHost(string value, out CSteamID host)
        {
            host = CSteamID.Nil;
            if (string.IsNullOrEmpty(value) || value.Length > 20 ||
                !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out ulong raw))
                return false;

            var candidate = new CSteamID(raw);
            if (!candidate.IsValid() ||
                candidate.GetEUniverse() != EUniverse.k_EUniversePublic ||
                candidate.GetEAccountType() != EAccountType.k_EAccountTypeIndividual)
                return false;

            host = candidate;
            return true;
        }

        internal static bool IsVisible(
            LobbySearchMode mode, string visibility, bool isImmediateFriend)
        {
            bool isPublic = string.Equals(visibility, "Public", StringComparison.OrdinalIgnoreCase);
            bool isFriends = string.Equals(visibility, "Friends", StringComparison.OrdinalIgnoreCase);
            if (!isPublic && !isFriends)
                return false;

            switch (mode)
            {
                case LobbySearchMode.Public:
                    return isPublic;
                case LobbySearchMode.Friends:
                    return isImmediateFriend;
                case LobbySearchMode.Favorites:
                    return isPublic || isImmediateFriend;
                default:
                    return false;
            }
        }

        internal static bool HasOpenSlot(int members, int limit)
        {
            return limit >= 2 && limit <= 4 && members > 0 && members < limit;
        }

        /// <summary>
        /// Pre-join compatibility of an advertised row. This mirrors
        /// <c>SteamLobbyManager.TryValidateHostCompatibility</c> exactly so the
        /// browser hint can never disagree with the admission decision: the
        /// advertised product version is checked first and must be present and
        /// ordinally equal, then the protocol revision, then the installed game
        /// build, and finally the advertised host settings must be complete. The
        /// local settings are not compared: a client adopts the host's values.
        /// Advertised values are untrusted hints; admission re-validates the same
        /// fields after LobbyEnter.
        /// </summary>
        internal static AdvertisedCompatibility EvaluateCompatibility(
            string advertisedModVersion,
            string advertisedProtocolRevision,
            string advertisedGameBuild,
            string advertisedAuthorityConfig,
            string localModVersion,
            string localProtocolRevision,
            string localGameBuild,
            string localAuthorityConfig)
        {
            string version = (advertisedModVersion ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(version))
                return AdvertisedCompatibility.UnknownVersion;
            if (!string.Equals(
                    version,
                    localModVersion ?? string.Empty,
                    StringComparison.Ordinal))
            {
                return AdvertisedCompatibility.ProductMismatch;
            }

            string protocol =
                (advertisedProtocolRevision ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(protocol) ||
                !string.Equals(
                    protocol,
                    localProtocolRevision ?? string.Empty,
                    StringComparison.Ordinal))
            {
                return AdvertisedCompatibility.ProtocolMismatch;
            }

            if (!GameBuildIdentity.IsMatch(advertisedGameBuild, localGameBuild))
                return AdvertisedCompatibility.GameBuildMismatch;

            if (!SessionAuthorityConfig.TryValidateHostToken(
                    advertisedAuthorityConfig, out _))
            {
                return AdvertisedCompatibility.AuthorityConfigMismatch;
            }

            return AdvertisedCompatibility.Compatible;
        }

        /// <summary>Short row label; empty when the row is compatible.</summary>
        internal static string DescribeAdvertisedCompatibility(
            AdvertisedCompatibility compatibility)
        {
            switch (compatibility)
            {
                case AdvertisedCompatibility.UnknownVersion:
                    return "incompatible: older mod";
                case AdvertisedCompatibility.ProductMismatch:
                    return "incompatible: mod version";
                case AdvertisedCompatibility.ProtocolMismatch:
                    return "incompatible: protocol";
                case AdvertisedCompatibility.GameBuildMismatch:
                    return "incompatible: game build";
                case AdvertisedCompatibility.AuthorityConfigMismatch:
                    return "incompatible: host settings unavailable";
                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>Pre-join compatibility of one advertised browser row.</summary>
    public enum AdvertisedCompatibility
    {
        Compatible,
        UnknownVersion,
        ProductMismatch,
        ProtocolMismatch,
        GameBuildMismatch,
        AuthorityConfigMismatch
    }

    public enum LobbySearchMode
    {
        Friends,
        Public,
        Favorites
    }

    public class LobbySearchResult
    {
        public CSteamID LobbyID { get; set; }
        // An advertised browser hint. Must not be used to authorize a peer.
        public CSteamID HostSteamID { get; set; }
        public string HostName { get; set; }
        public string ModVersion { get; set; }
        public string ProtocolRevision { get; set; }
        public string GameBuild { get; set; }
        public string AuthorityConfig { get; set; }
        public string Status { get; set; }
        public string Visibility { get; set; }
        public int CurrentPlayers { get; set; }
        public int MaxPlayers { get; set; }
        public string DLCRequirements { get; set; }
    }
}
