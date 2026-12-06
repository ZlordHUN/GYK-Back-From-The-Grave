using System;
using System.Globalization;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// A fresh format-18 body carries no items, buffs, receipts, or
        /// overhead payload, so its canonical encoding is small. Uploads larger
        /// than this are refused before any decode or allocation proportional
        /// to the general 16-MiB character bound.
        /// </summary>
        internal const int MaximumNativeBootstrapEntrantBodyBytes = 64 * 1024;

        /// <summary>
        /// Entrant side: derives this installation's own fresh format-18 body
        /// from its admitted native fresh recipe, its own Steam ID and default
        /// appearance, and the campaign default position supplied by the exact
        /// prepare request. The caller owns authentication and session custody;
        /// this method only produces content and proves that the result passes
        /// the same canonical decode the host performs.
        /// </summary>
        internal bool TryProduceNativeBootstrapEntrantProfileBody(
            NativeFreshPersonalRecipe recipe, ulong localSteamId,
            float x, float y, float z, CharacterCosmeticsState appearance,
            Func<bool> current, out NativeBootstrapProfileBodyContent content,
            out string refusal)
        {
            content = null;
            refusal = "the entrant fresh profile could not be produced";
            bool Live() => ReferenceEquals(Instance, this) && current != null &&
                current() && recipe != null && recipe.IsCurrent();
            if (localSteamId == 0UL || appearance == null || !Live())
                return false;

            if (!JoinerProfile.TryCreateNativeBootstrapEntrantFresh(recipe,
                    localSteamId, x, y, z, appearance, Live,
                    out JoinerProfile profile, out refusal) || profile == null ||
                !profile.TryFreezeNativeBootstrapEntrantProfileBody(localSteamId,
                    Live, out byte[] body, out CampaignCharacterRecordFailure failure))
            {
                if (string.IsNullOrEmpty(refusal))
                    refusal = "the entrant fresh profile could not be frozen";
                return false;
            }
            if (body.Length > MaximumNativeBootstrapEntrantBodyBytes)
            {
                refusal = "the entrant fresh profile exceeds its fresh-body bound";
                return false;
            }

            // Self-admission: decode the exact bytes through the production
            // capsule reader before offering them to any peer.
            failure = CampaignCharacterRecordFailure.InvalidProfileBody;
            if (!TryFrameEntrantCapsule(localSteamId, body, out byte[] capsule) ||
                !JoinerProfile.TryDeserializeCheckpointCharacter(capsule,
                    localSteamId, Live, out JoinerProfile decoded, out failure) ||
                decoded == null || !Live())
            {
                refusal = "the produced entrant body failed canonical checkpoint admission: " +
                    failure;
                return false;
            }

            if (!NativeBootstrapProfileBodyContent.TryCreateContent(localSteamId,
                    CampaignCharacterRecordCodec.FormatOfProfileBody(body), body,
                    out NativeBootstrapProfileBodyContent frozen) ||
                frozen == null || !Live())
            {
                refusal = "the entrant fresh profile content could not be frozen";
                return false;
            }
            content = frozen;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Host side: admits one uploaded entrant body only when it is
        /// byte-identical to the canonical fresh body this host derives from
        /// its verified recipe, the entrant's Steam ID, the exact H1 saved
        /// host position bound into that recipe, and the appearance decoded
        /// from the upload. The entrant controls only its appearance; every
        /// other field must equal the native fresh defaults exactly. The
        /// caller must already have bound <paramref name="entrantSteamId"/>
        /// to the authenticated sender and frozen roster.
        /// </summary>
        internal bool TryAdmitNativeBootstrapH2EntrantProfile(
            NativeBootstrapVerifiedHostRecipe verifiedRecipe, object exactOwner,
            ulong entrantSteamId, byte[] uploadedBody, Func<bool> current,
            out NativeBootstrapH2EntrantAdmission admission, out string refusal)
        {
            admission = null;
            Func<bool> live = () => ReferenceEquals(Instance, this) &&
                current != null && current();
            if (!NativeBootstrapH2DecodedEntrantEvidence.TryCreateFromUploadedBody(this,
                    verifiedRecipe, exactOwner, entrantSteamId, uploadedBody, live,
                    out NativeBootstrapH2DecodedEntrantEvidence evidence, out refusal) ||
                evidence == null)
                return false;
            if (!NativeBootstrapH2EntrantAdmission.TryCreateAfterProfileAdmission(
                    evidence, exactOwner, out NativeBootstrapH2EntrantAdmission admitted) ||
                admitted == null || !live() || !verifiedRecipe.IsCurrentFor(this))
            {
                refusal = "the admitted entrant capsule could not be bound to its exact H2 owner";
                return false;
            }
            admission = admitted;
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Host side, once per H2 operation: proves that this host's live
        /// admitted recipe reproduces the committed H1 host body exactly when
        /// rebuilt with the host's Steam ID, its committed appearance, and the
        /// H1 saved-host position, and only then mints the verified recipe
        /// that entrant admission requires. A recipe that drifted from the
        /// defaults H1 committed can therefore never admit entrants.
        /// </summary>
        internal bool TryVerifyNativeBootstrapRecipeReproducesHostBody(
            NativeFreshPersonalRecipe hostRecipe,
            NativeBootstrapH2Publication.NativeBootstrapH1BootstrapFacts committedH1,
            Func<bool> current, out NativeBootstrapVerifiedHostRecipe verified,
            out string refusal) =>
            NativeBootstrapVerifiedHostRecipe.TryCreate(this, hostRecipe, committedH1,
                current, out verified, out refusal);

        /// <summary>
        /// The exact revision-1 capsule framing the H2 publisher stores for an
        /// admitted entrant body; the entrant uses it to recognize its own
        /// keeper in the received H2.
        /// </summary>
        internal static bool TryFrameNativeBootstrapEntrantCapsule(ulong steamId,
            byte[] body, out byte[] capsule)
        {
            capsule = null;
            return steamId != 0UL && body != null && body.Length > 0 &&
                body.Length <= MaximumNativeBootstrapEntrantBodyBytes &&
                TryFrameEntrantCapsule(steamId, body, out capsule) && capsule != null;
        }

        private static bool TryFrameEntrantCapsule(ulong steamId, byte[] body,
            out byte[] capsule)
        {
            capsule = null;
            try
            {
                byte[] digest;
                using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(body);
                if (!CampaignCharacterArtifactProjectionSection.CreateEmpty(steamId, 1UL,
                        digest, out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                    !CampaignCharacterRecordCodec.TryEncodeCapsuleV2(steamId, 1UL,
                        CampaignCharacterRecordCodec.FormatOfProfileBody(body), body,
                        CampaignCharacterCapsuleGrantReceipts.CreateEmpty(steamId, 1UL),
                        artifacts, out CampaignCharacterRecordFrame frame, out _) ||
                    frame == null)
                    return false;
                capsule = frame.GetEncodedBytes();
                return true;
            }
            catch (Exception)
            {
                capsule = null;
                return false;
            }
        }

        private static bool BytesEqualConstant(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        /// <summary>
        /// A host fresh recipe proven to rebuild the exact committed H1 host
        /// body at the exact H1 saved-host position. Only that proof mints
        /// it, and only from facts read out of the committed H1 itself; it
        /// binds the profile manager instance, the recipe, the saved host,
        /// the bootstrap identity, the H1 reference, and the position bits,
        /// and entrant admission takes every one of those values from here.
        /// It is not transport, install, or gameplay authority.
        /// </summary>
        internal sealed class NativeBootstrapVerifiedHostRecipe
        {
            private readonly JoinerProfileManager manager;

            private NativeBootstrapVerifiedHostRecipe(JoinerProfileManager exactManager,
                NativeFreshPersonalRecipe recipe, ulong hostSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference, float x, float y, float z)
            {
                manager = exactManager;
                Recipe = recipe;
                HostSteamId = hostSteamId;
                BootstrapId = bootstrapId;
                H1Reference = h1Reference;
                X = x;
                Y = y;
                Z = z;
            }

            internal NativeFreshPersonalRecipe Recipe { get; }
            internal ulong HostSteamId { get; }
            internal Guid BootstrapId { get; }
            internal CampaignRevisionReference H1Reference { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }

            internal bool IsCurrentFor(JoinerProfileManager candidate) =>
                candidate != null && ReferenceEquals(manager, candidate) &&
                ReferenceEquals(Instance, candidate) && Recipe.IsCurrent();

            internal static bool TryCreate(JoinerProfileManager exactManager,
                NativeFreshPersonalRecipe hostRecipe,
                NativeBootstrapH2Publication.NativeBootstrapH1BootstrapFacts committedH1,
                Func<bool> current, out NativeBootstrapVerifiedHostRecipe verified,
                out string refusal)
            {
                verified = null;
                refusal = "the host recipe does not reproduce the committed H1 host body";
                bool Live() => exactManager != null &&
                    ReferenceEquals(Instance, exactManager) && current != null &&
                    current() && hostRecipe != null && hostRecipe.IsCurrent();
                if (committedH1 == null) return false;
                ulong hostSteamId = committedH1.HostSteamId;
                Guid bootstrapId = committedH1.BootstrapId;
                CampaignRevisionReference h1Reference = committedH1.H1Reference;
                byte[] committedHostBody = committedH1.CopyHostBody();
                float x = committedH1.X;
                float y = committedH1.Y;
                float z = committedH1.Z;
                if (hostSteamId == 0UL || bootstrapId == Guid.Empty ||
                    h1Reference == null || h1Reference.Revision != 1UL ||
                    committedHostBody == null || committedHostBody.Length == 0 ||
                    committedHostBody.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes ||
                    !Live())
                    return false;

                byte[] body;
                try { body = (byte[])committedHostBody.Clone(); }
                catch (Exception) { return false; }
                CampaignCharacterRecordFailure failure =
                    CampaignCharacterRecordFailure.InvalidProfileBody;
                JoinerProfile decoded = null;
                if (!TryFrameEntrantCapsule(hostSteamId, body, out byte[] capsule) ||
                    !JoinerProfile.TryDeserializeCheckpointCharacter(capsule, hostSteamId,
                        Live, out decoded, out failure) || decoded == null || !Live())
                {
                    refusal = "the committed H1 host body failed canonical decoding: " + failure;
                    return false;
                }
                CharacterCosmeticsState appearance = decoded.EntrantDecodedAppearance;
                if (appearance == null || !decoded.IsDecodedFreshEntrantShape(hostSteamId) ||
                    !JoinerProfile.TryCreateNativeBootstrapEntrantFresh(hostRecipe,
                        hostSteamId, x, y, z, appearance, Live,
                        out JoinerProfile expected, out _) ||
                    expected == null ||
                    !expected.TryFreezeNativeBootstrapEntrantProfileBody(hostSteamId, Live,
                        out byte[] expectedBody, out _) || !Live())
                    return false;
                if (!BytesEqualConstant(body, expectedBody))
                {
                    refusal = "the host recipe produced different fresh defaults than the committed H1 host body";
                    return false;
                }
                verified = new NativeBootstrapVerifiedHostRecipe(exactManager, hostRecipe,
                    hostSteamId, bootstrapId, h1Reference, x, y, z);
                refusal = string.Empty;
                return true;
            }
        }

        /// <summary>
        /// Opaque evidence that can be minted only by the complete strict check
        /// below: bounded upload, canonical decode under the exact entrant
        /// identity, fresh decoded shape, host re-derivation from its own
        /// recipe and the H1 saved-host position, and byte equality. It binds
        /// the entrant, the exact bootstrap/H1, and the admitting owner; it is
        /// not transport or install authority.
        /// </summary>
        internal sealed class NativeBootstrapH2DecodedEntrantEvidence
        {
            private readonly object owner;
            private readonly byte[] capsule;

            private NativeBootstrapH2DecodedEntrantEvidence(object exactOwner,
                ulong ownerSteamId, Guid bootstrapId,
                CampaignRevisionReference h1Reference, byte[] exactCapsule,
                float x, float y, float z)
            {
                owner = exactOwner;
                OwnerSteamId = ownerSteamId;
                BootstrapId = bootstrapId;
                H1Reference = h1Reference;
                capsule = (byte[])exactCapsule.Clone();
                X = x;
                Y = y;
                Z = z;
            }

            internal ulong OwnerSteamId { get; }
            internal Guid BootstrapId { get; }
            internal CampaignRevisionReference H1Reference { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            internal byte[] Capsule => (byte[])capsule.Clone();
            internal bool IsBoundTo(object expectedOwner) =>
                expectedOwner != null && ReferenceEquals(owner, expectedOwner);

            internal static bool TryCreateFromUploadedBody(
                JoinerProfileManager exactManager,
                NativeBootstrapVerifiedHostRecipe verifiedRecipe, object exactOwner,
                ulong entrantSteamId, byte[] uploadedBody, Func<bool> current,
                out NativeBootstrapH2DecodedEntrantEvidence evidence,
                out string refusal)
            {
                evidence = null;
                refusal = "the entrant fresh profile was not admitted for H2";
                NativeFreshPersonalRecipe hostRecipe = verifiedRecipe?.Recipe;
                bool Live() => current != null && current() && verifiedRecipe != null &&
                    verifiedRecipe.IsCurrentFor(exactManager);
                // Bound the upload before cloning, decoding, or any callback.
                if (exactOwner == null || entrantSteamId == 0UL || verifiedRecipe == null ||
                    entrantSteamId == verifiedRecipe.HostSteamId || uploadedBody == null ||
                    uploadedBody.Length == 0 ||
                    uploadedBody.Length > MaximumNativeBootstrapEntrantBodyBytes ||
                    !Live())
                    return false;
                Guid bootstrapId = verifiedRecipe.BootstrapId;
                CampaignRevisionReference h1Reference = verifiedRecipe.H1Reference;
                float expectedX = verifiedRecipe.X;
                float expectedY = verifiedRecipe.Y;
                float expectedZ = verifiedRecipe.Z;

                byte[] body;
                try { body = (byte[])uploadedBody.Clone(); }
                catch (Exception) { return false; }

                CampaignCharacterRecordFailure failure =
                    CampaignCharacterRecordFailure.InvalidProfileBody;
                JoinerProfile decoded = null;
                if (!TryFrameEntrantCapsule(entrantSteamId, body, out byte[] frozenCapsule) ||
                    !JoinerProfile.TryDeserializeCheckpointCharacter(frozenCapsule,
                        entrantSteamId, Live, out decoded, out failure) ||
                    decoded == null || !Live())
                {
                    refusal = "the uploaded entrant body failed canonical checkpoint decoding: " +
                        failure;
                    return false;
                }

                CharacterCosmeticsState appearance = decoded.EntrantDecodedAppearance;
                if (appearance == null || !decoded.IsDecodedFreshEntrantShape(entrantSteamId))
                {
                    refusal = "the uploaded entrant body is not a fresh revision-one character";
                    return false;
                }

                if (!JoinerProfile.TryCreateNativeBootstrapEntrantFresh(hostRecipe,
                        entrantSteamId, expectedX, expectedY, expectedZ, appearance,
                        Live, out JoinerProfile expected, out refusal) || expected == null ||
                    !expected.TryFreezeNativeBootstrapEntrantProfileBody(entrantSteamId,
                        Live, out byte[] expectedBody, out _) || !Live())
                {
                    if (string.IsNullOrEmpty(refusal))
                        refusal = "the host could not derive the expected entrant fresh body";
                    return false;
                }

                if (!BytesEqualConstant(body, expectedBody))
                {
                    refusal = "the uploaded entrant body differs from the exact native fresh defaults or saved-host position";
                    return false;
                }

                evidence = new NativeBootstrapH2DecodedEntrantEvidence(exactOwner,
                    entrantSteamId, bootstrapId, h1Reference, frozenCapsule, expectedX,
                    expectedY, expectedZ);
                if (Live())
                {
                    refusal = string.Empty;
                    return true;
                }
                evidence = null;
                refusal = "the entrant admission owner changed while minting evidence";
                return false;
            }
        }

        private sealed partial class JoinerProfile
        {
            internal CharacterCosmeticsState EntrantDecodedAppearance => cosmeticsState;

            /// <summary>
            /// Structural pre-check on a decoded upload before deriving the
            /// expected body; the byte comparison remains the admission rule.
            /// </summary>
            internal bool IsDecodedFreshEntrantShape(ulong expectedOwner)
            {
                return expectedOwner != 0UL &&
                    CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(sourceFormatVersion) &&
                    characterSteamId == expectedOwner && characterLineage == null &&
                    identificationColor == null &&
                    personalGrantReceipts.Count == 0 &&
                    inventoryItems.Count == 0 && toolbeltItems.Count == 0 &&
                    buffJsons.Count == 0 && string.IsNullOrEmpty(overheadItemJson) &&
                    BitConverter.ToInt32(BitConverter.GetBytes(buffsCapturedAtGameTime), 0) == 0;
            }

            /// <summary>
            /// The single deterministic entrant fresh-profile builder used by
            /// both the entrant (to produce) and the host (to re-derive). It
            /// mirrors the native fresh capture field set: empty inventories,
            /// toolbelt, buffs, receipts and overhead; the positive-zero empty
            /// buff sentinel; zero mixed residuals; no identification colour.
            /// </summary>
            internal static bool TryCreateNativeBootstrapEntrantFresh(
                NativeFreshPersonalRecipe recipe, ulong steamId,
                float x, float y, float z, CharacterCosmeticsState appearance,
                Func<bool> current, out JoinerProfile profile, out string error)
            {
                profile = null;
                error = "the entrant fresh profile could not be derived";
                bool Current() => current != null && current() && recipe != null &&
                    recipe.IsCurrent();
                if (recipe == null || steamId == 0UL || appearance == null ||
                    !IsFiniteInRange(x, -MaxPositionMagnitude, MaxPositionMagnitude) ||
                    !IsFiniteInRange(y, -MaxPositionMagnitude, MaxPositionMagnitude) ||
                    !IsFiniteInRange(z, -MaxPositionMagnitude, MaxPositionMagnitude) ||
                    !Current() || !EnsureRecordManifestCoverage() || !Current())
                    return false;

                var candidate = new JoinerProfile
                {
                    characterSteamId = steamId,
                    cosmeticsState = appearance,
                    identificationColor = null
                };

                if (!TryRecipeInteger(recipe, "inventory_size", 0,
                        out candidate.inventorySize) || !Current())
                    return false;
                candidate.money = recipe.Money;
                candidate.hasMoney = true;
                candidate.health = recipe.Health;
                candidate.hasHealthState = true;
                candidate.progress = recipe.Progress;
                candidate.durability = recipe.Durability;
                candidate.hasProgressDurabilityState = true;

                if (!TryRecipeParameter(recipe, "energy", 0f, out candidate.energy) ||
                    !TryRecipeParameter(recipe, "tiredness", 0f, out candidate.tiredness) ||
                    !TryRecipeParameter(recipe, "tired", 0f, out candidate.tired) ||
                    !Current())
                    return false;
                candidate.hasEnergyState = true;

                candidate.maximumHealth = recipe.MaximumHealth;
                candidate.maximumEnergy = recipe.MaximumEnergy;
                candidate.maximumSanity = recipe.MaximumSanity;
                candidate.hasMaximumStats = true;
                if (!TryRecipeParameter(recipe, "sanity", recipe.MaximumSanity,
                        out candidate.sanity) ||
                    !TryRecipeParameter(recipe, RedTechnologyPointsParam, 0f,
                        out candidate.redTechnologyPoints) ||
                    !TryRecipeParameter(recipe, GreenTechnologyPointsParam, 0f,
                        out candidate.greenTechnologyPoints) ||
                    !TryRecipeParameter(recipe, BlueTechnologyPointsParam, 0f,
                        out candidate.blueTechnologyPoints) ||
                    !TryRecipeParameter(recipe, VioletTechnologyPointsParam, 0f,
                        out candidate.violetTechnologyPoints) ||
                    !TryRecipeParameter(recipe, RefugeeGratitudeParam, 0f,
                        out candidate.refugeeGratitudePoints) ||
                    !Current())
                    return false;
                candidate.hasSanityState = true;
                candidate.hasTechnologyPointBalances = true;
                candidate.hasRefugeeGratitude = true;

                string[] keys = recipe.CopyParameterKeys();
                float[] values = recipe.CopyParameterValues();
                for (int i = 0; i < keys.Length; i++)
                {
                    bool receipt = QuestSideEffectSync.IsPersonalGrantReceipt(keys[i]);
                    if (!Current()) return false;
                    if (receipt)
                    {
                        error = "a fresh entrant recipe cannot carry a personal grant receipt";
                        return false;
                    }
                }
                for (int i = 0; i < PersonalMixedStatResiduals.Count; i++)
                {
                    if (!recipe.TryGetParameter(PersonalMixedStatResiduals.GetKey(i), 0f,
                            out float atom, out bool present) ||
                        present && BitConverter.ToInt32(BitConverter.GetBytes(atom), 0) != 0)
                    {
                        error = "a fresh entrant recipe carries an unexplained mixed atom";
                        return false;
                    }
                }

                candidate.personalGrantReceipts.Clear();
                // No campaign time exists before H2 release; positive zero is
                // only the canonical empty-buff sentinel, as for H1.
                candidate.buffsCapturedAtGameTime = 0f;
                candidate.hasBuffState = true;
                candidate.buffJsons.Clear();
                candidate.inventoryItems.Clear();
                candidate.toolbeltItems.Clear();
                candidate.overheadItemJson = string.Empty;
                candidate.overheadItemId = "none";
                if (!CharacterToolbarState.TryCreate(recipe.CopyDefaultToolbar(),
                        out candidate.toolbarState, out _) || !Current())
                    return false;

                candidate.positionX = x;
                candidate.positionY = y;
                candidate.positionZ = z;
                candidate.hasPosition = true;
                // Culture-invariant: host and entrant derive identical bytes
                // even when their process cultures differ.
                candidate.gameVersion = recipe.GameVersion.ToString(
                    CultureInfo.InvariantCulture);

                if (!PersonalCharacterParameters.CaptureRawSnapshot(keys, values,
                        QuestSideEffectSync.IsPersonalGrantReceipt,
                        candidate.characterParameters, Current, out _) ||
                    !Current())
                    return false;

                candidate.mixedStatResiduals = PersonalMixedStatResiduals.CreateZero();
                candidate.sourceFormatVersion = FormatVersion;
                if (!candidate.ValidateSemanticState(out error, Current) || !Current())
                    return false;
                profile = candidate;
                error = string.Empty;
                return true;
            }

            /// <summary>
            /// Canonical freeze for an entrant fresh profile. It applies the
            /// same empty-buff and complete-state predicates as the native H1
            /// freeze but needs no native save evidence: the bytes are admitted
            /// by host-side re-derivation instead.
            /// </summary>
            internal bool TryFreezeNativeBootstrapEntrantProfileBody(ulong steamId,
                Func<bool> current, out byte[] body,
                out CampaignCharacterRecordFailure failure)
            {
                body = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (!CheckpointAuthorityCurrent(current))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (steamId == 0UL || characterSteamId != steamId ||
                    characterLineage != null || identificationColor != null)
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(sourceFormatVersion) ||
                    !HasCompleteCheckpointCharacterState() ||
                    buffJsons.Count != 0 || inventoryItems.Count != 0 ||
                    toolbeltItems.Count != 0 || personalGrantReceipts.Count != 0 ||
                    !string.IsNullOrEmpty(overheadItemJson) ||
                    BitConverter.ToInt32(BitConverter.GetBytes(
                        buffsCapturedAtGameTime), 0) != 0)
                {
                    failure = CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                return TrySerializeCanonicalCheckpointCharacterBody(steamId, current,
                    out body, out failure);
            }

            private static bool TryRecipeParameter(NativeFreshPersonalRecipe recipe,
                string key, float missingDefault, out float value)
            {
                value = missingDefault;
                return recipe != null && recipe.TryGetParameter(key, missingDefault,
                        out value, out _) &&
                    !float.IsNaN(value) && !float.IsInfinity(value) &&
                    Math.Abs((double)value) <= PersonalCharacterParameters.MaxScalarMagnitude;
            }

            private static bool TryRecipeInteger(NativeFreshPersonalRecipe recipe,
                string key, int missingDefault, out int value)
            {
                value = missingDefault;
                if (recipe == null ||
                    !recipe.TryGetParameter(key, missingDefault, out float raw,
                        out bool present) ||
                    float.IsNaN(raw) || float.IsInfinity(raw) ||
                    raw < int.MinValue || raw > int.MaxValue)
                    return false;
                value = present ? (int)raw : missingDefault;
                return true;
            }
        }
    }
}
