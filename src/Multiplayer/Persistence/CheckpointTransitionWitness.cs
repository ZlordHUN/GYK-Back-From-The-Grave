using System;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointTransitionWitnessFailure
    {
        None,
        InvalidReference,
        InvalidManifest,
        InvalidParent,
        Oversized,
        Malformed,
        NonCanonical,
        DigestMismatch
    }

    /// <summary>
    /// Bounded content-only support for validating one checkpoint's immediate
    /// lineage transition. It retains only the canonical parent manifest, never
    /// the parent's container, payloads, parent witness, or live authority.
    /// </summary>
    public sealed class CheckpointTransitionWitness
    {
        private readonly byte[] parentManifestBytes;
        private readonly byte[] digest;

        internal CheckpointTransitionWitness(CampaignRevisionReference childReference,
            CheckpointManifest parentManifest, byte[] ownedParentManifestBytes,
            byte[] ownedDigest)
        {
            ChildReference = childReference ?? throw new ArgumentNullException(nameof(childReference));
            ParentManifest = parentManifest;
            parentManifestBytes = ownedParentManifestBytes;
            digest = ownedDigest ?? throw new ArgumentNullException(nameof(ownedDigest));
        }

        public CampaignRevisionReference ChildReference { get; }
        public bool HasParent => ParentManifest != null;
        public CheckpointManifest ParentManifest { get; }
        public CampaignRevisionReference ParentReference
        {
            get
            {
                if (ParentManifest == null || !CheckpointManifestCodec.TryGetReference(
                        ParentManifest, out CampaignRevisionReference reference, out _)) return null;
                return reference;
            }
        }

        public int ParentManifestLength => parentManifestBytes?.Length ?? 0;
        public byte[] GetParentManifestBytes() => parentManifestBytes == null
            ? Array.Empty<byte>() : (byte[])parentManifestBytes.Clone();
        public byte[] GetDigest() => (byte[])digest.Clone();

        public bool MatchesChild(CheckpointManifest child)
        {
            if (child == null || !CheckpointManifestCodec.TryGetReference(child,
                    out CampaignRevisionReference actualChild, out _) ||
                !ChildReference.Equals(actualChild)) return false;
            CampaignRevisionReference expectedParent = child.Lineage?.Parent;
            if (child.Lineage == null) return false;
            if (child.Lineage.Kind == CampaignLineageKind.NewCampaign)
                return ParentManifest == null && expectedParent == null && child.Lineage.Revision == 1UL &&
                    CheckpointManifestSelection.TryValidateHistoryTransition(child, null, null, out _);
            if (ParentManifest == null || expectedParent == null || ParentReference == null ||
                !ParentReference.Equals(expectedParent)) return false;
            return CheckpointManifestSelection.TryValidateHistoryTransition(child,
                ParentManifest, expectedParent, out _);
        }

        public static bool TryCreate(CheckpointManifest child,
            CheckpointManifest parent, out CheckpointTransitionWitness witness,
            out CheckpointTransitionWitnessFailure failure)
        {
            witness = null;
            failure = CheckpointTransitionWitnessFailure.InvalidManifest;
            if (child == null || child.Lineage == null ||
                !CheckpointManifestCodec.TryGetReference(child,
                    out CampaignRevisionReference childReference, out _)) return false;

            byte[] parentBytes = null;
            if (parent != null && !CheckpointManifestCodec.TryEncode(parent,
                    out parentBytes, out _)) return false;
            if (parentBytes != null && parentBytes.Length > CheckpointManifestCodec.MaxPayloadBytes)
            {
                failure = CheckpointTransitionWitnessFailure.Oversized;
                return false;
            }

            if (child.Lineage.Kind == CampaignLineageKind.NewCampaign)
            {
                if (parent != null || child.Lineage.Parent != null || child.Lineage.Revision != 1UL)
                {
                    failure = CheckpointTransitionWitnessFailure.InvalidParent;
                    return false;
                }
            }
            else
            {
                if (parent == null || child.Lineage.Parent == null ||
                    !CheckpointManifestCodec.TryGetReference(parent,
                        out CampaignRevisionReference parentReference, out _) ||
                    !parentReference.Equals(child.Lineage.Parent) ||
                    !CheckpointManifestSelection.TryValidateHistoryTransition(child,
                        parent, child.Lineage.Parent, out _))
                {
                    failure = CheckpointTransitionWitnessFailure.InvalidParent;
                    return false;
                }
            }

            if (!CheckpointManifestSelection.TryValidateHistoryTransition(child,
                    parent, child.Lineage.Parent, out _))
            {
                failure = CheckpointTransitionWitnessFailure.InvalidParent;
                return false;
            }
            byte[] payload = CheckpointTransitionWitnessCodec.EncodeCore(childReference, parentBytes);
            byte[] hash = Hash(payload);
            witness = new CheckpointTransitionWitness(childReference, parent,
                parentBytes == null ? null : (byte[])parentBytes.Clone(), hash);
            failure = CheckpointTransitionWitnessFailure.None;
            return true;
        }

        internal static bool TryCreateFromCanonicalParentBytes(
            CheckpointManifest child, byte[] parentBytes,
            out CheckpointTransitionWitness witness,
            out CheckpointTransitionWitnessFailure failure)
        {
            witness = null;
            failure = CheckpointTransitionWitnessFailure.InvalidParent;
            if (child == null || child.Lineage == null) return false;
            CheckpointManifest parent = null;
            if (parentBytes != null)
            {
                byte[] frozen = (byte[])parentBytes.Clone();
                if (frozen.Length == 0 || frozen.Length > CheckpointManifestCodec.MaxPayloadBytes ||
                    !CheckpointManifestCodec.TryDecode(frozen, out parent, out _) ||
                    !CheckpointManifestCodec.TryEncode(parent, out byte[] canonical, out _) ||
                    !BytesEqual(frozen, canonical))
                {
                    failure = CheckpointTransitionWitnessFailure.NonCanonical;
                    return false;
                }
            }
            if (!TryCreate(child, parent, out witness, out failure)) return false;
            if ((parentBytes == null) != (witness.parentManifestBytes == null) ||
                parentBytes != null && !BytesEqual(witness.parentManifestBytes, parentBytes))
            {
                witness = null;
                failure = CheckpointTransitionWitnessFailure.NonCanonical;
                return false;
            }
            return true;
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        internal static bool ExactBytesEqual(byte[] left, byte[] right) => BytesEqual(left, right);
    }

    /// <summary>Canonical, checksummed and bounded frame for one immediate transition.</summary>
    public static class CheckpointTransitionWitnessCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'T', (byte)'W' };
        public const byte Version = 1;
        public const int MaximumEncodedBytes = 4 + 1 + 1 + CampaignLineageCodec.ReferenceSize + 2 +
            CheckpointManifestCodec.MaxPayloadBytes + 32;
        private const int MinimumEncodedBytes = 4 + 1 + 1 + CampaignLineageCodec.ReferenceSize + 2 + 32;

        public static bool TryEncode(CheckpointTransitionWitness witness,
            out byte[] payload, out CheckpointTransitionWitnessFailure failure)
        {
            payload = null;
            failure = CheckpointTransitionWitnessFailure.InvalidManifest;
            if (witness == null || witness.ChildReference == null) return false;
            byte[] parentBytes = witness.GetParentManifestBytes();
            if (parentBytes.Length > CheckpointManifestCodec.MaxPayloadBytes ||
                (witness.HasParent != (parentBytes.Length > 0)) ||
                !CampaignLineageCodec.TryEncodeReference(witness.ChildReference,
                    out byte[] childBytes, out _))
            {
                failure = CheckpointTransitionWitnessFailure.Oversized;
                return false;
            }
            byte[] canonicalParent = null;
            if (witness.HasParent && !CheckpointManifestCodec.TryEncode(witness.ParentManifest,
                    out canonicalParent, out _)) return false;
            if (witness.HasParent && !CheckpointTransitionWitness.ExactBytesEqual(
                    parentBytes, canonicalParent))
            {
                failure = CheckpointTransitionWitnessFailure.NonCanonical;
                return false;
            }

            payload = EncodeCore(witness.ChildReference, witness.HasParent ? parentBytes : null);
            failure = CheckpointTransitionWitnessFailure.None;
            return true;
        }

        public static bool TryDecode(byte[] payload,
            out CheckpointTransitionWitness witness,
            out CheckpointTransitionWitnessFailure failure)
        {
            witness = null;
            failure = CheckpointTransitionWitnessFailure.Malformed;
            if (payload == null || payload.Length < MinimumEncodedBytes ||
                payload.Length > MaximumEncodedBytes) return false;
            byte[] frozen = (byte[])payload.Clone();
            try
            {
                for (int i = 0; i < Magic.Length; i++)
                    if (frozen[i] != Magic[i]) return false;
                if (frozen[4] != Version || (frozen[5] != 0 && frozen[5] != 1)) return false;
                int offset = 6;
                var childBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, childBytes, 0, childBytes.Length);
                offset += childBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(childBytes,
                        out CampaignRevisionReference childReference, out _)) return false;
                int parentLength = frozen[offset] | (frozen[offset + 1] << 8);
                offset += 2;
                bool hasParent = frozen[5] == 1;
                if ((hasParent && (parentLength == 0 || parentLength > CheckpointManifestCodec.MaxPayloadBytes)) ||
                    (!hasParent && parentLength != 0) ||
                    frozen.Length != offset + parentLength + 32) return false;

                byte[] parentBytes = null;
                CheckpointManifest parent = null;
                if (hasParent)
                {
                    parentBytes = new byte[parentLength];
                    Buffer.BlockCopy(frozen, offset, parentBytes, 0, parentLength);
                    if (!CheckpointManifestCodec.TryDecode(parentBytes, out parent, out _) ||
                        !CheckpointManifestCodec.TryEncode(parent, out byte[] canonicalParent, out _) ||
                        !CheckpointTransitionWitness.ExactBytesEqual(parentBytes, canonicalParent))
                    {
                        failure = CheckpointTransitionWitnessFailure.NonCanonical;
                        return false;
                    }
                }
                byte[] computed = Hash(frozen, 0, frozen.Length - 32);
                var stored = new byte[32];
                Buffer.BlockCopy(frozen, frozen.Length - 32, stored, 0, stored.Length);
                if (!CheckpointTransitionWitness.ExactBytesEqual(computed, stored))
                {
                    failure = CheckpointTransitionWitnessFailure.DigestMismatch;
                    return false;
                }

                byte[] frameDigest = Hash(frozen, 0, frozen.Length);
                var candidate = new CheckpointTransitionWitness(childReference, parent,
                    parentBytes, frameDigest);
                byte[] canonical = EncodeCore(childReference, parentBytes);
                if (!CheckpointTransitionWitness.ExactBytesEqual(frozen, canonical))
                {
                    failure = CheckpointTransitionWitnessFailure.NonCanonical;
                    return false;
                }
                witness = candidate;
                failure = CheckpointTransitionWitnessFailure.None;
                return true;
            }
            catch (Exception)
            {
                witness = null;
                failure = CheckpointTransitionWitnessFailure.Malformed;
                return false;
            }
        }

        internal static byte[] EncodeCore(CampaignRevisionReference childReference,
            byte[] parentManifestBytes)
        {
            if (childReference == null || parentManifestBytes != null &&
                parentManifestBytes.Length > CheckpointManifestCodec.MaxPayloadBytes)
                throw new ArgumentException("A bounded child witness is required.");
            if (!CampaignLineageCodec.TryEncodeReference(childReference,
                    out byte[] childBytes, out _))
                throw new ArgumentException("The child reference is invalid.");
            int parentLength = parentManifestBytes?.Length ?? 0;
            int prefixLength = 4 + 1 + 1 + childBytes.Length + 2 + parentLength;
            var payload = new byte[prefixLength + 32];
            Buffer.BlockCopy(Magic, 0, payload, 0, Magic.Length);
            payload[4] = Version;
            payload[5] = parentManifestBytes == null ? (byte)0 : (byte)1;
            int offset = 6;
            Buffer.BlockCopy(childBytes, 0, payload, offset, childBytes.Length);
            offset += childBytes.Length;
            payload[offset++] = (byte)parentLength;
            payload[offset++] = (byte)(parentLength >> 8);
            if (parentLength > 0) Buffer.BlockCopy(parentManifestBytes, 0, payload, offset, parentLength);
            byte[] digest = Hash(payload, 0, prefixLength);
            Buffer.BlockCopy(digest, 0, payload, prefixLength, digest.Length);
            return payload;
        }

        private static byte[] Hash(byte[] bytes, int offset, int count)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes, offset, count);
        }
    }
}
