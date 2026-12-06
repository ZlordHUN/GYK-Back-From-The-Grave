using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The kinds of shared-state mutation that contend for a resource on the
    /// host. The family is part of a resource's identity, so a chest and a
    /// dropped item whose native IDs happen to be equal can never be mistaken
    /// for one resource. Zero is not a family: a key built from a zero-filled
    /// value is refused instead of naming something.
    /// </summary>
    public enum HostCommandFamily : byte
    {
        None = 0,
        Dialogue = 1,
        Quest = 2,
        Chest = 3,
        Pickup = 4,
        Build = 5,
        Craft = 6,
        Trade = 7,
        Workstation = 8,
        Interaction = 9,
        Technology = 10,

        /// <summary>A player's ordinary death: the penalty receipt the host records (owner decision 82).</summary>
        Death = 11
    }

    /// <summary>
    /// How concurrent commands on one resource exclude each other.
    /// OptimisticRevision admits a command only against the exact revision
    /// the sender saw, so the first commit makes every other command stamped
    /// with that revision lose. ExclusiveHold gives the resource to one
    /// player until that player's hold is released. Zero is the refused
    /// value.
    /// </summary>
    public enum HostCommandResourceMode : byte
    {
        None = 0,
        OptimisticRevision = 1,
        ExclusiveHold = 2
    }

    /// <summary>
    /// The identity of one contended resource: a family and a digest of the
    /// canonical tuple the authority derived for it. The host builds the key
    /// from its own reading of a command, never from an identifier a peer
    /// supplied as such, and the digest keeps every key the same small size
    /// whatever the tuple was, so a table of keys has a fixed cost per entry.
    /// The default value is not a key and is refused everywhere.
    /// </summary>
    public struct HostCommandResourceKey :
        IEquatable<HostCommandResourceKey>,
        IComparable<HostCommandResourceKey>
    {
        public const int DigestBytes = 32;

        /// <summary>
        /// Upper bound of the canonical tuple. A tuple is a handful of
        /// identifiers; anything larger is a caller mistake and is refused
        /// before it is hashed.
        /// </summary>
        public const int MaximumTupleBytes = 1024;

        /// <summary>Family byte followed by the digest.</summary>
        public const int CanonicalBytes = 1 + DigestBytes;

        private static readonly byte[] KeyDomain =
            Encoding.ASCII.GetBytes("gkcoop.host-command.resource.v1\0");

        private readonly HostCommandFamily family;
        private readonly byte[] digest;

        private HostCommandResourceKey(
            HostCommandFamily family,
            byte[] digest)
        {
            this.family = family;
            this.digest = digest;
        }

        public HostCommandFamily Family => family;

        /// <summary>False for the default value, which names no resource.</summary>
        public bool IsValid => digest != null;

        public byte[] GetDigest()
        {
            return digest == null ? null : (byte[])digest.Clone();
        }

        /// <summary>
        /// Build the key for one resource. The tuple must be the canonical
        /// encoding the authority uses for that family; an empty tuple is
        /// refused so a forgotten identifier cannot silently name one shared
        /// resource for the whole family.
        /// </summary>
        public static bool TryCreate(
            HostCommandFamily family,
            byte[] canonicalTuple,
            out HostCommandResourceKey key)
        {
            key = default(HostCommandResourceKey);
            if (!HostCommandResources.IsDefined(family) ||
                canonicalTuple == null ||
                canonicalTuple.Length == 0 ||
                canonicalTuple.Length > MaximumTupleBytes)
            {
                return false;
            }

            var material = new byte[1 + canonicalTuple.Length];
            material[0] = (byte)family;
            Buffer.BlockCopy(
                canonicalTuple,
                0,
                material,
                1,
                canonicalTuple.Length);
            key = new HostCommandResourceKey(
                family,
                HostCommandResources.Digest(KeyDomain, material));
            return true;
        }

        public bool Equals(HostCommandResourceKey other)
        {
            if (digest == null || other.digest == null)
                return digest == null && other.digest == null;
            if (family != other.family)
                return false;
            for (int i = 0; i < DigestBytes; i++)
            {
                if (digest[i] != other.digest[i])
                    return false;
            }
            return true;
        }

        public override bool Equals(object obj)
        {
            return obj is HostCommandResourceKey &&
                   Equals((HostCommandResourceKey)obj);
        }

        public override int GetHashCode()
        {
            if (digest == null)
                return 0;
            unchecked
            {
                int hash = digest[0] |
                           (digest[1] << 8) |
                           (digest[2] << 16) |
                           (digest[3] << 24);
                return (hash * 31) ^ (int)family;
            }
        }

        /// <summary>
        /// Ordinal order: family, then digest bytes. It carries no meaning
        /// beyond being the same on every run, which is what lets a round be
        /// resolved in an order that does not depend on arrival. The default
        /// value sorts first.
        /// </summary>
        public int CompareTo(HostCommandResourceKey other)
        {
            if (digest == null || other.digest == null)
            {
                if (digest == null && other.digest == null)
                    return 0;
                return digest == null ? -1 : 1;
            }
            if (family != other.family)
                return (byte)family < (byte)other.family ? -1 : 1;
            return HostCommandResources.CompareBytes(digest, other.digest);
        }

        public static bool operator ==(
            HostCommandResourceKey left,
            HostCommandResourceKey right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(
            HostCommandResourceKey left,
            HostCommandResourceKey right)
        {
            return !left.Equals(right);
        }

        internal void CopyCanonicalTo(byte[] destination, int offset)
        {
            destination[offset] = (byte)family;
            Buffer.BlockCopy(digest, 0, destination, offset + 1, DigestBytes);
        }
    }

    /// <summary>
    /// Closed tables and byte helpers shared by the resource key and the
    /// tie-break. They live here, and not on the receipt gate, so the key and
    /// the tie-break can be linked and tested without the gate.
    /// </summary>
    public static class HostCommandResources
    {
        public static bool IsDefined(HostCommandFamily family)
        {
            switch (family)
            {
                case HostCommandFamily.Dialogue:
                case HostCommandFamily.Quest:
                case HostCommandFamily.Chest:
                case HostCommandFamily.Pickup:
                case HostCommandFamily.Build:
                case HostCommandFamily.Craft:
                case HostCommandFamily.Trade:
                case HostCommandFamily.Workstation:
                case HostCommandFamily.Interaction:
                case HostCommandFamily.Technology:
                case HostCommandFamily.Death:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefined(HostCommandResourceMode mode)
        {
            switch (mode)
            {
                case HostCommandResourceMode.OptimisticRevision:
                case HostCommandResourceMode.ExclusiveHold:
                    return true;
                default:
                    return false;
            }
        }

        public static string GetDiagnosticCode(HostCommandFamily family)
        {
            switch (family)
            {
                case HostCommandFamily.None:
                    return "host_command_family.none";
                case HostCommandFamily.Dialogue:
                    return "host_command_family.dialogue";
                case HostCommandFamily.Quest:
                    return "host_command_family.quest";
                case HostCommandFamily.Chest:
                    return "host_command_family.chest";
                case HostCommandFamily.Pickup:
                    return "host_command_family.pickup";
                case HostCommandFamily.Build:
                    return "host_command_family.build";
                case HostCommandFamily.Craft:
                    return "host_command_family.craft";
                case HostCommandFamily.Trade:
                    return "host_command_family.trade";
                case HostCommandFamily.Workstation:
                    return "host_command_family.workstation";
                case HostCommandFamily.Interaction:
                    return "host_command_family.interaction";
                case HostCommandFamily.Technology:
                    return "host_command_family.technology";
                default:
                    return "host_command_family.unknown";
            }
        }

        public static string GetDiagnosticCode(HostCommandResourceMode mode)
        {
            switch (mode)
            {
                case HostCommandResourceMode.None:
                    return "host_command_resource_mode.none";
                case HostCommandResourceMode.OptimisticRevision:
                    return "host_command_resource_mode.optimistic_revision";
                case HostCommandResourceMode.ExclusiveHold:
                    return "host_command_resource_mode.exclusive_hold";
                default:
                    return "host_command_resource_mode.unknown";
            }
        }

        internal static byte[] Digest(byte[] domain, byte[] material)
        {
            using (SHA256 sha = SHA256.Create())
            {
                sha.TransformBlock(domain, 0, domain.Length, domain, 0);
                sha.TransformFinalBlock(material, 0, material.Length);
                return sha.Hash;
            }
        }

        /// <summary>
        /// Unsigned byte-by-byte order; a shorter array that is a prefix of
        /// the longer one sorts first. Null sorts before everything.
        /// </summary>
        internal static int CompareBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null)
            {
                if (left == null && right == null)
                    return 0;
                return left == null ? -1 : 1;
            }

            int shared = left.Length < right.Length ? left.Length : right.Length;
            for (int i = 0; i < shared; i++)
            {
                if (left[i] != right[i])
                    return left[i] < right[i] ? -1 : 1;
            }
            if (left.Length == right.Length)
                return 0;
            return left.Length < right.Length ? -1 : 1;
        }

        internal static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)(value >> (i * 8));
        }
    }

    /// <summary>
    /// Decides who goes first when several players act on one resource in the
    /// same round. Arrival order cannot decide it: the host's own actions
    /// arrive with no latency, so the host would win every race it took part
    /// in. The rank is a digest of values only the authority controls (the
    /// session epoch, the resource and its revision at the start of the
    /// round, and the authenticated actor), so it is the same whatever order
    /// the commands arrived in, it changes with every revision of the
    /// resource so no player is permanently first, and nothing a sender
    /// chooses (operation ID, payload, timing) can improve its own rank.
    /// </summary>
    public static class HostCommandTieBreak
    {
        public const int RankBytes = 32;

        private static readonly byte[] RankDomain =
            Encoding.ASCII.GetBytes("gkcoop.host-command.tiebreak.v1\0");

        /// <summary>
        /// The rank of one actor for one resource at one revision. False
        /// when an input is absent; a contender without a rank must not be
        /// ordered at all.
        /// </summary>
        public static bool TryRank(
            ulong sessionEpoch,
            HostCommandResourceKey key,
            ulong resourceRevision,
            ulong actorSteamId,
            out byte[] rank)
        {
            rank = null;
            if (sessionEpoch == 0UL || !key.IsValid || actorSteamId == 0UL)
                return false;

            var material = new byte[
                8 + HostCommandResourceKey.CanonicalBytes + 8 + 8];
            int offset = 0;
            HostCommandResources.WriteUInt64(material, offset, sessionEpoch);
            offset += 8;
            key.CopyCanonicalTo(material, offset);
            offset += HostCommandResourceKey.CanonicalBytes;
            HostCommandResources.WriteUInt64(
                material,
                offset,
                resourceRevision);
            offset += 8;
            HostCommandResources.WriteUInt64(material, offset, actorSteamId);
            rank = HostCommandResources.Digest(RankDomain, material);
            return true;
        }

        /// <summary>
        /// Total order of two contenders: rank bytes first, then the actor,
        /// then the operation ID. The actor and the operation ID only
        /// separate equal ranks, which for two different actors would need a
        /// digest collision and for one actor orders that actor's own
        /// commands; they never let one player overtake another.
        /// </summary>
        public static int Compare(
            byte[] leftRank,
            ulong leftActorSteamId,
            ulong leftOperationId,
            byte[] rightRank,
            ulong rightActorSteamId,
            ulong rightOperationId)
        {
            int byRank = HostCommandResources.CompareBytes(leftRank, rightRank);
            if (byRank != 0)
                return byRank;
            if (leftActorSteamId != rightActorSteamId)
                return leftActorSteamId < rightActorSteamId ? -1 : 1;
            if (leftOperationId != rightOperationId)
                return leftOperationId < rightOperationId ? -1 : 1;
            return 0;
        }
    }
}
