using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The durable operation identity of one personal grant delivery: the
    /// delivery of one immutable grant event to one character.
    /// <para>
    /// The identity is seeded from the event and the character alone, so a
    /// retry after a reconnect, a restart or a new application session epoch
    /// names the same operation, and two different events or two different
    /// characters never share one. It uses no counter, no allocator and no
    /// session epoch: <c>ActorOperationIdAllocator</c> stays the session-scoped
    /// numeric source for host commands, and a grant delivery never takes a
    /// numeric ID from it, so there is no allocator state for it to resume.
    /// </para>
    /// <para>
    /// Receipt identity stays the origin campaign plus the event id, as in
    /// <see cref="CharacterGrantDeliveryReceipts"/>. The operation key adds the
    /// campaign the delivery happens in: a fork-inherited event keeps its
    /// source campaign in the derivation, while the key's own campaign is the
    /// one whose interval journal would record the operation, which is the
    /// rule <see cref="ActorOperationIntent"/> already enforces for its base
    /// head. Nothing here is persisted or changes any saved byte; a journal or
    /// terminal-receipt adapter can derive the same key again from the receipt
    /// row, the character and the current campaign.
    /// </para>
    /// </summary>
    public static class DurableGrantOperationIdentity
    {
        /// <summary>Domain separator of the derivation; part of the identity.</summary>
        internal const string Domain =
            "graveyard-keeper-coop/personal-grant-delivery/v1\0";

        /// <summary>
        /// Derives the semantic intent id of delivering <paramref name="eventId"/>
        /// (produced in <paramref name="originCampaignId"/>) to
        /// <paramref name="actorSteamId"/>. SHA-256 over the domain, the origin
        /// campaign, the event id and the decimal Steam ID with explicit
        /// separators, reduced to a deterministic GUID with the version-5 and
        /// RFC variant bits, the same shape the story producer gives an event id.
        /// </summary>
        public static bool TryDeriveIntentId(Guid originCampaignId, Guid eventId,
            ulong actorSteamId, out Guid intentId)
        {
            intentId = Guid.Empty;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty ||
                actorSteamId == 0UL)
                return false;

            byte[] identity;
            using (SHA256 sha = SHA256.Create())
                identity = sha.ComputeHash(Encoding.UTF8.GetBytes(
                    Domain + originCampaignId.ToString("N") + "\0" +
                    eventId.ToString("N") + "\0" +
                    actorSteamId.ToString(CultureInfo.InvariantCulture)));
            var bytes = new byte[16];
            Buffer.BlockCopy(identity, 0, bytes, 0, bytes.Length);
            // Guid(byte[]) keeps the high byte of Data3 at index 7: put the
            // version nibble there so the bytes and the text form agree.
            bytes[7] = (byte)((bytes[7] & 0x0f) | 0x50);
            bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
            intentId = new Guid(bytes);
            return intentId != Guid.Empty;
        }

        /// <summary>
        /// The durable operation key of delivering <paramref name="grant"/> to
        /// <paramref name="actorSteamId"/> in <paramref name="operationCampaignId"/>,
        /// the campaign of the head the delivery's interval is based on.
        /// </summary>
        public static bool TryDeriveKey(Guid operationCampaignId, ulong actorSteamId,
            GrantEventRecord grant, out ActorOperationKey key)
        {
            key = null;
            if (operationCampaignId == Guid.Empty || actorSteamId == 0UL ||
                grant == null ||
                !TryDeriveIntentId(grant.OriginCampaignId, grant.EventId,
                    actorSteamId, out Guid intentId))
                return false;
            return ActorOperationKey.TryCreate(operationCampaignId, actorSteamId,
                intentId, out key);
        }
    }
}
