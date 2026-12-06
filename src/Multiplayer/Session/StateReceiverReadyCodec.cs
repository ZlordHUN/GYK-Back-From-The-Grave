using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Strict, fixed-size replacement for the legacy empty GAME_LOADED packet.</summary>
    public static class StateReceiverReadyCodec
    {
        public const byte Version = 1;
        public const int FrameBytes = 42;

        public static byte[] Write(StateReceiverReady record)
        {
            if (record == null || !record.EnsureEnvelopeCoverage()) return null;
            using (var writer = new MsgWriter(Op.GameLoaded, FrameBytes))
            {
                writer.Write(Version);
                writer.Write(record.LobbyId);
                writer.Write(record.HostSteamId);
                writer.Write(record.SessionEpoch);
                writer.Write(record.ActorSteamId);
                writer.Write(record.RequestId);
                return writer.ToArray();
            }
        }

        public static bool TryRead(ref MsgReader reader, out StateReceiverReady record)
        {
            record = null;
            if (!StateReceiverReady.EnsureRecordTypeCoverage()) return false;
            try
            {
                // MsgReader's constructor consumes only the native opcode.
                if (reader.Op != Op.GameLoaded || reader.Length != FrameBytes ||
                    reader.Remaining != FrameBytes - 1 || reader.ReadByte() != Version)
                    return false;
                ulong lobby = reader.ReadUInt64();
                ulong host = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                ulong actor = reader.ReadUInt64();
                ulong request = reader.ReadUInt64();
                return reader.Remaining == 0 &&
                    StateReceiverReady.TryCreateDecoded(
                        lobby, host, epoch, actor, request, out record);
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}
