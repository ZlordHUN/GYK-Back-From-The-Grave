using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Measures only the primitive SmartSerializer wire grammar using detached,
    /// code-owned DTOs. It never inspects received bytes or touches GameSave.
    /// </summary>
    internal static class NativeSerializerWireProfileProbe
    {
        private static int probeActive;

        [Serializable]
        private sealed class ProbeRecord
        {
            public bool boolean_value;
            public int integer_value;
            public long long_value;
            public float single_value;
            public double double_value;
            public byte byte_value;
            public char character_value;
            public ProbeEnum32 enum_value;
            public ProbeEnum64 enum64_value;
            public string unicode_value;
            public string repeated_a;
            public string repeated_b;
            public string raw_long_value;
            public string empty_value;
            public string null_value;
            public List<int> list_value;
            public int[] array_value;
            public byte[] bytes_value;
            public ProbeChild child_value;
            public Vector2 vector2_value;
            public Vector3 vector3_value;
            public Quaternion quaternion_value;
        }

        [Serializable]
        private sealed class ProbeChild
        {
            public int child_number;
            public string child_text;
        }

        private enum ProbeEnum32
        {
            Zero = 0,
            One = 1,
            Seven = 7,
            Negative = -13
        }

        private enum ProbeEnum64 : long
        {
            Zero = 0,
            One = 1,
            Large = 0x102030405060708L,
            Negative = -900000000000L
        }

        internal static bool TryProbe(
            out NativeSaveBinaryPreflight.Profile primitiveProfile,
            out byte[] exemplarBytes, out string error)
        {
            return TryProbe(null, out primitiveProfile, out exemplarBytes,
                out error);
        }

        internal static bool TryProbe(Func<bool> ownerStillCurrent,
            out NativeSaveBinaryPreflight.Profile primitiveProfile,
            out byte[] exemplarBytes, out string error)
        {
            primitiveProfile = null;
            exemplarBytes = null;
            error = "native serializer primitive wire grammar has not been established";
            if (Interlocked.CompareExchange(ref probeActive, 1, 0) != 0)
            {
                error = "another native serializer wire probe is already active";
                return false;
            }

            try
            {
                if (!IsOwnerCurrent(ownerStillCurrent))
                {
                    error = "the exact native owner changed before detached primitive probing";
                    return false;
                }
                return TryProbeCore(ownerStillCurrent, out primitiveProfile,
                    out exemplarBytes, out error);
            }
            catch (Exception)
            {
                primitiveProfile = null;
                exemplarBytes = null;
                error = "native serializer primitive wire probe failed safely";
                return false;
            }
            finally { Volatile.Write(ref probeActive, 0); }
        }

        private static bool TryProbeCore(
            Func<bool> ownerStillCurrent,
            out NativeSaveBinaryPreflight.Profile primitiveProfile,
            out byte[] exemplarBytes, out string error)
        {
            primitiveProfile = null;
            exemplarBytes = null;
            error = "code-owned SmartSerializer probes did not agree on a closed primitive grammar";

            var values = new ProbeRecord[4];
            var serialized = new byte[values.Length][];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = ProbeValues(i);
                if (!IsOwnerCurrent(ownerStillCurrent))
                {
                    error = "the exact native owner changed before detached primitive serialization";
                    return false;
                }
                serialized[i] = SmartSerializer.Serialize<ProbeRecord>(values[i]);
                if (!IsOwnerCurrent(ownerStillCurrent) ||
                    !HasBoundedHeader(serialized[i]))
                {
                    error = "the exact native owner changed or code-owned primitive probe output is outside its bounded frame";
                    return false;
                }
                if (i > 0 && !SameHeaderToken(serialized[0], serialized[i]))
                {
                    error = "native serializer header bytes vary across diversified code-owned probes";
                    return false;
                }
            }

            byte[] token = new byte[NativeSaveBinaryPreflight.HeaderBytes - 8];
            Buffer.BlockCopy(serialized[0], 8, token, 0, token.Length);
            NativeSaveBinaryPreflight.TypeShape probeShape = BuildProbeShape();
            if (probeShape == null)
            {
                error = "code-owned primitive probe schema could not be built";
                return false;
            }

            var candidates = new List<NativeSaveBinaryPreflight.Profile>();
            foreach (NativeSaveBinaryPreflight.TextLayout table in Enum.GetValues(
                         typeof(NativeSaveBinaryPreflight.TextLayout)))
                foreach (NativeSaveBinaryPreflight.TextLayout raw in Enum.GetValues(
                             typeof(NativeSaveBinaryPreflight.TextLayout)))
                    for (int tableXor = 0; tableXor < 2; tableXor++)
                        for (int rawXor = 0; rawXor < 2; rawXor++)
                            foreach (NativeSaveBinaryPreflight.CharacterLayout character in Enum.GetValues(
                                         typeof(NativeSaveBinaryPreflight.CharacterLayout)))
                                for (int characterXor = 0; characterXor < 2; characterXor++)
                                {
                                    var candidate = new NativeSaveBinaryPreflight.Profile
                                    {
                                        HeaderToken = token,
                                        Enums = NativeSaveBinaryPreflight.EnumEncoding.NativeValueRecord,
                                        Strings = new NativeSaveBinaryPreflight.StringProfile
                                        {
                                            TableLayout = table,
                                            RawLayout = raw,
                                            TableXorLowCharacters = tableXor != 0,
                                            RawXorLowCharacters = rawXor != 0,
                                            CharacterLayout = character,
                                            XorCharacter = characterXor != 0
                                        },
                                        Root = probeShape
                                    };

                                    bool matches = true;
                                    for (int i = 0; i < serialized.Length; i++)
                                    {
                                        if (!NativeSaveBinaryPreflight.TryValidateProbe(serialized[i],
                                                candidate, out NativeSaveBinaryPreflight.ProbeObservation observation,
                                                out _) || !ObservationMatches(observation, values[i]))
                                        {
                                            matches = false;
                                            break;
                                        }
                                    }
                                    if (matches) candidates.Add(candidate);
                                }

            if (candidates.Count != 1)
            {
                error = "native serializer string, character or enum framing is ambiguous or unsupported";
                return false;
            }

            // Only bounded, header-consistent and fully scanned bytes reach the
            // native DTO deserializer. These are detached code-owned probes.
            for (int i = 0; i < serialized.Length; i++)
                if (!RoundTrips(serialized[i], values[i], ownerStillCurrent))
                {
                    error = "detached SmartSerializer primitive round-trip differs from its code-owned values";
                    return false;
                }

            NativeSaveBinaryPreflight.Profile selected = candidates[0];
            primitiveProfile = new NativeSaveBinaryPreflight.Profile
            {
                HeaderToken = (byte[])token.Clone(),
                Strings = selected.Strings,
                Root = selected.Root,
                Enums = selected.Enums
            };
            exemplarBytes = (byte[])serialized[0].Clone();
            if (!IsOwnerCurrent(ownerStillCurrent))
            {
                primitiveProfile = null;
                exemplarBytes = null;
                error = "the exact native owner changed after detached primitive probing";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool IsOwnerCurrent(Func<bool> ownerStillCurrent)
        {
            if (ownerStillCurrent == null) return true;
            try { return ownerStillCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool HasBoundedHeader(byte[] bytes) =>
            bytes != null && bytes.Length >= NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) &&
            bytes.Length <= NativeSaveBinaryPreflight.MaxBytes;

        private static NativeSaveBinaryPreflight.TypeShape BuildProbeShape()
        {
            var child = new NativeSaveBinaryPreflight.TypeShape { Name = typeof(ProbeChild).FullName };
            Add(child, "child_number", NativeSaveBinaryPreflight.Kind.Int32);
            Add(child, "child_text", NativeSaveBinaryPreflight.Kind.String);
            var root = new NativeSaveBinaryPreflight.TypeShape { Name = typeof(ProbeRecord).FullName };
            Add(root, "boolean_value", NativeSaveBinaryPreflight.Kind.Boolean);
            Add(root, "integer_value", NativeSaveBinaryPreflight.Kind.Int32);
            Add(root, "long_value", NativeSaveBinaryPreflight.Kind.Int64);
            Add(root, "single_value", NativeSaveBinaryPreflight.Kind.Single);
            Add(root, "double_value", NativeSaveBinaryPreflight.Kind.Double);
            Add(root, "byte_value", NativeSaveBinaryPreflight.Kind.Byte);
            Add(root, "character_value", NativeSaveBinaryPreflight.Kind.Character);
            var enum32 = Make("enum_value", NativeSaveBinaryPreflight.Kind.Enum32);
            enum32.EnumType = typeof(ProbeEnum32);
            Add(root, enum32);
            var enum64 = Make("enum64_value", NativeSaveBinaryPreflight.Kind.Enum64);
            enum64.EnumType = typeof(ProbeEnum64);
            Add(root, enum64);
            Add(root, "unicode_value", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "repeated_a", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "repeated_b", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "raw_long_value", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "empty_value", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "null_value", NativeSaveBinaryPreflight.Kind.String);
            Add(root, "list_value", NativeSaveBinaryPreflight.Kind.List, element:
                Make("$element", NativeSaveBinaryPreflight.Kind.Int32));
            Add(root, "array_value", NativeSaveBinaryPreflight.Kind.Array, element:
                Make("$element", NativeSaveBinaryPreflight.Kind.Int32));
            Add(root, "bytes_value", NativeSaveBinaryPreflight.Kind.ByteArray);
            Add(root, "child_value", NativeSaveBinaryPreflight.Kind.Record, record: child);
            Add(root, "vector2_value", NativeSaveBinaryPreflight.Kind.Vector2);
            Add(root, "vector3_value", NativeSaveBinaryPreflight.Kind.Vector3);
            Add(root, "quaternion_value", NativeSaveBinaryPreflight.Kind.Quaternion);
            return root;
        }

        private static NativeSaveBinaryPreflight.FieldShape Make(string name,
            NativeSaveBinaryPreflight.Kind kind) => new NativeSaveBinaryPreflight.FieldShape
        {
            Name = name,
            Hash = NativeSaveBinaryPreflight.StableHash(name),
            Kind = kind,
            AllowNull = false
        };

        private static NativeSaveBinaryPreflight.FieldShape Make(string name,
            NativeSaveBinaryPreflight.Kind kind,
            NativeSaveBinaryPreflight.TypeShape record = null,
            NativeSaveBinaryPreflight.FieldShape element = null) => new NativeSaveBinaryPreflight.FieldShape
        {
            Name = name,
            Hash = NativeSaveBinaryPreflight.StableHash(name),
            Kind = kind,
            Record = record,
            Element = element,
            AllowNull = kind == NativeSaveBinaryPreflight.Kind.Record ||
                        kind == NativeSaveBinaryPreflight.Kind.String ||
                        kind == NativeSaveBinaryPreflight.Kind.List ||
                        kind == NativeSaveBinaryPreflight.Kind.Array ||
                        kind == NativeSaveBinaryPreflight.Kind.ByteArray
        };

        private static void Add(NativeSaveBinaryPreflight.TypeShape shape, string name,
            NativeSaveBinaryPreflight.Kind kind,
            NativeSaveBinaryPreflight.TypeShape record = null,
            NativeSaveBinaryPreflight.FieldShape element = null) =>
            Add(shape, Make(name, kind, record, element));

        private static void Add(NativeSaveBinaryPreflight.TypeShape shape,
            NativeSaveBinaryPreflight.FieldShape field)
        {
            if (!shape.TryAddField(field))
                throw new InvalidOperationException("Code-owned probe schema collision: " + field.Name);
        }

        private static ProbeRecord ProbeValues(int variant)
        {
            char[] characters = { 'A', 'é', '漢', 'm' };
            ProbeEnum32[] enums32 =
                { ProbeEnum32.Zero, ProbeEnum32.One, ProbeEnum32.Seven, ProbeEnum32.Negative };
            ProbeEnum64[] enums64 =
                { ProbeEnum64.Zero, ProbeEnum64.One, ProbeEnum64.Large, ProbeEnum64.Negative };
            string longText = "raw-" + new string('r', 40) + "é漢🙂\0m";
            return new ProbeRecord
            {
                boolean_value = variant != 0,
                integer_value = variant == 0 ? 0 : -217 - variant,
                long_value = variant == 0 ? 0L : 0x102030405060708L + variant,
                single_value = variant == 0 ? 0f : 13.375f + variant,
                double_value = variant == 0 ? 0d : -12345.625d - variant,
                byte_value = variant == 0 ? (byte)0 : (byte)(231 - variant),
                character_value = characters[variant],
                enum_value = enums32[variant],
                enum64_value = enums64[variant],
                unicode_value = "A\0m-é漢🙂",
                repeated_a = "repeat",
                repeated_b = "repeat",
                raw_long_value = longText,
                empty_value = string.Empty,
                null_value = null,
                list_value = variant == 0 ? new List<int>() : new List<int> { -3, 0, 19 },
                array_value = variant == 0 ? new int[0] : new[] { 4, -8 },
                bytes_value = variant == 0 ? new byte[0] : new byte[] { 0, 13, 109, 255 },
                child_value = variant == 0 ? null : new ProbeChild
                {
                    child_number = 29 + variant,
                    child_text = "nested λ"
                },
                vector2_value = variant == 0 ? Vector2.zero : new Vector2(4.25f, -7.5f),
                vector3_value = variant == 0 ? Vector3.zero : new Vector3(2.5f, 3.75f, -11.125f),
                quaternion_value = variant == 0 ? Quaternion.identity :
                    new Quaternion(0.125f, -0.25f, 0.5f, 0.75f)
            };
        }

        private static bool RoundTrips(byte[] bytes, ProbeRecord expected,
            Func<bool> ownerStillCurrent)
        {
            if (!HasBoundedHeader(bytes) || !IsOwnerCurrent(ownerStillCurrent))
                return false;
            try
            {
                ProbeRecord actual = SmartSerializer.Deserialize<ProbeRecord>(bytes);
                return IsOwnerCurrent(ownerStillCurrent) && actual != null &&
                    actual.boolean_value == expected.boolean_value &&
                    actual.integer_value == expected.integer_value && actual.long_value == expected.long_value &&
                    actual.single_value.Equals(expected.single_value) && actual.double_value.Equals(expected.double_value) &&
                    actual.byte_value == expected.byte_value && actual.character_value == expected.character_value &&
                    actual.enum_value == expected.enum_value && actual.enum64_value == expected.enum64_value &&
                    actual.unicode_value == expected.unicode_value && actual.repeated_a == expected.repeated_a &&
                    actual.repeated_b == expected.repeated_b && actual.raw_long_value == expected.raw_long_value &&
                    actual.empty_value == expected.empty_value && actual.null_value == expected.null_value &&
                    Equal(actual.list_value, expected.list_value) && Equal(actual.array_value, expected.array_value) &&
                    Equal(actual.bytes_value, expected.bytes_value) && Equal(actual.child_value, expected.child_value) &&
                    actual.vector2_value.Equals(expected.vector2_value) &&
                    actual.vector3_value.Equals(expected.vector3_value) &&
                    actual.quaternion_value.Equals(expected.quaternion_value);
            }
            catch (Exception) { return false; }
        }

        private static bool ObservationMatches(NativeSaveBinaryPreflight.ProbeObservation observation,
            ProbeRecord expected)
        {
            if (observation == null || observation.Characters.Count != 1 ||
                observation.Characters[0] != expected.character_value || observation.TableStrings == null)
                return false;

            return observation.TableStrings.Contains(expected.unicode_value, StringComparer.Ordinal) &&
                observation.TableStrings.Contains(expected.repeated_a, StringComparer.Ordinal) &&
                observation.TableStrings.Count(text => text == expected.repeated_a) == 1 &&
                (expected.child_value == null || observation.TableStrings.Contains(
                    expected.child_value.child_text, StringComparer.Ordinal)) &&
                observation.RawStrings.Contains(expected.raw_long_value, StringComparer.Ordinal);
        }

        private static bool SameHeaderToken(byte[] first, byte[] second)
        {
            if (!HasBoundedHeader(first) || !HasBoundedHeader(second)) return false;
            for (int i = 8; i < NativeSaveBinaryPreflight.HeaderBytes; i++)
                if (first[i] != second[i]) return false;
            return true;
        }

        private static bool Equal<T>(IList<T> left, IList<T> right)
        {
            if (left == null || right == null) return ReferenceEquals(left, right);
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (!EqualityComparer<T>.Default.Equals(left[i], right[i])) return false;
            return true;
        }

        private static bool Equal(ProbeChild left, ProbeChild right) =>
            left == null || right == null ? left == right :
                left.child_number == right.child_number && left.child_text == right.child_text;
    }
}
