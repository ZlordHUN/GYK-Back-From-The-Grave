using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyFileState : byte
    {
        /// <summary>The file was not asked for; its absence says nothing.</summary>
        NotRead = 0,

        /// <summary>There is no such file.</summary>
        Absent = 1,

        /// <summary>The file was read completely within its bound.</summary>
        Present = 2,

        /// <summary>The file exists but is longer than its bound.</summary>
        TooLarge = 3,

        /// <summary>
        /// The file exists but cannot be read as a plain file (a directory, a
        /// link, a device, a sharing or permission error).
        /// </summary>
        Unreadable = 4
    }

    /// <summary>The outcome of one bounded read of one file in the save folder.</summary>
    internal readonly struct LegacyFileRead
    {
        private LegacyFileRead(LegacyFileState state, byte[] bytes)
        {
            State = state;
            Bytes = bytes;
        }

        internal LegacyFileState State { get; }

        /// <summary>The exact bytes, owned by the receiver; null unless the file is present.</summary>
        internal byte[] Bytes { get; }

        internal static LegacyFileRead Absent() => new LegacyFileRead(LegacyFileState.Absent, null);
        internal static LegacyFileRead TooLarge() => new LegacyFileRead(LegacyFileState.TooLarge, null);
        internal static LegacyFileRead Unreadable() => new LegacyFileRead(LegacyFileState.Unreadable, null);

        internal static LegacyFileRead Present(byte[] ownedBytes) =>
            ownedBytes == null ? Unreadable() : new LegacyFileRead(LegacyFileState.Present, ownedBytes);
    }

    /// <summary>
    /// The one way the legacy classifier touches storage: a bounded read of one
    /// named file in the save folder. There is no write, rename or delete member,
    /// so classification cannot change what it classifies.
    /// </summary>
    internal interface ILegacySlotFileReader
    {
        /// <summary>
        /// Reads the whole file, or reports why it did not. A longer file than
        /// <paramref name="maximumBytes"/> is <see cref="LegacyFileState.TooLarge"/>,
        /// never a truncated read.
        /// </summary>
        LegacyFileRead Read(string fileName, int maximumBytes);
    }

    /// <summary>
    /// Reads the world seed out of a native <c>.dat</c>. The production reader
    /// must be the closed-grammar preflight, which validates the whole frame
    /// before returning a scalar; the classifier trusts nothing weaker, and
    /// treats a refusal as an unreadable save.
    /// </summary>
    internal interface ILegacyDatSeedReader
    {
        bool TryReadWorldSeed(byte[] ownedDatBytes, out int worldSeed);
    }

    /// <summary>
    /// Everything the classifier knows about one slot, read once. The native
    /// <c>.dat</c> is kept as a length, a SHA-256 and a world seed; the smaller
    /// files keep their bytes so the classifier can decide on exactly what was
    /// read.
    /// </summary>
    internal sealed class LegacySlotEvidence
    {
        internal const string CacheFileName = "coop_save_cache.txt";
        internal const string DatSuffix = ".dat";
        internal const string InfoSuffix = ".info";
        internal const string SidecarSuffix = ".coop_positions.json";
        internal const string IdentitySuffix = ".coop_identity.dat";

        internal const int MaximumInfoBytes = (int)CheckpointManifest.MaxNativeInfoBytes;
        internal const int MaximumSidecarBytes = CheckpointCharacterPositionsCodec.MaximumBytes;
        internal const int MaximumIdentityBytes = PlayerIdentificationCampaignState.MaxEncodedBytes;
        internal const int MaximumCacheBytes = 1024 * 1024;
        internal const int MaximumDatBytes = NativeSaveWorldSeedMetadata.MaxMetadataBytes;

        private byte[] infoBytes;
        private byte[] datSha256;
        private byte[] sidecarBytes;
        private byte[] identityBytes;

        internal LegacySlotEvidence(string basename, ulong localSteamId)
        {
            Basename = basename;
            LocalSteamId = localSteamId;
            NameLookupSafe = LegacySlotNames.IsLookupSafe(basename);
            DatWorldSeed = -1;
        }

        internal string Basename { get; }

        /// <summary>The Steam ID of the person asking, as the game reports it.</summary>
        internal ulong LocalSteamId { get; }

        /// <summary>False when the name cannot be joined to the folder; nothing was read.</summary>
        internal bool NameLookupSafe { get; }

        internal LegacyFileState CacheState { get; private set; }

        /// <summary>The parsed cache; null unless <see cref="CacheState"/> is Present.</summary>
        internal LegacySaveCacheIndex Cache { get; private set; }

        internal LegacyFileState InfoState { get; private set; }
        internal LegacyFileState DatState { get; private set; }
        internal long DatLength { get; private set; }
        internal bool DatWorldSeedKnown { get; private set; }
        internal int DatWorldSeed { get; private set; }
        internal LegacyFileState SidecarState { get; private set; }
        internal LegacyFileState IdentityState { get; private set; }

        internal byte[] InfoBytes => infoBytes == null ? null : (byte[])infoBytes.Clone();
        internal byte[] SidecarBytes => sidecarBytes == null ? null : (byte[])sidecarBytes.Clone();
        internal byte[] IdentityBytes => identityBytes == null ? null : (byte[])identityBytes.Clone();
        internal byte[] DatSha256 => datSha256 == null ? null : (byte[])datSha256.Clone();

        /// <summary>SHA-256 of the exact <c>.info</c> bytes read; null unless present.</summary>
        internal byte[] InfoSha256 => infoBytes == null ? null : Sha256(infoBytes);

        /// <summary>
        /// True when anything about the slot points at co-op use: the mod's
        /// <c>coop_</c> namespace, a position sidecar or an identification record
        /// beside it (even an unreadable one), or a cache row naming it. A save
        /// with none of these is an ordinary single-player slot, whatever its
        /// name or size.
        /// </summary>
        internal bool IsCoopCandidate =>
            LegacySlotNames.HasCoopPrefix(Basename) ||
            IsEvidenceFilePresent(SidecarState) || IsEvidenceFilePresent(IdentityState) ||
            (CacheIsReliable && Cache.ListsLocalSlot(Basename));

        /// <summary>The cache file was read and its schema can be trusted.</summary>
        internal bool CacheIsReliable =>
            CacheState == LegacyFileState.Present && Cache != null && Cache.IsReliable;

        /// <summary>
        /// The cache file exists but cannot be used as provenance: it is too
        /// large, unreadable, or declares a schema this build refuses.
        /// </summary>
        internal bool CacheIsUnreliable =>
            CacheState == LegacyFileState.TooLarge ||
            CacheState == LegacyFileState.Unreadable ||
            (CacheState == LegacyFileState.Present && !CacheIsReliable);

        private static bool IsEvidenceFilePresent(LegacyFileState state) =>
            state == LegacyFileState.Present || state == LegacyFileState.TooLarge ||
            state == LegacyFileState.Unreadable;

        /// <summary>
        /// Reads the files that decide the question and nothing else: the small
        /// files first, and the large native <c>.dat</c> only for a slot that is
        /// a co-op candidate with a readable <c>.info</c>, so a menu scan never
        /// hashes an ordinary save. Reads only.
        /// </summary>
        internal static LegacySlotEvidence Read(ILegacySlotFileReader files,
            ILegacyDatSeedReader seeds, string basename, ulong localSteamId)
        {
            if (files == null) throw new ArgumentNullException(nameof(files));
            var evidence = new LegacySlotEvidence(basename, localSteamId);
            if (!evidence.NameLookupSafe || LegacySlotNames.IsTypedCampaignName(basename))
                return evidence;

            LegacyFileRead cache = files.Read(CacheFileName, MaximumCacheBytes);
            evidence.CacheState = cache.State;
            if (cache.State == LegacyFileState.Present)
                evidence.Cache = LegacySaveCacheIndex.Parse(cache.Bytes);
            else if (cache.State != LegacyFileState.Absent)
                evidence.Cache = LegacySaveCacheIndex.CreateUnreliable();

            LegacyFileRead sidecar = files.Read(basename + SidecarSuffix, MaximumSidecarBytes);
            evidence.SidecarState = sidecar.State;
            evidence.sidecarBytes = sidecar.Bytes;
            LegacyFileRead identity = files.Read(basename + IdentitySuffix, MaximumIdentityBytes);
            evidence.IdentityState = identity.State;
            evidence.identityBytes = identity.Bytes;
            LegacyFileRead info = files.Read(basename + InfoSuffix, MaximumInfoBytes);
            evidence.InfoState = info.State;
            evidence.infoBytes = info.Bytes;

            if (!evidence.IsCoopCandidate || info.State != LegacyFileState.Present)
                return evidence;

            LegacyFileRead dat = files.Read(basename + DatSuffix, MaximumDatBytes);
            evidence.DatState = dat.State;
            if (dat.State != LegacyFileState.Present) return evidence;

            evidence.DatLength = dat.Bytes.Length;
            evidence.datSha256 = Sha256(dat.Bytes);
            evidence.ReadWorldSeed(seeds, dat.Bytes);
            return evidence;
        }

        private void ReadWorldSeed(ILegacyDatSeedReader seeds, byte[] datBytes)
        {
            if (seeds == null || datBytes.Length == 0) return;
            try
            {
                if (seeds.TryReadWorldSeed(datBytes, out int seed) && seed >= 0)
                {
                    DatWorldSeed = seed;
                    DatWorldSeedKnown = true;
                }
            }
            catch (Exception)
            {
                DatWorldSeedKnown = false;
                DatWorldSeed = -1;
            }
        }

        internal static byte[] Sha256(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create())
                return algorithm.ComputeHash(bytes);
        }
    }

    /// <summary>
    /// Reads the files of one save folder as plain files: no link, device or
    /// directory is followed, a name cannot leave the folder, and nothing is ever
    /// opened for writing.
    /// </summary>
    internal sealed class LegacyFolderFileReader : ILegacySlotFileReader
    {
        private readonly string folder;

        internal LegacyFolderFileReader(string saveFolder)
        {
            if (string.IsNullOrWhiteSpace(saveFolder))
                throw new ArgumentException("A save folder is required.", nameof(saveFolder));
            folder = Path.GetFullPath(saveFolder);
        }

        public LegacyFileRead Read(string fileName, int maximumBytes)
        {
            if (maximumBytes <= 0 || !LegacySlotNames.IsLookupSafe(fileName))
                return LegacyFileRead.Unreadable();
            try
            {
                string path = Path.Combine(folder, fileName);
                if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), folder.TrimEnd(
                        Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return LegacyFileRead.Unreadable();
                if (Directory.Exists(path)) return LegacyFileRead.Unreadable();

                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { return LegacyFileRead.Absent(); }
                catch (DirectoryNotFoundException) { return LegacyFileRead.Absent(); }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return LegacyFileRead.Unreadable();

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > maximumBytes) return LegacyFileRead.TooLarge();
                    var buffer = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return LegacyFileRead.Unreadable();
                        offset += read;
                    }
                    // A file that grew while it was read is not the file measured.
                    if (stream.ReadByte() >= 0) return LegacyFileRead.Unreadable();
                    return LegacyFileRead.Present(buffer);
                }
            }
            catch (Exception)
            {
                return LegacyFileRead.Unreadable();
            }
        }
    }
}
