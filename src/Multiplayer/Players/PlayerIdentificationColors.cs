using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Live session-runtime presentation lookup for player identification colours.
    /// This is never a persistence or authority source: the host-owned campaign
    /// record and each character's profile remain the durable owners. A missing
    /// entry means "no colour", never a default hue.
    /// </summary>
    internal static class PlayerIdentificationColors
    {
        private static readonly Dictionary<ulong, int> colorsBySteamId =
            new Dictionary<ulong, int>();

        /// <summary>Monotonic change marker for presentation refresh checks.</summary>
        public static int Version { get; private set; }

        public static int Count => colorsBySteamId.Count;

        public static bool TryGetIndex(ulong steamId, out int colorIndex)
        {
            colorIndex = -1;
            return steamId != 0UL &&
                colorsBySteamId.TryGetValue(steamId, out colorIndex);
        }

        public static bool TryGetBrightRgb(
            ulong steamId,
            out PlayerIdentificationRgb color)
        {
            color = default(PlayerIdentificationRgb);
            return TryGetIndex(steamId, out int index) &&
                PlayerIdentificationPalette.TryGetBright(index, out color);
        }

        public static bool TryGetOutlineRgb(
            ulong steamId,
            out PlayerIdentificationRgb color)
        {
            color = default(PlayerIdentificationRgb);
            return TryGetIndex(steamId, out int index) &&
                PlayerIdentificationPalette.TryGetOutline(index, out color);
        }

        /// <summary>Uppercase NGUI colour tag body, or null when unassigned.</summary>
        public static string GetBrightHexOrNull(ulong steamId)
        {
            return TryGetBrightRgb(steamId, out PlayerIdentificationRgb color)
                ? color.ToHexRgb()
                : null;
        }

        /// <summary>
        /// Installs one complete validated snapshot. Invalid or duplicate entries
        /// are dropped rather than guessed; callers pass already-validated wire or
        /// record data.
        /// </summary>
        internal static void ReplaceAll(
            IReadOnlyList<PlayerIdentificationCampaignEntry> entries)
        {
            var next = new Dictionary<ulong, int>();
            if (entries != null)
            {
                var usedColors = new HashSet<int>();
                for (int i = 0; i < entries.Count; i++)
                {
                    PlayerIdentificationCampaignEntry entry = entries[i];
                    if (entry.SteamId == 0UL ||
                        !PlayerIdentificationPalette.IsValidIndex(entry.ColorIndex) ||
                        next.ContainsKey(entry.SteamId) ||
                        !usedColors.Add(entry.ColorIndex))
                    {
                        continue;
                    }
                    next[entry.SteamId] = entry.ColorIndex;
                }
            }

            if (SameContent(next))
                return;

            colorsBySteamId.Clear();
            foreach (KeyValuePair<ulong, int> pair in next)
                colorsBySteamId[pair.Key] = pair.Value;
            Version++;
        }

        private static bool SameContent(Dictionary<ulong, int> candidate)
        {
            if (candidate.Count != colorsBySteamId.Count)
                return false;
            foreach (KeyValuePair<ulong, int> pair in candidate)
            {
                if (!colorsBySteamId.TryGetValue(pair.Key, out int existing) ||
                    existing != pair.Value)
                {
                    return false;
                }
            }
            return true;
        }

        internal static void Clear()
        {
            if (colorsBySteamId.Count == 0)
                return;

            colorsBySteamId.Clear();
            Version++;
        }
    }
}
