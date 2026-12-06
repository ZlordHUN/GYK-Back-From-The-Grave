using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Bounded diagnostics, without caller-controlled path or payload text.</summary>
    public enum CampaignLineageFailure
    {
        None,
        MissingReference,
        InvalidCampaignId,
        InvalidRevision,
        InvalidManifestHash,
        InvalidKind,
        InvalidParent,
        RevisionExhausted,
        HeadMismatch,
        UnexpectedTransition,
        UnsupportedVersion,
        MalformedPayload,
        TrailingData
    }

    public enum CampaignLineageKind : byte
    {
        NewCampaign = 0,
        Continue = 1,
        Fork = 2
    }

    /// <summary>
    /// Exact identity of a campaign checkpoint. The digest names the complete
    /// future checkpoint manifest, not only the native .dat file. Constructing
    /// or decoding this value proves neither its contents nor durable commitment.
    /// No host, lobby, slot, world seed, timestamp or session counter is identity.
    /// </summary>
    public sealed class CampaignRevisionReference : IEquatable<CampaignRevisionReference>
    {
        public const int ManifestHashBytes = 32;
        private readonly byte[] manifestHash;

        private CampaignRevisionReference(Guid campaignId, ulong revision, byte[] ownedHash)
        {
            CampaignId = campaignId;
            Revision = revision;
            manifestHash = ownedHash;
            CampaignIdText = campaignId.ToString("N");
            var text = new char[ManifestHashBytes * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < ownedHash.Length; i++)
            {
                text[2 * i] = hex[ownedHash[i] >> 4];
                text[2 * i + 1] = hex[ownedHash[i] & 15];
            }
            ManifestHashText = new string(text);
        }

        public Guid CampaignId { get; }
        public ulong Revision { get; }
        public string CampaignIdText { get; }
        public string ManifestHashText { get; }

        public byte[] GetManifestHash() => (byte[])manifestHash.Clone();

        public static bool TryCreate(Guid campaignId, ulong revision, byte[] manifestHash,
            out CampaignRevisionReference reference, out CampaignLineageFailure failure)
        {
            reference = null;
            if (campaignId == Guid.Empty)
            {
                failure = CampaignLineageFailure.InvalidCampaignId;
                return false;
            }
            if (revision == 0)
            {
                failure = CampaignLineageFailure.InvalidRevision;
                return false;
            }
            if (manifestHash == null || manifestHash.Length != ManifestHashBytes)
            {
                failure = CampaignLineageFailure.InvalidManifestHash;
                return false;
            }
            byte[] frozen = (byte[])manifestHash.Clone();
            bool any = false;
            for (int i = 0; i < frozen.Length; i++) any |= frozen[i] != 0;
            if (!any)
            {
                failure = CampaignLineageFailure.InvalidManifestHash;
                return false;
            }
            reference = new CampaignRevisionReference(campaignId, revision, frozen);
            failure = CampaignLineageFailure.None;
            return true;
        }

        /// <summary>
        /// Canonical storage spelling only: 32 lower-case hexadecimal GUID
        /// digits and 64 lower-case digest digits. Never trim, case-fold, accept
        /// a path, or silently reinterpret a legacy host-save hash as a manifest.
        /// </summary>
        public static bool TryParse(string campaignId, ulong revision, string manifestHash,
            out CampaignRevisionReference reference, out CampaignLineageFailure failure)
        {
            reference = null;
            if (!IsCanonicalHex(campaignId, 32) ||
                !Guid.TryParseExact(campaignId, "N", out Guid id) || id == Guid.Empty)
            {
                failure = CampaignLineageFailure.InvalidCampaignId;
                return false;
            }
            if (!IsCanonicalHex(manifestHash, ManifestHashBytes * 2))
            {
                failure = CampaignLineageFailure.InvalidManifestHash;
                return false;
            }
            var bytes = new byte[ManifestHashBytes];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((HexValue(manifestHash[2 * i]) << 4) | HexValue(manifestHash[2 * i + 1]));
            return TryCreate(id, revision, bytes, out reference, out failure);
        }

        public bool Equals(CampaignRevisionReference other)
        {
            if (ReferenceEquals(other, null) || CampaignId != other.CampaignId || Revision != other.Revision)
                return false;
            for (int i = 0; i < manifestHash.Length; i++)
                if (manifestHash[i] != other.manifestHash[i]) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CampaignRevisionReference);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = CampaignId.GetHashCode() * 31 + Revision.GetHashCode();
                for (int i = 0; i < manifestHash.Length; i++) hash = hash * 31 + manifestHash[i];
                return hash;
            }
        }

        public static bool operator ==(CampaignRevisionReference left, CampaignRevisionReference right)
            => ReferenceEquals(left, right) || (!ReferenceEquals(left, null) && left.Equals(right));

        public static bool operator !=(CampaignRevisionReference left, CampaignRevisionReference right)
            => !(left == right);

        private static bool IsCanonicalHex(string text, int length)
        {
            if (text == null || text.Length != length) return false;
            for (int i = 0; i < text.Length; i++)
                if (!(text[i] >= '0' && text[i] <= '9') && !(text[i] >= 'a' && text[i] <= 'f'))
                    return false;
            return true;
        }

        private static int HexValue(char digit) => digit <= '9' ? digit - '0' : digit - 'a' + 10;
    }

    /// <summary>
    /// A prospective manifest's lineage, not a published head. It intentionally
    /// excludes its own manifest hash: the future manifest embeds this record,
    /// then its complete bytes are hashed to obtain a revision reference.
    /// A structurally valid parent must still be independently verified by the
    /// checkpoint coordinator; these factories never discover or select a save.
    /// </summary>
    public sealed class CampaignLineage
    {
        private CampaignLineage(Guid campaignId, ulong revision, CampaignLineageKind kind,
            CampaignRevisionReference parent)
        {
            CampaignId = campaignId;
            Revision = revision;
            Kind = kind;
            Parent = parent;
        }

        public Guid CampaignId { get; }
        public ulong Revision { get; }
        public CampaignLineageKind Kind { get; }
        public CampaignRevisionReference Parent { get; }

        public static bool TryBegin(Guid campaignId, out CampaignLineage lineage,
            out CampaignLineageFailure failure)
            => TryCreate(campaignId, 1, CampaignLineageKind.NewCampaign, null, out lineage, out failure);

        public static bool TryContinue(CampaignRevisionReference parent, out CampaignLineage lineage,
            out CampaignLineageFailure failure)
        {
            lineage = null;
            if (parent == null)
            {
                failure = CampaignLineageFailure.InvalidParent;
                return false;
            }
            if (parent.Revision == ulong.MaxValue)
            {
                failure = CampaignLineageFailure.RevisionExhausted;
                return false;
            }
            return TryCreate(parent.CampaignId, parent.Revision + 1, CampaignLineageKind.Continue,
                parent, out lineage, out failure);
        }

        public static bool TryFork(Guid campaignId, CampaignRevisionReference parent,
            out CampaignLineage lineage, out CampaignLineageFailure failure)
            => TryCreate(campaignId, 1, CampaignLineageKind.Fork, parent, out lineage, out failure);

        public static bool TryCreate(Guid campaignId, ulong revision, CampaignLineageKind kind,
            CampaignRevisionReference parent, out CampaignLineage lineage, out CampaignLineageFailure failure)
        {
            lineage = null;
            if (campaignId == Guid.Empty)
            {
                failure = CampaignLineageFailure.InvalidCampaignId;
                return false;
            }
            if (revision == 0)
            {
                failure = CampaignLineageFailure.InvalidRevision;
                return false;
            }
            if (kind != CampaignLineageKind.NewCampaign && kind != CampaignLineageKind.Continue &&
                kind != CampaignLineageKind.Fork)
            {
                failure = CampaignLineageFailure.InvalidKind;
                return false;
            }
            if (kind == CampaignLineageKind.NewCampaign)
            {
                if (parent != null)
                {
                    failure = CampaignLineageFailure.InvalidParent;
                    return false;
                }
                if (revision != 1)
                {
                    failure = CampaignLineageFailure.InvalidRevision;
                    return false;
                }
            }
            else
            {
                if (parent == null || (kind == CampaignLineageKind.Continue
                        ? campaignId != parent.CampaignId : campaignId == parent.CampaignId))
                {
                    failure = CampaignLineageFailure.InvalidParent;
                    return false;
                }
                if (kind == CampaignLineageKind.Continue && parent.Revision == ulong.MaxValue)
                {
                    failure = CampaignLineageFailure.RevisionExhausted;
                    return false;
                }
                if (revision != (kind == CampaignLineageKind.Continue ? parent.Revision + 1 : 1))
                {
                    failure = CampaignLineageFailure.InvalidRevision;
                    return false;
                }
            }
            lineage = new CampaignLineage(campaignId, revision, kind, parent);
            failure = CampaignLineageFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Pure compare-head prerequisites, not mutation/admission capabilities.
    /// Callers must supply independently verified durable heads, authorize the
    /// chosen operation, and compare them again at an atomic publication boundary.
    /// A higher ordinal alone is never ancestry or permission to overwrite.
    /// </summary>
    public static class CampaignLineagePolicy
    {
        public static bool TryValidateResume(CampaignRevisionReference acknowledgedHead,
            CampaignRevisionReference selectedHead, out CampaignLineageFailure failure)
        {
            if (acknowledgedHead == null || selectedHead == null)
            {
                failure = CampaignLineageFailure.MissingReference;
                return false;
            }
            if (!acknowledgedHead.Equals(selectedHead))
            {
                failure = CampaignLineageFailure.HeadMismatch;
                return false;
            }
            failure = CampaignLineageFailure.None;
            return true;
        }

        public static bool TryValidateContinuation(CampaignRevisionReference expectedHead,
            CampaignRevisionReference currentHead, CampaignLineage candidate, out CampaignLineageFailure failure)
            => TryValidateTransition(expectedHead, currentHead, candidate, CampaignLineageKind.Continue, out failure);

        public static bool TryValidateFork(CampaignRevisionReference expectedSource,
            CampaignRevisionReference currentSource, CampaignLineage candidate, out CampaignLineageFailure failure)
            => TryValidateTransition(expectedSource, currentSource, candidate, CampaignLineageKind.Fork, out failure);

        private static bool TryValidateTransition(CampaignRevisionReference expected,
            CampaignRevisionReference current, CampaignLineage candidate, CampaignLineageKind kind,
            out CampaignLineageFailure failure)
        {
            if (!TryValidateResume(expected, current, out failure)) return false;
            if (candidate == null || candidate.Kind != kind)
            {
                failure = CampaignLineageFailure.UnexpectedTransition;
                return false;
            }
            if (!expected.Equals(candidate.Parent))
            {
                failure = CampaignLineageFailure.InvalidParent;
                return false;
            }
            failure = CampaignLineageFailure.None;
            return true;
        }
    }
}
