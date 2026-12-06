using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The three native calls a member no longer runs locally: the script
    /// function <c>BlackList</c> (<c>GameLogics.AddToBlackList</c>),
    /// <c>ForceExecute</c> and <c>ForceExecuteCond</c>. Zero is not a kind.
    /// </summary>
    internal enum GameLogicsRequestKind : byte
    {
        None = 0,
        BlackList = 1,
        ForceExecute = 2,
        ForceExecuteCond = 3
    }

    /// <summary>
    /// The wire form of <c>gamelogics.request:v1</c>. One route carries all
    /// three kinds: they share one target (a logic identifier of the host's
    /// <c>GameLogics</c>), one validation and one apply path, so one kind
    /// byte is smaller than three routes that would repeat each other. The
    /// answer is one byte. The codec is pure, so the portable suites can pin
    /// it without the host composition.
    /// </summary>
    internal static class GameLogicsRequestCodec
    {
        public const string RequestToken = "gamelogics.request:v1";

        /// <summary>The answer of an applied request. Refusals use other codes.</summary>
        public const byte AppliedCode = 1;

        /// <summary>The answer of a request that names no logic in the host's table.</summary>
        public const byte UnknownLogicCode = 2;

        public const int MaximumLogicIdBytes = 128;

        /// <summary>A payload: the kind, the identifier length, and the identifier.</summary>
        public const int PayloadBound = 1 + 2 + MaximumLogicIdBytes;

        public const int ResultBytes = 1;

        private const string ProducerDomain = "gkcoop.host-command.gamelogics-request.v1\0";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Whether an identifier can name a logic: non-empty, bounded UTF-8, no NUL.</summary>
        public static bool IsBoundedLogicId(string logicId)
        {
            if (string.IsNullOrEmpty(logicId) || logicId.IndexOf('\0') >= 0)
                return false;
            try
            {
                return StrictUtf8.GetByteCount(logicId) <= MaximumLogicIdBytes;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        public static bool TryEncodePayload(GameLogicsRequestKind kind, string logicId, out byte[] payload)
        {
            payload = null;
            if (!IsKnownKind(kind) || !IsBoundedLogicId(logicId))
                return false;

            int idBytes = StrictUtf8.GetByteCount(logicId);
            var result = new byte[3 + idBytes];
            result[0] = (byte)kind;
            result[1] = (byte)(idBytes & 0xff);
            result[2] = (byte)((idBytes >> 8) & 0xff);
            StrictUtf8.GetBytes(logicId, 0, logicId.Length, result, 3);
            payload = result;
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out GameLogicsRequestKind kind, out string logicId)
        {
            kind = GameLogicsRequestKind.None;
            logicId = null;
            if (payload == null || payload.Length < 4 || payload.Length > PayloadBound)
                return false;

            var candidate = (GameLogicsRequestKind)payload[0];
            int idBytes = payload[1] | (payload[2] << 8);
            if (!IsKnownKind(candidate) || idBytes < 1 || idBytes > MaximumLogicIdBytes ||
                3 + idBytes != payload.Length)
                return false;

            try
            {
                logicId = StrictUtf8.GetString(payload, 3, idBytes);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (!IsBoundedLogicId(logicId))
                return false;

            kind = candidate;
            return true;
        }

        public static bool TryDeriveTrigger(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out GameLogicsRequestKind _, out string _))
                return false;

            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(RequestToken);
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

            return ActorOperationTriggerIdentity.TryCreate(RequestToken, digest, out expected,
                out ActorOperationFailure _);
        }

        /// <summary>The answer code of a canonical result, or false when the result is not one.</summary>
        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes)
                return false;
            code = canonicalResult[0];
            return code != 0;
        }

        private static bool IsKnownKind(GameLogicsRequestKind kind)
        {
            return kind == GameLogicsRequestKind.BlackList ||
                kind == GameLogicsRequestKind.ForceExecute ||
                kind == GameLogicsRequestKind.ForceExecuteCond;
        }
    }

    /// <summary>
    /// Which peers hand the three native calls to the host. A member of an
    /// online session with sync enabled does; the host, offline play and any
    /// state without such a session keep the native call.
    /// </summary>
    internal static class GameLogicsRequestPolicy
    {
        internal static bool RoutesToHost(bool online, bool syncEnabled, bool host)
        {
            return online && syncEnabled && !host;
        }
    }

    /// <summary>
    /// The member's side of a routed call, kept apart from the game so the
    /// rule can be tested. A routed call never runs locally: it returns
    /// false, which is "not applied here", and sends at most one request with
    /// a fresh intent. A payload that cannot be encoded sends nothing and still
    /// does not run locally.
    /// </summary>
    internal static class GameLogicsRequestMemberPath
    {
        /// <summary>
        /// Hands one call to the host. Returns the value the native call
        /// returns on a member, which is always false. <paramref name="send"/>
        /// is called at most once, with the payload and a fresh intent, and
        /// its result is returned in <paramref name="sent"/>.
        /// </summary>
        internal static bool HandOff(
            GameLogicsRequestKind kind,
            string logicId,
            Func<byte[]> freshIntent,
            Func<byte[], byte[], bool> send,
            out bool sent)
        {
            sent = false;
            if (freshIntent == null || send == null ||
                !GameLogicsRequestCodec.TryEncodePayload(kind, logicId, out byte[] payload))
                return false;

            sent = send(payload, freshIntent());
            return false;
        }
    }
}
