using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Builds the only binary grammar allowed to reach GameSave.FromBinary.
    /// The native serializer profile is accepted only after code-owned detached
    /// probes serialize, pass the strict scanner, and deserialize to exact values.
    /// Reflection checks a fixed native type closure; it never authorizes a new
    /// record type merely because that type appeared in a save.
    /// </summary>
    internal static class NativeSaveIngressProfile
    {
        private const int MaxProgressionIds = 16384;
        private static readonly object Sync = new object();
        // This is deliberately separate from NativeSaveDecodePermit. Metadata
        // and serializer compatibility probes are code-owned callbacks too, so
        // they must not recursively start another probe (including a metadata
        // lookup which happens to hit the not-yet-published cache).
        private static int profileProbeActive;
        private static NativeSaveBinaryPreflight.Profile cachedProfile;
        private static NativeSaveBinaryPreflight.TypeShape cachedJsonShape;
        private static Assembly cachedGameAssembly;
        private static Type cachedSerializerType;
        private static MethodInfo cachedSerializeMethod;
        private static MethodInfo cachedDeserializeMethod;

        internal static bool TryGetBinaryProfile(
            out NativeSaveBinaryPreflight.Profile profile, out string error)
        {
            profile = null;
            error = "native serializer compatibility has not been established";
            if (Interlocked.CompareExchange(ref profileProbeActive, 1, 0) != 0)
            {
                error = "another native save profile probe is already active";
                return false;
            }

            try
            {
                lock (Sync)
                {
                    Assembly gameAssembly = typeof(GameSave).Assembly;
                    Type serializerType = typeof(SmartSerializer);
                    MethodInfo serialize = FindSerializerMethod(serializerType, "Serialize");
                    MethodInfo deserialize = FindSerializerMethod(serializerType, "Deserialize");
                    if (cachedProfile != null && ReferenceEquals(cachedGameAssembly, gameAssembly) &&
                        ReferenceEquals(cachedSerializerType, serializerType) &&
                        ReferenceEquals(cachedSerializeMethod, serialize) &&
                        ReferenceEquals(cachedDeserializeMethod, deserialize))
                    {
                        profile = cachedProfile;
                        error = string.Empty;
                        return true;
                    }

                    if (serialize == null || deserialize == null ||
                        !CampaignSaveFieldBoundary.EnsureCoverage() ||
                        !CampaignNestedStateBoundary.CanUseNativeTypes(out error) ||
                        !NativeFullSaveGraphBoundary.CanUseNativeTypes(out error))
                        return false;

                    try
                    {
                        if (!TryBuildSaveShape(gameAssembly, false, out NativeSaveBinaryPreflight.TypeShape root,
                                out error))
                            return false;
                        if (!TryProbe(root, out NativeSaveBinaryPreflight.Profile candidate, out error))
                            return false;

                        // Commit only a complete positive probe for this exact
                        // serializer/type identity. Failed attempts never poison
                        // cache or survive the nonreentrant probe scope.
                        cachedGameAssembly = gameAssembly;
                        cachedSerializerType = serializerType;
                        cachedSerializeMethod = serialize;
                        cachedDeserializeMethod = deserialize;
                        cachedProfile = candidate;
                        profile = candidate;
                        error = string.Empty;
                        return true;
                    }
                    catch (Exception)
                    {
                        error = "native serializer compatibility probe failed safely";
                        return false;
                    }
                }
            }
            finally { Volatile.Write(ref profileProbeActive, 0); }
        }

        internal static bool TryGetLegacyJsonShape(
            out NativeSaveBinaryPreflight.TypeShape root, out string error)
        {
            root = null;
            error = "legacy native JSON type closure has not been established";
            if (Interlocked.CompareExchange(ref profileProbeActive, 1, 0) != 0)
            {
                error = "another native save profile probe is already active";
                return false;
            }

            try
            {
                lock (Sync)
                {
                    if (cachedJsonShape != null &&
                        ReferenceEquals(cachedGameAssembly, typeof(GameSave).Assembly))
                    {
                        root = cachedJsonShape;
                        error = string.Empty;
                        return true;
                    }
                    if (!CampaignSaveFieldBoundary.EnsureCoverage() ||
                        !CampaignNestedStateBoundary.CanUseNativeTypes(out error) ||
                        !NativeFullSaveGraphBoundary.CanUseNativeTypes(out error) ||
                        !TryBuildSaveShape(typeof(GameSave).Assembly, true, out root, out error) ||
                        !TryProbeLegacyJsonShape(root, out error))
                        return false;
                    cachedJsonShape = root;
                    cachedGameAssembly = typeof(GameSave).Assembly;
                    error = string.Empty;
                    return true;
                }
            }
            finally { Volatile.Write(ref profileProbeActive, 0); }
        }

        internal static bool TryReadWorldSeed(byte[] bytes, out int worldSeed,
            out string error)
        {
            worldSeed = -1;
            error = "native save metadata exceeds its transfer bound";
            // Check and retain the exact input before any controlled serializer
            // compatibility probe can execute. This path only returns a scalar;
            // it never invokes GameSave.FromBinary or creates a peer GameSave.
            if (bytes == null || bytes.Length < NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                bytes.Length > NativeSaveWorldSeedMetadata.MaxMetadataBytes)
                return false;
            var ownedBytes = new byte[bytes.Length];
            Buffer.BlockCopy(bytes, 0, ownedBytes, 0, bytes.Length);
            return TryReadWorldSeedFromOwnedBytes(ownedBytes, out worldSeed, out error);
        }

        /// <summary>
        /// Validates and reads the world seed from a byte array privately owned
        /// by the exact checkpoint reader. Unlike the public ingress method, it
        /// does not clone the already-frozen native save a second time.
        /// </summary>
        internal static bool TryReadWorldSeedFromOwnedBytes(byte[] ownedBytes,
            out int worldSeed, out string error)
        {
            worldSeed = -1;
            error = "owned native save bytes are outside their bounded profile";
            if (ownedBytes == null ||
                ownedBytes.Length < NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                ownedBytes.Length > NativeSaveWorldSeedMetadata.MaxMetadataBytes)
                return false;
            if (!TryGetBinaryProfile(out NativeSaveBinaryPreflight.Profile profile, out error))
                return false;
            return NativeSaveWorldSeedMetadata.TryRead(ownedBytes, profile,
                out worldSeed, out error);
        }

        /// <summary>
        /// Reads the native world seed and recomputed root-member digests from
        /// the same strict walk over the exact privately-owned checkpoint bytes.
        /// </summary>
        internal static bool TryReadRootMemberDigestsAndWorldSeedFromOwnedBytes(
            byte[] ownedBytes,
            out IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out int worldSeed, out string error)
        {
            members = null;
            worldSeed = -1;
            error = "owned native save bytes are outside their bounded profile";
            if (ownedBytes == null ||
                ownedBytes.Length < NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                ownedBytes.Length > NativeSaveWorldSeedMetadata.MaxMetadataBytes)
                return false;
            if (!TryGetBinaryProfile(out NativeSaveBinaryPreflight.Profile profile, out error) ||
                !NativeSaveBinaryPreflight.TryReadRootMemberDigestsAndRootInt32Field(
                    ownedBytes, profile, "dungeon_seed", out members,
                    out worldSeed, out error))
                return false;
            if (worldSeed < 0)
            {
                members = null;
                worldSeed = -1;
                error = "native save world seed is negative";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static MethodInfo FindSerializerMethod(Type type, string name)
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic);
            for (int i = 0; i < methods.Length; i++)
                if (methods[i].Name == name && methods[i].IsGenericMethodDefinition &&
                    methods[i].GetGenericArguments().Length == 1 &&
                    methods[i].GetParameters().Length == 1)
                    return methods[i];
            return null;
        }

        internal static bool TryBuildSaveShape(Assembly gameAssembly, bool unityJson,
            out NativeSaveBinaryPreflight.TypeShape root, out string error)
        {
            root = null;
            error = "native save type closure differs from its literal schema contract";
            if (gameAssembly == null) return false;
            Type[] gameTypes = gameAssembly.GetTypes();
            var closure = new HashSet<Type>();
            foreach (NativeSaveIngressSchema.TypeContract expected in NativeSaveIngressSchema.Contracts)
            {
                Type match = null;
                foreach (Type candidate in gameTypes)
                    if (string.Equals(NativeSaveIngressSchema.CanonicalTypeName(candidate),
                            expected.Name, StringComparison.Ordinal))
                    {
                        if (match != null)
                        {
                            error = "native save closure contains an ambiguous contracted type: " + expected.Name;
                            return false;
                        }
                        match = candidate;
                    }
                if (match == null || !NativeSaveIngressSchema.TryValidateType(match,
                        out NativeSaveIngressSchema.TypeContract contract, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "native save closure is missing a contracted type: " + expected.Name;
                    return false;
                }
                if (contract.Kind != "enum" &&
                    !NativeSaveIngressSchema.TryValidateDeclaredFields(match, out _, out error))
                    return false;
                closure.Add(match);
            }
            if (!closure.Contains(typeof(GameSave)))
            {
                error = "literal native schema does not include the GameSave root";
                return false;
            }

            var shapes = new Dictionary<Type, NativeSaveBinaryPreflight.TypeShape>();
            var building = new HashSet<Type>();
            if (!TryBuildRecord(typeof(GameSave), closure, shapes, building, unityJson,
                    out root, out error))
                return false;
            error = string.Empty;
            return true;
        }

        private static bool TryProbeLegacyJsonShape(
            NativeSaveBinaryPreflight.TypeShape shape, out string error)
        {
            error = "detached Unity JSON compatibility probe did not match the bounded legacy shape";
            try
            {
                var expected = new GameSave
                {
                    day = 37,
                    dungeon_seed = 73109,
                    has_global_craft_control = true,
                    player_position = new Vector3(17.25f, -3.5f, 90.125f),
                    unique_id_iterator = 88442211L
                };
                FieldInfo environmentField = typeof(GameSave).GetField("_environment_engine_data",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (environmentField == null || environmentField.FieldType !=
                    typeof(EnvironmentEngine.EnvironmentEngineData))
                    return false;
                environmentField.SetValue(expected, new EnvironmentEngine.EnvironmentEngineData
                {
                    lut_controller = null,
                    stored_state = null,
                    lut_line = new List<LUTAtom>
                    {
                        new LUTAtom { lut_name = "native_json_probe_lut", value = 0.625f }
                    }
                });

                string json = JsonUtility.ToJson(expected);
                if (string.IsNullOrEmpty(json))
                {
                    error = "detached Unity JSON writer produced no document";
                    return false;
                }
                // The nullable environment state is binary-only: Unity's JSON
                // writer has no shape for Nullable<T>. Pin the observed shape as
                // absence instead of inferring an admitted property.
                if (json.IndexOf("\"stored_state\"", StringComparison.Ordinal) >= 0)
                {
                    error = "Unity JSON writer emitted the binary-only nullable environment state";
                    return false;
                }
                if (!NativeSaveJsonPreflight.TryValidate(json, shape, out error))
                    return false;
                GameSave actual = JsonUtility.FromJson<GameSave>(json);
                var actualEnvironment = actual == null ? null :
                    environmentField.GetValue(actual) as EnvironmentEngine.EnvironmentEngineData;
                if (actual == null || actual.day != 37 || actual.dungeon_seed != 73109 ||
                    !actual.has_global_craft_control ||
                    !actual.player_position.Equals(new Vector3(17.25f, -3.5f, 90.125f)) ||
                    actual.unique_id_iterator != 88442211L || actualEnvironment == null ||
                    actualEnvironment.lut_controller != null ||
                    actualEnvironment.stored_state != null ||
                    actualEnvironment.lut_line == null ||
                    actualEnvironment.lut_line.Count != 1 ||
                    actualEnvironment.lut_line[0].lut_name != "native_json_probe_lut" ||
                    actualEnvironment.lut_line[0].value != 0.625f ||
                    actualEnvironment.lut_line[0].lut_texture != null)
                    return false;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "detached Unity JSON round-trip probe failed safely";
                return false;
            }
        }

        private static bool TryBuildRecord(Type type, HashSet<Type> closure,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> shapes, HashSet<Type> building,
            bool unityJson,
            out NativeSaveBinaryPreflight.TypeShape shape, out string error)
        {
            if (shapes.TryGetValue(type, out shape))
            {
                error = string.Empty;
                return true;
            }
            shape = null;
            error = "native save graph contains an unclassified record: " + type.FullName;
            if (!closure.Contains(type) || type.Assembly != typeof(GameSave).Assembly ||
                type.IsInterface || type.IsAbstract || type.ContainsGenericParameters || !building.Add(type) ||
                !NativeSaveIngressSchema.TryValidateType(type,
                    out NativeSaveIngressSchema.TypeContract typeContract, out error) ||
                typeContract.Kind == "enum")
            {
                building.Remove(type);
                return false;
            }

            var candidate = new NativeSaveBinaryPreflight.TypeShape
            {
                Name = NativeSaveIngressSchema.CanonicalTypeName(type)
            };
            shapes.Add(type, candidate);
            for (Type current = type; current != null && current != typeof(object) &&
                 current != typeof(ValueType); current = current.BaseType)
            {
                if (current.Assembly != typeof(GameSave).Assembly)
                    break;
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(current,
                        out NativeSaveIngressSchema.TypeContract currentContract, out error))
                {
                    building.Remove(type);
                    shapes.Remove(type);
                    shape = null;
                    return false;
                }

                const BindingFlags fieldFlags = BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (NativeSaveIngressSchema.FieldContract fieldContract in currentContract.Fields.Values)
                {
                    bool included = unityJson ?
                        fieldContract.Flags.HasFlag(NativeSaveIngressSchema.FieldFlags.UnityJsonIncluded) :
                        fieldContract.Flags.HasFlag(NativeSaveIngressSchema.FieldFlags.BinaryIncluded);
                    // The nullable environment state is binary-only. Unity's JSON
                    // writer has no shape for Nullable<T>, so the JSON profile
                    // pins omission explicitly and refuses a present value. The
                    // exact contract check in TryBuildField rejects a changed
                    // inclusion flag instead of inferring a new JSON shape.
                    bool jsonOmittedStoredState = unityJson &&
                        current == typeof(EnvironmentEngine.EnvironmentEngineData) &&
                        fieldContract.Name == "stored_state";
                    if (!included && !jsonOmittedStoredState)
                        continue;

                    FieldInfo field = current.GetField(fieldContract.Name, fieldFlags);
                    if (field == null || field.IsStatic ||
                        !TryBuildField(current, field, fieldContract, closure, shapes, building,
                            unityJson, out NativeSaveBinaryPreflight.FieldShape fieldShape, out error) ||
                        !candidate.TryAddField(fieldShape))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "native save field hash collision or unsupported contracted field: " +
                                current.FullName + "." + fieldContract.Name;
                        building.Remove(type);
                        shapes.Remove(type);
                        shape = null;
                        return false;
                    }
                    // Unity's legacy JSON reader defaults omitted known fields;
                    // keep that import behavior while still rejecting unknown,
                    // duplicate and wrong-typed properties before FromJSON.
                    if (unityJson)
                        candidate.OptionalHashes.Add(fieldContract.Hash);
                }
            }
            building.Remove(type);
            shape = candidate;
            error = string.Empty;
            return true;
        }

        private static bool TryBuildField(Type parent, FieldInfo field,
            NativeSaveIngressSchema.FieldContract fieldContract, HashSet<Type> closure,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> shapes, HashSet<Type> building,
            bool unityJson,
            out NativeSaveBinaryPreflight.FieldShape result, out string error)
        {
            if (parent == null || field == null || fieldContract == null)
            {
                result = null;
                error = "native save field contract is absent";
                return false;
            }
            result = new NativeSaveBinaryPreflight.FieldShape
            {
                Name = field.Name,
                Hash = fieldContract.Hash,
                AllowNull = !field.FieldType.IsValueType,
                MaximumItems = NativeSaveBinaryPreflight.MaxCollectionItems
            };
            error = string.Empty;
            Type type = field.FieldType;
            if (fieldContract.Flags.HasFlag(
                    NativeSaveIngressSchema.FieldFlags.BinaryNullOnly) ||
                IsExactLutTextureField(parent, field))
            {
                if (!IsExactBinaryNullOnlyLutTexture(parent, field, fieldContract))
                {
                    error = "binary null-only field differs from the exact LUTAtom texture contract";
                    return false;
                }
                if (unityJson)
                {
                    // JsonUtility writes a null reference for a null Texture2D.
                    // A non-null texture has no admitted projection; the JSON
                    // walker refuses it with a typed non-null Unity-object
                    // receipt instead of passing an instance reference to
                    // FromJSON.
                    result.Kind = NativeSaveBinaryPreflight.Kind.UnityObjectNull;
                    result.AllowNull = true;
                    return true;
                }
                result.Kind = NativeSaveBinaryPreflight.Kind.NullOnlyReference;
                result.AllowNull = true;
                return true;
            }
            if (IsStoredStateField(parent, field))
            {
                if (!IsExactStoredStateContract(parent, field, fieldContract))
                {
                    error = "nullable environment state differs from its exact native field contract";
                    return false;
                }
                if (unityJson)
                {
                    // Unity's JSON writer omits a Nullable<T> field because its
                    // serializer has no shape for one. The supported legacy JSON
                    // shape is therefore absence; the literal contract check
                    // above requires the exact binary-only flags, and the JSON
                    // walker refuses a present property with a typed receipt.
                    result.Kind = NativeSaveBinaryPreflight.Kind.JsonOmitted;
                    result.AllowNull = true;
                    return true;
                }

                // SmartSerializer writes this declared Nullable<State> as
                // either a null token or an empty record. Its decoder loses a
                // present enum value, so the closed reader admits only this
                // framing and does not claim semantic preservation.
                result.Kind = NativeSaveBinaryPreflight.Kind.Record;
                result.AllowNull = true;
                result.Record = new NativeSaveBinaryPreflight.TypeShape
                {
                    Name = NativeSaveIngressSchema.CanonicalTypeName(type)
                };
                return true;
            }
            if (unityJson && fieldContract.Flags.HasFlag(
                    NativeSaveIngressSchema.FieldFlags.UnityObjectOmitted))
            {
                if (!typeof(UnityEngine.Object).IsAssignableFrom(type))
                {
                    error = "native Unity JSON omission contract no longer names a Unity object";
                    return false;
                }
                // JsonUtility may emit a null property for a UnityEngine.Object
                // field. Permit only the literal null value; never a peer object
                // shape or instance reference.
                result.Kind = NativeSaveBinaryPreflight.Kind.UnityObjectNull;
                result.AllowNull = true;
                return true;
            }
            if (type == typeof(bool)) result.Kind = NativeSaveBinaryPreflight.Kind.Boolean;
            else if (type == typeof(int)) result.Kind = NativeSaveBinaryPreflight.Kind.Int32;
            else if (type == typeof(long)) result.Kind = NativeSaveBinaryPreflight.Kind.Int64;
            else if (type == typeof(float))
            {
                result.Kind = NativeSaveBinaryPreflight.Kind.Single;
                if (IsExactLogicScheduleField(parent, field))
                {
                    if (!IsExactLogicScheduleContract(parent, field, fieldContract))
                    {
                        error = "native logic schedule field differs from its exact contract";
                        return false;
                    }

                    // Vanilla LogicData.GetNextExecutionTime computes
                    // (floor(max(-period, now - start) / period) + 1) * period
                    // + start. A one-shot logic whose period_time is zero
                    // (rednecks_spawn_first_time is one) therefore stores NaN
                    // here as soon as GameLogics.Init has populated _logics,
                    // so every save of a running world carries it. The
                    // post-decode logic boundary already accepts it as native
                    // state; the binary scanner admits exactly that NaN on this
                    // exact field. Infinity, NaN on any other float, and the
                    // legacy JSON shape keep the finite-only grammar.
                    result.AllowNaN = !unityJson;
                }
            }
            else if (type == typeof(double)) result.Kind = NativeSaveBinaryPreflight.Kind.Double;
            else if (type == typeof(byte)) result.Kind = NativeSaveBinaryPreflight.Kind.Byte;
            else if (type == typeof(char)) result.Kind = NativeSaveBinaryPreflight.Kind.Character;
            else if (type == typeof(string))
            {
                result.Kind = NativeSaveBinaryPreflight.Kind.String;
                result.ValidateText = GetEmbeddedTextValidator(parent, field.Name);
                result.MaximumItems = NativeSaveBinaryPreflight.MaxStringUnits;
            }
            else if (type == typeof(Vector2)) result.Kind = NativeSaveBinaryPreflight.Kind.Vector2;
            else if (type == typeof(Vector3)) result.Kind = NativeSaveBinaryPreflight.Kind.Vector3;
            else if (type == typeof(Quaternion)) result.Kind = NativeSaveBinaryPreflight.Kind.Quaternion;
            else if (type.IsEnum)
            {
                Type underlying = Enum.GetUnderlyingType(type);
                result.EnumType = type;
                if (underlying == typeof(int)) result.Kind = NativeSaveBinaryPreflight.Kind.Enum32;
                else if (underlying == typeof(long)) result.Kind = NativeSaveBinaryPreflight.Kind.Enum64;
                else
                {
                    error = "native save enum uses an unreviewed underlying type: " + type.FullName;
                    return false;
                }
            }
            else if (type.IsArray && type.GetArrayRank() == 1)
            {
                Type elementType = type.GetElementType();
                if (elementType == typeof(byte)) result.Kind = NativeSaveBinaryPreflight.Kind.ByteArray;
                else
                {
                    result.Kind = NativeSaveBinaryPreflight.Kind.Array;
                    if (!TryBuildElement(elementType, closure, shapes, building, unityJson,
                            out result.Element, out error)) return false;
                }
                if (parent == typeof(GameSave) && field.Name == "equipped_items")
                    result.MaximumItems = 4;
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                result.Kind = NativeSaveBinaryPreflight.Kind.List;
                Type elementType = type.GetGenericArguments()[0];
                if (parent == typeof(CraftsInventory) && field.Name == "additional_crafts")
                {
                    // ObjectCraftDefinition reaches the full balance/expression
                    // graph. This batch admits only the native empty/null extension.
                    result.MaximumItems = 0;
                    result.Element = new NativeSaveBinaryPreflight.FieldShape
                    {
                        Name = "unsupported-custom-craft",
                        Hash = 0,
                        Kind = NativeSaveBinaryPreflight.Kind.Boolean,
                        AllowNull = false
                    };
                }
                else
                {
                    result.MaximumItems = GetMaximumItems(parent, field.Name, elementType);
                    if (!TryBuildElement(elementType, closure, shapes, building, unityJson,
                            out result.Element, out error)) return false;
                }
            }
            else if (type == typeof(byte[])) result.Kind = NativeSaveBinaryPreflight.Kind.ByteArray;
            else
            {
                result.Kind = NativeSaveBinaryPreflight.Kind.Record;
                if (!TryBuildRecord(type, closure, shapes, building, unityJson,
                        out result.Record, out error)) return false;
            }

            return true;
        }

        private static bool IsExactLutTextureField(Type parent, FieldInfo field) =>
            parent == typeof(LUTAtom) && field != null &&
            field.DeclaringType == typeof(LUTAtom) && field.Name == "lut_texture";

        private static bool IsExactBinaryNullOnlyLutTexture(Type parent, FieldInfo field,
            NativeSaveIngressSchema.FieldContract contract)
        {
            const NativeSaveIngressSchema.FieldFlags expectedFlags =
                NativeSaveIngressSchema.FieldFlags.Public |
                NativeSaveIngressSchema.FieldFlags.BinaryIncluded |
                NativeSaveIngressSchema.FieldFlags.UnityJsonIncluded |
                NativeSaveIngressSchema.FieldFlags.BinaryNullOnly;
            return IsExactLutTextureField(parent, field) &&
                field.FieldType == typeof(Texture2D) &&
                contract.Owner == NativeSaveIngressSchema.CanonicalTypeName(typeof(LUTAtom)) &&
                contract.Name == "lut_texture" &&
                contract.ClrTypeName == "UnityEngine.Texture2D" &&
                contract.Hash == NativeSaveBinaryPreflight.StableHash("lut_texture") &&
                contract.Flags == expectedFlags;
        }

        private static bool IsExactLogicScheduleField(Type parent, FieldInfo field) =>
            parent == typeof(LogicData) && field != null &&
            field.DeclaringType == typeof(LogicData) && field.Name == "_next_execution_time";

        private static bool IsExactLogicScheduleContract(Type parent, FieldInfo field,
            NativeSaveIngressSchema.FieldContract contract)
        {
            const NativeSaveIngressSchema.FieldFlags expectedFlags =
                NativeSaveIngressSchema.FieldFlags.Private |
                NativeSaveIngressSchema.FieldFlags.UnitySerializeField |
                NativeSaveIngressSchema.FieldFlags.BinaryIncluded |
                NativeSaveIngressSchema.FieldFlags.UnityJsonIncluded;
            return IsExactLogicScheduleField(parent, field) &&
                field.FieldType == typeof(float) &&
                contract.Owner == NativeSaveIngressSchema.CanonicalTypeName(typeof(LogicData)) &&
                contract.Name == "_next_execution_time" &&
                contract.ClrTypeName == "System.Single" &&
                contract.Hash == NativeSaveBinaryPreflight.StableHash("_next_execution_time") &&
                contract.Flags == expectedFlags;
        }

        private static bool IsStoredStateField(Type parent, FieldInfo field) =>
            parent == typeof(EnvironmentEngine.EnvironmentEngineData) && field != null &&
            field.DeclaringType == typeof(EnvironmentEngine.EnvironmentEngineData) &&
            field.Name == "stored_state";

        private static bool IsExactStoredStateContract(Type parent, FieldInfo field,
            NativeSaveIngressSchema.FieldContract contract)
        {
            const NativeSaveIngressSchema.FieldFlags expectedFlags =
                NativeSaveIngressSchema.FieldFlags.Public |
                NativeSaveIngressSchema.FieldFlags.BinaryIncluded;
            Type nullableType = typeof(Nullable<EnvironmentEngine.State>);
            if (parent != typeof(EnvironmentEngine.EnvironmentEngineData) ||
                field == null || field.DeclaringType != parent || field.Name != "stored_state" ||
                field.FieldType != nullableType ||
                contract.Owner != NativeSaveIngressSchema.CanonicalTypeName(parent) ||
                contract.Name != "stored_state" ||
                contract.ClrTypeName != NativeSaveIngressSchema.CanonicalTypeName(nullableType) ||
                contract.Hash != NativeSaveBinaryPreflight.StableHash("stored_state") ||
                contract.Flags != expectedFlags ||
                !NativeSaveIngressSchema.TryValidateType(typeof(EnvironmentEngine.State),
                    out NativeSaveIngressSchema.TypeContract stateContract, out _) ||
                stateContract.Kind != "enum" || stateContract.BaseOrUnderlying != "System.Int32" ||
                stateContract.EnumValues.Count != 2 ||
                !stateContract.EnumValues.TryGetValue("RealTime", out long realTime) || realTime != 0 ||
                !stateContract.EnumValues.TryGetValue("Inside", out long inside) || inside != 1)
                return false;
            return true;
        }

        private static int GetMaximumItems(Type parent, string fieldName, Type elementType)
        {
            if (parent == typeof(SerializableGameMap))
            {
                if (fieldName == "_wgos") return CampaignMapStateBoundary.MaxWgos;
                if (fieldName == "_spawners") return CampaignMapStateBoundary.MaxSpawners;
                if (fieldName == "_tech_drops") return CampaignMapStateBoundary.MaxTechDrops;
            }
            if (parent == typeof(MobSpawner.SerializableSpawner) && fieldName == "mobs")
                return CampaignMapStateBoundary.MaxMobsPerSpawner;
            if (parent == typeof(SavedDungeonsList) && fieldName == "_saved_dungeons")
                return DungeonLogicStateBoundary.MaxFloors;
            if (parent == typeof(SavedDungeon) && fieldName == "objects")
                return DungeonLogicStateBoundary.MaxObjects;
            if (parent == typeof(GameLogics) && (fieldName == "_logics" || fieldName == "_black_list"))
                return DungeonLogicStateBoundary.MaxLogics;
            if (parent == typeof(GameRes) && (fieldName == "_res_type" || fieldName == "_res_v"))
                return ItemParameterAtomPolicy.MaxParameterAtoms;
            if (parent == typeof(Item) && (fieldName == "inventory" || fieldName == "secondary_inventory"))
                return 1024;
            if (parent == typeof(GameSave) || parent == typeof(AchievementsSystem) ||
                parent == typeof(CraftsInventory))
                return MaxProgressionIds;
            if (elementType == typeof(string) || elementType.IsEnum || elementType.IsPrimitive)
                return MaxProgressionIds;
            return NativeSaveBinaryPreflight.MaxCollectionItems;
        }

        private static bool TryBuildElement(Type type, HashSet<Type> closure,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> shapes, HashSet<Type> building,
            bool unityJson,
            out NativeSaveBinaryPreflight.FieldShape element, out string error)
        {
            var synthetic = new FieldInfoAdapter(type, unityJson);
            return synthetic.TryCreate(closure, shapes, building, out element, out error);
        }

        private sealed class FieldInfoAdapter
        {
            private readonly Type type;
            private readonly bool unityJson;
            internal FieldInfoAdapter(Type type, bool unityJson)
            { this.type = type; this.unityJson = unityJson; }

            internal bool TryCreate(HashSet<Type> closure,
                Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> shapes,
                HashSet<Type> building, out NativeSaveBinaryPreflight.FieldShape field,
                out string error)
            {
                field = new NativeSaveBinaryPreflight.FieldShape
                {
                    Name = "$element",
                    Hash = 0,
                    AllowNull = !type.IsValueType,
                    MaximumItems = NativeSaveBinaryPreflight.MaxCollectionItems
                };
                error = string.Empty;
                if (type == typeof(bool)) field.Kind = NativeSaveBinaryPreflight.Kind.Boolean;
                else if (type == typeof(int)) field.Kind = NativeSaveBinaryPreflight.Kind.Int32;
                else if (type == typeof(long)) field.Kind = NativeSaveBinaryPreflight.Kind.Int64;
                else if (type == typeof(float)) field.Kind = NativeSaveBinaryPreflight.Kind.Single;
                else if (type == typeof(double)) field.Kind = NativeSaveBinaryPreflight.Kind.Double;
                else if (type == typeof(byte)) field.Kind = NativeSaveBinaryPreflight.Kind.Byte;
                else if (type == typeof(char)) field.Kind = NativeSaveBinaryPreflight.Kind.Character;
                else if (type == typeof(string)) field.Kind = NativeSaveBinaryPreflight.Kind.String;
                else if (type == typeof(Vector2)) field.Kind = NativeSaveBinaryPreflight.Kind.Vector2;
                else if (type == typeof(Vector3)) field.Kind = NativeSaveBinaryPreflight.Kind.Vector3;
                else if (type == typeof(Quaternion)) field.Kind = NativeSaveBinaryPreflight.Kind.Quaternion;
                else if (type.IsEnum)
                {
                    field.EnumType = type;
                    Type underlying = Enum.GetUnderlyingType(type);
                    if (underlying == typeof(int)) field.Kind = NativeSaveBinaryPreflight.Kind.Enum32;
                    else if (underlying == typeof(long)) field.Kind = NativeSaveBinaryPreflight.Kind.Enum64;
                    else { error = "unreviewed enum collection element"; return false; }
                }
                else if (type.IsArray && type.GetArrayRank() == 1)
                {
                    Type nestedElement = type.GetElementType();
                    if (nestedElement == typeof(byte)) field.Kind = NativeSaveBinaryPreflight.Kind.ByteArray;
                    else
                    {
                        field.Kind = NativeSaveBinaryPreflight.Kind.Array;
                        if (!TryCreate(nestedElement, closure, shapes, building, unityJson,
                                out field.Element, out error)) return false;
                    }
                }
                else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    field.Kind = NativeSaveBinaryPreflight.Kind.List;
                    if (!TryCreate(type.GetGenericArguments()[0], closure, shapes, building, unityJson,
                            out field.Element, out error)) return false;
                }
                else
                {
                    field.Kind = NativeSaveBinaryPreflight.Kind.Record;
                    if (!TryBuildRecord(type, closure, shapes, building, unityJson,
                            out field.Record, out error)) return false;
                }
                return true;
            }

            private bool TryCreate(Type nestedType, HashSet<Type> closure,
                Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> shapes,
                HashSet<Type> building, bool unityJson, out NativeSaveBinaryPreflight.FieldShape field,
                out string error)
            {
                return new FieldInfoAdapter(nestedType, unityJson).TryCreate(
                    closure, shapes, building, out field, out error);
            }
        }

        private static Func<string, bool> GetEmbeddedTextValidator(Type parent, string fieldName)
        {
            if (parent == typeof(SerializableWGO) && fieldName == "anim_state_json")
                return text => WgoStateSchema.ValidateAnimatorJson(text, out _);
            if (parent == typeof(SerializableWGO.SerializebleMovementComponent) &&
                fieldName == "cur_astar_path")
                return text => NativeEmbeddedSaveJsonBoundary.TryValidateMovementPath(text, out _);
            if (parent == typeof(SerializableWGO) && fieldName == "item_data")
                return text => string.IsNullOrEmpty(text) || BoundedItemJson.TryValidate(
                    text, ItemOwnershipContext.CampaignWorldState, out _);
            if (parent == typeof(Item) && fieldName == "_serialized_data")
                return text => NativeLegacyItemJsonBoundary.TryValidateSerializedChildren(text, out _);
            return null;
        }

        internal static bool TryProbe(NativeSaveBinaryPreflight.TypeShape root,
            out NativeSaveBinaryPreflight.Profile profile, out string error)
        {
            profile = null;
            if (!NativeSerializerWireProfileProbe.TryProbe(
                    out NativeSaveBinaryPreflight.Profile primitiveProfile,
                    out byte[] exemplarBytes, out error))
                return false;

            // The DTO probes establish the primitive string/tag grammar, but
            // cannot establish that SmartSerializer's opaque header token is
            // independent of its root type. Bind the same exact bytes 8..79 to
            // a detached code-owned GameSave passed directly to SmartSerializer;
            // never call GameSave.ToBinary, capture a live save, or inspect peer
            // bytes here. Null, RealTime and Inside stored_state fixtures pin
            // the nullable framing and decoder collapse while keeping all
            // other sentinels equal; no header mask or formula is inferred.
            GameSave nullStateSave = CreateProbeGameSave(null);
            GameSave realTimeSave = CreateProbeGameSave(EnvironmentEngine.State.RealTime);
            GameSave insideSave = CreateProbeGameSave(EnvironmentEngine.State.Inside);
            if (nullStateSave == null || realTimeSave == null || insideSave == null)
            {
                error = "detached GameSave nullable-state probe could not construct its code-owned fixture";
                return false;
            }
            byte[] nullStateBytes = SmartSerializer.Serialize<GameSave>(nullStateSave);
            byte[] realTimeBytes = SmartSerializer.Serialize<GameSave>(realTimeSave);
            byte[] insideBytes = SmartSerializer.Serialize<GameSave>(insideSave);
            var rootProfile = new NativeSaveBinaryPreflight.Profile
            {
                HeaderToken = (byte[])primitiveProfile.HeaderToken.Clone(),
                Strings = primitiveProfile.Strings,
                Root = root,
                Enums = primitiveProfile.Enums
            };
            if (!HasBoundedNativeFrame(nullStateBytes) ||
                !HasBoundedNativeFrame(realTimeBytes) || !HasBoundedNativeFrame(insideBytes) ||
                !SameHeaderToken(exemplarBytes, nullStateBytes) ||
                !SameHeaderToken(nullStateBytes, realTimeBytes) ||
                !SameHeaderToken(realTimeBytes, insideBytes) ||
                !realTimeBytes.SequenceEqual(insideBytes) ||
                nullStateBytes.SequenceEqual(realTimeBytes) ||
                !NativeSaveBinaryPreflight.TryValidate(nullStateBytes, rootProfile, out error) ||
                !NativeSaveBinaryPreflight.TryValidate(realTimeBytes, rootProfile, out error) ||
                !NativeSaveBinaryPreflight.TryValidate(insideBytes, rootProfile, out error) ||
                !RoundTripsGameSave(nullStateBytes) || !RoundTripsGameSave(realTimeBytes) ||
                !RoundTripsGameSave(insideBytes))
            {
                if (string.IsNullOrEmpty(error))
                    error = "detached nullable-state framing, collapsed decode semantics, or GameSave sentinels differ";
                return false;
            }

            profile = rootProfile;
            error = string.Empty;
            return true;
        }

        private static bool HasBoundedNativeFrame(byte[] bytes) =>
            bytes != null && bytes.Length >= NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) &&
            bytes.Length <= NativeSaveBinaryPreflight.MaxBytes;

        private static GameSave CreateProbeGameSave(EnvironmentEngine.State? storedState)
        {
            var save = new GameSave
            {
                day = 31,
                dungeon_seed = 73109,
                has_global_craft_control = true,
                player_position = new Vector3(17.25f, -3.5f, 90.125f),
                unique_id_iterator = 88442211L
            };
            save.unlocked_techs.Add("native_ingress_probe_tech");
            FieldInfo environmentField = typeof(GameSave).GetField("_environment_engine_data",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (environmentField == null || environmentField.FieldType !=
                typeof(EnvironmentEngine.EnvironmentEngineData)) return null;
            environmentField.SetValue(save, new EnvironmentEngine.EnvironmentEngineData
            {
                stored_state = storedState,
                lut_line = new List<LUTAtom>
                {
                    new LUTAtom
                    {
                        lut_name = "native_ingress_probe_lut",
                        value = 0.375f,
                        lut_texture = null
                    }
                }
            });
            return save;
        }

        private static bool RoundTripsGameSave(byte[] bytes)
        {
            try
            {
                GameSave actual = SmartSerializer.Deserialize<GameSave>(bytes);
                FieldInfo environmentField = typeof(GameSave).GetField(
                    "_environment_engine_data",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var environment = actual == null || environmentField == null ? null :
                    environmentField.GetValue(actual) as EnvironmentEngine.EnvironmentEngineData;
                return actual != null && actual.day == 31 && actual.dungeon_seed == 73109 &&
                    actual.has_global_craft_control &&
                    actual.player_position.Equals(new Vector3(17.25f, -3.5f, 90.125f)) &&
                    actual.unique_id_iterator == 88442211L &&
                    actual.unlocked_techs != null &&
                    actual.unlocked_techs.Contains("native_ingress_probe_tech") &&
                    environment != null &&
                    environment.lut_line != null &&
                    environment.lut_line.Count == 1 &&
                    environment.lut_line[0].lut_name ==
                        "native_ingress_probe_lut" &&
                    environment.lut_line[0].value == 0.375f &&
                    ReferenceEquals(environment.lut_line[0].lut_texture, null) &&
                    ReferenceEquals(typeof(EnvironmentEngine.EnvironmentEngineData)
                        .GetField("stored_state").GetValue(environment), null);
            }
            catch (Exception) { return false; }
        }

        private static bool SameHeaderToken(byte[] first, byte[] second)
        {
            if (!HasBoundedNativeFrame(first) || !HasBoundedNativeFrame(second)) return false;
            for (int i = 8; i < NativeSaveBinaryPreflight.HeaderBytes; i++)
                if (first[i] != second[i]) return false;
            return true;
        }
    }
}
