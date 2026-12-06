using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for floor chests (decision 108, note EQ, slice d-floor4 part a): the static key every machine
    // derives for a chest drawn on a floor, a registry of those keys, and the routing rule that never resolves a
    // floor key by unique id or by the nearest-position fallback. No Unity, Steam or game types live here. The
    // draw hook that records chests is in DungeonFloorChestRegistrar.cs. Nothing here moves items.
    //
    // The key is built from data every machine draws identically: the floor's level, its seed and random-call
    // position, the chest's object id and its quantized spawn position. The object digest is not part of the key:
    // it covers mob alive flags, so it changes when a mob dies and would give two machines different keys for the
    // same chest.
    internal static class DungeonFloorChestKey
    {
        internal const string Prefix = "fc1";
        // Same range as DungeonFloorReference.MinLevel and MaxLevel (DungeonEntryHandshake.cs). A pin test
        // compares the two, so this file does not need that type to compile.
        internal const int MinLevel = 1;
        internal const int MaxLevel = 15;
        internal const int MaxObjIdBytes = 128;
        internal const int MaxKeyBytes = 256;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool TryBuild(int level, int seed, int randomCalls, string objId, int x, int y, out string key)
        {
            key = null;
            if (level < MinLevel || level > MaxLevel || seed < -1 || randomCalls < 0) return false;
            if (!IsPlainText(objId, MaxObjIdBytes)) return false;
            string candidate = string.Concat(
                Prefix, "|",
                level.ToString(CultureInfo.InvariantCulture), "|",
                seed.ToString(CultureInfo.InvariantCulture), "|",
                randomCalls.ToString(CultureInfo.InvariantCulture), "|",
                x.ToString(CultureInfo.InvariantCulture), ",",
                y.ToString(CultureInfo.InvariantCulture), "|",
                objId);
            if (!IsWellFormed(candidate)) return false;
            key = candidate;
            return true;
        }

        // A key is well formed when it has the prefix, four fixed numeric fields in canonical form, a non-empty
        // object id of plain text, and fits the frame bound. The object id is the last field, so it may contain '|'.
        internal static bool IsWellFormed(string key)
        {
            if (string.IsNullOrEmpty(key) || !IsPlainText(key, MaxKeyBytes)) return false;
            string[] parts = key.Split(new[] { '|' }, 6);
            if (parts.Length != 6 || parts[0] != Prefix) return false;
            if (!TryParseCanonical(parts[1], out int level) || level < MinLevel || level > MaxLevel) return false;
            if (!TryParseCanonical(parts[2], out int seed) || seed < -1) return false;
            if (!TryParseCanonical(parts[3], out int randomCalls) || randomCalls < 0) return false;
            string[] position = parts[4].Split(',');
            if (position.Length != 2 ||
                !TryParseCanonical(position[0], out _) ||
                !TryParseCanonical(position[1], out _)) return false;
            return parts[5].Length > 0;
        }

        // The floor level of a well-formed key. False for any other key.
        internal static bool TryParseLevel(string key, out int level)
        {
            level = 0;
            if (!IsWellFormed(key)) return false;
            level = int.Parse(key.Split('|')[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            return true;
        }

        private static bool TryParseCanonical(string text, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text)) return false;
            if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
                return false;
            return value.ToString(CultureInfo.InvariantCulture) == text;
        }

        private static bool IsPlainText(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
                if (char.IsControl(text[i])) return false;
            try
            {
                return StrictUtf8.GetByteCount(text) <= maxBytes;
            }
            catch (EncoderFallbackException)
            {
                return false;
            }
        }
    }

    // Chests recorded by key. A key recorded twice is ambiguous and never resolves: two chests at one key would
    // let a move reach the wrong one. The owner is the drawn floor root, so a floor's entries leave with it.
    internal sealed class DungeonFloorChestRegistry<T> where T : class
    {
        private sealed class Entry
        {
            internal T Chest;
            internal object Owner;
            internal bool Ambiguous;
        }

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        internal int Count => entries.Count;

        internal bool TryRecord(string key, T chest, object owner)
        {
            if (!DungeonFloorChestKey.IsWellFormed(key) || chest == null || owner == null) return false;
            if (entries.TryGetValue(key, out Entry existing))
            {
                existing.Ambiguous = true;
                existing.Chest = null;
                return false;
            }
            entries[key] = new Entry { Chest = chest, Owner = owner };
            return true;
        }

        internal bool TryGet(string key, out T chest)
        {
            chest = null;
            if (!DungeonFloorChestKey.IsWellFormed(key) || !entries.TryGetValue(key, out Entry entry) ||
                entry.Ambiguous || entry.Chest == null) return false;
            chest = entry.Chest;
            return true;
        }

        internal bool IsAmbiguous(string key) =>
            entries.TryGetValue(key ?? string.Empty, out Entry entry) && entry.Ambiguous;

        internal void RemoveOwner(object owner)
        {
            if (owner == null) return;
            var doomed = new List<string>();
            foreach (KeyValuePair<string, Entry> pair in entries)
                if (ReferenceEquals(pair.Value.Owner, owner)) doomed.Add(pair.Key);
            for (int i = 0; i < doomed.Count; i++) entries.Remove(doomed[i]);
        }

        internal void Clear() => entries.Clear();
    }

    // The routing rule for a floor chest move on the host. A floor key resolves only through the registry. The
    // rule has no unique id and no position, so no fallback can be reached from it. Returns the refusal reason,
    // or null when the chest is known on this machine.
    internal static class DungeonFloorChestRouting
    {
        internal const string InvalidKeyReason = "invalid floor chest key";
        internal const string UnknownChestReason = "floor chest is not known on this machine";
        internal const string AmbiguousChestReason = "floor chest key is ambiguous on this machine";

        internal static string ResolveReason<T>(string floorKey, DungeonFloorChestRegistry<T> registry, out T chest)
            where T : class
        {
            chest = null;
            if (!DungeonFloorChestKey.IsWellFormed(floorKey)) return InvalidKeyReason;
            if (registry == null) return UnknownChestReason;
            if (registry.TryGet(floorKey, out chest)) return null;
            return registry.IsAmbiguous(floorKey) ? AmbiguousChestReason : UnknownChestReason;
        }
    }
}
