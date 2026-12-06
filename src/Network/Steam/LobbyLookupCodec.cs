using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The pre-lobby LobbyRequest and LobbyInfo frames of a Steam Rich Presence
    /// join. A request carries its lookup's request ID. The reply keeps every
    /// earlier field in place and echoes that ID last, so an older client that
    /// ignores the trailing bytes still reads the versions it checks. An empty
    /// request is an older client's; it is answered with request ID zero, which
    /// no current lookup uses. Fields a newer build appends after the request ID
    /// are ignored the same way, so its versions can still be read and named.
    /// </summary>
    internal static class LobbyLookupCodec
    {
        internal const int RequestIdBytes = sizeof(ulong);

        internal static byte[] WriteRequest(ulong requestId)
        {
            if (requestId == 0UL) return null;
            using (var writer = new MsgWriter(Op.LobbyRequest, 1 + RequestIdBytes))
            {
                writer.Write(requestId);
                return writer.ToArray();
            }
        }

        /// <summary>
        /// Reads a request after its opcode. An empty request is an older
        /// client's and yields request ID zero. Otherwise the request starts with
        /// one nonzero request ID, and whatever a newer client appends after it is
        /// ignored; a shorter payload or an ID of zero is refused.
        /// </summary>
        internal static bool TryReadRequest(ref MsgReader reader, out ulong requestId)
        {
            requestId = 0UL;
            try
            {
                if (reader.Remaining == 0) return true;
                if (reader.Remaining < RequestIdBytes) return false;
                requestId = reader.ReadUInt64();
                if (requestId != 0UL) return true;
            }
            catch (Exception)
            {
            }
            requestId = 0UL;
            return false;
        }

        internal static byte[] WriteInfo(ulong lobbyId, string hostName, string dlcRequirements,
            string modVersion, string protocolRevision, string gameBuild, string authorityConfig,
            ulong requestId)
        {
            using (var writer = new MsgWriter(Op.LobbyInfo))
            {
                writer.Write(lobbyId);
                writer.Write(hostName);
                writer.Write(dlcRequirements);
                writer.Write(modVersion);
                writer.Write(protocolRevision);
                writer.Write(gameBuild);
                writer.Write(authorityConfig);
                writer.Write(requestId);
                return writer.ToArray();
            }
        }

        /// <summary>
        /// Reads a reply after its opcode. Its strings follow the older layout,
        /// each optional at the end; then either nothing (an older host, which
        /// sends no request ID) or the request ID, after which whatever a newer
        /// host appends is ignored. A tail shorter than one request ID is refused.
        /// </summary>
        internal static bool TryReadInfo(ref MsgReader reader, out ulong lobbyId,
            out string hostName, out string dlcRequirements, out string modVersion,
            out string protocolRevision, out string gameBuild, out string authorityConfig,
            out bool hasRequestId, out ulong requestId)
        {
            lobbyId = 0UL;
            hostName = dlcRequirements = modVersion = protocolRevision = gameBuild =
                authorityConfig = string.Empty;
            hasRequestId = false;
            requestId = 0UL;
            try
            {
                lobbyId = reader.ReadUInt64();
                hostName = reader.ReadString();
                dlcRequirements = ReadOptionalString(ref reader);
                modVersion = ReadOptionalString(ref reader);
                protocolRevision = ReadOptionalString(ref reader);
                gameBuild = ReadOptionalString(ref reader);
                authorityConfig = ReadOptionalString(ref reader);
                if (reader.Remaining == 0) return true;
                if (reader.Remaining >= RequestIdBytes)
                {
                    requestId = reader.ReadUInt64();
                    hasRequestId = true;
                    return true;
                }
            }
            catch (Exception)
            {
            }
            lobbyId = 0UL;
            hostName = dlcRequirements = modVersion = protocolRevision = gameBuild =
                authorityConfig = string.Empty;
            hasRequestId = false;
            requestId = 0UL;
            return false;
        }

        private static string ReadOptionalString(ref MsgReader reader) =>
            reader.Remaining > 0 ? reader.ReadString() : string.Empty;
    }
}
