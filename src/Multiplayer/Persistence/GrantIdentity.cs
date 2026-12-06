using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Failure detail shared by the grant-record codecs and stores.</summary>
    public enum GrantRecordFailure
    {
        None,
        InvalidContainer,
        UnsupportedVersion,
        InvalidChecksum,
        TooManyEntries,
        InvalidIdentity,
        DuplicateGrant,
        NonCanonicalOrder,
        InvalidOrdinal,
        InvalidSteamId,
        SteamIdMismatch,
        NotReserved
    }

    /// <summary>
    /// Hard bounds for both grant components. They are admission limits, not
    /// inferred native limits: an oversized campaign must be rejected or migrated,
    /// never truncated or silently drained of eligibility.
    /// </summary>
    public static class GrantRecordLimits
    {
        /// <summary>One entry per catalogue grant and character; far above the catalogued set.</summary>
        public const int MaxEntries = 4096;

        /// <summary>Bytes of one quest or grant identifier. Identifiers are printable ASCII.</summary>
        public const int MaxIdentifierBytes = 128;

        /// <summary>UInt16 length-prefixed identifiers plus one UInt32 ordinal.</summary>
        public const int MaxEncodedEntryBytes = 2 + MaxIdentifierBytes + 2 + MaxIdentifierBytes + 4;
    }

    /// <summary>
    /// One recorded grant: the identity, and the sequence ordinal that orders the
    /// record's own events. Shared by both components so their codec cannot drift.
    /// </summary>
    public readonly struct GrantEntry
    {
        public GrantIdentity Identity { get; }
        public uint Ordinal { get; }

        public GrantEntry(GrantIdentity identity, uint ordinal)
        {
            Identity = identity;
            Ordinal = ordinal;
        }
    }

    /// <summary>
    /// One campaign grant identity: the quest that produced the grant and the
    /// catalogue grant/receipt identifier. Identity is immutable and ordered
    /// ordinally by quest then grant; it never carries delivery state, which
    /// belongs to the character's receipts.
    /// </summary>
    public readonly struct GrantIdentity :
        IEquatable<GrantIdentity>, IComparable<GrantIdentity>
    {
        public string QuestId { get; }
        public string GrantId { get; }

        private GrantIdentity(string questId, string grantId)
        {
            QuestId = questId;
            GrantId = grantId;
        }

        /// <summary>
        /// Creates a validated identity. Identifiers must be nonempty printable
        /// ASCII within the byte bound so the canonical encoding can round-trip
        /// exactly one representation.
        /// </summary>
        public static bool TryCreate(
            string questId,
            string grantId,
            out GrantIdentity identity)
        {
            identity = default(GrantIdentity);
            if (!IsValidIdentifier(questId) || !IsValidIdentifier(grantId))
                return false;
            identity = new GrantIdentity(questId, grantId);
            return true;
        }

        public static bool IsValidIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > GrantRecordLimits.MaxIdentifierBytes)
            {
                return false;
            }
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < '\u0021' || c > '\u007e')
                    return false;
            }
            return true;
        }

        public bool IsValid => QuestId != null && GrantId != null;

        public int CompareTo(GrantIdentity other)
        {
            int quest = string.CompareOrdinal(QuestId, other.QuestId);
            return quest != 0
                ? quest
                : string.CompareOrdinal(GrantId, other.GrantId);
        }

        public bool Equals(GrantIdentity other)
        {
            return string.Equals(QuestId, other.QuestId, StringComparison.Ordinal) &&
                string.Equals(GrantId, other.GrantId, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is GrantIdentity other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = QuestId != null ? QuestId.GetHashCode() : 0;
                hash = (hash * 397) ^ (GrantId != null ? GrantId.GetHashCode() : 0);
                return hash;
            }
        }

        public override string ToString()
        {
            return QuestId + "/" + GrantId;
        }
    }
}
