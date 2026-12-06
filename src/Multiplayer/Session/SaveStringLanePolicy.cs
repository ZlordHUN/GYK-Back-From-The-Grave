using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The legacy string message a save-lane payload is.
    ///
    /// The live save transfer still travels as pipe-delimited ASCII strings on the
    /// application lane, and a received transfer ends in
    /// <c>WriteSaveToDisk</c> — so an unauthorized payload is not a cosmetic
    /// problem: a member could overwrite another peer's campaign save, and an
    /// unchecked chunk header could allocate or index unbounded memory. This enum
    /// is the single classification used by both the transport gate and the
    /// receiver.
    /// </summary>
    public enum SaveStringLaneMessage
    {
        None = 0,

        /// <summary>Member to host: request the save (plain or with a cached hash).</summary>
        ClientRequest,

        /// <summary>Host to member: stable identity of the save revision that follows.</summary>
        HostSaveIdentity,

        /// <summary>Host to member: slot metadata JSON.</summary>
        HostSaveInfo,

        /// <summary>Host to member: one base64 data chunk.</summary>
        HostSaveDataChunk,

        /// <summary>Host to member: total byte count, so the buffer can be trimmed and written.</summary>
        HostSaveComplete,

        /// <summary>Host to member: multiplayer position sidecar.</summary>
        HostSaveCoopPositions,

        /// <summary>Host to member: reuse the locally cached slot for this host.</summary>
        HostSaveCached
    }

    /// <summary>Result of one save-lane string, reported to the transport for logging.</summary>
    public enum SaveStringLaneOutcome
    {
        NotSaveTransfer = 0,
        Handled,
        RejectedRole,
        RejectedLength,
        RejectedBounds,
        RejectedFormat,
        RejectedState,

        /// <summary>Admitted by every rule, but the receiver faulted while applying it.</summary>
        FailedApply
    }

    /// <summary>
    /// Authorization and bounds for the legacy string save lane. Every rule here is
    /// pure so it can be pinned by a package-free suite: the wiring in
    /// <c>SaveTransferManager</c> supplies only the roles and the numbers it read
    /// from the message.
    ///
    /// The direction follows the protocol's shape: a member asks the host for the
    /// save, and only the host sends save content. The host never applies a save
    /// from a member, and a member never applies one from another member, because
    /// the only peer that can author a legitimate revision is the lobby owner.
    /// Bounds mirror the binary receive boundary (32 MiB per transfer, fixed
    /// 32 KiB chunks) so the string lane cannot be used to allocate or index more
    /// than the chunked binary path would allow.
    /// </summary>
    public static class SaveStringLanePolicy
    {
        /// <summary>Bytes of one chunk, matching the sender's chunking.</summary>
        public const int ChunkBytes = 32768;

        /// <summary>
        /// Largest accepted transfer, matching
        /// <c>IncompleteReceiveLimits.Default.MaxTotalBytes</c> for the binary lane.
        /// </summary>
        public const int MaxTransferBytes = 32 * 1024 * 1024;

        /// <summary>Chunks a transfer of <see cref="MaxTransferBytes"/> would use.</summary>
        public const int MaxTotalChunks = MaxTransferBytes / ChunkBytes;

        /// <summary>Base64 characters one full chunk encodes to.</summary>
        public const int MaxChunkBase64Characters = ((ChunkBytes + 2) / 3) * 4;

        /// <summary>Bound for the base64 position sidecar of one transfer.</summary>
        public const int MaxCoopPositionsBase64Characters = 256 * 1024;

        /// <summary>
        /// Whole-message bound applied before parsing. It is the largest single
        /// lane message (the position sidecar) plus separator and index headroom,
        /// so it can never reject a message a bound below admits. It runs first so
        /// that no handler ever splits or decodes an arbitrarily long string;
        /// every message is still bounded tighter than this by its own bound.
        /// </summary>
        public const int MaxMessageCharacters = MaxCoopPositionsBase64Characters + 64;

        /// <summary>Bound for the slot metadata JSON of one transfer.</summary>
        public const int MaxInfoJsonCharacters = 64 * 1024;

        /// <summary>Bound for a request line (a plain request or one hash).</summary>
        public const int MaxRequestCharacters = 160;

        private const string RequestPrefix = "REQUEST_SAVE";
        private const string IdentityPrefix = "SAVE_IDENTITY";
        private const string InfoPrefix = "SAVE_INFO";
        private const string ChunkPrefix = "SAVE_DATA";
        private const string CompletePrefix = "SAVE_COMPLETE";
        private const string CoopPositionsPrefix = "SAVE_COOP_POSITIONS";
        private const string CachedPrefix = "SAVE_CACHED";

        /// <summary>
        /// Classifies a legacy string. <c>REQUEST_SAVE</c> deliberately also
        /// matches <c>REQUEST_SAVE_HASHED</c>, which is the same request with a
        /// cached hash; the transport gate and the receiver must agree on that.
        /// </summary>
        public static SaveStringLaneMessage Classify(string message)
        {
            if (string.IsNullOrEmpty(message))
                return SaveStringLaneMessage.None;

            if (IsMessage(message, RequestPrefix) || IsMessage(message, "REQUEST_SAVE_HASHED"))
                return SaveStringLaneMessage.ClientRequest;
            if (IsMessage(message, IdentityPrefix))
                return SaveStringLaneMessage.HostSaveIdentity;
            if (IsMessage(message, InfoPrefix))
                return SaveStringLaneMessage.HostSaveInfo;
            if (IsMessage(message, ChunkPrefix))
                return SaveStringLaneMessage.HostSaveDataChunk;
            if (IsMessage(message, CompletePrefix))
                return SaveStringLaneMessage.HostSaveComplete;
            if (IsMessage(message, CoopPositionsPrefix))
                return SaveStringLaneMessage.HostSaveCoopPositions;
            if (IsMessage(message, CachedPrefix))
                return SaveStringLaneMessage.HostSaveCached;

            return SaveStringLaneMessage.None;
        }

        private static bool IsMessage(string message, string name)
        {
            return string.Equals(message, name, StringComparison.Ordinal) ||
                (message.StartsWith(name, StringComparison.Ordinal) &&
                 message.Length > name.Length && message[name.Length] == '|');
        }

        /// <summary>True when the message is authored by the lobby owner.</summary>
        public static bool IsHostAuthored(SaveStringLaneMessage message)
        {
            switch (message)
            {
                case SaveStringLaneMessage.HostSaveIdentity:
                case SaveStringLaneMessage.HostSaveInfo:
                case SaveStringLaneMessage.HostSaveDataChunk:
                case SaveStringLaneMessage.HostSaveComplete:
                case SaveStringLaneMessage.HostSaveCoopPositions:
                case SaveStringLaneMessage.HostSaveCached:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True only when the current role pair may exchange this message: a request
        /// travels from a member to the host, save content from the host to a
        /// member. An unclassified message is never authorized.
        /// </summary>
        public static bool IsAuthorized(
            SaveStringLaneMessage message,
            bool localIsHost,
            bool senderIsHost)
        {
            if (message == SaveStringLaneMessage.None)
                return false;

            return IsHostAuthored(message)
                ? !localIsHost && senderIsHost
                : localIsHost && !senderIsHost;
        }

        /// <summary>Payload after the first separator; empty when there is none.</summary>
        public static string PayloadAfterSeparator(string message)
        {
            if (string.IsNullOrEmpty(message))
                return string.Empty;

            int separator = message.IndexOf('|');
            return separator >= 0 && separator < message.Length - 1
                ? message.Substring(separator + 1)
                : string.Empty;
        }

        /// <summary>
        /// Shape of one chunk: <c>SAVE_DATA|index|total|base64</c>. Both index
        /// fields must be plain integers, so a malformed header is rejected here
        /// instead of throwing out of the receive drain.
        /// </summary>
        public static bool TryParseChunkHeader(
            string message,
            out int chunkIndex,
            out int totalChunks,
            out string payload,
            out string reason)
        {
            chunkIndex = 0;
            totalChunks = 0;
            payload = string.Empty;
            reason = string.Empty;

            string[] parts = message.Split('|');
            if (parts.Length != 4)
            {
                reason = $"expected 4 fields, found {parts.Length}";
                return false;
            }

            if (!int.TryParse(
                    parts[1],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out chunkIndex) ||
                !int.TryParse(
                    parts[2],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out totalChunks))
            {
                chunkIndex = 0;
                totalChunks = 0;
                reason = "chunk index fields must be integers";
                return false;
            }

            payload = parts[3];
            return true;
        }

        /// <summary>
        /// Shape of one completion: <c>SAVE_COMPLETE|totalBytes</c>. The declared
        /// total is parsed as an integer here and bounded separately.
        /// </summary>
        public static bool TryParseComplete(
            string message,
            out int totalBytes,
            out string reason)
        {
            totalBytes = 0;
            reason = string.Empty;

            string[] parts = message.Split('|');
            if (parts.Length != 2)
            {
                reason = $"expected 2 fields, found {parts.Length}";
                return false;
            }

            if (!int.TryParse(
                    parts[1],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out totalBytes))
            {
                reason = "declared total must be an integer";
                return false;
            }

            return true;
        }

        /// <summary>Chunk count of one transfer.</summary>
        public static bool TryValidateTotalChunks(int totalChunks, out string reason)
        {
            if (totalChunks < 1 || totalChunks > MaxTotalChunks)
            {
                reason = $"total_chunks={totalChunks} outside 1..{MaxTotalChunks}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// One chunk's index and declared count. <paramref name="expectedTotalChunks"/> is
        /// the count already fixed by the transfer (0 when this is the first
        /// chunk); a later chunk may not change it, and no more chunks may arrive
        /// than the transfer declared.
        /// </summary>
        public static bool TryValidateChunk(
            int chunkIndex,
            int totalChunks,
            int expectedTotalChunks,
            int receivedChunks,
            out string reason)
        {
            if (!TryValidateTotalChunks(totalChunks, out reason))
                return false;

            if (chunkIndex < 0 || chunkIndex >= totalChunks)
            {
                reason = $"chunk_index={chunkIndex} outside 0..{totalChunks - 1}";
                return false;
            }

            if (expectedTotalChunks != 0 && totalChunks != expectedTotalChunks)
            {
                reason = $"total_chunks={totalChunks} contradicts the transfer's {expectedTotalChunks}";
                return false;
            }

            if (expectedTotalChunks != 0 && receivedChunks >= expectedTotalChunks)
            {
                reason = $"already received {receivedChunks} of {expectedTotalChunks} chunks";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Decoded bytes of one chunk.</summary>
        public static bool TryValidateChunkBytes(int decodedLength, out string reason)
        {
            if (decodedLength < 1 || decodedLength > ChunkBytes)
            {
                reason = $"chunk_bytes={decodedLength} outside 1..{ChunkBytes}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// Target range of one chunk copy. A chunk is stored at a fixed offset in
        /// the over-allocated transfer buffer, so even a well-formed header must
        /// prove that the decoded bytes end inside that buffer.
        /// </summary>
        public static bool TryValidateChunkCopy(
            int chunkIndex,
            int bufferLength,
            int chunkByteLength,
            out string reason)
        {
            long end = (long)chunkIndex * ChunkBytes + chunkByteLength;
            if (chunkIndex < 0 || chunkByteLength < 0 || bufferLength < 0 ||
                end > bufferLength)
            {
                reason = $"chunk {chunkIndex} ({chunkByteLength} bytes) does not fit {bufferLength} bytes";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Base64 characters of one chunk.</summary>
        public static bool TryValidateChunkBase64Characters(int characters, out string reason)
        {
            if (characters < 1 || characters > MaxChunkBase64Characters)
            {
                reason = $"chunk_characters={characters} outside 1..{MaxChunkBase64Characters}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Slot metadata JSON characters of one transfer.</summary>
        public static bool TryValidateInfoCharacters(int characters, out string reason)
        {
            if (characters < 1 || characters > MaxInfoJsonCharacters)
            {
                reason = $"info_characters={characters} outside 1..{MaxInfoJsonCharacters}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Base64 characters of one position sidecar.</summary>
        public static bool TryValidateCoopPositionsCharacters(int characters, out string reason)
        {
            if (characters < 0 || characters > MaxCoopPositionsBase64Characters)
            {
                reason = $"positions_characters={characters} outside 0..{MaxCoopPositionsBase64Characters}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// A finished transfer must have received every chunk it declared, and the
        /// declared total must fall inside the window its buffer can describe:
        /// every chunk but the last is full, so the total lies in the last chunk's
        /// span and nothing outside it can be trimmed from the buffer.
        /// </summary>
        public static bool TryValidateCompleteTotals(
            int totalBytes,
            int totalChunks,
            int receivedChunks,
            out string reason)
        {
            if (totalChunks < 1 || totalChunks > MaxTotalChunks)
            {
                reason = $"total_chunks={totalChunks} outside 1..{MaxTotalChunks}";
                return false;
            }

            if (receivedChunks != totalChunks)
            {
                reason = $"received_chunks={receivedChunks} of {totalChunks}";
                return false;
            }

            int maximum = totalChunks * ChunkBytes;
            int minimum = maximum - ChunkBytes + 1;
            if (totalBytes < minimum || totalBytes > maximum)
            {
                reason = $"total_bytes={totalBytes} outside {minimum}..{maximum}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// True when a host-authored payload belongs to the transfer this peer is
        /// waiting for. A payload from a different lobby owner must not be applied
        /// on top of another transfer's buffer. Content also requires an explicit
        /// pending request: unsolicited or replayed completed transfers cannot
        /// allocate a buffer or write a save.
        /// </summary>
        public static bool IsExpectedTransferHost(
            SaveStringLaneMessage message,
            ulong expectedTransferHostID,
            ulong senderID)
        {
            if (!IsHostAuthored(message))
                return true;

            return expectedTransferHostID != 0UL && senderID == expectedTransferHostID;
        }

        /// <summary>Declared total size of one transfer.</summary>
        public static bool TryValidateTotalBytes(int totalBytes, out string reason)
        {
            if (totalBytes < 1 || totalBytes > MaxTransferBytes)
            {
                reason = $"total_bytes={totalBytes} outside 1..{MaxTransferBytes}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>Bound applied to one whole legacy string before it is parsed.</summary>
        public static bool TryValidateMessageLength(string message, out string reason)
        {
            int length = message?.Length ?? 0;
            if (length == 0 || length > MaxMessageCharacters)
            {
                reason = $"message_characters={length} outside 1..{MaxMessageCharacters}";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        /// <summary>User-visible name of one lane message, for diagnostics.</summary>
        public static string Describe(SaveStringLaneMessage message)
        {
            switch (message)
            {
                case SaveStringLaneMessage.ClientRequest:
                    return RequestPrefix;
                case SaveStringLaneMessage.HostSaveIdentity:
                    return IdentityPrefix;
                case SaveStringLaneMessage.HostSaveInfo:
                    return InfoPrefix;
                case SaveStringLaneMessage.HostSaveDataChunk:
                    return ChunkPrefix;
                case SaveStringLaneMessage.HostSaveComplete:
                    return CompletePrefix;
                case SaveStringLaneMessage.HostSaveCoopPositions:
                    return CoopPositionsPrefix;
                case SaveStringLaneMessage.HostSaveCached:
                    return CachedPrefix;
                default:
                    return "unknown";
            }
        }

        /// <summary>One diagnostic line for a rejected lane message.</summary>
        public static string DescribeRejection(
            SaveStringLaneMessage message,
            SaveStringLaneOutcome outcome,
            bool? localIsHost,
            bool? senderIsHost,
            string reason)
        {
            string requirement;
            switch (outcome)
            {
                case SaveStringLaneOutcome.RejectedRole:
                    requirement = IsHostAuthored(message)
                        ? "only the current host may send save content to a member"
                        : "only the host may receive a save request from a member";
                    break;
                case SaveStringLaneOutcome.RejectedLength:
                    requirement = "the legacy string lane is bounded before parsing";
                    break;
                case SaveStringLaneOutcome.RejectedBounds:
                    requirement = "the transfer header must stay inside the transfer bounds";
                    break;
                case SaveStringLaneOutcome.RejectedFormat:
                    requirement = "the payload must match the lane's message shape";
                    break;
                case SaveStringLaneOutcome.RejectedState:
                    requirement = "the receiver's session state does not admit this message";
                    break;
                case SaveStringLaneOutcome.FailedApply:
                    requirement = "the receiver failed while applying the message";
                    break;
                default:
                    requirement = "the message is not admissible";
                    break;
            }

            string detail = string.IsNullOrEmpty(reason) ? string.Empty : " (" + reason + ")";
            return $"{Describe(message)} {outcome} ({requirement}); " +
                $"local_role={DescribeRole(localIsHost)}, " +
                $"sender_role={DescribeRole(senderIsHost)}{detail}";
        }

        private static string DescribeRole(bool? isHost)
        {
            if (!isHost.HasValue)
                return "unknown";

            return isHost.Value ? "host" : "client";
        }
    }
}
