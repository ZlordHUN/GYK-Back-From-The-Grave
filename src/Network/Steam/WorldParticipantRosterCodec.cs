using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    internal sealed class WorldParticipantRoster
    {
        internal ulong LobbyId;
        internal ulong HostSteamId;
        internal ulong SessionEpoch;
        internal ulong Revision;
        internal ulong[] Actors;
    }

    /// <summary>
    /// Exact bounded host-authored world-presentation membership. This does not
    /// carry gameplay state; the owner/session, current lobby members and their
    /// completed compatibility admissions are revalidated by the transport.
    /// </summary>
    internal static class WorldParticipantRosterCodec
    {
        internal static bool EnsureCoverage() => StateFieldRecordGuard.EnsureCoverage(
            StateFieldManifest.WorldParticipantRosterPayloadId, typeof(WorldParticipantRoster));

        // Read arbitrary callback-capable collections once into a private,
        // bounded snapshot; never validate one view then serialize another.
        internal static bool TrySnapshot(Func<int> count, Func<int, ulong> at, out ulong[] result)
        {
            result = null;
            try
            {
                if (!EnsureCoverage()) return false;
                int length = count();
                if (length < 1 || length > WorldEntryLoadAttempt.MaxRosterCount) return false;
                var copy = new ulong[length];
                ulong previous = 0;
                for (int i = 0; i < length; i++)
                {
                    ulong actor = at(i);
                    if (actor <= previous) return false;
                    copy[i] = previous = actor;
                }
                if (count() != length || !EnsureCoverage()) return false;
                result = copy;
                return true;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (IndexOutOfRangeException) { return false; }
        }

        internal const byte Version = 1;
        internal const int HeaderBytes = 1 + 1 + 4 * sizeof(ulong) + sizeof(byte);
        internal const int MaxBytes = HeaderBytes +
            WorldEntryLoadAttempt.MaxRosterCount * sizeof(ulong);

        internal static byte[] Write(
            ActorOperationSessionBinding session,
            ulong revision,
            IList<ulong> actors)
        {
            if (!EnsureCoverage() || session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LobbyId == 0UL || session.HostSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId ||
                session.Epoch == 0UL || revision == 0UL || actors == null ||
                !TrySnapshot(() => actors.Count, i => actors[i], out ulong[] frozen))
                return null;

            ulong previous = 0UL;
            bool hasHost = false;
            for (int i = 0; i < frozen.Length; i++)
            {
                ulong actor = frozen[i];
                if (actor == 0UL || actor <= previous)
                    return null;
                previous = actor;
                hasHost |= actor == session.HostSteamId;
            }
            if (!hasHost) return null;

            using (var writer = new MsgWriter(Op.WorldParticipantRoster, MaxBytes))
            {
                writer.Write(Version);
                writer.Write(session.LobbyId);
                writer.Write(session.HostSteamId);
                writer.Write(session.Epoch);
                writer.Write(revision);
                writer.Write((byte)frozen.Length);
                for (int i = 0; i < frozen.Length; i++)
                    writer.Write(frozen[i]);
                return writer.ToArray();
            }
        }

        internal static bool TryRead(
            ref MsgReader reader, out WorldParticipantRoster roster)
        {
            roster = null;
            try
            {
                if (!EnsureCoverage() || reader.Op != Op.WorldParticipantRoster ||
                    reader.Length < HeaderBytes + sizeof(ulong) ||
                    reader.Length > MaxBytes ||
                    reader.Remaining != reader.Length - 1 ||
                    reader.ReadByte() != Version)
                    return false;

                ulong lobby = reader.ReadUInt64();
                ulong host = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                ulong revision = reader.ReadUInt64();
                int count = reader.ReadByte();
                if (lobby == 0UL || host == 0UL || epoch == 0UL ||
                    revision == 0UL || count < 1 ||
                    count > WorldEntryLoadAttempt.MaxRosterCount ||
                    reader.Remaining != count * sizeof(ulong))
                    return false;

                var actors = new ulong[count];
                ulong previous = 0UL;
                bool hasHost = false;
                for (int i = 0; i < count; i++)
                {
                    ulong actor = reader.ReadUInt64();
                    if (actor == 0UL || actor <= previous)
                        return false;
                    previous = actor;
                    actors[i] = actor;
                    hasHost |= actor == host;
                }
                if (reader.Remaining != 0 || !hasHost || !EnsureCoverage())
                    return false;

                roster = new WorldParticipantRoster
                {
                    LobbyId = lobby,
                    HostSteamId = host,
                    SessionEpoch = epoch,
                    Revision = revision,
                    Actors = actors
                };
                return true;
            }
            catch (IOException) { return false; }
        }
    }
}
