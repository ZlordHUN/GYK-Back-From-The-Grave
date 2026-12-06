using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// The forms a quest trigger takes in the story catalog
    /// (StoryCatalog/**/*.json). Zero is not a form.
    /// </summary>
    public enum QuestTriggerForm : byte
    {
        /// <summary>Not one of the four forms. The host's reader refuses it.</summary>
        Refused = 0,

        /// <summary>An empty text: the native expression's default value, zero.</summary>
        Blank = 1,

        /// <summary>A plain 0 or 1.</summary>
        Number = 2,

        /// <summary>Ppar("flag"): the value of one player parameter.</summary>
        Ppar = 3,

        /// <summary>1-Ppar("flag"): one minus the value of one player parameter.</summary>
        OneMinusPpar = 4
    }

    /// <summary>
    /// Sorts one trigger text into the catalog grammar. Dependency-free, so
    /// the portable suites link it alone. It names no game call and reads no
    /// state.
    /// </summary>
    public static class QuestTriggerGrammar
    {
        // The same text the trigger audit in tests/QuestLifecycleTests reads
        // with: a quoted key without quotes, backslashes or brackets.
        private static readonly Regex NumberForm = new Regex(@"^[01]\z", RegexOptions.CultureInvariant);
        private static readonly Regex PparForm = new Regex(@"^(1-)?Ppar\(""([^""\\()]+)""\)\z", RegexOptions.CultureInvariant);
        private static readonly Regex DecimalForm = new Regex(@"^-?[0-9]+(\.[0-9]+)?\z", RegexOptions.CultureInvariant);
        private static readonly Regex FunctionForm = new Regex(@"^(?!Ppar\()[A-Za-z_][A-Za-z0-9_]*\(", RegexOptions.CultureInvariant);

        /// <summary>
        /// The form of a trigger text. For a Ppar or 1-Ppar form,
        /// parameterKey is the flag's key; otherwise it is null. Null is
        /// refused, and an empty text is blank.
        /// </summary>
        public static QuestTriggerForm Classify(string text, out string parameterKey)
        {
            parameterKey = null;
            if (text == null)
                return QuestTriggerForm.Refused;
            if (text.Length == 0)
                return QuestTriggerForm.Blank;
            if (NumberForm.IsMatch(text))
                return QuestTriggerForm.Number;

            Match match = PparForm.Match(text);
            if (!match.Success)
                return QuestTriggerForm.Refused;

            parameterKey = match.Groups[2].Value;
            return match.Groups[1].Success ? QuestTriggerForm.OneMinusPpar : QuestTriggerForm.Ppar;
        }

        /// <summary>
        /// True when the text is a plain decimal literal, such as 0.5 or -1,
        /// which the grammar does not accept as a number.
        /// </summary>
        public static bool TryParseDecimal(string text, out double value)
        {
            value = 0d;
            return text != null && DecimalForm.IsMatch(text) &&
                double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// True when the text calls a named function, such as DecPpar(...) or
        /// WGOpar(...). Only a script step can evaluate those.
        /// </summary>
        public static bool IsFunctionCall(string text)
        {
            return text != null && FunctionForm.IsMatch(text);
        }
    }
}
