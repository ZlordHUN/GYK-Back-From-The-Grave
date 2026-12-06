using System;
using System.Text;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// A presentation-only snapshot. The mask has identical glyphs and formatting,
    /// but only an assigned sender has nonzero opacity. It is never sent or saved.
    /// </summary>
    internal sealed class ChatHistoryEntry
    {
        private ChatHistoryEntry(string text, string mask, bool hasOutline)
        {
            Text = text;
            OutlineMask = mask;
            HasOutline = hasOutline;
        }

        public string Text { get; }
        public string OutlineMask { get; }
        public bool HasOutline { get; }

        public static ChatHistoryEntry Player(
            string time, string sender, string message, string fallbackHex, string outlineHex)
        {
            return Compose(
                "[" + Literal(time) + "] ", sender, ": " + Literal(message), fallbackHex, outlineHex);
        }

        /// <summary>
        /// A sender name followed by a tail, with no timestamp. The lobby panel
        /// and the pause-menu Chat tab show no time and tint the text after
        /// the name, so they cannot use <see cref="Player"/> unchanged; they do
        /// share its name/mask rule, which is why both go through one composer
        /// instead of a second copy of the mask markup.
        ///
        /// The tail is everything after the name, separator included, so a
        /// view that wraps a line itself can pass the exact remainder of its
        /// first wrapped line. It is neutralised here and is always
        /// transparent in the mask: only the name can be outlined.
        /// </summary>
        public static ChatHistoryEntry PlayerLine(
            string sender, string tail, string fallbackHex, string outlineHex, string tailHex)
        {
            string body = Literal(tail);
            // The tint is pushed and popped inside the entry, in both layers,
            // so it can change neither the next entry nor the mask's opacity.
            if (IsRgb(tailHex))
                body = "[" + tailHex + "]" + body + "[-]";
            return Compose(string.Empty, sender, body, fallbackHex, outlineHex);
        }

        private static ChatHistoryEntry Compose(
            string prefix, string sender, string tail, string fallbackHex, string outlineHex)
        {
            // NGUI has no literal bracket escape. Full-width brackets preserve
            // readability without allowing a name/body to inject formatting or
            // turn the transparent part of the outline mask back on.
            string name = Literal(sender).Replace('\r', ' ').Replace('\n', ' ');
            bool outlined = IsRgb(outlineHex);
            string fill = outlined ? "FFFFFF" : IsRgb(fallbackHex) ? fallbackHex : "FFFFFF";
            string text = prefix + "[" + fill + "][b]" + name + "[/b][-]" + tail;
            string mask = "[00]" + prefix + "[" + (outlined ? outlineHex : fill) +
                "][b]" + (outlined ? "[FF]" : string.Empty) + name +
                "[00][/b][-]" + tail + "[FF]";
            return new ChatHistoryEntry(text, mask, outlined && name.Length != 0);
        }

        public static ChatHistoryEntry RichText(string text)
        {
            text = text ?? string.Empty;
            var mask = new StringBuilder("[00]");
            // Keep trusted system/debug rich text's glyphs and wrapping, while
            // neutralizing global alpha tags in the hidden mask. RGBA colour
            // tags stay intact: changing their stacked alpha could also change
            // later entries after a colour pop. Global [00] still hides them.
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '[')
                {
                    int end = text.IndexOf(']', i + 1);
                    int length = end - i - 1;
                    if (length == 2 && IsHex(text, i + 1, length))
                    {
                        mask.Append("[00]");
                        i = end;
                        continue;
                    }
                }
                mask.Append(text[i]);
            }
            mask.Append("[FF]");
            return new ChatHistoryEntry(text, mask.ToString(), false);
        }

        public static string Literal(string value)
        {
            return (value ?? string.Empty).Replace('[', '［').Replace(']', '］');
        }

        private static bool IsRgb(string value)
        {
            return value != null && value.Length == 6 && IsHex(value, 0, 6);
        }

        private static bool IsHex(string value, int start, int length)
        {
            for (int i = start; i < start + length; i++)
            {
                char c = value[i];
                if (!(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'F') &&
                    !(c >= 'a' && c <= 'f'))
                    return false;
            }
            return true;
        }
    }
}
