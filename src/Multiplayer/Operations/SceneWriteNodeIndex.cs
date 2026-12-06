using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's node index for scene.write:v1 (decision CS, note CS). It answers a node's kind and literal arguments from
    /// the game's own loaded flow graph asset, read by reflection. The repository keeps no node bodies
    /// (StoryInventory/README.md), so the host reads its own copy at run time.
    ///
    /// Identity: a node is named by its NodeCanvas ID. The ID is the node's position in the asset's serialized node list plus
    /// one, set when the asset is deserialized (Assembly-CSharp-firstpass/NodeCanvas/Framework/Internal/GraphSerializationData.cs:66-77).
    /// A running copy is made by Graph.Clone, which Unity instantiates through the same deserialization
    /// (Assembly-CSharp-firstpass/NodeCanvas/Framework/Graph.cs:402-407; GraphOwner.cs:89-106), so the ID is the same there.
    ///
    /// Literals: a flow node holds its unconnected value inputs in FlowNode._inputPortValues (FlowNode.cs:36-37, written at
    /// FlowNode.cs:57-68). A value input fed by a connection (a BinderConnection whose targetPortID names it,
    /// BinderConnection.cs:65) is computed. A BBParameter field that names a blackboard variable is computed. Computed values
    /// are never listed, so they are never compared. A BBParameter field with a literal value is listed under its field name.
    ///
    /// What this index does not do: no graph is run, started, cloned or instantiated, and no graph logic runs; the asset is not
    /// changed; nothing is written to the repository. Graph values from a port or a variable are not known, and neither is the
    /// branch a graph takes or the order of its nodes. A literal of a type the wire cannot carry (see
    /// <see cref="SceneWriteGraphReflection.TryFormatLiteral"/>) is not listed, and a node whose listed literals the wire cannot
    /// carry is unreadable, so a write to it is refused.
    /// </summary>
    internal sealed class SceneWriteNodeIndex : ISceneWriteNodeIndex
    {
        /// <summary>The most graphs whose nodes are kept at once. A graph read past this bound is read again and not kept.</summary>
        internal const int MaximumCachedGraphs = 256;

        /// <summary>The most nodes one graph may hold. A graph over this bound is unreadable, so every node of it is absent.</summary>
        internal const int MaximumNodesPerGraph = 4096;

        private readonly Func<string, object> loadAsset;
        private readonly Dictionary<string, Dictionary<uint, SceneWriteGraphNode>> cache =
            new Dictionary<string, Dictionary<uint, SceneWriteGraphNode>>(StringComparer.Ordinal);
        private readonly object sync = new object();

        /// <param name="loadAsset">Loads a graph asset by its name without running it. Returns null when there is none.</param>
        public SceneWriteNodeIndex(Func<string, object> loadAsset)
        {
            if (loadAsset == null)
                throw new ArgumentNullException("loadAsset");
            this.loadAsset = loadAsset;
        }

        /// <summary>The number of graphs kept now. A graph that could not be read is not kept, so it is read again.</summary>
        internal int CachedGraphCount
        {
            get
            {
                lock (sync)
                {
                    return cache.Count;
                }
            }
        }

        /// <summary>
        /// Reads the node at this index of the named graph: its kind (its class name) and its literal arguments, sorted by name.
        /// False when the graph cannot be loaded or read, or when it has no node at that index, or when that node cannot be read.
        /// </summary>
        public bool TryReadNode(string graph, uint nodeIndex, out string kind, out SceneWriteLiteral[] literals)
        {
            kind = null;
            literals = null;
            if (string.IsNullOrEmpty(graph))
                return false;
            Dictionary<uint, SceneWriteGraphNode> nodes = NodesOf(graph);
            SceneWriteGraphNode node;
            if (nodes == null || !nodes.TryGetValue(nodeIndex, out node))
                return false;
            kind = node.Kind;
            literals = (SceneWriteLiteral[])node.Literals.Clone();
            return true;
        }

        /// <summary>
        /// Reads the craft list of the Flow_LockCraftList node at this index of the named graph: the node's own craft_ids field, in the
        /// node's order (<see cref="SceneWriteCraftLists"/>). False when the graph or the node is absent, the node is another kind, or its
        /// list is empty or cannot be read. The list is never a literal of <see cref="TryReadNode"/>: it does not fit the wire's literal
        /// bound, so the host reads it from its own copy of the graph and a request never carries it.
        /// </summary>
        public bool TryReadCraftList(string graph, uint nodeIndex, out string[] craftIds)
        {
            craftIds = null;
            if (string.IsNullOrEmpty(graph))
                return false;
            Dictionary<uint, SceneWriteGraphNode> nodes = NodesOf(graph);
            SceneWriteGraphNode node;
            if (nodes == null || !nodes.TryGetValue(nodeIndex, out node) || node.CraftIds == null ||
                !string.Equals(node.Kind, SceneWriteCraftLists.LockCraftListKind, StringComparison.Ordinal))
                return false;
            craftIds = (string[])node.CraftIds.Clone();
            return true;
        }

        /// <summary>Forgets every graph kept so far. Called at session end, so the next session reads its own copies.</summary>
        public void Clear()
        {
            lock (sync)
            {
                cache.Clear();
            }
        }

        private Dictionary<uint, SceneWriteGraphNode> NodesOf(string graph)
        {
            lock (sync)
            {
                Dictionary<uint, SceneWriteGraphNode> kept;
                if (cache.TryGetValue(graph, out kept))
                    return kept;
                Dictionary<uint, SceneWriteGraphNode> read = ReadGraph(graph);
                if (read != null && cache.Count < MaximumCachedGraphs)
                    cache.Add(graph, read);
                return read;
            }
        }

        private Dictionary<uint, SceneWriteGraphNode> ReadGraph(string graph)
        {
            try
            {
                object asset = loadAsset(graph);
                Dictionary<uint, SceneWriteGraphNode> nodes;
                if (asset == null || !SceneWriteGraphReflection.TryReadNodes(asset, out nodes))
                    return null;
                return nodes;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The node list fields the index lists as literals (note d-cov5b2). A list is not a port value, so the index reads it by this
    /// narrow rule, one field of one kind, and never every list of every node: a kind that gains a listed field must send it, so
    /// each rule is added with its applier. A list is carried as one text value, its items joined by a comma. Each item is a
    /// printable name of 1 through 32 bytes with no comma, colon or star, and the joined text fits the literal bound. A list that
    /// does not fit is not encoded, and the node is then unreadable.
    /// </summary>
    internal static class SceneWriteNodeLists
    {
        /// <summary>Flow_RefugeeParams: its custom_param_list field names the parameters the node sets to 2 (decision d-cov5b2).</summary>
        public const string RefugeeParamsKind = "Flow_RefugeeParams";

        /// <summary>The field of Flow_RefugeeParams the index lists (the node's own custom_param_list).</summary>
        public const string RefugeeParamListField = "custom_param_list";

        /// <summary>The separator between the items of a listed field.</summary>
        public const char Separator = ',';

        /// <summary>Flow_GetIdlePoint: its personal_points field names the NPC's personal idle points (note EF, decision d-cov5h).</summary>
        public const string GetIdlePointKind = "Flow_GetIdlePoint";

        /// <summary>The field of Flow_GetIdlePoint the index lists (the node's own personal_points).</summary>
        public const string GetIdlePointPersonalField = "personal_points";

        /// <summary>True when the field of this kind is a list the index lists by rule: the kind's own field, typed as a list of strings.</summary>
        public static bool IsListField(string kind, string field, Type fieldType)
        {
            if (fieldType != typeof(List<string>))
                return false;
            return (string.Equals(kind, RefugeeParamsKind, StringComparison.Ordinal) &&
                    string.Equals(field, RefugeeParamListField, StringComparison.Ordinal)) ||
                (string.Equals(kind, GetIdlePointKind, StringComparison.Ordinal) &&
                    string.Equals(field, GetIdlePointPersonalField, StringComparison.Ordinal));
        }

        /// <summary>
        /// Encodes a list of names as one literal value: the items joined by <see cref="Separator"/>. An empty list is the empty text. False
        /// when an item is not a name the wire carries, or the joined text is over the literal bound.
        /// </summary>
        public static bool TryEncode(IList items, out string text)
        {
            text = null;
            if (items == null)
                return false;
            var builder = new StringBuilder();
            for (int i = 0; i < items.Count; i++)
            {
                string item = items[i] as string;
                if (!IsItemText(item))
                    return false;
                if (i > 0)
                    builder.Append(Separator);
                builder.Append(item);
            }

            text = builder.ToString();
            return text.Length <= SceneWriteWire.MaximumLiteralValueBytes;
        }

        /// <summary>Decodes a listed value. The empty text is the empty list. False for any item that is not a name.</summary>
        public static bool TryDecode(string text, out string[] items)
        {
            items = null;
            if (text == null || text.Length > SceneWriteWire.MaximumLiteralValueBytes)
                return false;
            if (text.Length == 0)
            {
                items = new string[0];
                return true;
            }

            string[] parts = text.Split(Separator);
            foreach (string part in parts)
            {
                if (!IsItemText(part))
                    return false;
            }

            items = parts;
            return true;
        }

        private static bool IsItemText(string item)
        {
            if (string.IsNullOrEmpty(item) || item.Length > SceneWriteWire.MaximumLiteralNameBytes)
                return false;
            foreach (char c in item)
            {
                if (c <= ' ' || c > '~' || c == Separator || c == ':' || c == '*')
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The host's read of one Flow_LockCraftList node's craft list from its own loaded graph (slice P2C-S12): the shape of
    /// <see cref="SceneWriteNodeIndex.TryReadCraftList"/>. It is a second read beside <see cref="ISceneWriteNodeIndex.TryReadNode"/>, because
    /// the list cannot be a literal of that read (see <see cref="SceneWriteCraftLists"/>). A false answer changes nothing.
    /// </summary>
    internal delegate bool SceneWriteCraftListReader(string graph, uint nodeIndex, out string[] craftIds);

    /// <summary>
    /// The one list the node index reads outside the literal rule (slice P2C-S12): Flow_LockCraftList.craft_ids, which the node passes
    /// to GameSave.LockCraftForever one id at a time (Flow_LockCraftList.cs). It is not a literal, so it does not use
    /// <see cref="SceneWriteNodeLists"/>: that rule carries a list as one literal value of at most 128 bytes, with items of at most 32
    /// bytes and no colon, and the shipped lists do not fit (the camp's deactivation list holds 32 ids of up to 55 bytes, such as
    /// "refugee_builddesk::refugee_camp_garden_fence_place"). The host reads the list from its own graph and the request never carries
    /// it, so a guest cannot name a craft the host's node does not hold. An id is kept as the node holds it: the game's native node
    /// does not check that an id is a craft, and some shipped ids are not (the camp's list holds removal ids that no craft has), so
    /// the rule checks only the shape of the text and the size of the list, and never the game's craft data.
    /// </summary>
    internal static class SceneWriteCraftLists
    {
        /// <summary>The node kind whose list is read.</summary>
        public const string LockCraftListKind = "Flow_LockCraftList";

        /// <summary>The node's list field.</summary>
        public const string CraftIdsField = "craft_ids";

        /// <summary>The most ids one node may hold. The shipped nodes hold 32 and 1; a longer list is unreadable.</summary>
        public const int MaximumIds = 64;

        /// <summary>The longest id kept. The shipped ids hold at most 55 bytes.</summary>
        public const int MaximumIdBytes = 96;

        /// <summary>True when the text is one craft id: 1 to <see cref="MaximumIdBytes"/> printable ASCII bytes, with no space.</summary>
        public static bool IsCraftIdText(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaximumIdBytes)
                return false;
            foreach (char c in id)
            {
                if (c <= ' ' || c > '~')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// True when the list holds 1 to <see cref="MaximumIds"/> ids and every id is well formed. Duplicates are kept: the node adds each
        /// id it holds.
        /// </summary>
        public static bool IsCraftIdList(IList<string> ids)
        {
            if (ids == null || ids.Count == 0 || ids.Count > MaximumIds)
                return false;
            foreach (string id in ids)
            {
                if (!IsCraftIdText(id))
                    return false;
            }

            return true;
        }
    }

    /// <summary>One node of a graph as the index keeps it: its kind, its listed literals sorted by name, and a craft list for a Flow_LockCraftList.</summary>
    internal sealed class SceneWriteGraphNode
    {
        public SceneWriteGraphNode(string kind, SceneWriteLiteral[] literals)
            : this(kind, literals, null)
        {
        }

        public SceneWriteGraphNode(string kind, SceneWriteLiteral[] literals, string[] craftIds)
        {
            Kind = kind;
            Literals = literals;
            CraftIds = craftIds;
        }

        public string Kind { get; }
        public SceneWriteLiteral[] Literals { get; }

        /// <summary>The craft list of a Flow_LockCraftList node (<see cref="SceneWriteCraftLists"/>), and null for every other node.</summary>
        public string[] CraftIds { get; }
    }

    /// <summary>
    /// The reflection walk over a loaded flow graph asset. It reads members only and runs no graph logic.
    /// The member names are the decompiled ones: Graph.allNodes (Graph.cs:146), Node.ID (Node.cs:64), Node.inConnections
    /// (Node.cs:76), FlowNode._inputPortValues (FlowNode.cs:37), BinderConnection.targetPortID (BinderConnection.cs:65). A
    /// member that is missing, or a value of an unexpected type, makes the whole graph unreadable (fail closed).
    /// </summary>
    internal static class SceneWriteGraphReflection
    {
        private const BindingFlags DeclaredMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        /// <summary>
        /// Reads the asset's nodes into a map by node ID. False when the graph cannot be read: too many nodes, a node with no
        /// valid ID or a repeated ID, or a member that cannot be read. A node whose kind or literals the wire cannot carry is
        /// left out of the map, so it is absent (the rest of the graph is still read).
        /// </summary>
        internal static bool TryReadNodes(object asset, out Dictionary<uint, SceneWriteGraphNode> nodes)
        {
            nodes = null;
            try
            {
                var all = ReadMember(asset, "allNodes") as IList;
                if (all == null || all.Count > SceneWriteNodeIndex.MaximumNodesPerGraph)
                    return false;
                var map = new Dictionary<uint, SceneWriteGraphNode>();
                var ids = new HashSet<uint>();
                foreach (object node in all)
                {
                    if (node == null)
                        return false;
                    int index = (int)ReadMember(node, "ID");
                    if (index < 1 || !ids.Add((uint)index))
                        return false;
                    string kind = node.GetType().Name;
                    SceneWriteLiteral[] literals;
                    if (kind.Length == 0 || kind.Length > SceneWriteWire.MaximumTextBytes || !TryReadLiterals(node, kind, out literals))
                        continue;
                    // A Flow_LockCraftList whose list cannot be read is left out, so a write to it is refused on the host and never sent by a guest.
                    string[] craftIds = null;
                    if (string.Equals(kind, SceneWriteCraftLists.LockCraftListKind, StringComparison.Ordinal) &&
                        !TryReadCraftIds(node, out craftIds))
                        continue;
                    map.Add((uint)index, new SceneWriteGraphNode(kind, literals, craftIds));
                }

                nodes = map;
                return true;
            }
            catch (Exception)
            {
                nodes = null;
                return false;
            }
        }

        /// <summary>
        /// Reads the craft_ids field of a Flow_LockCraftList node: the node's own List of strings, in order. False when the field is
        /// missing, is not a list of strings, or the list is not a craft list (<see cref="SceneWriteCraftLists.IsCraftIdList"/>).
        /// </summary>
        internal static bool TryReadCraftIds(object node, out string[] craftIds)
        {
            craftIds = null;
            for (Type type = node.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(SceneWriteCraftLists.CraftIdsField, DeclaredMembers);
                if (field == null)
                    continue;
                var list = field.GetValue(node) as List<string>;
                if (field.FieldType != typeof(List<string>) || !SceneWriteCraftLists.IsCraftIdList(list))
                    return false;
                craftIds = list.ToArray();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Formats a literal value the way the wire compares it: strings as they are, booleans as true or false, enums by name, and
        /// numbers in the invariant culture. Any other value is not a literal here (null, a vector, an object reference): it is not
        /// listed, and so it is not compared.
        /// </summary>
        internal static bool TryFormatLiteral(object value, out string text)
        {
            text = null;
            if (value == null)
                return false;
            if (value is string)
            {
                text = (string)value;
                return true;
            }

            if (value is bool)
            {
                text = (bool)value ? "true" : "false";
                return true;
            }

            if (value is Enum)
            {
                text = value.ToString();
                return true;
            }

            if (value is float)
            {
                text = ((float)value).ToString("R", CultureInfo.InvariantCulture);
                return true;
            }

            if (value is double)
            {
                text = ((double)value).ToString("R", CultureInfo.InvariantCulture);
                return true;
            }

            if (value is decimal)
            {
                text = ((decimal)value).ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (value is sbyte || value is byte || value is short || value is ushort || value is int || value is uint ||
                value is long || value is ulong)
            {
                text = ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture);
                return true;
            }

            return false;
        }

        private static bool TryReadLiterals(object node, string kind, out SceneWriteLiteral[] literals)
        {
            literals = null;
            var computed = new HashSet<string>(StringComparer.Ordinal);
            foreach (string port in ConnectedPorts(node))
                computed.Add(port);

            var found = new List<SceneWriteLiteral>();
            var portValues = ReadMember(node, "_inputPortValues") as IDictionary;
            if (portValues != null)
            {
                foreach (DictionaryEntry pair in portValues)
                {
                    string port = pair.Key as string;
                    if (port == null)
                        return false;
                    string text;
                    if (computed.Contains(port) || !TryFormatLiteral(pair.Value, out text))
                        continue;
                    found.Add(new SceneWriteLiteral(port, text));
                }
            }

            for (Type type = node.GetType(); type != null; type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(DeclaredMembers))
                {
                    if (!field.FieldType.Name.StartsWith("BBParameter", StringComparison.Ordinal))
                        continue;
                    object parameter = field.GetValue(node);
                    if (parameter == null || ReadMember(parameter, "name") != null)
                        continue;
                    string text;
                    if (TryFormatLiteral(ReadMember(parameter, "value"), out text))
                        found.Add(new SceneWriteLiteral(field.Name, text));
                }
            }

            // A list field the node index lists by rule (SceneWriteNodeLists). A list the wire cannot carry makes the node unreadable.
            for (Type type = node.GetType(); type != null; type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(DeclaredMembers))
                {
                    if (!SceneWriteNodeLists.IsListField(kind, field.Name, field.FieldType))
                        continue;
                    string text;
                    if (!SceneWriteNodeLists.TryEncode(field.GetValue(node) as IList, out text))
                        return false;
                    found.Add(new SceneWriteLiteral(field.Name, text));
                }
            }

            found.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
            literals = found.ToArray();
            return SceneWriteWire.LiteralsAreCanonical(literals);
        }

        /// <summary>The input ports fed by a connection. Each binder connection names the port it feeds.</summary>
        private static List<string> ConnectedPorts(object node)
        {
            var ports = new List<string>();
            var connections = (IEnumerable)ReadMember(node, "inConnections");
            foreach (object connection in connections)
            {
                object port;
                if (connection == null || !TryReadMember(connection, "targetPortID", out port))
                    continue;
                string name = port as string;
                if (name == null)
                    throw new InvalidOperationException("A port connection names no port.");
                ports.Add(name);
            }

            return ports;
        }

        /// <summary>Reads a property or a field by name, walking up the type chain. Throws when the member is absent.</summary>
        private static object ReadMember(object target, string name)
        {
            object value;
            if (!TryReadMember(target, name, out value))
                throw new MissingMemberException(target.GetType().FullName, name);
            return value;
        }

        private static bool TryReadMember(object target, string name, out object value)
        {
            value = null;
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                PropertyInfo property = type.GetProperty(name, DeclaredMembers);
                if (property != null && property.CanRead && property.GetIndexParameters().Length == 0)
                {
                    value = property.GetValue(target, null);
                    return true;
                }

                FieldInfo field = type.GetField(name, DeclaredMembers);
                if (field != null)
                {
                    value = field.GetValue(target);
                    return true;
                }
            }

            return false;
        }
    }
}
