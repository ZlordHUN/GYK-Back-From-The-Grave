using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The owner-specific part of the eight mixed player GameRes atoms. The
    /// record is fixed-order; key names are supplied by the protocol rather
    /// than trusted from profile bytes.
    /// </summary>
    internal sealed class PersonalMixedStatResiduals
    {
        private const float MaxMagnitude = 1000000000f;
        private static readonly string[] OrderedKeys =
        {
            "add_armor",
            "add_damage",
            "axe_energy_k_add",
            "body_max",
            "food_multiplier",
            "increase_gp_gain",
            "increase_sin_shard_drop",
            "pickaxe_energy_k_add"
        };

        private readonly float[] values;

        private PersonalMixedStatResiduals(float[] values)
        {
            this.values = (float[])values.Clone();
        }

        internal static int Count => OrderedKeys.Length;

        internal static string GetKey(int index)
        {
            if (index < 0 || index >= OrderedKeys.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return OrderedKeys[index];
        }

        internal float GetValue(int index)
        {
            if (index < 0 || index >= values.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return values[index];
        }

        internal bool IsZero
        {
            get
            {
                for (int index = 0; index < values.Length; index++)
                    if (values[index] != 0f)
                        return false;
                return true;
            }
        }

        internal static bool TryCreate(
            IList<float> source,
            out PersonalMixedStatResiduals residuals,
            out string error)
        {
            residuals = null;
            if (source == null || source.Count != OrderedKeys.Length)
            {
                error = "mixed-stat residual record does not contain eight ordered values";
                return false;
            }

            var frozen = new float[OrderedKeys.Length];
            for (int index = 0; index < frozen.Length; index++)
            {
                float value = source[index];
                if (!IsFinite(value) || Math.Abs((double)value) > MaxMagnitude ||
                    IsSubnormal(value) ||
                    (value == 0f && !MixedCharacterStatComposition.SameFloatBits(value, 0f)))
                {
                    error = "mixed-stat residual for '" + OrderedKeys[index] +
                            "' is outside its exact finite range";
                    return false;
                }
                // This lane is explicit owner state in a format-18 profile.
                // Capture may retain it only when a caller supplies the exact
                // current campaign and owner projection and raw values match
                // (campaign + owner + buff) bit-for-bit. Format-17 migration
                // and native-import host extraction still create zero only.
                frozen[index] = value;
            }

            residuals = new PersonalMixedStatResiduals(frozen);
            error = string.Empty;
            return true;
        }

        internal static PersonalMixedStatResiduals CreateZero()
        {
            return new PersonalMixedStatResiduals(new float[OrderedKeys.Length]);
        }

        internal void WriteTo(BinaryWriter writer)
        {
            if (writer == null || values.Length != OrderedKeys.Length)
                throw new InvalidDataException("mixed-stat residual record is unavailable");
            for (int index = 0; index < values.Length; index++)
                writer.Write(values[index]);
        }

        internal static PersonalMixedStatResiduals ReadFrom(BinaryReader reader)
        {
            if (reader == null)
                throw new InvalidDataException("mixed-stat residual reader is unavailable");
            var decoded = new float[OrderedKeys.Length];
            for (int index = 0; index < decoded.Length; index++)
                decoded[index] = reader.ReadSingle();
            if (!TryCreate(decoded, out PersonalMixedStatResiduals admitted, out string error))
                throw new InvalidDataException(error);
            return admitted;
        }

        internal float[] CopyValues() => (float[])values.Clone();

        private static bool IsFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsSubnormal(float value)
        {
            float magnitude = Math.Abs(value);
            return magnitude != 0f && magnitude < 1.17549435E-38f;
        }
    }

    /// <summary>
    /// Deterministic arithmetic for campaign + owner residual + buff overlay.
    /// </summary>
    internal static class MixedCharacterStatComposition
    {
        private const float MaxMagnitude = 1000000000f;
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        internal static bool IsItemParameterRootCurrent(Item item, GameRes expected)
        {
            try
            {
                return item != null && expected != null &&
                    ItemParamsField?.FieldType == typeof(GameRes) &&
                    ReferenceEquals(ItemParamsField.GetValue(item), expected);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool TryCaptureOwnerResiduals(
            GameSave save,
            GameRes parameters,
            IList<PlayerBuff> activeBuffs,
            Func<bool> finalActiveAuthorityCheck,
            out PersonalMixedStatResiduals residuals,
            out string error)
        {
            residuals = null;
            if (save == null || parameters == null || activeBuffs == null ||
                finalActiveAuthorityCheck == null)
            {
                error = "mixed-stat capture inputs are unavailable";
                return false;
            }

            // Raw body_max cannot distinguish a campaign increase from an
            // already admitted owner residual. The legacy overload has no
            // exact source for either value, so it must not infer R=0.
            error = "mixed-stat capture requires the exact current campaign projection and owner residual";
            return false;
        }

        internal static bool TryCaptureOwnerResiduals(
            GameSave save,
            GameRes parameters,
            IList<PlayerBuff> activeBuffs,
            CampaignMixedStatValues campaignValues,
            PersonalMixedStatResiduals expectedOwnerResiduals,
            Func<bool> finalActiveAuthorityCheck,
            out PersonalMixedStatResiduals residuals,
            out string error)
        {
            residuals = null;
            error = "fresh detached native defaults could not be captured";
            if (save == null || parameters == null || activeBuffs == null ||
                campaignValues == null || expectedOwnerResiduals == null ||
                finalActiveAuthorityCheck == null ||
                !campaignValues.IsStillCurrent(false))
            {
                error = "prepared mixed-stat capture inputs are unavailable or stale";
                return false;
            }

            if (!PerkBonusProjection.TryCaptureCompleteMembership(save,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !PersonalBuffState.TryCaptureContributions(activeBuffs,
                    out PersonalBuffState.PersonalBuffContributionCapture buffs,
                    out error) ||
                !TryCaptureResourceValues(parameters,
                    out MixedResourceValueCapture resourceValues, out error))
                return false;

            var candidateValues = new float[PersonalMixedStatResiduals.Count];
            for (int index = 0; index < candidateValues.Length; index++)
            {
                float raw = resourceValues.Get(PersonalMixedStatResiduals.GetKey(index));
                float buff = buffs.GetContribution(PersonalMixedStatResiduals.GetKey(index));
                float campaign = campaignValues.GetValue(index);
                float owner = expectedOwnerResiduals.GetValue(index);
                if ((index == 0 && !SameFloatBits(campaign, perks.Armor)) ||
                    (index == 1 && !SameFloatBits(campaign, perks.Damage)) ||
                    (index != 0 && index != 1 && index != 3 && campaign != 0f) ||
                    (index == 3 &&
                     !CampaignBodyCapacityComponent.IsValidValue(campaign)))
                {
                    error = "prepared campaign mixed-stat values do not match exact perk/body provenance";
                    return false;
                }
                if (!TryCompose(campaign, owner, buff, out float expectedRaw) ||
                    !SameFloatBits(raw, expectedRaw))
                {
                    error = "mixed-stat atom '" +
                        PersonalMixedStatResiduals.GetKey(index) +
                        "' no longer matches its exact admitted campaign, owner and buff parts";
                    return false;
                }
                candidateValues[index] = owner;
            }

            if (!PersonalMixedStatResiduals.TryCreate(candidateValues,
                    out PersonalMixedStatResiduals admitted, out error))
                return false;

            // Definition lookups and the caller's active actor/session proof
            // have all run. The remaining publication pin is callback-free:
            // exact backing vectors, perk membership and buff definitions.
            if (!finalActiveAuthorityCheck())
            {
                error = "mixed-stat capture authority changed before publication";
                return false;
            }
            if (!resourceValues.IsStillCurrent(parameters) ||
                !perks.IsStillCurrent(false) || !buffs.IsStillCurrent(false) ||
                !campaignValues.IsStillCurrent(false))
            {
                error = "mixed-stat source changed during capture";
                return false;
            }

            residuals = admitted;
            error = string.Empty;
            return true;
        }

        internal static bool TryCaptureFreshDetachedZeroResiduals(
            GameSave save,
            GameRes parameters,
            IList<PlayerBuff> activeBuffs,
            Func<bool> finalActiveAuthorityCheck,
            out PersonalMixedStatResiduals residuals,
            out string error)
        {
            return TryCaptureFreshDetachedZeroResiduals(save, parameters,
                activeBuffs, finalActiveAuthorityCheck, out residuals,
                out _, out error);
        }

        internal static bool TryCaptureFreshDetachedZeroResiduals(
            GameSave save,
            GameRes parameters,
            IList<PlayerBuff> activeBuffs,
            Func<bool> finalActiveAuthorityCheck,
            out PersonalMixedStatResiduals residuals,
            out FreshDetachedZeroCapture sourceCapture,
            out string error)
        {
            residuals = null;
            sourceCapture = null;
            error = "fresh detached native defaults could not be captured";
            if (save == null || parameters == null || activeBuffs == null ||
                activeBuffs.Count != 0 || finalActiveAuthorityCheck == null ||
                !PerkBonusProjection.TryCaptureCompleteMembership(save,
                    finalActiveAuthorityCheck,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !TryCaptureResourceValues(parameters,
                    out MixedResourceValueCapture resources, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "fresh detached native defaults do not have an empty buff set";
                return false;
            }

            for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
            {
                float campaign = index == 0 ? perks.Armor :
                    index == 1 ? perks.Damage : 0f;
                if (!resources.TryGetValue(PersonalMixedStatResiduals.GetKey(index),
                        out float raw) || !SameFloatBits(raw, campaign))
                {
                    error = "fresh detached native defaults contain unexplained mixed atom '" +
                        PersonalMixedStatResiduals.GetKey(index) + "'";
                    return false;
                }
            }
            if (!finalActiveAuthorityCheck() ||
                !resources.IsStillCurrent(parameters) ||
                !perks.IsStillCurrent(false) || activeBuffs.Count != 0)
            {
                error = "fresh detached native defaults changed before residual capture";
                return false;
            }
            residuals = PersonalMixedStatResiduals.CreateZero();
            sourceCapture = new FreshDetachedZeroCapture(
                save, parameters, activeBuffs, perks, resources);
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Passive pin over the exact fresh empty-buff projection used to
        /// establish detached zero residuals. It lets the producer perform its
        /// final active authority callback first, then compare mutable native
        /// inputs without invoking getters or catalog lookups afterward.
        /// </summary>
        internal sealed class FreshDetachedZeroCapture
        {
            private readonly GameSave save;
            private readonly GameRes parameters;
            private readonly IList<PlayerBuff> buffs;
            private readonly PerkBonusProjection.CampaignPerkMembershipCapture perks;
            private readonly MixedResourceValueCapture resources;

            internal FreshDetachedZeroCapture(
                GameSave save,
                GameRes parameters,
                IList<PlayerBuff> buffs,
                PerkBonusProjection.CampaignPerkMembershipCapture perks,
                MixedResourceValueCapture resources)
            {
                this.save = save;
                this.parameters = parameters;
                this.buffs = buffs;
                this.perks = perks;
                this.resources = resources;
            }

            internal bool TryGetParameter(string key, out float value,
                out bool present)
            {
                if (resources == null)
                {
                    value = 0f;
                    present = false;
                    return false;
                }
                return resources.TryGetValue(key, out value, out present);
            }

            internal bool IsStillCurrent(GameSave candidateSave,
                GameRes candidateParameters, IList<PlayerBuff> candidateBuffs)
            {
                try
                {
                    return ReferenceEquals(candidateSave, save) &&
                        ReferenceEquals(candidateParameters, parameters) &&
                        ReferenceEquals(candidateBuffs, buffs) &&
                        buffs != null && buffs.Count == 0 &&
                        resources != null && resources.IsStillCurrent(parameters) &&
                        perks != null && perks.IsStillCurrent(false) &&
                        ReferenceEquals(candidateSave.unlocked_perks,
                            perks.SourceMembership);
                }
                catch (Exception)
                {
                    return false;
                }
            }

        }

        internal static bool TryCompose(
            float campaign,
            float residual,
            float buff,
            out float value)
        {
            value = 0f;
            if (!IsSupported(campaign) || !IsSupported(residual) ||
                !IsSupported(buff))
                return false;

            float campaignAndOwner = campaign + residual;
            float composed = campaignAndOwner + buff;
            if (!IsSupported(campaignAndOwner) || !IsSupported(composed))
                return false;

            value = composed;
            return true;
        }

        internal static bool TryDecompose(
            float raw,
            float campaign,
            float buff,
            out float residual)
        {
            residual = 0f;
            if (!IsSupported(raw) || !IsSupported(campaign) || !IsSupported(buff))
                return false;

            // Current audited producers have no personal residual. Check the
            // actual native float operation order first; this avoids mistaking
            // ordinary C# float rounding in campaign+buff for owner state.
            if (TryCompose(campaign, 0f, buff, out float zeroResidual) &&
                SameFloatBits(raw, zeroResidual))
                return true;

            double exactResidual = (double)raw - (double)campaign - (double)buff;
            if (double.IsNaN(exactResidual) || double.IsInfinity(exactResidual) ||
                Math.Abs(exactResidual) > MaxMagnitude)
                return false;
            float candidate = (float)exactResidual;
            if (!IsSupported(candidate) || (double)candidate != exactResidual ||
                !TryCompose(campaign, candidate, buff, out float reconstructed) ||
                !SameFloatBits(raw, reconstructed))
                return false;

            residual = candidate;
            return true;
        }

        /// <summary>
        /// Extracts a bounded, non-negative integer campaign body capacity from
        /// the native operation order <c>(campaign + residual) + buff</c>.
        /// The candidate is admitted only when that exact float sequence
        /// reconstructs the raw native value bit-for-bit.
        /// </summary>
        internal static bool TryExtractCampaignValue(
            float raw,
            float residual,
            float buff,
            out float campaign)
        {
            campaign = 0f;
            if (!IsSupported(raw) || !IsSupported(residual) ||
                !IsSupported(buff))
                return false;

            double exact = (double)raw - (double)residual - (double)buff;
            if (double.IsNaN(exact) || double.IsInfinity(exact) ||
                exact < -1d ||
                exact > CampaignBodyCapacityComponent.MaximumValue + 1d)
                return false;

            long center = (long)Math.Round(exact, MidpointRounding.AwayFromZero);
            float found = 0f;
            bool hasFound = false;
            for (long integer = center - 1; integer <= center + 1; integer++)
            {
                if (integer < 0 || integer > CampaignBodyCapacityComponent.MaximumValue)
                    continue;
                float candidate = integer;
                if (!CampaignBodyCapacityComponent.IsValidValue(candidate) ||
                    candidate != Math.Truncate(candidate) ||
                    !TryCompose(candidate, residual, buff, out float reconstructed) ||
                    !SameFloatBits(raw, reconstructed))
                    continue;
                if (hasFound && !SameFloatBits(found, candidate))
                    return false;
                found = candidate;
                hasFound = true;
            }
            if (!hasFound)
                return false;

            campaign = found;
            return true;
        }

        internal static bool SameFloatBits(float left, float right)
        {
            byte[] leftBytes = BitConverter.GetBytes(left);
            byte[] rightBytes = BitConverter.GetBytes(right);
            return BitConverter.ToInt32(leftBytes, 0) ==
                   BitConverter.ToInt32(rightBytes, 0);
        }

        private static bool IsSupported(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) ||
                Math.Abs((double)value) > MaxMagnitude)
                return false;
            float magnitude = Math.Abs(value);
            return magnitude == 0f || magnitude >= 1.17549435E-38f;
        }

        internal static bool TryCaptureResourceValues(
            GameRes target,
            out MixedResourceValueCapture capture,
            out string error)
        {
            capture = null;
            try
            {
                var types = GameResTypesField?.GetValue(target) as List<string>;
                var values = GameResValuesField?.GetValue(target) as List<float>;
                if (target == null || types == null || values == null ||
                    types.Count != values.Count || types.Count > 4096)
                {
                    error = "native player parameters have an unsupported resource vector";
                    return false;
                }
                capture = MixedResourceValueCapture.Create(target, types, values,
                    types.ToArray(), values.ToArray());
                if (!capture.IsStillCurrent(target))
                {
                    capture = null;
                    error = "native player parameters changed during mixed-stat capture";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native player parameters could not be captured exactly";
                return false;
            }
        }

        internal sealed class MixedResourceValueCapture
        {
            private readonly GameRes target;
            private readonly List<string> sourceTypes;
            private readonly List<float> sourceValues;
            private readonly string[] types;
            private readonly float[] values;

            private MixedResourceValueCapture(GameRes target,
                List<string> sourceTypes, List<float> sourceValues,
                string[] types, float[] values)
            {
                this.target = target;
                this.sourceTypes = sourceTypes;
                this.sourceValues = sourceValues;
                this.types = types;
                this.values = values;
            }

            internal float Get(string key)
            {
                int match = -1;
                for (int index = 0; index < types.Length; index++)
                {
                    if (!string.Equals(types[index], key, StringComparison.Ordinal))
                        continue;
                    if (match >= 0)
                        throw new InvalidDataException(
                            "native resource vector contains duplicate mixed keys");
                    match = index;
                }
                return match >= 0 ? values[match] : 0f;
            }

            internal bool TryGetValue(string key, out float value)
            {
                return TryGetValue(key, out value, out _);
            }

            internal bool TryGetValue(string key, out float value,
                out bool present)
            {
                value = 0f;
                present = false;
                int match = -1;
                for (int index = 0; index < types.Length; index++)
                {
                    if (!string.Equals(types[index], key, StringComparison.Ordinal))
                        continue;
                    if (match >= 0) return false;
                    match = index;
                }
                if (match >= 0)
                {
                    value = values[match];
                    present = true;
                }
                return true;
            }

            internal bool IsStillCurrent(GameRes candidate)
            {
                if (!ReferenceEquals(candidate, target) ||
                    !ReferenceEquals(GameResTypesField?.GetValue(target), sourceTypes) ||
                    !ReferenceEquals(GameResValuesField?.GetValue(target), sourceValues) ||
                    sourceTypes == null || sourceValues == null ||
                    sourceTypes.Count != types.Length || sourceValues.Count != values.Length)
                    return false;
                for (int index = 0; index < types.Length; index++)
                    if (!string.Equals(sourceTypes[index], types[index], StringComparison.Ordinal) ||
                        !SameFloatBits(sourceValues[index], values[index]))
                        return false;
                return true;
            }

            internal static MixedResourceValueCapture Create(GameRes target,
                List<string> types, List<float> values,
                string[] frozenTypes, float[] frozenValues)
            {
                return new MixedResourceValueCapture(target, types, values,
                    frozenTypes, frozenValues);
            }
        }
    }
}
