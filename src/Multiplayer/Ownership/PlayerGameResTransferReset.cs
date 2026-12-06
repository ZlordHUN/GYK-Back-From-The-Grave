using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Removes audited local scratch state inherited from a downloaded host
    /// player. Use only on the verified pre-spawn joiner replacement, never on a
    /// live dialogue, buff refresh, or the host's own saved character.
    /// </summary>
    public static class PlayerGameResTransferReset
    {
        private static readonly string[] Keys =
        {
            // Bishop refreshes these from world-zone quality before dialogue;
            // answer prices can then consume them without changing that quality.
            "church_quality",
            "graveyard_quality",
            // Donkey's scratch output has no audited reader; the capacity check
            // itself consumes the world-zone output directly.
            "temp_morgue_zone",
            // Local teleport presentation flag. No host location is meaningful
            // for a different character; later local transitions own this value.
            "in_tavern"
        };

        public static void Apply(
            IEnumerable<string> existingKeys,
            Action<string, float> write)
        {
            if (existingKeys == null)
                throw new ArgumentNullException(nameof(existingKeys));
            if (write == null)
                throw new ArgumentNullException(nameof(write));

            string[] resetKeys = GetPreparedWriteKeys(existingKeys);
            foreach (string key in resetKeys)
                write(key, 0f);
            // Failures deliberately propagate to the pre-spawn load gate. Do
            // not report an installed character after a partial reset.
        }

        internal static bool IsApprovedResetKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            string canonical = StateOwnershipPolicy
                .CanonicalizePlayerGameResParameterKey(key);
            for (int index = 0; index < Keys.Length; index++)
                if (string.Equals(canonical, Keys[index], StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal static string[] GetPreparedWriteKeys(
            IEnumerable<string> existingKeys)
        {
            if (existingKeys == null)
                throw new ArgumentNullException(nameof(existingKeys));

            var canonicalKeys = new HashSet<string>(Keys, StringComparer.Ordinal);
            var seen = new HashSet<string>(Keys, StringComparer.Ordinal);
            var resetKeys = new List<string>(Keys);
            // Materialize before writing: GameRes.Set may grow its Types list.
            // Clear legacy spellings as well so they cannot resurrect host state.
            foreach (string rawKey in existingKeys)
            {
                if (canonicalKeys.Contains(StateOwnershipPolicy
                        .CanonicalizePlayerGameResParameterKey(rawKey)) &&
                    seen.Add(rawKey))
                    resetKeys.Add(rawKey);
            }
            return resetKeys.ToArray();
        }
    }
}
