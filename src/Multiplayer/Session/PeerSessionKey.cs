using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The identity a peer-owned runtime record is filed under: the peer's Steam
    /// ID together with the lobby session and the admission incarnation the
    /// record was created for.
    ///
    /// A Steam ID alone is not enough. The same account can leave and re-enter
    /// the lobby, or the session can end and another begin, while a record made
    /// for the earlier incarnation is still held somewhere. Filing the record
    /// under all three numbers means a lookup or release aimed at the old
    /// incarnation can never reach the returning peer's record, and a table can
    /// tell "the same request again" from "a newer admission of the same peer".
    ///
    /// The numbers are the ones <c>CharacterActorContext</c> already exposes.
    /// This type deliberately does not reference it, so dependency-free policies
    /// and their harnesses can link the key alone; the bridge lives in
    /// <c>PeerSessionKeyActorExtensions</c>.
    ///
    /// A key is a copied identity. It is not proof that the admission is still
    /// current and it grants no mutation authority: callers resolve and validate
    /// the actor first. The generations are minted by this machine's character
    /// registry, so they are local bookkeeping: they are never sent on the wire
    /// and are not comparable between two machines. Only the Steam ID is the same
    /// number everywhere.
    /// </summary>
    public readonly struct PeerSessionKey : IEquatable<PeerSessionKey>
    {
        private PeerSessionKey(
            ulong steamId,
            ulong sessionGeneration,
            ulong admissionGeneration)
        {
            SteamId = steamId;
            SessionGeneration = sessionGeneration;
            AdmissionGeneration = admissionGeneration;
        }

        public ulong SteamId { get; }

        /// <summary>Advances once per lobby session of the local registry.</summary>
        public ulong SessionGeneration { get; }

        /// <summary>
        /// Advances with every admission inside one session and restarts with the
        /// next session, which is why incarnations are ordered session first.
        /// </summary>
        public ulong AdmissionGeneration { get; }

        /// <summary>
        /// False only for the default value. Zero is what an unset Steam ID or an
        /// unminted generation looks like, so a key can only be built with all
        /// three parts present and the default key identifies nobody.
        /// </summary>
        public bool IsValid =>
            SteamId != 0UL &&
            SessionGeneration != 0UL &&
            AdmissionGeneration != 0UL;

        /// <summary>
        /// Build a key, refusing any zero part. On refusal the out value is the
        /// default key, which every table and comparison below treats as nobody.
        /// </summary>
        public static bool TryCreate(
            ulong steamId,
            ulong sessionGeneration,
            ulong admissionGeneration,
            out PeerSessionKey key)
        {
            if (steamId == 0UL ||
                sessionGeneration == 0UL ||
                admissionGeneration == 0UL)
            {
                key = default(PeerSessionKey);
                return false;
            }

            key = new PeerSessionKey(
                steamId,
                sessionGeneration,
                admissionGeneration);
            return true;
        }

        /// <summary>
        /// Same Steam account, whatever the incarnation. The default key is not
        /// the same peer as anything, including another default key.
        /// </summary>
        public bool IsSamePeer(PeerSessionKey other)
        {
            return IsValid && other.IsValid && SteamId == other.SteamId;
        }

        /// <summary>
        /// True when both keys name the same peer and this one was minted later:
        /// a later session, or a later admission inside the same session. A key
        /// is never newer than itself, than another peer's key or than the
        /// default key, so "not newer" must not be read as "older".
        /// </summary>
        public bool IsNewerIncarnationOf(PeerSessionKey other)
        {
            if (!IsSamePeer(other))
                return false;
            if (SessionGeneration != other.SessionGeneration)
                return SessionGeneration > other.SessionGeneration;
            return AdmissionGeneration > other.AdmissionGeneration;
        }

        public bool Equals(PeerSessionKey other)
        {
            return SteamId == other.SteamId &&
                   SessionGeneration == other.SessionGeneration &&
                   AdmissionGeneration == other.AdmissionGeneration;
        }

        public override bool Equals(object obj)
        {
            return obj is PeerSessionKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) ^ SteamId.GetHashCode();
                hash = (hash * 31) ^ SessionGeneration.GetHashCode();
                hash = (hash * 31) ^ AdmissionGeneration.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(PeerSessionKey left, PeerSessionKey right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(PeerSessionKey left, PeerSessionKey right)
        {
            return !left.Equals(right);
        }

        /// <summary>Numbers only, for log lines: no peer-controlled text.</summary>
        public override string ToString()
        {
            return SteamId.ToString(CultureInfo.InvariantCulture) +
                   "/s" + SessionGeneration.ToString(CultureInfo.InvariantCulture) +
                   "/a" + AdmissionGeneration.ToString(CultureInfo.InvariantCulture);
        }
    }
}
