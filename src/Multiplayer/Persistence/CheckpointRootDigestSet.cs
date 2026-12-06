using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Reads the canonical root-member digest set of one exact native frame. The game-bound
    /// binding is the bounded reader behind the native binary profile; a test supplies a fixed set.
    /// </summary>
    internal delegate bool CheckpointRootDigestReader(byte[] nativeData,
        out CheckpointRootDigestSet set, out string refusal);

    /// <summary>
    /// The canonical (name, digest) set of the native root members of one admitted
    /// native frame (WP-11 S2). The manifest of a root-digest encoding carries it, and
    /// the receiver recomputes it from the same bytes at install (WP-11 S3).
    /// <para>
    /// Members are sorted by name, ordinal and unique. Names are ASCII identifiers of
    /// one to <see cref="MaximumNameBytes"/> bytes, drawn from letters, digits and
    /// underscore: the profile's root field names are of this form, and the longest
    /// name in the ownership table is 26 bytes. A digest is 32 bytes and not all zero,
    /// as a content address is. The set proves byte identity of each named member of
    /// the exact admitted bytes and nothing else: no owner, session or load lifetime,
    /// no decoded value, and no authority.
    /// </para>
    /// </summary>
    public sealed class CheckpointRootDigestSet
    {
        /// <summary>The most members one set holds. Equal to the reader's own bound.</summary>
        public const int MaximumMembers = 64;
        public const int MaximumNameBytes = 32;
        public const int DigestBytes = 32;

        private readonly string[] names;
        private readonly byte[][] digests;

        private CheckpointRootDigestSet(string[] ownedNames, byte[][] ownedDigests)
        {
            names = ownedNames;
            digests = ownedDigests;
        }

        public int Count => names.Length;

        public string GetName(int index) => names[index];

        public byte[] GetDigest(int index) => (byte[])digests[index].Clone();

        /// <summary>True when a name is a legal root member name for this set.</summary>
        public static bool IsValidName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaximumNameBytes) return false;
            foreach (char c in name)
            {
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                bool digit = c >= '0' && c <= '9';
                if (!letter && !digit && c != '_') return false;
            }
            return true;
        }

        /// <summary>
        /// Builds the canonical set from members in any order. Refuses a null list, an
        /// empty or oversized list, an illegal name, a repeated name, or a digest that is
        /// not 32 bytes or is all zero. The result is sorted by name.
        /// </summary>
        public static bool TryCreate(IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out CheckpointRootDigestSet set, out string refusal)
        {
            set = null;
            if (members == null) return Refuse("the root member digests are missing", out refusal);
            if (members.Count < 1 || members.Count > MaximumMembers)
                return Refuse("the root member count is outside 1 to 64", out refusal);
            var ordered = new KeyValuePair<string, byte[]>[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                KeyValuePair<string, byte[]> member = members[i];
                if (!IsValidName(member.Key))
                    return Refuse("a root member name is not a legal name", out refusal);
                if (!IsDigest(member.Value))
                    return Refuse("a root member digest is not 32 non-zero bytes", out refusal);
                ordered[i] = new KeyValuePair<string, byte[]>(member.Key,
                    (byte[])member.Value.Clone());
            }
            Array.Sort(ordered, (left, right) => string.CompareOrdinal(left.Key, right.Key));
            var ownedNames = new string[ordered.Length];
            var ownedDigests = new byte[ordered.Length][];
            for (int i = 0; i < ordered.Length; i++)
            {
                if (i > 0 && ordered[i - 1].Key == ordered[i].Key)
                    return Refuse("a root member name appears twice", out refusal);
                ownedNames[i] = ordered[i].Key;
                ownedDigests[i] = ordered[i].Value;
            }
            set = new CheckpointRootDigestSet(ownedNames, ownedDigests);
            refusal = null;
            return true;
        }

        /// <summary>
        /// Builds the set from members that are already in canonical order (the
        /// decoder's form). A member out of ascending name order, or repeated, refuses.
        /// </summary>
        internal static bool TryCreateCanonical(IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out CheckpointRootDigestSet set, out string refusal)
        {
            set = null;
            if (!TryCreate(members, out CheckpointRootDigestSet candidate, out refusal))
                return false;
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].Key != candidate.names[i])
                    return Refuse("the root member digests are not in canonical order", out refusal);
            }
            set = candidate;
            return true;
        }

        /// <summary>
        /// The receiver check (WP-11 S3). Canonicalises the members recomputed from the
        /// exact bytes, in file order, and requires them to equal the stored set exactly:
        /// the same count, and at each canonical position the same name and the same
        /// digest. Because both sides are name-sorted, a member whose position or name
        /// differs is reported as a name difference; the file order itself is not stored
        /// and is not compared.
        /// </summary>
        public static bool TryMatchRecomputed(CheckpointRootDigestSet stored,
            IReadOnlyList<KeyValuePair<string, byte[]>> recomputed, out string refusal)
        {
            refusal = null;
            if (stored == null) return Refuse("no stored root member digests to compare", out refusal);
            if (!TryCreate(recomputed, out CheckpointRootDigestSet fresh, out string freshRefusal))
                return Refuse("the recomputed root members are refused: " + freshRefusal, out refusal);
            if (fresh.Count != stored.Count)
                return Refuse("the root member count differs from the stored set", out refusal);
            for (int i = 0; i < stored.Count; i++)
            {
                if (fresh.names[i] != stored.names[i])
                    return Refuse("a root member name or its position differs from the stored set", out refusal);
                if (!SameBytes(fresh.digests[i], stored.digests[i]))
                    return Refuse("a root member digest differs from the stored set (" +
                        stored.names[i] + ")", out refusal);
            }
            return true;
        }

        private static bool IsDigest(byte[] value)
        {
            if (value == null || value.Length != DigestBytes) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] != 0) return true;
            return false;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }
    }
}
