using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Exact declared native target schemas. This complements the weather
    /// payload ownership manifests; it does not grant ownership of a component
    /// reference, serialize Unity internals or authorize arbitrary local effects.
    /// </summary>
    internal static class WeatherNativeComponentSchema
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly Dictionary<Type, bool> Verdicts = new Dictionary<Type, bool>();
        private static readonly object Sync = new object();

        // Name, CLR type, visibility and Unity serialization marker, independently
        // pinned to the tracked native declarations. Not inferred from live data.
        private static readonly Dictionary<string, string[]> Members = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["EnvironmentEngine"] = new[] {
                "-_states:System.Collections.Generic.List`1<WeatherState>", "+time_of_day:TimeOfDay",
                "-_cur_time:System.Single", "+day_time_period:System.Single", "-_auto_adjust_time:System.Boolean",
                "-_is_rainy:System.Boolean", "+states:SmartWeatherState[]", "+weather_is_forced:System.Boolean",
                "+data:EnvironmentEngine+EnvironmentEngineData", "+lut_inside:UnityEngine.Texture2D",
                "+lut:LUTMorpher", "+lut_effect_timeofday:AmplifyColorEffect" },
            ["SmartWeatherState"] = new[] {
                "+controller:SmartController", "+value:System.Single", "+forced_value:System.Single",
                "+nature_value:System.Single", "*_cur_amount:System.Single", "+speed:System.Single",
                "+max:System.Single", "+type:SmartWeatherState+WeatherType", "*_enabled:System.Boolean",
                "*_previously_enabled:System.Boolean" },
            ["SmartController"] = new[] { "+min:System.Single", "+max:System.Single", "+value:System.Single",
                "+parameters:System.Collections.Generic.List`1<SmartControllerParameter>" },
            ["SmartControllerParameter"] = new[] {
                "+action:SmartControllerParameter+Action", "+condition:SmartControllerParameter+Condition",
                "+action_particle:SmartControllerParameter+SubActionParticle", "+go:UnityEngine.GameObject",
                "+cmp:UnityEngine.MonoBehaviour", "+abs_cmp:AbstractControllerComponent",
                "+particle_system:UnityEngine.ParticleSystem", "+v1:System.Single", "+v2:System.Single",
                "+p1:System.Single", "+p2:System.Single", "+x1:System.Single", "+x2:System.Single",
                "+range_min:System.Single", "+range_max:System.Single", "+p_curve:UnityEngine.AnimationCurve",
                "+gradient:UnityEngine.Gradient", "+mat:UnityEngine.Material", "+s:System.String",
                "+action_delegate:System.Action`1<System.Single>" }
        };

        internal static bool EnsureCoverage(params Type[] types)
        {
            if (types == null || types.Length != Members.Count) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (Type type in types)
            {
                if (type == null || !names.Add(type.FullName)) return false;
                lock (Sync)
                {
                    if (!Verdicts.TryGetValue(type, out bool valid))
                        Verdicts[type] = valid = ValidateType(type);
                    if (!valid) return false;
                }
            }
            return true;
        }

        internal static bool ValidateType(Type type)
        {
            if (type == null || !Members.TryGetValue(type.FullName ?? "", out string[] expected) ||
                type.IsValueType || type.IsAbstract || type.IsGenericType || type.DeclaringType != null ||
                type.BaseType?.FullName != (type.FullName == "SmartControllerParameter" ? "System.Object" : "UnityEngine.MonoBehaviour")) return false;
            bool serializable = type.FullName == "EnvironmentEngine" || type.FullName == "SmartControllerParameter";
#pragma warning disable SYSLIB0050 // Inspect metadata, never invoke a formatter.
            if (((type.Attributes & TypeAttributes.Serializable) != 0) != serializable) return false;
#pragma warning restore SYSLIB0050
            FieldInfo[] actual = type.GetFields(Fields);
            if (actual.Length != expected.Length) return false;
            var remaining = new HashSet<string>(expected, StringComparer.Ordinal);
            foreach (FieldInfo field in actual)
            {
                if (field.IsInitOnly || field.IsLiteral || !(field.IsPublic || field.IsPrivate)) return false;
                bool unity = false;
                foreach (CustomAttributeData attribute in field.GetCustomAttributesData())
                {
                    string name = attribute.AttributeType.FullName;
                    if (name == "UnityEngine.SerializeField") unity = true;
                    if (name == "SmartDontSerialize" || name == "SmartDontSerializeAttribute" || name == "System.NonSerializedAttribute") return false;
                }
#pragma warning disable SYSLIB0050 // The metadata flag is present even if Mono omits its pseudo-attribute.
                if ((field.Attributes & FieldAttributes.NotSerialized) != 0 || (field.IsPublic && unity)) return false;
#pragma warning restore SYSLIB0050
                string descriptor = (field.IsPublic ? "+" : unity ? "*" : "-") + field.Name + ":" + Signature(field.FieldType);
                if (!remaining.Remove(descriptor)) return false;
            }
            return remaining.Count == 0;
        }

        private static string Signature(Type type)
        {
            if (type.IsArray) return Signature(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsGenericType) return type.FullName;
            Type[] arguments = type.GetGenericArguments(); var names = new string[arguments.Length];
            for (int i = 0; i < names.Length; i++) names[i] = Signature(arguments[i]);
            return type.GetGenericTypeDefinition().FullName + "<" + string.Join(",", names) + ">";
        }
    }
}
