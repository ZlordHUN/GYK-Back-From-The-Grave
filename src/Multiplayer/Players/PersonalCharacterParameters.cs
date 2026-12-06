using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One captured character-owned GameRes parameter. The key is stored in the
    /// exact canonical spelling the policy accepted, so a legacy alias can never
    /// be written back into a live bag.
    /// </summary>
    internal struct PersonalCharacterParameter
    {
        public PersonalCharacterParameter(string key, float value)
        {
            Key = key;
            Value = value;
        }

        public string Key;
        public float Value;
    }

    /// <summary>
    /// The character-owned GameRes parameter lane of a Steam-ID character record.
    /// Capture admits only keys the ownership policy classifies as personal
    /// character state, <see cref="Clear"/> removes exactly that lane from a
    /// target bag, and <see cref="Apply"/> writes a captured lane back. Campaign,
    /// local-configuration, session and derived keys are never read, cleared or
    /// written here, so the shared campaign values of a downloaded host clone
    /// survive a personal restore untouched and one character's parameters can
    /// never be installed on another.
    /// <para>
    /// Every method is host-independent: it takes the record's own parameter list
    /// and a target bag. Admission of the acting character and resolution of the
    /// install target stay with the caller and its canonical handle.
    /// </para>
    /// </summary>
    internal static class PersonalCharacterParameters
    {
        internal const int MaxParameters = 512;
        internal const float MaxScalarMagnitude = 1000000000f;
        internal const float LegacySinDefault = 250f;

        // The dedicated GameRes parameter spelling of each technology point
        // balance and of the refugee-gratitude balance. The profile's dedicated
        // fields own them, so this lane neither captures nor clears them.
        internal const string RedTechnologyPointsKey = "r";
        internal const string GreenTechnologyPointsKey = "g";
        internal const string BlueTechnologyPointsKey = "b";
        internal const string VioletTechnologyPointsKey = "v";
        internal const string RefugeeGratitudeKey = "gratitude_points";

        private static readonly HashSet<string> LegacySinKeys =
            new HashSet<string>(
                new[]
                {
                    "_sloth",
                    "_wrath",
                    "_envy",
                    "_glut",
                    "_lust",
                    "_pride"
                },
                StringComparer.Ordinal);

        /// <summary>
        /// Keys this lane never carries because the record serializes them in a
        /// dedicated field. They are neither captured as parameters nor cleared
        /// by <see cref="Clear"/>; the dedicated install path owns them.
        /// </summary>
        internal static bool IsExplicitKey(string key)
        {
            if (StateOwnershipPolicy
                .IsCataloguedPersonalGrantReceiptParameterKey(key))
                return true;

            switch (key)
            {
                case "hp":
                case "money":
                case "progress":
                case "durability":
                case "inventory_size":
                case "energy":
                case "tiredness":
                case "tired":
                case "sanity":
                case RedTechnologyPointsKey:
                case GreenTechnologyPointsKey:
                case BlueTechnologyPointsKey:
                case VioletTechnologyPointsKey:
                case RefugeeGratitudeKey:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Replaces the target's character lane with the captured values. The
        /// complete lane is validated first, so a record that acquired a
        /// campaign, explicit, duplicated, mis-spelled or non-finite parameter
        /// is refused without clearing or writing anything. Every other lane is
        /// untouched.
        /// </summary>
        internal static bool Replace(
            GameRes target,
            IList<PersonalCharacterParameter> values,
            Func<string, bool> isExplicit,
            out string error,
            Func<bool> canMutate)
        {
            if (!Validate(values, isExplicit, out error))
                return false;

            if (!TryClear(target, isExplicit, canMutate) || !TryWrite(target, values, canMutate))
            {
                error = "character parameter admission changed during replacement";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Writes a validated captured lane to the target. The caller must have
        /// cleared the lane first (or be installing into a bag it owns
        /// exclusively). A record the manifest does not admit is refused
        /// before any write.
        /// </summary>
        internal static bool Apply(
            GameRes target,
            IList<PersonalCharacterParameter> values,
            Func<string, bool> isExplicit,
            out string error,
            Func<bool> canMutate)
        {
            if (!Validate(values, isExplicit, out error))
                return false;

            if (!TryWrite(target, values, canMutate))
            {
                error = "character parameter admission changed during application";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryWrite(GameRes target,
            IList<PersonalCharacterParameter> values, Func<bool> canMutate)
        {
            // Fail closed: without a check nothing is written.
            if (target == null || values == null || canMutate == null)
                return false;

            for (int i = 0; i < values.Count; i++)
            {
                if (!canMutate()) return false;
                target.Set(values[i].Key, values[i].Value);
            }
            return canMutate();
        }

        internal static bool TryClear(GameRes target,
            Func<string, bool> isExplicit, Func<bool> canMutate)
        {
            // Fail closed: without a check nothing is cleared.
            if (target == null || canMutate == null || !canMutate())
                return false;

            // Materialize before writing: GameRes.Set may grow its type list.
            // Clear raw spellings as well so a legacy alias cannot survive.
            var rawKeys = new List<string>(target.Types);
            for (int i = 0; i < rawKeys.Count; i++)
            {
                string rawKey = rawKeys[i];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(rawKey);
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical);
                if (rule.Ownership == StateOwnershipKind.Character &&
                    !IsExplicitKey(canonical) &&
                    !(isExplicit != null && isExplicit(canonical)))
                {
                    if (!canMutate()) return false;
                    target.Set(rawKey, 0f);
                }
            }

            string[] known = StateOwnershipPolicy
                .GetKnownPersonalPlayerGameResParameterKeys();
            for (int i = 0; i < known.Length; i++)
            {
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[i]);
                if (!IsExplicitKey(canonical) &&
                    !(isExplicit != null && isExplicit(canonical)))
                {
                    if (!canMutate()) return false;
                    target.Set(canonical, 0f);
                }
            }
            return canMutate();
        }

        /// <summary>
        /// Captures every character-owned, non-explicit parameter of the source
        /// bag. Conflicting legacy aliases fail the capture instead of depending
        /// on list order, and every known personal key is captured explicitly so
        /// absence can never fall back to the downloaded host clone.
        /// </summary>
        internal static bool Capture(
            GameRes source,
            Func<string, bool> isExplicit,
            IList<PersonalCharacterParameter> destination,
            out string error)
        {
            return Capture(source, isExplicit, destination, null, out error);
        }

        internal static bool Capture(
            GameRes source,
            Func<string, bool> isExplicit,
            IList<PersonalCharacterParameter> destination,
            Func<bool> isCurrent,
            out string error)
        {
            if (source == null || destination == null)
            {
                error = "character parameter source is unavailable";
                return false;
            }

            var values = new Dictionary<string, float>(StringComparer.Ordinal);
            var exactKeys = new HashSet<string>(StringComparer.Ordinal);
            var conflictingAliases = new HashSet<string>(StringComparer.Ordinal);
            if (isCurrent != null && !isCurrent())
            {
                error = "character parameter capture authority changed";
                return false;
            }
            var rawKeys = new List<string>(source.Types);
            for (int i = 0; i < rawKeys.Count; i++)
            {
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter capture authority changed";
                    return false;
                }
                string rawKey = rawKeys[i];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(rawKey);
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical);
                if (rule.Ownership != StateOwnershipKind.Character ||
                    IsExplicitKey(canonical) ||
                    (isExplicit != null && isExplicit(canonical)))
                {
                    continue;
                }
                if (string.IsNullOrEmpty(canonical) ||
                    canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                {
                    error = "character parameter key exceeds its bound";
                    return false;
                }

                float value = source.Get(rawKey, 0f);
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter source changed during a native getter";
                    return false;
                }
                if (!IsFiniteInRange(
                        value,
                        -MaxScalarMagnitude,
                        MaxScalarMagnitude))
                {
                    error =
                        $"character parameter '{canonical}' has an invalid value";
                    return false;
                }

                bool isExact = string.Equals(
                    rawKey,
                    canonical,
                    StringComparison.Ordinal);
                if (!values.TryGetValue(canonical, out float existing))
                {
                    values.Add(canonical, value);
                    if (isExact)
                        exactKeys.Add(canonical);
                }
                else if (isExact)
                {
                    if (exactKeys.Contains(canonical) && existing != value)
                    {
                        error =
                            $"character parameter '{canonical}' is duplicated";
                        return false;
                    }
                    values[canonical] = value;
                    exactKeys.Add(canonical);
                }
                else if (!exactKeys.Contains(canonical) && existing != value)
                {
                    conflictingAliases.Add(canonical);
                }
            }

            foreach (string canonical in conflictingAliases)
            {
                if (!exactKeys.Contains(canonical))
                {
                    error =
                        $"character parameter '{canonical}' has conflicting aliases";
                    return false;
                }
            }

            // Include explicit zero for every known non-special personal key.
            // Presence therefore cannot fall back to the downloaded host clone.
            string[] known = StateOwnershipPolicy
                .GetKnownPersonalPlayerGameResParameterKeys();
            for (int i = 0; i < known.Length; i++)
            {
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter capture authority changed";
                    return false;
                }
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[i]);
                if (IsExplicitKey(canonical) ||
                    (isExplicit != null && isExplicit(canonical)) ||
                    values.ContainsKey(canonical))
                {
                    continue;
                }
                float value = source.Get(canonical, 0f);
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter source changed during a native getter";
                    return false;
                }
                values.Add(canonical, value);
            }

            if (values.Count > MaxParameters)
            {
                error =
                    $"character parameter count {values.Count} exceeds its bound";
                return false;
            }

            var keys = new List<string>(values.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter capture authority changed";
                    return false;
                }
                string key = keys[i];
                destination.Add(new PersonalCharacterParameter(key, values[key]));
            }

            if (isCurrent != null && !isCurrent())
            {
                destination.Clear();
                error = "character parameter capture authority changed before publication";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Fresh-bootstrap capture from an early, callback-free copy of the
        /// exact GameRes vectors. Unlike the ordinary capture overload this
        /// never calls GameRes.Get or another native getter; the caller fences
        /// each policy callback against the still-current source snapshot.
        /// </summary>
        internal static bool CaptureRawSnapshot(
            string[] rawKeys,
            float[] rawValues,
            Func<string, bool> isExplicit,
            IList<PersonalCharacterParameter> destination,
            Func<bool> isCurrent,
            out string error)
        {
            if (rawKeys == null || rawValues == null || destination == null ||
                rawKeys.Length != rawValues.Length || rawKeys.Length > 4096)
            {
                error = "character parameter snapshot is unavailable or unsupported";
                return false;
            }

            bool Current()
            {
                return isCurrent == null || isCurrent();
            }

            bool TryIsExplicit(string key, out bool result)
            {
                result = false;
                if (!Current()) return false;
                result = isExplicit != null && isExplicit(key);
                return Current();
            }

            bool TryGetRawValue(string key, float missingDefault,
                out float value)
            {
                value = missingDefault;
                for (int index = 0; index < rawKeys.Length; index++)
                    if (string.Equals(rawKeys[index], key, StringComparison.Ordinal))
                    {
                        value = rawValues[index];
                        return true;
                    }
                return true;
            }

            var values = new Dictionary<string, float>(StringComparer.Ordinal);
            var exactKeys = new HashSet<string>(StringComparer.Ordinal);
            var conflictingAliases = new HashSet<string>(StringComparer.Ordinal);
            if (!Current())
            {
                error = "character parameter snapshot owner changed";
                return false;
            }

            for (int index = 0; index < rawKeys.Length; index++)
            {
                if (!Current())
                {
                    error = "character parameter snapshot owner changed";
                    return false;
                }
                string rawKey = rawKeys[index];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(rawKey);
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical);
                if (rule.Ownership != StateOwnershipKind.Character ||
                    IsExplicitKey(canonical) ||
                    !TryIsExplicit(canonical, out bool explicitKey))
                {
                    if (!Current())
                    {
                        error = "character parameter snapshot owner changed";
                        return false;
                    }
                    continue;
                }
                if (explicitKey) continue;
                if (string.IsNullOrEmpty(canonical) ||
                    canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                {
                    error = $"character parameter '{canonical}' exceeds its bound";
                    return false;
                }

                float value = rawValues[index];
                if (!IsFiniteInRange(value, -MaxScalarMagnitude,
                        MaxScalarMagnitude))
                {
                    error = $"character parameter '{canonical}' has an invalid value";
                    return false;
                }

                bool isExact = string.Equals(rawKey, canonical,
                    StringComparison.Ordinal);
                if (!values.TryGetValue(canonical, out float existing))
                {
                    values.Add(canonical, value);
                    if (isExact) exactKeys.Add(canonical);
                }
                else if (isExact)
                {
                    if (exactKeys.Contains(canonical) && existing != value)
                    {
                        error = $"character parameter '{canonical}' is duplicated";
                        return false;
                    }
                    values[canonical] = value;
                    exactKeys.Add(canonical);
                }
                else if (!exactKeys.Contains(canonical) && existing != value)
                {
                    conflictingAliases.Add(canonical);
                }
            }

            foreach (string canonical in conflictingAliases)
                if (!exactKeys.Contains(canonical))
                {
                    error = $"character parameter '{canonical}' has conflicting aliases";
                    return false;
                }

            string[] known = StateOwnershipPolicy
                .GetKnownPersonalPlayerGameResParameterKeys();
            for (int index = 0; index < known.Length; index++)
            {
                if (!Current())
                {
                    error = "character parameter snapshot owner changed";
                    return false;
                }
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[index]);
                if (IsExplicitKey(canonical) ||
                    !TryIsExplicit(canonical, out bool explicitKey))
                {
                    if (!Current())
                    {
                        error = "character parameter snapshot owner changed";
                        return false;
                    }
                    continue;
                }
                if (explicitKey || values.ContainsKey(canonical)) continue;
                if (!TryGetRawValue(canonical, 0f, out float value) ||
                    !IsFiniteInRange(value, -MaxScalarMagnitude,
                        MaxScalarMagnitude))
                {
                    error = $"character parameter '{canonical}' has an invalid value";
                    return false;
                }
                values.Add(canonical, value);
            }

            if (values.Count > MaxParameters)
            {
                error = "character parameter collection exceeds its bound";
                return false;
            }

            var keys = new List<string>(values.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int index = 0; index < keys.Count; index++)
            {
                if (!Current())
                {
                    error = "character parameter snapshot owner changed";
                    return false;
                }
                string key = keys[index];
                destination.Add(new PersonalCharacterParameter(key, values[key]));
            }
            if (!Current())
            {
                destination.Clear();
                error = "character parameter snapshot owner changed before publication";
                return false;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Validates a decoded record's parameter list before any of it reaches a
        /// live bag: every key must still classify as personal character state,
        /// must not be an explicit key, must be stored in its canonical spelling,
        /// must be unique, and must be a finite in-range scalar.
        /// </summary>
        internal static bool Validate(
            IList<PersonalCharacterParameter> values,
            Func<string, bool> isExplicit,
            out string error)
        {
            return Validate(values, isExplicit, null, out error);
        }

        internal static bool Validate(
            IList<PersonalCharacterParameter> values,
            Func<string, bool> isExplicit,
            Func<bool> isCurrent,
            out string error)
        {
            if (values == null)
            {
                error = "character parameter record is unavailable";
                return false;
            }
            if (values.Count > MaxParameters)
            {
                error = "character parameter collection exceeds its bound";
                return false;
            }

            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < values.Count; i++)
            {
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter validation authority changed";
                    return false;
                }
                PersonalCharacterParameter parameter = values[i];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(parameter.Key);
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical);
                if (string.IsNullOrEmpty(canonical) ||
                    canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                    !string.Equals(parameter.Key, canonical, StringComparison.Ordinal) ||
                    rule.Ownership != StateOwnershipKind.Character ||
                    IsExplicitKey(canonical))
                {
                    error = "character parameter record is invalid";
                    return false;
                }

                bool explicitKey = isExplicit != null && isExplicit(canonical);
                if (isCurrent != null && !isCurrent())
                {
                    error = "character parameter validation authority changed";
                    return false;
                }
                if (explicitKey ||
                    !keys.Add(canonical) ||
                    !IsFiniteInRange(
                        parameter.Value,
                        -MaxScalarMagnitude,
                        MaxScalarMagnitude))
                {
                    error = "character parameter record is invalid";
                    return false;
                }
            }

            if (isCurrent != null && !isCurrent())
            {
                error = "character parameter validation authority changed before publication";
                return false;
            }

            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Fills every known personal key an older record could not serialize.
        /// Sin counters adopt their audited legacy default; every other key is an
        /// explicit zero, never the downloaded host's value.
        /// </summary>
        internal static void PopulateLegacyDefaults(
            IList<PersonalCharacterParameter> destination,
            Func<string, bool> isExplicit)
        {
            if (destination == null)
                return;

            string[] known = StateOwnershipPolicy
                .GetKnownPersonalPlayerGameResParameterKeys();
            for (int i = 0; i < known.Length; i++)
            {
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(known[i]);
                if (IsExplicitKey(canonical) ||
                    (isExplicit != null && isExplicit(canonical)))
                {
                    continue;
                }

                float value = LegacySinKeys.Contains(canonical)
                    ? LegacySinDefault
                    : 0f;
                destination.Add(new PersonalCharacterParameter(canonical, value));
            }
        }

        internal static bool IsFiniteInRange(
            float value,
            float minimum,
            float maximum)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                   value >= minimum && value <= maximum;
        }

        /// <summary>
        /// Writes the lane's record frame: a bounded count followed by each key
        /// and its value. The frame is size-checked before writing so an
        /// oversized lane is refused rather than truncated.
        /// </summary>
        internal static void WriteRecord(
            BinaryWriter writer,
            IList<PersonalCharacterParameter> values)
        {
            if (writer == null)
                throw new ArgumentNullException(nameof(writer));

            int count = values?.Count ?? 0;
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                writer.Write(values[i].Key ?? string.Empty);
                writer.Write(values[i].Value);
            }
        }

        /// <summary>
        /// Reads the lane's record frame. A count outside the bound is refused
        /// before any value is read, so a damaged record cannot allocate or
        /// install an unbounded parameter set.
        /// </summary>
        internal static List<PersonalCharacterParameter> Read(
            BinaryReader reader)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            int count = reader.ReadInt32();
            if (count < 0 || count > MaxParameters)
            {
                throw new InvalidDataException(
                    $"invalid character parameter count {count}");
            }

            var result = new List<PersonalCharacterParameter>(count);
            for (int i = 0; i < count; i++)
            {
                string key = reader.ReadString();
                float value = reader.ReadSingle();
                result.Add(new PersonalCharacterParameter(key, value));
            }
            return result;
        }
    }
}
