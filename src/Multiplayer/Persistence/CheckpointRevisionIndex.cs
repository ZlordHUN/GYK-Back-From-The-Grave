using System;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A canonical index of character descriptors derived from one fully verified
    /// checkpoint container. The index contains metadata only; character bytes
    /// remain in the verified container owned by <see cref="CheckpointCommittedSnapshot"/>.
    /// </summary>
    public sealed class CheckpointRevisionIndex
    {
        private readonly CheckpointCharacterReference[] characters;

        internal CheckpointRevisionIndex(CampaignRevisionReference reference,
            CheckpointCharacterReference[] ownedCharacters)
        {
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            characters = ownedCharacters ?? throw new ArgumentNullException(nameof(ownedCharacters));
        }

        public CampaignRevisionReference Reference { get; }
        public int CharacterCount => characters.Length;

        public CheckpointCharacterReference GetCharacter(int index) => characters[index];

        public bool TryGetCharacter(ulong steamId, out CheckpointCharacterReference character)
        {
            character = null;
            if (steamId == 0UL) return false;
            int low = 0;
            int high = characters.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                ulong candidate = characters[middle].SteamId;
                if (candidate == steamId)
                {
                    character = characters[middle];
                    return true;
                }
                if (candidate < steamId) low = middle + 1;
                else high = middle - 1;
            }
            return false;
        }
    }

    public enum CheckpointRevisionIndexFailure
    {
        None,
        InvalidContainer,
        InvalidIndex,
        ConflictingIndex,
        StorageFailure,
        PathRejected
    }

    /// <summary>
    /// Immutable exact-reference index storage. All calls that may create or
    /// reaffirm files must run under the caller's CheckpointPublicationLease.
    /// An index is only accepted after its canonical bytes match descriptors from
    /// a complete, fully verified container supplied as a private candidate.
    /// </summary>
    internal static class CheckpointRevisionIndexStore
    {
        internal const string ManagedDirectoryName = ".checkpoint-index";
        private const int MaximumIndexBytes = 5 + CampaignLineageCodec.ReferenceSize + 2 +
            CheckpointManifest.MaxCharacters * CheckpointManifestCodec.CharacterBodyBytes;
        internal const int MaximumIndexBytesForReplica = MaximumIndexBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'C', (byte)'I' };
        private const byte Version = 1;

        internal static bool TryPersistVerifiedUnderLease(string rootPath,
            CheckpointStagedCandidate verifiedContainer, ICheckpointPublicationFiles files,
            out CheckpointRevisionIndex index, out CheckpointRevisionIndexFailure failure)
        {
            index = null;
            failure = CheckpointRevisionIndexFailure.InvalidContainer;
            if (string.IsNullOrWhiteSpace(rootPath) || verifiedContainer == null || files == null ||
                verifiedContainer.Manifest == null || verifiedContainer.Reference == null)
                return false;

            try
            {
                if (!TryEncode(verifiedContainer, out byte[] expected, out index)) return false;
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!EnsureManagedDirectory(files, directory))
                {
                    index = null;
                    failure = CheckpointRevisionIndexFailure.PathRejected;
                    return false;
                }

                string campaignDirectory = Path.Combine(directory,
                    verifiedContainer.Reference.CampaignId.ToString("N"));
                if (!EnsureManagedDirectory(files, campaignDirectory))
                {
                    index = null;
                    failure = CheckpointRevisionIndexFailure.PathRejected;
                    return false;
                }

                string canonicalPath = IndexPath(campaignDirectory, verifiedContainer.Reference);
                if (files.DirectoryExists(canonicalPath))
                {
                    index = null;
                    failure = CheckpointRevisionIndexFailure.PathRejected;
                    return false;
                }

                bool present = files.FileExists(canonicalPath);
                if (present)
                {
                    if (!TryReadExact(files, canonicalPath, expected.Length,
                            out byte[] existing))
                    {
                        index = null;
                        failure = CheckpointRevisionIndexFailure.ConflictingIndex;
                        return false;
                    }
                    if (!BytesEqual(expected, existing))
                    {
                        index = null;
                        failure = CheckpointRevisionIndexFailure.ConflictingIndex;
                        return false;
                    }
                    if (!TryReaffirm(files, canonicalPath, expected))
                    {
                        index = null;
                        failure = CheckpointRevisionIndexFailure.StorageFailure;
                        return false;
                    }
                }
                else if (!TryInstall(files, canonicalPath, expected))
                {
                    index = null;
                    failure = files.FileExists(canonicalPath)
                        ? CheckpointRevisionIndexFailure.ConflictingIndex
                        : CheckpointRevisionIndexFailure.StorageFailure;
                    return false;
                }

                if (!TryReadExact(files, canonicalPath, expected.Length, out byte[] installed) ||
                    !BytesEqual(expected, installed) ||
                    !TryDecode(installed, out CheckpointRevisionIndex decoded) ||
                    !decoded.Reference.Equals(verifiedContainer.Reference) ||
                    !MatchesManifest(decoded, verifiedContainer.Manifest))
                {
                    index = null;
                    failure = CheckpointRevisionIndexFailure.ConflictingIndex;
                    return false;
                }
                index = decoded;
                failure = CheckpointRevisionIndexFailure.None;
                return true;
            }
            catch (Exception)
            {
                index = null;
                failure = CheckpointRevisionIndexFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Opens an existing canonical index and matches it to the fully verified
        /// container without creating, reaffirming or replacing the index file.
        /// </summary>
        internal static bool TryOpenExactVerifiedUnderLease(string rootPath,
            CheckpointStagedCandidate verifiedContainer, ICheckpointPublicationFiles files,
            out CheckpointRevisionIndex index)
        {
            index = null;
            if (string.IsNullOrWhiteSpace(rootPath) || verifiedContainer == null ||
                files == null || verifiedContainer.Manifest == null ||
                verifiedContainer.Reference == null ||
                !TryEncode(verifiedContainer, out byte[] expected, out _)) return false;
            string path = GetPath(rootPath, verifiedContainer.Reference);
            if (!TryReadExact(files, path, expected.Length, out byte[] bytes) ||
                !BytesEqual(expected, bytes) || !TryDecode(bytes, out CheckpointRevisionIndex decoded) ||
                !MatchesManifest(decoded, verifiedContainer.Manifest)) return false;
            index = decoded;
            return true;
        }

        private static bool EnsureManagedDirectory(ICheckpointPublicationFiles files, string path)
        {
            if (!files.DirectoryExists(path))
            {
                if (files.FileExists(path)) return false;
                files.CreateDirectory(path);
            }
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool TryEncode(CheckpointStagedCandidate verifiedContainer,
            out byte[] payload, out CheckpointRevisionIndex index)
        {
            payload = null;
            index = null;
            CheckpointManifest manifest = verifiedContainer.Manifest;
            if (!CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference reference, out _) ||
                !reference.Equals(verifiedContainer.Reference) ||
                !CampaignLineageCodec.TryEncodeReference(reference, out byte[] referenceBytes, out _) ||
                manifest.CharacterCount < 1 || manifest.CharacterCount > CheckpointManifest.MaxCharacters)
                return false;

            var characters = new CheckpointCharacterReference[manifest.CharacterCount];
            int length = Magic.Length + 1 + referenceBytes.Length + 2 +
                characters.Length * CheckpointManifestCodec.CharacterBodyBytes;
            if (length > MaximumIndexBytes) return false;
            var encoded = new byte[length];
            Buffer.BlockCopy(Magic, 0, encoded, 0, Magic.Length);
            encoded[4] = Version;
            int offset = 5;
            Buffer.BlockCopy(referenceBytes, 0, encoded, offset, referenceBytes.Length);
            offset += referenceBytes.Length;
            WriteUInt16(encoded, ref offset, (ushort)characters.Length);
            ulong previousSteamId = 0UL;
            for (int i = 0; i < characters.Length; i++)
            {
                CheckpointCharacterReference character = manifest.GetCharacter(i);
                if (character == null || character.SteamId <= previousSteamId ||
                    character.Revision == 0 || character.State == null) return false;
                characters[i] = character;
                WriteUInt64(encoded, ref offset, character.SteamId);
                WriteUInt64(encoded, ref offset, character.Revision);
                WriteUInt16(encoded, ref offset, character.State.FormatVersion);
                WriteUInt64(encoded, ref offset, character.State.ByteLength);
                byte[] hash = character.State.GetHash();
                if (hash.Length != CharacterRecordLineage.DigestBytes) return false;
                Buffer.BlockCopy(hash, 0, encoded, offset, hash.Length);
                offset += hash.Length;
                previousSteamId = character.SteamId;
            }
            if (offset != encoded.Length) return false;
            payload = encoded;
            index = new CheckpointRevisionIndex(reference, characters);
            return true;
        }

        internal static bool TryDecode(byte[] payload, out CheckpointRevisionIndex index)
        {
            index = null;
            if (payload == null || payload.Length < 5 + CampaignLineageCodec.ReferenceSize + 2 ||
                payload.Length > MaximumIndexBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                for (int i = 0; i < Magic.Length; i++) if (frozen[i] != Magic[i]) return false;
                if (frozen[4] != Version) return false;
                int offset = 5;
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference reference, out _)) return false;
                ushort count = ReadUInt16(frozen, ref offset);
                if (count < 1 || count > CheckpointManifest.MaxCharacters ||
                    frozen.Length != 5 + CampaignLineageCodec.ReferenceSize + 2 +
                        count * CheckpointManifestCodec.CharacterBodyBytes) return false;
                var characters = new CheckpointCharacterReference[count];
                ulong previousSteamId = 0UL;
                for (int i = 0; i < characters.Length; i++)
                {
                    ulong steamId = ReadUInt64(frozen, ref offset);
                    ulong revision = ReadUInt64(frozen, ref offset);
                    ushort formatVersion = ReadUInt16(frozen, ref offset);
                    ulong byteLength = ReadUInt64(frozen, ref offset);
                    var hash = new byte[CharacterRecordLineage.DigestBytes];
                    Buffer.BlockCopy(frozen, offset, hash, 0, hash.Length);
                    offset += hash.Length;
                    if (steamId <= previousSteamId ||
                        !CheckpointBlobReference.TryCreate(formatVersion, byteLength, hash,
                            out CheckpointBlobReference blob, out _) ||
                        !CheckpointCharacterReference.TryCreate(steamId, revision, blob,
                            out characters[i], out _)) return false;
                    previousSteamId = steamId;
                }
                if (offset != frozen.Length) return false;
                index = new CheckpointRevisionIndex(reference, characters);
                return true;
            }
            catch (Exception)
            {
                index = null;
                return false;
            }
        }

        private static bool TryInstall(ICheckpointPublicationFiles files, string canonicalPath,
            byte[] expected)
        {
            string temporary = canonicalPath + ".tmp-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadExact(files, temporary, expected.Length, out byte[] staged) ||
                    !BytesEqual(expected, staged)) return false;
                files.Move(temporary, canonicalPath);
                return true;
            }
            catch (Exception) { return false; }
            finally
            {
                if (created) TryDeleteQuiet(files, temporary);
            }
        }

        /// <summary>
        /// Set by the mod at startup (PersistenceHotPathCache.VerifiedFileGate);
        /// unset in the harnesses, where every reaffirm rewrites the index.
        /// </summary>
        internal static Func<string, string, bool, Func<bool>, bool> VerifiedFileGate { get; set; }

        // Every host head read opens the committed snapshot, which persists its
        // index and reaffirmed it with two disk syncs each time. An index this
        // process already reaffirmed with these exact bytes, unchanged since,
        // is not rewritten again; the caller compared the bytes on this call.
        private static bool TryReaffirm(ICheckpointPublicationFiles files, string canonicalPath,
            byte[] expected)
        {
            Func<string, string, bool, Func<bool>, bool> gate = VerifiedFileGate;
            if (gate == null) return TryReaffirmCore(files, canonicalPath, expected);
            string identity = "index|" + expected.Length.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) + "|" +
                BitConverter.ToString(DigestForGate(expected));
            try
            {
                return gate(canonicalPath, identity, true,
                    () => TryReaffirmCore(files, canonicalPath, expected));
            }
            catch (Exception) { return false; }
        }

        private static byte[] DigestForGate(byte[] bytes)
        {
            using (var algorithm = System.Security.Cryptography.SHA256.Create())
                return algorithm.ComputeHash(bytes);
        }

        private static bool TryReaffirmCore(ICheckpointPublicationFiles files, string canonicalPath,
            byte[] expected)
        {
            string temporary = canonicalPath + ".reaffirm-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadExact(files, temporary, expected.Length, out byte[] staged) ||
                    !BytesEqual(expected, staged) ||
                    !TryReadExact(files, canonicalPath, expected.Length, out byte[] current) ||
                    !BytesEqual(expected, current)) return false;
                files.Replace(temporary, canonicalPath);
                return TryReadExact(files, canonicalPath, expected.Length, out byte[] installed) &&
                    BytesEqual(expected, installed);
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        private static bool TryReadExact(ICheckpointPublicationFiles files, string path,
            int expectedLength, out byte[] payload)
        {
            payload = null;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0 || new FileInfo(path).Length != expectedLength)
                    return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var bytes = new byte[expectedLength];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0 || read > bytes.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    payload = bytes;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool MatchesManifest(CheckpointRevisionIndex index,
            CheckpointManifest manifest)
        {
            if (index == null || manifest == null || index.CharacterCount != manifest.CharacterCount ||
                !CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference reference, out _) || !index.Reference.Equals(reference))
                return false;
            for (int i = 0; i < index.CharacterCount; i++)
                if (!index.GetCharacter(i).Equals(manifest.GetCharacter(i))) return false;
            return true;
        }

        internal static string GetPath(string rootPath, CampaignRevisionReference reference)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || reference == null)
                throw new ArgumentException("A root and exact revision reference are required.");
            return IndexPath(Path.Combine(Path.Combine(rootPath, ManagedDirectoryName),
                reference.CampaignId.ToString("N")), reference);
        }

        private static string IndexPath(string campaignDirectory,
            CampaignRevisionReference reference)
            => Path.Combine(campaignDirectory, reference.Revision.ToString("D20",
                CultureInfo.InvariantCulture) + "_" +
                reference.ManifestHashText + ".idx");

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static void WriteUInt16(byte[] buffer, ref int offset, ushort value)
        {
            buffer[offset++] = (byte)value;
            buffer[offset++] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] buffer, ref int offset)
        {
            int low = buffer[offset++];
            ushort value = (ushort)(low | buffer[offset++] << 8);
            return value;
        }

        private static void WriteUInt64(byte[] buffer, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                buffer[offset++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] buffer, ref int offset)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)buffer[offset++] << shift;
            return value;
        }

        private static void TryDeleteQuiet(ICheckpointPublicationFiles files, string path)
        {
            try { if (files.FileExists(path)) files.Delete(path); }
            catch (Exception) { }
        }
    }
}
