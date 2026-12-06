using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A private mod-owned copy of the fixed binary-included field graph of the
    /// initial map. This is a field snapshot, not a native byte image or proof
    /// that SmartSerializer/custom callbacks would produce equivalent bytes.
    /// </summary>
    internal sealed class NativeBootstrapMapFieldSnapshot
    {
        internal enum NodeKind
        {
            Null,
            Boolean,
            SignedInteger,
            UnsignedInteger,
            Single,
            Double,
            Character,
            String,
            Enum,
            Vector2,
            Vector3,
            Quaternion,
            Record,
            List,
            Array
        }

        /// <summary>
        /// Nodes contain only immutable scalar values and private arrays of
        /// other immutable nodes. No native record, array, list, or mutable
        /// child collection escapes through this surface.
        /// </summary>
        internal sealed class Node
        {
            private readonly string declaredTypeName;
            private readonly object scalarValue;
            private readonly string[] fieldNames;
            private readonly Node[] fields;
            private readonly Node[] elements;

            private Node(NodeKind kind, string typeName, object scalar,
                string[] names, Node[] fieldValues, Node[] elementValues)
            {
                Kind = kind;
                declaredTypeName = typeName ?? string.Empty;
                scalarValue = scalar;
                fieldNames = names;
                fields = fieldValues;
                elements = elementValues;
            }

            internal NodeKind Kind { get; }
            internal string DeclaredTypeName => declaredTypeName;
            internal object ScalarValue => scalarValue;
            internal int FieldCount => fields == null ? 0 : fields.Length;
            internal int ElementCount => elements == null ? 0 : elements.Length;

            internal string FieldNameAt(int index) => fieldNames[index];
            internal Node FieldAt(int index) => fields[index];
            internal Node ElementAt(int index) => elements[index];

            internal Node FindField(string name)
            {
                if (name == null || fieldNames == null) return null;
                for (int i = 0; i < fieldNames.Length; i++)
                    if (string.Equals(fieldNames[i], name,
                            StringComparison.Ordinal))
                        return fields[i];
                return null;
            }

            internal static Node CreateScalar(NodeKind kind, string typeName,
                object value) => new Node(kind, typeName, value, null, null, null);

            internal static Node CreateRecord(NodeKind kind, string typeName,
                string[] names, Node[] values) =>
                new Node(kind, typeName, null,
                    names == null ? null : (string[])names.Clone(),
                    values == null ? null : (Node[])values.Clone(), null);

            internal static Node CreateCollection(NodeKind kind, string typeName,
                Node[] values) => new Node(kind, typeName, null, null, null,
                    values == null ? null : (Node[])values.Clone());
        }

        private sealed class RecordMetadata
        {
            internal readonly FieldInfo[] Fields;
            internal readonly string[] Names;

            internal RecordMetadata(FieldInfo[] fields, string[] names)
            {
                Fields = fields;
                Names = names;
            }
        }

        private sealed class Budget
        {
            internal int Nodes;
            internal int Fields;
            internal int TotalCollectionItems;
            internal int StringEntries;
            internal long StringUnits;
            internal bool InitialGameSave;
        }

        private static readonly object MetadataGate = new object();
        private static readonly Dictionary<Type, RecordMetadata> MetadataCache =
            new Dictionary<Type, RecordMetadata>();

        private readonly Node root;

        private NativeBootstrapMapFieldSnapshot(Node completeRoot)
        {
            root = completeRoot;
        }

        internal Node Root => root;

        /// <summary>
        /// Captures only fields marked BinaryIncluded by the fixed source-owned
        /// schema. The guarded map admission has already run at the call site;
        /// this routine deliberately does not invoke gameplay validators,
        /// Item/GameRes getters, native constructors, or serializers.
        /// </summary>
        internal static bool TryCreate(object map,
            out NativeBootstrapMapFieldSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = "the native bootstrap map field snapshot was not admitted";
            if (map == null || map.GetType() != typeof(SerializableGameMap))
            {
                error = "the native bootstrap map snapshot requires the exact map record type";
                return false;
            }

            try
            {
                var preflight = new Budget();
                var ancestors = new List<object>(NativeSaveBinaryPreflight.MaxDepth + 1);
                if (!TryPreflightValue(map, typeof(SerializableGameMap),
                        preflight, ancestors, 0, out error))
                    return false;

                // Node and child-array construction starts only after the
                // complete graph has passed the fixed bounds. The construction
                // pass independently rechecks each current field, type, count,
                // cycle, and limit. Matching counters do not make this a
                // content-stability or whole-WORLD atomicity check.
                var construction = new Budget();
                ancestors.Clear();
                if (!TryBuildValue(map, typeof(SerializableGameMap),
                        construction, ancestors, 0, out Node completeRoot,
                        out error))
                    return false;
                if (construction.Nodes != preflight.Nodes ||
                    construction.Fields != preflight.Fields ||
                    construction.TotalCollectionItems !=
                        preflight.TotalCollectionItems ||
                    construction.StringEntries != preflight.StringEntries ||
                    construction.StringUnits != preflight.StringUnits)
                {
                    error = "the native bootstrap map changed occurrence counts while its private field snapshot was being built";
                    return false;
                }

                snapshot = new NativeBootstrapMapFieldSnapshot(completeRoot);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                snapshot = null;
                error = "the native bootstrap map field snapshot failed: " +
                    exception.GetType().Name;
                return false;
            }
        }

        internal static bool TryCreateInitialGameSaveRoot(GameSave save,
            NativeBootstrapMapFieldSnapshot mapSnapshot, out Node root,
            out string error)
        {
            root = null;
            error = "the initial native GameSave root snapshot was not admitted";
            if (save == null || save.GetType() != typeof(GameSave) ||
                mapSnapshot == null || mapSnapshot.Root == null)
            {
                error = "the initial native GameSave snapshot requires the exact save and an admitted immutable map";
                return false;
            }

            try
            {
                if (!TryGetRecordMetadata(typeof(GameSave),
                        out RecordMetadata metadata, out error) ||
                    metadata.Fields.Length != 45 ||
                    !HasExactInitialRootFields(metadata))
                {
                    error = "the initial native GameSave no longer has the exact 45-field binary schema";
                    return false;
                }

                var preflight = new Budget { InitialGameSave = true };
                var ancestors = new List<object>(NativeSaveBinaryPreflight.MaxDepth + 1);
                if (!TryCountNode(preflight, 0, typeof(GameSave), out error) ||
                    !TryCountFields(preflight, metadata.Fields.Length, out error))
                    return false;
                for (int i = 0; i < metadata.Fields.Length; i++)
                {
                    FieldInfo field = metadata.Fields[i];
                    if (field.Name == "map")
                    {
                        if (field.FieldType != typeof(SerializableGameMap) ||
                            !TryCountFrozenSnapshotNode(mapSnapshot.Root,
                                field.FieldType, preflight, 1, out error))
                            return false;
                        continue;
                    }

                    object value = field.GetValue(save);
                    if (!ValidateInitialGameSaveField(field, value, out error) ||
                        !TryPreflightValue(value, field.FieldType, preflight,
                            ancestors, 1, out error))
                        return false;
                }

                var construction = new Budget { InitialGameSave = true };
                ancestors.Clear();
                if (!TryCountNode(construction, 0, typeof(GameSave), out error) ||
                    !TryCountFields(construction, metadata.Fields.Length, out error))
                    return false;
                var values = new Node[metadata.Fields.Length];
                for (int i = 0; i < metadata.Fields.Length; i++)
                {
                    FieldInfo field = metadata.Fields[i];
                    if (field.Name == "map")
                    {
                        if (field.FieldType != typeof(SerializableGameMap) ||
                            !TryCountFrozenSnapshotNode(mapSnapshot.Root,
                                field.FieldType, construction, 1, out error))
                            return false;
                        values[i] = mapSnapshot.Root;
                        continue;
                    }

                    object value = field.GetValue(save);
                    if (!ValidateInitialGameSaveField(field, value, out error) ||
                        !TryBuildValue(value, field.FieldType, construction,
                            ancestors, 1, out values[i], out error))
                        return false;
                }

                if (construction.Nodes != preflight.Nodes ||
                    construction.Fields != preflight.Fields ||
                    construction.TotalCollectionItems !=
                        preflight.TotalCollectionItems ||
                    construction.StringEntries != preflight.StringEntries ||
                    construction.StringUnits != preflight.StringUnits)
                {
                    error = "the initial native GameSave changed occurrence counts while its private root snapshot was being built";
                    return false;
                }

                root = Node.CreateRecord(NodeKind.Record,
                    NativeSaveIngressSchema.CanonicalTypeName(typeof(GameSave)),
                    metadata.Names, values);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                root = null;
                error = "the initial native GameSave root snapshot failed safely: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool HasExactInitialRootFields(RecordMetadata metadata)
        {
            if (metadata == null || metadata.Fields == null ||
                metadata.Names == null || metadata.Fields.Length != 45 ||
                metadata.Names.Length != 45)
                return false;

            bool hasMap = false;
            bool hasEnvironment = false;
            bool hasSerializedTime = false;
            for (int i = 0; i < metadata.Fields.Length; i++)
            {
                FieldInfo field = metadata.Fields[i];
                if (field == null || !string.Equals(field.Name,
                        metadata.Names[i], StringComparison.Ordinal))
                    return false;
                if (field.Name == "map")
                {
                    if (hasMap || field.FieldType != typeof(SerializableGameMap))
                        return false;
                    hasMap = true;
                }
                else if (field.Name == "_environment_engine_data")
                {
                    if (hasEnvironment || field.FieldType !=
                        typeof(EnvironmentEngine.EnvironmentEngineData))
                        return false;
                    hasEnvironment = true;
                }
                else if (field.Name == "_serialized_time_of_day")
                {
                    if (hasSerializedTime || field.FieldType !=
                        typeof(TimeOfDay.SerializedTimeOfDay))
                        return false;
                    hasSerializedTime = true;
                }
            }
            return hasMap && hasEnvironment && hasSerializedTime;
        }

        private static bool ValidateInitialGameSaveField(FieldInfo field,
            object value, out string error)
        {
            error = string.Empty;
            if (field == null) return false;
            if (field.DeclaringType == typeof(GameSave) &&
                (field.Name == "_environment_engine_data" ||
                 field.Name == "_serialized_time_of_day") && value != null)
            {
                error = "an initial-only GameSave contains environment or serialized time state before the native writer";
                return false;
            }
            if (field.DeclaringType == typeof(CraftsInventory) &&
                field.Name == "additional_crafts" && value != null)
            {
                if (value.GetType() != field.FieldType ||
                    !(value is IList list) || list.Count != 0)
                {
                    error = "an initial-only CraftsInventory contains custom additional crafts";
                    return false;
                }
            }
            return true;
        }

        private static bool TryCountFrozenSnapshotNode(Node node, Type type,
            Budget budget, int depth, out string error)
        {
            error = "the immutable map graft does not match the fixed initial GameSave shape";
            if (node == null || type == null || !TryCountNode(budget, depth,
                    type, out error) || !string.Equals(node.DeclaredTypeName,
                    NativeSaveIngressSchema.CanonicalTypeName(type),
                    StringComparison.Ordinal))
                return false;

            if (node.Kind == NodeKind.Null)
            {
                if (type.IsValueType || node.ScalarValue != null ||
                    node.FieldCount != 0 || node.ElementCount != 0)
                    return false;
                error = string.Empty;
                return true;
            }

            if (IsScalarType(type, out NodeKind scalarKind))
            {
                if (node.Kind != scalarKind || node.ScalarValue == null ||
                    node.FieldCount != 0 || node.ElementCount != 0)
                    return false;
                if (type == typeof(string) &&
                    !TryCountString(budget, (string)node.ScalarValue, out error))
                    return false;
                error = string.Empty;
                return true;
            }
            if (type.IsEnum)
            {
                if (!NativeSaveIngressSchema.TryValidateType(type,
                        out NativeSaveIngressSchema.TypeContract contract,
                        out error) || contract.Kind != "enum" ||
                    node.Kind != NodeKind.Enum || node.ScalarValue == null ||
                    node.FieldCount != 0 || node.ElementCount != 0)
                    return false;
                Type underlying = Enum.GetUnderlyingType(type);
                if ((underlying != typeof(int) && underlying != typeof(long)) ||
                    node.ScalarValue.GetType() != underlying)
                {
                    error = "the immutable map graft contains an unsupported enum representation";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            if (type == typeof(Vector2) || type == typeof(Vector3) ||
                type == typeof(Quaternion))
            {
                int componentCount = type == typeof(Vector2) ? 2 :
                    type == typeof(Vector3) ? 3 : 4;
                NodeKind expected = type == typeof(Vector2) ? NodeKind.Vector2 :
                    type == typeof(Vector3) ? NodeKind.Vector3 : NodeKind.Quaternion;
                if (node.Kind != expected || node.FieldCount != componentCount ||
                    node.ElementCount != 0 || node.ScalarValue != null)
                    return false;
                for (int i = 0; i < componentCount; i++)
                    if (!string.Equals(node.FieldNameAt(i),
                            VectorComponentName(i), StringComparison.Ordinal) ||
                        !TryCountFrozenSnapshotNode(node.FieldAt(i), typeof(float),
                            budget, depth + 1, out error))
                        return false;
                error = string.Empty;
                return true;
            }
            if (type.IsArray || IsExactListType(type))
            {
                NodeKind expected = type.IsArray ? NodeKind.Array : NodeKind.List;
                if (node.Kind != expected || node.FieldCount != 0 ||
                    node.ScalarValue != null ||
                    !TryCountCollection(budget, node.ElementCount, out error))
                    return false;
                Type elementType = type.IsArray ? type.GetElementType() :
                    type.GetGenericArguments()[0];
                for (int i = 0; i < node.ElementCount; i++)
                    if (!TryCountFrozenSnapshotNode(node.ElementAt(i),
                            elementType, budget, depth + 1, out error))
                        return false;
                error = string.Empty;
                return true;
            }

            if (node.Kind != NodeKind.Record || node.ElementCount != 0 ||
                node.ScalarValue != null ||
                !TryGetRecordMetadata(type, out RecordMetadata metadata,
                    out error) || node.FieldCount != metadata.Fields.Length ||
                !TryCountFields(budget, metadata.Fields.Length, out error))
                return false;
            for (int i = 0; i < metadata.Fields.Length; i++)
                if (!string.Equals(node.FieldNameAt(i), metadata.Names[i],
                        StringComparison.Ordinal) ||
                    !TryCountFrozenSnapshotNode(node.FieldAt(i),
                        metadata.Fields[i].FieldType, budget, depth + 1,
                        out error))
                    return false;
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

        private static bool TryPreflightValue(object value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out string error)
        {
            if (!TryCountNode(budget, depth, declaredType, out error)) return false;
            if (value == null)
            {
                if (declaredType.IsValueType)
                {
                    error = "a required native value-type field is null";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            if (value.GetType() != declaredType)
            {
                error = "a native field has an unknown or subclass runtime type";
                return false;
            }

            if (IsScalarType(declaredType, out _))
            {
                if (declaredType == typeof(string) &&
                    !TryCountString(budget, (string)value, out error))
                    return false;
                error = string.Empty;
                return true;
            }
            if (declaredType == typeof(Vector2) ||
                declaredType == typeof(Vector3) ||
                declaredType == typeof(Quaternion))
            {
                int components = declaredType == typeof(Vector2) ? 2 :
                    declaredType == typeof(Vector3) ? 3 : 4;
                for (int i = 0; i < components; i++)
                    if (!TryCountNode(budget, depth + 1, typeof(float),
                            out error)) return false;
                error = string.Empty;
                return true;
            }

            if (declaredType.IsEnum)
            {
                if (!NativeSaveIngressSchema.TryValidateType(declaredType,
                        out NativeSaveIngressSchema.TypeContract enumContract,
                        out error) || enumContract.Kind != "enum")
                {
                    error = "an enum field has no exact fixed native schema contract";
                    return false;
                }
                return true;
            }

            if (declaredType.IsArray)
                return TryPreflightArray((Array)value, declaredType, budget,
                    ancestors, depth, out error);

            if (IsExactListType(declaredType))
                return TryPreflightList((IList)value, declaredType, budget,
                    ancestors, depth, out error);

            return TryPreflightRecord(value, declaredType, budget, ancestors,
                depth, out error);
        }

        private static bool TryPreflightArray(Array value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out string error)
        {
            if (value.GetType() != declaredType || declaredType.GetArrayRank() != 1)
            {
                error = "a native array field changed its exact declared shape";
                return false;
            }
            if (!TryEnterReference(value, ancestors, out error)) return false;
            try
            {
                int count = value.Length;
                if (!TryCountCollection(budget, count, out error)) return false;
                Type elementType = declaredType.GetElementType();
                for (int i = 0; i < count; i++)
                    if (!TryPreflightValue(value.GetValue(i), elementType,
                            budget, ancestors, depth + 1, out error))
                        return false;
                error = string.Empty;
                return true;
            }
            finally { ancestors.RemoveAt(ancestors.Count - 1); }
        }

        private static bool TryPreflightList(IList value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out string error)
        {
            if (value.GetType() != declaredType || !IsExactListType(declaredType))
            {
                error = "a native collection field has an unsupported list subtype";
                return false;
            }
            if (!TryEnterReference(value, ancestors, out error)) return false;
            try
            {
                int count = value.Count;
                if (!TryCountCollection(budget, count, out error)) return false;
                Type elementType = declaredType.GetGenericArguments()[0];
                for (int i = 0; i < count; i++)
                    if (!TryPreflightValue(value[i], elementType, budget,
                            ancestors, depth + 1, out error))
                        return false;
                if (value.Count != count)
                {
                    error = "a native list changed size during snapshot preflight";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            finally { ancestors.RemoveAt(ancestors.Count - 1); }
        }

        private static bool TryPreflightRecord(object value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out string error)
        {
            if (!TryGetRecordMetadata(declaredType, out RecordMetadata metadata,
                    out error)) return false;
            bool tracksIdentity = !declaredType.IsValueType;
            if (tracksIdentity && !TryEnterReference(value, ancestors,
                    out error)) return false;
            try
            {
                if (!TryCountFields(budget, metadata.Fields.Length, out error))
                    return false;
                for (int i = 0; i < metadata.Fields.Length; i++)
                {
                    FieldInfo field = metadata.Fields[i];
                    object child = field.GetValue(value);
                    if (budget.InitialGameSave &&
                            !ValidateInitialGameSaveField(field, child, out error) ||
                        !TryPreflightValue(child, field.FieldType, budget,
                            ancestors, depth + 1, out error))
                        return false;
                }
                error = string.Empty;
                return true;
            }
            finally
            {
                if (tracksIdentity) ancestors.RemoveAt(ancestors.Count - 1);
            }
        }

        private static bool TryBuildValue(object value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out Node node,
            out string error)
        {
            node = null;
            if (!TryCountNode(budget, depth, declaredType, out error)) return false;
            string typeName = NativeSaveIngressSchema.CanonicalTypeName(declaredType);
            if (value == null)
            {
                if (declaredType.IsValueType)
                {
                    error = "a required native value-type field became null during snapshot construction";
                    return false;
                }
                node = Node.CreateScalar(NodeKind.Null, typeName, null);
                error = string.Empty;
                return true;
            }

            if (value.GetType() != declaredType)
            {
                error = "a native field changed to an unknown or subclass runtime type during snapshot construction";
                return false;
            }

            if (IsScalarType(declaredType, out NodeKind scalarKind))
            {
                if (declaredType == typeof(string))
                {
                    string text = (string)value;
                    if (!TryCountString(budget, text, out error)) return false;
                }
                node = Node.CreateScalar(scalarKind, typeName,
                    CopyScalar(value, declaredType));
                error = string.Empty;
                return true;
            }
            if (declaredType == typeof(Vector2))
                return TryBuildVector2((Vector2)value, typeName, budget,
                    depth, out node, out error);
            if (declaredType == typeof(Vector3))
                return TryBuildVector3((Vector3)value, typeName, budget,
                    depth, out node, out error);
            if (declaredType == typeof(Quaternion))
                return TryBuildQuaternion((Quaternion)value, typeName, budget,
                    depth, out node, out error);
            if (declaredType.IsEnum)
            {
                if (!NativeSaveIngressSchema.TryValidateType(declaredType,
                        out NativeSaveIngressSchema.TypeContract enumContract,
                        out error) || enumContract.Kind != "enum" ||
                    !TryCopyEnum(value, declaredType, out object enumValue))
                {
                    error = "an enum field changed or no longer has its exact fixed schema contract";
                    return false;
                }
                node = Node.CreateScalar(NodeKind.Enum, typeName, enumValue);
                error = string.Empty;
                return true;
            }
            if (declaredType.IsArray)
                return TryBuildArray((Array)value, declaredType, budget,
                    ancestors, depth, out node, out error);
            if (IsExactListType(declaredType))
                return TryBuildList((IList)value, declaredType, budget,
                    ancestors, depth, out node, out error);
            return TryBuildRecord(value, declaredType, budget, ancestors, depth,
                out node, out error);
        }

        private static bool TryBuildArray(Array value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out Node node,
            out string error)
        {
            node = null;
            if (value.GetType() != declaredType || declaredType.GetArrayRank() != 1)
            {
                error = "a native array field changed its exact declared shape during snapshot construction";
                return false;
            }
            if (!TryEnterReference(value, ancestors, out error)) return false;
            try
            {
                int count = value.Length;
                if (!TryCountCollection(budget, count, out error)) return false;
                var elements = new Node[count];
                Type elementType = declaredType.GetElementType();
                for (int i = 0; i < count; i++)
                    if (!TryBuildValue(value.GetValue(i), elementType, budget,
                            ancestors, depth + 1, out elements[i], out error))
                        return false;
                node = Node.CreateCollection(NodeKind.Array,
                    NativeSaveIngressSchema.CanonicalTypeName(declaredType),
                    elements);
                error = string.Empty;
                return true;
            }
            finally { ancestors.RemoveAt(ancestors.Count - 1); }
        }

        private static bool TryBuildList(IList value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out Node node,
            out string error)
        {
            node = null;
            if (value.GetType() != declaredType || !IsExactListType(declaredType))
            {
                error = "a native collection changed to an unsupported list subtype during snapshot construction";
                return false;
            }
            if (!TryEnterReference(value, ancestors, out error)) return false;
            try
            {
                int count = value.Count;
                if (!TryCountCollection(budget, count, out error)) return false;
                var elements = new Node[count];
                Type elementType = declaredType.GetGenericArguments()[0];
                for (int i = 0; i < count; i++)
                    if (!TryBuildValue(value[i], elementType, budget,
                            ancestors, depth + 1, out elements[i], out error))
                        return false;
                if (value.Count != count)
                {
                    error = "a native list changed size during snapshot construction";
                    return false;
                }
                node = Node.CreateCollection(NodeKind.List,
                    NativeSaveIngressSchema.CanonicalTypeName(declaredType),
                    elements);
                error = string.Empty;
                return true;
            }
            finally { ancestors.RemoveAt(ancestors.Count - 1); }
        }

        private static bool TryBuildRecord(object value, Type declaredType,
            Budget budget, List<object> ancestors, int depth, out Node node,
            out string error)
        {
            node = null;
            if (!TryGetRecordMetadata(declaredType, out RecordMetadata metadata,
                    out error)) return false;
            bool tracksIdentity = !declaredType.IsValueType;
            if (tracksIdentity && !TryEnterReference(value, ancestors,
                    out error)) return false;
            try
            {
                if (!TryCountFields(budget, metadata.Fields.Length, out error))
                    return false;
                var values = new Node[metadata.Fields.Length];
                for (int i = 0; i < metadata.Fields.Length; i++)
                {
                    FieldInfo field = metadata.Fields[i];
                    object child = field.GetValue(value);
                    if (budget.InitialGameSave &&
                            !ValidateInitialGameSaveField(field, child, out error) ||
                        !TryBuildValue(child, field.FieldType, budget,
                            ancestors, depth + 1, out values[i], out error))
                        return false;
                }
                node = Node.CreateRecord(NodeKind.Record,
                    NativeSaveIngressSchema.CanonicalTypeName(declaredType),
                    metadata.Names, values);
                error = string.Empty;
                return true;
            }
            finally
            {
                if (tracksIdentity) ancestors.RemoveAt(ancestors.Count - 1);
            }
        }

        private static bool TryBuildVector2(Vector2 value, string typeName,
            Budget budget, int depth, out Node node, out string error) =>
            TryBuildVector(NodeKind.Vector2, typeName,
                new[] { "x", "y" }, new[] { value.x, value.y },
                budget, depth, out node, out error);

        private static bool TryBuildVector3(Vector3 value, string typeName,
            Budget budget, int depth, out Node node, out string error) =>
            TryBuildVector(NodeKind.Vector3, typeName,
                new[] { "x", "y", "z" }, new[] { value.x, value.y, value.z },
                budget, depth, out node, out error);

        private static bool TryBuildQuaternion(Quaternion value, string typeName,
            Budget budget, int depth, out Node node, out string error) =>
            TryBuildVector(NodeKind.Quaternion, typeName,
                new[] { "x", "y", "z", "w" },
                new[] { value.x, value.y, value.z, value.w },
                budget, depth, out node, out error);

        private static bool TryBuildVector(NodeKind kind, string typeName,
            string[] names, float[] components, Budget budget, int depth,
            out Node node, out string error)
        {
            node = null;
            var values = new Node[components.Length];
            for (int i = 0; i < components.Length; i++)
            {
                if (!TryCountNode(budget, depth + 1, typeof(float), out error))
                    return false;
                values[i] = Node.CreateScalar(NodeKind.Single,
                    typeof(float).FullName, components[i]);
            }
            node = Node.CreateRecord(kind, typeName, names, values);
            error = string.Empty;
            return true;
        }

        private static bool TryCountNode(Budget budget, int depth, Type type,
            out string error)
        {
            if (depth > NativeSaveBinaryPreflight.MaxDepth ||
                budget.Nodes >= NativeSaveBinaryPreflight.MaxNodes)
            {
                error = "the native bootstrap map snapshot exceeded its depth or node limit";
                return false;
            }
            budget.Nodes++;
            error = string.Empty;
            return true;
        }

        private static bool TryCountFields(Budget budget, int count,
            out string error)
        {
            if (count < 0 || count > NativeSaveBinaryPreflight.MaxFields ||
                budget.Fields > NativeSaveBinaryPreflight.MaxFields - count)
            {
                error = "the native bootstrap map snapshot exceeded its field limit";
                return false;
            }
            budget.Fields += count;
            error = string.Empty;
            return true;
        }

        private static bool TryCountCollection(Budget budget, int count,
            out string error)
        {
            if (count < 0 || count > NativeSaveBinaryPreflight.MaxCollectionItems ||
                budget.TotalCollectionItems >
                    NativeSaveBinaryPreflight.MaxTotalCollectionItems - count)
            {
                error = "the native bootstrap map snapshot exceeded its collection limit";
                return false;
            }
            budget.TotalCollectionItems += count;
            error = string.Empty;
            return true;
        }

        private static bool TryCountString(Budget budget, string value,
            out string error)
        {
            if (budget.StringEntries >= NativeSaveBinaryPreflight.MaxStringEntries ||
                value.Length > NativeSaveBinaryPreflight.MaxStringUnits ||
                budget.StringUnits >
                    NativeSaveBinaryPreflight.MaxTotalStringUnits - value.Length)
            {
                error = "the native bootstrap map snapshot exceeded its text limit";
                return false;
            }
            budget.StringEntries++;
            budget.StringUnits += value.Length;
            error = string.Empty;
            return true;
        }

        private static bool TryEnterReference(object value,
            List<object> ancestors, out string error)
        {
            for (int i = 0; i < ancestors.Count; i++)
            {
                if (ReferenceEquals(ancestors[i], value))
                {
                    error = "the native bootstrap map snapshot encountered a reference cycle";
                    return false;
                }
            }
            ancestors.Add(value);
            error = string.Empty;
            return true;
        }

        private static bool TryGetRecordMetadata(Type type,
            out RecordMetadata metadata, out string error)
        {
            metadata = null;
            error = string.Empty;
            lock (MetadataGate)
                if (MetadataCache.TryGetValue(type, out metadata))
                {
                    error = string.Empty;
                    return true;
                }

            NativeSaveIngressSchema.TypeContract contract = null;
            if (type == null || type.IsEnum || type.IsPrimitive ||
                type == typeof(string) || type.IsArray || IsExactListType(type) ||
                !NativeSaveIngressSchema.TryValidateDeclaredFields(type,
                    out contract, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "a native record type has no exact fixed field schema";
                else
                    error = NativeSaveIngressSchema.CanonicalTypeName(type) +
                        ": " + error;
                return false;
            }

            var fields = new List<FieldInfo>();
            var names = new List<string>();
            for (Type current = type; current != null && current != typeof(object) &&
                    current != typeof(ValueType); current = current.BaseType)
            {
                if (!NativeSaveIngressSchema.TryValidateDeclaredFields(current,
                        out NativeSaveIngressSchema.TypeContract currentContract,
                        out error)) return false;
                const BindingFlags flags = BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly;
                FieldInfo[] declared = current.GetFields(flags);
                foreach (FieldInfo field in declared)
                {
                    if (!currentContract.Fields.TryGetValue(field.Name,
                            out NativeSaveIngressSchema.FieldContract fieldContract))
                    {
                        error = "a native field is absent from the fixed metadata contract";
                        return false;
                    }
                    if (!fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.BinaryIncluded))
                        continue;
                    if (field.IsStatic || fieldContract.Flags.HasFlag(
                            NativeSaveIngressSchema.FieldFlags.UnityObjectOmitted))
                    {
                        error = "the fixed native binary field metadata contains an unsupported field";
                        return false;
                    }
                    fields.Add(field);
                    names.Add(field.Name);
                }
            }
            if (fields.Count == 0)
            {
                error = "a native record has no fixed binary-included fields";
                return false;
            }

            int[] order = Enumerable.Range(0, fields.Count)
                .OrderBy(index => names[index], StringComparer.Ordinal).ToArray();
            var orderedFields = new FieldInfo[order.Length];
            var orderedNames = new string[order.Length];
            for (int i = 0; i < order.Length; i++)
            {
                orderedFields[i] = fields[order[i]];
                orderedNames[i] = names[order[i]];
            }
            metadata = new RecordMetadata(orderedFields, orderedNames);
            lock (MetadataGate)
            {
                if (!MetadataCache.TryGetValue(type, out RecordMetadata cached))
                    MetadataCache.Add(type, metadata);
                else metadata = cached;
            }
            error = string.Empty;
            return true;
        }

        private static bool IsExactListType(Type type) => type != null &&
            type.IsGenericType &&
            type.GetGenericTypeDefinition() == typeof(List<>) &&
            type.GetGenericArguments().Length == 1;

        private static bool IsScalarType(Type type, out NodeKind kind)
        {
            if (type == typeof(bool)) kind = NodeKind.Boolean;
            else if (type == typeof(string)) kind = NodeKind.String;
            else if (type == typeof(sbyte) || type == typeof(short) ||
                type == typeof(int) || type == typeof(long))
                kind = NodeKind.SignedInteger;
            else if (type == typeof(byte) || type == typeof(ushort) ||
                type == typeof(uint) || type == typeof(ulong))
                kind = NodeKind.UnsignedInteger;
            else if (type == typeof(float)) kind = NodeKind.Single;
            else if (type == typeof(double)) kind = NodeKind.Double;
            else if (type == typeof(char)) kind = NodeKind.Character;
            else
            {
                kind = default(NodeKind);
                return false;
            }
            return true;
        }

        private static object CopyScalar(object value, Type type)
        {
            if (type == typeof(bool)) return (bool)value;
            if (type == typeof(sbyte)) return (sbyte)value;
            if (type == typeof(byte)) return (byte)value;
            if (type == typeof(short)) return (short)value;
            if (type == typeof(ushort)) return (ushort)value;
            if (type == typeof(int)) return (int)value;
            if (type == typeof(uint)) return (uint)value;
            if (type == typeof(long)) return (long)value;
            if (type == typeof(ulong)) return (ulong)value;
            if (type == typeof(float)) return (float)value;
            if (type == typeof(double)) return (double)value;
            if (type == typeof(char)) return (char)value;
            if (type == typeof(string)) return (string)value;
            throw new InvalidOperationException("Unsupported native snapshot scalar type.");
        }

        private static bool TryCopyEnum(object value, Type enumType,
            out object copied)
        {
            copied = null;
            Type underlying = Enum.GetUnderlyingType(enumType);
            try
            {
                copied = Convert.ChangeType(value, underlying,
                    CultureInfo.InvariantCulture);
                return copied != null && copied.GetType() == underlying;
            }
            catch (Exception) { return false; }
        }
    }
}
