using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Content-only result of admitting NativeInfo bytes with the native
    /// SaveSlotData schema on the main thread. It is deliberately not a
    /// selection, transfer, receipt, or actor capability. A worker may compare
    /// persisted info bytes with this immutable digest and reuse the already
    /// admitted scalar values, but may not call SaveSlotData.FromJSON.
    /// </summary>
    internal sealed class CheckpointNativeMetadataEvidence
    {
        private readonly CampaignRevisionReference sourceReference;
        private readonly byte[] infoDigest;
        private readonly CheckpointNativeMetadata metadata;
        private readonly ulong infoLength;
        private readonly ushort infoFormatVersion;

        private CheckpointNativeMetadataEvidence(
            CampaignRevisionReference ownedSourceReference,
            byte[] ownedInfoDigest,
            CheckpointNativeMetadata ownedMetadata,
            int ownedInfoBytesLength)
        {
            sourceReference = ownedSourceReference ??
                throw new ArgumentNullException(nameof(ownedSourceReference));
            if (ownedInfoDigest == null || ownedInfoDigest.Length != 32)
                throw new ArgumentException("NativeInfo digest is invalid", nameof(ownedInfoDigest));
            infoDigest = (byte[])ownedInfoDigest.Clone();
            metadata = ownedMetadata ?? throw new ArgumentNullException(nameof(ownedMetadata));
            infoLength = checked((ulong)ownedInfoBytesLength);
            infoFormatVersion = metadata.InfoFormatVersion;
        }

        internal CampaignRevisionReference SourceReference => sourceReference;
        internal ulong InfoLength => infoLength;
        internal ushort InfoFormatVersion => infoFormatVersion;
        internal string Stats => metadata.Stats;
        internal string RealTime => metadata.RealTime;
        internal float GameTime => metadata.GameTime;
        internal float Version => metadata.Version;

        internal CheckpointNativeMetadata Metadata => metadata;

        internal byte[] GetInfoDigest() => (byte[])infoDigest.Clone();

        /// <summary>
        /// This factory is called only after the main-thread native schema
        /// decoder succeeds. The returned object contains pure immutable values;
        /// possession cannot mint an entry owner or authorize a storage write.
        /// </summary>
        internal static bool TryCreateAfterNativeAdmission(
            CheckpointCommittedSnapshot source,
            byte[] exactInfoBytes,
            CheckpointNativeMetadata admittedMetadata,
            out CheckpointNativeMetadataEvidence evidence)
        {
            evidence = null;
            if (source == null || source.Reference == null || source.Manifest == null ||
                !TryGetExactReceivedDescriptor(source.Manifest, exactInfoBytes,
                    out CampaignRevisionReference descriptorReference,
                    out CheckpointBlobReference sourceDescriptor, out _) ||
                !descriptorReference.Equals(source.Reference) ||
                admittedMetadata == null ||
                sourceDescriptor.FormatVersion != admittedMetadata.InfoFormatVersion ||
                !TryCreateAfterNativeAdmission(source.Manifest, exactInfoBytes,
                    admittedMetadata, out evidence) ||
                !evidence.SourceReference.Equals(source.Reference))
            {
                evidence = null;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Received-entry content variant. The exact original immutable
        /// manifest descriptor and reference are passed from the worker-opened
        /// snapshot handle; this evidence does not expose or mint that source
        /// handle and cannot authorize entry by itself.
        /// </summary>
        internal static bool TryCreateAfterNativeAdmission(
            CheckpointManifest exactManifest,
            byte[] exactInfoBytes,
            CheckpointNativeMetadata admittedMetadata,
            out CheckpointNativeMetadataEvidence evidence)
        {
            evidence = null;
            if (!TryGetExactReceivedDescriptor(exactManifest, exactInfoBytes,
                    out CampaignRevisionReference exactReference,
                    out _,
                    out ushort infoFormatVersion) ||
                admittedMetadata == null ||
                admittedMetadata.InfoFormatVersion != infoFormatVersion ||
                !admittedMetadata.WasDecodedFromExactBytes(exactInfoBytes))
                return false;

            try
            {
                var candidate = new CheckpointNativeMetadataEvidence(
                    exactReference, Hash(exactInfoBytes), admittedMetadata,
                    exactInfoBytes.Length);
                evidence = candidate;
                return true;
            }
            catch (Exception)
            {
                evidence = null;
                return false;
            }
        }

        internal static bool TryGetExactReceivedDescriptor(
            CheckpointManifest exactManifest,
            byte[] exactInfoBytes,
            out CampaignRevisionReference exactReference,
            out CheckpointBlobReference nativeInfoDescriptor) =>
            TryGetExactReceivedDescriptor(exactManifest, exactInfoBytes,
                out exactReference, out nativeInfoDescriptor, out _);

        internal static bool TryGetExactReceivedDescriptor(
            CheckpointManifest exactManifest,
            byte[] exactInfoBytes,
            out CampaignRevisionReference exactReference,
            out CheckpointBlobReference nativeInfoDescriptor,
            out ushort infoFormatVersion)
        {
            exactReference = null;
            nativeInfoDescriptor = null;
            infoFormatVersion = 0;
            if (exactManifest == null || exactInfoBytes == null ||
                exactInfoBytes.Length == 0 ||
                !CheckpointManifestCodec.TryGetReference(exactManifest,
                    out CampaignRevisionReference decodedReference, out _))
                return false;
            CheckpointBlobReference descriptor = exactManifest.NativeInfo;
            if (descriptor == null ||
                !CheckpointNativeMetadata.IsSupportedInfoFormatVersion(descriptor.FormatVersion) ||
                (ulong)exactInfoBytes.Length != descriptor.ByteLength ||
                (ulong)exactInfoBytes.Length > CheckpointManifest.MaxNativeInfoBytes ||
                !DigestMatches(exactInfoBytes, descriptor.GetHash()))
                return false;
            exactReference = decodedReference;
            nativeInfoDescriptor = descriptor;
            infoFormatVersion = descriptor.FormatVersion;
            return true;
        }

        /// <summary>
        /// Worker-safe content check for an exact snapshot component. It does
        /// not consult selected-head state and must be combined with the private
        /// row/ticket, CAS and held storage leases by the calling operation.
        /// </summary>
        internal bool MatchesPersistedInfo(
            CampaignRevisionReference expectedReference,
            byte[] exactInfoBytes)
        {
            return expectedReference != null && exactInfoBytes != null &&
                sourceReference.Equals(expectedReference) &&
                exactInfoBytes.LongLength == (long)InfoLength &&
                DigestMatches(exactInfoBytes, infoDigest);
        }

        /// <summary>
        /// Worker-safe check that reopens the declared schema from the exact
        /// immutable source manifest before reusing cached content.
        /// </summary>
        internal bool MatchesPersistedInfo(
            CheckpointManifest exactManifest,
            CampaignRevisionReference expectedReference,
            byte[] exactInfoBytes)
        {
            return expectedReference != null && exactInfoBytes != null &&
                TryGetExactReceivedDescriptor(exactManifest, exactInfoBytes,
                    out CampaignRevisionReference descriptorReference, out _,
                    out ushort declaredFormatVersion) &&
                sourceReference.Equals(expectedReference) &&
                sourceReference.Equals(descriptorReference) &&
                infoFormatVersion == declaredFormatVersion &&
                exactInfoBytes.LongLength == (long)InfoLength &&
                DigestMatches(exactInfoBytes, infoDigest);
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create()) return hash.ComputeHash(bytes);
        }

        private static bool DigestMatches(byte[] bytes, byte[] expected)
        {
            if (bytes == null || expected == null || expected.Length != 32) return false;
            byte[] actual = Hash(bytes);
            int difference = 0;
            for (int i = 0; i < actual.Length; i++) difference |= actual[i] ^ expected[i];
            return difference == 0;
        }
    }
}
