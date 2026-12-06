using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A typed passive pin over the captured fresh-source values. It carries no
    /// producer authority and is checked only after the owning Attempt's final
    /// callback-capable identity reads.
    /// </summary>
    internal interface INativeBootstrapProfileSourceEvidence
    {
        bool NativeBootstrapSourceStillMatches(
            NativeCampaignBootstrapCoordinator.Attempt owner,
            CosmeticsSync.NativeBootstrapAppearanceCapture appearance);
    }

    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Captures immutable format-18 content from the exact native item
        /// returned before quest initialization. The Attempt object is the
        /// privately minted producer custody; callers cannot supply a boolean
        /// or arbitrary authorization predicate for this route.
        /// </summary>
        internal bool TryCaptureNativeBootstrapFreshProfileBody(
            NativeCampaignBootstrapCoordinator.Attempt owner,
            out NativeBootstrapProfileBodyContent content,
            out INativeBootstrapProfileSourceEvidence sourceEvidence,
            out CampaignCharacterRecordFailure failure)
        {
            content = null;
            sourceEvidence = null;
            failure = CampaignCharacterRecordFailure.InvalidProfileBody;
            if (!ReferenceEquals(Instance, this) || owner == null ||
                !owner.TryGetFreshProfileCaptureInputs(
                    out GameSave save, out Item data,
                    out SteamIdCharacterHandle handle,
                    out CosmeticsSync.NativeBootstrapAppearanceCapture appearance,
                    out UnityEngine.Vector3 position))
            {
                failure = CampaignCharacterRecordFailure.Superseded;
                return false;
            }

            bool Current() => ReferenceEquals(Instance, this) &&
                owner.IsFreshProfileCaptureCurrent(save, data, appearance);
            if (!Current())
            {
                failure = CampaignCharacterRecordFailure.Superseded;
                return false;
            }

            var profile = new JoinerProfile();
            if (!profile.CaptureNativeBootstrapFreshSnapshot(save, data,
                    position, handle, owner, appearance))
            {
                failure = Current()
                    ? CampaignCharacterRecordFailure.InvalidProfileBody
                    : CampaignCharacterRecordFailure.Superseded;
                return false;
            }

            if (!profile.TryFreezeNativeBootstrapProfileBody(
                    handle, Current, out content, out failure))
                return false;
            if (!Current() ||
                !profile.TryGetNativeBootstrapSourceEvidence(out sourceEvidence) ||
                !sourceEvidence.NativeBootstrapSourceStillMatches(owner, appearance))
            {
                content = null;
                sourceEvidence = null;
                failure = CampaignCharacterRecordFailure.Superseded;
                return false;
            }
            return true;
        }

        private sealed partial class JoinerProfile
        {
            internal bool CaptureNativeBootstrapFreshSnapshot(
                GameSave save,
                Item data,
                Vector3 position,
                SteamIdCharacterHandle characterHandle,
                NativeCampaignBootstrapCoordinator.Attempt owner,
                CosmeticsSync.NativeBootstrapAppearanceCapture appearance)
            {
                NativeBootstrapFreshSourceSnapshot snapshot =
                    owner?.FreshProfileSourceSnapshot;
                if (snapshot == null || !ReferenceEquals(snapshot.Save, save) ||
                    !ReferenceEquals(snapshot.Item, data) ||
                    !SameVectorBits(snapshot.Position, position) ||
                    data == null || save == null ||
                    !EnsureRecordManifestCoverage())
                    return false;

                GameRes parameters = snapshot.Parameters;
                if (parameters == null ||
                    !CampaignSaveFieldBoundary.EnsureCoverage(save) ||
                    !NativeItemStateBoundary.EnsureCoverage(
                        ItemOwnershipContext.SteamIdCharacterState,
                        data.GetType(), parameters.GetType(), out _) ||
                    !ReferenceEquals(snapshot.Parameters, parameters))
                    return false;

                if (characterHandle == null || characterHandle.SteamId == 0UL ||
                    appearance == null ||
                    !owner.IsFreshProfileCapturePassiveCurrent(
                        save, data, appearance) ||
                    !snapshot.CopyParameterVectors(out string[] parameterKeys,
                        out float[] parameterValues))
                    return false;

                bool Current() => owner.IsFreshProfileCapturePassiveCurrent(
                    save, data, appearance);
                if (!Current()) return false;

                characterSteamId = characterHandle.SteamId;
                cosmeticsState = appearance.State;
                if (cosmeticsState == null || !Current()) return false;
                identificationColor = null;

                if (!snapshot.TryGetIntegerParameter("inventory_size", 0,
                        out inventorySize) || !Current())
                    return false;
                money = snapshot.Money;
                hasMoney = true;
                health = snapshot.Health;
                hasHealthState = true;
                progress = snapshot.Progress;
                durability = snapshot.Durability;
                hasProgressDurabilityState = true;

                if (!TryFreshParameter(snapshot, "energy", 0f,
                        out energy) || !Current() ||
                    !TryFreshParameter(snapshot, "tiredness", 0f,
                        out tiredness) || !Current() ||
                    !TryFreshParameter(snapshot, "tired", 0f,
                        out tired) || !Current())
                    return false;
                hasEnergyState = true;

                maximumHealth = snapshot.MaximumHealth;
                maximumEnergy = snapshot.MaximumEnergy;
                maximumSanity = snapshot.MaximumSanity;
                hasMaximumStats = true;
                if (!TryFreshParameter(snapshot, "sanity", maximumSanity,
                        out sanity) || !Current() ||
                    !TryFreshParameter(snapshot, RedTechnologyPointsParam, 0f,
                        out redTechnologyPoints) || !Current() ||
                    !TryFreshParameter(snapshot, GreenTechnologyPointsParam, 0f,
                        out greenTechnologyPoints) || !Current() ||
                    !TryFreshParameter(snapshot, BlueTechnologyPointsParam, 0f,
                        out blueTechnologyPoints) || !Current() ||
                    !TryFreshParameter(snapshot, VioletTechnologyPointsParam, 0f,
                        out violetTechnologyPoints) || !Current() ||
                    !TryFreshParameter(snapshot, RefugeeGratitudeParam, 0f,
                        out refugeeGratitudePoints) || !Current())
                    return false;
                hasSanityState = true;
                hasTechnologyPointBalances = true;
                hasRefugeeGratitude = true;

                personalGrantReceipts.Clear();
                if (!snapshot.TryCapturePersonalGrantReceipts(
                        QuestSideEffectSync.IsPersonalGrantReceipt, Current,
                        out List<string> capturedReceipts) || !Current())
                    return false;
                personalGrantReceipts.AddRange(capturedReceipts);

                // The native fresh producer has not initialized campaign time.
                // Positive zero is only the canonical empty-effect sentinel.
                buffsCapturedAtGameTime = 0f;
                hasBuffState = true;
                buffJsons.Clear();
                inventoryItems.Clear();
                toolbeltItems.Clear();
                overheadItemJson = string.Empty;
                overheadItemId = "none";

                if (snapshot.Buffs == null || snapshot.Buffs.Count != 0 ||
                    snapshot.Inventory == null || snapshot.Inventory.Count != 0 ||
                    snapshot.Toolbelt == null || snapshot.Toolbelt.Count != 0 ||
                    !CharacterToolbarState.TryCreate(snapshot.ToolbarCopy,
                        out toolbarState, out _) || !Current())
                    return false;

                positionX = snapshot.Position.x;
                positionY = snapshot.Position.y;
                positionZ = snapshot.Position.z;
                hasPosition = true;
                // Culture-invariant so H1 and every H2 entrant body for the
                // same native defaults are byte-identical across machines.
                gameVersion = snapshot.GameVersion.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);

                if (!PersonalCharacterParameters.CaptureRawSnapshot(
                        parameterKeys, parameterValues,
                        QuestSideEffectSync.IsPersonalGrantReceipt,
                        characterParameters, Current, out _) ||
                    !Current())
                    return false;

                if (!MixedCharacterStatComposition
                        .TryCaptureFreshDetachedZeroResiduals(
                            save, snapshot.Parameters, snapshot.Buffs, Current,
                            out mixedStatResiduals,
                            out MixedCharacterStatComposition.FreshDetachedZeroCapture
                                freshMixedSourceCapture, out _) ||
                    !Current())
                    return false;

                if (!ValidateSemanticState(FormatVersion, out _, Current) ||
                    !Current()) return false;
                nativeFreshSourceEvidence = new NativeBootstrapFreshSourceEvidence(
                    this, snapshot, freshMixedSourceCapture);
                if (!nativeFreshSourceEvidence.NativeBootstrapSourceStillMatches(
                        owner, appearance))
                    return false;

                sourceFormatVersion = FormatVersion;
                return true;
            }

            private static bool TryFreshParameter(
                NativeBootstrapFreshSourceSnapshot snapshot,
                string key,
                float missingDefault,
                out float value)
            {
                value = missingDefault;
                return snapshot != null && snapshot.TryGetParameter(
                        key, missingDefault, out value, out _) &&
                    !float.IsNaN(value) && !float.IsInfinity(value) &&
                    Math.Abs((double)value) <=
                        PersonalCharacterParameters.MaxScalarMagnitude;
            }

            internal bool CaptureFromPlayerState(
                Item data,
                GameSave save,
                Vector3 position,
                Item overhead,
                SteamIdCharacterHandle characterHandle,
                bool useLocalAppearanceDefault,
                Func<bool> canCapture,
                CampaignMixedStatValues captureCampaignValues,
                PersonalMixedStatResiduals expectedOwnerResiduals,
                MixedStatOperationBinding mixedStatBinding,
                LegacyOriginalLoadProfileContext originalImportContext = null)
            {
                if (canCapture == null || !canCapture() ||
                    (originalImportContext != null &&
                     !originalImportContext.Matches(data, save, characterHandle)))
                    return false;
                if (!EnsureRecordManifestCoverage())
                    return false;
                if (data == null || save == null)
                    return false;
                if (!EnsurePlayerRootManifestCoverage(data, save))
                    return false;

                // Native getters/serialization can synchronously run callbacks.
                // Do not read later lanes after one retires this attempt or
                // replaces a backing collection on the otherwise same player.
                var capturedInventory = data.inventory;
                var capturedToolbelt = data.secondary_inventory;
                var capturedParameters = data.GetParams();
                var capturedBuffs = save.buffs;
                var capturedToolbar = save.equipped_items;
                bool RootsCurrentPassive() =>
                    ReferenceEquals(capturedInventory, data.inventory) &&
                    ReferenceEquals(capturedToolbelt, data.secondary_inventory) &&
                    MixedCharacterStatComposition.IsItemParameterRootCurrent(
                        data, capturedParameters) &&
                    ReferenceEquals(capturedBuffs, save.buffs) &&
                    ReferenceEquals(capturedToolbar, save.equipped_items);
                bool Current() => canCapture() && RootsCurrentPassive() &&
                    (originalImportContext == null ||
                     originalImportContext.Matches(data, save, characterHandle));
                T Read<T>(Func<T> read)
                {
                    if (!Current()) throw new InvalidDataException("Character capture authority or source changed.");
                    T value = read();
                    if (!Current()) throw new InvalidDataException("Character capture authority or source changed during a native callback.");
                    return value;
                }

                try
                {
                    // The record's own identity claim is mandatory from format 17: a
                    // record that names no character could later be installed as
                    // anyone, so capture refuses to produce one.
                    if (characterHandle == null || characterHandle.SteamId == 0UL)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused capture without a Steam-ID character");
                        return false;
                    }
                    characterSteamId = characterHandle.SteamId;

                    CharacterCosmeticsState capturedAppearance;
                    string appearanceError = null;
                    bool appearanceCaptured;
                    CosmeticsSync cosmetics = CosmeticsSync.Instance;
                    if (cosmetics == null)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused capture without the local appearance manager");
                        return false;
                    }
                    appearanceCaptured = originalImportContext != null
                        ? cosmetics.TryCaptureLegacyImportDefaultAppearance(
                            characterHandle.SteamId, Current,
                            out capturedAppearance, out appearanceError)
                        : useLocalAppearanceDefault
                            ? cosmetics.TryCaptureLocalDefaultCosmetics(
                                characterHandle, out capturedAppearance, out appearanceError)
                            : cosmetics.TryCaptureLocalCharacterCosmetics(
                                characterHandle, out capturedAppearance, out appearanceError);
                    if (!Current()) return false;
                    if (!appearanceCaptured)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused appearance capture: " + appearanceError);
                        return false;
                    }
                    // Immutable committed state only; wardrobe preview and remote
                    // drivers must never become a character checkpoint source.
                    cosmeticsState = capturedAppearance;
                    // The identification colour is a host-assigned campaign fact, not a
                    // native player field; capture this character's retained claim
                    // exactly, or leave it unassigned for a first enrolment.
                    identificationColor = originalImportContext != null
                        ? null
                        : CurrentStoredIdentificationColor;

                    if (!TryValidateLosslessItemCapture(
                            data.inventory,
                            data.secondary_inventory,
                            overhead,
                            out string itemCaptureError))
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused lossy personal item capture: " +
                            itemCaptureError);
                        return false;
                    }

                    inventorySize = Read(() => data.inventory_size);
                    money = Read(() => data.money);
                    hasMoney = true;
                    health = Read(() => data.hp);
                    hasHealthState = true;
                    energy = Read(() => data.GetParam("energy", 0f));
                    tiredness = Read(() => data.GetParam("tiredness", 0f));
                    tired = Read(() => data.GetParam("tired", 0f));
                    hasEnergyState = true;
                    progress = Read(() => data.progress);
                    durability = Read(() => data.durability);
                    hasProgressDurabilityState = true;
                    maximumHealth = Read(() => save.max_hp);
                    maximumEnergy = Read(() => save.max_energy);
                    maximumSanity = Read(() => save.max_sanity);
                    hasMaximumStats = true;
                    sanity = Read(() => data.GetParam("sanity", save.max_sanity));
                    hasSanityState = true;
                    redTechnologyPoints =
                        Read(() => data.GetParam(RedTechnologyPointsParam, 0f));
                    greenTechnologyPoints =
                        Read(() => data.GetParam(GreenTechnologyPointsParam, 0f));
                    blueTechnologyPoints =
                        Read(() => data.GetParam(BlueTechnologyPointsParam, 0f));
                    violetTechnologyPoints =
                        Read(() => data.GetParam(VioletTechnologyPointsParam, 0f));
                    hasTechnologyPointBalances = true;
                    refugeeGratitudePoints =
                        Read(() => data.GetParam(RefugeeGratitudeParam, 0f));
                    hasRefugeeGratitude = true;
                    personalGrantReceipts.Clear();
                    personalGrantReceipts.AddRange(
                        Read(() => QuestSideEffectSync.CapturePersonalGrantReceipts(data)));
                    // Original-save import supplies the exact decoded native
                    // clock captured before LateSaveFixer; ordinary live/fresh
                    // captures retain the current clock.
                    buffsCapturedAtGameTime = originalImportContext != null
                        ? Read(() => originalImportContext.OriginalGameTime)
                        : Read(() => MainGame.game_time);
                    hasBuffState = true;
                    buffJsons.Clear();
                    if (!SerializeBuffs(
                            save.buffs,
                            buffJsons,
                            buffsCapturedAtGameTime,
                            Current,
                            out string buffError))
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused live personal effects: " +
                            buffError);
                        return false;
                    }
                    if (!Current()) return false;
                    characterParameters.Clear();
                    if (!PersonalCharacterParameters.Capture(
                            data.GetParams(),
                            QuestSideEffectSync.IsPersonalGrantReceipt,
                            characterParameters,
                            Current,
                            out string parameterError))
                    {
                        CoopMod.Logger.LogError(
                            $"[JoinerProfile] Refused live character parameters: " +
                            parameterError);
                        return false;
                    }
                    inventoryItems.Clear();
                    toolbeltItems.Clear();
                    if (!Current()) return false;
                    try
                    {
                        SerializeItems(data.inventory, inventoryItems, Current);
                        SerializeItems(data.secondary_inventory, toolbeltItems, Current);
                        overheadItemJson = overhead != null && !overhead.IsEmpty()
                            ? Read(() => SerializeCapturedItem(overhead, Current))
                            : string.Empty;
                    }
                    catch (InvalidDataException ex)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused item capture: " + ex.Message);
                        return false;
                    }
                    overheadItemId = string.IsNullOrEmpty(overhead?.id)
                        ? "none"
                        : overhead.id;

                    if (!CharacterToolbarState.TryCreate(
                            save.equipped_items, out toolbarState, out string toolbarError))
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused invalid live toolbar: " + toolbarError);
                        return false;
                    }
                    positionX = position.x;
                    positionY = position.y;
                    positionZ = position.z;
                    hasPosition = true;
                    gameVersion = Read(() => save.game_version.ToString());
                    bool capturedMixedStats;
                    string mixedStatError;
                    if (useLocalAppearanceDefault)
                    {
                        capturedMixedStats =
                            MixedCharacterStatComposition.TryCaptureFreshDetachedZeroResiduals(
                                save, capturedParameters, capturedBuffs,
                                () => canCapture != null && canCapture() &&
                                    RootsCurrentPassive(),
                                out mixedStatResiduals, out mixedStatError);
                    }
                    else if (originalImportContext != null)
                    {
                        // The exact source pin is the original native read's
                        // admitted ownership map and witness. This narrow path
                        // does not use the unrelated fresh-zero or live typed
                        // mixed-stat binding policies.
                        if (mixedStatBinding != null ||
                            captureCampaignValues == null ||
                            expectedOwnerResiduals == null)
                        {
                            capturedMixedStats = false;
                            mixedStatError = "the original importer mixed-stat source is incomplete";
                        }
                        else
                        {
                            capturedMixedStats =
                                MixedCharacterStatComposition.TryCaptureOwnerResiduals(
                                    save, capturedParameters, capturedBuffs,
                                    captureCampaignValues, expectedOwnerResiduals,
                                    () => canCapture != null && canCapture() &&
                                        RootsCurrentPassive(),
                                    out mixedStatResiduals, out mixedStatError);
                        }
                    }
                    else if (captureCampaignValues != null &&
                        expectedOwnerResiduals != null &&
                        (mixedStatBinding == null || !mixedStatBinding.Covers(
                            MixedStatOperationKind.OwnerResidualCapture,
                            characterHandle.SteamId, capturedParameters)))
                    {
                        capturedMixedStats = false;
                        mixedStatError = "the live mixed-stat capture has no campaign " +
                            "operation binding for this owner and target";
                    }
                    else
                    {
                        // The binding is composed into the callback the residual
                        // verification already runs, and rechecked once more
                        // before the verified record is published. Without
                        // campaign inputs the verification refuses on its own.
                        string bindingError = string.Empty;
                        capturedMixedStats =
                            MixedCharacterStatComposition.TryCaptureOwnerResiduals(
                                save, capturedParameters, capturedBuffs,
                                captureCampaignValues, expectedOwnerResiduals,
                                () => canCapture != null && canCapture() &&
                                    RootsCurrentPassive() &&
                                    (mixedStatBinding == null ||
                                     mixedStatBinding.TryRecheckActive(
                                         out bindingError)),
                                out mixedStatResiduals, out mixedStatError);
                        if (capturedMixedStats && mixedStatBinding != null &&
                            !mixedStatBinding.IsPassiveCurrent())
                        {
                            capturedMixedStats = false;
                            mixedStatResiduals = null;
                            mixedStatError = "the typed campaign binding changed " +
                                "before the residual record was published";
                        }
                        else if (!capturedMixedStats &&
                            !string.IsNullOrEmpty(bindingError))
                        {
                            mixedStatError = bindingError;
                        }
                    }
                    if (!capturedMixedStats)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused mixed-stat capture: " +
                            mixedStatError);
                        return false;
                    }
                    if (!ValidateSemanticState(FormatVersion,
                            out string validationError))
                    {
                        CoopMod.Logger.LogError(
                            $"[JoinerProfile] Refused invalid live character " +
                            $"snapshot: {validationError}");
                        return false;
                    }
                    if (!RootsCurrentPassive()) return false;
                    // A completed, fully captured character is current-format state
                    // even before it is committed to an ordinary save revision.
                    // Legacy decoded records retain their source format until a
                    // fresh capture reaches this authority-checked point.
                    sourceFormatVersion = FormatVersion;
                    return true;
                }
                catch (InvalidDataException ex)
                {
                    CoopMod.Logger.LogError("[JoinerProfile] Refused interrupted character capture: " + ex.Message);
                    return false;
                }
            }
            private static bool SameCharacterParameters(
                IList<PersonalCharacterParameter> left,
                IList<PersonalCharacterParameter> right)
            {
                if (left == null || right == null || left.Count != right.Count)
                    return false;
                for (int index = 0; index < left.Count; index++)
                {
                    if (!string.Equals(left[index].Key, right[index].Key,
                            StringComparison.Ordinal) ||
                        !SameFloatBits(left[index].Value, right[index].Value))
                        return false;
                }
                return true;
            }

            private static bool SameStrings(IList<string> left, IList<string> right)
            {
                if (left == null || right == null || left.Count != right.Count)
                    return false;
                for (int index = 0; index < left.Count; index++)
                    if (!string.Equals(left[index], right[index],
                            StringComparison.Ordinal))
                        return false;
                return true;
            }

            private static bool SameFloatBits(float left, float right) =>
                BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

            private static bool SameVectorBits(Vector3 left, Vector3 right) =>
                SameFloatBits(left.x, right.x) && SameFloatBits(left.y, right.y) &&
                SameFloatBits(left.z, right.z);


            private static bool SerializeBuffs(
                List<PlayerBuff> source,
                List<string> destination,
                float capturedAtGameTime,
                Func<bool> canCapture,
                out string error)
            {
                if (destination == null ||
                    !PersonalBuffState.IsValidBuffTimestamp(
                        capturedAtGameTime))
                {
                    error = "personal effect capture state is unavailable";
                    return false;
                }
                if (!PersonalBuffState.TryValidateBuffSet(source, out error))
                    return false;
                if (source == null)
                {
                    error = string.Empty;
                    return true;
                }

                for (int i = 0; i < source.Count; i++)
                {
                    if (canCapture == null || !canCapture())
                    {
                        error = "personal effect capture authority changed";
                        return false;
                    }
                    PlayerBuff buff = source[i];
                    // These hidden records are regenerated from local conditions;
                    // they are not durable Steam-ID character effects.
                    if (PersonalBuffState.IsConditionDerivedRuntimeBuff(
                            buff.buff_id))
                    {
                        continue;
                    }
                    if (buff.end_time <= capturedAtGameTime)
                        continue;

                    double remaining =
                        (double)buff.end_time - capturedAtGameTime;
                    if (double.IsNaN(remaining) ||
                        double.IsInfinity(remaining) || remaining <= 0d ||
                        remaining > PersonalBuffState.MaxBuffTimeMagnitude)
                    {
                        error = "personal effect remaining time is invalid";
                        return false;
                    }

                    string json;
                    try
                    {
                        if (!PersonalBuffRecordBoundary.TrySerialize(buff, out json, out error))
                            return false;
                        if (!canCapture())
                        {
                            error = "personal effect capture authority changed during serialization";
                            return false;
                        }
                    }
                    catch (Exception)
                    {
                        error = "personal effect serialization failed";
                        return false;
                    }
                    if (string.IsNullOrEmpty(json) ||
                        destination.Count >= MaxProfileBuffs)
                    {
                        error = "personal effect serialization exceeded its bound";
                        return false;
                    }
                    destination.Add(json);
                }

                error = string.Empty;
                return true;
            }
        }
    }
}
