using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    internal enum RunningGameJoinResponseStatus : byte
    {
        Accepted = 0,
        HostLoading = 1,
        NotReady = 2,
        LobbyChanged = 3,
        Busy = 4,
        SlotUnavailable = 5,
        /// <summary>
        /// The host's campaign slot can never be served to a running joiner in
        /// this session: neither a typed world nor a released new-game world
        /// of that campaign is its live world.
        /// </summary>
        CampaignUnavailable = 6
    }

    internal sealed class RunningGameJoinResponse
    {
        internal ulong LobbyId;
        internal ulong HostSteamId;
        internal ulong SessionEpoch;
        internal ulong RequestId;
        internal ulong ActorSteamId;
        internal RunningGameJoinResponseStatus Status;
        /// <summary>
        /// Accepted only: the highest drop-serial the host knows for the
        /// joiner's account, so a returning joiner's first drop id is new on
        /// every peer that remembers its earlier visit. 0 when none is known.
        /// </summary>
        internal uint DropSerialHighWater;
        internal WorldEntryLoadAttempt Attempt;
    }

    /// <summary>
    /// Exact bounded request/response frames for Ready -> Join Game. The peer
    /// identity is repeated inside the payload so the handler can bind the nonce
    /// to the current actor/session instead of treating a lobby member ID as a
    /// reusable authorization token.
    /// </summary>
    internal static class RunningGameJoinCodec
    {
        internal const byte Version = 1;
        internal const int IdentityBytes = 1 + 1 + 5 * sizeof(ulong);
        internal const int RequestBytes = IdentityBytes;
        internal const int CancelBytes = IdentityBytes + sizeof(ulong);
        // The header ends after the descriptor length; the host's drop-serial
        // mark for the joiner sits between the status and that length.
        internal const int ResponseHeaderBytes = IdentityBytes + 1 + sizeof(uint) + sizeof(ushort);
        internal const int MaxResponseBytes =
            ResponseHeaderBytes + WorldEntryLoadCodec.MaxStartBytes;

        internal static bool EnsureRequestFieldCoverage() =>
            RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();

        internal static bool EnsureResponseFieldCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.RunningGameJoinResponsePayloadId,
                typeof(RunningGameJoinResponse));

        internal static byte[] WriteRequest(
            ActorOperationSessionBinding binding,
            ulong requestId)
        {
            if (!EnsureRequestFieldCoverage() ||
                binding == null || binding.Role != ActorOperationSessionRole.Client ||
                binding.LobbyId == 0UL || binding.HostSteamId == 0UL ||
                binding.Epoch == 0UL || binding.LocalActorSteamId == 0UL ||
                requestId == 0UL)
                return null;

            using (var writer = new MsgWriter(Op.RunningGameJoinRequest, RequestBytes))
            {
                WriteIdentity(writer, binding.LobbyId, binding.HostSteamId,
                    binding.Epoch, requestId, binding.LocalActorSteamId);
                return writer.ToArray();
            }
        }

        internal static byte[] WriteResponse(
            ActorOperationSessionBinding binding,
            ulong requestId,
            ulong actorSteamId,
            RunningGameJoinResponseStatus status,
            WorldEntryLoadAttempt attempt = null,
            uint dropSerialHighWater = 0U)
        {
            if (!EnsureResponseFieldCoverage() || binding == null || binding.Role != ActorOperationSessionRole.Host ||
                binding.LobbyId == 0UL || binding.HostSteamId != binding.LocalActorSteamId ||
                binding.Epoch == 0UL || requestId == 0UL || actorSteamId == 0UL ||
                !IsValidStatus((byte)status))
                return null;

            byte[] descriptor = null;
            if (status == RunningGameJoinResponseStatus.Accepted)
            {
                if (!IsPairAttempt(attempt, binding.LobbyId, binding.HostSteamId,
                        binding.Epoch, actorSteamId))
                    return null;
                descriptor = WorldEntryLoadCodec.WriteStart(attempt);
                if (descriptor == null || descriptor.Length > WorldEntryLoadCodec.MaxStartBytes)
                    return null;
            }
            else if (attempt != null || dropSerialHighWater != 0U)
            {
                // A mark belongs to an admission; a refusal carries none.
                return null;
            }

            using (var writer = new MsgWriter(Op.RunningGameJoinResponse, MaxResponseBytes))
            {
                WriteIdentity(writer, binding.LobbyId, binding.HostSteamId,
                    binding.Epoch, requestId, actorSteamId);
                writer.Write((byte)status);
                writer.Write(dropSerialHighWater);
                writer.Write((ushort)(descriptor?.Length ?? 0));
                if (descriptor != null) writer.WriteRaw(descriptor);
                return writer.ToArray();
            }
        }

        internal static byte[] WriteCancel(
            ActorOperationSessionBinding binding,
            ulong requestId,
            WorldEntryLoadAttempt attempt = null)
        {
            if (!RunningGameJoinCancelVocabulary.EnsureCoverage() ||
                binding == null || binding.Role != ActorOperationSessionRole.Client ||
                requestId == 0UL || attempt != null && !IsPairAttempt(attempt,
                    binding.LobbyId, binding.HostSteamId, binding.Epoch,
                    binding.LocalActorSteamId))
                return null;
            using (var writer = new MsgWriter(Op.RunningGameJoinCancel, CancelBytes))
            {
                WriteIdentity(writer, binding.LobbyId, binding.HostSteamId,
                    binding.Epoch, requestId, binding.LocalActorSteamId);
                writer.Write(attempt?.LoadId ?? 0UL);
                return writer.ToArray();
            }
        }

        internal static bool TryReadRequest(
            ref MsgReader reader,
            out ulong lobbyId,
            out ulong hostSteamId,
            out ulong epoch,
            out ulong requestId,
            out ulong actorSteamId)
        {
            lobbyId = hostSteamId = epoch = requestId = actorSteamId = 0UL;
            try
            {
                if (!EnsureRequestFieldCoverage() ||
                    reader.Op != Op.RunningGameJoinRequest ||
                    reader.Length != RequestBytes ||
                    reader.Remaining != RequestBytes - 1 ||
                    reader.ReadByte() != Version)
                    return false;
                ulong readLobbyId = reader.ReadUInt64();
                ulong readHostSteamId = reader.ReadUInt64();
                ulong readEpoch = reader.ReadUInt64();
                ulong readRequestId = reader.ReadUInt64();
                ulong readActorSteamId = reader.ReadUInt64();
                if (reader.Remaining != 0 || readLobbyId == 0UL ||
                    readHostSteamId == 0UL || readEpoch == 0UL ||
                    readRequestId == 0UL || readActorSteamId == 0UL ||
                    !EnsureRequestFieldCoverage())
                    return false;
                lobbyId = readLobbyId;
                hostSteamId = readHostSteamId;
                epoch = readEpoch;
                requestId = readRequestId;
                actorSteamId = readActorSteamId;
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static bool TryReadResponse(
            ref MsgReader reader,
            out RunningGameJoinResponse response)
        {
            response = null;
            try
            {
                if (!EnsureResponseFieldCoverage() || reader.Op != Op.RunningGameJoinResponse ||
                    reader.Length < ResponseHeaderBytes ||
                    reader.Length > MaxResponseBytes ||
                    reader.Remaining != reader.Length - 1 ||
                    reader.ReadByte() != Version)
                    return false;

                ulong lobbyId = reader.ReadUInt64();
                ulong hostSteamId = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                ulong requestId = reader.ReadUInt64();
                ulong actorSteamId = reader.ReadUInt64();
                byte statusByte = reader.ReadByte();
                uint dropSerialHighWater = reader.ReadUInt32();
                int descriptorLength = reader.ReadUInt16();
                if (lobbyId == 0UL || hostSteamId == 0UL || epoch == 0UL ||
                    requestId == 0UL || actorSteamId == 0UL ||
                    !IsValidStatus(statusByte) ||
                    descriptorLength != reader.Remaining ||
                    descriptorLength > WorldEntryLoadCodec.MaxStartBytes)
                    return false;

                var status = (RunningGameJoinResponseStatus)statusByte;
                // A mark continues a joiner's serial after an admission; a
                // refusal that carries one is not a frame this reader knows.
                if (dropSerialHighWater != 0U && status != RunningGameJoinResponseStatus.Accepted)
                    return false;
                WorldEntryLoadAttempt attempt = null;
                if (status == RunningGameJoinResponseStatus.Accepted)
                {
                    if (descriptorLength == 0) return false;
                    byte[] descriptor = reader.ReadRawBytes(descriptorLength);
                    if (descriptor.Length != descriptorLength) return false;
                    var descriptorReader = new MsgReader(descriptor, descriptor.Length);
                    if (!WorldEntryLoadCodec.TryReadStart(ref descriptorReader, out attempt) ||
                        !IsPairAttempt(attempt, lobbyId, hostSteamId, epoch, actorSteamId))
                        return false;
                }
                else if (descriptorLength != 0)
                {
                    return false;
                }

                if (reader.Remaining != 0 || !EnsureResponseFieldCoverage()) return false;
                response = new RunningGameJoinResponse
                {
                    LobbyId = lobbyId,
                    HostSteamId = hostSteamId,
                    SessionEpoch = epoch,
                    RequestId = requestId,
                    ActorSteamId = actorSteamId,
                    Status = status,
                    DropSerialHighWater = dropSerialHighWater,
                    Attempt = attempt
                };
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static bool TryReadCancel(
            ref MsgReader reader,
            out ulong lobbyId,
            out ulong hostSteamId,
            out ulong epoch,
            out ulong requestId,
            out ulong actorSteamId,
            out ulong loadId)
        {
            lobbyId = hostSteamId = epoch = requestId = actorSteamId = loadId = 0UL;
            try
            {
                if (!RunningGameJoinCancelVocabulary.EnsureCoverage() || reader.Op != Op.RunningGameJoinCancel ||
                    reader.Length != CancelBytes ||
                    reader.Remaining != CancelBytes - 1 ||
                    reader.ReadByte() != Version)
                    return false;
                ulong readLobby = reader.ReadUInt64(), readHost = reader.ReadUInt64(), readEpoch = reader.ReadUInt64();
                ulong readRequest = reader.ReadUInt64(), readActor = reader.ReadUInt64(), readLoadId = reader.ReadUInt64();
                if (reader.Remaining != 0 || readLobby == 0 || readHost == 0 || readEpoch == 0 ||
                    readRequest == 0 || readActor == 0 || !RunningGameJoinCancelVocabulary.EnsureCoverage()) return false;
                lobbyId = readLobby; hostSteamId = readHost; epoch = readEpoch;
                requestId = readRequest; actorSteamId = readActor; loadId = readLoadId;
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static void WriteIdentity(
            MsgWriter writer,
            ulong lobbyId,
            ulong hostSteamId,
            ulong epoch,
            ulong requestId,
            ulong actorSteamId)
        {
            writer.Write(Version);
            writer.Write(lobbyId);
            writer.Write(hostSteamId);
            writer.Write(epoch);
            writer.Write(requestId);
            writer.Write(actorSteamId);
        }

        private static bool IsPairAttempt(
            WorldEntryLoadAttempt attempt,
            ulong lobbyId,
            ulong hostSteamId,
            ulong epoch,
            ulong actorSteamId) =>
            attempt != null && !attempt.IsNewGame && attempt.LobbyId == lobbyId &&
            attempt.HostSteamId == hostSteamId && attempt.SessionEpoch == epoch &&
            attempt.Roster.Count == 2 && attempt.Contains(hostSteamId) &&
            attempt.Contains(actorSteamId) && hostSteamId != actorSteamId;

        private static bool IsValidStatus(byte value) =>
            value <= (byte)RunningGameJoinResponseStatus.CampaignUnavailable;
    }
}
