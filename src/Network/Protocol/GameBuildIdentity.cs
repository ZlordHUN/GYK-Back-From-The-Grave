using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The installed Unity product-version token carried in compatibility
    /// identity. Unknown or different tokens are rejected. This is not an
    /// assembly/content fingerprint: matching product versions cannot prove
    /// identical game assemblies, patches or content.
    /// </summary>
    public static class GameBuildIdentity
    {
        /// <summary>Bytes of one normalized build token.</summary>
        public const int MaxTokenBytes = 24;

        /// <summary>
        /// Normalizes a raw build string. Only printable version-shaped ASCII is
        /// accepted, so the token has exactly one wire representation and cannot
        /// carry separators or control characters into a lobby-metadata value.
        /// </summary>
        public static bool TryNormalize(string raw, out string token)
        {
            token = string.Empty;
            if (raw == null)
                return false;

            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxTokenBytes)
                return false;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool allowed =
                    (c >= '0' && c <= '9') ||
                    (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    c == '.' || c == '-' || c == '_' || c == '+';
                if (!allowed)
                    return false;
            }

            token = trimmed;
            return true;
        }

        /// <summary>
        /// True only when both sides are valid and ordinally equal. An
        /// unavailable token on either side never matches.
        /// </summary>
        public static bool IsMatch(string left, string right)
        {
            return TryNormalize(left, out string normalizedLeft) &&
                TryNormalize(right, out string normalizedRight) &&
                string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
        }
    }
}
