using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum CampaignBodyCapacitySourceKind
    {
        PublishedHead,
        NativeSaveImport,
        TypedCheckpoint
    }

    /// <summary>
    /// Exact provenance for one campaign body-capacity value. A native import is
    /// kept distinct from a published head until the genesis coordinator binds
    /// it to its first committed revision.
    /// </summary>
    internal sealed class CampaignBodyCapacitySource
    {
        private static readonly Regex LowerHex64 =
            new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        private CampaignBodyCapacitySource(
            CampaignBodyCapacitySourceKind kind,
            CampaignHeadReference head,
            string nativeSaveHash,
            int worldSeed,
            TypedCheckpointCustody typedCheckpoint = null,
            object activeWorldCustody = null)
        {
            Kind = kind;
            Head = head;
            NativeSaveHash = nativeSaveHash ?? string.Empty;
            WorldSeed = worldSeed;
            TypedCheckpoint = typedCheckpoint;
            ActiveWorldCustody = activeWorldCustody;
        }

        internal CampaignBodyCapacitySourceKind Kind { get; }
        internal CampaignHeadReference Head { get; }
        internal string NativeSaveHash { get; }
        internal int WorldSeed { get; }
        private TypedCheckpointCustody TypedCheckpoint { get; }
        private object ActiveWorldCustody { get; }

        internal static bool TryCreatePublishedHead(
            CampaignHeadReference head,
            out CampaignBodyCapacitySource source)
        {
            source = null;
            if (head == null || head.CampaignId == Guid.Empty || head.Revision == 0UL ||
                string.IsNullOrEmpty(head.DigestText) || head.GetDigest()?.Length !=
                    CampaignHeadReference.DigestBytes)
                return false;
            source = new CampaignBodyCapacitySource(
                CampaignBodyCapacitySourceKind.PublishedHead, head, string.Empty, -1);
            return true;
        }

        internal static bool TryCreateNativeSaveImport(
            string nativeSaveHash,
            int worldSeed,
            out CampaignBodyCapacitySource source)
        {
            source = null;
            if (!LowerHex64.IsMatch(nativeSaveHash ?? string.Empty))
                return false;
            source = new CampaignBodyCapacitySource(
                CampaignBodyCapacitySourceKind.NativeSaveImport, null,
                nativeSaveHash, worldSeed);
            return true;
        }

        internal static bool TryCreateTypedCheckpoint(
            TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody,
            out CampaignBodyCapacitySource source)
        {
            source = null;
            if (typedCheckpoint == null || activeWorldCustody == null ||
                !typedCheckpoint.IsCurrent() ||
                !typedCheckpoint.IsPostDecodeSourceExact(typedCheckpoint.DecodedSave) ||
                !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, typedCheckpoint.DecodedSave, typedCheckpoint))
                return false;
            source = new CampaignBodyCapacitySource(
                CampaignBodyCapacitySourceKind.TypedCheckpoint, null,
                string.Empty, typedCheckpoint.NativeWorldSeed,
                typedCheckpoint, activeWorldCustody);
            return true;
        }

        internal bool IsExactSameSource(CampaignBodyCapacitySource other)
        {
            if (other == null || Kind != other.Kind) return false;
            if (Kind == CampaignBodyCapacitySourceKind.PublishedHead)
                return Head != null && Head.Equals(other.Head);
            if (Kind == CampaignBodyCapacitySourceKind.TypedCheckpoint)
                return ReferenceEquals(TypedCheckpoint, other.TypedCheckpoint) &&
                    ReferenceEquals(ActiveWorldCustody, other.ActiveWorldCustody);
            return WorldSeed == other.WorldSeed &&
                string.Equals(NativeSaveHash, other.NativeSaveHash,
                    StringComparison.Ordinal);
        }

        internal bool IsCurrentForTypedCheckpoint(GameSave exactSave)
        {
            return Kind == CampaignBodyCapacitySourceKind.TypedCheckpoint &&
                TypedCheckpoint != null && ActiveWorldCustody != null &&
                ReferenceEquals(TypedCheckpoint.DecodedSave, exactSave) &&
                TypedCheckpoint.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    ActiveWorldCustody, exactSave, TypedCheckpoint);
        }

        internal bool IsBoundToTypedCheckpoint(
            TypedCheckpointCustody expectedCheckpoint,
            object expectedActiveWorldCustody) =>
            Kind == CampaignBodyCapacitySourceKind.TypedCheckpoint &&
            expectedCheckpoint != null && expectedActiveWorldCustody != null &&
            ReferenceEquals(TypedCheckpoint, expectedCheckpoint) &&
            ReferenceEquals(ActiveWorldCustody, expectedActiveWorldCustody);
    }

    /// <summary>
    /// Immutable campaign-owned body capacity. This value carries provenance,
    /// not mutation authority; every install still requires the caller's exact
    /// Steam-ID actor, session, target roots, and passive terminal pin.
    /// </summary>
    internal sealed class CampaignBodyCapacityComponent
    {
        internal const float MaximumValue = 1000000000f;

        internal CampaignBodyCapacityComponent(
            float value,
            CampaignBodyCapacitySource source)
        {
            if (!IsValidValue(value) || source == null)
                throw new ArgumentException("campaign body-capacity component is invalid");
            Value = value;
            Source = source;
        }

        internal float Value { get; }
        internal CampaignBodyCapacitySource Source { get; }

        internal static bool IsValidValue(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= 0f && value <= MaximumValue &&
                (value == 0f || Math.Abs(value) >= 1.17549435E-38f);
    }

    /// <summary>
    /// Campaign components for the complete eight-key mixed player lane. The
    /// only non-perk value is body_max, supplied by the prepared native
    /// extraction or a same-manifest checkpoint admission.
    /// </summary>
    internal sealed class CampaignMixedStatValues
    {
        private readonly float[] values;
        private readonly PerkBonusProjection.CampaignPerkMembershipCapture perks;

        private CampaignMixedStatValues(
            float[] values,
            PerkBonusProjection.CampaignPerkMembershipCapture perks,
            CampaignBodyCapacityComponent bodyCapacity)
        {
            this.values = (float[])values.Clone();
            this.perks = perks;
            BodyCapacity = bodyCapacity;
        }

        internal CampaignBodyCapacityComponent BodyCapacity { get; }
        internal CampaignBodyCapacitySourceKind SourceKind =>
            BodyCapacity?.Source?.Kind ??
            throw new InvalidOperationException("campaign body-capacity source is unavailable");

        internal float GetValue(int index)
        {
            if (index < 0 || index >= values.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return values[index];
        }

        internal bool IsStillCurrent(bool checkNativeLookups)
            => perks != null && perks.IsStillCurrent(checkNativeLookups) &&
               BodyCapacity != null &&
               CampaignBodyCapacityComponent.IsValidValue(BodyCapacity.Value);

        internal static bool TryCreate(
            PerkBonusProjection.CampaignPerkMembershipCapture perks,
            CampaignBodyCapacityComponent bodyCapacity,
            out CampaignMixedStatValues campaign,
            out string error)
        {
            campaign = null;
            if (perks == null || bodyCapacity == null ||
                !CampaignBodyCapacityComponent.IsValidValue(bodyCapacity.Value) ||
                !perks.IsStillCurrent(false))
            {
                error = "campaign mixed-stat inputs are incomplete or stale";
                return false;
            }

            var values = new float[PersonalMixedStatResiduals.Count];
            values[0] = perks.Armor;
            values[1] = perks.Damage;
            values[3] = bodyCapacity.Value;
            campaign = new CampaignMixedStatValues(values, perks, bodyCapacity);
            error = string.Empty;
            return true;
        }

        internal float[] CopyValues() => (float[])values.Clone();

        internal bool MatchesPerkMembership(
            PerkBonusProjection.CampaignPerkMembershipCapture candidate)
        {
            if (candidate == null || perks == null ||
                !ReferenceEquals(perks.SourceMembership, candidate.SourceMembership) ||
                !candidate.IsStillCurrent(false) ||
                !MixedCharacterStatComposition.SameFloatBits(
                    values[0], candidate.Armor) ||
                !MixedCharacterStatComposition.SameFloatBits(
                    values[1], candidate.Damage))
                return false;
            string[] expected = perks.CopyMembership();
            string[] current = candidate.CopyMembership();
            if (expected.Length != current.Length) return false;
            for (int index = 0; index < expected.Length; index++)
                if (!string.Equals(expected[index], current[index],
                        StringComparison.Ordinal))
                    return false;
            return true;
        }
    }

    /// <summary>
    /// Prepared extraction of the campaign-owned body_max from an exact native
    /// save. It freezes the save/item/parameter roots, all active perk
    /// definitions, the complete buff set and the owner-specific host residual.
    /// The returned component is data only; its creator's current predicate and
    /// the caller's actor/session authority are still required at publication.
    /// </summary>
    internal sealed class PreparedNativeMixedStatsCapture
    {
        private static readonly FieldInfo GameSaveInventoryField =
            typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private readonly GameSave save;
        private readonly Item savedPlayer;
        private readonly GameRes parameters;
        private readonly MixedCharacterStatComposition.MixedResourceValueCapture
            resourceCapture;
        private readonly List<PlayerBuff> sourceBuffs;
        private readonly PlayerBuff[] buffs;
        private readonly PerkBonusProjection.CampaignPerkMembershipCapture perks;
        private readonly PersonalBuffState.PersonalBuffContributionCapture buffCapture;
        private readonly PersonalMixedStatResiduals hostResiduals;
        private readonly CampaignBodyCapacitySource source;
        private readonly CampaignBodyCapacityComponent bodyCapacity;
        private readonly CampaignMixedStatValues campaignMixedStats;

        private PreparedNativeMixedStatsCapture(
            GameSave save,
            Item savedPlayer,
            GameRes parameters,
            MixedCharacterStatComposition.MixedResourceValueCapture resourceCapture,
            List<PlayerBuff> sourceBuffs,
            PlayerBuff[] buffs,
            PerkBonusProjection.CampaignPerkMembershipCapture perks,
            PersonalBuffState.PersonalBuffContributionCapture buffCapture,
            PersonalMixedStatResiduals hostResiduals,
            CampaignBodyCapacitySource source,
            CampaignBodyCapacityComponent bodyCapacity,
            CampaignMixedStatValues campaignMixedStats)
        {
            this.save = save;
            this.savedPlayer = savedPlayer;
            this.parameters = parameters;
            this.resourceCapture = resourceCapture;
            this.sourceBuffs = sourceBuffs;
            this.buffs = buffs;
            this.perks = perks;
            this.buffCapture = buffCapture;
            this.hostResiduals = hostResiduals;
            this.source = source;
            this.bodyCapacity = bodyCapacity;
            this.campaignMixedStats = campaignMixedStats;
        }

        internal CampaignBodyCapacityComponent BodyCapacity =>
            IsStillCurrent(false) ? bodyCapacity : null;

        internal bool TryGetCampaignProjection(
            out CampaignMixedStatValues campaign,
            out string error)
        {
            campaign = null;
            if (!IsStillCurrent(false) || campaignMixedStats == null ||
                !campaignMixedStats.IsStillCurrent(false))
            {
                error = "prepared native campaign mixed-stat projection is stale";
                return false;
            }
            campaign = campaignMixedStats;
            error = string.Empty;
            return true;
        }

        internal bool IsExactNativeImportFor(
            GameSave expectedSave,
            Item expectedPlayer,
            CampaignBodyCapacitySource expectedSource)
            => source != null && source.IsExactSameSource(expectedSource) &&
               ReferenceEquals(save, expectedSave) &&
               ReferenceEquals(savedPlayer, expectedPlayer) &&
               source.Kind == CampaignBodyCapacitySourceKind.NativeSaveImport;

        internal bool IsExactTypedCheckpointFor(GameSave expectedSave,
            Item expectedPlayer, TypedCheckpointCustody expectedCheckpoint,
            object expectedActiveWorldCustody)
            => source != null && source.Kind == CampaignBodyCapacitySourceKind.TypedCheckpoint &&
               ReferenceEquals(save, expectedSave) &&
               ReferenceEquals(savedPlayer, expectedPlayer) &&
               source.IsBoundToTypedCheckpoint(expectedCheckpoint,
                   expectedActiveWorldCustody) &&
               source.IsCurrentForTypedCheckpoint(expectedSave);

        internal bool IsStillCurrent(bool checkNativeLookups)
        {
            try
            {
                if (save == null || savedPlayer == null || parameters == null ||
                    resourceCapture == null || source == null || hostResiduals == null ||
                    campaignMixedStats == null ||
                    (source.Kind == CampaignBodyCapacitySourceKind.NativeSaveImport &&
                     !hostResiduals.IsZero) ||
                    GameSaveInventoryField?.FieldType != typeof(Item) ||
                    ItemParamsField?.FieldType != typeof(GameRes) ||
                    !ReferenceEquals(GameSaveInventoryField.GetValue(save), savedPlayer) ||
                    !ReferenceEquals(ItemParamsField.GetValue(savedPlayer), parameters) ||
                    !ReferenceEquals(save.buffs, sourceBuffs) ||
                    sourceBuffs == null || sourceBuffs.Count != buffs.Length)
                    return false;
                for (int index = 0; index < buffs.Length; index++)
                    if (!ReferenceEquals(sourceBuffs[index], buffs[index]))
                        return false;
                return resourceCapture.IsStillCurrent(parameters) &&
                    perks.IsStillCurrent(checkNativeLookups) &&
                    buffCapture.IsStillCurrent(checkNativeLookups) &&
                    campaignMixedStats.IsStillCurrent(checkNativeLookups) &&
                    (source.Kind != CampaignBodyCapacitySourceKind.TypedCheckpoint ||
                     source.IsCurrentForTypedCheckpoint(save));
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryPrepareNativeImport(
            GameSave save,
            Item savedPlayer,
            CampaignBodyCapacitySource source,
            PersonalMixedStatResiduals validatedHostResiduals,
            Func<bool> canPublish,
            out PreparedNativeMixedStatsCapture capture,
            out string error)
        {
            capture = null;
            error = "native mixed-state import could not be prepared";
            if (save == null || savedPlayer == null || source == null ||
                source.Kind != CampaignBodyCapacitySourceKind.NativeSaveImport ||
                validatedHostResiduals == null || !validatedHostResiduals.IsZero ||
                canPublish == null ||
                !canPublish())
                return false;

            return TryPrepareCore(save, savedPlayer, source, validatedHostResiduals,
                canPublish, requireZeroHostResidual: true, out capture, out error);
        }

        internal static bool TryPrepareTypedCheckpoint(
            GameSave save, Item savedPlayer, TypedCheckpointCustody typedCheckpoint,
            object activeWorldCustody,
            out PreparedNativeMixedStatsCapture capture, out string error)
        {
            capture = null;
            error = "typed checkpoint mixed-state import could not be prepared";
            if (save == null || savedPlayer == null || typedCheckpoint == null ||
                activeWorldCustody == null ||
                !ReferenceEquals(typedCheckpoint.DecodedSave, save) ||
                !typedCheckpoint.IsCurrent() ||
                !typedCheckpoint.IsPostDecodeSourceExact(save) ||
                !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, save, typedCheckpoint))
                return false;

            ulong savedHost = typedCheckpoint.SavedHostActorSteamId;
            TypedCheckpointCharacter savedHostCharacter = null;
            CampaignBodyCapacitySource typedSource = null;
            if (savedHost == 0UL ||
                !typedCheckpoint.TryGetCharacter(savedHost,
                    out savedHostCharacter) ||
                savedHostCharacter == null || !savedHostCharacter.HasExactFormat18Body ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(savedHostCharacter.Frame.EncodingVersion) ||
                savedHostCharacter.Descriptor.SteamId != savedHost ||
                savedHostCharacter.Position == null || !savedHostCharacter.Position.IsHost ||
                savedHostCharacter.MixedResiduals == null ||
                !CampaignBodyCapacitySource.TryCreateTypedCheckpoint(
                    typedCheckpoint, activeWorldCustody,
                    out typedSource))
            {
                error = "typed checkpoint does not contain the exact saved-host R8 source";
                return false;
            }

            bool CurrentTypedSource() =>
                typedCheckpoint.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, save, typedCheckpoint);
            if (!CurrentTypedSource()) return false;
            if (!TryPrepareCore(save, savedPlayer, typedSource,
                    savedHostCharacter.MixedResiduals, CurrentTypedSource,
                    requireZeroHostResidual: false, out capture, out error))
                return false;
            if (!typedCheckpoint.IsCurrent() || !CurrentTypedSource())
            {
                capture = null;
                error = "typed checkpoint head or native roots changed during mixed-state extraction";
                return false;
            }
            return true;
        }

        private static bool TryPrepareCore(
            GameSave save, Item savedPlayer, CampaignBodyCapacitySource source,
            PersonalMixedStatResiduals validatedHostResiduals,
            Func<bool> canPublish, bool requireZeroHostResidual,
            out PreparedNativeMixedStatsCapture capture, out string error)
        {
            capture = null;
            error = "native mixed-state import could not be prepared";
            if (save == null || savedPlayer == null || source == null ||
                validatedHostResiduals == null || canPublish == null ||
                (requireZeroHostResidual && !validatedHostResiduals.IsZero) ||
                (!requireZeroHostResidual &&
                 source.Kind != CampaignBodyCapacitySourceKind.TypedCheckpoint) ||
                !canPublish()) return false;

            try
            {
                GameRes parameters = savedPlayer.GetParams();
                List<PlayerBuff> sourceBuffs = save.buffs;
                if (parameters == null || sourceBuffs == null ||
                    !PerkBonusProjection.TryCaptureCompleteMembership(
                        save, out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                        out error) ||
                    !PersonalBuffState.TryCaptureContributions(
                        sourceBuffs,
                        out PersonalBuffState.PersonalBuffContributionCapture buffCapture,
                        out error))
                    return false;

                if (!MixedCharacterStatComposition.TryCaptureResourceValues(
                        parameters,
                        out MixedCharacterStatComposition.MixedResourceValueCapture
                            resourceCapture,
                        out error))
                    return false;

                var buffArray = sourceBuffs.ToArray();
                if (!canPublish() ||
                    !perks.IsStillCurrent(false) ||
                    !buffCapture.IsStillCurrent(false))
                {
                    error = "native mixed-state inputs changed during capture";
                    return false;
                }

                var campaignValues = new float[PersonalMixedStatResiduals.Count];
                campaignValues[0] = perks.Armor;
                campaignValues[1] = perks.Damage;
                for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
                {
                    string key = PersonalMixedStatResiduals.GetKey(index);
                    if (!resourceCapture.TryGetValue(key, out float rawValue))
                    {
                        error = "native mixed-stat resource '" + key +
                            "' has duplicate entries";
                        return false;
                    }
                    float overlay = buffCapture.GetContribution(key);
                    float hostResidual = validatedHostResiduals.GetValue(index);
                    float campaignValue = campaignValues[index];
                    if (index == 3)
                    {
                        if (!MixedCharacterStatComposition.TryExtractCampaignValue(
                                rawValue, hostResidual, overlay, out campaignValue))
                        {
                            error = "native body capacity cannot be decomposed exactly from the saved-host residual and audited buff overlay";
                            return false;
                        }
                        campaignValues[index] = campaignValue;
                    }
                    if (!CampaignBodyCapacityComponent.IsValidValue(campaignValue) ||
                        !MixedCharacterStatComposition.TryCompose(
                            campaignValue, hostResidual, overlay, out float reconstructed) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            rawValue, reconstructed))
                    {
                        error = "native mixed-stat atom '" + key +
                            "' does not match the exact saved-host campaign, owner residual, and audited buff composition";
                        return false;
                    }
                }

                CampaignBodyCapacitySource exactSource = source;
                if (source.Kind == CampaignBodyCapacitySourceKind.NativeSaveImport &&
                    !CampaignBodyCapacitySource.TryCreateNativeSaveImport(
                        source.NativeSaveHash, source.WorldSeed, out exactSource))
                {
                    error = "native campaign import source is invalid";
                    return false;
                }
                var bodyComponent = new CampaignBodyCapacityComponent(
                    campaignValues[3], exactSource);
                if (!CampaignMixedStatValues.TryCreate(perks, bodyComponent,
                        out CampaignMixedStatValues campaignStats, out error))
                    return false;
                var candidate = new PreparedNativeMixedStatsCapture(
                    save, savedPlayer, parameters, resourceCapture,
                    sourceBuffs, buffArray,
                    perks, buffCapture, validatedHostResiduals, source,
                    bodyComponent, campaignStats);
                // This final active check follows all balance/list reads. The
                // returned object then exposes a callback-free passive pin for
                // the caller's terminal publication block.
                if (!canPublish())
                {
                    error = "native mixed-state owner or session authority changed during capture";
                    return false;
                }
                if (!candidate.IsStillCurrent(false))
                {
                    error = "native mixed-state roots changed before extraction completed";
                    return false;
                }
                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native mixed-state import could not be prepared";
                return false;
            }
        }
    }
}
