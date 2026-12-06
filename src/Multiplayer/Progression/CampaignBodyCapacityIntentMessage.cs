using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum CampaignBodyCapacityOccurrence : byte
    {
        NpcInquisitorNode9030_8820 = 1,
        NpcInquisitorNode15330_14745 = 2
    }

    internal enum CampaignBodyCapacityIntentKind : byte
    {
        Request = 1,
        Result = 2
    }

    /// <summary>
    /// Session-bound request/result for one audited, connected Inquisitor
    /// body-capacity occurrence. Requests carry no amount; the host resolves
    /// the occurrence through its closed producer table and retains a
    /// session-lifetime dedup receipt. Durable reload receipts belong to the
    /// later checkpoint integration.
    /// </summary>
    internal sealed class CampaignBodyCapacityIntentMessage
    {
        internal const byte Version = 1;
        internal const int BodyBytes = 66;

        private CampaignBodyCapacityIntentMessage(
            CampaignBodyCapacityIntentKind kind,
            ulong lobbyId,
            ulong hostSteamId,
            ulong sessionEpoch,
            ulong actorSteamId,
            ulong nonce,
            CampaignBodyCapacityOccurrence occurrence,
            ulong expectedRevision,
            bool accepted,
            bool canRetry,
            ulong canonicalRevision,
            float canonicalBodyCapacity)
        {
            Kind = kind;
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            ActorSteamId = actorSteamId;
            Nonce = nonce;
            Occurrence = occurrence;
            ExpectedRevision = expectedRevision;
            Accepted = accepted;
            CanRetry = canRetry;
            CanonicalRevision = canonicalRevision;
            CanonicalBodyCapacity = canonicalBodyCapacity;
        }

        internal CampaignBodyCapacityIntentKind Kind { get; }
        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong ActorSteamId { get; }
        internal ulong Nonce { get; }
        internal CampaignBodyCapacityOccurrence Occurrence { get; }
        internal ulong ExpectedRevision { get; }
        internal bool Accepted { get; }
        internal bool CanRetry { get; }
        internal ulong CanonicalRevision { get; }
        internal float CanonicalBodyCapacity { get; }

        internal static bool TryCreateRequest(
            ActorOperationSessionBinding session,
            ulong nonce,
            ulong expectedRevision,
            CampaignBodyCapacityOccurrence occurrence,
            out CampaignBodyCapacityIntentMessage message)
        {
            message = null;
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                !IsValidOccurrence(occurrence) || nonce == 0UL || expectedRevision == 0UL ||
                session.LocalActorSteamId == 0UL || session.LocalActorSteamId == session.HostSteamId)
                return false;
            message = new CampaignBodyCapacityIntentMessage(
                CampaignBodyCapacityIntentKind.Request, session.LobbyId,
                session.HostSteamId, session.Epoch, session.LocalActorSteamId,
                nonce, occurrence, expectedRevision, false, false, 0UL, 0f);
            return message.IsValid;
        }

        internal static bool TryCreateResult(
            ActorOperationSessionBinding session,
            ulong actorSteamId,
            ulong nonce,
            CampaignBodyCapacityOccurrence occurrence,
            bool accepted,
            bool canRetry,
            ulong canonicalRevision,
            float canonicalBodyCapacity,
            out CampaignBodyCapacityIntentMessage message)
        {
            message = null;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                !IsValidOccurrence(occurrence) || actorSteamId == 0UL ||
                actorSteamId == session.HostSteamId || nonce == 0UL ||
                (accepted && canRetry) ||
                canonicalRevision == 0UL || !IsValidBodyCapacity(canonicalBodyCapacity))
                return false;
            message = new CampaignBodyCapacityIntentMessage(
                CampaignBodyCapacityIntentKind.Result, session.LobbyId,
                session.HostSteamId, session.Epoch, actorSteamId, nonce,
                occurrence, 0UL, accepted, canRetry, canonicalRevision,
                canonicalBodyCapacity);
            return message.IsValid;
        }

        internal bool MatchesSession(ActorOperationSessionBinding session) =>
            IsValid && session != null && LobbyId == session.LobbyId &&
            HostSteamId == session.HostSteamId && SessionEpoch == session.Epoch &&
            (Kind == CampaignBodyCapacityIntentKind.Request
                ? session.Role == ActorOperationSessionRole.Host
                : session.Role == ActorOperationSessionRole.Client);

        internal bool IsValid => LobbyId != 0UL && HostSteamId != 0UL &&
            SessionEpoch != 0UL && ActorSteamId != 0UL && ActorSteamId != HostSteamId &&
            Nonce != 0UL && IsValidOccurrence(Occurrence) &&
            (Kind == CampaignBodyCapacityIntentKind.Request
                ? ExpectedRevision != 0UL && !Accepted && CanonicalRevision == 0UL &&
                    !CanRetry && CanonicalBodyCapacity == 0f
                : Kind == CampaignBodyCapacityIntentKind.Result && ExpectedRevision == 0UL &&
                    !(Accepted && CanRetry) && CanonicalRevision != 0UL &&
                    IsValidBodyCapacity(CanonicalBodyCapacity));

        internal byte[] Encode()
        {
            if (!IsValid) return null;
            try
            {
                using (var stream = new MemoryStream(BodyBytes))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Version);
                    writer.Write((byte)Kind);
                    writer.Write(LobbyId);
                    writer.Write(HostSteamId);
                    writer.Write(SessionEpoch);
                    writer.Write(ActorSteamId);
                    writer.Write(Nonce);
                    writer.Write((byte)Occurrence);
                    writer.Write(ExpectedRevision);
                    writer.Write(Accepted);
                    writer.Write(CanRetry);
                    writer.Write(CanonicalRevision);
                    writer.Write(CanonicalBodyCapacity);
                    writer.Write((byte)0);
                    writer.Flush();
                    byte[] result = stream.ToArray();
                    return result.Length == BodyBytes ? result : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool TryDecode(byte[] bytes,
            out CampaignBodyCapacityIntentMessage message)
        {
            message = null;
            if (bytes == null || bytes.Length != BodyBytes) return false;
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != Version) return false;
                    var kind = (CampaignBodyCapacityIntentKind)reader.ReadByte();
                    ulong lobbyId = reader.ReadUInt64();
                    ulong hostId = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64();
                    ulong actorId = reader.ReadUInt64();
                    ulong nonce = reader.ReadUInt64();
                    var occurrence = (CampaignBodyCapacityOccurrence)reader.ReadByte();
                    ulong expectedRevision = reader.ReadUInt64();
                    bool accepted = reader.ReadBoolean();
                    bool canRetry = reader.ReadBoolean();
                    ulong canonicalRevision = reader.ReadUInt64();
                    float bodyCapacity = reader.ReadSingle();
                    if (reader.ReadByte() != 0) return false;
                    if (stream.Position != stream.Length) return false;
                    var candidate = new CampaignBodyCapacityIntentMessage(
                        kind, lobbyId, hostId, epoch, actorId, nonce, occurrence,
                        expectedRevision, accepted, canRetry, canonicalRevision,
                        bodyCapacity);
                    if (!candidate.IsValid) return false;
                    message = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                message = null;
                return false;
            }
        }

        private static bool IsValidOccurrence(CampaignBodyCapacityOccurrence occurrence) =>
            occurrence == CampaignBodyCapacityOccurrence.NpcInquisitorNode9030_8820 ||
            occurrence == CampaignBodyCapacityOccurrence.NpcInquisitorNode15330_14745;

        private static bool IsValidBodyCapacity(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f &&
            value <= 1000000000f &&
            (value == 0f || Math.Abs(value) >= 1.17549435E-38f);
    }
}
