namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Checks strict JSON grammar before Json.NET's permissive reader sees item
    /// state. This scanner does not decode strings, evaluate numbers/expressions,
    /// or validate item semantics. Callers must separately bound the input size.
    /// </summary>
    internal static class ItemJsonSyntaxValidation
    {
        internal static bool IsValid(string json, int maxDepth, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(json) || maxDepth < 1 || maxDepth > 32)
            {
                error = "item JSON has invalid syntax bounds";
                return false;
            }

            var parser = new Parser(json, maxDepth);
            if (parser.ReadDocument())
                return true;

            error = parser.Error;
            return false;
        }

        // Native JSONObject wraps child Item JSON in quotes without escaping it.
        // Read one strict object by grammar, not by searching for a quote/comma:
        // both can legitimately occur inside an Item's strings/nested state.
        internal static bool TryReadObjectPrefix(
            string text, int start, int maxDepth, out int end, out string error)
        {
            end = start;
            error = "item child is not a strict JSON object";
            if (text == null || start < 0 || start >= text.Length ||
                text[start] != '{' || maxDepth < 1 || maxDepth > 32)
                return false;
            var parser = new Parser(text, maxDepth, start);
            if (!parser.ReadObjectPrefix(out end))
            {
                error = parser.Error;
                return false;
            }
            error = string.Empty;
            return true;
        }

        private sealed class Parser
        {
            private readonly string text;
            private readonly int maxDepth;
            private int position;
            internal string Error { get; private set; } = "item JSON is not strict JSON";

            internal Parser(string text, int maxDepth, int start = 0)
            {
                this.text = text;
                this.maxDepth = maxDepth;
                position = start;
            }

            internal bool ReadObjectPrefix(out int end)
            {
                bool valid = ReadValue(0);
                end = position;
                return valid;
            }

            internal bool ReadDocument()
            {
                if (!ReadValue(0))
                    return false;
                SkipWhitespace();
                return position == text.Length;
            }

            private bool ReadValue(int depth)
            {
                SkipWhitespace();
                if (position >= text.Length)
                    return false;

                switch (text[position])
                {
                    case '{':
                    case '[':
                        // Test before descent: no input can create more than
                        // 32 nested containers (or the caller's smaller limit).
                        if (depth >= maxDepth)
                        {
                            Error = "item JSON exceeds its syntax depth";
                            return false;
                        }
                        return text[position] == '{'
                            ? ReadObject(depth + 1)
                            : ReadArray(depth + 1);
                    case '"':
                        return ReadString();
                    case 't':
                        return ReadLiteral("true");
                    case 'f':
                        return ReadLiteral("false");
                    case 'n':
                        return ReadLiteral("null");
                    default:
                        return ReadNumber();
                }
            }

            private bool ReadObject(int depth)
            {
                position++;
                SkipWhitespace();
                if (Take('}'))
                    return true;

                while (position < text.Length)
                {
                    if (!ReadString())
                        return false;
                    SkipWhitespace();
                    if (!Take(':') || !ReadValue(depth))
                        return false;
                    SkipWhitespace();
                    if (Take('}'))
                        return true;
                    if (!Take(','))
                        return false;
                    SkipWhitespace();
                }
                return false;
            }

            private bool ReadArray(int depth)
            {
                position++;
                SkipWhitespace();
                if (Take(']'))
                    return true;

                while (position < text.Length)
                {
                    if (!ReadValue(depth))
                        return false;
                    SkipWhitespace();
                    if (Take(']'))
                        return true;
                    if (!Take(','))
                        return false;
                }
                return false;
            }

            private bool ReadString()
            {
                if (!Take('"'))
                    return false;
                while (position < text.Length)
                {
                    char current = text[position++];
                    if (current == '"')
                        return true;
                    if (current < 0x20)
                        return false;
                    if (current != '\\')
                        continue;
                    if (position >= text.Length)
                        return false;
                    switch (text[position++])
                    {
                        case '"':
                        case '\\':
                        case '/':
                        case 'b':
                        case 'f':
                        case 'n':
                        case 'r':
                        case 't':
                            break;
                        case 'u':
                            // JSON escape grammar requires four hex digits;
                            // no Unicode normalization or surrogate rewriting.
                            for (int i = 0; i < 4; i++)
                            {
                                if (position >= text.Length || !IsHex(text[position++]))
                                    return false;
                            }
                            break;
                        default:
                            return false;
                    }
                }
                return false;
            }

            private bool ReadNumber()
            {
                Take('-');
                if (position >= text.Length)
                    return false;
                if (Take('0'))
                {
                    if (position < text.Length && IsDigit(text[position]))
                        return false;
                }
                else
                {
                    if (text[position] < '1' || text[position] > '9')
                        return false;
                    do { position++; }
                    while (position < text.Length && IsDigit(text[position]));
                }

                if (Take('.'))
                {
                    if (!ReadDigits())
                        return false;
                }
                if (Take('e') || Take('E'))
                {
                    if (!Take('+'))
                        Take('-');
                    if (!ReadDigits())
                        return false;
                }
                return true;
            }

            private bool ReadDigits()
            {
                int start = position;
                while (position < text.Length && IsDigit(text[position]))
                    position++;
                return position > start;
            }

            private bool ReadLiteral(string literal)
            {
                if (text.Length - position < literal.Length)
                    return false;
                for (int i = 0; i < literal.Length; i++)
                {
                    if (text[position + i] != literal[i])
                        return false;
                }
                position += literal.Length;
                return true;
            }

            private bool Take(char expected)
            {
                if (position >= text.Length || text[position] != expected)
                    return false;
                position++;
                return true;
            }

            private void SkipWhitespace()
            {
                while (position < text.Length)
                {
                    char current = text[position];
                    if (current != ' ' && current != '\t' && current != '\r' && current != '\n')
                        break;
                    position++;
                }
            }

            private static bool IsDigit(char value)
            {
                return value >= '0' && value <= '9';
            }

            private static bool IsHex(char value)
            {
                return IsDigit(value) || (value >= 'a' && value <= 'f') ||
                    (value >= 'A' && value <= 'F');
            }
        }
    }
}
