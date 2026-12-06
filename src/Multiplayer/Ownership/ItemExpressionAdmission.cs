using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Closed reasons a native expression was refused admission.</summary>
    internal enum ItemExpressionAdmissionFailure : byte
    {
        None,

        /// <summary>The runtime type declares a field no audited source classifies.</summary>
        UnclassifiedField,

        /// <summary>A serialized field is missing or changed its native type.</summary>
        UnsupportedFieldShape,

        /// <summary>The expression text is absent where the native contract forbids it.</summary>
        MissingExpression,

        /// <summary>A value the evaluator reads directly is not finite.</summary>
        NonFiniteValue,

        /// <summary>The cached numeric value contradicts the serialized expression.</summary>
        CacheDisagreesWithExpression
    }

    /// <summary>One admitted read of the native serialized expression fields.</summary>
    internal struct ItemExpressionSnapshot
    {
        internal bool Present;
        internal string Text;
        internal bool Simplified;
        internal float Cached;
        internal float DefaultValue;
    }

    /// <summary>
    /// Admission for a native <c>SmartExpression</c>. The serialized item codec
    /// governs the JSON spelling of an expression; this governs the live native
    /// object a lane is about to read or keep, so both lanes agree on one rule.
    /// <para>
    /// The audited shape comes from the decompiled type. `FromString` stores the
    /// text, clears the parsed tree and sets both cache fields from
    /// <c>float.TryParse</c>. Unity decoding need not run that method: numeric
    /// text without a simplified cache is valid. A simplified cache must agree
    /// with its text, and every serialized float must be finite.
    /// `_exp` and the evaluator operands are runtime scratch and are classified,
    /// never re-derived; nothing in this file evaluates an expression.
    /// </para>
    /// <para>
    /// The type is audited, not assumed. A derived expression whose fields are not
    /// classified is refused, a serialized field that is missing or has changed
    /// its native type is refused, and a cache that disagrees with its literal is
    /// refused. A build that renames or drops a private field therefore fails
    /// closed instead of silently reading a wrong value.
    /// </para>
    /// </summary>
    internal static class ItemExpressionAdmission
    {
        /// <summary>
        /// Fields Unity serializes into the item JSON, with the exact native type
        /// each one must keep.
        /// </summary>
        private static readonly KeyValuePair<string, Type>[] SerializedFields =
        {
            new KeyValuePair<string, Type>("_expression", typeof(string)),
            new KeyValuePair<string, Type>("_simplified", typeof(bool)),
            new KeyValuePair<string, Type>("_simpified_float", typeof(float)),
            new KeyValuePair<string, Type>("default_value", typeof(float))
        };

        /// <summary>
        /// Evaluator scratch. `_exp` is the parsed tree, cleared by `FromString`;
        /// the rest are the operands of the last evaluation. None of them is
        /// serialized, and none is rebuilt here.
        /// </summary>
        private static readonly string[] RuntimeFields =
        {
            "_exp",
            "_wgo",
            "_character",
            "_items"
        };

        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        internal static string[] GetSerializedFieldNames()
        {
            var names = new string[SerializedFields.Length];
            for (int i = 0; i < SerializedFields.Length; i++)
                names[i] = SerializedFields[i].Key;
            return names;
        }

        internal static string[] GetRuntimeFieldNames() => (string[])RuntimeFields.Clone();

        /// <summary>
        /// Admits one native expression: its type is audited, every serialized
        /// field is present with its native type, its values are finite, and its
        /// cache agrees with its text. The returned shape uses the same rule the
        /// serialized decoder uses, so a lane cannot classify one document two
        /// ways. An absent expression is admissible state, because the serialized
        /// decoder admits a null <c>min_value</c>/<c>max_value</c> the same way.
        /// </summary>
        internal static bool TryAdmit(SmartExpression expression,
            out ItemExpressionShape shape, out float constant,
            out ItemExpressionAdmissionFailure failure)
            => TryRead(expression, out _, out shape, out constant, out failure);

        internal static bool TryRead(SmartExpression expression,
            out ItemExpressionSnapshot snapshot, out ItemExpressionShape shape,
            out float constant, out ItemExpressionAdmissionFailure failure)
        {
            snapshot = default(ItemExpressionSnapshot);
            shape = ItemExpressionShape.Absent;
            constant = 0f;
            failure = ItemExpressionAdmissionFailure.None;
            if (expression == null) return true;

            try
            {
                return TryAdmitCore(expression, out snapshot, out shape, out constant, out failure);
            }
            catch (Exception)
            {
                // Type resolution itself can fail on a type whose fields a
                // reflection query cannot disambiguate. That is inadmissible
                // shape, not an unhandled fault.
                shape = ItemExpressionShape.Absent;
                snapshot = default(ItemExpressionSnapshot);
                constant = 0f;
                failure = ItemExpressionAdmissionFailure.UnsupportedFieldShape;
                return false;
            }
        }

        private static bool TryAdmitCore(SmartExpression expression,
            out ItemExpressionSnapshot snapshot, out ItemExpressionShape shape, out float constant,
            out ItemExpressionAdmissionFailure failure)
        {
            shape = ItemExpressionShape.Absent;
            snapshot = default(ItemExpressionSnapshot);
            constant = 0f;
            failure = ItemExpressionAdmissionFailure.MissingExpression;

            Type type = expression.GetType();
            FieldInfo expressionField;
            FieldInfo simplifiedField;
            FieldInfo cachedField;
            FieldInfo defaultValueField;
            if (!TryClassifyFields(type, out expressionField, out simplifiedField,
                    out cachedField, out defaultValueField, out failure))
                return false;

            string text = (string)expressionField.GetValue(expression);
            bool simplified = (bool)simplifiedField.GetValue(expression);
            float cached = (float)cachedField.GetValue(expression);
            float defaultValue = (float)defaultValueField.GetValue(expression);
            if (float.IsNaN(defaultValue) || float.IsInfinity(defaultValue) ||
                float.IsNaN(cached) || float.IsInfinity(cached))
            {
                failure = ItemExpressionAdmissionFailure.NonFiniteValue;
                return false;
            }

            // The native parser this must agree with, applied to the stored text.
            bool parses = float.TryParse(text, NumberStyles.Any,
                CultureInfo.InvariantCulture, out float numeric);
            // Unity deserialization need not call FromString. Numeric text may
            // legitimately have no simplified cache, and null text is empty to
            // the native evaluator. Match the document lane's one-way invariant.
            if (simplified &&
                (!parses || float.IsNaN(numeric) || float.IsInfinity(numeric) || numeric != cached))
            {
                failure = ItemExpressionAdmissionFailure.CacheDisagreesWithExpression;
                return false;
            }

            shape = ItemGenerationMetadataPolicy.ClassifyExpression(true, text,
                simplified, cached, out constant);
            snapshot = new ItemExpressionSnapshot
            {
                Present = true, Text = text, Simplified = simplified,
                Cached = cached, DefaultValue = defaultValue
            };
            failure = ItemExpressionAdmissionFailure.None;
            return true;
        }

        /// <summary>
        /// Every field the runtime type actually declares must be classified, and
        /// every serialized field must be present with its audited type. A value
        /// type or a derived expression therefore cannot slip an unclassified
        /// field past the gate.
        /// </summary>
        private static bool TryClassifyFields(Type type, out FieldInfo expressionField,
            out FieldInfo simplifiedField, out FieldInfo cachedField,
            out FieldInfo defaultValueField,
            out ItemExpressionAdmissionFailure failure)
        {
            expressionField = null;
            simplifiedField = null;
            cachedField = null;
            defaultValueField = null;
            failure = ItemExpressionAdmissionFailure.UnclassifiedField;
            for (Type current = type; current != null && current != typeof(object);
                 current = current.BaseType)
            {
                FieldInfo[] declared = current.GetFields(InstanceFields);
                for (int i = 0; i < declared.Length; i++)
                {
                    // Native methods read SmartExpression's own private fields.
                    // A subtype's same-named fields must never stand in for them.
                    if (current != typeof(SmartExpression)) return false;
                    string name = declared[i].Name;
                    if (Array.IndexOf(RuntimeFields, name) >= 0) continue;
                    int serialized = IndexOfSerialized(name);
                    if (serialized < 0) return false;
                    if (declared[i].FieldType != SerializedFields[serialized].Value)
                    {
                        failure = ItemExpressionAdmissionFailure.UnsupportedFieldShape;
                        return false;
                    }
                }
            }

            failure = ItemExpressionAdmissionFailure.UnsupportedFieldShape;
            expressionField = RequireField(typeof(SmartExpression), "_expression", typeof(string));
            simplifiedField = RequireField(typeof(SmartExpression), "_simplified", typeof(bool));
            cachedField = RequireField(typeof(SmartExpression), "_simpified_float", typeof(float));
            defaultValueField = RequireField(typeof(SmartExpression), "default_value", typeof(float));
            if (expressionField == null || simplifiedField == null ||
                cachedField == null || defaultValueField == null)
                return false;

            failure = ItemExpressionAdmissionFailure.None;
            return true;
        }

        private static FieldInfo RequireField(Type type, string name, Type expected)
        {
            FieldInfo field = type.GetField(name, InstanceFields);
            return field != null && field.FieldType == expected ? field : null;
        }

        private static int IndexOfSerialized(string name)
        {
            for (int i = 0; i < SerializedFields.Length; i++)
            {
                if (string.Equals(SerializedFields[i].Key, name, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }

        /// <summary>Short token for logs and error strings. Never includes user text.</summary>
        internal static string Describe(ItemExpressionAdmissionFailure failure)
        {
            switch (failure)
            {
                case ItemExpressionAdmissionFailure.None: return "none";
                case ItemExpressionAdmissionFailure.UnclassifiedField:
                    return "unclassified_expression_field";
                case ItemExpressionAdmissionFailure.UnsupportedFieldShape:
                    return "unsupported_expression_field_shape";
                case ItemExpressionAdmissionFailure.MissingExpression:
                    return "missing_expression_text";
                case ItemExpressionAdmissionFailure.NonFiniteValue:
                    return "non_finite_expression_value";
                case ItemExpressionAdmissionFailure.CacheDisagreesWithExpression:
                    return "expression_cache_disagrees_with_literal";
                default: return "unknown";
            }
        }
    }
}
