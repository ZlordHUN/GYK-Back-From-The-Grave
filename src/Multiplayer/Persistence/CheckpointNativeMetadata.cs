using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Strict detached admission for the four serialized SaveSlotData fields.
    /// The local-only filename and linked-save fields are never accepted from
    /// checkpoint metadata. This parsed value is descriptive content only.
    /// </summary>
    internal sealed partial class CheckpointNativeMetadata
    {
        internal const ushort InfoFormatVersion1 = 1;
        internal const ushort InfoFormatVersion2 = 2;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly NativeSaveBinaryPreflight.TypeShape StrictShape = CreateShape(false);
        private static readonly NativeSaveBinaryPreflight.TypeShape NullableStringShape = CreateShape(true);
        private readonly byte[] admittedInputDigest;
        private readonly int admittedInputLength;

        private CheckpointNativeMetadata(string stats, string realTime,
            float gameTime, float version, ushort infoFormatVersion,
            byte[] exactInputDigest, int exactInputLength)
        {
            Stats = stats;
            RealTime = realTime;
            GameTime = gameTime;
            Version = version;
            InfoFormatVersion = infoFormatVersion;
            admittedInputDigest = exactInputDigest == null
                ? throw new ArgumentNullException(nameof(exactInputDigest))
                : (byte[])exactInputDigest.Clone();
            admittedInputLength = exactInputLength;
        }

        internal string Stats { get; }
        internal string RealTime { get; }
        internal float GameTime { get; }
        internal float Version { get; }
        internal ushort InfoFormatVersion { get; }

        internal static bool IsSupportedInfoFormatVersion(ushort formatVersion) =>
            formatVersion == InfoFormatVersion1 || formatVersion == InfoFormatVersion2;

        internal static bool TryDecode(byte[] bytes,
            out CheckpointNativeMetadata metadata, out string error)
        {
            metadata = null;
            if (!TryCaptureExactInput(bytes, out byte[] exactBytes, out error)) return false;
            return TryDecodeCapturedInput(bytes, exactBytes, InfoFormatVersion1,
                out metadata, out error);
        }

        /// <summary>
        /// Decodes descriptive content only after deriving the NativeInfo
        /// schema from the exact immutable manifest descriptor. In particular,
        /// null strings never select a schema by themselves.
        /// </summary>
        internal static bool TryDecodeForManifest(CheckpointManifest exactManifest,
            byte[] bytes, out CheckpointNativeMetadata metadata, out string error)
        {
            metadata = null;
            if (!TryCaptureExactInput(bytes, out byte[] exactBytes, out error)) return false;
            if (!CheckpointNativeMetadataEvidence.TryGetExactReceivedDescriptor(
                    exactManifest, exactBytes, out _, out _, out ushort infoFormatVersion))
            {
                error = "native slot metadata does not match a supported exact manifest descriptor";
                return false;
            }
            return TryDecodeCapturedInput(bytes, exactBytes, infoFormatVersion,
                out metadata, out error);
        }

        private static bool TryCaptureExactInput(byte[] callerBytes,
            out byte[] exactBytes, out string error)
        {
            exactBytes = null;
            error = "native slot metadata is missing or exceeds its bound";
            if (callerBytes == null || callerBytes.Length == 0 ||
                callerBytes.Length > CheckpointNativeCapture.MaxInfoBytes)
                return false;

            try { exactBytes = (byte[])callerBytes.Clone(); }
            catch (Exception)
            {
                error = "native slot metadata could not be copied for exact admission";
                return false;
            }
            if (exactBytes.Length == 0 ||
                exactBytes.Length > CheckpointNativeCapture.MaxInfoBytes)
            {
                exactBytes = null;
                error = "native slot metadata is missing or exceeds its bound";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryDecodeCapturedInput(byte[] callerBytes,
            byte[] exactBytes, ushort infoFormatVersion,
            out CheckpointNativeMetadata metadata, out string error)
        {
            metadata = null;
            error = "native slot metadata is missing or exceeds its bound";
            if (callerBytes == null || exactBytes == null || exactBytes.Length == 0 ||
                exactBytes.Length > CheckpointNativeCapture.MaxInfoBytes ||
                !IsSupportedInfoFormatVersion(infoFormatVersion))
                return false;

            NativeSaveBinaryPreflight.TypeShape shape = infoFormatVersion == InfoFormatVersion1
                ? StrictShape : NullableStringShape;
            if (shape == null) return false;

            string json;
            try { json = StrictUtf8.GetString(exactBytes); }
            catch (DecoderFallbackException)
            {
                error = "native slot metadata is not strict UTF-8";
                return false;
            }

            if (!NativeSaveJsonPreflight.TryValidate(json, shape, out error) ||
                !CheckpointNativeCapture.SaveSlotDataSchemaIsExact(out error))
                return false;

            SaveSlotData slot;
            try { slot = SaveSlotData.FromJSON(json); }
            catch (Exception)
            {
                error = "native slot metadata could not be parsed by the native schema";
                return false;
            }

            // The native parser consumes the immutable JSON string above, but
            // this guard also refuses a caller buffer changed during that native
            // boundary. Provenance and the digest below always use exactBytes.
            if (!BytesEqual(callerBytes, exactBytes))
            {
                error = "native slot metadata input changed during native schema decoding";
                return false;
            }
            if (slot == null || (infoFormatVersion == InfoFormatVersion1 &&
                (slot.stats == null || slot.real_time == null)) ||
                float.IsNaN(slot.game_time) || float.IsInfinity(slot.game_time) ||
                float.IsNaN(slot.version) || float.IsInfinity(slot.version))
            {
                error = "native slot metadata contains invalid serialized values";
                return false;
            }

            byte[] digest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    digest = algorithm.ComputeHash(exactBytes);
            }
            catch (Exception)
            {
                error = "native slot metadata digest could not be computed";
                return false;
            }
            metadata = new CheckpointNativeMetadata(slot.stats, slot.real_time,
                slot.game_time, slot.version, infoFormatVersion, digest, exactBytes.Length);
            error = string.Empty;
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        /// <summary>
        /// Binds this already-native-decoded value to the exact bytes consumed by
        /// that decode, so a different metadata instance cannot be paired with a
        /// source component merely because both are individually well formed.
        /// </summary>
        internal bool WasDecodedFromExactBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length != admittedInputLength ||
                admittedInputDigest == null || admittedInputDigest.Length != 32) return false;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                {
                    byte[] actual = algorithm.ComputeHash(bytes);
                    int difference = 0;
                    for (int i = 0; i < actual.Length; i++)
                        difference |= actual[i] ^ admittedInputDigest[i];
                    return difference == 0;
                }
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Main-thread native admission plus content-only evidence for the
        /// worker-specific materialization path. Native SaveSlotData parsing
        /// happens exactly once here; the worker later verifies the persisted
        /// bytes against the evidence without invoking a native decoder.
        /// </summary>
        internal static bool TryDecodeWithEvidence(
            CheckpointCommittedSnapshot source, byte[] bytes,
            out CheckpointNativeMetadata metadata,
            out CheckpointNativeMetadataEvidence evidence,
            out string error)
        {
            metadata = null;
            evidence = null;
            if (!TryCaptureExactInput(bytes, out byte[] exactBytes, out error)) return false;
            if (source?.Manifest == null || source.Reference == null ||
                !CheckpointNativeMetadataEvidence.TryGetExactReceivedDescriptor(
                    source.Manifest, exactBytes, out CampaignRevisionReference sourceReference,
                    out _, out ushort infoFormatVersion) ||
                !source.Reference.Equals(sourceReference))
            {
                error = "native slot metadata does not match its exact admitted snapshot descriptor";
                return false;
            }
            if (!TryDecodeCapturedInput(bytes, exactBytes, infoFormatVersion,
                    out CheckpointNativeMetadata parsed, out error))
                return false;
            if (!CheckpointNativeMetadataEvidence.TryCreateAfterNativeAdmission(
                    source, exactBytes, parsed, out evidence))
            {
                metadata = null;
                error = "native slot metadata does not match its exact admitted snapshot component";
                return false;
            }
            metadata = parsed;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Main-thread native schema admission for an exact received-entry
        /// NativeInfo component. The caller supplies one immutable manifest
        /// from its privately owned snapshot handle; this binds the derived
        /// reference and descriptor together before invoking the native schema
        /// decoder. Returned values are content evidence only and do not
        /// authorize any route or storage mutation.
        /// </summary>
        internal static bool TryDecodeReceivedWithEvidence(
            CheckpointManifest exactManifest,
            byte[] bytes,
            out CheckpointNativeMetadata metadata,
            out CheckpointNativeMetadataEvidence evidence,
            out string error)
        {
            metadata = null;
            evidence = null;
            if (!TryCaptureExactInput(bytes, out byte[] exactBytes, out error)) return false;
            if (!CheckpointNativeMetadataEvidence.TryGetExactReceivedDescriptor(
                    exactManifest, exactBytes, out _, out _, out ushort infoFormatVersion))
            {
                error = "received native slot metadata does not match its exact manifest descriptor";
                return false;
            }
            if (!TryDecodeCapturedInput(bytes, exactBytes, infoFormatVersion,
                    out CheckpointNativeMetadata parsed, out error))
                return false;
            if (!CheckpointNativeMetadataEvidence.TryCreateAfterNativeAdmission(
                    exactManifest, exactBytes, parsed,
                    out evidence))
            {
                metadata = null;
                error = "received native slot metadata does not match its exact admitted component";
                return false;
            }
            metadata = parsed;
            error = string.Empty;
            return true;
        }

        private static NativeSaveBinaryPreflight.TypeShape CreateShape(bool allowNullStrings)
        {
            var shape = new NativeSaveBinaryPreflight.TypeShape { Name = "SaveSlotData" };
            if (!AddField(shape, "stats", NativeSaveBinaryPreflight.Kind.String,
                    allowNullStrings) ||
                !AddField(shape, "real_time", NativeSaveBinaryPreflight.Kind.String,
                    allowNullStrings) ||
                !AddField(shape, "game_time", NativeSaveBinaryPreflight.Kind.Single) ||
                !AddField(shape, "version", NativeSaveBinaryPreflight.Kind.Single))
                return null;
            return shape;
        }

        private static bool AddField(NativeSaveBinaryPreflight.TypeShape shape,
            string name, NativeSaveBinaryPreflight.Kind kind, bool allowNull = false)
        {
            return shape != null && shape.TryAddField(
                new NativeSaveBinaryPreflight.FieldShape
                {
                    Name = name,
                    Hash = NativeSaveBinaryPreflight.StableHash(name),
                    Kind = kind,
                    AllowNull = allowNull
                });
        }
    }
}
