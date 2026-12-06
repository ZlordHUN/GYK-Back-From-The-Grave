using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A bounded, deterministic encoding of the fixed initial-map record body.
    /// This is only a record fragment: it has no native save header, string
    /// table, GameSave wrapper, or claim of custom-callback equivalence.
    /// </summary>
    internal sealed class NativeBootstrapMapBinaryFragment
    {
        private const int ReservedWrapperBytes =
            NativeSaveBinaryPreflight.HeaderBytes + sizeof(int);
        private const int MaximumFragmentBytes =
            NativeSaveBinaryPreflight.MaxBytes - ReservedWrapperBytes;
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        private static readonly string[] ExpectedRecordClosure =
        {
            "SerializableGameMap",
            "SerializedTechPointDrop",
            "DungeonGenerator.IntVector2",
            "WorldGameObject.SerializableEvents",
            "BaseCharacterIdle.SerializableCharacterIdle",
            "Item",
            "CraftDefinition.MultiqualityCraftResult",
            "GameRes",
            "SmartExpression",
            "CraftComponent.CraftQueueItem",
            "MobSpawner.SerializableSpawner",
            "SerializableWGO",
            "SerializableWGO.SerializableChunk",
            "SerializableWGO.SerializableCraft",
            "SerializableWGO.SerializebleMovementComponent",
            "SerializableWGO.SerializeblePorterStation",
            "TechPointsSpawner.Type",
            "BaseCharacterIdle.IdleState",
            "ItemDefinition.EquipmentType",
            "MovementComponent.MovementState",
            "PorterStation.PorterState"
        };

        private enum ValueKind
        {
            Boolean,
            Int32,
            Int64,
            Single,
            Double,
            Byte,
            Character,
            String,
            Enum32,
            Enum64,
            Vector2,
            Vector3,
            Quaternion,
            NullOnlyReference,
            Record,
            List,
            Array,
            ByteArray
        }

        private sealed class FieldSchema
        {
            internal string Name;
            internal int Hash;
            internal ValueSchema Value;
        }

        private sealed class ValueSchema
        {
            internal Type Type;
            internal string TypeName;
            internal ValueKind Kind;
            internal bool InitialGameSave;
            internal ValueSchema Element;
            internal FieldSchema[] Fields;
        }

        private sealed class Budget
        {
            internal int SnapshotNodes;
            internal int SnapshotFields;
            internal int SnapshotCollections;
            internal int WireNodes;
            internal int WireFields;
            internal int WireCollections;
            internal int StringEntries;
            internal long StringUnits;
            internal long Bytes;
            internal long MaximumBytes = MaximumFragmentBytes;
        }

        private sealed class Writer
        {
            private readonly byte[] bytes;
            internal int Position;

            internal bool CanWrite(int count) => count >= 0 &&
                Position >= 0 && Position <= bytes.Length - count;

            internal Writer(byte[] output, int start = 0)
            {
                bytes = output;
                Position = start;
            }

            internal void WriteByte(byte value) => bytes[Position++] = value;

            internal void WriteInt32(int value)
            {
                bytes[Position++] = (byte)value;
                bytes[Position++] = (byte)(value >> 8);
                bytes[Position++] = (byte)(value >> 16);
                bytes[Position++] = (byte)(value >> 24);
            }

            internal void WriteInt64(long value)
            {
                ulong bits = unchecked((ulong)value);
                for (int i = 0; i < sizeof(long); i++)
                    bytes[Position++] = (byte)(bits >> (i * 8));
            }

            internal void WriteSingle(float value) =>
                WriteInt32(FloatBits.FromSingle(value));

            internal void WriteDouble(double value) =>
                WriteInt64(DoubleBits.FromDouble(value));

            internal void WriteCharacter(char value, int count)
            {
                if (count == 1) bytes[Position++] = (byte)value;
                else if (count == 2)
                {
                    bytes[Position++] = (byte)(0xc0 | (value >> 6));
                    bytes[Position++] = (byte)(0x80 | (value & 0x3f));
                }
                else
                {
                    bytes[Position++] = (byte)(0xe0 | (value >> 12));
                    bytes[Position++] = (byte)(0x80 | ((value >> 6) & 0x3f));
                    bytes[Position++] = (byte)(0x80 | (value & 0x3f));
                }
            }

            internal void WriteUtf8(string value, int byteCount)
            {
                int written = StrictUtf8.GetBytes(value, 0, value.Length,
                    bytes, Position);
                if (written != byteCount)
                    throw new InvalidOperationException(
                        "Strict UTF-8 byte count changed during fragment writing.");
                Position += written;
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] private float value;
            [FieldOffset(0)] private int bits;
            internal static int FromSingle(float input)
            {
                var union = new FloatBits { value = input };
                return union.bits;
            }
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct DoubleBits
        {
            [FieldOffset(0)] private double value;
            [FieldOffset(0)] private long bits;
            internal static long FromDouble(double input)
            {
                var union = new DoubleBits { value = input };
                return union.bits;
            }
        }

        private readonly byte[] bytes;

        private NativeBootstrapMapBinaryFragment(byte[] encoded)
        {
            bytes = encoded;
        }

        internal int Length => bytes.Length;

        /// <summary>Returns a private copy; the retained bytes never escape.</summary>
        internal byte[] CopyBytes() => (byte[])bytes.Clone();

        internal static bool TryCreate(NativeBootstrapMapFieldSnapshot snapshot,
            NativeSaveBinaryPreflight.Profile primitiveProfile,
            out NativeBootstrapMapBinaryFragment fragment, out string error)
        {
            fragment = null;
            error = "the frozen native map has no supported primitive wire profile";
            if (snapshot == null || snapshot.Root == null ||
                !HasSupportedPrimitiveProfile(primitiveProfile))
                return false;

            try
            {
                var recordTypes = new HashSet<string>(StringComparer.Ordinal);
                var schemaTypes = new Dictionary<Type, ValueSchema>();
                if (!TryBuildSchema(typeof(SerializableGameMap), schemaTypes,
                        recordTypes, out ValueSchema rootSchema, out error) ||
                    !HasExactRecordClosure(recordTypes))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the reachable native map type closure differs from its fixed schema";
                    return false;
                }

                var measure = new Budget();
                if (!TryWalkRoot(snapshot.Root, rootSchema, measure, null,
                        out error))
                    return false;
                if (measure.Bytes < sizeof(int) ||
                    measure.Bytes > MaximumFragmentBytes)
                {
                    error = "the native map fragment exceeds its reserved bounded output size";
                    return false;
                }

                var output = new byte[(int)measure.Bytes];
                var writeBudget = new Budget();
                var writer = new Writer(output);
                if (!TryWalkRoot(snapshot.Root, rootSchema, writeBudget,
                        writer, out error) || writer.Position != output.Length ||
                    writeBudget.Bytes != measure.Bytes)
                {
                    error = "the immutable native map fragment did not match its measured output";
                    return false;
                }

                fragment = new NativeBootstrapMapBinaryFragment(output);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                fragment = null;
                error = "the pure native map fragment encoder failed safely: " +
                    exception.GetType().Name;
                return false;
            }
        }

        internal static bool TryCreateInitialGameSaveFrame(
            NativeBootstrapInitialGameSaveSnapshot snapshot,
            NativeSerializerInitialGameSaveProfile rootProfile,
            out NativeBootstrapInitialGameSaveBinary frame, out string error) =>
            NativeBootstrapInitialGameSaveBinary.TryCreate(snapshot,
                rootProfile, out frame, out error);

        internal static bool TryEncodeInitialGameSaveFrame(
            NativeBootstrapInitialGameSaveSnapshot snapshot,
            NativeSaveBinaryPreflight.Profile profile,
            out byte[] encoded, out string error)
        {
            encoded = null;
            error = "the initial GameSave root has no detached native serializer evidence";
            if (snapshot == null || snapshot.Root == null || profile == null)
                return false;

            try
            {
                if (profile == null || profile.Root == null ||
                    profile.Root.Name != NativeSaveIngressSchema.CanonicalTypeName(
                        typeof(GameSave)) ||
                    profile.HeaderToken == null || profile.HeaderToken.Length !=
                        NativeSaveBinaryPreflight.HeaderBytes - 8 ||
                    !HasSupportedPrimitiveProfile(profile) ||
                    !TryValidateInitialGameSaveContractClosure(out error))
                    return false;

                var recordTypes = new HashSet<string>(StringComparer.Ordinal);
                var schemaTypes = new Dictionary<Type, ValueSchema>();
                if (!TryBuildSchemaCore(typeof(GameSave), schemaTypes,
                        recordTypes, true, out ValueSchema rootSchema, out error))
                    return false;

                var measure = new Budget
                {
                    Bytes = NativeSaveBinaryPreflight.HeaderBytes,
                    MaximumBytes = NativeSaveBinaryPreflight.MaxBytes
                };
                if (!TryWalkRoot(snapshot.Root, rootSchema, measure, null,
                        out error) ||
                    !TryAddBytes(measure, null, sizeof(int), out error) ||
                    measure.Bytes < NativeSaveBinaryPreflight.HeaderBytes +
                        sizeof(int) ||
                    measure.Bytes > NativeSaveBinaryPreflight.MaxBytes)
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the initial native GameSave frame exceeds its combined bounded output size";
                    return false;
                }

                var output = new byte[(int)measure.Bytes];
                var writeBudget = new Budget
                {
                    Bytes = NativeSaveBinaryPreflight.HeaderBytes,
                    MaximumBytes = NativeSaveBinaryPreflight.MaxBytes
                };
                var writer = new Writer(output);
                writer.WriteInt64(measure.Bytes - sizeof(int));
                for (int i = 0; i < profile.HeaderToken.Length; i++)
                    writer.WriteByte(profile.HeaderToken[i]);

                if (!TryWalkRoot(snapshot.Root, rootSchema, writeBudget, writer,
                        out error) ||
                    !TryAddInt32(writeBudget, writer, 0, out error) ||
                    writer.Position != output.Length ||
                    writeBudget.Bytes != measure.Bytes)
                {
                    encoded = null;
                    error = "the immutable initial GameSave frame differed from its bounded measurement";
                    return false;
                }

                encoded = output;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                encoded = null;
                error = "the pure initial GameSave frame encoder failed safely: " +
                    exception.GetType().Name;
                return false;
            }
        }

        internal static bool TryValidateInitialGameSaveContractClosure(
            out string error)
        {
            error = "the fixed initial GameSave serializer contract closure changed";
            try
            {
                Assembly assembly = typeof(GameSave).Assembly;
                Type[] gameTypes = assembly.GetTypes();
                int contractCount = 0;
                foreach (NativeSaveIngressSchema.TypeContract expected in
                    NativeSaveIngressSchema.Contracts)
                {
                    if (expected == null || string.IsNullOrEmpty(expected.Name))
                        return false;
                    Type match = null;
                    for (int i = 0; i < gameTypes.Length; i++)
                    {
                        Type candidate = gameTypes[i];
                        if (!string.Equals(NativeSaveIngressSchema.CanonicalTypeName(
                                candidate), expected.Name, StringComparison.Ordinal))
                            continue;
                        if (match != null) return false;
                        match = candidate;
                    }
                    if (match == null || !ReferenceEquals(match.Assembly, assembly) ||
                        !NativeSaveIngressSchema.TryValidateType(match, out _,
                            out error) ||
                        (expected.Kind != "enum" &&
                         !NativeSaveIngressSchema.TryValidateDeclaredFields(match,
                             out _, out error)) ||
                        !IsAllowedSerializationInterfaceSurface(match, out error))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "a fixed initial GameSave type or interface contract changed: " +
                                expected.Name;
                        return false;
                    }
                    contractCount++;
                }
                if (contractCount <= 0)
                {
                    error = "the fixed initial GameSave closure is empty";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "the fixed initial GameSave contract closure failed safely: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool HasSupportedPrimitiveProfile(
            NativeSaveBinaryPreflight.Profile profile)
        {
            if (profile == null) return false;
            NativeSaveBinaryPreflight.StringProfile strings = profile.Strings;
            if (strings == null) return false;

            // Copy only the mode values before the pure walk. Header bytes and
            // the probe DTO root shape never authorize a map record schema.
            NativeSaveBinaryPreflight.EnumEncoding enums = profile.Enums;
            NativeSaveBinaryPreflight.TextLayout tableLayout = strings.TableLayout;
            NativeSaveBinaryPreflight.TextLayout rawLayout = strings.RawLayout;
            bool tableXor = strings.TableXorLowCharacters;
            bool rawXor = strings.RawXorLowCharacters;
            NativeSaveBinaryPreflight.CharacterLayout characterLayout =
                strings.CharacterLayout;
            bool characterXor = strings.XorCharacter;
            return enums == NativeSaveBinaryPreflight.EnumEncoding.NativeValueRecord &&
                tableLayout == NativeSaveBinaryPreflight.TextLayout.Utf8Utf16UnitLength &&
                rawLayout == NativeSaveBinaryPreflight.TextLayout.Utf8Utf16UnitLength &&
                tableXor && !rawXor &&
                characterLayout == NativeSaveBinaryPreflight.CharacterLayout.Utf8SingleBmp &&
                !characterXor;
        }

        private static bool TryBuildSchema(Type type,
            Dictionary<Type, ValueSchema> cache, HashSet<string> recordTypes,
            out ValueSchema schema, out string error)
        {
            return TryBuildSchemaCore(type, cache, recordTypes, false,
                out schema, out error);
        }

        private static bool TryBuildSchemaCore(Type type,
            Dictionary<Type, ValueSchema> cache, HashSet<string> recordTypes,
            bool initialOnly, out ValueSchema schema, out string error)
        {
            if (cache.TryGetValue(type, out schema))
            {
                error = string.Empty;
                return true;
            }

            schema = new ValueSchema
            {
                Type = type,
                TypeName = NativeSaveIngressSchema.CanonicalTypeName(type),
                InitialGameSave = initialOnly
            };
            cache.Add(type, schema);
            if (initialOnly && (type == typeof(EnvironmentEngine.EnvironmentEngineData) ||
                type == typeof(TimeOfDay.SerializedTimeOfDay)))
            {
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(type,
                        out _, out error) ||
                    !IsAllowedSerializationInterfaceSurface(type, out error))
                    return false;
                if (type.IsValueType)
                {
                    error = "an initial-only null root record unexpectedly became a value type";
                    return false;
                }
                schema.Kind = ValueKind.NullOnlyReference;
                error = string.Empty;
                return true;
            }
            if (type == typeof(bool)) schema.Kind = ValueKind.Boolean;
            else if (type == typeof(int)) schema.Kind = ValueKind.Int32;
            else if (type == typeof(long)) schema.Kind = ValueKind.Int64;
            else if (type == typeof(float)) schema.Kind = ValueKind.Single;
            else if (type == typeof(double)) schema.Kind = ValueKind.Double;
            else if (type == typeof(byte)) schema.Kind = ValueKind.Byte;
            else if (type == typeof(char)) schema.Kind = ValueKind.Character;
            else if (type == typeof(string)) schema.Kind = ValueKind.String;
            else if (type == typeof(Vector2)) schema.Kind = ValueKind.Vector2;
            else if (type == typeof(Vector3)) schema.Kind = ValueKind.Vector3;
            else if (type == typeof(Quaternion)) schema.Kind = ValueKind.Quaternion;
            else if (type.IsEnum)
            {
                if (!NativeSaveIngressSchema.TryValidateType(type,
                        out NativeSaveIngressSchema.TypeContract enumContract,
                        out error) || enumContract.Kind != "enum" ||
                    !IsAllowedSerializationInterfaceSurface(type, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "a reachable map enum no longer matches its fixed native contract";
                    return false;
                }
                Type underlying = Enum.GetUnderlyingType(type);
                if (underlying == typeof(int)) schema.Kind = ValueKind.Enum32;
                else if (underlying == typeof(long)) schema.Kind = ValueKind.Enum64;
                else
                {
                    error = "a reachable native enum has an unsupported underlying type";
                    return false;
                }
                recordTypes.Add(schema.TypeName);
            }
            else if (type.IsPrimitive || type == typeof(decimal) ||
                type == typeof(ushort) || type == typeof(uint) ||
                type == typeof(ulong) || type == typeof(sbyte) ||
                type == typeof(short))
            {
                error = "a reachable native map field uses an unsupported CLR scalar type";
                return false;
            }
            else if (type.IsArray)
            {
                if (type.GetArrayRank() != 1)
                {
                    error = "a reachable native map array is not one-dimensional";
                    return false;
                }
                schema.Kind = type == typeof(byte[]) ? ValueKind.ByteArray :
                    ValueKind.Array;
                if (!TryBuildSchemaCore(type.GetElementType(), cache, recordTypes,
                        initialOnly,
                        out schema.Element, out error)) return false;
            }
            else if (IsExactList(type))
            {
                schema.Kind = ValueKind.List;
                if (!TryBuildSchemaCore(type.GetGenericArguments()[0], cache,
                        recordTypes, initialOnly, out schema.Element, out error))
                    return false;
            }
            else
            {
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(type,
                        out NativeSaveIngressSchema.TypeContract contract,
                        out error) || contract == null || contract.Kind == "enum" ||
                    !IsAllowedSerializationInterfaceSurface(type, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "a reachable native map record has no admitted fixed field contract";
                    return false;
                }
                schema.Kind = ValueKind.Record;
                recordTypes.Add(schema.TypeName);
                if (!TryBuildRecordFields(type, cache, recordTypes, initialOnly,
                        out schema.Fields, out error)) return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool TryBuildRecordFields(Type type,
            Dictionary<Type, ValueSchema> cache, HashSet<string> recordTypes,
            bool initialOnly,
            out FieldSchema[] fields, out string error)
        {
            fields = null;
            var result = new List<FieldSchema>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var hashes = new HashSet<int>();
            for (Type current = type; current != null && current != typeof(object) &&
                    current != typeof(ValueType); current = current.BaseType)
            {
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(current,
                        out NativeSaveIngressSchema.TypeContract contract,
                        out error)) return false;

                const BindingFlags flags = BindingFlags.Instance |
                    BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (FieldInfo field in current.GetFields(flags))
                {
                    if (!contract.Fields.TryGetValue(field.Name,
                            out NativeSaveIngressSchema.FieldContract fieldContract))
                    {
                        error = "a native map field is absent from the fixed declared-field contract";
                        return false;
                    }
                    if (!fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.BinaryIncluded))
                        continue;
                    if (field.IsStatic || (fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.UnityObjectOmitted) &&
                        !fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.BinaryIncluded)) ||
                        !names.Add(field.Name) ||
                        fieldContract.Hash != NativeSaveBinaryPreflight.StableHash(field.Name) ||
                        !hashes.Add(fieldContract.Hash))
                    {
                        error = "a reachable native map record has duplicate or unsupported binary fields";
                        return false;
                    }
                    if (!TryBuildSchemaCore(field.FieldType, cache, recordTypes,
                            initialOnly,
                            out ValueSchema fieldSchema, out error)) return false;
                    result.Add(new FieldSchema
                    {
                        Name = field.Name,
                        Hash = fieldContract.Hash,
                        Value = fieldSchema
                    });
                }
            }

            result.Sort((left, right) => StringComparer.Ordinal.Compare(
                left.Name, right.Name));
            if (result.Count == 0)
            {
                error = "a reachable native map record has no binary-included fields";
                return false;
            }
            fields = result.ToArray();
            error = string.Empty;
            return true;
        }

        private static bool IsAllowedSerializationInterfaceSurface(Type type,
            out string error)
        {
            Type[] interfaces = type.GetInterfaces();
            if (type.IsEnum)
            {
                Type enumBase = type.BaseType;
                Type[] bclEnumInterfaces = typeof(Enum).GetInterfaces();
                if (enumBase == typeof(Enum) &&
                    AreBclEnumInterfaces(bclEnumInterfaces) &&
                    SameTypeSet(interfaces, bclEnumInterfaces))
                {
                    error = string.Empty;
                    return true;
                }
            }
            else if (type == typeof(Item))
            {
                if (interfaces.Length == 1 &&
                    interfaces[0] == typeof(ISerializationCallbackReceiver))
                {
                    error = string.Empty;
                    return true;
                }
            }
            else if (interfaces.Length == 0)
            {
                error = string.Empty;
                return true;
            }

            for (int i = 0; i < interfaces.Length; i++)
            {
                if (string.Equals(interfaces[i].Name, "ISmartCustomSerialize",
                        StringComparison.Ordinal))
                {
                    error = "a reachable native map type implements ISmartCustomSerialize";
                    return false;
                }
            }
            error = "a reachable native map type has an unadmitted serialization interface surface";
            return false;
        }

        private static bool AreBclEnumInterfaces(Type[] interfaces)
        {
            if (interfaces == null) return false;
            Assembly bclAssembly = typeof(Enum).Assembly;
            for (int i = 0; i < interfaces.Length; i++)
                if (interfaces[i] == null || !interfaces[i].IsInterface ||
                    !ReferenceEquals(interfaces[i].Assembly, bclAssembly))
                    return false;
            return true;
        }

        private static bool SameTypeSet(Type[] actual, Type[] expected)
        {
            if (actual == null || expected == null || actual.Length != expected.Length)
                return false;
            for (int i = 0; i < expected.Length; i++)
            {
                bool found = false;
                for (int j = 0; j < actual.Length; j++)
                    if (actual[j] == expected[i])
                    {
                        found = true;
                        break;
                    }
                if (!found) return false;
            }
            return true;
        }

        private static bool HasExactRecordClosure(HashSet<string> actual)
        {
            if (actual == null || actual.Count != ExpectedRecordClosure.Length)
                return false;
            for (int i = 0; i < ExpectedRecordClosure.Length; i++)
                if (!actual.Contains(ExpectedRecordClosure[i])) return false;
            return true;
        }

        private static bool IsExactList(Type type) => type != null &&
            type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) &&
            type.GetGenericArguments().Length == 1;

        private static bool TryWalkRoot(NativeBootstrapMapFieldSnapshot.Node root,
            ValueSchema schema, Budget budget, Writer writer, out string error)
        {
            error = "the frozen native map root differs from its fixed record schema";
            if (root == null || schema == null || schema.Kind != ValueKind.Record ||
                !HasDeclaredType(root, schema) || root.Kind !=
                    NativeBootstrapMapFieldSnapshot.NodeKind.Record ||
                root.ScalarValue != null ||
                !TryCountSnapshotNode(budget, 0, out error) ||
                !TryCountWireNode(budget, 0, out error) ||
                !TryAddInt32(budget, writer, schema.Fields.Length, out error))
                return false;
            return TryWalkRecordFields(root, schema, budget, writer,
                1, 1, out error);
        }

        private static bool TryWalkRecordValue(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int snapshotDepth, int wireDepth,
            out string error)
        {
            error = "a frozen native nested record differs from its fixed schema";
            if (node == null || schema == null || schema.Kind != ValueKind.Record ||
                !HasDeclaredType(node, schema) || node.Kind !=
                    NativeBootstrapMapFieldSnapshot.NodeKind.Record ||
                node.ScalarValue != null ||
                !TryAddByte(budget, writer, 250, out error) ||
                !TryCountWireNode(budget, wireDepth + 1, out error) ||
                !TryAddInt32(budget, writer, schema.Fields.Length, out error))
                return false;
            return TryWalkRecordFields(node, schema, budget, writer,
                snapshotDepth + 1, wireDepth + 2, out error);
        }

        private static bool TryWalkRecordFields(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int childSnapshotDepth,
            int childWireDepth, out string error)
        {
            if (node == null || node.FieldCount != schema.Fields.Length ||
                node.ElementCount != 0 || node.ScalarValue != null ||
                !TryCountSnapshotFields(budget, schema.Fields.Length, out error) ||
                !TryCountWireFields(budget, schema.Fields.Length, out error))
            {
                error = "a frozen native map record has missing or extra fields";
                return false;
            }

            for (int i = 0; i < schema.Fields.Length; i++)
            {
                FieldSchema field = schema.Fields[i];
                NativeBootstrapMapFieldSnapshot.Node fieldValue = node.FieldAt(i);
                if (schema.InitialGameSave && schema.Type == typeof(CraftsInventory) &&
                    field.Name == "additional_crafts" &&
                    !IsNullOrEmptyInitialAdditionalCrafts(fieldValue,
                        field.Value))
                {
                    error = "a frozen initial CraftsInventory contains a nonempty custom additional-crafts collection";
                    return false;
                }
                if (!string.Equals(node.FieldNameAt(i), field.Name,
                        StringComparison.Ordinal) ||
                    !TryAddInt32(budget, writer, field.Hash, out error) ||
                    !TryWalkValue(fieldValue, field.Value, budget, writer,
                        childSnapshotDepth, childWireDepth, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "a frozen native map field differs from the fixed schema order";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool IsNullOrEmptyInitialAdditionalCrafts(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema)
        {
            if (node == null || schema == null ||
                schema.Type != typeof(List<ObjectCraftDefinition>) ||
                !string.Equals(node.DeclaredTypeName, schema.TypeName,
                    StringComparison.Ordinal))
                return false;
            if (node.Kind == NativeBootstrapMapFieldSnapshot.NodeKind.Null)
                return node.FieldCount == 0 && node.ElementCount == 0 &&
                    node.ScalarValue == null;
            return node.Kind == NativeBootstrapMapFieldSnapshot.NodeKind.List &&
                node.FieldCount == 0 && node.ElementCount == 0 &&
                node.ScalarValue == null;
        }

        private static bool TryWalkValue(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int snapshotDepth, int wireDepth,
            out string error)
        {
            error = "a frozen native map value has the wrong declared type or wire kind";
            if (node == null || schema == null || !HasDeclaredType(node, schema) ||
                !TryCountSnapshotNode(budget, snapshotDepth, out error) ||
                !TryCountWireNode(budget, wireDepth, out error))
                return false;

            if (node.Kind == NativeBootstrapMapFieldSnapshot.NodeKind.Null)
            {
                if (schema.Type == null || schema.Type.IsValueType ||
                    !IsReferenceKind(schema.Kind) || node.FieldCount != 0 ||
                    node.ElementCount != 0 || node.ScalarValue != null)
                    return false;
                return TryAddByte(budget, writer, 0, out error);
            }

            if (schema.Kind == ValueKind.Record)
                return TryWalkRecordValue(node, schema, budget, writer,
                    snapshotDepth, wireDepth, out error);
            if (schema.Kind == ValueKind.NullOnlyReference)
                return false;
            if (schema.Kind == ValueKind.Enum32 || schema.Kind == ValueKind.Enum64)
                return TryWriteEnum(node, schema, budget, writer, wireDepth,
                    out error);
            if (schema.Kind == ValueKind.Vector2 || schema.Kind == ValueKind.Vector3 ||
                schema.Kind == ValueKind.Quaternion)
                return TryWriteVector(node, schema, budget, writer,
                    snapshotDepth, wireDepth, out error);
            if (schema.Kind == ValueKind.List || schema.Kind == ValueKind.Array)
                return TryWriteCollection(node, schema, budget, writer,
                    snapshotDepth, wireDepth, out error);
            if (schema.Kind == ValueKind.ByteArray)
                return TryWriteByteArray(node, schema, budget, writer,
                    snapshotDepth, out error);

            switch (schema.Kind)
            {
                case ValueKind.Boolean:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Boolean ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is bool booleanValue)) return false;
                    return TryAddByte(budget, writer, booleanValue ? (byte)1 : (byte)2,
                        out error);
                case ValueKind.Int32:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.SignedInteger ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is int intValue)) return false;
                    return TryWriteInt32Value(budget, writer, intValue, out error);
                case ValueKind.Int64:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.SignedInteger ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is long longValue)) return false;
                    return TryAddByte(budget, writer, 4, out error) &&
                        TryAddInt64(budget, writer, longValue, out error);
                case ValueKind.Single:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Single ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is float singleValue) ||
                        float.IsNaN(singleValue) || float.IsInfinity(singleValue))
                        return false;
                    return TryAddByte(budget, writer, 5, out error) &&
                        TryAddSingle(budget, writer, singleValue, out error);
                case ValueKind.Double:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Double ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is double doubleValue) ||
                        double.IsNaN(doubleValue) || double.IsInfinity(doubleValue))
                        return false;
                    return TryAddByte(budget, writer, 6, out error) &&
                        TryAddDouble(budget, writer, doubleValue, out error);
                case ValueKind.Byte:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.UnsignedInteger ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is byte byteValue)) return false;
                    return TryAddByte(budget, writer, 7, out error) &&
                        TryAddByte(budget, writer, byteValue, out error);
                case ValueKind.Character:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Character ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is char characterValue) ||
                        char.IsSurrogate(characterValue)) return false;
                    return TryWriteCharacter(budget, writer, characterValue, out error);
                case ValueKind.String:
                    if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.String ||
                        !HasEmptyChildren(node) ||
                        !(node.ScalarValue is string text)) return false;
                    return TryWriteString(budget, writer, text, out error);
                default:
                    return false;
            }
        }

        private static bool TryWriteEnum(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int wireDepth, out string error)
        {
            error = "a frozen native map enum value is undefined or has the wrong underlying type";
            Type underlying = Enum.GetUnderlyingType(schema.Type);
            object value = node.ScalarValue;
            int memberHash = NativeSaveBinaryPreflight.StableHash("value__");
            if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Enum ||
                !HasEmptyChildren(node)) return false;
            if (schema.Kind == ValueKind.Enum32 && underlying == typeof(int) &&
                value is int intValue &&
                Enum.IsDefined(schema.Type, Enum.ToObject(schema.Type, intValue)))
            {
                return TryCountWireNode(budget, wireDepth + 1, out error) &&
                    TryCountWireNode(budget, wireDepth + 2, out error) &&
                    TryCountWireFields(budget, 1, out error) &&
                    TryAddByte(budget, writer, 250, out error) &&
                    TryAddInt32(budget, writer, 1, out error) &&
                    TryAddInt32(budget, writer, memberHash, out error) &&
                    TryWriteInt32Value(budget, writer, intValue, out error);
            }
            if (schema.Kind == ValueKind.Enum64 && underlying == typeof(long) &&
                value is long longValue &&
                Enum.IsDefined(schema.Type, Enum.ToObject(schema.Type, longValue)))
            {
                return TryCountWireNode(budget, wireDepth + 1, out error) &&
                    TryCountWireNode(budget, wireDepth + 2, out error) &&
                    TryCountWireFields(budget, 1, out error) &&
                    TryAddByte(budget, writer, 250, out error) &&
                    TryAddInt32(budget, writer, 1, out error) &&
                    TryAddInt32(budget, writer, memberHash, out error) &&
                    TryAddByte(budget, writer, 4, out error) &&
                    TryAddInt64(budget, writer, longValue, out error);
            }
            return false;
        }

        private static bool TryWriteVector(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int snapshotDepth, int wireDepth,
            out string error)
        {
            error = "a frozen native map vector has an invalid component shape";
            int componentCount = schema.Kind == ValueKind.Vector2 ? 2 :
                schema.Kind == ValueKind.Vector3 ? 3 : 4;
            NativeBootstrapMapFieldSnapshot.NodeKind expectedKind =
                schema.Kind == ValueKind.Vector2
                    ? NativeBootstrapMapFieldSnapshot.NodeKind.Vector2
                    : schema.Kind == ValueKind.Vector3
                        ? NativeBootstrapMapFieldSnapshot.NodeKind.Vector3
                        : NativeBootstrapMapFieldSnapshot.NodeKind.Quaternion;
            if (node.Kind != expectedKind || node.FieldCount != componentCount ||
                node.ElementCount != 0 || node.ScalarValue != null)
            {
                error = "a frozen native map vector has the wrong component shape";
                return false;
            }

            for (int i = 0; i < componentCount; i++)
            {
                NativeBootstrapMapFieldSnapshot.Node component = node.FieldAt(i);
                if (!string.Equals(node.FieldNameAt(i), VectorComponentName(i),
                        StringComparison.Ordinal) || component == null ||
                    component.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Single ||
                    !HasEmptyChildren(component) ||
                    !string.Equals(component.DeclaredTypeName, typeof(float).FullName,
                        StringComparison.Ordinal) ||
                    !(component.ScalarValue is float value) ||
                    float.IsNaN(value) || float.IsInfinity(value) ||
                    !TryCountSnapshotNode(budget, snapshotDepth + 1, out error))
                {
                    error = "a frozen native map vector has an invalid or non-finite component";
                    return false;
                }
            }

            byte tag = schema.Kind == ValueKind.Vector2 ? (byte)13 :
                schema.Kind == ValueKind.Vector3 ? (byte)14 : (byte)15;
            if (!TryAddByte(budget, writer, tag, out error)) return false;
            for (int i = 0; i < componentCount; i++)
                if (!TryAddSingle(budget, writer,
                        (float)node.FieldAt(i).ScalarValue, out error)) return false;
            return true;
        }

        private static bool TryWriteCollection(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int snapshotDepth, int wireDepth,
            out string error)
        {
            error = "a frozen native map collection has an invalid shape";
            NativeBootstrapMapFieldSnapshot.NodeKind expected =
                schema.Kind == ValueKind.List
                    ? NativeBootstrapMapFieldSnapshot.NodeKind.List
                    : NativeBootstrapMapFieldSnapshot.NodeKind.Array;
            if (node.Kind != expected || node.FieldCount != 0 ||
                node.ScalarValue != null ||
                node.ElementCount < 0 || node.ElementCount >
                    NativeSaveBinaryPreflight.MaxCollectionItems ||
                !TryCountSnapshotCollection(budget, node.ElementCount, out error) ||
                !TryCountWireCollection(budget, node.ElementCount, out error))
            {
                error = "a frozen native map collection exceeds its fixed kind or size bound";
                return false;
            }

            if (!TryAddByte(budget, writer,
                    schema.Kind == ValueKind.List ? (byte)100 : (byte)101, out error) ||
                !TryAddInt32(budget, writer, node.ElementCount, out error))
                return false;
            for (int i = 0; i < node.ElementCount; i++)
                if (!TryWalkValue(node.ElementAt(i), schema.Element, budget, writer,
                        snapshotDepth + 1, wireDepth + 1, out error)) return false;
            return true;
        }

        private static bool TryWriteByteArray(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema,
            Budget budget, Writer writer, int snapshotDepth, out string error)
        {
            error = "a frozen native byte array has an invalid shape";
            if (node.Kind != NativeBootstrapMapFieldSnapshot.NodeKind.Array ||
                node.FieldCount != 0 || node.ScalarValue != null ||
                node.ElementCount < 0 ||
                node.ElementCount > NativeSaveBinaryPreflight.MaxCollectionItems ||
                !TryCountSnapshotCollection(budget, node.ElementCount, out error))
                return false;

            for (int i = 0; i < node.ElementCount; i++)
            {
                NativeBootstrapMapFieldSnapshot.Node item = node.ElementAt(i);
                if (item == null || item.Kind !=
                        NativeBootstrapMapFieldSnapshot.NodeKind.UnsignedInteger ||
                    !HasEmptyChildren(item) ||
                    !string.Equals(item.DeclaredTypeName, typeof(byte).FullName,
                        StringComparison.Ordinal) || !(item.ScalarValue is byte) ||
                    !TryCountSnapshotNode(budget, snapshotDepth + 1, out error))
                {
                    error = "a frozen native byte array contains an unsupported element";
                    return false;
                }
            }
            if (!TryAddByte(budget, writer, 102, out error) ||
                !TryAddInt32(budget, writer, node.ElementCount, out error) ||
                !TryAddBytes(budget, writer, node.ElementCount, out error))
                return false;
            if (writer != null)
                for (int i = 0; i < node.ElementCount; i++)
                    writer.WriteByte((byte)node.ElementAt(i).ScalarValue);
            error = string.Empty;
            return true;
        }

        private static bool TryWriteCharacter(Budget budget, Writer writer,
            char value, out string error)
        {
            error = "a native map character is not strict single-BMP UTF-8";
            int count = value < 0x80 ? 1 : value < 0x800 ? 2 : 3;
            if (count < 1 || count > 3 ||
                !TryAddByte(budget, writer, 8, out error) ||
                !TryAddBytes(budget, writer, count, out error)) return false;
            if (writer != null) writer.WriteCharacter(value, count);
            error = string.Empty;
            return true;
        }

        private static bool TryWriteString(Budget budget, Writer writer,
            string value, out string error)
        {
            if (budget.StringEntries >= NativeSaveBinaryPreflight.MaxStringEntries)
            {
                error = "a frozen native map exceeds its string entry budget";
                return false;
            }
            budget.StringEntries++;
            if (value.Length == 0)
            {
                error = string.Empty;
                return TryAddByte(budget, writer, 11, out error);
            }
            if (value.Length > NativeSaveBinaryPreflight.MaxStringUnits ||
                budget.StringUnits > NativeSaveBinaryPreflight.MaxTotalStringUnits -
                    value.Length)
            {
                error = "a frozen native map string exceeds its fixed unit budget";
                return false;
            }
            budget.StringUnits += value.Length;
            int byteCount;
            try { byteCount = StrictUtf8.GetByteCount(value); }
            catch (EncoderFallbackException)
            {
                error = "a frozen native map string contains invalid Unicode";
                return false;
            }
            if (!TryAddByte(budget, writer, 9, out error) ||
                !TryAddInt32(budget, writer, value.Length, out error) ||
                !TryAddBytes(budget, writer, byteCount, out error)) return false;
            if (writer != null) writer.WriteUtf8(value, byteCount);
            error = string.Empty;
            return true;
        }

        private static bool TryWriteInt32Value(Budget budget, Writer writer,
            int value, out string error)
        {
            if (value == 0)
            {
                error = string.Empty;
                return TryAddByte(budget, writer, 16, out error);
            }
            if (value == 1)
            {
                error = string.Empty;
                return TryAddByte(budget, writer, 17, out error);
            }
            return TryAddByte(budget, writer, 3, out error) &&
                TryAddInt32(budget, writer, value, out error);
        }

        private static bool IsReferenceKind(ValueKind kind) =>
            kind == ValueKind.String || kind == ValueKind.Record ||
            kind == ValueKind.List || kind == ValueKind.Array ||
            kind == ValueKind.ByteArray || kind == ValueKind.NullOnlyReference;

        private static bool HasEmptyChildren(
            NativeBootstrapMapFieldSnapshot.Node node) => node != null &&
            node.FieldCount == 0 && node.ElementCount == 0;

        private static bool HasDeclaredType(
            NativeBootstrapMapFieldSnapshot.Node node, ValueSchema schema) =>
            node != null && schema != null && string.Equals(
                node.DeclaredTypeName, schema.TypeName, StringComparison.Ordinal);

        private static bool TryCountSnapshotNode(Budget budget, int depth,
            out string error)
        {
            if (depth < 0 || depth > NativeSaveBinaryPreflight.MaxDepth ||
                budget.SnapshotNodes >= NativeSaveBinaryPreflight.MaxNodes)
            {
                error = "the frozen native map exceeds its snapshot node or depth limit";
                return false;
            }
            budget.SnapshotNodes++;
            error = string.Empty;
            return true;
        }

        private static bool TryCountWireNode(Budget budget, int depth,
            out string error)
        {
            if (depth < 0 || depth > NativeSaveBinaryPreflight.MaxDepth ||
                budget.WireNodes >= NativeSaveBinaryPreflight.MaxNodes)
            {
                error = "the encoded native map exceeds its wire node or depth limit";
                return false;
            }
            budget.WireNodes++;
            error = string.Empty;
            return true;
        }

        private static bool TryCountSnapshotFields(Budget budget, int count,
            out string error) => TryCount(ref budget.SnapshotFields, count,
                NativeSaveBinaryPreflight.MaxFields,
                "the frozen native map exceeds its snapshot field limit", out error);

        private static bool TryCountWireFields(Budget budget, int count,
            out string error) => TryCount(ref budget.WireFields, count,
                NativeSaveBinaryPreflight.MaxFields,
                "the encoded native map exceeds its wire field limit", out error);

        private static bool TryCountSnapshotCollection(Budget budget, int count,
            out string error) => TryCount(ref budget.SnapshotCollections, count,
                NativeSaveBinaryPreflight.MaxTotalCollectionItems,
                "the frozen native map exceeds its total collection limit", out error,
                NativeSaveBinaryPreflight.MaxCollectionItems);

        private static bool TryCountWireCollection(Budget budget, int count,
            out string error) => TryCount(ref budget.WireCollections, count,
                NativeSaveBinaryPreflight.MaxTotalCollectionItems,
                "the encoded native map exceeds its total collection limit", out error,
                NativeSaveBinaryPreflight.MaxCollectionItems);

        private static bool TryCount(ref int current, int count, int maximum,
            string message, out string error, int perCollectionMaximum = int.MaxValue)
        {
            if (count < 0 || count > perCollectionMaximum || current > maximum - count)
            {
                error = message;
                return false;
            }
            current += count;
            error = string.Empty;
            return true;
        }

        private static bool TryAddByte(Budget budget, Writer writer, byte value,
            out string error)
        {
            if (!TryAddBytes(budget, writer, 1, out error)) return false;
            if (writer != null) writer.WriteByte(value);
            error = string.Empty;
            return true;
        }

        private static bool TryAddInt32(Budget budget, Writer writer, int value,
            out string error)
        {
            if (!TryAddBytes(budget, writer, sizeof(int), out error)) return false;
            if (writer != null) writer.WriteInt32(value);
            error = string.Empty;
            return true;
        }

        private static bool TryAddInt64(Budget budget, Writer writer, long value,
            out string error)
        {
            if (!TryAddBytes(budget, writer, sizeof(long), out error)) return false;
            if (writer != null) writer.WriteInt64(value);
            error = string.Empty;
            return true;
        }

        private static bool TryAddSingle(Budget budget, Writer writer, float value,
            out string error)
        {
            if (!TryAddBytes(budget, writer, sizeof(float), out error)) return false;
            if (writer != null) writer.WriteSingle(value);
            error = string.Empty;
            return true;
        }

        private static bool TryAddDouble(Budget budget, Writer writer, double value,
            out string error)
        {
            if (!TryAddBytes(budget, writer, sizeof(double), out error)) return false;
            if (writer != null) writer.WriteDouble(value);
            error = string.Empty;
            return true;
        }

        private static bool TryAddBytes(Budget budget, Writer writer, int count,
            out string error)
        {
            if (budget == null || count < 0 || count > budget.MaximumBytes ||
                budget.Bytes > budget.MaximumBytes - count ||
                (writer != null && !writer.CanWrite(count)))
            {
                error = "the native map fragment exceeds its bounded byte budget";
                return false;
            }
            budget.Bytes += count;
            error = string.Empty;
            return true;
        }

        private static string VectorComponentName(int index)
        {
            switch (index)
            {
                case 0: return "x";
                case 1: return "y";
                case 2: return "z";
                default: return "w";
            }
        }
    }
}
