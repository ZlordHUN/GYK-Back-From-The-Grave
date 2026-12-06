using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Full-save graph admission, separate from GWTH's live snapshot capture.
    // Never invoke LUT getters, initialize controllers or evaluate resources.
    internal static class NativeWeatherSaveBoundary
    {
        internal const int MaxEntries = 16384;
        private const int MaxTextBytes = 4096;
        private static readonly UTF8Encoding Text = new UTF8Encoding(false, true);
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo SavedWeather = typeof(GameSave).GetField("_environment_engine_data", Fields);
        private static readonly Type[] Records = { typeof(EnvironmentEngine.EnvironmentEngineData),
            typeof(WeatherStateBase), typeof(SwitchableWeatherState), typeof(ForcedWeatherState),
            typeof(LUTAtom), typeof(SmartWeatherState.SerializedWeatherState) };

        internal static bool CanUseNativeTypes(out string error)
        {
            error = "native saved weather fields are unclassified";
            if (SavedWeather == null || SavedWeather.FieldType != typeof(EnvironmentEngine.EnvironmentEngineData) ||
                !WeatherNativeRecordVocabulary.EnsureCoverage(Records) ||
                !WeatherNativeComponentSchema.EnsureCoverage(typeof(EnvironmentEngine),
                    typeof(SmartWeatherState), typeof(SmartController), typeof(SmartControllerParameter))) return false;
            error = string.Empty;
            return true;
        }

        internal static bool TryValidateSaved(GameSave save, out string error)
        {
            error = "native saved weather owner is absent";
            return save != null && CanUseNativeTypes(out error) &&
                TryCapture((EnvironmentEngine.EnvironmentEngineData)SavedWeather.GetValue(save), out _, out error);
        }

        internal static bool IsSavedData(GameSave save, EnvironmentEngine.EnvironmentEngineData data) =>
            save != null && SavedWeather != null && ReferenceEquals(SavedWeather.GetValue(save), data);

        internal static bool TryCapture(EnvironmentEngine.EnvironmentEngineData data, out Graph captured, out string error)
        {
            captured = null;
            if (!CanUseNativeTypes(out error)) return false;
            try
            {
                var values = new List<object>();
                // Missing weather is a supported native legacy no-op.
                if (data != null && (data.serialized_states == null || !Visit(data, typeof(EnvironmentEngine.EnvironmentEngineData), values)))
                { error = "native saved weather graph is malformed, oversized or has an unclassified subtype"; return false; }
                captured = new Graph(data, values.ToArray());
                error = string.Empty;
                return true;
            }
            catch (Exception)
            { error = "native saved weather graph could not be inspected"; return false; }
        }

        internal static bool IsSerializedStateValid(SmartWeatherState.SerializedWeatherState state)
        {
            try { return CanUseNativeTypes(out _) && Visit(state, typeof(SmartWeatherState.SerializedWeatherState), new List<object>()); }
            catch (Exception) { return false; }
        }

        internal static bool SameSerializedState(SmartWeatherState.SerializedWeatherState first,
            SmartWeatherState.SerializedWeatherState second)
        {
            var left = new List<object>(); var right = new List<object>();
            return Visit(first, typeof(SmartWeatherState.SerializedWeatherState), left) &&
                Visit(second, typeof(SmartWeatherState.SerializedWeatherState), right) &&
                Graph.SameValues(left.ToArray(), right.ToArray());
        }

        internal sealed class Graph
        {
            private readonly EnvironmentEngine.EnvironmentEngineData root;
            private readonly object[] values;
            internal Graph(EnvironmentEngine.EnvironmentEngineData root, object[] values)
            { this.root = root; this.values = values; }
            internal bool IsCurrent(EnvironmentEngine.EnvironmentEngineData current)
            {
                return ReferenceEquals(root, current) && TryCapture(current, out Graph next, out _) && SameValues(values, next.values);
            }
            internal static bool SameValues(object[] left, object[] right)
            {
                if (left.Length != right.Length) return false;
                for (int i = 0; i < left.Length; i++)
                {
                    object a = left[i], b = right[i];
                    // Native records/lists use identity, never user-overridable Equals.
                    if (a is float scalar)
                    {
                        if (!(b is float nextScalar) || BitConverter.ToInt32(BitConverter.GetBytes(scalar), 0) !=
                            BitConverter.ToInt32(BitConverter.GetBytes(nextScalar), 0)) return false;
                    }
                    else if (a is string || (a != null && a.GetType().IsValueType))
                    { if (!a.Equals(b)) return false; }
                    else if (!ReferenceEquals(a, b)) return false;
                }
                return true;
            }
        }

        private static bool Visit(object record, Type expected, List<object> values)
        {
            if (record == null || record.GetType() != expected) return false;
            if (!expected.IsValueType) values.Add(record);
            for (Type at = expected; at != null && at != typeof(object) && at != typeof(ValueType); at = at.BaseType)
            foreach (FieldInfo field in at.GetFields(Fields | BindingFlags.DeclaredOnly))
            {
                if (!IsSaved(field)) continue;
                object value = field.GetValue(record);
                if (field.FieldType == typeof(float))
                {
                    float number = (float)value;
                    if (float.IsNaN(number) || float.IsInfinity(number)) return false;
                }
                else if (field.FieldType == typeof(string))
                {
                    string text = (string)value;
                    if (text != null && (text.Length > MaxTextBytes || Text.GetByteCount(text) > MaxTextBytes)) return false;
                }
                else if (field.FieldType.IsEnum)
                { if (!Enum.IsDefined(field.FieldType, value)) return false; }
                else if (Nullable.GetUnderlyingType(field.FieldType)?.IsEnum == true)
                { if (value != null && !Enum.IsDefined(Nullable.GetUnderlyingType(field.FieldType), value)) return false; }
                else if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(List<>))
                {
                    values.Add(value);
                    if (value == null) continue; // Native fresh/legacy line lists may be absent.
                    if (value.GetType() != field.FieldType || !(value is IList list) || list.Count > MaxEntries) return false;
                    values.Add(list.Count);
                    Type child = field.FieldType.GetGenericArguments()[0];
                    foreach (object item in list) if (!Visit(item, child, values)) return false;
                    continue;
                }
                else if (field.FieldType != typeof(bool)) return false;
                values.Add(value);
            }
            return true;
        }

        private static bool IsSaved(FieldInfo field)
        {
            if (typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType)) return false;
            bool serialized = field.IsPublic;
            foreach (CustomAttributeData attribute in CustomAttributeData.GetCustomAttributes(field))
            {
                string name = attribute.AttributeType.FullName;
                if (name == "SmartDontSerialize" || name == "System.NonSerializedAttribute") return false;
                if (name == "UnityEngine.SerializeField") serialized = true;
            }
            return serialized;
        }
    }
}
