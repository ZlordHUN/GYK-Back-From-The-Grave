using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Builds the initial-only scanner shape from the fixed native metadata.
    /// This deliberately does not call NativeSaveIngressProfile's separate
    /// general-save compatibility probe.
    /// </summary>
    internal static class NativeInitialGameSaveShapeBuilder
    {
        internal static bool TryBuild(Assembly gameAssembly,
            out NativeSaveBinaryPreflight.TypeShape root, out string error)
        {
            root = null;
            error = "the initial GameSave scanner shape was not built";
            if (gameAssembly == null ||
                !ReferenceEquals(gameAssembly, typeof(GameSave).Assembly) ||
                !ValidateLiteralClosure(gameAssembly, out error))
                return false;

            var cache = new Dictionary<Type, NativeSaveBinaryPreflight.TypeShape>();
            return TryBuildRecord(typeof(GameSave), gameAssembly, cache,
                out root, out error) && root != null;
        }

        private static bool ValidateLiteralClosure(Assembly assembly,
            out string error)
        {
            error = "the initial GameSave scanner closure differs from its literal schema";
            Type[] types = assembly.GetTypes();
            int count = 0;
            foreach (NativeSaveIngressSchema.TypeContract expected in
                NativeSaveIngressSchema.Contracts)
            {
                Type match = null;
                for (int i = 0; i < types.Length; i++)
                {
                    if (!string.Equals(NativeSaveIngressSchema.CanonicalTypeName(
                            types[i]), expected.Name, StringComparison.Ordinal))
                        continue;
                    if (match != null) return false;
                    match = types[i];
                }
                if (match == null || !ReferenceEquals(match.Assembly, assembly) ||
                    !NativeSaveIngressSchema.TryValidateType(match, out var contract,
                        out error) || contract.Kind != expected.Kind ||
                    (contract.Kind != "enum" &&
                     !NativeSaveIngressSchema.TryValidateDeclaredFields(match,
                        out _, out error)))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "a fixed initial GameSave type or field contract changed: " +
                            expected.Name;
                    return false;
                }
                count++;
            }
            error = count == 0 ? "the initial GameSave closure is empty" : string.Empty;
            return count > 0;
        }

        private static bool TryBuildRecord(Type type, Assembly assembly,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> cache,
            out NativeSaveBinaryPreflight.TypeShape shape, out string error)
        {
            error = "an initial root scanner record differs from the fixed native closure";
            if (cache.TryGetValue(type, out shape))
            {
                error = string.Empty;
                return true;
            }
            shape = null;
            if (type == null || !ReferenceEquals(type.Assembly, assembly) ||
                type.IsInterface || type.IsAbstract || type.ContainsGenericParameters ||
                !NativeSaveIngressSchema.TryValidateType(type, out var typeContract,
                    out error) || typeContract.Kind == "enum")
                return false;

            var candidate = new NativeSaveBinaryPreflight.TypeShape
            {
                Name = NativeSaveIngressSchema.CanonicalTypeName(type)
            };
            cache.Add(type, candidate);
            if (type == typeof(EnvironmentEngine.EnvironmentEngineData) ||
                type == typeof(TimeOfDay.SerializedTimeOfDay))
            {
                shape = candidate;
                error = string.Empty;
                return true;
            }

            for (Type current = type; current != null && current != typeof(object) &&
                    current != typeof(ValueType) &&
                    ReferenceEquals(current.Assembly, assembly);
                    current = current.BaseType)
            {
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(current,
                        out var contract, out error))
                    return Fail(type, cache, out shape);

                const BindingFlags flags = BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly;
                foreach (NativeSaveIngressSchema.FieldContract fieldContract in
                    contract.Fields.Values)
                {
                    if (!fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.BinaryIncluded))
                        continue;
                    FieldInfo field = current.GetField(fieldContract.Name, flags);
                    if (field == null || field.IsStatic ||
                        !TryBuildField(current, field, fieldContract, assembly,
                            cache, out var fieldShape, out error) ||
                        !candidate.TryAddField(fieldShape))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "an initial GameSave scanner field differs from the fixed native schema";
                        return Fail(type, cache, out shape);
                    }
                }
            }

            shape = candidate;
            error = string.Empty;
            return true;
        }

        private static bool Fail(Type type,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> cache,
            out NativeSaveBinaryPreflight.TypeShape shape)
        {
            cache.Remove(type);
            shape = null;
            return false;
        }

        private static bool TryBuildField(Type parent, FieldInfo field,
            NativeSaveIngressSchema.FieldContract contract, Assembly assembly,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> cache,
            out NativeSaveBinaryPreflight.FieldShape shape, out string error)
        {
            shape = new NativeSaveBinaryPreflight.FieldShape
            {
                Name = field.Name,
                Hash = contract.Hash,
                MaximumItems = NativeSaveBinaryPreflight.MaxCollectionItems,
                AllowNull = !field.FieldType.IsValueType
            };
            error = string.Empty;
            Type type = field.FieldType;

            bool saveRootNullOnly = parent == typeof(GameSave) &&
                ((field.Name == "_environment_engine_data" &&
                    type == typeof(EnvironmentEngine.EnvironmentEngineData)) ||
                 (field.Name == "_serialized_time_of_day" &&
                    type == typeof(TimeOfDay.SerializedTimeOfDay)));
            bool metadataNullOnly = contract.Flags.HasFlag(
                NativeSaveIngressSchema.FieldFlags.BinaryNullOnly);
            if (saveRootNullOnly || metadataNullOnly)
            {
                if (type.IsValueType || metadataNullOnly &&
                    (parent != typeof(LUTAtom) || field.Name != "lut_texture" ||
                     type != typeof(Texture2D)))
                {
                    error = "an initial null-only binary field differs from its exact fixed contract";
                    return false;
                }
                shape.Kind = NativeSaveBinaryPreflight.Kind.NullOnlyReference;
                shape.AllowNull = true;
                return true;
            }

            return TryBuildType(type, parent, assembly, cache, shape, out error);
        }

        private static bool TryBuildType(Type type, Type parent, Assembly assembly,
            Dictionary<Type, NativeSaveBinaryPreflight.TypeShape> cache,
            NativeSaveBinaryPreflight.FieldShape field, out string error)
        {
            error = string.Empty;
            field.AllowNull = !type.IsValueType;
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
                if (!NativeSaveIngressSchema.TryValidateType(type, out var contract,
                        out error) || contract.Kind != "enum") return false;
                field.EnumType = type;
                Type underlying = Enum.GetUnderlyingType(type);
                if (underlying == typeof(int)) field.Kind = NativeSaveBinaryPreflight.Kind.Enum32;
                else if (underlying == typeof(long)) field.Kind = NativeSaveBinaryPreflight.Kind.Enum64;
                else { error = "an initial native enum uses an unsupported underlying type"; return false; }
            }
            else if (type.IsArray && type.GetArrayRank() == 1)
            {
                Type element = type.GetElementType();
                if (element == typeof(byte)) field.Kind = NativeSaveBinaryPreflight.Kind.ByteArray;
                else
                {
                    field.Kind = NativeSaveBinaryPreflight.Kind.Array;
                    field.Element = NewElementField();
                    if (!TryBuildType(element, parent, assembly, cache, field.Element,
                            out error)) return false;
                }
            }
            else if (type.IsGenericType &&
                type.GetGenericTypeDefinition() == typeof(List<>))
            {
                field.Kind = NativeSaveBinaryPreflight.Kind.List;
                Type element = type.GetGenericArguments()[0];
                field.MaximumItems = NativeSaveBinaryPreflight.MaxCollectionItems;
                if (parent == typeof(CraftsInventory) &&
                    field.Name == "additional_crafts")
                {
                    field.MaximumItems = 0;
                    field.Element = NewElementField();
                    field.Element.Kind = NativeSaveBinaryPreflight.Kind.NullOnlyReference;
                    field.Element.AllowNull = true;
                    field.Element.MaximumItems = 0;
                }
                else
                {
                    field.Element = NewElementField();
                    if (!TryBuildType(element, parent, assembly, cache, field.Element,
                            out error)) return false;
                }
            }
            else if (type == typeof(byte[]))
                field.Kind = NativeSaveBinaryPreflight.Kind.ByteArray;
            else
            {
                if (!ReferenceEquals(type.Assembly, assembly))
                {
                    error = "an initial native scanner record is outside the fixed game assembly";
                    return false;
                }
                field.Kind = NativeSaveBinaryPreflight.Kind.Record;
                return TryBuildRecord(type, assembly, cache, out field.Record,
                    out error);
            }
            return true;
        }

        private static NativeSaveBinaryPreflight.FieldShape NewElementField() =>
            new NativeSaveBinaryPreflight.FieldShape
            {
                Name = "$element",
                AllowNull = true,
                MaximumItems = NativeSaveBinaryPreflight.MaxCollectionItems
            };
    }
}
