using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Native-free grammar for the existing InventorySync snapshot v2 frame.
    /// The field layout and BinaryWriter-compatible string encoding are kept
    /// unchanged; this codec admits the complete bounded frame before callers
    /// may validate or materialize embedded Item JSON.
    /// </summary>
    internal static class InventorySnapshotV2Codec
    {
        internal const int MaxFrameBytes = 1024 * 1024;
        // v2 fixed header plus a required, empty drops count for a full host
        // baseline with no toolbar or WGO entries.
        internal const int MinimumFullSnapshotPayloadBytes = 24;
        internal const int MaxWgoEntries = 4096;
        internal const int MaxDropEntries = 4096;
        internal const int MaxToolbarSlots = 16;
        internal const int MaxSecondaryItems = 256;

        private const byte Version = 2;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal sealed class Snapshot
        {
            public byte Version;
            public ulong OriginSteamId;
            public uint Sequence;
            public bool IsFull;
            public bool HasToolbar;
            public bool HasDrops;
            public bool HasChanges;
            public List<string> ToolbarItems = new List<string>();
            public List<WgoEntry> WgoEntries = new List<WgoEntry>();
            public List<DropEntry> Drops = new List<DropEntry>();
            public string ToolbarFingerprint = string.Empty;
            public string DropsFingerprint = string.Empty;
            public string Fingerprint = string.Empty;
            public int DiagnosticEligibleWgoCount = 0;
            public int DiagnosticFullEntryCount = 0;
            public int DiagnosticExplicitDirtyCount = 0;
            public int DiagnosticMissingBaselineCount = 0;
            public int DiagnosticFingerprintChangedCount = 0;
            public List<string> DiagnosticDirtyEntries = null;
            public string DiagnosticDropsChange = string.Empty;
        }

        internal sealed class WgoEntry
        {
            public string Key = string.Empty;
            public bool IsLocalPlayerInventory;
            public long UniqueId;
            public string ObjId;
            public string CustomTag;
            public Vector3Value Position;
            public string ItemJson;
            public List<string> SecondaryItemJsons = new List<string>();
            public string Fingerprint = string.Empty;
        }

        internal sealed class DropEntry
        {
            public string NetId;
            public string ItemJson;
            public Vector3Value Position;
            public string ZoneId;
            public string Fingerprint = string.Empty;
        }

        internal struct Vector3Value
        {
            public float X;
            public float Y;
            public float Z;
        }

        internal static bool EnsureFieldCoverage() =>
            StateFieldManifest.Validate(StateFieldManifest.InventorySnapshotPayloadId).Length == 0 &&
            StateFieldManifest.Validate(StateFieldManifest.InventoryWgoEntryPayloadId).Length == 0 &&
            StateFieldManifest.Validate(StateFieldManifest.InventoryDropEntryPayloadId).Length == 0 &&
            InventorySnapshotV2WireProtocolVocabulary.EnsureAllCoverage(
                typeof(Snapshot),
                typeof(WgoEntry),
                typeof(DropEntry),
                typeof(Vector3Value));

        internal static bool TryEncode(Snapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!EnsureFieldCoverage() || !CanEncode(snapshot))
                return false;

            try
            {
                using (var stream = new MemoryStream(4096))
                using (var writer = new BinaryWriter(stream, StrictUtf8, true))
                {
                    writer.Write(snapshot.Version);
                    writer.Write(snapshot.OriginSteamId);
                    writer.Write(snapshot.Sequence);
                    writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);
                    writer.Write(snapshot.HasToolbar ? (byte)1 : (byte)0);
                    if (snapshot.HasToolbar)
                    {
                        writer.Write(snapshot.ToolbarItems.Count);
                        for (int i = 0; i < snapshot.ToolbarItems.Count; i++)
                            WriteText(writer, snapshot.ToolbarItems[i]);
                    }

                    writer.Write(snapshot.WgoEntries.Count);
                    for (int i = 0; i < snapshot.WgoEntries.Count; i++)
                        WriteWgoEntry(writer, snapshot.WgoEntries[i]);

                    writer.Write(snapshot.HasDrops ? (byte)1 : (byte)0);
                    if (snapshot.HasDrops)
                    {
                        writer.Write(snapshot.Drops.Count);
                        for (int i = 0; i < snapshot.Drops.Count; i++)
                            WriteDropEntry(writer, snapshot.Drops[i]);
                    }

                    writer.Flush();
                    if (stream.Length <= 0 || stream.Length > MaxFrameBytes)
                        return false;
                    payload = stream.ToArray();
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                                      ex is ArgumentException ||
                                      ex is EncoderFallbackException || ex is OverflowException)
            {
                return false;
            }
        }

        internal static bool TryDecode(byte[] payload, out Snapshot snapshot)
        {
            snapshot = null;
            if (!EnsureFieldCoverage() || payload == null || payload.Length == 0 ||
                payload.Length > MaxFrameBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream, StrictUtf8, true))
                {
                    var candidate = new Snapshot { Version = reader.ReadByte() };
                    if (candidate.Version != Version)
                        return false;

                    candidate.OriginSteamId = reader.ReadUInt64();
                    candidate.Sequence = reader.ReadUInt32();
                    candidate.IsFull = ReadBoolean(reader);
                    candidate.HasToolbar = ReadBoolean(reader);
                    if (candidate.HasToolbar)
                    {
                        int toolbarCount = ReadCount(reader, MaxToolbarSlots);
                        candidate.ToolbarItems = new List<string>(toolbarCount);
                        for (int i = 0; i < toolbarCount; i++)
                            candidate.ToolbarItems.Add(ReadText(reader));
                    }

                    int wgoCount = ReadCount(reader, MaxWgoEntries);
                    candidate.WgoEntries = new List<WgoEntry>(wgoCount);
                    for (int i = 0; i < wgoCount; i++)
                        candidate.WgoEntries.Add(ReadWgoEntry(reader));

                    candidate.HasDrops = ReadBoolean(reader);
                    if (candidate.HasDrops)
                    {
                        int dropCount = ReadCount(reader, MaxDropEntries);
                        candidate.Drops = new List<DropEntry>(dropCount);
                        for (int i = 0; i < dropCount; i++)
                            candidate.Drops.Add(ReadDropEntry(reader));
                    }

                    if (stream.Position != stream.Length)
                        return false;
                    candidate.HasChanges = candidate.IsFull || candidate.HasToolbar ||
                        candidate.WgoEntries.Count > 0 || candidate.HasDrops;
                    snapshot = candidate;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                                      ex is ArgumentException ||
                                      ex is DecoderFallbackException || ex is OverflowException)
            {
                snapshot = null;
                return false;
            }
        }

        /// <summary>
        /// Validates the exact existing v2 grammar for a targeted host baseline.
        /// The caller supplies the outer session-bound host identity because
        /// v2 itself has no lobby, actor or application-epoch fields.
        /// </summary>
        internal static bool TryDecodeFullHostBaseline(
            byte[] payload,
            ulong expectedHostSteamId,
            out Snapshot snapshot)
        {
            snapshot = null;
            if (expectedHostSteamId == 0UL ||
                payload == null || payload.Length < MinimumFullSnapshotPayloadBytes ||
                !TryDecode(payload, out Snapshot candidate) ||
                candidate.OriginSteamId != expectedHostSteamId ||
                candidate.Sequence == 0U || !candidate.IsFull ||
                candidate.HasToolbar || !candidate.HasDrops ||
                !TryAssignAndValidateBaselineTargets(candidate))
                return false;
            snapshot = candidate;
            return true;
        }

        private static bool TryAssignAndValidateBaselineTargets(Snapshot snapshot)
        {
            if (snapshot?.WgoEntries == null || snapshot.Drops == null)
                return false;
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                WgoEntry entry = snapshot.WgoEntries[i];
                // The v2 body omits the local selector Key; reconstruct it
                // using the same precedence and position projection as the
                // native receiver before checking for duplicate targets.
                if (entry == null || entry.IsLocalPlayerInventory)
                    return false;
                entry.Key = entry.UniqueId > 0L
                    ? "u:" + entry.UniqueId.ToString(CultureInfo.InvariantCulture)
                    : !string.IsNullOrEmpty(entry.CustomTag)
                        ? "t:" + entry.CustomTag
                        : string.Format(CultureInfo.InvariantCulture,
                            "p:{0}:{1:F1}:{2:F1}", entry.ObjId ?? string.Empty,
                            entry.Position.X, entry.Position.Y);
            }
            for (int i = 0; i < snapshot.Drops.Count; i++)
                if (snapshot.Drops[i] == null ||
                    !IsCanonicalBaselineDropId(snapshot.Drops[i].NetId))
                    return false;
            return InventorySnapshotV2ReceiveFlow.TryValidateUniqueTargets(snapshot);
        }

        private static bool IsCanonicalBaselineDropId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 32)
                return false;
            int separator = id.IndexOf(':');
            if (separator <= 0 || separator == id.Length - 1)
                return false;
            return ulong.TryParse(id.Substring(0, separator), NumberStyles.None,
                       CultureInfo.InvariantCulture, out ulong owner) && owner != 0UL &&
                   uint.TryParse(id.Substring(separator + 1), NumberStyles.None,
                       CultureInfo.InvariantCulture, out uint serial) && serial != 0U &&
                   id == owner.ToString(CultureInfo.InvariantCulture) + ":" +
                       serial.ToString(CultureInfo.InvariantCulture);
        }

        private static bool CanEncode(Snapshot snapshot)
        {
            if (snapshot == null || snapshot.Version != Version ||
                snapshot.WgoEntries == null || snapshot.Drops == null ||
                snapshot.ToolbarItems == null ||
                snapshot.WgoEntries.Count > MaxWgoEntries ||
                (snapshot.HasToolbar && snapshot.ToolbarItems.Count > MaxToolbarSlots) ||
                (snapshot.HasDrops && snapshot.Drops.Count > MaxDropEntries))
                return false;

            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                WgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null || entry.SecondaryItemJsons == null ||
                    entry.SecondaryItemJsons.Count > MaxSecondaryItems ||
                    !IsFinite(entry.Position.X) || !IsFinite(entry.Position.Y) ||
                    !IsFinite(entry.Position.Z))
                    return false;
            }
            for (int i = 0; snapshot.HasDrops && i < snapshot.Drops.Count; i++)
            {
                DropEntry entry = snapshot.Drops[i];
                if (entry == null || !IsFinite(entry.Position.X) ||
                    !IsFinite(entry.Position.Y) || !IsFinite(entry.Position.Z))
                    return false;
            }
            return true;
        }

        private static void WriteWgoEntry(BinaryWriter writer, WgoEntry entry)
        {
            writer.Write(entry.UniqueId);
            WriteText(writer, entry.ObjId);
            WriteText(writer, entry.CustomTag);
            writer.Write(entry.IsLocalPlayerInventory ? (byte)1 : (byte)0);
            WriteVector3(writer, entry.Position);
            WriteText(writer, entry.ItemJson);
            writer.Write(entry.SecondaryItemJsons.Count);
            for (int i = 0; i < entry.SecondaryItemJsons.Count; i++)
                WriteText(writer, entry.SecondaryItemJsons[i]);
        }

        private static WgoEntry ReadWgoEntry(BinaryReader reader)
        {
            var entry = new WgoEntry
            {
                UniqueId = reader.ReadInt64(),
                ObjId = ReadText(reader),
                CustomTag = ReadText(reader),
                IsLocalPlayerInventory = ReadBoolean(reader),
                Position = ReadVector3(reader),
                ItemJson = ReadText(reader)
            };
            int secondaryCount = ReadCount(reader, MaxSecondaryItems);
            entry.SecondaryItemJsons = new List<string>(secondaryCount);
            for (int i = 0; i < secondaryCount; i++)
                entry.SecondaryItemJsons.Add(ReadText(reader));
            return entry;
        }

        private static void WriteDropEntry(BinaryWriter writer, DropEntry entry)
        {
            WriteText(writer, entry.NetId);
            WriteText(writer, entry.ItemJson);
            WriteVector3(writer, entry.Position);
            WriteText(writer, entry.ZoneId);
        }

        private static DropEntry ReadDropEntry(BinaryReader reader) => new DropEntry
        {
            NetId = ReadText(reader),
            ItemJson = ReadText(reader),
            Position = ReadVector3(reader),
            ZoneId = ReadText(reader)
        };

        private static void WriteVector3(BinaryWriter writer, Vector3Value value)
        {
            if (!IsFinite(value.X) || !IsFinite(value.Y) || !IsFinite(value.Z))
                throw new InvalidDataException("Inventory vector is not finite.");
            writer.Write(value.X);
            writer.Write(value.Y);
            writer.Write(value.Z);
        }

        private static Vector3Value ReadVector3(BinaryReader reader)
        {
            var value = new Vector3Value
            {
                X = reader.ReadSingle(),
                Y = reader.ReadSingle(),
                Z = reader.ReadSingle()
            };
            if (!IsFinite(value.X) || !IsFinite(value.Y) || !IsFinite(value.Z))
                throw new InvalidDataException("Inventory vector is not finite.");
            return value;
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            value = value ?? string.Empty;
            int byteCount = StrictUtf8.GetByteCount(value);
            int prefixLength = Get7BitEncodedIntLength(byteCount);
            Stream stream = writer.BaseStream;
            if (stream == null || stream.Position < 0 ||
                stream.Position + prefixLength + (long)byteCount > MaxFrameBytes)
                throw new InvalidDataException("Inventory text exceeds its frame bound.");

            // Check the cumulative frame before allocating the UTF-8 buffer.
            byte[] bytes = StrictUtf8.GetBytes(value);
            if (bytes.Length != byteCount)
                throw new InvalidDataException("Inventory text length changed during encoding.");
            Write7BitEncodedInt(writer, bytes.Length);
            writer.Write(bytes);
        }

        private static int Get7BitEncodedIntLength(int value)
        {
            int length = 1;
            while (value >= 0x80)
            {
                value >>= 7;
                length++;
            }
            return length;
        }

        private static string ReadText(BinaryReader reader)
        {
            int byteCount = Read7BitEncodedInt(reader);
            long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
            if (byteCount < 0 || byteCount > MaxFrameBytes || byteCount > remaining)
                throw new InvalidDataException("Inventory string exceeds its frame bound.");
            byte[] bytes = reader.ReadBytes(byteCount);
            if (bytes.Length != byteCount)
                throw new EndOfStreamException();
            return StrictUtf8.GetString(bytes);
        }

        private static int ReadCount(BinaryReader reader, int maximum)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > maximum)
                throw new InvalidDataException("Inventory count exceeds its bound.");
            return count;
        }

        private static bool ReadBoolean(BinaryReader reader)
        {
            byte value = reader.ReadByte();
            if (value > 1)
                throw new InvalidDataException("Inventory boolean is not canonical.");
            return value == 1;
        }

        private static int Read7BitEncodedInt(BinaryReader reader)
        {
            int value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                byte part = reader.ReadByte();
                if (shift == 28 && part > 7)
                    throw new InvalidDataException("Inventory string length overflows.");
                value |= (part & 0x7f) << shift;
                if ((part & 0x80) == 0)
                {
                    if (shift > 0 && part == 0)
                        throw new InvalidDataException("Inventory string length is not canonical.");
                    return value;
                }
            }
            throw new InvalidDataException("Inventory string length is malformed.");
        }

        private static void Write7BitEncodedInt(BinaryWriter writer, int value)
        {
            uint remaining = unchecked((uint)value);
            while (remaining >= 0x80)
            {
                writer.Write((byte)(remaining | 0x80));
                remaining >>= 7;
            }
            writer.Write((byte)remaining);
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// Admission facts come from the active transport/session, never from v2
    /// payload claims. The source frame has no epoch, so this cannot identify a
    /// replay from an earlier session by bytes alone.
    /// </summary>
    internal static class InventorySnapshotV2Admission
    {
        internal static bool TryAdmitSender(
            ulong senderSteamId,
            ulong localSteamId,
            ulong hostSteamId,
            bool localIsHost,
            bool senderIsAuthenticatedMember)
        {
            if (senderSteamId == 0 || localSteamId == 0 || hostSteamId == 0 ||
                senderSteamId == localSteamId || !senderIsAuthenticatedMember)
                return false;
            return localIsHost
                ? localSteamId == hostSteamId
                : senderSteamId == hostSteamId && localSteamId != hostSteamId;
        }

        internal static bool TryAdmitDecoded(
            InventorySnapshotV2Codec.Snapshot snapshot,
            ulong senderSteamId,
            ulong localSteamId)
        {
            // Drop direction is rejected separately so the authenticated-host
            // refusal can retain its bounded per-peer diagnostic. This method
            // verifies identity only; it never grants client drop authority.
            return snapshot != null && senderSteamId != 0 && localSteamId != 0 &&
                senderSteamId != localSteamId && snapshot.OriginSteamId == senderSteamId;
        }
    }

    /// <summary>
    /// Tiny production-used callback boundary for snapshot receive preparation.
    /// It stops on either side of each callback-capable read and does not publish
    /// prepared values when the captured scope becomes stale.
    /// </summary>
    internal static class InventorySnapshotV2ReceiveFlow
    {
        /// <summary>
        /// Suppress only unchanged snapshots that carry no explicitly dirty
        /// campaign row. A locally dirty row is an explicit retry obligation
        /// even when its cheap aggregate fingerprint equals the last send.
        /// Empty/no-row retries remain de-duplicated.
        /// </summary>
        internal static bool ShouldSuppressDuplicateSnapshot(
            bool forceSend,
            string candidateFingerprint,
            string lastSentFingerprint,
            InventorySnapshotV2Codec.Snapshot snapshot,
            ISet<string> locallyMutatedKeys,
            ISet<string> extraDirtyKeys)
        {
            if (forceSend ||
                !string.Equals(
                    candidateFingerprint,
                    lastSentFingerprint,
                    StringComparison.Ordinal) ||
                snapshot?.WgoEntries == null)
                return false;

            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventorySnapshotV2Codec.WgoEntry entry = snapshot.WgoEntries[i];
                if (entry != null && !string.IsNullOrEmpty(entry.Key) &&
                    ((locallyMutatedKeys != null &&
                      locallyMutatedKeys.Contains(entry.Key)) ||
                     (extraDirtyKeys != null &&
                      extraDirtyKeys.Contains(entry.Key))))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Production receive-stage runner: prepare all callback-capable inputs,
        /// run pre-install effects, install, run post-install effects, and only
        /// then publish caller-owned cursor/baseline state. Every delegate is
        /// fenced before and after invocation. The final publish delegate must
        /// be passive (no native callbacks, sends, or arbitrary game code).
        /// </summary>
        internal static bool TryRun<TPrepared>(
            Func<bool> isCurrent,
            Func<TPrepared> prepare,
            Func<TPrepared, bool> beforeApply,
            Func<TPrepared, bool> apply,
            Func<TPrepared, bool> afterApply,
            Func<TPrepared, bool> publish,
            out TPrepared prepared)
        {
            prepared = default(TPrepared);
            if (isCurrent == null || prepare == null || beforeApply == null ||
                apply == null || afterApply == null || publish == null ||
                !TryRead(isCurrent, prepare, out TPrepared candidate))
                return false;
            if (ReferenceEquals(candidate, null))
                return false;

            if (!TryRead(isCurrent, () => beforeApply(candidate), out bool beforeApplied) ||
                !beforeApplied ||
                !TryRead(isCurrent, () => apply(candidate), out bool applied) ||
                !applied ||
                !TryRead(isCurrent, () => afterApply(candidate), out bool afterApplied) ||
                !afterApplied || !SafeCurrent(isCurrent))
                return false;

            // Publish contains only synchronous local bookkeeping. Do not run
            // callback-capable lease queries after committing its cursor/baseline.
            if (!publish(candidate))
                return false;
            prepared = candidate;
            return true;
        }

        /// <summary>
        /// Concrete final publication shared by InventorySync and its portable
        /// lifecycle harness. Client proposals only advance the host-canonical
        /// baseline after install; fingerprints captured after the pre-install
        /// flush are restored over that incoming baseline so pending local keys
        /// remain optimistic. The lane cursor is committed before these
        /// callback-free dictionary writes, and never on an earlier phase.
        /// </summary>
        internal static bool TryPublish(
            InventorySnapshotV2Codec.Snapshot snapshot,
            bool localIsHost,
            IDictionary<string, string> hostBaselineWgoFingerprints,
            ref string hostBaselineDropsFingerprint,
            ref bool hasHostBaseline,
            IDictionary<string, string> postFlushPendingBaselines,
            IDictionary<ulong, uint> lastReceivedSequenceByOrigin,
            InventorySnapshotV2ReceiveLane lane,
            ulong sessionEpoch,
            ulong operation,
            string seededLastSentFingerprint,
            ref string lastSentFingerprint)
        {
            if (snapshot == null || hostBaselineWgoFingerprints == null ||
                lastReceivedSequenceByOrigin == null || lane == null ||
                snapshot.Sequence == 0U || snapshot.OriginSteamId == 0UL ||
                !lane.TryCommit(
                    snapshot.OriginSteamId,
                    snapshot.Sequence,
                    sessionEpoch,
                    operation))
                return false;

            if (!localIsHost)
            {
                if (snapshot.IsFull)
                    hostBaselineWgoFingerprints.Clear();
                for (int i = 0; i < snapshot.WgoEntries.Count; i++)
                {
                    InventorySnapshotV2Codec.WgoEntry entry = snapshot.WgoEntries[i];
                    if (entry != null && !string.IsNullOrEmpty(entry.Key))
                        hostBaselineWgoFingerprints[entry.Key] = entry.Fingerprint;
                }
                if (snapshot.IsFull || snapshot.HasDrops)
                    hostBaselineDropsFingerprint = snapshot.DropsFingerprint;
                if (postFlushPendingBaselines != null)
                {
                    foreach (KeyValuePair<string, string> pending in postFlushPendingBaselines)
                        hostBaselineWgoFingerprints[pending.Key] = pending.Value;
                }
                hasHostBaseline = true;
                if (seededLastSentFingerprint != null)
                    lastSentFingerprint = seededLastSentFingerprint;
            }

            lastReceivedSequenceByOrigin[snapshot.OriginSteamId] = snapshot.Sequence;
            return true;
        }

        internal static bool ExcludePendingClientKeys(
            InventorySnapshotV2Codec.Snapshot snapshot,
            ISet<string> pendingKeys)
        {
            if (snapshot == null || snapshot.WgoEntries == null || pendingKeys == null)
                return false;
            if (pendingKeys.Count == 0)
                return true;

            var nonConflictingEntries =
                new List<InventorySnapshotV2Codec.WgoEntry>(snapshot.WgoEntries.Count);
            for (int index = 0; index < snapshot.WgoEntries.Count; index++)
            {
                InventorySnapshotV2Codec.WgoEntry entry = snapshot.WgoEntries[index];
                if (entry == null)
                    return false;
                if (!pendingKeys.Contains(entry.Key))
                    nonConflictingEntries.Add(entry);
            }
            snapshot.WgoEntries = nonConflictingEntries;
            return true;
        }

        internal static bool TryRead<T>(Func<bool> isCurrent, Func<T> read, out T value)
        {
            value = default(T);
            if (isCurrent == null || read == null || !SafeCurrent(isCurrent))
                return false;
            T candidate = read();
            if (!SafeCurrent(isCurrent))
                return false;
            value = candidate;
            return true;
        }

        // Preserve the original entry-agnostic contract for source-linked
        // callers. Production receive paths that need chest target binding use
        // the entry-aware overload below; this adapter retains the historical
        // strict callback for both WGO and drop documents.
        internal static bool TryValidateSerializedItems(
            InventorySnapshotV2Codec.Snapshot snapshot,
            Func<string, bool> validateItemJson)
        {
            if (snapshot == null || validateItemJson == null)
                return false;
            return TryValidateSerializedItems(
                snapshot,
                (entry, _, json) => validateItemJson(json),
                validateItemJson);
        }

        /// <summary>
        /// The shared v2 item traversal with an entry-aware WGO validator.
        /// Legacy player rows and empty slots retain the original skip behavior;
        /// drops stay on their separate strict validator.
        /// </summary>
        internal static bool TryValidateSerializedItems(
            InventorySnapshotV2Codec.Snapshot snapshot,
            Func<InventorySnapshotV2Codec.WgoEntry, bool, string, bool> validateWgoItemJson,
            Func<string, bool> validateDropItemJson)
        {
            if (snapshot == null || validateWgoItemJson == null ||
                validateDropItemJson == null)
                return false;
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventorySnapshotV2Codec.WgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null)
                    return false;
                // Protocol-v2 carried-player records are legacy and never enter
                // the campaign mutation lane; their personal data is not inspected.
                if (entry.IsLocalPlayerInventory)
                    continue;
                if (!ValidateJson(entry.ItemJson,
                        json => validateWgoItemJson(entry, true, json)))
                    return false;
                for (int j = 0; j < entry.SecondaryItemJsons.Count; j++)
                    if (!ValidateJson(entry.SecondaryItemJsons[j],
                            json => validateWgoItemJson(entry, false, json)))
                        return false;
            }
            if (snapshot.HasDrops)
            {
                for (int i = 0; i < snapshot.Drops.Count; i++)
                {
                    InventorySnapshotV2Codec.DropEntry entry = snapshot.Drops[i];
                    if (entry == null ||
                        !ValidateJson(entry.ItemJson, validateDropItemJson))
                        return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Reject duplicate campaign targets before native Item construction.
        /// Legacy local-player rows remain ignored, and old drop rows without a
        /// network identity remain valid but cannot alias an identified drop.
        /// </summary>
        internal static bool TryValidateUniqueTargets(
            InventorySnapshotV2Codec.Snapshot snapshot)
        {
            if (snapshot == null || snapshot.WgoEntries == null || snapshot.Drops == null)
                return false;

            var wgoKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventorySnapshotV2Codec.WgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null)
                    return false;
                if (entry.IsLocalPlayerInventory)
                    continue;
                if (string.IsNullOrEmpty(entry.Key) || !wgoKeys.Add(entry.Key))
                    return false;
            }

            var dropIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Drops.Count; i++)
            {
                InventorySnapshotV2Codec.DropEntry entry = snapshot.Drops[i];
                if (entry == null)
                    return false;
                if (!string.IsNullOrEmpty(entry.NetId) && !dropIds.Add(entry.NetId))
                    return false;
            }
            return true;
        }

        private static bool ValidateJson(string json, Func<string, bool> validateItemJson) =>
            string.IsNullOrEmpty(json) || validateItemJson(json);

        private static bool SafeCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Session-scoped receive high-water lane. Reservation is distinct from
    /// commitment: a refused parse/materialization/install can release its
    /// reservation for retry, while a nested newer packet supersedes an older
    /// operation even when both came from different authenticated peers.
    /// </summary>
    internal sealed class InventorySnapshotV2ReceiveLane
    {
        private sealed class Window
        {
            internal ulong SessionEpoch;
            internal uint CommittedSequence;
            internal uint AdmittedSequence;
            internal ulong Operation;
        }

        private readonly object sync = new object();
        private readonly Dictionary<ulong, Window> windows =
            new Dictionary<ulong, Window>();
        private ulong nextOperation;
        private ulong currentOperation;

        internal bool TryReserve(
            ulong originSteamId,
            uint sequence,
            ulong sessionEpoch,
            out ulong operation)
        {
            operation = 0UL;
            if (originSteamId == 0UL || sequence == 0U || sessionEpoch == 0UL)
                return false;
            lock (sync)
            {
                if (!windows.TryGetValue(originSteamId, out Window window) ||
                    window.SessionEpoch != sessionEpoch)
                {
                    window = new Window { SessionEpoch = sessionEpoch };
                    windows[originSteamId] = window;
                }
                if (sequence <= window.CommittedSequence ||
                    sequence <= window.AdmittedSequence)
                    return false;

                nextOperation = nextOperation == ulong.MaxValue
                    ? 1UL
                    : nextOperation + 1UL;
                if (nextOperation == 0UL)
                    nextOperation = 1UL;
                operation = nextOperation;
                currentOperation = operation;
                window.AdmittedSequence = sequence;
                window.Operation = operation;
                return true;
            }
        }

        internal bool IsCurrent(
            ulong originSteamId,
            uint sequence,
            ulong sessionEpoch,
            ulong operation)
        {
            if (operation == 0UL)
                return false;
            lock (sync)
            {
                return windows.TryGetValue(originSteamId, out Window window) &&
                       window.SessionEpoch == sessionEpoch &&
                       window.AdmittedSequence == sequence &&
                       window.Operation == operation &&
                       currentOperation == operation;
            }
        }

        internal bool TryCommit(
            ulong originSteamId,
            uint sequence,
            ulong sessionEpoch,
            ulong operation)
        {
            lock (sync)
            {
                if (!windows.TryGetValue(originSteamId, out Window window) ||
                    window.SessionEpoch != sessionEpoch ||
                    window.AdmittedSequence != sequence ||
                    window.Operation != operation || currentOperation != operation ||
                    operation == 0UL ||
                    sequence <= window.CommittedSequence)
                    return false;
                window.CommittedSequence = sequence;
                window.AdmittedSequence = sequence;
                // Invalidate any retained operation token after successful
                // publication; a future packet must reserve a fresh operation.
                nextOperation = nextOperation == ulong.MaxValue
                    ? 1UL
                    : nextOperation + 1UL;
                if (nextOperation == 0UL)
                    nextOperation = 1UL;
                window.Operation = nextOperation;
                currentOperation = 0UL;
                return true;
            }
        }

        internal void Release(
            ulong originSteamId,
            uint sequence,
            ulong sessionEpoch,
            ulong operation)
        {
            lock (sync)
            {
                if (!windows.TryGetValue(originSteamId, out Window window) ||
                    window.SessionEpoch != sessionEpoch ||
                    window.AdmittedSequence != sequence ||
                    window.Operation != operation ||
                    operation == 0UL ||
                    sequence <= window.CommittedSequence)
                    return;
                window.AdmittedSequence = window.CommittedSequence;
                window.Operation = 0UL;
                if (currentOperation == operation)
                    currentOperation = 0UL;
            }
        }

        /// <summary>
        /// Retires one released origin's window. Its next membership restarts
        /// the sequence at one, which the old committed mark would refuse until
        /// the new counter passed it. An operation still in flight for that
        /// origin loses its window, so it is no longer current and cannot
        /// commit. Other origins and the operation counter are untouched, so
        /// no operation token is ever issued twice.
        /// </summary>
        internal bool Forget(ulong originSteamId)
        {
            if (originSteamId == 0UL)
                return false;
            lock (sync)
            {
                return windows.Remove(originSteamId);
            }
        }

        internal void Clear()
        {
            lock (sync)
            {
                windows.Clear();
                nextOperation = nextOperation == ulong.MaxValue
                    ? 1UL
                    : nextOperation + 1UL;
                if (nextOperation == 0UL)
                    nextOperation = 1UL;
                currentOperation = 0UL;
            }
        }
    }
}
