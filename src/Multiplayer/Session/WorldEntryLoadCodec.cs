using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Canonical bounded loading frames. A decoded start is only a value;
    /// authenticated host/session admission and single issuance belong to the
    /// transport. Ready and barrier packets must match an already admitted start.
    /// </summary>
    public static class WorldEntryLoadCodec
    {
        public const byte Version = 1;
        // All byte sizes include the native one-byte application opcode.
        public const int CommonHeaderBytes = 42;
        public const int ReadyBytes = CommonHeaderBytes;
        public const int BarrierBytes = CommonHeaderBytes + 1;
        // Prepare and Release keep the 43-byte frame. A Prepared report is the one
        // longer barrier frame: the same header and phase byte, then the receipt of
        // what that member installed (kind, campaign id, revision, manifest hash and
        // the digest of its own record). A 43-byte Prepared is the old schema.
        public const int PreparedReceiptBytes = 1 + WorldEntryInstalledReceipt.GuidBytes +
            sizeof(ulong) + 2 * WorldEntryInstalledReceipt.HashBytes;
        public const int PreparedBytes = BarrierBytes + PreparedReceiptBytes;
        public const int MinStartBytes = CommonHeaderBytes + 1 + 2 + 1 + 8;
        public const int MaxStartBytes = CommonHeaderBytes + 1 + 2 +
            WorldEntryLoadAttempt.MaxSaveSlotBytes + 1 +
            WorldEntryLoadAttempt.MaxRosterCount * 8;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static byte[] WriteStart(WorldEntryLoadAttempt attempt)
        {
            if (attempt == null || !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;
            byte[] slot = StrictUtf8.GetBytes(attempt.SaveSlotName);
            using (var writer = new MsgWriter(Op.GameStart, MaxStartBytes))
            {
                WriteHeader(writer, attempt);
                writer.Write((byte)(attempt.IsNewGame ? 1 : 0));
                writer.Write((ushort)slot.Length);
                writer.WriteRaw(slot);
                writer.Write((byte)attempt.Roster.Count);
                for (int i = 0; i < attempt.Roster.Count; i++)
                    writer.Write(attempt.Roster[i]);
                return writer.ToArray();
            }
        }

        public static byte[] WriteReady(WorldEntryLoadAttempt attempt)
        {
            if (attempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;
            using (var writer = new MsgWriter(Op.ReadyToPlay, ReadyBytes))
            {
                WriteHeader(writer, attempt);
                return writer.ToArray();
            }
        }

        public static byte[] WriteBarrier(
            WorldEntryLoadAttempt attempt, WorldEntryBarrierPhase phase)
        {
            if (attempt == null || !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !IsValidPhase((byte)phase)) return null;
            using (var writer = new MsgWriter(Op.WorldEntryBarrier, BarrierBytes))
            {
                WriteHeader(writer, attempt);
                writer.Write((byte)phase);
                return writer.ToArray();
            }
        }

        /// <summary>
        /// The client's Prepared report: the barrier frame for the Prepared phase
        /// followed by its installed-checkpoint receipt. Null when the schema guard
        /// refuses, or when the attempt or receipt is absent. <see cref="WriteBarrier"/>
        /// still frames the bare phase; a bare Prepared is the old schema and no
        /// production sender writes it.
        /// </summary>
        public static byte[] WritePrepared(
            WorldEntryLoadAttempt attempt, WorldEntryInstalledReceipt receipt)
        {
            if (attempt == null || receipt == null ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;
            using (var writer = new MsgWriter(Op.WorldEntryBarrier, PreparedBytes))
            {
                WriteHeader(writer, attempt);
                writer.Write((byte)WorldEntryBarrierPhase.Prepared);
                writer.Write((byte)(receipt.HasCampaign ? 1 : 0));
                writer.WriteRaw(receipt.CampaignId.ToByteArray());
                writer.Write(receipt.Revision);
                writer.WriteRaw(receipt.GetManifestHash());
                writer.WriteRaw(receipt.GetOwnRecordDigest());
                return writer.ToArray();
            }
        }

        public static bool TryReadStart(
            ref MsgReader reader, out WorldEntryLoadAttempt attempt)
        {
            attempt = null;
            try
            {
                if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    reader.Op != Op.GameStart || reader.Length < MinStartBytes ||
                    reader.Length > MaxStartBytes || reader.Remaining != reader.Length - 1 ||
                    !TryReadHeader(ref reader, out ulong lobby, out ulong host,
                        out ulong epoch, out ulong generation, out ulong load))
                    return false;
                byte kind = reader.ReadByte();
                if (kind > 1) return false;
                int slotBytes = reader.ReadUInt16();
                // Derive the sole possible roster size from the exact remainder
                // before allocating string/roster buffers. Wire count must agree.
                int rosterBytes = reader.Remaining - slotBytes - 1;
                if (slotBytes > WorldEntryLoadAttempt.MaxSaveSlotBytes ||
                    rosterBytes < 8 ||
                    rosterBytes > WorldEntryLoadAttempt.MaxRosterCount * 8 ||
                    rosterBytes % 8 != 0)
                    return false;
                byte[] encodedSlot = reader.ReadRawBytes(slotBytes);
                if (encodedSlot.Length != slotBytes) return false;
                string slot = StrictUtf8.GetString(encodedSlot);
                int count = reader.ReadByte();
                if (count != rosterBytes / 8) return false;
                var roster = new ulong[count];
                ulong previous = 0UL;
                for (int i = 0; i < count; i++)
                {
                    ulong member = reader.ReadUInt64();
                    // Wire order is canonical; never normalize ambiguous frames.
                    if (member == 0UL || member <= previous) return false;
                    roster[i] = member;
                    previous = member;
                }
                if (reader.Remaining != 0 ||
                    !WorldEntryLoadAttempt.TryCreateDecoded(
                        lobby, host, epoch, generation, load, kind == 1, slot,
                        roster, out attempt) ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage())
                {
                    attempt = null;
                    return false;
                }
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        public static bool TryReadReady(
            ref MsgReader reader, WorldEntryLoadAttempt expectedAttempt)
        {
            try
            {
                if (expectedAttempt == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return false;
                bool matches = reader.Op == Op.ReadyToPlay &&
                    reader.Length == ReadyBytes && reader.Remaining == ReadyBytes - 1 &&
                    TryReadMatchingHeader(ref reader, expectedAttempt) && reader.Remaining == 0;
                return matches && WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() &&
                    WorldEntryLoadAttempt.EnsureRecordTypeCoverage();
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        public static bool TryReadBarrier(
            ref MsgReader reader, WorldEntryLoadAttempt expectedAttempt,
            out WorldEntryBarrierPhase phase)
        {
            phase = default(WorldEntryBarrierPhase);
            try
            {
                if (expectedAttempt == null || !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    reader.Op != Op.WorldEntryBarrier ||
                    reader.Length != BarrierBytes || reader.Remaining != BarrierBytes - 1 ||
                    !TryReadMatchingHeader(ref reader, expectedAttempt))
                    return false;
                byte value = reader.ReadByte();
                if (!IsValidPhase(value) || reader.Remaining != 0 ||
                    !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return false;
                phase = (WorldEntryBarrierPhase)value;
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>
        /// Reads a Prepared report for exactly <paramref name="expectedAttempt"/>.
        /// The frame has one canonical length. An absent campaign is the all-zero
        /// receipt and nothing else; a typed receipt names a nonzero campaign id,
        /// revision, manifest hash and own-record digest. The old 43-byte Prepared
        /// is refused here by its length, and every other phase by its phase byte.
        /// </summary>
        public static bool TryReadPrepared(
            ref MsgReader reader, WorldEntryLoadAttempt expectedAttempt,
            out WorldEntryInstalledReceipt receipt)
        {
            receipt = null;
            try
            {
                if (expectedAttempt == null || !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    reader.Op != Op.WorldEntryBarrier ||
                    reader.Length != PreparedBytes || reader.Remaining != PreparedBytes - 1 ||
                    !TryReadMatchingHeader(ref reader, expectedAttempt) ||
                    reader.ReadByte() != (byte)WorldEntryBarrierPhase.Prepared)
                    return false;
                byte kind = reader.ReadByte();
                byte[] campaign = reader.ReadRawBytes(WorldEntryInstalledReceipt.GuidBytes);
                ulong revision = reader.ReadUInt64();
                byte[] manifest = reader.ReadRawBytes(WorldEntryInstalledReceipt.HashBytes);
                byte[] ownRecord = reader.ReadRawBytes(WorldEntryInstalledReceipt.HashBytes);
                if (kind > 1 || reader.Remaining != 0 ||
                    campaign.Length != WorldEntryInstalledReceipt.GuidBytes ||
                    manifest.Length != WorldEntryInstalledReceipt.HashBytes ||
                    ownRecord.Length != WorldEntryInstalledReceipt.HashBytes)
                    return false;
                WorldEntryInstalledReceipt decoded;
                if (kind == 0)
                {
                    // Never normalize: a "no campaign" report with leftovers is malformed.
                    if (revision != 0UL || !WorldEntryInstalledReceipt.IsAllZero(campaign) ||
                        !WorldEntryInstalledReceipt.IsAllZero(manifest) ||
                        !WorldEntryInstalledReceipt.IsAllZero(ownRecord))
                        return false;
                    decoded = WorldEntryInstalledReceipt.NoCampaign;
                }
                else if (!WorldEntryInstalledReceipt.TryCreate(new Guid(campaign), revision,
                    manifest, ownRecord, out decoded))
                    return false;
                if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return false;
                receipt = decoded;
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static void WriteHeader(MsgWriter writer, WorldEntryLoadAttempt attempt)
        {
            writer.Write(Version);
            writer.Write(attempt.LobbyId);
            writer.Write(attempt.HostSteamId);
            writer.Write(attempt.SessionEpoch);
            writer.Write(attempt.WorldGenerationId);
            writer.Write(attempt.LoadId);
        }

        private static bool TryReadHeader(
            ref MsgReader reader, out ulong lobby, out ulong host, out ulong epoch,
            out ulong generation, out ulong load)
        {
            lobby = host = epoch = generation = load = 0UL;
            if (reader.ReadByte() != Version) return false;
            lobby = reader.ReadUInt64();
            host = reader.ReadUInt64();
            epoch = reader.ReadUInt64();
            generation = reader.ReadUInt64();
            load = reader.ReadUInt64();
            return lobby != 0UL && host != 0UL && epoch != 0UL &&
                generation != 0UL && load != 0UL;
        }

        private static bool TryReadMatchingHeader(ref MsgReader reader, WorldEntryLoadAttempt expected)
        {
            return TryReadHeader(ref reader, out ulong lobby, out ulong host,
                out ulong epoch, out ulong generation, out ulong load) &&
                lobby == expected.LobbyId && host == expected.HostSteamId &&
                epoch == expected.SessionEpoch &&
                generation == expected.WorldGenerationId && load == expected.LoadId;
        }

        private static bool IsValidPhase(byte value) =>
            value == (byte)WorldEntryBarrierPhase.Prepare ||
            value == (byte)WorldEntryBarrierPhase.Prepared ||
            value == (byte)WorldEntryBarrierPhase.Release;
    }
}
