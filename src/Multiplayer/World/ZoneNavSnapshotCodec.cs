using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed class ZoneNavPointSnapshot
    {
        public string Tag { get; }
        public bool Enabled { get; }
        public ZoneNavPointSnapshot(string tag, bool enabled)
        {
            if (!Ownership.ZoneNavSnapshotWireProtocolVocabulary.EnsurePointCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage is unavailable.");
            Tag = tag; Enabled = enabled;
        }
    }

    internal sealed class ZoneNavWorldZoneSnapshot
    {
        public string Id { get; }
        public ulong LayoutHash { get; }
        public IList<bool> CachedColliders { get; }
        public IList<bool> RootColliders { get; }
        // Host-sent WGO unique ids of this zone's members, strictly ascending.
        // Null means the host omitted this zone's list (a bound was reached); the
        // receiver keeps its own membership for that zone.
        public IList<long> Members { get; }
        public ZoneNavWorldZoneSnapshot(string id, ulong layoutHash, IList<bool> cachedColliders, IList<bool> rootColliders,
            IList<long> members)
        {
            if (!Ownership.ZoneNavSnapshotWireProtocolVocabulary.EnsureWorldZoneCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage is unavailable.");
            Id = id; LayoutHash = layoutHash;
            CachedColliders = cachedColliders == null ? null : new List<bool>(cachedColliders).AsReadOnly();
            RootColliders = rootColliders == null ? null : new List<bool>(rootColliders).AsReadOnly();
            Members = members == null ? null : new List<long>(members).AsReadOnly();
            if (!Ownership.ZoneNavSnapshotWireProtocolVocabulary.EnsureWorldZoneCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage changed during record capture.");
        }
    }

    internal sealed class ZoneNavSnapshot
    {
        public uint Sequence { get; }
        public IList<string> KnownZones { get; }
        public ulong LayoutHash { get; }
        public IList<ZoneNavPointSnapshot> Points { get; }
        public bool TeleportLocked { get; }
        public int TeleportLockParam { get; }
        public IList<ZoneNavWorldZoneSnapshot> WorldZones { get; }
        internal static bool EnsureRecordTypeCoverage() =>
            Ownership.ZoneNavSnapshotWireProtocolVocabulary.EnsureAllCoverage();
        internal ZoneNavSnapshot(uint sequence, IList<string> zones, ulong layoutHash,
            IList<ZoneNavPointSnapshot> points, bool teleportLocked, int teleportLockParam)
            : this(sequence, zones, layoutHash, points, teleportLocked, teleportLockParam, new ZoneNavWorldZoneSnapshot[0]) { }
        internal ZoneNavSnapshot(uint sequence, IList<string> zones, ulong layoutHash,
            IList<ZoneNavPointSnapshot> points, bool teleportLocked, int teleportLockParam,
            IList<ZoneNavWorldZoneSnapshot> worldZones)
        {
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage is unavailable.");
            Sequence = sequence; KnownZones = new List<string>(zones).AsReadOnly(); LayoutHash = layoutHash;
            Points = new List<ZoneNavPointSnapshot>(points).AsReadOnly();
            TeleportLocked = teleportLocked; TeleportLockParam = teleportLockParam;
            WorldZones = worldZones == null ? null : new List<ZoneNavWorldZoneSnapshot>(worldZones).AsReadOnly();
            if (!EnsureRecordTypeCoverage())
                throw new InvalidOperationException("ZoneNav wire-record coverage changed during record capture.");
        }
    }

    /// <summary>
    /// Strict, detached v3 full snapshot. Both indexed bits and the entire
    /// tag fallback are validated before publication, regardless of local layout.
    /// LayoutHash is opaque: its native calculation also includes names absent
    /// from this wire. Empty/duplicate point tags and ordered WorldZone IDs are
    /// legitimate; known zones are ordinal-unique. WorldZone hashes describe the
    /// native hierarchy/component write-set and are likewise opaque to this codec.
    /// </summary>
    internal static class ZoneNavSnapshotCodec
    {
        internal static bool EnsureWireFieldCoverage() => ZoneNavSnapshot.EnsureRecordTypeCoverage();
        public const byte PayloadVersion = 4;
        // Chosen bounds, not measured: a zone's member count in the game is
        // not recorded in the repo. Each member is 8 bytes on the wire, so the
        // total stays inside MaxFullSnapshotBytes and MaxCompressedSnapshotBytes
        // for the worst case in the portable frame test. Live checks open.
        public const int MaxWorldZoneMembersPerZone = 1024;
        public const int MaxWorldZoneMembers = 8192;
        // Sentinel member count in the v4 layout: the zone's list is omitted.
        public const ushort MembersOmittedCount = 0xFFFF;
        public const int HeaderBytes = 14;
        public const int MaxZones = 128;
        // The shipped game plus loaded subscenes has 2,159 GD points in the
        // two-player intro logs. Keep a finite headroom for later subscenes;
        // complete raw/compressed byte limits still bound the entire frame.
        public const int MaxGDPoints = 4096;
        public const int MaxWorldZones = 1024;
        public const int MaxWorldZoneColliders = 8192;
        public const int MaxWorldZoneCollidersPerZone = 4096;
        public const int MaxFullSnapshotBytes = 256 * 1024;
        public const int MaxCompressedSnapshotBytes = 128 * 1024;
        public const int MaxPayloadBytes = HeaderBytes + MaxCompressedSnapshotBytes;
        public const int MaxStringBytes = 1024;
        public const int MinimumFullSnapshotBytes = 25;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool TryCreate(uint sequence, IList<string> knownZones, ulong layoutHash,
            IList<ZoneNavPointSnapshot> points, bool teleportLocked, int teleportLockParam, out ZoneNavSnapshot snapshot)
            => TryCreate(sequence, knownZones, layoutHash, points, teleportLocked, teleportLockParam,
                new ZoneNavWorldZoneSnapshot[0], out snapshot);

        public static bool TryCreate(uint sequence, IList<string> knownZones, ulong layoutHash,
            IList<ZoneNavPointSnapshot> points, bool teleportLocked, int teleportLockParam,
            IList<ZoneNavWorldZoneSnapshot> worldZones, out ZoneNavSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage()) return false;
            try
            {
                if (knownZones == null || points == null || worldZones == null || knownZones.Count > MaxZones ||
                    points.Count > MaxGDPoints || worldZones.Count > MaxWorldZones) return false;
                var zones = new List<string>(knownZones);
                var frozenPoints = new List<ZoneNavPointSnapshot>(points);
                var frozenWorldZones = new List<ZoneNavWorldZoneSnapshot>(worldZones);
                if (!EnsureWireFieldCoverage()) return false;
                if (zones.Count > MaxZones || frozenPoints.Count > MaxGDPoints || frozenWorldZones.Count > MaxWorldZones) return false;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                int bytes = MinimumFullSnapshotBytes + (frozenPoints.Count + 7) / 8;
                foreach (string zone in zones)
                {
                    if (zone == null || !seen.Add(zone)) return false;
                    bytes += StringSize(zone);
                }
                foreach (var point in frozenPoints)
                {
                    if (point == null || point.Tag == null) return false;
                    bytes += StringSize(point.Tag) + 1;
                }
                int colliderCount = 0, memberCount = 0;
                // A WGO belongs to at most one zone (native GetZoneOfObject returns the first hit).
                var memberOwners = new HashSet<long>();
                foreach (var zone in frozenWorldZones)
                {
                    if (zone == null || zone.Id == null || zone.CachedColliders == null || zone.RootColliders == null ||
                        zone.CachedColliders.Count > MaxWorldZoneCollidersPerZone ||
                        zone.RootColliders.Count > MaxWorldZoneCollidersPerZone) return false;
                    int count = zone.CachedColliders.Count + zone.RootColliders.Count;
                    if (count > MaxWorldZoneCollidersPerZone || (colliderCount += count) > MaxWorldZoneColliders) return false;
                    if (zone.Members != null)
                    {
                        if (zone.Members.Count > MaxWorldZoneMembersPerZone ||
                            (memberCount += zone.Members.Count) > MaxWorldZoneMembers) return false;
                        long previous = 0;
                        foreach (long member in zone.Members)
                        {
                            // Strictly ascending positive ids: sorted, unique within the zone, and not in another zone.
                            if (member <= previous || !memberOwners.Add(member)) return false;
                            previous = member;
                        }
                        bytes += 2 + 8 * zone.Members.Count;
                    }
                    else bytes += 2; // omitted list: the sentinel count only
                    bytes += StringSize(zone.Id) + 12 + (count + 7) / 8;
                }
                if (bytes > MaxFullSnapshotBytes) return false;
                if (!EnsureWireFieldCoverage()) return false;
                snapshot = new ZoneNavSnapshot(sequence, zones, layoutHash, frozenPoints, teleportLocked, teleportLockParam, frozenWorldZones);
                if (!EnsureWireFieldCoverage()) { snapshot = null; return false; }
                return true;
            }
            catch (Exception) { snapshot = null; return false; }
        }

        public static bool TryEncode(ZoneNavSnapshot snapshot, out byte[] payload)
        {
            payload = null;
            if (!EnsureWireFieldCoverage()) return false;
            if (snapshot == null || !TryCreate(snapshot.Sequence, snapshot.KnownZones, snapshot.LayoutHash,
                snapshot.Points, snapshot.TeleportLocked, snapshot.TeleportLockParam, snapshot.WorldZones, out var frozen)) return false;
            try
            {
                if (!EnsureWireFieldCoverage()) return false;
                byte[] raw = EncodeBody(frozen), compressed;
                if (raw.Length > MaxFullSnapshotBytes) return false;
                using (var output = new MemoryStream())
                {
                    using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, true))
                        deflate.Write(raw, 0, raw.Length);
                    compressed = output.ToArray();
                }
                if (compressed.Length > MaxCompressedSnapshotBytes) return false;
                using (var output = new MemoryStream(HeaderBytes + compressed.Length))
                using (var writer = new BinaryWriter(output))
                {
                    writer.Write(PayloadVersion); writer.Write((byte)0); writer.Write(snapshot.Sequence);
                    writer.Write(raw.Length); writer.Write(compressed.Length); writer.Write(compressed);
                    writer.Flush();
                    if (!EnsureWireFieldCoverage()) return false;
                    payload = output.ToArray(); return true;
                }
            }
            catch (Exception) { payload = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out ZoneNavSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureWireFieldCoverage()) return false;
            if (payload == null || payload.Length < HeaderBytes + 2 || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone(), compressed;
                if (!EnsureWireFieldCoverage()) return false;
                uint sequence; int rawLength;
                using (var input = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(input))
                {
                    if (reader.ReadByte() != PayloadVersion || reader.ReadByte() != 0) return false;
                    sequence = reader.ReadUInt32(); rawLength = reader.ReadInt32();
                    int compressedLength = reader.ReadInt32();
                    if (rawLength < MinimumFullSnapshotBytes || rawLength > MaxFullSnapshotBytes ||
                        compressedLength < 2 || compressedLength > MaxCompressedSnapshotBytes ||
                        compressedLength != input.Length - input.Position) return false;
                    compressed = reader.ReadBytes(compressedLength);
                }
                // DeflateStream may accept missing final blocks or ignore a
                // concatenated/trailing stream. Validate RFC1951 structure and
                // the exact expansion count independently before decompression.
                if (!DeflateFrame.IsExact(compressed, rawLength)) return false;
                byte[] raw = new byte[rawLength];
                using (var input = new MemoryStream(compressed, false))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                {
                    int offset = 0;
                    while (offset < raw.Length)
                    {
                        int read = deflate.Read(raw, offset, raw.Length - offset);
                        if (read == 0) return false;
                        offset += read;
                    }
                    if (deflate.ReadByte() != -1) return false;
                }
                if (!TryDecodeBody(sequence, raw, out snapshot) || !EnsureWireFieldCoverage())
                { snapshot = null; return false; }
                return true;
            }
            catch (Exception) { snapshot = null; return false; }
        }

        public static string ContentFingerprint(ZoneNavSnapshot snapshot)
        {
            if (!EnsureWireFieldCoverage()) return null;
            if (snapshot == null || !TryCreate(snapshot.Sequence, snapshot.KnownZones, snapshot.LayoutHash,
                snapshot.Points, snapshot.TeleportLocked, snapshot.TeleportLockParam, snapshot.WorldZones, out var frozen)) return null;
            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    if (!EnsureWireFieldCoverage()) return null;
                    byte[] digest = sha.ComputeHash(EncodeBody(frozen));
                    var result = new StringBuilder(digest.Length * 2);
                    foreach (byte value in digest) result.Append(value.ToString("x2"));
                    return result.ToString();
                }
            }
            catch (Exception) { return null; }
        }

        private static byte[] EncodeBody(ZoneNavSnapshot snapshot)
        {
            using (var output = new MemoryStream())
            using (var writer = new BinaryWriter(output, StrictUtf8))
            {
                writer.Write((ushort)snapshot.KnownZones.Count);
                foreach (string zone in snapshot.KnownZones) writer.Write(zone);
                writer.Write((ushort)snapshot.Points.Count); writer.Write(snapshot.LayoutHash);
                byte[] bits = new byte[(snapshot.Points.Count + 7) / 8];
                byte[] fallback;
                using (var fallbackOutput = new MemoryStream())
                using (var fallbackWriter = new BinaryWriter(fallbackOutput, StrictUtf8))
                {
                    for (int i = 0; i < snapshot.Points.Count; i++)
                    {
                        var point = snapshot.Points[i];
                        if (point.Enabled) bits[i >> 3] |= (byte)(1 << (i & 7));
                        fallbackWriter.Write(point.Tag); fallbackWriter.Write(point.Enabled);
                    }
                    fallbackWriter.Flush(); fallback = fallbackOutput.ToArray();
                }
                writer.Write((ushort)bits.Length); writer.Write(bits);
                writer.Write(fallback.Length); writer.Write(fallback);
                writer.Write(snapshot.TeleportLocked); writer.Write(snapshot.TeleportLockParam);
                writer.Write((ushort)snapshot.WorldZones.Count);
                foreach (var zone in snapshot.WorldZones)
                {
                    writer.Write(zone.Id); writer.Write(zone.LayoutHash);
                    writer.Write((ushort)zone.CachedColliders.Count); writer.Write((ushort)zone.RootColliders.Count);
                    int count = zone.CachedColliders.Count + zone.RootColliders.Count;
                    byte[] colliderBits = new byte[(count + 7) / 8];
                    for (int i = 0; i < count; i++)
                        if (i < zone.CachedColliders.Count ? zone.CachedColliders[i] : zone.RootColliders[i - zone.CachedColliders.Count])
                            colliderBits[i >> 3] |= (byte)(1 << (i & 7));
                    writer.Write(colliderBits);
                    if (zone.Members == null) writer.Write(MembersOmittedCount);
                    else
                    {
                        writer.Write((ushort)zone.Members.Count);
                        foreach (long member in zone.Members) writer.Write(member);
                    }
                }
                writer.Flush(); return output.ToArray();
            }
        }

        private static bool TryDecodeBody(uint sequence, byte[] raw, out ZoneNavSnapshot snapshot)
        {
            snapshot = null;
            using (var input = new MemoryStream(raw, false))
            using (var reader = new BinaryReader(input, StrictUtf8))
            {
                int zoneCount = reader.ReadUInt16(); if (zoneCount > MaxZones) return false;
                var zones = new List<string>(zoneCount);
                for (int i = 0; i < zoneCount; i++) zones.Add(ReadString(reader));
                int count = reader.ReadUInt16(); if (count > MaxGDPoints) return false;
                ulong layoutHash = reader.ReadUInt64();
                int bitCount = reader.ReadUInt16(); if (bitCount != (count + 7) / 8) return false;
                byte[] bits = reader.ReadBytes(bitCount); if (bits.Length != bitCount) return false;
                if (count % 8 != 0 && (bits[bitCount - 1] >> (count % 8)) != 0) return false;
                int fallbackLength = reader.ReadInt32();
                if (fallbackLength < 0 || fallbackLength > MaxFullSnapshotBytes ||
                    fallbackLength > input.Length - input.Position - 7) return false;
                long fallbackEnd = input.Position + fallbackLength;
                var points = new List<ZoneNavPointSnapshot>(count);
                for (int i = 0; i < count; i++)
                {
                    string tag = ReadString(reader); bool enabled = ReadBool(reader);
                    if (input.Position > fallbackEnd || enabled != ((bits[i >> 3] & (1 << (i & 7))) != 0)) return false;
                    points.Add(new ZoneNavPointSnapshot(tag, enabled));
                }
                if (input.Position != fallbackEnd) return false;
                bool locked = ReadBool(reader); int lockParam = reader.ReadInt32();
                int worldZoneCount = reader.ReadUInt16(); if (worldZoneCount > MaxWorldZones) return false;
                var worldZones = new List<ZoneNavWorldZoneSnapshot>(worldZoneCount);
                int totalColliders = 0;
                for (int i = 0; i < worldZoneCount; i++)
                {
                    string id = ReadString(reader); ulong zoneLayoutHash = reader.ReadUInt64();
                    int cachedCount = reader.ReadUInt16(), rootCount = reader.ReadUInt16();
                    int colliderCount = cachedCount + rootCount;
                    if (colliderCount > MaxWorldZoneCollidersPerZone ||
                        (totalColliders += colliderCount) > MaxWorldZoneColliders) return false;
                    int colliderBitCount = (colliderCount + 7) / 8;
                    byte[] colliderBits = reader.ReadBytes(colliderBitCount);
                    if (colliderBits.Length != colliderBitCount ||
                        (colliderCount % 8 != 0 && (colliderBits[colliderBitCount - 1] >> (colliderCount % 8)) != 0)) return false;
                    var cached = new List<bool>(cachedCount); var roots = new List<bool>(rootCount);
                    for (int j = 0; j < colliderCount; j++)
                    {
                        bool enabled = (colliderBits[j >> 3] & (1 << (j & 7))) != 0;
                        if (j < cachedCount) cached.Add(enabled); else roots.Add(enabled);
                    }
                    int memberCount = reader.ReadUInt16();
                    List<long> members = null;
                    if (memberCount != MembersOmittedCount)
                    {
                        if (memberCount > MaxWorldZoneMembersPerZone) return false;
                        members = new List<long>(memberCount);
                        for (int j = 0; j < memberCount; j++) members.Add(reader.ReadInt64());
                    }
                    worldZones.Add(new ZoneNavWorldZoneSnapshot(id, zoneLayoutHash, cached, roots, members));
                }
                return input.Position == input.Length && TryCreate(sequence, zones, layoutHash, points, locked, lockParam, worldZones, out snapshot);
            }
        }

        private static bool ReadBool(BinaryReader reader)
        {
            byte value = reader.ReadByte(); if (value > 1) throw new InvalidDataException("Noncanonical boolean.");
            return value == 1;
        }

        private static int StringSize(string value)
        {
            int bytes = StrictUtf8.GetByteCount(value);
            if (bytes > MaxStringBytes) throw new InvalidDataException("String exceeds UTF8 bound.");
            return bytes + (bytes >= 128 ? 2 : 1);
        }

        private static string ReadString(BinaryReader reader)
        {
            int first = reader.ReadByte(), length = first & 127;
            if ((first & 128) != 0)
            {
                int second = reader.ReadByte();
                if ((second & 128) != 0 || second == 0) throw new InvalidDataException("Noncanonical string length.");
                length |= second << 7;
            }
            if (length > MaxStringBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("String exceeds available bounded body.");
            return StrictUtf8.GetString(reader.ReadBytes(length));
        }

        // A framing validator, not an alternative decompressor. All work is
        // bounded by compressed bytes and the declared raw count (at most256KiB).
        private static class DeflateFrame
        {
            private static readonly int[] LengthBase = { 3,4,5,6,7,8,9,10,11,13,15,17,19,23,27,31,35,43,51,59,67,83,99,115,131,163,195,227,258 };
            private static readonly int[] LengthExtra = { 0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0 };
            private static readonly int[] DistanceBase = { 1,2,3,4,5,7,9,13,17,25,33,49,65,97,129,193,257,385,513,769,1025,1537,2049,3073,4097,6145,8193,12289,16385,24577 };
            private static readonly int[] DistanceExtra = { 0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13 };
            private static readonly int[] CodeOrder = { 16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15 };
            private static readonly Huffman FixedLiteral = CreateFixed(false);
            private static readonly Huffman FixedDistance = CreateFixed(true);
            // This resource ceiling is independent of encoded bytes/output.
            // Normal256KiB DeflateStream output needs only a few dynamic trees;
            // bound cumulative empty-tree churn without re-encoding the stream.
            private const int MaxDynamicTreeSymbols = 4 * MaxFullSnapshotBytes;

            private static Huffman CreateFixed(bool distance)
            {
                int[] lengths = new int[distance ? 32 : 288];
                for (int i = 0; i < lengths.Length; i++) lengths[i] = distance ? 5 : i < 144 ? 8 : i < 256 ? 9 : i < 280 ? 7 : 8;
                return new Huffman(lengths, false, false);
            }

            internal static bool IsExact(byte[] compressed, int expected)
            {
                var bits = new Bits(compressed); int produced = 0, treeSymbols = 0; bool final;
                do
                {
                    final = bits.Read(1) != 0; int kind = bits.Read(2);
                    if (kind == 0)
                    {
                        bits.Align(); int length = bits.Read(16), inverse = bits.Read(16);
                        if ((length ^ inverse) != 65535 || length > expected - produced) return false;
                        bits.SkipBytes(length); produced += length; continue;
                    }
                    if (kind == 3) return false;
                    Huffman literal, distance;
                    if (kind == 1)
                    {
                        literal = FixedLiteral; distance = FixedDistance;
                    }
                    else
                    {
                        int literalCount = bits.Read(5) + 257, distanceCount = bits.Read(5) + 1, codeCount = bits.Read(4) + 4;
                        if (literalCount > 286) return false;
                        treeSymbols += literalCount + distanceCount + 19;
                        if (treeSymbols > MaxDynamicTreeSymbols) return false;
                        int[] codeLengths = new int[19];
                        for (int i = 0; i < codeCount; i++) codeLengths[CodeOrder[i]] = bits.Read(3);
                        var codes = new Huffman(codeLengths, false, false);
                        int[] lengths = new int[literalCount + distanceCount]; int index = 0;
                        while (index < lengths.Length)
                        {
                            int value = codes.Decode(bits), repeat = 1;
                            if (value == 16)
                            {
                                if (index == 0) return false;
                                repeat = bits.Read(2) + 3; value = lengths[index - 1];
                            }
                            else if (value == 17) { repeat = bits.Read(3) + 3; value = 0; }
                            else if (value == 18) { repeat = bits.Read(7) + 11; value = 0; }
                            if (repeat > lengths.Length - index) return false;
                            while (repeat-- > 0) lengths[index++] = value;
                        }
                        int[] literals = new int[literalCount], distances = new int[distanceCount];
                        Array.Copy(lengths, literals, literalCount); Array.Copy(lengths, literalCount, distances, 0, distanceCount);
                        if (literals[256] == 0) return false;
                        literal = new Huffman(literals, true, false); distance = new Huffman(distances, true, true);
                    }
                    while (true)
                    {
                        int symbol = literal.Decode(bits);
                        if (symbol == 256) break;
                        if (symbol < 256) { if (++produced > expected) return false; continue; }
                        if (symbol > 285) return false;
                        int index = symbol - 257, length = LengthBase[index] + bits.Read(LengthExtra[index]);
                        int distanceSymbol = distance.Decode(bits);
                        if (distanceSymbol > 29) return false;
                        int offset = DistanceBase[distanceSymbol] + bits.Read(DistanceExtra[distanceSymbol]);
                        if (offset > produced || length > expected - produced) return false;
                        produced += length;
                    }
                } while (!final);
                return produced == expected && bits.UsedBytes == compressed.Length;
            }

            private sealed class Bits
            {
                private readonly byte[] data; private int position;
                internal Bits(byte[] data) { this.data = data; }
                internal int UsedBytes => (position + 7) / 8;
                internal int Read(int count)
                {
                    if (count > data.Length * 8 - position) throw new InvalidDataException("Truncated deflate bits.");
                    int value = 0;
                    for (int i = 0; i < count; i++, position++) value |= ((data[position >> 3] >> (position & 7)) & 1) << i;
                    return value;
                }
                internal void Align() { position = (position + 7) & ~7; }
                internal void SkipBytes(int count)
                {
                    if ((position & 7) != 0 || count > data.Length - position / 8) throw new InvalidDataException("Truncated stored block.");
                    position += count * 8;
                }
            }

            private sealed class Huffman
            {
                private readonly Dictionary<int, int> symbols = new Dictionary<int, int>();
                private readonly int maximum;
                internal Huffman(int[] lengths, bool allowSingle, bool allowEmpty)
                {
                    int[] counts = new int[16], next = new int[16]; int used = 0;
                    foreach (int length in lengths)
                    {
                        if (length < 0 || length > 15) throw new InvalidDataException("Invalid Huffman length.");
                        if (length != 0) { counts[length]++; used++; if (length > maximum) maximum = length; }
                    }
                    if (used == 0) { if (allowEmpty) return; throw new InvalidDataException("Empty Huffman tree."); }
                    int left = 1, code = 0;
                    for (int length = 1; length <= 15; length++)
                    {
                        left = left * 2 - counts[length];
                        if (left < 0) throw new InvalidDataException("Oversubscribed Huffman tree.");
                        code = (code + counts[length - 1]) << 1; next[length] = code;
                    }
                    if (left != 0 && !(allowSingle && used == 1 && maximum == 1)) throw new InvalidDataException("Incomplete Huffman tree.");
                    for (int symbol = 0; symbol < lengths.Length; symbol++)
                    {
                        int length = lengths[symbol];
                        if (length != 0) symbols.Add((1 << length) | next[length]++, symbol);
                    }
                }
                internal int Decode(Bits bits)
                {
                    int code = 0;
                    for (int length = 1; length <= maximum; length++)
                    {
                        code = (code << 1) | bits.Read(1);
                        if (symbols.TryGetValue((1 << length) | code, out int symbol)) return symbol;
                    }
                    throw new InvalidDataException("Invalid Huffman code.");
                }
            }
        }
    }
}
