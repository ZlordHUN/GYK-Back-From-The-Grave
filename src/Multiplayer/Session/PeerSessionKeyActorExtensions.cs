using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bridge from the actor identity binding to the key peer-owned records are
    /// filed under. It is a separate file on purpose: <c>PeerSessionKey</c> and
    /// the record table stay linkable by harnesses that do not link the
    /// character registry, and only code that already holds an actor context
    /// needs this one.
    ///
    /// Both helpers copy identity; neither resumes the actor. A key taken here
    /// says which incarnation a record belongs to, not that the incarnation is
    /// still admitted. Currency is the registry's answer, asked again when the
    /// record is used or swept.
    /// </summary>
    public static class PeerSessionKeyActorExtensions
    {
        /// <summary>
        /// The key for the exact lobby and admission incarnation an actor
        /// context captured. A missing context, or one whose identity is not
        /// fully minted, yields the default key and false, so a record can never
        /// be filed under a partial identity.
        /// </summary>
        public static bool TryFromActor(
            CharacterActorContext actor,
            out PeerSessionKey key)
        {
            if (actor == null)
            {
                key = default(PeerSessionKey);
                return false;
            }

            return PeerSessionKey.TryCreate(
                actor.SteamId,
                actor.SessionGeneration,
                actor.AdmissionGeneration,
                out key);
        }

        /// <summary>
        /// True when both contexts captured the same peer in the same session
        /// and admission. Two missing contexts are not the same binding: the
        /// comparison answers "is this the actor that owns the record", and
        /// nobody owns a record through an absent identity.
        /// </summary>
        public static bool IsSameBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return TryFromActor(left, out PeerSessionKey leftKey) &&
                   TryFromActor(right, out PeerSessionKey rightKey) &&
                   leftKey == rightKey;
        }
    }
}
