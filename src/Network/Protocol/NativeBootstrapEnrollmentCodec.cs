using System;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Inner kinds of the reliable opcode-127 enrollment lane. Prepare and
    /// Published travel host to entrant, Profile travels entrant to host, and
    /// Refusal may travel either way.
    /// <list type="bullet">
    /// <item>Kinds 1-4 enroll the entrants of a new campaign: their identity is
    /// the bootstrap and their base is the revision-1 H1.</item>
    /// <item>Kinds 5-8 enroll the never-enrolled members of an existing
    /// campaign: their identity is the newcomer enrollment and their base is
    /// the campaign head (revision 2 or later) that the continuation will
    /// extend. Each has the same layout as the kind four below it.</item>
    /// </list>
    /// A decoded frame is untrusted wire data: decoding never authenticates a
    /// peer, binds an accepted attempt, admits a profile, or grants install or
    /// gameplay authority.
    /// </summary>
    internal enum NativeBootstrapEnrollmentKind : byte
    {
        Prepare = 1,
        Profile = 2,
        Published = 3,
        Refusal = 4,
        NewcomerPrepare = 5,
        NewcomerProfile = 6,
        NewcomerPublished = 7,
        NewcomerRefusal = 8,
        /// <summary>Entrant to host: the optional 105-byte returning-peer claim.</summary>
        NewcomerClaim = 9,
        /// <summary>Host to entrant: the host's authoritative return decision and decided head.</summary>
        NewcomerDecision = 10
    }

    internal enum NativeBootstrapEnrollmentRefusal : byte
    {
        AttemptRetired = 1,
        ProducerUnavailable = 2,
        ProfileRejected = 3,
        ProtocolViolation = 4,
        PublicationFailed = 5,
        DefaultPositionMismatch = 6
    }

    /// <summary>
    /// Strict bounded codec for opcode 127, schema 2. Every frame repeats the exact
    /// world-entry attempt tuple, the entrant, the enrollment identity
    /// (bootstrap or newcomer enrollment), and the committed base reference (H1
    /// or the campaign head) so a receiver can compare each value against its
    /// own retained attempt before acting. A published reference is always the
    /// next revision of that base. The fresh profile body is bounded by the
    /// entrant fresh-body limit, far below the general character bound.
    /// </summary>
    internal static class NativeBootstrapEnrollmentCodec
    {
        internal const byte Opcode = 127;
        internal const byte SchemaVersion = 2;
        internal const int MaximumProfileBodyBytes = 64 * 1024;
        internal const int ReturningClaimBytes = 105;
        internal const int DecisionHeadBytes = 61;
        internal const int MinimumRosterCount = 2;
        internal const int MaximumRosterCount = 4;
        internal const ushort ProfileFormatVersion = 20;
        // Enrollment retains the last two compatible bodies while format 20
        // carries the nested-secondary Item representation.
        internal const ushort PreviousProfileFormatVersion = 19;
        internal const ushort RetainedPreviousProfileFormatVersion = 18;
        private const int DigestBytes = 32;

        internal static bool IsAcceptedProfileFormat(ushort format) =>
            format == ProfileFormatVersion ||
            format == PreviousProfileFormatVersion ||
            format == RetainedPreviousProfileFormatVersion;
        private const int CommonBytes = 1 + 1 + 1 + 16 + 6 * 8 + 16 +
            CampaignLineageCodec.ReferenceSize;
        internal const int MaximumFrameBytes = CommonBytes + 2 + 4 +
            MaximumProfileBodyBytes + DigestBytes + 1 + ReturningClaimBytes + 1 +
            DecisionHeadBytes;
        private const float MaximumPositionMagnitude = 1000000f;

        internal enum Failure
        {
            None,
            MissingFrame,
            Oversized,
            Truncated,
            UnknownOpcode,
            UnknownVersion,
            UnknownKind,
            InvalidCommonIdentity,
            InvalidField,
            TrailingData
        }

        /// <summary>Immutable plain wire values. Array accessors return copies.</summary>
        internal sealed class Frame
        {
            private readonly ulong[] roster;
            private readonly byte[] body;
            private readonly byte[] bodyDigest;
            private readonly byte[] claimBytes;

            private Frame(NativeBootstrapEnrollmentKind kind, Guid requestId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong entrantSteamId,
                Guid bootstrapId, CampaignRevisionReference h1Reference,
                ulong[] ownedRoster, float x, float y, float z, byte[] ownedBody,
                byte[] ownedBodyDigest, CampaignRevisionReference h2Reference,
                NativeBootstrapEnrollmentRefusal refusal, byte[] ownedClaim,
                byte decision, CampaignRevisionReference decidedHead)
            {
                Kind = kind;
                RequestId = requestId;
                LobbyId = lobbyId;
                HostSteamId = hostSteamId;
                SessionEpoch = sessionEpoch;
                WorldGenerationId = worldGenerationId;
                LoadId = loadId;
                EntrantSteamId = entrantSteamId;
                BootstrapId = bootstrapId;
                H1Reference = h1Reference;
                roster = ownedRoster == null ? null : (ulong[])ownedRoster.Clone();
                X = x;
                Y = y;
                Z = z;
                body = ownedBody == null ? null : (byte[])ownedBody.Clone();
                bodyDigest = ownedBodyDigest == null ? null : (byte[])ownedBodyDigest.Clone();
                H2Reference = h2Reference;
                Refusal = refusal;
                claimBytes = ownedClaim == null ? null : (byte[])ownedClaim.Clone();
                Decision = decision;
                DecidedHead = decidedHead;
            }

            internal NativeBootstrapEnrollmentKind Kind { get; }
            internal Guid RequestId { get; }
            internal ulong LobbyId { get; }
            internal ulong HostSteamId { get; }
            internal ulong SessionEpoch { get; }
            internal ulong WorldGenerationId { get; }
            internal ulong LoadId { get; }
            internal ulong EntrantSteamId { get; }
            internal Guid BootstrapId { get; }
            internal CampaignRevisionReference H1Reference { get; }
            internal int RosterCount => roster?.Length ?? 0;
            internal ulong GetRosterMember(int index) => roster[index];
            internal ulong[] CopyRoster() => roster == null ? null : (ulong[])roster.Clone();
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            internal byte[] CopyBody() => body == null ? null : (byte[])body.Clone();
            internal byte[] CopyBodyDigest() =>
                bodyDigest == null ? null : (byte[])bodyDigest.Clone();
            internal CampaignRevisionReference H2Reference { get; }
            internal NativeBootstrapEnrollmentRefusal Refusal { get; }
            internal byte[] CopyClaimBytes() =>
                claimBytes == null ? null : (byte[])claimBytes.Clone();
            internal byte Decision { get; }
            internal CampaignRevisionReference DecidedHead { get; }
            /// <summary>True for the newcomer kinds 5-8.</summary>
            internal bool IsNewcomer => IsNewcomerKind(Kind);
            /// <summary>The bootstrap or newcomer enrollment identity.</summary>
            internal Guid EnrollmentId => BootstrapId;
            /// <summary>The committed base: H1, or the campaign head for a newcomer.</summary>
            internal CampaignRevisionReference BaseReference => H1Reference;
            /// <summary>The announced next revision: H2, or the newcomer continuation.</summary>
            internal CampaignRevisionReference PublishedReference => H2Reference;

            internal static bool TryCreatePrepare(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong entrantSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference, ulong[] acceptedRoster,
                float x, float y, float z, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.Prepare, requestId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    entrantSteamId, bootstrapId, h1Reference, acceptedRoster, x, y, z,
                    null, null, null, default(NativeBootstrapEnrollmentRefusal),
                    out frame);

            internal static bool TryCreateProfile(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong entrantSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference, byte[] profileBody,
                out Frame frame)
            {
                frame = null;
                if (profileBody == null || profileBody.Length == 0 ||
                    profileBody.Length > MaximumProfileBodyBytes)
                    return false;
                byte[] frozen = (byte[])profileBody.Clone();
                return TryCreate(NativeBootstrapEnrollmentKind.Profile, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    entrantSteamId, bootstrapId, h1Reference, null, 0f, 0f, 0f,
                    frozen, Hash(frozen), null, default(NativeBootstrapEnrollmentRefusal),
                    out frame);
            }

            internal static bool TryCreatePublished(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong entrantSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference,
                CampaignRevisionReference h2Reference, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.Published, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    entrantSteamId, bootstrapId, h1Reference, null, 0f, 0f, 0f, null,
                    null, h2Reference, default(NativeBootstrapEnrollmentRefusal),
                    out frame);

            internal static bool TryCreateRefusal(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong entrantSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference,
                NativeBootstrapEnrollmentRefusal refusal, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.Refusal, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    entrantSteamId, bootstrapId, h1Reference, null, 0f, 0f, 0f, null,
                    null, null, refusal, out frame);

            internal static bool TryCreateNewcomerPrepare(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference, ulong[] sessionRoster,
                float x, float y, float z, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.NewcomerPrepare, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    newcomerSteamId, enrollmentId, baseReference, sessionRoster, x, y, z,
                    null, null, null, default(NativeBootstrapEnrollmentRefusal),
                    out frame);

            internal static bool TryCreateNewcomerProfile(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference, byte[] profileBody,
                out Frame frame)
            {
                frame = null;
                if (profileBody == null || profileBody.Length == 0 ||
                    profileBody.Length > MaximumProfileBodyBytes)
                    return false;
                byte[] frozen = (byte[])profileBody.Clone();
                return TryCreate(NativeBootstrapEnrollmentKind.NewcomerProfile, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    newcomerSteamId, enrollmentId, baseReference, null, 0f, 0f, 0f,
                    frozen, Hash(frozen), null, default(NativeBootstrapEnrollmentRefusal),
                    out frame);
            }

            internal static bool TryCreateNewcomerPublished(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference,
                CampaignRevisionReference continuationReference, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.NewcomerPublished, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    newcomerSteamId, enrollmentId, baseReference, null, 0f, 0f, 0f, null,
                    null, continuationReference, default(NativeBootstrapEnrollmentRefusal),
                    out frame);

            internal static bool TryCreateNewcomerRefusal(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference,
                NativeBootstrapEnrollmentRefusal refusal, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.NewcomerRefusal, requestId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    newcomerSteamId, enrollmentId, baseReference, null, 0f, 0f, 0f, null,
                    null, null, refusal, out frame);

            internal static bool TryCreateNewcomerClaim(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference, byte[] claim, out Frame frame)
            {
                frame = null;
                if (claim != null && (claim.Length != ReturningClaimBytes ||
                        !IsValidReturningClaim(claim)))
                    return false;
                return TryCreate(NativeBootstrapEnrollmentKind.NewcomerClaim,
                    requestId, lobbyId, hostSteamId, sessionEpoch, worldGenerationId,
                    loadId, newcomerSteamId, enrollmentId, baseReference, null,
                    0f, 0f, 0f, null, null, null,
                    default(NativeBootstrapEnrollmentRefusal), out frame, claim, 0, null);
            }

            internal static bool TryCreateNewcomerDecision(Guid requestId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong newcomerSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference, byte decision,
                CampaignRevisionReference decidedHead, out Frame frame)
                => TryCreate(NativeBootstrapEnrollmentKind.NewcomerDecision,
                    requestId, lobbyId, hostSteamId, sessionEpoch, worldGenerationId,
                    loadId, newcomerSteamId, enrollmentId, baseReference, null,
                    0f, 0f, 0f, null, null, null,
                    default(NativeBootstrapEnrollmentRefusal), out frame, null,
                    decision, decidedHead);

            private static bool TryCreate(NativeBootstrapEnrollmentKind kind,
                Guid requestId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong entrantSteamId,
                Guid bootstrapId, CampaignRevisionReference h1Reference,
                ulong[] roster, float x, float y, float z, byte[] body,
                byte[] bodyDigest, CampaignRevisionReference h2Reference,
                NativeBootstrapEnrollmentRefusal refusal, out Frame frame,
                byte[] claim = null, byte decision = 0,
                CampaignRevisionReference decidedHead = null)
            {
                frame = null;
                ulong[] frozenRoster = roster == null ? null : (ulong[])roster.Clone();
                if (!IsValidCommon(kind, requestId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, entrantSteamId, bootstrapId,
                        h1Reference) ||
                    !ValidateBody(kind, hostSteamId, entrantSteamId, h1Reference,
                        frozenRoster, x, y, z, body, bodyDigest, h2Reference, refusal,
                        claim, decision, decidedHead))
                    return false;
                frame = new Frame(kind, requestId, lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, entrantSteamId, bootstrapId, h1Reference,
                    frozenRoster, x, y, z, body, bodyDigest, h2Reference, refusal,
                    claim, decision, decidedHead);
                return true;
            }

            internal static Frame CreateValidatedDecoded(NativeBootstrapEnrollmentKind kind,
                Guid requestId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong entrantSteamId,
                Guid bootstrapId, CampaignRevisionReference h1Reference,
                ulong[] roster, float x, float y, float z, byte[] body,
                byte[] bodyDigest, CampaignRevisionReference h2Reference,
                NativeBootstrapEnrollmentRefusal refusal, byte[] claim = null,
                byte decision = 0, CampaignRevisionReference decidedHead = null)
            {
                return TryCreate(kind, requestId, lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, entrantSteamId, bootstrapId,
                    h1Reference, roster, x, y, z, body, bodyDigest, h2Reference,
                    refusal, out Frame frame, claim, decision, decidedHead)
                    ? frame : null;
            }
        }

        /// <summary>
        /// Reads only the fixed header (opcode, schema, kind, request, lobby,
        /// host, epoch, entrant) and checks the exact frame length its kind
        /// implies, without copying a profile body or computing its digest. A
        /// peek is not a decode; a receiver that acts on the frame must decode
        /// it.
        /// </summary>
        internal static bool TryPeekHeader(byte[] bytes, int length,
            out NativeBootstrapEnrollmentKind kind, out Guid requestId,
            out ulong lobbyId, out ulong hostSteamId, out ulong sessionEpoch,
            out ulong entrantSteamId, out Failure failure)
        {
            kind = default(NativeBootstrapEnrollmentKind);
            requestId = Guid.Empty;
            lobbyId = 0UL;
            hostSteamId = 0UL;
            sessionEpoch = 0UL;
            entrantSteamId = 0UL;
            failure = Failure.MissingFrame;
            if (bytes == null || length < 0 || length > bytes.Length) return false;
            if (length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }
            if (length < CommonBytes)
            {
                failure = Failure.Truncated;
                return false;
            }
            if (bytes[0] != Opcode)
            {
                failure = Failure.UnknownOpcode;
                return false;
            }
            if (bytes[1] != SchemaVersion)
            {
                failure = Failure.UnknownVersion;
                return false;
            }
            var peeked = (NativeBootstrapEnrollmentKind)bytes[2];
            if (!IsKnownKind(peeked))
            {
                failure = Failure.UnknownKind;
                return false;
            }

            // Every read below stays inside the common header, which the
            // length check above proved present.
            int offset = 3;
            Guid request = ReadCanonicalGuid(bytes, ref offset);
            ulong lobby = ReadUInt64(bytes, ref offset);
            ulong host = ReadUInt64(bytes, ref offset);
            ulong epoch = ReadUInt64(bytes, ref offset);
            offset += 16;
            ulong entrant = ReadUInt64(bytes, ref offset);

            long expected;
            switch (ShapeOf(peeked))
            {
                case NativeBootstrapEnrollmentKind.Prepare:
                    if (length < CommonBytes + 1)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    int count = bytes[CommonBytes];
                    if (count < MinimumRosterCount || count > MaximumRosterCount)
                    {
                        failure = Failure.InvalidField;
                        return false;
                    }
                    expected = CommonBytes + 1L + 8L * count + 12L;
                    break;
                case NativeBootstrapEnrollmentKind.Profile:
                    if (length < CommonBytes + 6)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    int fieldOffset = CommonBytes;
                    ushort format = ReadUInt16(bytes, ref fieldOffset);
                    uint bodyLength = ReadUInt32(bytes, ref fieldOffset);
                    if (!IsAcceptedProfileFormat(format) || bodyLength == 0 ||
                        bodyLength > MaximumProfileBodyBytes)
                    {
                        failure = Failure.InvalidField;
                        return false;
                    }
                    expected = CommonBytes + 6L + bodyLength + DigestBytes;
                    break;
                case NativeBootstrapEnrollmentKind.Published:
                    expected = CommonBytes + (long)CampaignLineageCodec.ReferenceSize;
                    break;
                case NativeBootstrapEnrollmentKind.Refusal:
                    expected = CommonBytes + 1L;
                    break;
                case NativeBootstrapEnrollmentKind.NewcomerClaim:
                    if (length < CommonBytes + 1)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    byte claimPresence = bytes[CommonBytes];
                    if (claimPresence > 1)
                    {
                        failure = Failure.InvalidField;
                        return false;
                    }
                    expected = CommonBytes + 1L +
                        (claimPresence == 1 ? ReturningClaimBytes : 0);
                    break;
                case NativeBootstrapEnrollmentKind.NewcomerDecision:
                    if (length < CommonBytes + 2)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    byte decision = bytes[CommonBytes];
                    byte headPresence = bytes[CommonBytes + 1];
                    if (decision < 1 || decision > 4 || headPresence > 1 ||
                        (decision >= 3) != (headPresence == 0))
                    {
                        failure = Failure.InvalidField;
                        return false;
                    }
                    expected = CommonBytes + 2L +
                        (headPresence == 1 ? DecisionHeadBytes : 0);
                    break;
                default:
                    failure = Failure.UnknownKind;
                    return false;
            }
            if (length < expected)
            {
                failure = Failure.Truncated;
                return false;
            }
            if (length > expected)
            {
                failure = Failure.TrailingData;
                return false;
            }
            kind = peeked;
            requestId = request;
            lobbyId = lobby;
            hostSteamId = host;
            sessionEpoch = epoch;
            entrantSteamId = entrant;
            failure = Failure.None;
            return true;
        }

        internal static bool TryDecode(byte[] bytes, int length,
            out Frame frame, out Failure failure)
        {
            frame = null;
            failure = Failure.MissingFrame;
            if (bytes == null || length < 0 || length > bytes.Length) return false;
            if (length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }
            if (length < CommonBytes)
            {
                failure = Failure.Truncated;
                return false;
            }

            byte[] frozen;
            try
            {
                frozen = new byte[length];
                Buffer.BlockCopy(bytes, 0, frozen, 0, length);
            }
            catch (Exception)
            {
                failure = Failure.MissingFrame;
                return false;
            }

            try
            {
                int offset = 0;
                if (frozen[offset++] != Opcode)
                {
                    failure = Failure.UnknownOpcode;
                    return false;
                }
                if (frozen[offset++] != SchemaVersion)
                {
                    failure = Failure.UnknownVersion;
                    return false;
                }
                var kind = (NativeBootstrapEnrollmentKind)frozen[offset++];
                if (!IsKnownKind(kind))
                {
                    failure = Failure.UnknownKind;
                    return false;
                }

                Guid requestId = ReadCanonicalGuid(frozen, ref offset);
                ulong lobbyId = ReadUInt64(frozen, ref offset);
                ulong hostSteamId = ReadUInt64(frozen, ref offset);
                ulong sessionEpoch = ReadUInt64(frozen, ref offset);
                ulong worldGenerationId = ReadUInt64(frozen, ref offset);
                ulong loadId = ReadUInt64(frozen, ref offset);
                ulong entrantSteamId = ReadUInt64(frozen, ref offset);
                Guid bootstrapId = ReadCanonicalGuid(frozen, ref offset);
                CampaignRevisionReference h1Reference = ReadReference(frozen, ref offset);
                if (!IsValidCommon(kind, requestId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, entrantSteamId, bootstrapId,
                        h1Reference))
                {
                    failure = Failure.InvalidCommonIdentity;
                    return false;
                }

                ulong[] roster = null;
                float x = 0f, y = 0f, z = 0f;
                byte[] body = null;
                byte[] bodyDigest = null;
                CampaignRevisionReference h2Reference = null;
                NativeBootstrapEnrollmentRefusal refusal =
                    default(NativeBootstrapEnrollmentRefusal);
                byte[] claim = null;
                byte decision = 0;
                CampaignRevisionReference decidedHead = null;
                switch (ShapeOf(kind))
                {
                    case NativeBootstrapEnrollmentKind.Prepare:
                        int count = ReadByte(frozen, ref offset);
                        if (count < MinimumRosterCount || count > MaximumRosterCount)
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        roster = new ulong[count];
                        for (int i = 0; i < count; i++)
                            roster[i] = ReadUInt64(frozen, ref offset);
                        x = ReadSingle(frozen, ref offset);
                        y = ReadSingle(frozen, ref offset);
                        z = ReadSingle(frozen, ref offset);
                        break;
                    case NativeBootstrapEnrollmentKind.Profile:
                        ushort format = ReadUInt16(frozen, ref offset);
                        uint bodyLength = ReadUInt32(frozen, ref offset);
                        if (!IsAcceptedProfileFormat(format) || bodyLength == 0 ||
                            bodyLength > MaximumProfileBodyBytes ||
                            (ulong)offset + bodyLength > (ulong)frozen.Length)
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        body = ReadFixed(frozen, ref offset, (int)bodyLength);
                        bodyDigest = ReadFixed(frozen, ref offset, DigestBytes);
                        break;
                    case NativeBootstrapEnrollmentKind.Published:
                        h2Reference = ReadReference(frozen, ref offset);
                        break;
                    case NativeBootstrapEnrollmentKind.Refusal:
                        refusal = (NativeBootstrapEnrollmentRefusal)ReadByte(frozen, ref offset);
                        break;
                    case NativeBootstrapEnrollmentKind.NewcomerClaim:
                        byte claimPresence = ReadByte(frozen, ref offset);
                        if (claimPresence > 1)
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        if (claimPresence == 1)
                        {
                            claim = ReadFixed(frozen, ref offset, ReturningClaimBytes);
                            if (!IsValidReturningClaim(claim))
                            {
                                failure = Failure.InvalidField;
                                return false;
                            }
                        }
                        break;
                    case NativeBootstrapEnrollmentKind.NewcomerDecision:
                        decision = ReadByte(frozen, ref offset);
                        byte headPresence = ReadByte(frozen, ref offset);
                        if (decision < 1 || decision > 4 || headPresence > 1 ||
                            (decision >= 3) != (headPresence == 0))
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        if (headPresence == 1)
                            decidedHead = ReadReference(frozen, ref offset);
                        break;
                }

                if (offset != frozen.Length)
                {
                    failure = Failure.TrailingData;
                    return false;
                }
                frame = Frame.CreateValidatedDecoded(kind, requestId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    entrantSteamId, bootstrapId, h1Reference, roster, x, y, z, body,
                    bodyDigest, h2Reference, refusal, claim, decision, decidedHead);
                if (frame == null)
                {
                    failure = Failure.InvalidField;
                    return false;
                }
                failure = Failure.None;
                return true;
            }
            catch (EndOfStreamException)
            {
                frame = null;
                failure = Failure.Truncated;
                return false;
            }
            catch (Exception)
            {
                frame = null;
                failure = Failure.InvalidField;
                return false;
            }
        }

        internal static bool TryEncode(Frame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame == null || !IsValidCommon(frame.Kind, frame.RequestId, frame.LobbyId,
                    frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                    frame.LoadId, frame.EntrantSteamId, frame.BootstrapId,
                    frame.H1Reference))
                return false;
            ulong[] roster = frame.CopyRoster();
            byte[] body = frame.CopyBody();
            byte[] bodyDigest = frame.CopyBodyDigest();
            if (!ValidateBody(frame.Kind, frame.HostSteamId, frame.EntrantSteamId,
                    frame.H1Reference, roster, frame.X, frame.Y, frame.Z, body,
                    bodyDigest, frame.H2Reference, frame.Refusal,
                    frame.CopyClaimBytes(), frame.Decision, frame.DecidedHead) ||
                !CampaignLineageCodec.TryEncodeReference(frame.H1Reference,
                    out byte[] h1Bytes, out _))
                return false;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Opcode);
                    writer.Write(SchemaVersion);
                    writer.Write((byte)frame.Kind);
                    WriteCanonicalGuid(writer, frame.RequestId);
                    writer.Write(frame.LobbyId);
                    writer.Write(frame.HostSteamId);
                    writer.Write(frame.SessionEpoch);
                    writer.Write(frame.WorldGenerationId);
                    writer.Write(frame.LoadId);
                    writer.Write(frame.EntrantSteamId);
                    WriteCanonicalGuid(writer, frame.BootstrapId);
                    writer.Write(h1Bytes);
                    switch (ShapeOf(frame.Kind))
                    {
                        case NativeBootstrapEnrollmentKind.Prepare:
                            writer.Write((byte)roster.Length);
                            for (int i = 0; i < roster.Length; i++) writer.Write(roster[i]);
                            writer.Write(frame.X);
                            writer.Write(frame.Y);
                            writer.Write(frame.Z);
                            break;
                        case NativeBootstrapEnrollmentKind.Profile:
                            writer.Write(ProfileFormatVersion);
                            writer.Write((uint)body.Length);
                            writer.Write(body);
                            writer.Write(bodyDigest);
                            break;
                        case NativeBootstrapEnrollmentKind.Published:
                            if (!CampaignLineageCodec.TryEncodeReference(frame.H2Reference,
                                    out byte[] h2Bytes, out _)) return false;
                            writer.Write(h2Bytes);
                            break;
                        case NativeBootstrapEnrollmentKind.Refusal:
                            writer.Write((byte)frame.Refusal);
                            break;
                        case NativeBootstrapEnrollmentKind.NewcomerClaim:
                            byte[] claim = frame.CopyClaimBytes();
                            writer.Write(claim == null ? (byte)0 : (byte)1);
                            if (claim != null) writer.Write(claim);
                            break;
                        case NativeBootstrapEnrollmentKind.NewcomerDecision:
                            writer.Write(frame.Decision);
                            writer.Write(frame.DecidedHead == null ? (byte)0 : (byte)1);
                            if (frame.DecidedHead != null)
                            {
                                if (!CampaignLineageCodec.TryEncodeReference(
                                        frame.DecidedHead, out byte[] headBytes, out _))
                                    return false;
                                writer.Write(headBytes);
                            }
                            break;
                        default:
                            return false;
                    }
                    writer.Flush();
                    if (stream.Length > MaximumFrameBytes) return false;
                    bytes = stream.ToArray();
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool ValidateBody(NativeBootstrapEnrollmentKind kind,
            ulong hostSteamId, ulong entrantSteamId,
            CampaignRevisionReference h1Reference, ulong[] roster, float x, float y,
            float z, byte[] body, byte[] bodyDigest,
            CampaignRevisionReference h2Reference,
            NativeBootstrapEnrollmentRefusal refusal, byte[] claim = null,
            byte decision = 0, CampaignRevisionReference decidedHead = null)
        {
            switch (ShapeOf(kind))
            {
                case NativeBootstrapEnrollmentKind.Prepare:
                    return body == null && bodyDigest == null && h2Reference == null &&
                        refusal == default(NativeBootstrapEnrollmentRefusal) &&
                        IsValidRoster(roster, hostSteamId, entrantSteamId) &&
                        IsPosition(x) && IsPosition(y) && IsPosition(z);
                case NativeBootstrapEnrollmentKind.Profile:
                    return roster == null && h2Reference == null &&
                        refusal == default(NativeBootstrapEnrollmentRefusal) &&
                        ZeroBits(x) && ZeroBits(y) && ZeroBits(z) &&
                        body != null && body.Length > 0 &&
                        body.Length <= MaximumProfileBodyBytes &&
                        bodyDigest != null && bodyDigest.Length == DigestBytes &&
                        DigestEquals(Hash(body), bodyDigest);
                case NativeBootstrapEnrollmentKind.Published:
                    return roster == null && body == null && bodyDigest == null &&
                        refusal == default(NativeBootstrapEnrollmentRefusal) &&
                        ZeroBits(x) && ZeroBits(y) && ZeroBits(z) &&
                        h2Reference != null &&
                        h2Reference.CampaignId == h1Reference.CampaignId &&
                        h2Reference.Revision == h1Reference.Revision + 1UL;
                case NativeBootstrapEnrollmentKind.Refusal:
                    return roster == null && body == null && bodyDigest == null &&
                        h2Reference == null &&
                        ZeroBits(x) && ZeroBits(y) && ZeroBits(z) &&
                        (byte)refusal >= (byte)NativeBootstrapEnrollmentRefusal.AttemptRetired &&
                        (byte)refusal <= (byte)NativeBootstrapEnrollmentRefusal.DefaultPositionMismatch;
                case NativeBootstrapEnrollmentKind.NewcomerClaim:
                    return roster == null && body == null && bodyDigest == null &&
                        h2Reference == null &&
                        refusal == default(NativeBootstrapEnrollmentRefusal) &&
                        ZeroBits(x) && ZeroBits(y) && ZeroBits(z) &&
                        (claim == null || (claim.Length == ReturningClaimBytes &&
                            IsValidReturningClaim(claim))) &&
                        decision == 0 && decidedHead == null;
                case NativeBootstrapEnrollmentKind.NewcomerDecision:
                    return roster == null && body == null && bodyDigest == null &&
                        h2Reference == null &&
                        refusal == default(NativeBootstrapEnrollmentRefusal) &&
                        ZeroBits(x) && ZeroBits(y) && ZeroBits(z) && claim == null &&
                        decision >= 1 && decision <= 4 &&
                        (decision >= 3
                            ? decidedHead == null
                            : decidedHead != null && decidedHead.Equals(h1Reference));
                default:
                    return false;
            }
        }

        private static bool IsValidRoster(ulong[] roster, ulong hostSteamId,
            ulong entrantSteamId)
        {
            if (roster == null || roster.Length < MinimumRosterCount ||
                roster.Length > MaximumRosterCount) return false;
            bool host = false;
            bool entrant = false;
            for (int i = 0; i < roster.Length; i++)
            {
                if (roster[i] == 0UL || i > 0 && roster[i] <= roster[i - 1]) return false;
                host |= roster[i] == hostSteamId;
                entrant |= roster[i] == entrantSteamId;
            }
            return host && entrant;
        }

        /// <summary>
        /// A bootstrap frame's base is the revision-1 H1. A newcomer frame's base
        /// is a playable campaign head, revision 2 or later, that still has a
        /// next revision.
        /// </summary>
        private static bool IsValidCommon(NativeBootstrapEnrollmentKind kind,
            Guid requestId, ulong lobbyId,
            ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
            ulong loadId, ulong entrantSteamId, Guid bootstrapId,
            CampaignRevisionReference h1Reference)
            => IsKnownKind(kind) &&
               requestId != Guid.Empty && lobbyId != 0UL && hostSteamId != 0UL &&
               sessionEpoch != 0UL && worldGenerationId != 0UL && loadId != 0UL &&
               entrantSteamId != 0UL && entrantSteamId != hostSteamId &&
               bootstrapId != Guid.Empty && bootstrapId != requestId &&
               h1Reference != null &&
               (IsNewcomerKind(kind)
                   ? h1Reference.Revision >= 2UL && h1Reference.Revision != ulong.MaxValue
                   : h1Reference.Revision == 1UL);

        /// <summary>
        /// Structural validation of the optional 105-byte returning-peer claim.
        /// The authenticated exchange decides the lineage; the enrollment frame
        /// only proves the carried payload is the exact bounded shape and has
        /// no absent/zero identity field.
        /// </summary>
        private static bool IsValidReturningClaim(byte[] claim)
        {
            if (claim == null || claim.Length != ReturningClaimBytes || claim[0] != 1)
                return false;
            var campaign = new byte[16];
            Buffer.BlockCopy(claim, 1, campaign, 0, campaign.Length);
            if (new Guid(campaign) == Guid.Empty) return false;
            if (BitConverter.ToUInt64(claim, 17) == 0UL) return false;
            bool headHash = false;
            for (int i = 25; i < 57; i++) headHash |= claim[i] != 0;
            if (!headHash) return false;
            if (BitConverter.ToUInt64(claim, 57) == 0UL) return false;
            if (BitConverter.ToUInt64(claim, 65) == 0UL) return false;
            bool digest = false;
            for (int i = 73; i < ReturningClaimBytes; i++) digest |= claim[i] != 0;
            return digest;
        }

        private static bool IsKnownKind(NativeBootstrapEnrollmentKind kind)
            => (byte)kind >= (byte)NativeBootstrapEnrollmentKind.Prepare &&
               (byte)kind <= (byte)NativeBootstrapEnrollmentKind.NewcomerDecision;

        /// <summary>True for the newcomer kinds 5-10.</summary>
        internal static bool IsNewcomerKind(NativeBootstrapEnrollmentKind kind)
            => (byte)kind >= (byte)NativeBootstrapEnrollmentKind.NewcomerPrepare &&
               (byte)kind <= (byte)NativeBootstrapEnrollmentKind.NewcomerDecision;

        /// <summary>
        /// The bootstrap kind whose layout and body rules a kind uses: a
        /// newcomer kind maps to the kind four below it.
        /// </summary>
        internal static NativeBootstrapEnrollmentKind ShapeOf(NativeBootstrapEnrollmentKind kind)
            => kind == NativeBootstrapEnrollmentKind.NewcomerClaim ||
               kind == NativeBootstrapEnrollmentKind.NewcomerDecision
                ? kind
                : IsNewcomerKind(kind)
                    ? (NativeBootstrapEnrollmentKind)((byte)kind - 4)
                    : kind;

        private static bool IsPosition(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) &&
            Math.Abs(value) <= MaximumPositionMagnitude;

        private static bool ZeroBits(float value) =>
            BitConverter.ToInt32(BitConverter.GetBytes(value), 0) == 0;

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static bool DigestEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != DigestBytes ||
                right.Length != DigestBytes) return false;
            int difference = 0;
            for (int i = 0; i < DigestBytes; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static CampaignRevisionReference ReadReference(byte[] bytes, ref int offset)
        {
            byte[] encoded = ReadFixed(bytes, ref offset, CampaignLineageCodec.ReferenceSize);
            return CampaignLineageCodec.TryDecodeReference(encoded,
                out CampaignRevisionReference reference, out _) ? reference : null;
        }

        private static byte[] ReadFixed(byte[] bytes, ref int offset, int length)
        {
            if (length < 0 || offset < 0 || offset > bytes.Length - length)
                throw new EndOfStreamException();
            byte[] value = new byte[length];
            Buffer.BlockCopy(bytes, offset, value, 0, length);
            offset += length;
            return value;
        }

        private static byte ReadByte(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset >= bytes.Length) throw new EndOfStreamException();
            return bytes[offset++];
        }

        private static ushort ReadUInt16(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 2) throw new EndOfStreamException();
            ushort value = (ushort)(bytes[offset] | bytes[offset + 1] << 8);
            offset += 2;
            return value;
        }

        private static uint ReadUInt32(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 4) throw new EndOfStreamException();
            uint value = (uint)bytes[offset] | (uint)bytes[offset + 1] << 8 |
                (uint)bytes[offset + 2] << 16 | (uint)bytes[offset + 3] << 24;
            offset += 4;
            return value;
        }

        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 8) throw new EndOfStreamException();
            ulong value = 0;
            for (int index = 0; index < 8; index++)
                value |= (ulong)bytes[offset + index] << (index * 8);
            offset += 8;
            return value;
        }

        private static float ReadSingle(byte[] bytes, ref int offset)
        {
            uint raw = ReadUInt32(bytes, ref offset);
            return BitConverter.ToSingle(BitConverter.GetBytes(raw), 0);
        }

        private static Guid ReadCanonicalGuid(byte[] bytes, ref int offset)
        {
            byte[] value = ReadFixed(bytes, ref offset, 16);
            Array.Reverse(value, 0, 4);
            Array.Reverse(value, 4, 2);
            Array.Reverse(value, 6, 2);
            return new Guid(value);
        }

        private static void WriteCanonicalGuid(BinaryWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            writer.Write(bytes);
        }
    }
}
