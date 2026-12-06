using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    internal static partial class NativeSerializableWgoBoundary
    {
        /// <summary>
        /// Native GameRes reads and writes only the first entry of a list key,
        /// and never reads a list entry named hp, progress, money or durability
        /// (those live in their own fields). An empty key names nothing the game
        /// asks for. This drops exactly those unread entries from every
        /// parameter pair in the document, keeping the order of the rest.
        /// Leaves the outputs unchanged when nothing was dropped.
        /// </summary>
        static partial void CleanUnreadParameterKeys(string json, ref string cleanedJson,
            ref string dropped)
        {
            if (string.IsNullOrEmpty(json)) return;
            JObject root;
            using (var text = new System.IO.StringReader(json))
            using (var reader = new JsonTextReader(text)
            {
                MaxDepth = 64,
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Double
            })
                root = JObject.Load(reader);

            int repeated = 0, empty = 0, reservedCount = 0;
            var reserved = new List<string>(4);
            var pending = new Stack<JToken>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                JToken token = pending.Pop();
                if (token is JObject node)
                {
                    if (node["_res_type"] is JArray keys && node["_res_v"] is JArray values &&
                        keys.Count == values.Count)
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        for (int index = 0; index < keys.Count;)
                        {
                            string key = keys[index].Type == JTokenType.String ? (string)keys[index] : null;
                            bool unread;
                            if (string.IsNullOrEmpty(key)) { unread = true; empty++; }
                            else if (key == "hp" || key == "progress" || key == "money" || key == "durability")
                            {
                                unread = true;
                                reservedCount++;
                                if (!reserved.Contains(key)) reserved.Add(key);
                            }
                            else if (!seen.Add(key)) { unread = true; repeated++; }
                            else unread = false;
                            if (!unread) { index++; continue; }
                            keys.RemoveAt(index);
                            values.RemoveAt(index);
                        }
                    }
                    foreach (JProperty property in node.Properties())
                        pending.Push(property.Value);
                }
                else if (token is JArray array)
                {
                    foreach (JToken child in array) pending.Push(child);
                }
            }
            if (repeated == 0 && empty == 0 && reservedCount == 0) return;
            var parts = new List<string>();
            if (repeated > 0) parts.Add(repeated + " repeated");
            if (empty > 0) parts.Add(empty + " empty");
            if (reservedCount > 0)
                parts.Add(reservedCount + " reserved (" + string.Join("/", reserved.ToArray()) + ")");
            cleanedJson = root.ToString(Formatting.None);
            dropped = string.Join(", ", parts.ToArray());
        }
    }
}
