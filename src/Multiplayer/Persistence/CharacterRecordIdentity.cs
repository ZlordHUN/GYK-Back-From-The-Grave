using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Why a persisted character record's identity claim was not accepted, or
    /// <see cref="None"/> when it was.
    /// </summary>
    public enum CharacterRecordIdentityFailure
    {
        None = 0,

        /// <summary>
        /// The install was attempted without a requesting character, so there is
        /// nothing to prove the record against. Fail closed rather than guess.
        /// </summary>
        MissingRequestingCharacter,

        /// <summary>
        /// The record names a different Steam-ID character. Installing it would
        /// copy one player's personal state onto another.
        /// </summary>
        ForeignCharacter,

        /// <summary>The record carries no explicit format-17 identity claim.</summary>
        MissingClaim,

        /// <summary>The identity claim is malformed, truncated or names no character.</summary>
        InvalidClaim
    }

    /// <summary>
    /// The identity rule and codec for a persisted character record.
    ///
    /// A joiner profile is stored at a path that begins with the owning
    /// character's Steam ID, so the *lookup* is already keyed by the owner. That
    /// file name is not evidence about the bytes it contains: a copied, renamed or
    /// restored-from-backup file would otherwise be installed as whatever
    /// character happens to look it up. A record written from format 17 onward
    /// therefore carries its own bounded identity claim, and the install path
    /// requires that claim to name exactly the character being installed.
    ///
    /// A record that carries neither an explicit identity nor a format-16 lineage
    /// claim is scoped by its Steam-ID-keyed file name alone and is deliberately
    /// still accepted: the alternative would strand existing enrolled characters.
    /// A lineage claim also names its owning character, even when the newer
    /// identity tail is absent. Every present claim must agree with the requesting
    /// character; a foreign or contradictory claim is never installable, whatever
    /// its path says.
    /// </summary>
    public static class CharacterRecordIdentity
    {
        private const int Version = 1;

        // GKCI
        private static readonly byte[] Magic = { 0x47, 0x4B, 0x43, 0x49 };

        private const int HeaderBytes = 5;  // magic + version
        private const int SteamIdBytes = 8;

        /// <summary>The exact size of an encoded identity claim.</summary>
        public const int EncodedIdentityBytes = HeaderBytes + SteamIdBytes;

        /// <summary>
        /// Encodes one character's identity claim. Zero is not a character, so a
        /// record can never claim "nobody" and still be installed.
        /// </summary>
        public static bool TryEncode(ulong steamId, out byte[] bytes,
            out CharacterRecordIdentityFailure failure)
        {
            bytes = null;
            if (steamId == 0UL)
            {
                failure = CharacterRecordIdentityFailure.InvalidClaim;
                return false;
            }

            bytes = new byte[EncodedIdentityBytes];
            Buffer.BlockCopy(Magic, 0, bytes, 0, Magic.Length);
            bytes[Magic.Length] = Version;
            int offset = HeaderBytes;
            WriteUInt64(bytes, ref offset, steamId);
            failure = CharacterRecordIdentityFailure.None;
            return true;
        }

        /// <summary>
        /// Decodes an identity claim. The length, the magic, the version and a
        /// nonzero Steam ID are all required, so a zeroed or truncated tail fails
        /// closed instead of reading as "no claim".
        /// </summary>
        public static bool TryDecode(byte[] bytes, out ulong steamId,
            out CharacterRecordIdentityFailure failure)
        {
            steamId = 0UL;
            if (bytes == null || bytes.Length != EncodedIdentityBytes)
            {
                failure = CharacterRecordIdentityFailure.InvalidClaim;
                return false;
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (bytes[i] != Magic[i])
                {
                    failure = CharacterRecordIdentityFailure.InvalidClaim;
                    return false;
                }
            }

            if (bytes[Magic.Length] != Version)
            {
                failure = CharacterRecordIdentityFailure.InvalidClaim;
                return false;
            }

            int offset = HeaderBytes;
            ulong decoded = ReadUInt64(bytes, ref offset);
            if (decoded == 0UL)
            {
                failure = CharacterRecordIdentityFailure.InvalidClaim;
                return false;
            }

            steamId = decoded;
            failure = CharacterRecordIdentityFailure.None;
            return true;
        }

        /// <summary>
        /// Decides whether a record that claims <paramref name="recordedSteamId"/>
        /// (zero when the record predates identity binding) may be installed as
        /// the character <paramref name="requestingSteamId"/>.
        /// </summary>
        public static CharacterRecordIdentityFailure Decide(
            ulong recordedSteamId,
            ulong requestingSteamId)
        {
            if (requestingSteamId == 0UL)
                return CharacterRecordIdentityFailure.MissingRequestingCharacter;
            if (recordedSteamId == 0UL)
                return CharacterRecordIdentityFailure.None;
            return recordedSteamId == requestingSteamId
                ? CharacterRecordIdentityFailure.None
                : CharacterRecordIdentityFailure.ForeignCharacter;
        }

        /// <summary>
        /// True when the record may be installed as the requesting character.
        /// </summary>
        public static bool AllowsInstall(ulong recordedSteamId, ulong requestingSteamId)
        {
            return Decide(recordedSteamId, requestingSteamId) ==
                   CharacterRecordIdentityFailure.None;
        }

        /// <summary>
        /// Both the explicit identity tail and an older lineage tail are ownership
        /// claims. A missing newer tail must never hide a foreign lineage owner,
        /// and conflicting claims never authorize installing personal state.
        /// </summary>
        public static CharacterRecordIdentityFailure Decide(ulong recordedSteamId,
            CharacterRecordLineage recordedLineage, ulong requestingSteamId)
        {
            CharacterRecordIdentityFailure identity = Decide(recordedSteamId, requestingSteamId);
            if (identity != CharacterRecordIdentityFailure.None) return identity;
            return Decide(recordedLineage == null ? 0UL : recordedLineage.SteamId,
                requestingSteamId);
        }

        public static bool AllowsInstall(ulong recordedSteamId,
            CharacterRecordLineage recordedLineage, ulong requestingSteamId)
            => Decide(recordedSteamId, recordedLineage, requestingSteamId) ==
                CharacterRecordIdentityFailure.None;

        /// <summary>
        /// One bounded line naming the refusal, for the commit and entry logs.
        /// </summary>
        public static string Describe(CharacterRecordIdentityFailure failure)
        {
            switch (failure)
            {
                case CharacterRecordIdentityFailure.MissingRequestingCharacter:
                    return "the requesting Steam-ID character is unavailable";
                case CharacterRecordIdentityFailure.ForeignCharacter:
                    return "the record belongs to a different Steam-ID character";
                case CharacterRecordIdentityFailure.MissingClaim:
                    return "the record carries no character identity claim";
                case CharacterRecordIdentityFailure.InvalidClaim:
                    return "the character identity claim is invalid";
                default:
                    return "none";
            }
        }

        private static void WriteUInt64(byte[] buffer, ref int offset, ulong value)
        {
            for (int i = 0; i < SteamIdBytes; i++)
                buffer[offset++] = (byte)(value >> (8 * i));
        }

        private static ulong ReadUInt64(byte[] buffer, ref int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < SteamIdBytes; i++)
                value |= (ulong)buffer[offset++] << (8 * i);
            return value;
        }
    }
}
