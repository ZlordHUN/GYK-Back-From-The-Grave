using System;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The identity of one shared popup open (Phase C, item 2.1 to 2.4). A
    // popup's ID is ASCII and at most MaximumBytes long:
    //
    //     kind "." open count "." base64url(UTF-8 content id)
    //
    // The kind is "tech" or "tutorial" (lower-case ASCII letters). The open
    // count is a positive decimal without leading zeros: the number of popups
    // of that kind and content id that this game recorded in the current
    // presentation lifecycle. The content id is the technology or tutorial id,
    // encoded so that any id, however spelled, gives plain ASCII. A received ID
    // is parsed strictly: the encoding must be canonical (no padding, no other
    // alphabet, no invalid UTF-8), so one popup has exactly one spelling.
    //
    // This file has no game types. The game's native popup and the sync
    // component use it; the portable tests compile it on its own.
    internal static class TechPresentationPopupId
    {
        internal const int MaximumBytes = 128;
        internal const int MaximumKindLength = 16;
        internal const int MaximumOpenCount = 999999999;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        // Formats the ID a popup of this kind and content id takes as its
        // open-count-th open. False when any part is outside its format or the
        // ID would exceed MaximumBytes; the caller then has no ID for it.
        internal static bool TryFormat(string kind, string contentId, int openCount, out string popupId)
        {
            popupId = null;
            if (!IsKind(kind) || openCount < 1 || openCount > MaximumOpenCount ||
                string.IsNullOrEmpty(contentId))
            {
                return false;
            }

            string token;
            if (!TryEncodeContent(contentId, out token)) return false;

            string candidate = kind + "." + openCount.ToString(CultureInfo.InvariantCulture) + "." + token;
            if (candidate.Length > MaximumBytes) return false;
            popupId = candidate;
            return true;
        }

        // Parses a received ID. False for anything that is not exactly the
        // format above: a wrong part count, a bad kind, count or encoding, a
        // non-canonical encoding, or a length above MaximumBytes.
        internal static bool TryParse(string popupId, out string kind, out int openCount, out string contentId)
        {
            kind = null;
            openCount = 0;
            contentId = null;
            if (string.IsNullOrEmpty(popupId) || popupId.Length > MaximumBytes) return false;

            string[] parts = popupId.Split('.');
            if (parts.Length != 3) return false;
            if (!IsKind(parts[0]) || !IsOpenCount(parts[1], out openCount) ||
                !TryDecodeContent(parts[2], out contentId))
            {
                return false;
            }

            kind = parts[0];
            return true;
        }

        // True when a received ID is well formed and equal to the expected
        // popup's ID. An expected ID that is absent matches nothing.
        internal static bool Matches(string expectedPopupId, string receivedPopupId)
        {
            string kind;
            int openCount;
            string contentId;
            return expectedPopupId != null &&
                   receivedPopupId != null &&
                   TryParse(receivedPopupId, out kind, out openCount, out contentId) &&
                   string.Equals(expectedPopupId, receivedPopupId, StringComparison.Ordinal);
        }

        // Splits an acknowledgement body, "kind|popup id". The body must have
        // exactly one separator, a well-formed kind, and a popup ID of that same
        // kind. A kind-only body, which names no popup, is refused.
        internal static bool TryParseAdvance(string body, out string kind, out string popupId)
        {
            kind = null;
            popupId = null;
            if (string.IsNullOrEmpty(body)) return false;

            int separator = body.IndexOf('|');
            if (separator <= 0 || separator != body.LastIndexOf('|')) return false;

            string bodyKind = body.Substring(0, separator);
            string id = body.Substring(separator + 1);
            string idKind;
            int openCount;
            string contentId;
            if (!IsKind(bodyKind) ||
                !TryParse(id, out idKind, out openCount, out contentId) ||
                !string.Equals(idKind, bodyKind, StringComparison.Ordinal))
            {
                return false;
            }

            kind = bodyKind;
            popupId = id;
            return true;
        }

        private static bool IsKind(string kind)
        {
            if (string.IsNullOrEmpty(kind) || kind.Length > MaximumKindLength) return false;
            foreach (char letter in kind)
            {
                if (letter < 'a' || letter > 'z') return false;
            }
            return true;
        }

        private static bool IsOpenCount(string text, out int openCount)
        {
            openCount = 0;
            if (string.IsNullOrEmpty(text) || text.Length > 9 || text[0] == '0') return false;
            foreach (char digit in text)
            {
                if (digit < '0' || digit > '9') return false;
            }
            openCount = int.Parse(text, CultureInfo.InvariantCulture);
            return openCount >= 1 && openCount <= MaximumOpenCount;
        }

        private static bool TryEncodeContent(string contentId, out string token)
        {
            token = null;
            try
            {
                token = ToBase64Url(StrictUtf8.GetBytes(contentId));
                return true;
            }
            catch (EncoderFallbackException)
            {
                // A lone surrogate has no UTF-8 spelling.
                return false;
            }
        }

        private static bool TryDecodeContent(string token, out string contentId)
        {
            contentId = null;
            if (string.IsNullOrEmpty(token) || token.Length % 4 == 1) return false;
            foreach (char symbol in token)
            {
                bool allowed = (symbol >= 'A' && symbol <= 'Z') || (symbol >= 'a' && symbol <= 'z') ||
                               (symbol >= '0' && symbol <= '9') || symbol == '-' || symbol == '_';
                if (!allowed) return false;
            }

            string standard = token.Replace('-', '+').Replace('_', '/');
            if (standard.Length % 4 == 2) standard += "==";
            else if (standard.Length % 4 == 3) standard += "=";

            try
            {
                byte[] bytes = Convert.FromBase64String(standard);
                string decoded = StrictUtf8.GetString(bytes);
                if (decoded.Length == 0 || !string.Equals(ToBase64Url(bytes), token, StringComparison.Ordinal))
                {
                    return false;
                }
                contentId = decoded;
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static string ToBase64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>
    /// The host's rule for one confirmation. It accepts a confirmation only for
    /// the popup of that kind and ID that is open on the host, whose gate holds
    /// (its lifecycle, world and save), and that no confirmation has yet
    /// advanced. Pure, so the portable suites can pin every refusal.
    /// </summary>
    internal static class TechPopupConfirmRule
    {
        public static bool Accepts(bool popupOpen, string openPopupId, bool alreadyConfirmed,
            bool gateCurrent, string requestedPopupId)
        {
            return popupOpen &&
                   !alreadyConfirmed &&
                   gateCurrent &&
                   TechPresentationPopupId.Matches(openPopupId, requestedPopupId);
        }
    }
}
