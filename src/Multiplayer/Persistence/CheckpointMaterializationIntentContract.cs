using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointMaterializationIntentKind : byte
    {
        Continue = 1,
        Fork = 2
    }

    /// <summary>
    /// Bounded durable description of one exact materialization obligation.
    /// The record is storage evidence only and cannot authorize a live session.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationIntent
    {
        internal CheckpointNativeMaterializationIntent(Guid operationId, Guid storeId,
            string catalogRoot, string storeRoot, string nativeFolder,
            CheckpointMaterializationIntentKind kind,
            CampaignRevisionReference parentHead, CampaignRevisionReference targetHead,
            byte[] expectedSelectionBytes)
        {
            OperationId = operationId;
            StoreId = storeId;
            CatalogRoot = catalogRoot;
            StoreRoot = storeRoot;
            NativeFolder = nativeFolder;
            Kind = kind;
            ParentHead = parentHead;
            TargetHead = targetHead;
            ExpectedSelectionBytes = expectedSelectionBytes == null ? null :
                (byte[])expectedSelectionBytes.Clone();
        }

        internal Guid OperationId { get; }
        internal Guid StoreId { get; }
        internal string CatalogRoot { get; }
        internal string StoreRoot { get; }
        internal string NativeFolder { get; }
        internal CheckpointMaterializationIntentKind Kind { get; }
        internal CampaignRevisionReference ParentHead { get; }
        internal CampaignRevisionReference TargetHead { get; }
        internal byte[] ExpectedSelectionBytes { get; }
        internal Guid CampaignId => TargetHead.CampaignId;
        internal string Basename => "coop_" + CampaignId.ToString("N");
    }

    /// <summary>Portable durable frame and bounded inventory for owed materializations.</summary>
    internal static class CheckpointNativeMaterializationIntentCodec
    {
        internal const string ManagedDirectoryName = ".native-materialization-owed";
        internal const int MaximumIntents = 256;
        internal const int MaximumEncodedBytes = 8192;
        internal const int MaximumPathBytes = 2048;
        internal const byte Version = 1;
        private const string Suffix = ".intent";
        private const string StageSuffix = ".stage";
        private const int DigestBytes = 32;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'N', (byte)'I' };
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static string DirectoryPath(string storeRoot)
            => Path.Combine(storeRoot, ManagedDirectoryName);

        internal static string IntentPath(string storeRoot, Guid operationId)
            => Path.Combine(DirectoryPath(storeRoot), operationId.ToString("N") + Suffix);

        internal static bool TryEncode(CheckpointNativeMaterializationIntent intent,
            out byte[] bytes)
        {
            bytes = null;
            if (!Validate(intent) ||
                !CampaignLineageCodec.TryEncodeReference(intent.ParentHead,
                    out byte[] parent, out _) ||
                !CampaignLineageCodec.TryEncodeReference(intent.TargetHead,
                    out byte[] target, out _) ||
                !TryEncodePath(intent.CatalogRoot, out byte[] catalog) ||
                !TryEncodePath(intent.StoreRoot, out byte[] store) ||
                !TryEncodePath(intent.NativeFolder, out byte[] folder)) return false;
            byte[] selection = intent.ExpectedSelectionBytes;
            if (selection != null && (selection.Length == 0 ||
                    selection.Length > ActiveCampaignSelectionCodec.MaximumEncodedSize ||
                    !ActiveCampaignSelectionCodec.TryDecode(selection,
                        out ActiveCampaignSelectionRecord decodedSelection) ||
                    decodedSelection == null || decodedSelection.CampaignId != intent.CampaignId ||
                    decodedSelection.StoreId != intent.StoreId)) return false;

            try
            {
                using (var payload = new MemoryStream())
                using (var writer = new BinaryWriter(payload, StrictUtf8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write((byte)intent.Kind);
                    writer.Write(intent.OperationId.ToByteArray());
                    writer.Write(intent.StoreId.ToByteArray());
                    writer.Write((byte)(selection == null ? 0 : 1));
                    writer.Write((ushort)catalog.Length);
                    writer.Write(catalog);
                    writer.Write((ushort)store.Length);
                    writer.Write(store);
                    writer.Write((ushort)folder.Length);
                    writer.Write(folder);
                    writer.Write(parent);
                    writer.Write(target);
                    writer.Write((ushort)(selection == null ? 0 : selection.Length));
                    if (selection != null) writer.Write(selection);
                    writer.Flush();
                    byte[] body = payload.ToArray();
                    if (body.Length + DigestBytes > MaximumEncodedBytes) return false;
                    using (SHA256 hash = SHA256.Create())
                    {
                        byte[] digest = hash.ComputeHash(body);
                        var encoded = new byte[body.Length + digest.Length];
                        Buffer.BlockCopy(body, 0, encoded, 0, body.Length);
                        Buffer.BlockCopy(digest, 0, encoded, body.Length, digest.Length);
                        bytes = encoded;
                        return true;
                    }
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool TryDecode(byte[] bytes,
            out CheckpointNativeMaterializationIntent intent)
        {
            intent = null;
            if (bytes == null || bytes.Length < 4 + 1 + 1 + 16 + 16 + 1 + 2 * 3 +
                    CampaignLineageCodec.ReferenceSize * 2 + 2 + DigestBytes ||
                bytes.Length > MaximumEncodedBytes) return false;
            try
            {
                int payloadLength = bytes.Length - DigestBytes;
                using (SHA256 hash = SHA256.Create())
                {
                    byte[] digest = hash.ComputeHash(bytes, 0, payloadLength);
                    for (int i = 0; i < DigestBytes; i++)
                        if (digest[i] != bytes[payloadLength + i]) return false;
                }
                using (var stream = new MemoryStream(bytes, 0, payloadLength, false))
                using (var reader = new BinaryReader(stream, StrictUtf8, true))
                {
                    byte[] magic = reader.ReadBytes(Magic.Length);
                    for (int i = 0; i < Magic.Length; i++)
                        if (magic.Length != Magic.Length || magic[i] != Magic[i]) return false;
                    if (reader.ReadByte() != Version) return false;
                    byte rawKind = reader.ReadByte();
                    if (rawKind != (byte)CheckpointMaterializationIntentKind.Continue &&
                        rawKind != (byte)CheckpointMaterializationIntentKind.Fork) return false;
                    Guid operationId = ReadGuid(reader);
                    Guid storeId = ReadGuid(reader);
                    byte hasSelection = reader.ReadByte();
                    if (hasSelection > 1) return false;
                    string catalog = ReadPath(reader);
                    string store = ReadPath(reader);
                    string folder = ReadPath(reader);
                    byte[] parentBytes = reader.ReadBytes(CampaignLineageCodec.ReferenceSize);
                    byte[] targetBytes = reader.ReadBytes(CampaignLineageCodec.ReferenceSize);
                    if (parentBytes.Length != CampaignLineageCodec.ReferenceSize ||
                        targetBytes.Length != CampaignLineageCodec.ReferenceSize ||
                        !CampaignLineageCodec.TryDecodeReference(parentBytes,
                            out CampaignRevisionReference parent, out _) ||
                        !CampaignLineageCodec.TryDecodeReference(targetBytes,
                            out CampaignRevisionReference target, out _)) return false;
                    int selectionLength = reader.ReadUInt16();
                    if ((hasSelection == 0) != (selectionLength == 0) ||
                        selectionLength > ActiveCampaignSelectionCodec.MaximumEncodedSize ||
                        selectionLength > payloadLength - stream.Position) return false;
                    byte[] selection = selectionLength == 0 ? null :
                        reader.ReadBytes(selectionLength);
                    if (selectionLength != (selection?.Length ?? 0) ||
                        stream.Position != payloadLength) return false;
                    var decoded = new CheckpointNativeMaterializationIntent(operationId,
                        storeId, catalog, store, folder,
                        (CheckpointMaterializationIntentKind)rawKind, parent, target, selection);
                    if (!Validate(decoded)) return false;
                    intent = decoded;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>The caller already holds this store's publication lease.</summary>
        internal static bool TryListUnderLease(string storeRoot,
            ICheckpointPublicationFiles files,
            out CheckpointNativeMaterializationIntent[] intents)
        {
            intents = null;
            if (files == null) return false;
            string directory = DirectoryPath(storeRoot);
            if (!files.DirectoryExists(directory))
            {
                if (files.FileExists(directory)) return false;
                intents = new CheckpointNativeMaterializationIntent[0];
                return true;
            }
            try
            {
                if (!IsPlainDirectory(directory) ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(directory)) return false;
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length > MaximumIntents * 2) return false;
                var values = new List<CheckpointNativeMaterializationIntent>(entries.Length);
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                            FileAttributes.Device)) != 0) return false;
                    if (name.EndsWith(StageSuffix, StringComparison.Ordinal))
                    {
                        // The only temporary this writer creates is a hidden sibling
                        // named for its random operation ID. It is not a recovery
                        // authority: preserve and ignore it. The publication caller
                        // cannot advance until the completed intent has been renamed.
                        if (!TryParseStageName(name, out _)) return false;
                        continue;
                    }
                    if (!name.EndsWith(Suffix, StringComparison.Ordinal)) return false;
                    string stem = name.Substring(0, name.Length - Suffix.Length);
                    if (!Guid.TryParseExact(stem, "N", out Guid operationId) ||
                        operationId == Guid.Empty ||
                        !string.Equals(stem, operationId.ToString("N"), StringComparison.Ordinal) ||
                        !TryReadExact(files, entry, out byte[] bytes) ||
                        !TryDecode(bytes, out CheckpointNativeMaterializationIntent decoded) ||
                        decoded.OperationId != operationId ||
                        !SamePath(decoded.StoreRoot, Path.GetDirectoryName(directory))) return false;
                    values.Add(decoded);
                }
                if (values.Count > MaximumIntents) return false;
                values.Sort((left, right) => left.OperationId.CompareTo(right.OperationId));
                var campaigns = new HashSet<Guid>();
                foreach (CheckpointNativeMaterializationIntent value in values)
                    if (!campaigns.Add(value.TargetHead.CampaignId)) return false;
                intents = values.ToArray();
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryReadExact(ICheckpointPublicationFiles files,
            string path, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (Stream input = files.OpenRead(path))
                {
                    if (input == null || !input.CanRead || input.CanWrite) return false;
                    var data = new byte[MaximumEncodedBytes];
                    int offset = 0;
                    while (offset < data.Length)
                    {
                        int read = input.Read(data, offset, data.Length - offset);
                        if (read < 0 || read > data.Length - offset) return false;
                        if (read == 0) break;
                        offset += read;
                    }
                    if (offset == 0 || offset == data.Length && input.ReadByte() != -1) return false;
                    Array.Resize(ref data, offset);
                    bytes = data;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), comparison);
            }
            catch (Exception) { return false; }
        }

        private static bool Validate(CheckpointNativeMaterializationIntent intent)
        {
            if (intent == null || intent.OperationId == Guid.Empty || intent.StoreId == Guid.Empty ||
                intent.ParentHead == null || intent.TargetHead == null ||
                !IsCanonicalPath(intent.CatalogRoot) || !IsCanonicalPath(intent.StoreRoot) ||
                !IsCanonicalPath(intent.NativeFolder) ||
                intent.Kind == CheckpointMaterializationIntentKind.Continue &&
                    (intent.ParentHead.CampaignId != intent.TargetHead.CampaignId ||
                     intent.TargetHead.Revision != intent.ParentHead.Revision + 1UL ||
                     intent.ExpectedSelectionBytes == null) ||
                intent.Kind == CheckpointMaterializationIntentKind.Fork &&
                    (intent.ParentHead.CampaignId == intent.TargetHead.CampaignId ||
                     intent.TargetHead.Revision != 1UL || intent.ExpectedSelectionBytes != null) ||
                intent.Kind != CheckpointMaterializationIntentKind.Continue &&
                    intent.Kind != CheckpointMaterializationIntentKind.Fork) return false;
            byte[] selection = intent.ExpectedSelectionBytes;
            return selection == null || selection.Length > 0 &&
                selection.Length <= ActiveCampaignSelectionCodec.MaximumEncodedSize &&
                ActiveCampaignSelectionCodec.TryDecode(selection,
                    out ActiveCampaignSelectionRecord decoded) && decoded != null &&
                decoded.CampaignId == intent.CampaignId && decoded.StoreId == intent.StoreId;
        }

        private static bool TryEncodePath(string path, out byte[] bytes)
        {
            bytes = null;
            try
            {
                byte[] encoded = StrictUtf8.GetBytes(Path.GetFullPath(path));
                if (encoded.Length == 0 || encoded.Length > MaximumPathBytes) return false;
                bytes = encoded;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsCanonicalPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try { return SamePath(path, Path.GetFullPath(path)); }
            catch (Exception) { return false; }
        }

        private static string ReadPath(BinaryReader reader)
        {
            int length = reader.ReadUInt16();
            if (length == 0 || length > MaximumPathBytes) throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            string path = StrictUtf8.GetString(bytes);
            return IsCanonicalPath(path) ? path : null;
        }

        private static Guid ReadGuid(BinaryReader reader)
        {
            byte[] bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new EndOfStreamException();
            return new Guid(bytes);
        }

        private static bool TryParseStageName(string name, out Guid operationId)
        {
            operationId = Guid.Empty;
            if (string.IsNullOrEmpty(name) || name.Length != 1 + 32 + StageSuffix.Length ||
                name[0] != '.') return false;
            string stem = name.Substring(1, 32);
            return Guid.TryParseExact(stem, "N", out operationId) &&
                operationId != Guid.Empty &&
                string.Equals(stem, operationId.ToString("N"), StringComparison.Ordinal);
        }

        private static bool IsPlainDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == FileAttributes.Directory;
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Durable proof that one exact committed checkpoint or fork still owes its
    /// local native slot. This carries storage identity only; it never grants a
    /// live actor, session, or gameplay capability.
    /// </summary>
    internal interface ICheckpointMaterializationIntentOwner
    {
        bool TryPrepare(CampaignRevisionReference parentHead,
            CampaignRevisionReference targetHead, Guid operationId, out string refusal);

        /// <summary>Reopens the exact receipt and clears the matching durable intent.</summary>
        bool TryComplete(CampaignRevisionReference targetHead, Guid operationId,
            out string refusal);

        /// <summary>Clears only an exact intent whose target never committed.</summary>
        void TryAbandonUncommitted(CampaignRevisionReference targetHead, Guid operationId);
    }
}
