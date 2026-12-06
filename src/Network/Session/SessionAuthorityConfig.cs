using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop
{
    /// <summary>
    /// The host-authoritative values of the shared session settings for the
    /// current client session. The host publishes one canonical token; a client
    /// binds the values carried by that token after it validates, so the
    /// client's own multiplayer settings cannot change what the session does.
    /// Outside a bound client session every getter returns the local
    /// <see cref="ModConfig"/> value, which is the host's own authority when it
    /// hosts.
    /// <para>
    /// The fault-injection profiles stay local: the token carries only their
    /// fingerprint, not the profiles, so a client cannot adopt them. They are no
    /// longer part of admission; a developer who runs a fault experiment still
    /// configures both sides.
    /// </para>
    /// </summary>
    internal static class SessionAuthorityConfig
    {
        private sealed class Snapshot
        {
            internal bool Cheats;
            internal bool DlcRefugees;
            internal bool DlcSouls;
            internal bool DlcStories;
            internal bool HostAuthorityInteractions;
            internal bool JoinerProfilePersistence;
            internal bool LiveWgoStateSync;
            internal bool LiveWgoTransformSync;
            internal string HostAuthorityObjectIds;
        }

        private static Snapshot host;

        internal static bool HasHostSnapshot => host != null;

        /// <summary>
        /// True when the token carries every known shared setting with a legal
        /// value. Validation does not bind anything; invites and browser rows use
        /// it so their answer matches what admission will accept.
        /// </summary>
        internal static bool TryValidateHostToken(string token, out string error)
            => TryParse(token, out _, out error);

        /// <summary>
        /// Bind the host's canonical token for this client session. False, with
        /// a reason, when the token is absent, malformed or incomplete; the
        /// caller must refuse the join rather than run with local settings.
        /// </summary>
        internal static bool TryBindHost(string token, out string error)
        {
            if (!TryParse(token, out Snapshot snapshot, out error))
            {
                host = null;
                return false;
            }

            host = snapshot;
            return true;
        }

        private static bool TryParse(string token, out Snapshot snapshot,
            out string error)
        {
            snapshot = null;
            if (string.IsNullOrEmpty(token) ||
                !AuthorityConfigIdentity.TryNormalize(token, out string normalized))
            {
                error = "the host's shared session settings are unavailable or unrecognized";
                return false;
            }

            var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            string[] entries = normalized.Split(';');
            for (int i = 0; i < entries.Length; i++)
            {
                int equals = entries[i].IndexOf('=');
                if (equals <= 0)
                {
                    error = "the host's shared session settings are malformed";
                    return false;
                }

                string id = entries[i].Substring(0, equals);
                if (!values.TryGetValue(id, out List<string> list))
                {
                    list = new List<string>();
                    values[id] = list;
                }

                list.Add(entries[i].Substring(equals + 1));
            }

            if (!TryReadBool(values, AuthorityConfigIdentity.KeyCheats, out bool cheats) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyDlcRefugees, out bool dlcRefugees) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyDlcSouls, out bool dlcSouls) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyDlcStories, out bool dlcStories) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyHostAuthorityInteractions,
                    out bool hostAuthorityInteractions) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyJoinerProfilePersistence,
                    out bool joinerProfilePersistence) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyWgoStateSync,
                    out bool liveWgoStateSync) ||
                !TryReadBool(values, AuthorityConfigIdentity.KeyWgoTransformSync,
                    out bool liveWgoTransformSync) ||
                !HasExactlyOne(values, AuthorityConfigIdentity.KeyChaosDropRate) ||
                !HasExactlyOne(values, AuthorityConfigIdentity.KeyFaults))
            {
                error = "the host's shared session settings are incomplete";
                return false;
            }

            snapshot = new Snapshot
            {
                Cheats = cheats,
                DlcRefugees = dlcRefugees,
                DlcSouls = dlcSouls,
                DlcStories = dlcStories,
                HostAuthorityInteractions = hostAuthorityInteractions,
                JoinerProfilePersistence = joinerProfilePersistence,
                LiveWgoStateSync = liveWgoStateSync,
                LiveWgoTransformSync = liveWgoTransformSync,
                HostAuthorityObjectIds = ReadObjectIds(values)
            };
            error = string.Empty;
            return true;
        }

        internal static void Clear()
        {
            host = null;
        }

        internal static bool EnableCheats =>
            host != null ? host.Cheats : ModConfig.EnableCheats?.Value == true;

        internal static bool EnableDlcRefugees =>
            host != null ? host.DlcRefugees : ModConfig.EnableDLCRefugees?.Value == true;

        internal static bool EnableDlcSouls =>
            host != null ? host.DlcSouls : ModConfig.EnableDLCSouls?.Value == true;

        internal static bool EnableDlcStories =>
            host != null ? host.DlcStories : ModConfig.EnableDLCStories?.Value == true;

        internal static bool EnableHostAuthorityInteractions =>
            host != null ? host.HostAuthorityInteractions :
            ModConfig.EnableHostAuthorityInteractions?.Value == true;

        internal static bool EnableJoinerProfilePersistence =>
            host != null ? host.JoinerProfilePersistence :
            ModConfig.EnableJoinerProfilePersistence?.Value == true;

        internal static bool EnableLiveWgoStateSync =>
            host != null ? host.LiveWgoStateSync : ModConfig.EnableLiveWGOStateSync?.Value == true;

        internal static bool EnableLiveWgoTransformSync =>
            host != null ? host.LiveWgoTransformSync :
            ModConfig.EnableLiveWGOTransformSync?.Value == true;

        /// <summary>
        /// The host's effective authority object list, in the same raw form the
        /// gameplay parser consumes. No configured ids means the stock
        /// <c>graved_skull</c> fallback, exactly as an empty local entry does; an
        /// intentionally empty host list is returned as whitespace, which the
        /// parser treats as an empty list.
        /// </summary>
        internal static string HostAuthorityObjectIds
        {
            get
            {
                if (host == null)
                    return ModConfig.HostAuthorityObjectIds?.Value ?? string.Empty;
                return host.HostAuthorityObjectIds.Length == 0
                    ? " "
                    : host.HostAuthorityObjectIds;
            }
        }

        private static bool TryReadBool(Dictionary<string, List<string>> values,
            string id, out bool value)
        {
            value = false;
            if (!values.TryGetValue(id, out List<string> entries) || entries.Count != 1)
                return false;
            if (string.Equals(entries[0], "true", StringComparison.Ordinal))
            {
                value = true;
                return true;
            }

            return string.Equals(entries[0], "false", StringComparison.Ordinal);
        }

        private static bool HasExactlyOne(Dictionary<string, List<string>> values, string id)
            => values.TryGetValue(id, out List<string> entries) && entries.Count == 1;

        private static string ReadObjectIds(Dictionary<string, List<string>> values)
        {
            if (!values.TryGetValue(AuthorityConfigIdentity.KeyHostAuthorityIds,
                    out List<string> entries) || entries.Count == 0)
            {
                return string.Empty;
            }

            entries.Sort(StringComparer.Ordinal);
            var distinct = new List<string>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                if (i == 0 || !string.Equals(entries[i], entries[i - 1], StringComparison.Ordinal))
                    distinct.Add(entries[i]);
            }

            return string.Join(",", distinct.ToArray());
        }
    }
}
