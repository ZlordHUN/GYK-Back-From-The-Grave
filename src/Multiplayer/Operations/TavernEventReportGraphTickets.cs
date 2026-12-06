using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Flow handler ports can be registered before GraphOwner assigns its agent. Resolve the graph when the
    /// wrapped handler is invoked, then restore the caller's graph even for reentrant or throwing handlers.
    /// </summary>
    internal static class TavernEventReportGraphFlowScope
    {
        [ThreadStatic] private static object activeGraph;

        internal static object ActiveGraph => activeGraph;

        internal static void Invoke(Func<object> resolveCurrentGraph, Action inner)
        {
            if (inner == null)
                return;

            object graph = resolveCurrentGraph == null ? null : resolveCurrentGraph();
            object previous = activeGraph;
            activeGraph = graph;
            try { inner(); }
            finally { activeGraph = previous; }
        }
    }

    /// <summary>Identity captured from the accepted native craft when its matching global event graph is created.</summary>
    internal sealed class TavernEventReportGraphClaim
    {
        internal TavernEventReportGraphClaim(ulong epoch, ulong actorSteamId, long stationUniqueId, long targetUniqueId,
            string eventId, string craftId, ulong operationId)
        {
            Epoch = epoch;
            ActorSteamId = actorSteamId;
            StationUniqueId = stationUniqueId;
            TargetUniqueId = targetUniqueId;
            EventId = eventId ?? string.Empty;
            CraftId = craftId ?? string.Empty;
            OperationId = operationId;
        }

        internal ulong Epoch { get; }
        internal ulong ActorSteamId { get; }
        internal long StationUniqueId { get; }
        internal long TargetUniqueId { get; }
        internal string EventId { get; }
        internal string CraftId { get; }
        internal ulong OperationId { get; }
    }

    /// <summary>
    /// Binds a running tavern event graph object to the exact accepted craft operation that created it. A later graph with the
    /// same name cannot borrow the claim, and a report node can consume the claim once only.
    /// </summary>
    internal sealed class TavernEventReportGraphTickets
    {
        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }

        private readonly Dictionary<object, TavernEventReportGraphClaim> tickets =
            new Dictionary<object, TavernEventReportGraphClaim>(new ReferenceComparer());
        private readonly int maximumTickets;

        internal TavernEventReportGraphTickets(int maximumTickets = 256)
        {
            this.maximumTickets = maximumTickets > 0 ? maximumTickets : 1;
        }

        internal int Count => tickets.Count;

        internal bool Register(object graph, string graphName, TavernEventReportGraphClaim claim)
        {
            if (graph == null || claim == null || tickets.ContainsKey(graph) || tickets.Count >= maximumTickets ||
                !string.Equals(graphName, claim.EventId, StringComparison.Ordinal) ||
                !TavernEventReportPolicy.TryGetCraftId(claim.EventId, out string expectedCraft) ||
                !string.Equals(expectedCraft, claim.CraftId, StringComparison.Ordinal) ||
                claim.Epoch == 0UL || claim.ActorSteamId == 0UL || claim.StationUniqueId <= 0L ||
                claim.TargetUniqueId <= 0L || claim.OperationId == 0UL)
                return false;

            tickets.Add(graph, claim);
            return true;
        }

        internal bool TryTake(object graph, string graphName, string eventId, long targetUniqueId,
            out TavernEventReportGraphClaim claim)
        {
            claim = null;
            if (graph == null || !tickets.TryGetValue(graph, out TavernEventReportGraphClaim current) ||
                !string.Equals(graphName, current.EventId, StringComparison.Ordinal) ||
                !string.Equals(eventId, current.EventId, StringComparison.Ordinal) ||
                targetUniqueId != current.TargetUniqueId)
                return false;

            tickets.Remove(graph);
            claim = current;
            return true;
        }

        internal bool Remove(object graph) => graph != null && tickets.Remove(graph);
    }

    /// <summary>
    /// One host-to-initiator report grant (opcode 131, frame kind 8). It is a one-way current-session notice; it has no reconnect
    /// replay lane. Operation identity is the accepted craft operation, not the event name, so later matching events are distinct.
    /// </summary>
    internal static class TavernEventReportGrantWire
    {
        public const byte LayoutVersion = 1;
        public const byte AcknowledgementLayoutVersion = 1;
        public const int EventIdBytes = 16;
        public const int RecordBytes = 89;
        public const int AcknowledgementBytes = 69;

        internal sealed class Grant
        {
            internal Grant(ulong epoch, ulong actorSteamId, ulong characterRevision, long stationUniqueId,
                long targetUniqueId, ulong operationId, uint revision, string eventId, float amount)
            {
                Epoch = epoch;
                ActorSteamId = actorSteamId;
                CharacterRevision = characterRevision;
                StationUniqueId = stationUniqueId;
                TargetUniqueId = targetUniqueId;
                OperationId = operationId;
                Revision = revision;
                EventId = eventId ?? string.Empty;
                Amount = amount;
            }

            internal ulong Epoch { get; }
            internal ulong ActorSteamId { get; }
            internal ulong CharacterRevision { get; }
            internal long StationUniqueId { get; }
            internal long TargetUniqueId { get; }
            internal ulong OperationId { get; }
            internal uint Revision { get; }
            internal string EventId { get; }
            internal float Amount { get; }
        }

        internal sealed class Acknowledgement
        {
            internal Acknowledgement(ulong epoch, ulong actorSteamId, ulong characterRevision,
                long stationUniqueId, long targetUniqueId, ulong operationId, uint revision, string eventId)
            {
                Epoch = epoch;
                ActorSteamId = actorSteamId;
                CharacterRevision = characterRevision;
                StationUniqueId = stationUniqueId;
                TargetUniqueId = targetUniqueId;
                OperationId = operationId;
                Revision = revision;
                EventId = eventId ?? string.Empty;
            }

            internal ulong Epoch { get; }
            internal ulong ActorSteamId { get; }
            internal ulong CharacterRevision { get; }
            internal long StationUniqueId { get; }
            internal long TargetUniqueId { get; }
            internal ulong OperationId { get; }
            internal uint Revision { get; }
            internal string EventId { get; }
        }

        internal static bool TryEncode(Grant grant, out byte[] record)
        {
            record = null;
            if (!Valid(grant) || !BitConverter.IsLittleEndian)
                return false;

            var bytes = new byte[RecordBytes];
            bytes[0] = LayoutVersion;
            WriteUInt64(bytes, 1, grant.Epoch);
            WriteUInt64(bytes, 9, grant.ActorSteamId);
            WriteUInt64(bytes, 17, grant.CharacterRevision);
            WriteUInt64(bytes, 25, (ulong)grant.StationUniqueId);
            WriteUInt64(bytes, 33, (ulong)grant.TargetUniqueId);
            WriteUInt64(bytes, 41, grant.OperationId);
            WriteUInt32(bytes, 49, grant.Revision);
            for (int i = 0; i < grant.EventId.Length; i++)
                bytes[53 + i] = (byte)grant.EventId[i];
            Buffer.BlockCopy(BitConverter.GetBytes(grant.Amount), 0, bytes, 85, 4);
            record = bytes;
            return true;
        }

        internal static bool TryDecode(byte[] record, out Grant grant)
        {
            grant = null;
            if (record == null || record.Length != RecordBytes || record[0] != LayoutVersion || !BitConverter.IsLittleEndian)
                return false;

            string eventId = ReadEventId(record, 53);
            if (eventId == null)
                return false;
            ulong station = ReadUInt64(record, 25);
            ulong target = ReadUInt64(record, 33);
            if (station > long.MaxValue || target > long.MaxValue)
                return false;
            var candidate = new Grant(ReadUInt64(record, 1), ReadUInt64(record, 9), ReadUInt64(record, 17),
                (long)station, (long)target, ReadUInt64(record, 41), ReadUInt32(record, 49), eventId,
                BitConverter.ToSingle(record, 85));
            if (!Valid(candidate) || !TryEncode(candidate, out byte[] canonical) || !Same(canonical, record))
                return false;
            grant = candidate;
            return true;
        }

        internal static bool TryEncodeAcknowledgement(Acknowledgement acknowledgement, out byte[] record)
        {
            record = null;
            if (acknowledgement == null || acknowledgement.Epoch == 0UL || acknowledgement.ActorSteamId == 0UL ||
                acknowledgement.CharacterRevision == 0UL ||
                acknowledgement.StationUniqueId <= 0L || acknowledgement.TargetUniqueId <= 0L ||
                acknowledgement.OperationId == 0UL || acknowledgement.Revision == 0U ||
                !TavernEventReportPolicy.IsSupportedEventId(acknowledgement.EventId) || !BitConverter.IsLittleEndian)
                return false;

            var bytes = new byte[AcknowledgementBytes];
            bytes[0] = AcknowledgementLayoutVersion;
            WriteUInt64(bytes, 1, acknowledgement.Epoch);
            WriteUInt64(bytes, 9, acknowledgement.ActorSteamId);
            WriteUInt64(bytes, 17, acknowledgement.CharacterRevision);
            WriteUInt64(bytes, 25, (ulong)acknowledgement.StationUniqueId);
            WriteUInt64(bytes, 33, (ulong)acknowledgement.TargetUniqueId);
            WriteUInt64(bytes, 41, acknowledgement.OperationId);
            WriteUInt32(bytes, 49, acknowledgement.Revision);
            for (int i = 0; i < acknowledgement.EventId.Length; i++)
                bytes[53 + i] = (byte)acknowledgement.EventId[i];
            record = bytes;
            return true;
        }

        internal static bool TryDecodeAcknowledgement(byte[] record, out Acknowledgement acknowledgement)
        {
            acknowledgement = null;
            if (record == null || record.Length != AcknowledgementBytes ||
                record[0] != AcknowledgementLayoutVersion ||
                !BitConverter.IsLittleEndian)
                return false;
            string eventId = ReadEventId(record, 53);
            ulong station = ReadUInt64(record, 25);
            ulong target = ReadUInt64(record, 33);
            if (eventId == null || station == 0UL || station > long.MaxValue || target == 0UL || target > long.MaxValue)
                return false;
            var candidate = new Acknowledgement(ReadUInt64(record, 1), ReadUInt64(record, 9),
                ReadUInt64(record, 17), (long)station, (long)target, ReadUInt64(record, 41),
                ReadUInt32(record, 49), eventId);
            if (candidate.Epoch == 0UL || candidate.ActorSteamId == 0UL || candidate.OperationId == 0UL ||
                candidate.CharacterRevision == 0UL || candidate.Revision == 0U ||
                !TavernEventReportPolicy.IsSupportedEventId(candidate.EventId) ||
                !TryEncodeAcknowledgement(candidate, out byte[] canonical) || !Same(canonical, record))
                return false;
            acknowledgement = candidate;
            return true;
        }

        private static bool Valid(Grant grant)
        {
            return grant != null && grant.Epoch != 0UL && grant.ActorSteamId != 0UL && grant.CharacterRevision != 0UL &&
                grant.StationUniqueId > 0L && grant.TargetUniqueId > 0L && grant.OperationId != 0UL &&
                grant.Revision != 0U && TavernEventReportPolicy.IsSupportedEventId(grant.EventId) &&
                TavernSettlementAuthority.IsGrantable(grant.Amount);
        }

        private static string ReadEventId(byte[] bytes, int offset)
        {
            int length = 0;
            while (length < EventIdBytes && bytes[offset + length] != 0)
                length++;
            if (length == 0 || length == EventIdBytes)
                return null;
            for (int i = length; i < EventIdBytes; i++)
                if (bytes[offset + i] != 0)
                    return null;
            for (int i = 0; i < length; i++)
                if (!((bytes[offset + i] >= (byte)'a' && bytes[offset + i] <= (byte)'z') ||
                    bytes[offset + i] == (byte)'_'))
                    return null;
            return System.Text.Encoding.ASCII.GetString(bytes, offset, length);
        }

        private static void WriteUInt64(byte[] bytes, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++) bytes[offset + i] = (byte)(value >> (i * 8));
        }

        private static ulong ReadUInt64(byte[] bytes, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++) value |= (ulong)bytes[offset + i] << (i * 8);
            return value;
        }

        private static void WriteUInt32(byte[] bytes, int offset, uint value)
        {
            for (int i = 0; i < 4; i++) bytes[offset + i] = (byte)(value >> (i * 8));
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++) value |= (uint)bytes[offset + i] << (i * 8);
            return value;
        }

        internal static bool Same(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    /// <summary>Session-scoped exactly-once receiver gate for personal report credits.</summary>
    internal sealed class TavernEventReportGrantGate
    {
        private readonly Dictionary<string, byte[]> applied = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private ulong epoch;
        private ulong actorSteamId;

        internal bool TryAccept(bool senderIsHost, ulong expectedEpoch, ulong expectedActorSteamId,
            ulong expectedCharacterRevision, byte[] record,
            Func<TavernEventReportGrantWire.Grant, bool> apply, out TavernEventReportGrantWire.Grant grant)
        {
            grant = null;
            if (!senderIsHost || expectedEpoch == 0UL || expectedActorSteamId == 0UL ||
                expectedCharacterRevision == 0UL || apply == null ||
                !TavernEventReportGrantWire.TryDecode(record, out TavernEventReportGrantWire.Grant candidate) ||
                candidate.Epoch != expectedEpoch || candidate.ActorSteamId != expectedActorSteamId ||
                candidate.CharacterRevision != expectedCharacterRevision)
                return false;

            if (epoch != expectedEpoch || actorSteamId != expectedActorSteamId)
            {
                applied.Clear();
                epoch = expectedEpoch;
                actorSteamId = expectedActorSteamId;
            }

            string identity = candidate.StationUniqueId + ":" + candidate.OperationId;
            if (applied.ContainsKey(identity) || applied.Count >= 8192)
                return false;

            try
            {
                if (!apply(candidate) || !TavernEventReportGrantWire.TryEncode(candidate, out byte[] canonical))
                    return false;
                applied.Add(identity, canonical);
                grant = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool IsApplied(bool senderIsHost, ulong expectedEpoch, ulong expectedActorSteamId,
            ulong expectedCharacterRevision, byte[] record, out TavernEventReportGrantWire.Grant grant)
        {
            grant = null;
            if (!senderIsHost || expectedEpoch != epoch || expectedActorSteamId != actorSteamId ||
                expectedCharacterRevision == 0UL ||
                !TavernEventReportGrantWire.TryDecode(record, out TavernEventReportGrantWire.Grant candidate) ||
                candidate.Epoch != expectedEpoch || candidate.ActorSteamId != expectedActorSteamId ||
                candidate.CharacterRevision != expectedCharacterRevision ||
                !applied.TryGetValue(candidate.StationUniqueId + ":" + candidate.OperationId, out byte[] previous) ||
                !TavernEventReportGrantWire.TryEncode(candidate, out byte[] canonical) ||
                !TavernEventReportGrantWire.Same(previous, canonical))
                return false;
            grant = candidate;
            return true;
        }
    }
}
