using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// One station lease request as the host command route carries it. It is
    /// the slim form of the live lease frame (decision W, Q5): the station's
    /// canonical unique ID, the object ID and position the live lane validates,
    /// the craft ID and the intent. The live frame's custom tag is not carried,
    /// because the route decides on the station, not on its label.
    /// </summary>
    internal struct CraftLeaseRequest
    {
        internal long UniqueId;
        internal string ObjId;
        internal float PosX;
        internal float PosY;
        internal float PosZ;
        internal string CraftId;
        internal byte Intent;
    }

    /// <summary>How a station source answers one lease request.</summary>
    internal enum CraftLeaseStationStatus : byte
    {
        /// <summary>The station cannot be read now. The route answers Indeterminate.</summary>
        Unreadable = 0,
        /// <summary>The station does not resolve. The route answers invalid station (code 2).</summary>
        Unresolved = 1,
        /// <summary>The live lane decided the request: a verdict and the revision it gave.</summary>
        Decided = 2
    }

    /// <summary>The station source's answer to one request: its status, and when decided, the verdict and revision.</summary>
    internal struct CraftLeaseStationAnswer
    {
        internal CraftLeaseStationStatus Status;
        internal CraftLeaseVerdict Verdict;
        internal uint Revision;

        /// <summary>An answer that carries no decision: the station is unreadable or does not resolve.</summary>
        internal static CraftLeaseStationAnswer Of(CraftLeaseStationStatus status)
        {
            var answer = default(CraftLeaseStationAnswer);
            answer.Status = status;
            return answer;
        }

        /// <summary>An answer that decided the request: the verdict and the revision the lane gave.</summary>
        internal static CraftLeaseStationAnswer Decided(CraftLeaseVerdict verdict, uint revision)
        {
            var answer = default(CraftLeaseStationAnswer);
            answer.Status = CraftLeaseStationStatus.Decided;
            answer.Verdict = verdict;
            answer.Revision = revision;
            return answer;
        }
    }

    /// <summary>
    /// The host's station source for the route. Decide reads the station and
    /// decides the request with the live lane's own rules, and a
    /// grant is written to the live lease table by that lane, under its gates
    /// and with its revision allocator. Production supplies the live reader;
    /// without one every request is Unreadable.
    /// </summary>
    internal interface ICraftLeaseStations
    {
        /// <summary>Decide one request for the authenticated requester, writing a grant through the live lane.</summary>
        CraftLeaseStationAnswer Decide(ulong requesterSteamId, CraftLeaseRequest request);
    }

    /// <summary>
    /// The station source used when no live reader is supplied. It reads
    /// nothing and records nothing, so the route answers every request
    /// Indeterminate and changes no state.
    /// </summary>
    internal static class CraftLeaseStations
    {
        internal static readonly ICraftLeaseStations Unavailable = new UnavailableStations();

        private sealed class UnavailableStations : ICraftLeaseStations
        {
            public CraftLeaseStationAnswer Decide(ulong requesterSteamId, CraftLeaseRequest request)
            {
                return CraftLeaseStationAnswer.Of(CraftLeaseStationStatus.Unreadable);
            }
        }
    }

    /// <summary>
    /// The typed route for the first station lease, craft.station:lease:v1
    /// (decision W, Q5, Q6, Q7). It is the first catalog route that requires a
    /// semantic intent ID, and the intent is session-only: the intent ledger
    /// keeps it for the session epoch, and the composition's end releases it.
    ///
    /// The dispatcher checks the sender, the session, the route, the payload,
    /// the intent and the trigger, and the receipt gate checks the heads. This handler
    /// asks the station source to decide the request (it reads the station and
    /// asks <see cref="CraftLeaseDecision"/> for the verdict) and reports the verdict.
    /// It holds no writer, so a grant here is a receipt, not a hold: CraftSync's own lane
    /// stays the only authority that grants a station (decision H1). The route is decision-only. Its lane stays
    /// feature-local. The receipt is a commit
    /// with the no-mutation scope; a refusal is a deterministic rejection.
    ///
    /// The allocator the decision gets does not commit. It names the next
    /// revision after the station's current one and writes nothing, so the
    /// live identity table never advances from a route answer.
    /// </summary>
    internal sealed class CraftLeaseCommandHandler : IHostCommandHandler
    {
        public const string StationLeaseToken = "craft.station:lease:v1";

        /// <summary>The unique ID (i64), the intent (u8), the position (three f32) before the two strings.</summary>
        public const int FixedPayloadBytes = 8 + 1 + 12;

        /// <summary>The longest object ID or craft ID, in UTF-8 bytes.</summary>
        public const int MaximumIdBytes = 256;

        /// <summary>The route's own payload bound, read by the registry: two length bytes each, then the bounded IDs.</summary>
        public const int PayloadBound = FixedPayloadBytes + 2 + MaximumIdBytes + 2 + MaximumIdBytes;

        /// <summary>Intent values, as the live lane names them (CraftSync.Settlement.cs).</summary>
        public const byte IntentWork = 0;
        public const byte IntentCancel = 1;

        /// <summary>The verdict (u8) and the station's current revision (u32).</summary>
        public const int ResultBytes = 1 + 4;
        /// <summary>Result code of a request whose station does not resolve (the live lane's "invalid station or craft").</summary>
        public const byte InvalidStationCode = 2;
        /// <summary>
        /// Result code 7, "held, not decided": a request held for the item hold
        /// that passed its deadline, overflowed the queue or was released. It is
        /// answered by the composition, never by the dispatcher, and its revision is zero.
        /// </summary>
        public const byte NotDecidedCode = 7;

        private const string ProducerDomain = "gkcoop.host-command.craft-station-lease.v1\0";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly ICraftLeaseStations stations;

        internal CraftLeaseCommandHandler(ICraftLeaseStations stations)
        {
            this.stations = stations ?? throw new ArgumentNullException(nameof(stations));
        }

        public string HandlerToken => StationLeaseToken;

        public int MaximumPayloadBytes => PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        /// <summary>
        /// The canonical payload: the unique ID (i64, above zero), the intent
        /// (0 work or 1 cancel), the position as three finite f32 values, then
        /// the object ID and the craft ID, each a two-byte length and strict
        /// UTF-8. The object ID has one to 256 bytes and the craft ID none to
        /// 256. Integers and floats are little-endian. A value has one encoding.
        /// </summary>
        public static bool TryEncodePayload(CraftLeaseRequest request, out byte[] payload)
        {
            payload = null;
            if (request.UniqueId <= 0L || !IsValidIntent(request.Intent) ||
                !IsFinite(request.PosX) || !IsFinite(request.PosY) || !IsFinite(request.PosZ) ||
                request.ObjId == null || request.CraftId == null)
                return false;

            int objBytes;
            int craftBytes;
            try
            {
                objBytes = StrictUtf8.GetByteCount(request.ObjId);
                craftBytes = StrictUtf8.GetByteCount(request.CraftId);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (objBytes < 1 || objBytes > MaximumIdBytes || craftBytes > MaximumIdBytes)
                return false;

            var bytes = new byte[FixedPayloadBytes + 2 + objBytes + 2 + craftBytes];
            int position = 0;
            WriteInt64(bytes, ref position, request.UniqueId);
            bytes[position++] = request.Intent;
            WriteSingle(bytes, ref position, request.PosX);
            WriteSingle(bytes, ref position, request.PosY);
            WriteSingle(bytes, ref position, request.PosZ);
            WriteUInt16(bytes, ref position, objBytes);
            position += StrictUtf8.GetBytes(request.ObjId, 0, request.ObjId.Length, bytes, position);
            WriteUInt16(bytes, ref position, craftBytes);
            position += StrictUtf8.GetBytes(request.CraftId, 0, request.CraftId.Length, bytes, position);
            payload = bytes;
            return true;
        }

        /// <summary>
        /// Reads a payload, or refuses it whole: a short or long input, a
        /// non-positive unique ID, an unknown intent, a non-finite position, an
        /// empty or oversized ID and invalid UTF-8 are each a refusal.
        /// </summary>
        public static bool TryDecodePayload(byte[] payload, out CraftLeaseRequest request)
        {
            request = default(CraftLeaseRequest);
            if (payload == null || payload.Length < FixedPayloadBytes + 2 + 2 ||
                payload.Length > PayloadBound)
                return false;

            int position = 0;
            long uniqueId = ReadInt64(payload, ref position);
            byte intent = payload[position++];
            float x = ReadSingle(payload, ref position);
            float y = ReadSingle(payload, ref position);
            float z = ReadSingle(payload, ref position);
            if (uniqueId <= 0L || !IsValidIntent(intent) || !IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return false;

            if (!TryReadId(payload, ref position, 1, out string objId) ||
                !TryReadId(payload, ref position, 0, out string craftId) ||
                position != payload.Length)
                return false;

            request = new CraftLeaseRequest
            {
                UniqueId = uniqueId,
                ObjId = objId,
                PosX = x,
                PosY = y,
                PosZ = z,
                CraftId = craftId,
                Intent = intent
            };
            return true;
        }

        /// <summary>
        /// The trigger identity of a payload: a SHA-256 over the producer
        /// domain, the route token and the canonical bytes. The dispatcher
        /// compares the trigger a frame carries with this derivation, so a
        /// payload cannot be sent under another route's identity.
        /// </summary>
        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return TryDeriveTrigger(canonicalPayload, out expected);
        }

        /// <summary>The trigger identity of a canonical payload, without a handler instance (the client derives it to send).</summary>
        public static bool TryDeriveTrigger(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out CraftLeaseRequest _))
                return false;

            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(StationLeaseToken);
            var tuple = new byte[domain.Length + token.Length + 1 + canonicalPayload.Length];
            int position = 0;
            Buffer.BlockCopy(domain, 0, tuple, position, domain.Length);
            position += domain.Length;
            Buffer.BlockCopy(token, 0, tuple, position, token.Length);
            position += token.Length;
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, canonicalPayload.Length);

            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);

            return ActorOperationTriggerIdentity.TryCreate(
                StationLeaseToken,
                digest,
                out expected,
                out ActorOperationFailure _);
        }

        /// <summary>
        /// Asks the station source to decide the request and reports the verdict it returns.
        /// The station must be the one the request names, or the command is
        /// Indeterminate. A grant is a no-mutation commit; any refusal, and an
        /// exhausted revision space, is a deterministic rejection. Nothing is
        /// written to the live lease table.
        /// </summary>
        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !TryDecodePayload(canonicalPayload, out CraftLeaseRequest request))
                return null;

            CraftLeaseStationAnswer answer = stations.Decide(context.AuthenticatedActorSteamId, request);
            CraftLeaseVerdict verdict;
            uint revision;
            switch (answer.Status)
            {
                case CraftLeaseStationStatus.Decided:
                    verdict = answer.Verdict;
                    revision = answer.Revision;
                    break;
                case CraftLeaseStationStatus.Unresolved:
                    // The live lane's answer for a station that does not resolve (decision AK).
                    verdict = CraftLeaseVerdict.InvalidStation;
                    revision = 0U;
                    break;
                default:
                    return null;
            }

            byte[] result = EncodeAnswer(GetResultCode(verdict), revision);
            bool created = verdict == CraftLeaseVerdict.Granted
                ? ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                    context.ExpectedCampaignRevision,
                    context.ExpectedCharacterRevision,
                    result,
                    out ActorOperationTerminalResult terminal)
                : ActorOperationTerminalResult.TryCreateDeterministicRejection(
                    context.ExpectedCampaignRevision,
                    context.ExpectedCharacterRevision,
                    result,
                    out terminal);
            return created ? terminal : null;
        }

        /// <summary>
        /// The result code of a verdict on the wire: 1 granted, 2 invalid
        /// station, 3 foreign cancel, 4 state pending, 5 in use, 6 identity
        /// exhausted. Zero is not a code.
        /// </summary>
        public static byte GetResultCode(CraftLeaseVerdict verdict)
        {
            switch (verdict)
            {
                case CraftLeaseVerdict.Granted:
                    return 1;
                case CraftLeaseVerdict.InvalidStation:
                    return 2;
                case CraftLeaseVerdict.ForeignCancel:
                    return 3;
                case CraftLeaseVerdict.StatePending:
                    return 4;
                case CraftLeaseVerdict.InUse:
                    return 5;
                case CraftLeaseVerdict.IdentityExhausted:
                    return 6;
                default:
                    return 0;
            }
        }

        /// <summary>The five-byte canonical answer: the result code (u8) and the revision (u32, little-endian).</summary>
        internal static byte[] EncodeAnswer(byte code, uint revision)
        {
            var bytes = new byte[ResultBytes];
            bytes[0] = code;
            BitConverter.GetBytes(revision).CopyTo(bytes, 1);
            return bytes;
        }

        /// <summary>Reads a canonical answer back: its code and revision. False for any other length.</summary>
        internal static bool TryDecodeAnswer(byte[] canonicalResult, out byte code, out uint revision)
        {
            code = 0;
            revision = 0U;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes)
                return false;
            code = canonicalResult[0];
            revision = BitConverter.ToUInt32(canonicalResult, 1);
            return true;
        }

        private static bool IsValidIntent(byte intent)
        {
            return intent == IntentWork || intent == IntentCancel;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        /// <summary>
        /// Reads one length-prefixed string. A zero minimum allows an empty
        /// craft ID; the object ID needs at least one byte.
        /// </summary>
        private static bool TryReadId(byte[] payload, ref int position, int minimumBytes, out string value)
        {
            value = null;
            if (position + 2 > payload.Length)
                return false;
            int length = payload[position] | (payload[position + 1] << 8);
            position += 2;
            if (length < minimumBytes || length > MaximumIdBytes || position + length > payload.Length)
                return false;
            try
            {
                value = StrictUtf8.GetString(payload, position, length);
            }
            catch (ArgumentException)
            {
                return false;
            }

            position += length;
            return true;
        }

        private static void WriteUInt16(byte[] bytes, ref int position, int value)
        {
            bytes[position++] = (byte)(value & 0xff);
            bytes[position++] = (byte)((value >> 8) & 0xff);
        }

        private static void WriteUInt32(byte[] bytes, ref int position, uint value)
        {
            for (int shift = 0; shift < 32; shift += 8)
                bytes[position++] = (byte)((value >> shift) & 0xff);
        }

        private static void WriteInt64(byte[] bytes, ref int position, long value)
        {
            ulong bits = unchecked((ulong)value);
            for (int shift = 0; shift < 64; shift += 8)
                bytes[position++] = (byte)((bits >> shift) & 0xff);
        }

        private static long ReadInt64(byte[] bytes, ref int position)
        {
            ulong bits = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                bits |= (ulong)bytes[position++] << shift;
            return unchecked((long)bits);
        }

        private static void WriteSingle(byte[] bytes, ref int position, float value)
        {
            byte[] raw = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(raw);
            Buffer.BlockCopy(raw, 0, bytes, position, 4);
            position += 4;
        }

        private static float ReadSingle(byte[] bytes, ref int position)
        {
            byte[] raw = new byte[4];
            Buffer.BlockCopy(bytes, position, raw, 0, 4);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(raw);
            position += 4;
            return BitConverter.ToSingle(raw, 0);
        }
    }
}
