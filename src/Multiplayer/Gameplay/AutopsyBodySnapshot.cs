using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Passive, bounded comparison of corpse contents across an authenticated
    // inventory refresh. Only decay/durability may differ: the native body
    // (is_update_children_durability) decays its parts every frame too, so a
    // part's durability drifts while the confirmation dialog is open. A part
    // that rots into another item (dur_0_change) still changes its id.
    // No Item constructors, serializers, definition getters or GameRes.Set calls.
    internal sealed class AutopsyBodySnapshot
    {
        private const int MaxItems = 128, MaxDepth = 4, MaxValues = 256, MaxBytes = 131072;
        private static readonly BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo Parameters = typeof(Item).GetField("_params", Fields);
        private static readonly FieldInfo Types = typeof(GameRes).GetField("_res_type", Fields);
        private static readonly FieldInfo Values = typeof(GameRes).GetField("_res_v", Fields);
        private static readonly string[] ItemFields = { "id", "value", "linked_id", "is_unique", "equipped_as", "drop_zone_id", "worker_unique_id", "sub_name" };
        private static readonly string[] Expressions = { "min_value", "max_value", "self_chance", "common_chance" };
        private readonly byte[] bytes;
        private readonly List<KeyValuePair<long, string>> fields;

        private AutopsyBodySnapshot(byte[] value, List<KeyValuePair<long, string>> fieldPaths) { bytes = value; fields = fieldPaths; }

        internal static bool TryCapture(Item body, out AutopsyBodySnapshot snapshot)
        {
            snapshot = null;
            try
            {
                if (body == null || body.id != "body" || body.value != 1) return false;
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true)))
                {
                    var seen = new HashSet<Item>();
                    var paths = new List<KeyValuePair<long, string>>();
                    if (!WriteItem(writer, body, 1, seen, paths, "body") || stream.Length > MaxBytes) return false;
                    snapshot = new AutopsyBodySnapshot(stream.ToArray(), paths);
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        internal bool Matches(Item body) => Matches(body, out _);

        internal bool Matches(Item body, out string difference)
        {
            difference = "invalid corpse shape or comparison bounds";
            if (!TryCapture(body, out var other)) return false;
            int length = Math.Min(bytes.Length, other.bytes.Length), index = 0;
            while (index < length && bytes[index] == other.bytes[index]) index++;
            if (index != length || bytes.Length != other.bytes.Length)
            {
                difference = "body";
                foreach (var field in fields) { if (field.Key > index) break; difference = field.Value; }
                return false;
            }
            difference = string.Empty;
            return true;
        }

        private static bool WriteItem(BinaryWriter writer, Item item, int depth, HashSet<Item> seen,
            List<KeyValuePair<long, string>> paths, string path)
        {
            if (item == null || depth > MaxDepth || seen.Count >= MaxItems || !seen.Add(item)) return false;
            foreach (string name in ItemFields)
            {
                paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + "." + name));
                var field = typeof(Item).GetField(name, Fields);
                if (field == null || !WriteValue(writer, field.GetValue(item))) return false;
            }
            var chance = typeof(Item).GetField("chance_group", Fields);
            paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + ".chance_group"));
            if (chance == null || !WriteValue(writer, chance.GetValue(item))) return false;
            foreach (string name in Expressions)
            {
                paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + "." + name));
                var field = typeof(Item).GetField(name, Fields);
                if (field == null) return false;
                object expression = field.GetValue(item);
                if (!WriteExpression(writer, expression)) return false;
            }
            var qualitiesField = typeof(Item).GetField("multiquality_items", Fields);
            paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + ".multiquality_items"));
            if (qualitiesField == null || !WriteStrings(writer, qualitiesField.GetValue(item) as List<string>)) return false;
            var parameters = Parameters?.GetValue(item);
            if (parameters == null || Types == null || Values == null) return false;
            var names = Types.GetValue(parameters) as List<string>;
            var values = Values.GetValue(parameters) as List<float>;
            if (names == null || values == null || names.Count != values.Count || names.Count > MaxValues) return false;
            // GameRes is keyed state: native Clone writes its atoms in reverse
            // order. Compare exact keys/values, not that serialization order.
            var atoms = new SortedDictionary<string, float>(StringComparer.Ordinal);
            for (int i = 0; i < names.Count; i++)
            {
                if (string.IsNullOrEmpty(names[i]) || atoms.ContainsKey(names[i])) return false;
                atoms.Add(names[i], values[i]);
            }
            writer.Write(atoms.Count);
            foreach (var atom in atoms)
            {
                paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + "._params[" + atom.Key.Substring(0, Math.Min(atom.Key.Length, 64)) + "]"));
                if (!WriteValue(writer, atom.Key) || !WriteValue(writer, atom.Value)) return false;
            }
            foreach (string name in new[] { "_hp", "_progress", "_money", "_durability" })
            {
                var field = typeof(GameRes).GetField(name, Fields);
                paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + "._params." + name));
                if (field == null || !(field.GetValue(parameters) is float value) || float.IsNaN(value) || float.IsInfinity(value)) return false;
                if (name != "_durability") writer.Write(value);
                else if (value < 0f || value > 1f) return false;
            }
            return WriteChildren(writer, item.inventory, depth, seen, paths, path + ".inventory") &&
                WriteChildren(writer, item.secondary_inventory, depth, seen, paths, path + ".secondary_inventory") && writer.BaseStream.Length <= MaxBytes;
        }

        private static bool WriteExpression(BinaryWriter writer, object expression)
        {
            // Item's constructor leaves min/max null, whereas Unity's native
            // inline serialization materializes an empty SmartExpression. Only
            // that exact empty state is equivalent; nonempty text/cache values
            // still participate in the identity proof and are never evaluated.
            if (expression == null) { writer.Write(false); return true; }
            var textField = expression.GetType().GetField("_expression", Fields);
            var flagField = expression.GetType().GetField("_simplified", Fields);
            var numberField = expression.GetType().GetField("_simpified_float", Fields);
            if (textField == null || flagField == null || numberField == null ||
                !(flagField.GetValue(expression) is bool simplified) ||
                !(numberField.GetValue(expression) is float number)) return false;
            object rawText = textField.GetValue(expression);
            if (rawText != null && !(rawText is string)) return false;
            string text = rawText as string;
            bool empty = string.IsNullOrEmpty(text) && !simplified && number == 0f;
            writer.Write(!empty);
            return empty || (WriteValue(writer, text) && WriteValue(writer, simplified) && WriteValue(writer, number));
        }

        private static bool WriteChildren(BinaryWriter writer, List<Item> items, int depth, HashSet<Item> seen,
            List<KeyValuePair<long, string>> paths, string path)
        {
            if (items == null || items.Count > MaxItems) return false;
            paths.Add(new KeyValuePair<long, string>(writer.BaseStream.Position, path + ".count"));
            writer.Write(items.Count);
            for (int i = 0; i < items.Count; i++) if (!WriteItem(writer, items[i], depth + 1, seen, paths, path + "[" + i + "]")) return false;
            return true;
        }

        private static bool WriteStrings(BinaryWriter writer, List<string> values)
        {
            if (values == null || values.Count > MaxValues) return false;
            writer.Write(values.Count);
            foreach (string value in values) if (!WriteValue(writer, value)) return false;
            return true;
        }

        private static bool WriteValue(BinaryWriter writer, object value)
        {
            if (value == null) { writer.Write((byte)0); return true; }
            if (value is string text)
            {
                if (text.Length > 2048) return false;
                writer.Write((byte)1); writer.Write(text);
            }
            else if (value is int integer) { writer.Write((byte)2); writer.Write(integer); }
            else if (value is long number) { writer.Write((byte)3); writer.Write(number); }
            else if (value is bool flag) { writer.Write((byte)4); writer.Write(flag); }
            else if (value is float scalar && !float.IsNaN(scalar) && !float.IsInfinity(scalar)) { writer.Write((byte)5); writer.Write(scalar); }
            else if (value is Enum enumeration) { writer.Write((byte)6); writer.Write(Convert.ToInt32(enumeration)); }
            else return false;
            return writer.BaseStream.Length <= MaxBytes;
        }
    }
}
