using System;
using System.Collections.Generic;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class PersonalBuffUsagePatches
    {
        [HarmonyPatch(typeof(BuffsLogics), nameof(BuffsLogics.AddBuff),
            new Type[] { typeof(string), typeof(float?) })]
        [HarmonyPrefix]
        internal static bool AddBuffPrefix(string buff_id, float? length)
        {
            if (CutsceneSyncPatches.IsApplyingRemotePresentation)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                LogBuffRefusal("add", buff_id, error);
                return false;
            }

            using (scope)
            {
                List<PlayerBuff> expectedBuffs = authority.Save?.buffs;
                if (!TryApplyBuffAddition(authority, buff_id, length,
                        expectedBuffs, out List<PlayerBuff> publishedBuffs,
                        out error))
                    LogBuffRefusal("add", buff_id, error);
                else if (!RedrawBuffs(authority) ||
                    !ReferenceEquals(authority.Save?.buffs, publishedBuffs))
                    LogBuffRefusal("add", buff_id,
                        "local actor or published buff list changed during presentation");
            }
            // The native method mutates the list before it evaluates the start
            // script and resolves the player root again. Online additions are
            // therefore always published through the prepared adapter above.
            return false;
        }

        [HarmonyPatch(typeof(BuffsLogics), nameof(BuffsLogics.RemoveBuff),
            new Type[] { typeof(string) })]
        [HarmonyPrefix]
        internal static bool RemoveBuffPrefix(string buff_id)
        {
            if (CutsceneSyncPatches.IsApplyingRemotePresentation)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                LogBuffRefusal("remove", buff_id, error);
                return false;
            }

            using (scope)
            {
                List<PlayerBuff> expectedBuffs = authority.Save?.buffs;
                if (!TryApplyBuffRemoval(authority, buff_id, expectedBuffs,
                        out bool changed, out List<PlayerBuff> publishedBuffs,
                        out error))
                    LogBuffRefusal("remove", buff_id, error);
                else if (changed && (!RedrawBuffs(authority) ||
                    !ReferenceEquals(authority.Save?.buffs, publishedBuffs)))
                    LogBuffRefusal("remove", buff_id,
                        "local actor or published buff list changed during presentation");
            }
            return false;
        }

        [HarmonyPatch(typeof(BuffsLogics), nameof(BuffsLogics.RecalculateBuffs))]
        [HarmonyPrefix]
        internal static bool RecalculateBuffsPrefix()
        {
            if (CutsceneSyncPatches.IsApplyingRemotePresentation)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                LogBuffRefusal("recalculate", null, error);
                return false;
            }
            using (scope)
                if (!TryRunBuffRecalculation(authority, out error))
                    LogBuffRefusal("recalculate", null, error);
            return false;
        }

        [HarmonyPatch(typeof(BuffsLogics), nameof(BuffsLogics.CheckBuffsGiveConditions))]
        [HarmonyPrefix]
        internal static bool CheckBuffsGiveConditionsPrefix()
        {
            if (CutsceneSyncPatches.IsApplyingRemotePresentation)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                LogBuffRefusal("condition refresh", null, error);
                return false;
            }
            using (scope)
                if (!TryRefreshBuffConditions(authority, out error))
                    LogBuffRefusal("condition refresh", null, error);
            return false;
        }

        [HarmonyPatch(typeof(PlayerBuff), nameof(PlayerBuff.CustomUpdate),
            new Type[] { typeof(float) })]
        [HarmonyPrefix]
        internal static bool PlayerBuff_CustomUpdate_Prefix(
            PlayerBuff __instance, float delta_time)
        {
            if (CutsceneSyncPatches.IsApplyingRemotePresentation)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                LogBuffRefusal("tick", __instance?.buff_id, error);
                return false;
            }

            using (scope)
            {
                if (!TryAdvanceBuffTick(authority, __instance, delta_time,
                        out error))
                    LogBuffRefusal("tick", __instance?.buff_id, error);
            }
            return false;
        }

        private static bool TryValidateActiveBuffSet(
            LivePersonalMutationAuthority authority,
            PlayerBuff requiredBuff,
            out string error)
        {
            error = "the active personal buff set could not be validated";
            GameSave save = authority?.Save;
            List<PlayerBuff> buffs = save?.buffs;
            if (authority == null || buffs == null ||
                !PersonalBuffState.TryCaptureContributions(
                    buffs,
                    out PersonalBuffState.PersonalBuffContributionCapture capture,
                    out error))
                return false;
            if (requiredBuff != null && !capture.ContainsBuff(requiredBuff))
            {
                error = "the ticked buff is not a member of the current owner's set";
                return false;
            }

            // Definition reads may call into native balance code. Actor/session
            // admission is deliberately the final active query; all checks after
            // it read captured references and fields only.
            if (!capture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "the buff set or actor changed during native validation";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !capture.IsStillCurrent(false))
            {
                error = "the buff set or actor changed before native execution";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryRunBuffRecalculation(
            LivePersonalMutationAuthority authority,
            out string error)
        {
            error = "the active buff set could not be recalculated safely";
            GameSave save = authority?.Save;
            List<PlayerBuff> buffs = save?.buffs;
            if (authority == null || buffs == null ||
                !PersonalBuffState.TryCaptureContributions(buffs,
                    out PersonalBuffState.PersonalBuffContributionCapture capture,
                    out error))
                return false;

            float deltaTime = Time.deltaTime;
            if (!PersonalBuffState.IsValidBuffTimestamp(deltaTime) || deltaTime < 0f)
            {
                error = "native buff tick delta is outside its supported range";
                return false;
            }
            if (!capture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed during recalculation admission";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !capture.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before recalculation";
                return false;
            }

            bool expiredAny = false;
            int index = 0;
            int steps = 0;
            while (index < buffs.Count)
            {
                if (++steps > 128 || buffs.Count > 64)
                {
                    error = "buff callbacks exceeded the bounded recalculation work limit";
                    return false;
                }
                if (!authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs) || index >= buffs.Count)
                {
                    error = "local actor or active buff list changed during recalculation";
                    return false;
                }

                PlayerBuff buff = buffs[index];
                if (buff == null)
                {
                    error = "active buff list contains a null record";
                    return false;
                }
                if (!TryAdvanceBuffTick(authority, buff, deltaTime, out error))
                    return false;

                float gameTime = MainGame.game_time;
                if (!PersonalBuffState.IsValidBuffTimestamp(gameTime) ||
                    !authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs))
                {
                    error = "local actor or buff clock changed after a tick callback";
                    return false;
                }

                if (buff.end_time <= gameTime)
                {
                    if (!TryApplyBuffRemoval(authority, buff.buff_id, buffs,
                            out bool changed, out List<PlayerBuff> publishedBuffs,
                            out error))
                    {
                        // Never repeat a refused removal at the same index.
                        // In particular, a callback may have replaced the
                        // player roots while the expired row is still present.
                        return false;
                    }
                    if (!ReferenceEquals(publishedBuffs, buffs) && !changed)
                    {
                        error = "buff removal returned an unexpected publication";
                        return false;
                    }
                    if (changed)
                    {
                        buffs = publishedBuffs;
                        expiredAny = true;
                        if (!RedrawBuffs(authority) ||
                            !ReferenceEquals(save.buffs, buffs))
                        {
                            error = "local actor or published buff list changed during expired-buff presentation";
                            return false;
                        }
                    }
                    // Native i-- followed by the for-loop increment keeps the
                    // current index so the row shifted into this slot is next.
                    continue;
                }
                index++;
            }

            if (expiredAny && !RedrawBuffs(authority))
            {
                error = "local actor changed during final buff presentation";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs))
            {
                error = "local actor changed after buff recalculation";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryRefreshBuffConditions(
            LivePersonalMutationAuthority authority,
            out string error)
        {
            error = "the complete buff condition catalog could not be evaluated safely";
            GameSave save = authority?.Save;
            List<PlayerBuff> buffs = save?.buffs;
            if (authority == null || buffs == null ||
                !PersonalBuffState.TryCaptureCompleteDefinitionCatalog(
                    out PersonalBuffState.BuffDefinitionCatalogCapture catalog,
                    out error) ||
                !PersonalBuffState.TryCaptureContributions(buffs, out _, out error))
                return false;

            if (!catalog.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed during condition admission";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !catalog.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before condition evaluation";
                return false;
            }

            for (int index = 0; index < catalog.Count; index++)
            {
                if (!authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs) ||
                    !catalog.IsStillCurrent(false))
                {
                    error = "buff definitions or actor changed during condition evaluation";
                    return false;
                }
                if (!catalog.HasConditions(index))
                    continue;

                GameResAtom[] conditions = catalog.GetConditionAtoms(index);
                if (conditions == null || conditions.Length > 4096)
                {
                    error = "a buff condition exceeds its supported atom bound";
                    return false;
                }
                bool matched = true;
                for (int atomIndex = 0; atomIndex < conditions.Length; atomIndex++)
                {
                    GameResAtom condition = conditions[atomIndex];
                    if (condition == null || string.IsNullOrEmpty(condition.type) ||
                        !PersonalBuffState.IsValidBuffTimestamp(condition.value))
                    {
                        error = "a buff condition contains an invalid resource atom";
                        return false;
                    }
                    if (!(authority.Player.GetParam(condition.type, 0f) >= condition.value))
                    {
                        matched = false;
                        break;
                    }
                }

                if (!authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs) ||
                    !catalog.IsStillCurrent(false))
                {
                    error = "buff definitions or actor changed after a condition read";
                    return false;
                }
                if (!matched) continue;

                BuffDefinition definition = catalog.GetDefinition(index);
                bool exists = false;
                for (int buffIndex = 0; buffIndex < buffs.Count; buffIndex++)
                    if (string.Equals(buffs[buffIndex]?.buff_id, definition.id,
                            StringComparison.Ordinal))
                    {
                        exists = true;
                        break;
                    }
                if (exists) continue;

                if (!catalog.IsStillCurrent(true) || !authority.ValidateActive() ||
                    !authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs) ||
                    !catalog.IsStillCurrent(false))
                {
                    error = "buff definitions or actor changed before a condition-derived buff";
                    return false;
                }
                if (!TryApplyBuffAddition(authority, definition.id, null,
                        buffs, out List<PlayerBuff> publishedBuffs, out error))
                    return false;
                buffs = publishedBuffs;
                if (!RedrawBuffs(authority) || !ReferenceEquals(save.buffs, buffs))
                {
                    error = "local actor or published buff list changed during condition-derived buff presentation";
                    return false;
                }
            }

            if (!catalog.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed after condition evaluation";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !catalog.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before condition refresh completed";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryAdvanceBuffTick(
            LivePersonalMutationAuthority authority,
            PlayerBuff buff,
            float deltaTime,
            out string error)
        {
            error = "the active buff tick could not be prepared safely";
            GameSave save = authority?.Save;
            List<PlayerBuff> buffs = save?.buffs;
            if (authority == null || buff == null || buffs == null ||
                !PersonalBuffState.TryCaptureContributions(buffs,
                    out PersonalBuffState.PersonalBuffContributionCapture capture,
                    out error) || !capture.ContainsBuff(buff) ||
                !capture.TryGetTickData(buff, out float tickPeriod,
                    out string tickExpression) ||
                !PersonalBuffState.TryReadTickTime(buff, out float tickTime))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the ticked buff is not a member of the current owner's set";
                return false;
            }
            if (!PersonalBuffState.IsValidBuffTimestamp(deltaTime) || deltaTime < 0f ||
                !PersonalBuffState.IsValidBuffTimestamp(tickTime) ||
                !PersonalBuffState.IsValidBuffTimestamp(tickPeriod) || tickPeriod < 0f)
            {
                error = "buff tick timing is outside its supported range";
                return false;
            }

            EnvironmentEngine environment = EnvironmentEngine.me;
            if (environment == null)
            {
                error = "the native environment clock is unavailable";
                return false;
            }
            bool timeStopped = environment.IsTimeStopped();
            if (!capture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed during the time-stop callback";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !ReferenceEquals(EnvironmentEngine.me, environment) ||
                !capture.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before tick advancement";
                return false;
            }
            if (timeStopped)
            {
                error = string.Empty;
                return true;
            }

            float nextTick = tickTime + deltaTime;
            if (!PersonalBuffState.IsValidBuffTimestamp(nextTick))
            {
                error = "buff tick phase overflowed its supported range";
                return false;
            }
            bool runTick = Math.Abs((double)tickPeriod) > 0.00001d &&
                nextTick > tickPeriod;
            if (runTick)
            {
                // The native method subtracts at most one period per frame, even
                // after a hitch. Keep that phase transition and operation order.
                nextTick -= tickPeriod;
                if (!PersonalBuffState.IsValidBuffTimestamp(nextTick))
                {
                    error = "buff tick phase became invalid after one period subtraction";
                    return false;
                }
            }

            string key = null;
            float adjustment = 0f;
            float beforeRawValue = 0f;
            float replacementValue = 0f;
            if (runTick && !string.IsNullOrEmpty(tickExpression))
            {
                if (!TryGetApprovedTickAdjustment(tickExpression,
                        out key, out adjustment))
                {
                    error = "the buff tick expression has no bounded semantic adapter";
                    return false;
                }
                float effectiveValue = authority.Player.GetParam(key, 0f);
                beforeRawValue = authority.Data.GetParam(key, 0f);
                if (!PersonalBuffState.IsValidBuffTimestamp(effectiveValue) ||
                    !PersonalBuffState.IsValidBuffTimestamp(beforeRawValue))
                {
                    error = "buff tick resource values are outside their supported range";
                    return false;
                }
                replacementValue = effectiveValue + adjustment;
                if (string.Equals(key, "energy", StringComparison.Ordinal))
                {
                    if (replacementValue < 0f) replacementValue = 0f;
                    else if (replacementValue > save.max_energy)
                        replacementValue = save.max_energy;
                }
                else if (string.Equals(key, "hp", StringComparison.Ordinal) &&
                         replacementValue > save.max_hp)
                {
                    replacementValue = save.max_hp;
                }
                if (!PersonalBuffState.IsValidBuffTimestamp(replacementValue))
                {
                    error = "buff tick resource update is outside its supported range";
                    return false;
                }
            }

            if (!capture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed during tick preparation";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !ReferenceEquals(EnvironmentEngine.me, environment) ||
                !capture.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before tick publication";
                return false;
            }

            if (!PersonalBuffState.TryWriteTickTime(buff, nextTick))
            {
                error = "native buff tick phase could not be updated";
                return false;
            }
            if (key != null)
            {
                authority.Data.SetParam(key, replacementValue);
                if (!capture.IsStillCurrentAfterTick(true, buff, nextTick) ||
                    !authority.ValidateActive())
                {
                    error = "buff definitions or actor changed during tick publication";
                    return false;
                }
                if (!authority.IsStillCurrentPassive() ||
                    !ReferenceEquals(save.buffs, buffs) ||
                    !capture.IsStillCurrentAfterTick(false, buff, nextTick) ||
                    !PersonalBuffState.TryReadTickTime(buff, out float observedTick) ||
                    !SameFloatBits(observedTick, nextTick))
                {
                    error = "buff definitions or actor changed after tick publication";
                    return false;
                }

                float resourceDelta = authority.Data.GetParam(key, 0f) -
                    beforeRawValue;
                if (!PersonalBuffState.IsValidBuffTimestamp(resourceDelta))
                {
                    error = "buff tick effect delta is outside its supported range";
                    return false;
                }
                if (Math.Abs((double)resourceDelta) >= 0.00001d &&
                    !authority.Player.is_dead)
                {
                    Vector3 bubblePosition = authority.Player.bubble_pos;
                    var effect = new GameRes(key, resourceDelta);
                    EffectBubblesManager.ShowImmediately(bubblePosition, effect,
                        true, -1f, false);
                    if (!capture.IsStillCurrentAfterTick(true, buff, nextTick) ||
                        !authority.ValidateActive())
                    {
                        error = "buff definitions or actor changed during tick presentation";
                        return false;
                    }
                    if (!authority.IsStillCurrentPassive() ||
                        !ReferenceEquals(save.buffs, buffs) ||
                        !capture.IsStillCurrentAfterTick(false, buff, nextTick))
                    {
                        error = "buff definitions or actor changed after tick presentation";
                        return false;
                    }
                }
            }

            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, buffs) ||
                !PersonalBuffState.TryReadTickTime(buff, out float finalTick) ||
                !SameFloatBits(finalTick, nextTick))
            {
                error = "local actor or tick phase changed after tick advancement";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryGetApprovedTickAdjustment(
            string expression, out string key, out float adjustment)
        {
            key = null;
            adjustment = 0f;
            if (string.Equals(expression, "AddPpar(\"energy\", 1)",
                    StringComparison.Ordinal))
            {
                key = "energy";
                adjustment = 1f;
            }
            else if (string.Equals(expression, "DecPpar(\"hp\", 1)",
                         StringComparison.Ordinal))
            {
                key = "hp";
                adjustment = -1f;
            }
            else if (string.Equals(expression, "AddPpar(\"hp\", 1)",
                         StringComparison.Ordinal))
            {
                key = "hp";
                adjustment = 1f;
            }
            else if (string.Equals(expression, "DecPpar(\"energy\", 1)",
                         StringComparison.Ordinal))
            {
                key = "energy";
                adjustment = -1f;
            }
            else if (string.Equals(expression, "DecPpar(\"hp\", 2)",
                         StringComparison.Ordinal))
            {
                key = "hp";
                adjustment = -2f;
            }
            return key != null;
        }

        private static bool TryApplyBuffAddition(
            LivePersonalMutationAuthority authority,
            string buffId,
            float? requestedLength,
            List<PlayerBuff> expectedBuffs,
            out List<PlayerBuff> publishedBuffs,
            out string error)
        {
            publishedBuffs = null;
            error = "the buff addition is outside its supported bounds";
            if (authority == null || string.IsNullOrEmpty(buffId) ||
                !PersonalBuffState.TryCaptureDefinitionForProducer(
                    buffId,
                    out PersonalBuffState.BuffDefinitionProducerCapture definition,
                    out error))
                return false;

            GameSave save = authority.Save;
            List<PlayerBuff> oldBuffs = expectedBuffs;
            if (oldBuffs == null || !ReferenceEquals(save?.buffs, oldBuffs) ||
                !PersonalBuffState.TryCaptureContributions(
                    oldBuffs,
                    out PersonalBuffState.PersonalBuffContributionCapture oldCapture,
                    out error))
                return false;
            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority,
                    out MixedCharacterLiveCustody mixedCustody, out error))
                return false;

            float length = requestedLength.HasValue
                ? requestedLength.Value
                : definition.Definition.length.EvaluateFloat(null, null);
            if (!PersonalBuffState.IsValidBuffTimestamp(length) ||
                Math.Abs((double)length) > PersonalBuffState.MaxBuffTimeMagnitude)
            {
                error = "native buff duration is non-finite or outside its supported range";
                return false;
            }
            // Preserve BuffsLogics.AddBuff's exact time conversion and native
            // float operation order.
            float duration = length / 450f * 60f;
            float gameTime = MainGame.game_time;
            if (!PersonalBuffState.IsValidBuffTimestamp(gameTime) ||
                !PersonalBuffState.IsValidBuffTimestamp(duration))
            {
                error = "buff clock or converted duration is outside its supported range";
                return false;
            }

            if (!oldCapture.IsStillCurrent(true) ||
                !definition.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed while duration was evaluated";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, oldBuffs) ||
                !oldCapture.IsStillCurrent(false) ||
                !definition.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before replacement was prepared";
                return false;
            }

            var nextBuffs = new List<PlayerBuff>(oldBuffs.Count + 1);
            int matchingIndex = -1;
            for (int index = 0; index < oldBuffs.Count; index++)
            {
                PlayerBuff current = oldBuffs[index];
                if (!PersonalBuffState.TryCloneBuffRecord(current,
                        out PlayerBuff clone))
                {
                    error = "an active buff record could not be cloned exactly";
                    return false;
                }
                if (string.Equals(current.buff_id, buffId, StringComparison.Ordinal))
                    matchingIndex = index;
                nextBuffs.Add(clone);
            }

            if (matchingIndex >= 0)
            {
                PlayerBuff refreshed = nextBuffs[matchingIndex];
                if (definition.OverlayType == BuffDefinition.BuffOverlayType.Add)
                    refreshed.end_time += duration;
                else
                    refreshed.end_time = gameTime + duration;
                if (!PersonalBuffState.IsValidBuffTimestamp(refreshed.end_time))
                {
                    error = "buff overlay would produce an invalid expiration time";
                    return false;
                }
            }
            else
            {
                if (oldBuffs.Count >= 64)
                {
                    error = "active buff count exceeds the supported bound";
                    return false;
                }
                nextBuffs.Add(new PlayerBuff
                {
                    buff_id = buffId,
                    end_time = gameTime + duration
                });
                if (!PersonalBuffState.IsValidBuffTimestamp(
                        nextBuffs[nextBuffs.Count - 1].end_time))
                {
                    error = "buff addition would produce an invalid expiration time";
                    return false;
                }
            }

            bool CanMutate() => authority.ValidateActive() &&
                definition.IsStillCurrent(true);
            bool PassiveAuthority() => authority.IsStillCurrentPassive() &&
                definition.IsStillCurrent(false) &&
                SameFloatBits(MainGame.game_time, gameTime);
            if (!PersonalBuffState.TryReplaceRuntimeBuffContributions(
                    authority.Data, save, authority.Parameters, oldBuffs, nextBuffs,
                    mixedCustody, CanMutate, PassiveAuthority,
                    out publishedBuffs, out error))
                return false;

            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, publishedBuffs) ||
                !ReferenceEquals(publishedBuffs, nextBuffs))
            {
                error = "local actor or exact buff publication changed after addition";
                return false;
            }
            return true;
        }

        private static bool TryApplyBuffRemoval(
            LivePersonalMutationAuthority authority,
            string buffId,
            List<PlayerBuff> expectedBuffs,
            out bool changed,
            out List<PlayerBuff> publishedBuffs,
            out string error)
        {
            changed = false;
            publishedBuffs = null;
            error = "the buff removal could not be prepared";
            if (authority == null || string.IsNullOrEmpty(buffId))
                return false;
            GameSave save = authority.Save;
            List<PlayerBuff> oldBuffs = expectedBuffs;
            if (oldBuffs == null || !ReferenceEquals(save?.buffs, oldBuffs) ||
                !PersonalBuffState.TryCaptureContributions(
                    oldBuffs,
                    out PersonalBuffState.PersonalBuffContributionCapture oldCapture,
                    out error))
                return false;
            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority,
                    out MixedCharacterLiveCustody mixedCustody, out error))
                return false;
            int removedIndex = -1;
            for (int index = 0; index < oldBuffs.Count; index++)
                if (string.Equals(oldBuffs[index]?.buff_id, buffId,
                        StringComparison.Ordinal))
                {
                    removedIndex = index;
                    break;
                }
            if (removedIndex < 0)
            {
                publishedBuffs = oldBuffs;
                error = string.Empty;
                return true;
            }

            var nextBuffs = new List<PlayerBuff>(oldBuffs.Count - 1);
            for (int index = 0; index < oldBuffs.Count; index++)
            {
                if (index == removedIndex) continue;
                if (!PersonalBuffState.TryCloneBuffRecord(oldBuffs[index],
                        out PlayerBuff clone))
                {
                    error = "an active buff record could not be cloned exactly";
                    return false;
                }
                nextBuffs.Add(clone);
            }

            if (!oldCapture.IsStillCurrent(true) || !authority.ValidateActive())
            {
                error = "buff definitions or actor changed during removal preparation";
                return false;
            }
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, oldBuffs) ||
                !oldCapture.IsStillCurrent(false))
            {
                error = "buff definitions or actor changed before removal publication";
                return false;
            }

            if (!PersonalBuffState.TryReplaceRuntimeBuffContributions(
                    authority.Data, save, authority.Parameters, oldBuffs, nextBuffs,
                    mixedCustody, authority.ValidateActive,
                    authority.IsStillCurrentPassive,
                    out publishedBuffs, out error))
                return false;
            if (!authority.IsStillCurrentPassive() ||
                !ReferenceEquals(save.buffs, publishedBuffs) ||
                !ReferenceEquals(publishedBuffs, nextBuffs))
            {
                error = "local actor or exact buff publication changed after removal";
                return false;
            }
            changed = true;
            error = string.Empty;
            return true;
        }

        private static bool RedrawBuffs(
            LivePersonalMutationAuthority authority)
        {
            if (authority == null || !authority.IsStillCurrentPassive())
                return false;
            GUIElements elements = GUIElements.me;
            object buffs = elements?.buffs;
            if (elements == null || buffs == null)
                return authority.IsStillCurrentPassive();
            try { elements.buffs.Redraw(); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PersonalBuff] Buff state was published but its presentation could not redraw: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message));
            }
            return ReferenceEquals(GUIElements.me, elements) &&
                ReferenceEquals(GUIElements.me?.buffs, buffs) &&
                authority.IsStillCurrentPassive();
        }

        private static void LogBuffRefusal(string operation, string buffId,
            string error)
        {
            CoopMod.Logger.LogWarning(
                "[PersonalBuff] Refused online " + operation + " for '" +
                StateOwnershipPolicy.BoundDiagnosticKey(buffId) + "': " +
                StateOwnershipPolicy.BoundDiagnosticKey(error));
        }

        private static bool SameFloatBits(float left, float right)
        {
            return new FloatBits { Bits = 0, Value = left }.Bits ==
                new FloatBits { Bits = 0, Value = right }.Bits;
        }

        [System.Runtime.InteropServices.StructLayout(
            System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatBits
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public float Value;
            [System.Runtime.InteropServices.FieldOffset(0)] public int Bits;
        }
    }
}
