using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed partial class PerkBonusProjection
    {
        /// <summary>
        /// Applies one native GameSave.UnlockPerk transition as a prepared
        /// membership/resource replacement. The caller supplies current actor
        /// authority separately; this projection is never authority by itself.
        /// </summary>
        internal static bool TryApplyRuntimePerkUnlock(
            GameSave save,
            GameRes target,
            string perkId,
            LivePersonalMutationAuthority authority,
            MixedCharacterLiveCustody custody,
            Func<bool> canMutate,
            Func<bool> passiveAuthority,
            out bool changed,
            out string error)
        {
            changed = false;
            error = "runtime perk unlock could not be prepared";
            if (save == null || target == null || string.IsNullOrEmpty(perkId) ||
                authority == null || custody == null ||
                canMutate == null || passiveAuthority == null ||
                TypesField == null || ValuesField == null)
                return false;

            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody currentCustody,
                    out error) || !ReferenceEquals(custody, currentCustody) ||
                !ReferenceEquals(save, custody.Save) ||
                !ReferenceEquals(target, custody.Parameters))
            {
                error = "runtime perk unlock lacks exact live owner mixed-stat custody";
                return false;
            }

            if (!TryCaptureCompleteMembership(save,
                    out CampaignPerkMembershipCapture perks, out error))
                return false;
            if (perks.Contains(perkId))
            {
                error = string.Empty;
                return true;
            }

            string[] priorMembership = perks.CopyMembership();
            var candidateMembership = new List<string>(priorMembership.Length + 1);
            candidateMembership.AddRange(priorMembership);
            candidateMembership.Add(perkId);
            if (!CampaignPerkDelta.TryCreate(priorMembership, candidateMembership,
                    out CampaignPerkDelta delta, out error) ||
                delta.ChangedPerkCount != 1 ||
                !string.Equals(delta.GetChangedPerkId(0), perkId,
                    StringComparison.Ordinal))
            {
                error = "perk transition is not a single audited unlock";
                return false;
            }

            GameBalance balance = GameBalance.me;
            if (balance == null || !ReferenceEquals(ReadBalanceInstance(), balance) ||
                !TryCaptureCatalog(balance, out List<PerkDefinition> sourceCatalog,
                    out PerkDefinition[] catalog, out string[] catalogIds))
            {
                error = "the native perk catalog is unavailable or ambiguous";
                return false;
            }
            PerkDefinition definition = balance.GetData<PerkDefinition>(perkId);
            if (definition == null ||
                !string.Equals(definition.id, perkId, StringComparison.Ordinal) ||
                !IsUniqueCatalogDefinition(catalog, catalogIds, perkId, definition))
            {
                error = "the new perk definition is missing or ambiguous";
                return false;
            }
            if (!ResourceCapture.TryCapture(definition.output_res, true,
                    out ResourceCapture output) ||
                !CampaignPerkDelta.TryValidateDefinition(perkId, output.Types,
                    output.Values, output.Health, output.Progress,
                    output.Money, output.Durability, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the new perk definition does not match its audited signature";
                return false;
            }

            if (!PersonalBuffState.TryCaptureContributions(save.buffs,
                    out PersonalBuffState.PersonalBuffContributionCapture buffs,
                    out error))
                return false;
            if (!ResourceCapture.TryCapture(target, false,
                    out ResourceCapture targetCapture) ||
                !ValidateTargetKeys(targetCapture.Types))
            {
                error = "current character resource vectors are invalid or ambiguous";
                return false;
            }

            for (int index = 0; index < catalog.Length; index++)
                if (ReferenceEquals(target, catalog[index].output_res))
                {
                    error = "the local parameter root aliases a native perk output";
                    return false;
                }

            var replacementTypes = new List<string>(targetCapture.Types);
            var replacementValues = new List<float>(targetCapture.Values);
            int nextDamage = perks.Damage + delta.DamageDelta;
            int nextArmor = perks.Armor + delta.ArmorDelta;
            for (int index = 0; index < output.Types.Length; index++)
            {
                string key = output.Types[index];
                float amount = output.Values[index];
                float next = 0f;
                if (string.Equals(key, "add_damage", StringComparison.Ordinal) ||
                    string.Equals(key, "add_armor", StringComparison.Ordinal))
                {
                    bool damage = string.Equals(key, "add_damage",
                        StringComparison.Ordinal);
                    if (!targetCapture.TryGetValue(key, out float current))
                    {
                        error = "mixed perk resource is ambiguous in the local parameters";
                        return false;
                    }
                    float oldCampaign = damage ? perks.Damage : perks.Armor;
                    float newCampaign = damage ? nextDamage : nextArmor;
                    float overlay = buffs.GetContribution(key);
                    int residualIndex = damage ? 1 : 0;
                    float residual = custody.OwnerResiduals.GetValue(residualIndex);
                    if (!MixedCharacterStatComposition.TryCompose(
                            oldCampaign, residual, overlay, out float expectedCurrent) ||
                        !MixedCharacterStatComposition.SameFloatBits(current,
                            expectedCurrent) ||
                        !MixedCharacterStatComposition.TryCompose(
                            newCampaign, residual, overlay, out next))
                    {
                        error = "mixed perk resource does not match the audited campaign and buff composition";
                        return false;
                    }
                }
                else
                {
                    if (!targetCapture.TryGetValue(key, out float current))
                    {
                        error = "perk membership resource is ambiguous in the local parameters";
                        return false;
                    }
                    double exact = (double)current + amount;
                    next = (float)exact;
                    if (double.IsNaN(exact) || double.IsInfinity(exact) ||
                        Math.Abs(exact) > 1000000000d || !IsFinite(next) ||
                        (double)next != exact || (double)next - amount != current)
                    {
                        error = "perk membership resource cannot be added exactly";
                        return false;
                    }
                }

                int currentIndex = Array.IndexOf(targetCapture.Types, key);
                StageAtom(replacementTypes, replacementValues,
                    currentIndex, key, next);
            }
            if (replacementTypes.Count > MaxAtoms ||
                replacementTypes.Count != replacementValues.Count)
            {
                error = "perk unlock resource replacement exceeds its supported bound";
                return false;
            }

            if (!CampaignPerkDelta.TryValidateDefinition(perkId,
                    output.Types, output.Values, output.Health, output.Progress,
                    output.Money, output.Durability, out error))
                return false;
            var addedDefinition = new DefinitionCapture(perkId, definition, output);
            if (!perks.TryPrepareSingleAddedMembership(
                    candidateMembership, perkId, addedDefinition,
                    nextDamage, nextArmor,
                    out CampaignPerkMembershipCapture preparedPerks))
            {
                error = "runtime perk replacement definitions changed before publication";
                return false;
            }

            // The active actor proof follows all native balance and definition
            // reads. The final block compares captured content without callbacks.
            if (!canMutate())
            {
                error = "perk unlock actor authority changed during preparation";
                return false;
            }
            if (!passiveAuthority() ||
                !ReferenceEquals(save.unlocked_perks, perks.SourceMembership) ||
                !perks.IsStillCurrent(false) || !buffs.IsStillCurrent(false) ||
                !ReferenceEquals(custody, currentCustody) ||
                !custody.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !custody.Campaign.MatchesPerkMembership(perks) ||
                !preparedPerks.IsPreparedReplacementStillCurrent(perks) ||
                !ReferenceEquals(ReadBalanceInstance(), balance) ||
                !ReferenceEquals(balance.perks_data, sourceCatalog) ||
                sourceCatalog.Count != catalog.Length ||
                !IsCatalogStillCurrent(sourceCatalog, catalog, catalogIds) ||
                !string.Equals(definition.id, perkId, StringComparison.Ordinal) ||
                !ReferenceEquals(definition.output_res, output.Target) ||
                !output.IsStillCurrent() || !targetCapture.IsStillCurrent())
            {
                error = "perk unlock roots, definitions or parameters changed before publication";
                return false;
            }

            try
            {
                TypesField(target).Clear();
                TypesField(target).AddRange(replacementTypes);
                ValuesField(target).Clear();
                ValuesField(target).AddRange(replacementValues);
                save.unlocked_perks = candidateMembership;
                if (!preparedPerks.IsStillCurrent(false) ||
                    !CampaignMixedStatValues.TryCreate(
                        preparedPerks, custody.BodyCapacity,
                        out CampaignMixedStatValues updatedCampaign, out error) ||
                    !passiveAuthority() || !authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.unlocked_perks, candidateMembership) ||
                    !ReferenceEquals(TypesField(target),
                        targetCapture.SourceTypes) ||
                    !ReferenceEquals(ValuesField(target),
                        targetCapture.SourceValues) ||
                    !MixedCharacterLiveCustody.TryPublishCampaignReplacement(
                        custody, updatedCampaign, passiveAuthority,
                        out MixedCharacterLiveCustody publishedCustody))
                {
                    RestoreTargetAndMembership(target, save, custody, perks,
                        targetCapture, candidateMembership);
                    error = string.IsNullOrEmpty(error)
                        ? "prepared perk unlock could not publish its canonical campaign projection"
                        : error;
                    return false;
                }
                changed = true;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                RestoreTargetAndMembership(target, save, custody, perks,
                    targetCapture, candidateMembership);
                error = "prepared perk unlock state could not be published";
                return false;
            }
        }

        private static void RestoreTargetAndMembership(
            GameRes target,
            GameSave save,
            MixedCharacterLiveCustody custody,
            CampaignPerkMembershipCapture perks,
            ResourceCapture capture,
            List<string> candidateMembership)
        {
            try
            {
                if (target != null && capture != null && custody != null &&
                    MixedCharacterStatComposition.IsItemParameterRootCurrent(
                        custody.Item, target) && TypesField != null &&
                    ValuesField != null &&
                    ReferenceEquals(TypesField(target), capture.SourceTypes) &&
                    ReferenceEquals(ValuesField(target), capture.SourceValues))
                {
                    TypesField(target).Clear();
                    TypesField(target).AddRange(capture.Types);
                    ValuesField(target).Clear();
                    ValuesField(target).AddRange(capture.Values);
                }
                if (save != null && perks != null && candidateMembership != null &&
                    ReferenceEquals(save.unlocked_perks, candidateMembership))
                    save.unlocked_perks = perks.SourceMembership;
            }
            catch (Exception)
            {
                // The native roots may have been replaced by a reentrant callback.
                // Do not adopt or write through any replacement root.
            }
        }

        private static bool IsCatalogStillCurrent(
            List<PerkDefinition> source,
            PerkDefinition[] expected,
            string[] expectedIds)
        {
            if (source == null || expected == null || expectedIds == null ||
                source.Count != expected.Length || expected.Length != expectedIds.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!ReferenceEquals(source[index], expected[index]) ||
                    !string.Equals(expected[index]?.id, expectedIds[index],
                        StringComparison.Ordinal))
                    return false;
            return true;
        }

    }
}
