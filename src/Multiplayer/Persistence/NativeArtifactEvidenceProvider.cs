using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Decodes the exact staged GameSave bytes. The game-bound adapter runs the
    /// bounded binary preflight under the native decode permit and the native
    /// boundary validators, and refuses on any failure. It must not return a
    /// decoded object on refusal that the caller could mistake for proof.
    /// WP-11 S1: the same permit window reads the root-member digests of the same
    /// bytes (one walk), and the adapter closes that root set before it decodes.
    /// The digests are in memory only and are never persisted or sent.
    /// </summary>
    internal delegate bool NativeArtifactDecodeSeam(byte[] exactBytes, Func<bool> isCurrent,
        out object decodedSave,
        out IReadOnlyList<KeyValuePair<string, byte[]>> rootMembers, out string refusal);

    /// <summary>
    /// Captures the pinned native roots of a decoded save. Game-bound, because
    /// the roots are read from the GameSave itself.
    /// </summary>
    internal delegate bool NativeArtifactRootsSeam(object decodedSave,
        bool allowNullPlayerSecondarySlots,
        out NativeArtifactItemLocator.NativeSaveRoots roots);

    /// <summary>A native world item root the decoded save carries, with its canonical locator.</summary>
    internal sealed class NativeWorldNode
    {
        internal NativeWorldNode(string locator, object item)
        {
            Locator = locator;
            Item = item;
        }

        internal string Locator { get; }

        /// <summary>The live Item for a binary root; null for a JSON root.</summary>
        internal object Item { get; }
    }

    /// <summary>
    /// Enumerates the native world item roots of the pinned roots. Game-bound adapters
    /// may supply their own; the default reads the captured WGO rows.
    /// </summary>
    internal delegate bool NativeArtifactWorldEnumerationSeam(
        NativeArtifactItemLocator.NativeSaveRoots roots, List<NativeWorldNode> nodes,
        out string refusal);

    internal static class NativeArtifactWorldEnumeration
    {
        internal static bool EnumerateWorldRoots(NativeArtifactItemLocator.NativeSaveRoots roots,
            List<NativeWorldNode> nodes, out string refusal)
        {
            refusal = null;
            nodes.Clear();
            for (int i = 0; i < roots.Wgos.Count; i++)
            {
                SerializableWGO wgo = roots.Wgos[i];
                bool binary = wgo.item != null;
                bool json = !string.IsNullOrEmpty(wgo.item_data);
                if (!binary && !json) continue;
                if (binary && json)
                {
                    refusal = "a native WGO has both a binary and a JSON item root";
                    return false;
                }
                string index = NativeArtifactItemLocator.FormatIndex(i);
                nodes.Add(new NativeWorldNode(
                    "world/map/wgo/" + index + (binary ? "/item" : "/item_data"),
                    binary ? (object)wgo.item : null));
            }
            return true;
        }
    }

    /// <summary>
    /// Closes the native root set of one exact frame (WP-11 S1). Each root member's
    /// SHA-256 comes from NativeSaveBinaryPreflight.TryReadRootMemberDigests, in file
    /// order. Classification reuses <see cref="LegacyNativeImportOwnershipTable"/>, the
    /// same GameSave root table the GKNW witness uses, so the two routes cannot disagree
    /// about an owner. The table's eleven catalog-ignored members count as classified
    /// because the user decided on 2026-11-13 to follow their catalog reason text.
    /// The closure proves names, classes and uniqueness only. It does not prove file
    /// order is load order, that the digests match any decoded value, or any capsule.
    /// </summary>
    internal static class NativeArtifactRootClosure
    {
        // Equal to NativeSaveBinaryPreflight.MaxRootMemberDigests; a source pin in the
        // provider suite checks that the two constants stay equal.
        internal const int MaximumRootMembers = 64;
        internal const int DigestBytes = 32;

        internal static bool TryValidate(IReadOnlyList<KeyValuePair<string, byte[]>> members,
            out string refusal)
        {
            refusal = null;
            if (members == null) return Refuse("the root-member digests are missing", out refusal);
            if (!LegacyNativeImportOwnershipTable.IsWellFormed(LegacyNativeImportOwnershipTable.Entries))
                return Refuse("the ownership table is malformed", out refusal);
            if (members.Count == 0) return Refuse("the frame has no root members", out refusal);
            if (members.Count > MaximumRootMembers)
                return Refuse("more root members than the bound", out refusal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            var digests = new HashSet<string>(StringComparer.Ordinal);
            bool hasCampaign = false;
            bool hasCharacter = false;
            for (int index = 0; index < members.Count; index++)
            {
                KeyValuePair<string, byte[]> member = members[index];
                if (string.IsNullOrEmpty(member.Key) || member.Value == null ||
                    member.Value.Length != DigestBytes)
                    return Refuse("a root member is unnamed or its digest is not 32 bytes", out refusal);
                if (!names.Add(member.Key))
                    return Refuse("a root member name appears twice", out refusal);
                if (!digests.Add(Convert.ToBase64String(member.Value)))
                    return Refuse("two root members share one digest", out refusal);
                LegacyNativeImportRootOwner owner;
                if (!LegacyNativeImportOwnershipTable.TryClassify(
                        LegacyNativeImportOwnershipTable.Entries, member.Key, out owner))
                    return Refuse("a root member is not in the ownership table", out refusal);
                if (owner == LegacyNativeImportRootOwner.Campaign) hasCampaign = true;
                if (owner == LegacyNativeImportRootOwner.Character) hasCharacter = true;
            }
            if (!hasCampaign || !hasCharacter)
                return Refuse("the root set lacks a campaign or a character member", out refusal);
            return true;
        }

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }
    }

    internal sealed class ReferenceIdentity : IEqualityComparer<object>
    {
        internal static readonly ReferenceIdentity Instance = new ReferenceIdentity();
        public new bool Equals(object left, object right) => ReferenceEquals(left, right);
        public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
    }

    /// <summary>
    /// The portable core of the native artifact-evidence provider. It takes the
    /// staged manifest, the exact native bytes, the custody ledger, the saved
    /// host and one capsule and one admitted frame per character (index-aligned),
    /// then proves the world-item nodes and the saved-host shadow through the
    /// shared install builders. It never builds a node by itself, and it returns
    /// outputs only when every step succeeded. The standard admission still runs
    /// <see cref="ArtifactProjectionClosure.TryValidateContent"/> over them.
    /// Not wired into any production caller yet.
    /// </summary>
    internal sealed class NativeArtifactEvidenceProvider : ICompleteCheckpointNativeArtifactEvidenceProvider
    {
        private readonly NativeArtifactDecodeSeam decode;
        private readonly NativeArtifactRootsSeam captureRoots;
        private readonly NativeArtifactWorldEnumerationSeam enumerateWorlds;

        internal NativeArtifactEvidenceProvider(NativeArtifactDecodeSeam decodeSeam,
            NativeArtifactRootsSeam rootsSeam,
            NativeArtifactWorldEnumerationSeam worldEnumeration = null)
        {
            if (decodeSeam == null) throw new ArgumentNullException(nameof(decodeSeam));
            if (rootsSeam == null) throw new ArgumentNullException(nameof(rootsSeam));
            decode = decodeSeam;
            captureRoots = rootsSeam;
            enumerateWorlds = worldEnumeration ?? NativeArtifactWorldEnumeration.EnumerateWorldRoots;
        }

        public bool TryGetEvidence(CheckpointManifest manifest, ArtifactCustodyLedger ledger,
            byte[] exactNativeData, ulong savedHostSteamId,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> capsules,
            IReadOnlyList<CampaignCharacterRecordFrame> frames, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
            out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            out string refusal)
        {
            worldNodes = null;
            savedHostShadow = null;
            refusal = null;
            try
            {
                ArtifactProjectionWorldNodeSnapshot[] nodes;
                ArtifactProjectionSavedHostShadowSnapshot shadow;
                if (!Build(manifest, ledger, exactNativeData, savedHostSteamId, capsules,
                        frames, isCurrent, out nodes, out shadow, out refusal))
                    return false;
                worldNodes = nodes;
                savedHostShadow = shadow;
                return true;
            }
            catch (Exception)
            {
                return Refuse("the evidence build faulted", out refusal);
            }
        }

        private bool Build(CheckpointManifest manifest, ArtifactCustodyLedger ledger,
            byte[] exactBytes, ulong savedHost,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> capsules,
            IReadOnlyList<CampaignCharacterRecordFrame> frames, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
            out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow, out string refusal)
        {
            worldNodes = null;
            savedHostShadow = null;
            refusal = null;
            if (manifest == null || manifest.Lineage == null || manifest.NativeData == null ||
                ledger == null || exactBytes == null || capsules == null || frames == null ||
                isCurrent == null)
                return Refuse("an evidence input is missing", out refusal);
            if (savedHost == 0UL) return Refuse("the saved host is unbound", out refusal);
            if (ledger.EncodingVersion != 2)
                return Refuse("unsupported artifact custody encoding", out refusal);
            if (ledger.CampaignId != manifest.Lineage.CampaignId)
                return Refuse("the artifact ledger belongs to another campaign", out refusal);
            if (manifest.NativeData.FormatVersion != 1 || manifest.NativeData.ByteLength == 0UL)
                return Refuse("unsupported native descriptor", out refusal);
            if (capsules.Count < 1 || capsules.Count > ArtifactProjectionCapsuleSnapshot.MaximumCapsules ||
                capsules.Count != manifest.CharacterCount || frames.Count != manifest.CharacterCount)
                return Refuse("the evidence is not one capsule and frame per character", out refusal);

            // Step 1: the exact bytes must be the manifest's native content.
            if ((ulong)exactBytes.Length != manifest.NativeData.ByteLength)
                return Refuse("the native bytes length differs from the manifest", out refusal);
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(exactBytes);
            if (!SameBytes(digest, manifest.NativeData.GetHash()))
                return Refuse("the native bytes hash differs from the manifest", out refusal);
            if (!isCurrent()) return Refuse("superseded before decode", out refusal);

            // Step 2: decode through the injected seam. The seam also reads the root-member
            // digests of these bytes; the root set must close before the decoded save is used.
            object decoded;
            IReadOnlyList<KeyValuePair<string, byte[]>> rootMembers;
            string decodeRefusal;
            if (!decode(exactBytes, isCurrent, out decoded, out rootMembers, out decodeRefusal) ||
                decoded == null)
                return Refuse("native decode refused: " + (decodeRefusal ?? "no decoded save"),
                    out refusal);
            if (!isCurrent()) return Refuse("superseded during decode", out refusal);

            // Step 2b: the seam must not have written into the exact bytes, and the root set
            // of those bytes must close (every member named, classified, unique and bounded).
            byte[] digestAfterDecode;
            using (SHA256 algorithm = SHA256.Create())
                digestAfterDecode = algorithm.ComputeHash(exactBytes);
            if (!SameBytes(digestAfterDecode, digest))
                return Refuse("the native bytes changed during decode", out refusal);
            string rootRefusal;
            if (!NativeArtifactRootClosure.TryValidate(rootMembers, out rootRefusal))
                return Refuse("native root closure refused: " + rootRefusal, out refusal);

            // Step 2c (WP-11 S3): the digests the seam recomputed from these exact bytes, under the
            // decode permit, must equal the set the manifest stores. A retained manifest with no
            // set is accepted as it was; a stored set that differs refuses, changing nothing.
            if (manifest.HasRootMemberDigests &&
                !CheckpointRootDigestSet.TryMatchRecomputed(manifest.RootMemberDigests, rootMembers,
                    out string digestRefusal))
                return Refuse("native root digests differ from the manifest: " + digestRefusal, out refusal);

            // Step 3: capture and pin the native roots of the decoded save.
            NativeArtifactItemLocator.NativeSaveRoots roots;
            if (!captureRoots(decoded, true, out roots) || roots == null ||
                !roots.IsStillCurrent())
                return Refuse("the decoded save's native roots are unavailable", out refusal);

            // Bindings: one capsule per character, each frame its capsule's owner
            // and revision, no owner twice, and exactly one capsule for the saved host.
            var owners = new HashSet<ulong>();
            var sharedCapsules = new ArtifactProjectionCapsuleSnapshot[capsules.Count];
            int hostIndex = -1;
            for (int i = 0; i < capsules.Count; i++)
            {
                ArtifactProjectionCapsuleSnapshot capsule = capsules[i];
                CampaignCharacterRecordFrame frame = frames[i];
                if (capsule == null || frame == null)
                    return Refuse("a capsule or frame is missing for character " + i, out refusal);
                if (frame.SteamId != capsule.OwnerActorSteamId ||
                    frame.CharacterRevision != capsule.CharacterRevision)
                    return Refuse("a frame is not its capsule's owner and revision", out refusal);
                if (!capsule.HasArtifactProjectionSection || frame.ArtifactProjections == null)
                    return Refuse("a character carries no artifact projection section", out refusal);
                if (!owners.Add(capsule.OwnerActorSteamId))
                    return Refuse("two capsules share an owner", out refusal);
                if (capsule.OwnerActorSteamId == savedHost) hostIndex = i;
                sharedCapsules[i] = capsule;
            }
            if (hostIndex < 0) return Refuse("no capsule belongs to the saved host", out refusal);

            Dictionary<Guid, ArtifactCustodyRecord> currentByProjection;
            Dictionary<Guid, RetiredArtifactProjectionRecord> retiredByProjection;
            if (!JoinerProfileManager.TryBuildArtifactProjectionLookup(ledger,
                    out currentByProjection, out retiredByProjection))
                return Refuse("the artifact custody ledger is ambiguous", out refusal);
            ArtifactProjectionNativeSaveContentDescriptor nativeDescriptor;
            if (!ArtifactProjectionNativeSaveContentDescriptor.TryCreatePassive(
                    manifest.NativeData.FormatVersion, manifest.NativeData.ByteLength, digest,
                    out nativeDescriptor) || nativeDescriptor == null)
                return Refuse("the native descriptor is unavailable", out refusal);

            // Step 3b: every native world item root must be a ledger World record, listed
            // once. An unledgered item or a duplicate node for one item is refused.
            var natives = new List<NativeWorldNode>();
            string enumerationRefusal;
            if (!enumerateWorlds(roots, natives, out enumerationRefusal) || natives == null)
                return Refuse("native world enumeration refused: " + enumerationRefusal, out refusal);
            if (!isCurrent() || !roots.IsStillCurrent())
                return Refuse("superseded during world enumeration", out refusal);
            var ledgerWorld = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord record = ledger.GetArtifact(i);
                if (record.Custody == ArtifactCustodyKind.World && record.Projection != null)
                    ledgerWorld.Add(record.Projection.Locator);
            }
            var seenLocators = new HashSet<string>(StringComparer.Ordinal);
            var seenItems = new HashSet<object>(ReferenceIdentity.Instance);
            foreach (NativeWorldNode node in natives)
            {
                if (node == null) return Refuse("a native world node is missing", out refusal);
                if (!seenLocators.Add(node.Locator) ||
                    (node.Item != null && !seenItems.Add(node.Item)))
                    return Refuse("a native world node is listed twice", out refusal);
                if (!ledgerWorld.Contains(node.Locator))
                    return Refuse("an unledgered native world item", out refusal);
            }

            // Step 4: the world-item nodes, proven ledger-to-native.
            ArtifactProjectionWorldNodeSnapshot[] nodes;
            List<NativeArtifactItemLocator.Location> worldLocations;
            CampaignObligationsFailure failure;
            if (!JoinerProfileManager.TryBuildWorldSnapshots(ledger, currentByProjection, roots,
                    digest, isCurrent, out nodes, out worldLocations, out failure) ||
                nodes == null || worldLocations == null)
                return Refuse("the world nodes are unproven (" + failure + ")", out refusal);
            if (!isCurrent() || !roots.IsStillCurrent())
                return Refuse("superseded after the world nodes", out refusal);

            // Step 5: the saved-host shadow, from the host frame and its capsule.
            CampaignCharacterRecordFrame hostFrame = frames[hostIndex];
            bool supportsNestedHostItems = hostFrame.ProfileFormatVersion ==
                CampaignCharacterRecordCodec.ProfileFormatVersion;
            if (roots.PlayerContainsNullSecondarySlots && !supportsNestedHostItems)
                return Refuse("null player secondary slots require the selected format-20 host profile",
                    out refusal);
            var pins = new NativeArtifactItemLocator.ItemContentPinSet();
            ArtifactProjectionSavedHostShadowSnapshot shadow;
            if (!JoinerProfileManager.TryBuildSavedHostShadow(savedHost, hostFrame,
                    hostFrame.ArtifactProjections, sharedCapsules, currentByProjection,
                    retiredByProjection, worldLocations, nativeDescriptor, roots, isCurrent,
                    pins, supportsNestedHostItems, out shadow, out failure) || shadow == null)
                return Refuse("the saved-host shadow is unproven (" + failure + ")", out refusal);

            // Step 6: currentness again, then the only success path.
            if (!isCurrent() || !roots.IsStillCurrent() || !pins.IsStillCurrent())
                return Refuse("superseded before return", out refusal);
            worldNodes = nodes;
            savedHostShadow = shadow;
            refusal = null;
            return true;
        }

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = "native artifact evidence refused: " + reason;
            return false;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
    /// <summary>
    /// The production binding around the core provider. It accepts evidence only for the
    /// bound session host and campaign, and only while the bound native target is current.
    /// </summary>
    internal sealed class NativeArtifactEvidenceBinding : ICompleteCheckpointNativeArtifactEvidenceProvider
    {
        private readonly ulong expectedHost;
        private readonly Guid expectedCampaign;
        private readonly Func<bool> targetIsCurrent;
        private readonly ICompleteCheckpointNativeArtifactEvidenceProvider inner;

        internal NativeArtifactEvidenceBinding(ulong sessionHostSteamId, Guid campaignId,
            Func<bool> nativeTargetIsCurrent, ICompleteCheckpointNativeArtifactEvidenceProvider provider)
        {
            if (sessionHostSteamId == 0UL || campaignId == Guid.Empty ||
                nativeTargetIsCurrent == null || provider == null)
                throw new ArgumentException("the native artifact evidence binding is incomplete");
            expectedHost = sessionHostSteamId;
            expectedCampaign = campaignId;
            targetIsCurrent = nativeTargetIsCurrent;
            inner = provider;
        }

        public bool TryGetEvidence(CheckpointManifest manifest, ArtifactCustodyLedger ledger,
            byte[] exactNativeData, ulong savedHostSteamId,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> capsules,
            IReadOnlyList<CampaignCharacterRecordFrame> frames, Func<bool> isCurrent,
            out ArtifactProjectionWorldNodeSnapshot[] worldNodes,
            out ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            out string refusal)
        {
            worldNodes = null;
            savedHostShadow = null;
            refusal = null;
            if (manifest == null || manifest.Lineage == null)
            {
                refusal = "native artifact evidence refused: an evidence input is missing";
                return false;
            }
            if (savedHostSteamId != expectedHost)
            {
                refusal = "native artifact evidence refused: the saved host is not the session host";
                return false;
            }
            if (!IsBoundCampaign(manifest.Lineage))
            {
                refusal = "native artifact evidence refused: the manifest belongs to another campaign";
                return false;
            }
            if (!targetIsCurrent())
            {
                refusal = "native artifact evidence refused: the native target is no longer current";
                return false;
            }
            Func<bool> bound = () => targetIsCurrent() && isCurrent != null && isCurrent();
            return inner.TryGetEvidence(manifest, ledger, exactNativeData, savedHostSteamId,
                capsules, frames, bound, out worldNodes, out savedHostShadow, out refusal);
        }

        // The bound campaign's own checkpoint, or the first checkpoint of a new campaign forked from
        // it (a separate save of the same running world): both were cut from the bound native target.
        private bool IsBoundCampaign(CampaignLineage lineage)
            => lineage.CampaignId == expectedCampaign ||
               lineage.Kind == CampaignLineageKind.Fork && lineage.Parent != null &&
               lineage.Parent.CampaignId == expectedCampaign;
    }
}
