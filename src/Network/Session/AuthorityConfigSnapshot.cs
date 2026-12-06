using System;
using System.Collections.Generic;
using System.Globalization;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop
{
    /// <summary>
    /// Builds this peer's host-authoritative session-configuration token from the
    /// bound configuration and caches it for the current hosted lobby.
    ///
    /// The value is taken once per hosted session on purpose: the host publishes
    /// it in lobby data when the lobby is created. A joining client validates that
    /// the token is complete and adopts it through <see cref="SessionAuthorityConfig"/>
    /// instead of comparing it with its own settings. Settings remain user-owned:
    /// the host changing one closes the hosted session instead of reverting or
    /// persisting over the edit. Outside a session the token is always read live.
    ///
    /// An unbound configuration, an unencodable entry or a list longer than the
    /// wire bound yields an empty token. The host then advertises no usable
    /// configuration, so admission fails closed rather than letting a client run
    /// with its own values.
    /// </summary>
    public static class AuthorityConfigSnapshot
    {
        private static string cachedToken;
        private static bool warnedUnavailable;
        private static string warnedFaultError;
        private static readonly List<Action> unsubscribe = new List<Action>();
        private static Action configurationChanged;

        /// <summary>
        /// The canonical token for this build's shared settings, or an empty
        /// string when the configuration cannot be read. Only an active session
        /// is cached until <see cref="Invalidate"/>; browsing always reads live.
        /// </summary>
        public static string LocalToken
        {
            get
            {
                if (cachedToken != null)
                    return cachedToken;
                return TryBuild(out string token) ? token : string.Empty;
            }
        }

        /// <summary>
        /// Drops the cached snapshot. Called on lobby create and leave so the next
        /// session re-reads the configuration.
        /// </summary>
        public static void Invalidate()
        {
            configurationChanged = null;
            for (int i = 0; i < unsubscribe.Count; i++)
                unsubscribe[i]();
            unsubscribe.Clear();
            cachedToken = null;
            SessionAuthorityConfig.Clear();
        }

        public static bool TryBeginSession(Action onConfigurationChanged)
        {
            Invalidate();
            if (onConfigurationChanged == null || !TryBuild(out string token))
                return false;

            cachedToken = token;
            configurationChanged = onConfigurationChanged;
            Observe(ModConfig.EnableCheats);
            Observe(ModConfig.EnableDLCRefugees);
            Observe(ModConfig.EnableDLCSouls);
            Observe(ModConfig.EnableDLCStories);
            Observe(ModConfig.EnableHostAuthorityInteractions);
            Observe(ModConfig.EnableJoinerProfilePersistence);
            Observe(ModConfig.EnableLiveWGOStateSync);
            Observe(ModConfig.EnableLiveWGOTransformSync);
            Observe(ModConfig.HostAuthorityObjectIds);
            Observe(ModConfig.ReliableChannelChaosDropRate);
            Observe(ModConfig.NetworkFaultUnreliable);
            Observe(ModConfig.NetworkFaultReliable);
            Observe(ModConfig.NetworkFaultBulk);
            Observe(ModConfig.NetworkFaultSeed);
            return true;
        }

        private static void Observe<T>(BepInEx.Configuration.ConfigEntry<T> entry)
        {
            EventHandler changed = (sender, args) =>
            {
                if (configurationChanged == null ||
                    (TryBuild(out string current) &&
                     string.Equals(current, cachedToken, StringComparison.Ordinal)))
                    return;

                Action notify = configurationChanged;
                // Retire before notifying: teardown may itself inspect settings.
                Invalidate();
                notify();
            };
            entry.SettingChanged += changed;
            unsubscribe.Add(() => entry.SettingChanged -= changed);
        }

        /// <summary>
        /// Reads the shared settings and encodes them, without caching. False when
        /// any entry is unbound, out of range for the wire grammar, or the result
        /// would not round-trip through the strict decoder.
        /// </summary>
        public static bool TryBuild(out string token)
        {
            token = string.Empty;
            var pairs = new List<KeyValuePair<string, string>>();

            if (!TryAddBool(pairs, AuthorityConfigIdentity.KeyCheats,
                    ModConfig.EnableCheats) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyDlcRefugees,
                    ModConfig.EnableDLCRefugees) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyDlcSouls,
                    ModConfig.EnableDLCSouls) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyDlcStories,
                    ModConfig.EnableDLCStories) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyHostAuthorityInteractions,
                    ModConfig.EnableHostAuthorityInteractions) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyJoinerProfilePersistence,
                    ModConfig.EnableJoinerProfilePersistence) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyWgoStateSync,
                    ModConfig.EnableLiveWGOStateSync) ||
                !TryAddBool(pairs, AuthorityConfigIdentity.KeyWgoTransformSync,
                    ModConfig.EnableLiveWGOTransformSync) ||
                !TryAddObjectIds(pairs, ModConfig.HostAuthorityObjectIds))
            {
                WarnUnavailable();
                return false;
            }

            try
            {
                // Mirror ModConfig's applied clamp without depending on event
                // subscriber order when a setting is changed.
                if (ModConfig.ReliableChannelChaosDropRate == null)
                    return false;
                float dropRate = ModConfig.ReliableChannelChaosDropRate.Value;
                dropRate = dropRate < 0f ? 0f : (dropRate > 0.95f ? 0.95f : dropRate);
                if (float.IsNaN(dropRate) || float.IsInfinity(dropRate) ||
                    dropRate < 0f)
                {
                    WarnUnavailable();
                    return false;
                }

                pairs.Add(new KeyValuePair<string, string>(
                    AuthorityConfigIdentity.KeyChaosDropRate,
                    dropRate.ToString("R", CultureInfo.InvariantCulture)));

                // A fault profile that cannot be read makes the shared settings
                // unavailable, so a mistyped test setting stops the session
                // instead of running as something else.
                if (!TryReadFaultSettings(out NetworkFaultSettings faults, out string faultError))
                {
                    WarnFaultSettings(faultError);
                    WarnUnavailable();
                    return false;
                }
                warnedFaultError = null;
                pairs.Add(new KeyValuePair<string, string>(
                    AuthorityConfigIdentity.KeyFaults, faults.Fingerprint));

                string encoded = AuthorityConfigIdentity.Encode(pairs);
                if (!AuthorityConfigIdentity.TryNormalize(encoded, out string verified) ||
                    !string.Equals(encoded, verified, StringComparison.Ordinal))
                {
                    WarnUnavailable();
                    return false;
                }

                token = verified;
                return true;
            }
            catch (ArgumentException)
            {
                // A build bug (unknown id, over-long list, non-ASCII value) must
                // not become a half-configured session.
                WarnUnavailable();
                return false;
            }
        }

        /// <summary>
        /// The developer fault-injection settings as configured. False, with the
        /// reason, when an entry is unbound or a profile cannot be read.
        /// </summary>
        internal static bool TryReadFaultSettings(out NetworkFaultSettings settings, out string error)
        {
            settings = null;
            if (ModConfig.NetworkFaultUnreliable == null || ModConfig.NetworkFaultReliable == null ||
                ModConfig.NetworkFaultBulk == null || ModConfig.NetworkFaultSeed == null)
            {
                error = "the fault-injection settings are not bound";
                return false;
            }
            return NetworkFaultSettings.TryParse(
                ModConfig.NetworkFaultUnreliable.Value,
                ModConfig.NetworkFaultReliable.Value,
                ModConfig.NetworkFaultBulk.Value,
                ModConfig.NetworkFaultSeed.Value,
                out settings, out error);
        }

        private static bool TryAddBool(
            List<KeyValuePair<string, string>> pairs,
            string id,
            BepInEx.Configuration.ConfigEntry<bool> entry)
        {
            if (entry == null)
                return false;

            pairs.Add(new KeyValuePair<string, string>(
                id,
                entry.Value ? "true" : "false"));
            return true;
        }

        private static bool TryAddObjectIds(
            List<KeyValuePair<string, string>> pairs,
            BepInEx.Configuration.ConfigEntry<string> entry)
        {
            if (entry == null)
                return false;

            // Match HostAuthorityInteractionSync.RefreshAuthorityList exactly:
            // null/empty means the stock list; whitespace means an empty list.
            string raw = entry.Value;
            if (string.IsNullOrEmpty(raw))
                raw = "graved_skull";
            string[] ids = raw.Split(',');
            var normalized = new List<string>();
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i].Trim();
                if (id.Length == 0)
                    continue;

                if (id.Length > AuthorityConfigIdentity.MaxValueLength)
                    return false;

                normalized.Add(id);
            }

            normalized.Sort(StringComparer.Ordinal);
            for (int i = 0; i < normalized.Count; i++)
            {
                if (i > 0 && string.Equals(
                        normalized[i],
                        normalized[i - 1],
                        StringComparison.Ordinal))
                {
                    continue;
                }

                pairs.Add(new KeyValuePair<string, string>(
                    AuthorityConfigIdentity.KeyHostAuthorityIds,
                    normalized[i]));
            }

            return true;
        }

        /// <summary>
        /// Names the fault setting that cannot be read, which the general warning
        /// does not, once for each reason until the settings are readable again;
        /// browsing reads the settings again and again.
        /// </summary>
        private static void WarnFaultSettings(string error)
        {
            if (string.Equals(warnedFaultError, error, StringComparison.Ordinal))
                return;

            warnedFaultError = error;
            CoopMod.Logger.LogWarning(
                "[LOBBY] Fault injection: " + error + ". No lobby can be hosted or " +
                "joined until the setting is corrected or cleared.");
        }

        private static void WarnUnavailable()
        {
            if (warnedUnavailable)
                return;

            warnedUnavailable = true;
            CoopMod.Logger.LogWarning(
                "[LOBBY] The host's shared session configuration is unavailable or " +
                "unencodable. The host cannot advertise a complete token, so no peer " +
                "can join until the configuration is bound and inside the wire bounds.");
        }
    }
}
