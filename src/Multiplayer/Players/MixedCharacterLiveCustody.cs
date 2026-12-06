using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Live custody for this machine's exact Steam-ID character. The profile
    /// residual and campaign projection remain distinct immutable values while
    /// the prepared record crosses the native pre-spawn to live-player boundary.
    /// </summary>
    internal sealed class MixedCharacterLiveCustody
    {
        private static readonly FieldInfo GameSaveInventoryField =
            typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly object Gate = new object();
        private static MixedCharacterLiveCustody pending;
        private static MixedCharacterLiveCustody active;

        private readonly CharacterProfileInstallContext preparation;
        private readonly MainGame game;
        private readonly GameSave save;
        private readonly Item item;
        private readonly GameRes parameters;
        private readonly SteamIdCharacterHandle handle;
        private readonly CharacterHandleContinuation continuation;
        private readonly ulong sessionGeneration;
        private readonly CampaignMixedStatValues campaign;
        private readonly PersonalMixedStatResiduals ownerResiduals;
        private readonly Func<bool> liveLifetimePin;
        private readonly WorldGameObject actor;
        private readonly object worldRoot;
        private readonly List<PlayerBuff> buffs;
        private readonly bool isActive;

        private MixedCharacterLiveCustody(
            CharacterProfileInstallContext preparation,
            MainGame game,
            GameSave save,
            Item item,
            GameRes parameters,
            SteamIdCharacterHandle handle,
            CharacterHandleContinuation continuation,
            ulong sessionGeneration,
            CampaignMixedStatValues campaign,
            PersonalMixedStatResiduals ownerResiduals,
            Func<bool> liveLifetimePin,
            WorldGameObject actor,
            object worldRoot,
            List<PlayerBuff> buffs,
            bool isActive)
        {
            this.preparation = preparation;
            this.game = game;
            this.save = save;
            this.item = item;
            this.parameters = parameters;
            this.handle = handle;
            this.continuation = continuation;
            this.sessionGeneration = sessionGeneration;
            this.campaign = campaign;
            this.ownerResiduals = ownerResiduals;
            this.liveLifetimePin = liveLifetimePin;
            this.actor = actor;
            this.worldRoot = worldRoot;
            this.buffs = buffs;
            this.isActive = isActive;
        }

        internal CampaignMixedStatValues Campaign => campaign;
        internal PersonalMixedStatResiduals OwnerResiduals => ownerResiduals;
        internal CampaignBodyCapacityComponent BodyCapacity => campaign?.BodyCapacity;
        internal SteamIdCharacterHandle Handle => handle;
        internal WorldGameObject Actor => actor;
        internal GameSave Save => save;
        internal Item Item => item;
        internal GameRes Parameters => parameters;
        internal List<PlayerBuff> Buffs => buffs;
        internal bool IsActive => isActive;
        internal bool IsPreparationStillCurrentPassive =>
            preparation == null || preparation.IsCurrentForMixedCustodyPassive;

        /// <summary>
        /// Stages the prepared owner custody. The binding is mandatory; the caller
        /// captures it from the accepted session
        /// (<see cref="MixedStatOperationBindings.TryCapture"/>) and it is composed
        /// into the callback the residual verification already runs and rechecked
        /// before the pending custody is published.
        /// </summary>
        internal static bool TryStagePreparedProfileInstall(
            CharacterProfileInstallContext context,
            CampaignMixedStatValues campaign,
            PersonalMixedStatResiduals ownerResiduals,
            MixedStatOperationBinding binding,
            out MixedCharacterLiveCustody staged,
            out string error)
        {
            staged = null;
            error = "prepared mixed-stat custody could not be staged";
            if (context == null || campaign == null || ownerResiduals == null ||
                context.Handle == null || context.Continuation == null ||
                !campaign.IsStillCurrent(false) || !context.IsStillCurrentPassive)
                return false;
            if (binding == null || !binding.Covers(
                    MixedStatOperationKind.OwnerResidualCapture,
                    context.Handle.SteamId, context.Parameters))
            {
                error = "prepared mixed-stat custody has no campaign operation binding for this owner and target";
                return false;
            }

            GameSave save = context.Save;
            Item item = context.Player;
            GameRes parameters = context.Parameters;
            string stageBindingError = string.Empty;
            if (save == null || item == null || parameters == null ||
                !ReferenceEquals(GameSaveInventoryField?.GetValue(save), item) ||
                !ReferenceEquals(ItemParamsField?.GetValue(item), parameters) ||
                !PersonalBuffState.TryCaptureContributions(save.buffs,
                    out PersonalBuffState.PersonalBuffContributionCapture buffCapture,
                    out error) ||
                !MixedCharacterStatComposition.TryCaptureOwnerResiduals(
                    save, parameters, save.buffs, campaign, ownerResiduals,
                    () => context.IsCurrent(item, save, out _) &&
                        binding.TryRecheckActive(out stageBindingError),
                    out PersonalMixedStatResiduals verifiedResiduals, out error) ||
                !SameResiduals(ownerResiduals, verifiedResiduals) ||
                !binding.IsPassiveCurrent())
            {
                if (!string.IsNullOrEmpty(stageBindingError))
                    error = stageBindingError;
                else if (string.IsNullOrEmpty(error))
                    error = "prepared mixed-stat install does not match its exact campaign and owner residual";
                return false;
            }

            var candidate = new MixedCharacterLiveCustody(
                context, context.Game, save, item, parameters, context.Handle,
                context.Continuation, context.SessionGeneration, campaign,
                ownerResiduals, null, null, context.Game?.world_root, save.buffs, false);
            // Run all active admission work before this callback-free terminal
            // comparison. The getter-backed context validity is never queried
            // after this point.
            if (!context.IsCurrent(item, save, out error) ||
                !context.IsStillCurrentPassive ||
                !buffCapture.IsStillCurrent(false) ||
                !candidate.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !binding.IsPassiveCurrent())
                return false;

            lock (Gate)
            {
                if (!context.IsStillCurrentPassive ||
                    !candidate.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                    !binding.IsPassiveCurrent())
                    return false;
                pending = candidate;
                active = null;
                staged = candidate;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Promotes the exact prepared install only after the native spawn has
        /// resolved the admitted continuation to this same Item and GameRes.
        /// This is the one authorized pre-spawn world-root handoff.
        /// </summary>
        internal static bool TryActivatePreparedProfile(
            MixedCharacterLiveCustody staged,
            WorldGameObject expectedActor,
            Func<bool> activeAdmission,
            Func<bool> passivePreparation,
            MixedStatOperationBinding binding,
            out MixedCharacterLiveCustody activated,
            out string error)
        {
            activated = null;
            error = "prepared mixed-stat custody could not activate for the live actor";
            CharacterHandleFailure failure = CharacterHandleFailure.None;
            if (staged == null || expectedActor == null || activeAdmission == null ||
                passivePreparation == null || staged.isActive)
            {
                error = "prepared mixed-stat activation inputs are incomplete";
                return false;
            }
            if (binding == null || !binding.Covers(
                    MixedStatOperationKind.OwnerResidualCapture,
                    staged.handle?.SteamId ?? 0UL, staged.parameters))
            {
                error = "prepared mixed-stat activation has no campaign operation binding for this owner and target";
                return false;
            }
            if (!ReferenceEquals(pending, staged))
            {
                error = "prepared mixed-stat candidate is no longer pending";
                return false;
            }
            if (!activeAdmission() || !passivePreparation())
            {
                error = "prepared mixed-stat admission changed before actor resolution";
                return false;
            }
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    staged.handle, out WorldGameObject resolved, out failure))
            {
                error = "prepared actor admission is not live (" + failure + ")";
                return false;
            }
            if (!ReferenceEquals(resolved, expectedActor) ||
                !ReferenceEquals(expectedActor.data, staged.item) ||
                !ReferenceEquals(ItemParamsField?.GetValue(staged.item), staged.parameters) ||
                !ReferenceEquals(staged.game, MainGame.me) ||
                !ReferenceEquals(staged.save, staged.game?.save))
            {
                error = "prepared mixed-stat roots do not match the resolved live actor";
                return false;
            }

            List<PlayerBuff> liveBuffs = staged.save.buffs;
            string activateBindingError = string.Empty;
            if (liveBuffs == null ||
                !PersonalBuffState.TryCaptureContributions(liveBuffs,
                    out PersonalBuffState.PersonalBuffContributionCapture buffCapture,
                    out error) ||
                !MixedCharacterStatComposition.TryCaptureOwnerResiduals(
                    staged.save, staged.parameters, liveBuffs, staged.campaign,
                    staged.ownerResiduals,
                    () => activeAdmission() && passivePreparation() &&
                        binding.TryRecheckActive(out activateBindingError),
                    out PersonalMixedStatResiduals verifiedResiduals, out error) ||
                !SameResiduals(staged.ownerResiduals, verifiedResiduals) ||
                !binding.IsPassiveCurrent())
            {
                if (!string.IsNullOrEmpty(activateBindingError))
                    error = activateBindingError;
                else if (string.IsNullOrEmpty(error))
                    error = "prepared mixed-stat residual changed before live activation";
                return false;
            }

            object liveWorldRoot = staged.game.world_root;
            var candidate = new MixedCharacterLiveCustody(
                null, staged.game, staged.save, staged.item,
                staged.parameters, staged.handle, staged.continuation,
                staged.sessionGeneration, staged.campaign, staged.ownerResiduals,
                staged.preparation?.LiveLifetimePassivePin,
                expectedActor, liveWorldRoot, liveBuffs, true);
            // The active predicates and native definition capture above can
            // reenter. Finish with identity-only continuations and raw fields.
            if (!activeAdmission() || !passivePreparation() ||
                !buffCapture.IsStillCurrent(false) ||
                !candidate.IsStillCurrentPassive(allowWorldRootTransition: false,
                    allowUnpublished: true) ||
                !binding.IsPassiveCurrent())
            {
                error = "prepared mixed-stat roots changed at live activation pin";
                return false;
            }
            lock (Gate)
            {
                if (!ReferenceEquals(pending, staged) ||
                    !staged.IsStillCurrentPassive(allowWorldRootTransition: true) ||
                    !candidate.IsStillCurrentPassive(allowWorldRootTransition: false,
                        allowUnpublished: true) ||
                    !binding.IsPassiveCurrent())
                {
                    error = "prepared mixed-stat custody was replaced during activation";
                    return false;
                }
                active = candidate;
                pending = null;
                activated = candidate;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryGetPendingFor(
            CharacterHandleContinuation continuation,
            out MixedCharacterLiveCustody staged)
        {
            staged = pending;
            return staged != null &&
                ReferenceEquals(staged.continuation, continuation) &&
                staged.IsStillCurrentPassive(allowWorldRootTransition: true);
        }

        /// <summary>
        /// Resolves the pending install for the exact restore continuation after
        /// native spawn. Received typed clients first complete their one-time
        /// retained-world handoff; every route then rechecks the same pending
        /// object and the supplied active restore continuation.
        /// </summary>
        internal static bool TryGetPendingFor(
            CharacterHandleContinuation continuation,
            WorldGameObject exactActor, Func<bool> exactRestoreCurrent,
            out MixedCharacterLiveCustody staged)
        {
            staged = pending;
            if (staged == null || continuation == null || exactActor == null ||
                exactRestoreCurrent == null || staged.isActive ||
                !ReferenceEquals(staged.continuation, continuation))
            {
                staged = null;
                return false;
            }

            if (staged.preparation?.RequiresPostSpawnHandoff == true &&
                !staged.preparation.TryCompletePostSpawnHandoff(
                    exactActor, exactRestoreCurrent))
            {
                staged = null;
                return false;
            }

            if (!exactRestoreCurrent() || !ReferenceEquals(pending, staged) ||
                !staged.IsStillCurrentPassive(allowWorldRootTransition: true))
            {
                staged = null;
                return false;
            }
            return true;
        }

        internal static void CaptureForContinuation(
            CharacterHandleContinuation continuation,
            out MixedCharacterLiveCustody pendingSnapshot,
            out MixedCharacterLiveCustody activeSnapshot)
        {
            lock (Gate)
            {
                pendingSnapshot = continuation != null && pending != null &&
                    ReferenceEquals(pending.continuation, continuation)
                        ? pending : null;
                activeSnapshot = continuation != null && active != null &&
                    ReferenceEquals(active.continuation, continuation)
                        ? active : null;
            }
        }

        internal static bool RetireExactForContinuation(
            CharacterHandleContinuation continuation,
            MixedCharacterLiveCustody expectedPending,
            MixedCharacterLiveCustody expectedActive)
        {
            lock (Gate)
            {
                if (continuation == null)
                    return expectedPending == null && expectedActive == null;

                MixedCharacterLiveCustody currentPending = pending != null &&
                    ReferenceEquals(pending.continuation, continuation)
                        ? pending : null;
                MixedCharacterLiveCustody currentActive = active != null &&
                    ReferenceEquals(active.continuation, continuation)
                        ? active : null;
                if (!ReferenceEquals(currentPending, expectedPending) ||
                    !ReferenceEquals(currentActive, expectedActive))
                    return false;

                if (expectedPending != null) pending = null;
                if (expectedActive != null) active = null;
                return true;
            }
        }

        internal static bool TryGetCurrent(
            LivePersonalMutationAuthority authority,
            out MixedCharacterLiveCustody custody,
            out string error)
        {
            custody = null;
            error = "the admitted owner mixed-stat custody is unavailable";
            MixedCharacterLiveCustody candidate = active;
            if (authority == null || candidate == null || !candidate.isActive ||
                !authority.ValidateActive() ||
                !ReferenceEquals(authority.Handle, candidate.handle) ||
                !ReferenceEquals(authority.Player, candidate.actor) ||
                !ReferenceEquals(authority.Save, candidate.save) ||
                !ReferenceEquals(authority.Data, candidate.item) ||
                !ReferenceEquals(authority.Parameters, candidate.parameters) ||
                !authority.IsStillCurrentPassive() ||
                !candidate.IsStillCurrentPassive(allowWorldRootTransition: false) ||
                !ReferenceEquals(active, candidate))
                return false;
            custody = candidate;
            error = string.Empty;
            return true;
        }

        internal static bool TryPublishBuffReplacement(
            MixedCharacterLiveCustody expected,
            List<PlayerBuff> publishedBuffs,
            CampaignMixedStatValues updatedCampaign,
            Func<bool> passiveAuthority,
            out MixedCharacterLiveCustody replacement)
        {
            replacement = null;
            if (expected == null || !expected.isActive || publishedBuffs == null ||
                updatedCampaign == null || passiveAuthority == null ||
                !ReferenceEquals(active, expected) ||
                !ReferenceEquals(expected.save.buffs, publishedBuffs) ||
                !expected.IsStillCurrentPassive(allowWorldRootTransition: false,
                    allowBuffRootReplacement: true) ||
                !passiveAuthority() || !updatedCampaign.IsStillCurrent(false))
                return false;

            var candidate = new MixedCharacterLiveCustody(
                expected.preparation, expected.game, expected.save, expected.item,
                expected.parameters, expected.handle, expected.continuation,
                expected.sessionGeneration, updatedCampaign, expected.ownerResiduals,
                expected.liveLifetimePin, expected.actor, expected.worldRoot,
                publishedBuffs, true);
            lock (Gate)
            {
                if (!ReferenceEquals(active, expected) ||
                    !ReferenceEquals(expected.save.buffs, publishedBuffs) ||
                    !expected.IsStillCurrentPassive(allowWorldRootTransition: false,
                        allowBuffRootReplacement: true) ||
                    !passiveAuthority() ||
                    !candidate.IsStillCurrentPassive(allowWorldRootTransition: false,
                        allowUnpublished: true))
                    return false;
                active = candidate;
                replacement = candidate;
            }
            return true;
        }

        internal static bool TryPublishCampaignReplacement(
            MixedCharacterLiveCustody expected,
            CampaignMixedStatValues updatedCampaign,
            Func<bool> passiveAuthority,
            out MixedCharacterLiveCustody replacement)
        {
            replacement = null;
            if (expected == null || !expected.isActive || updatedCampaign == null ||
                passiveAuthority == null || !ReferenceEquals(active, expected) ||
                !expected.IsStillCurrentPassive(allowWorldRootTransition: false,
                    allowCampaignReplacement: true) ||
                !passiveAuthority() || !updatedCampaign.IsStillCurrent(false))
                return false;
            var candidate = new MixedCharacterLiveCustody(
                expected.preparation, expected.game, expected.save, expected.item,
                expected.parameters, expected.handle, expected.continuation,
                expected.sessionGeneration, updatedCampaign, expected.ownerResiduals,
                expected.liveLifetimePin, expected.actor, expected.worldRoot,
                expected.buffs, true);
            lock (Gate)
            {
                if (!ReferenceEquals(active, expected) ||
                    !expected.IsStillCurrentPassive(allowWorldRootTransition: false,
                        allowCampaignReplacement: true) ||
                    !passiveAuthority() ||
                    !candidate.IsStillCurrentPassive(allowWorldRootTransition: false,
                        allowUnpublished: true))
                    return false;
                active = candidate;
                replacement = candidate;
            }
            return true;
        }

        /// <summary>
        /// The host's technology snapshot installs a new perk membership list.
        /// Everything else about the active custody must still be current; only
        /// its campaign perk capture is taken again from the live save (keeping
        /// the body capacity), as a local perk unlock publishes it. Without this
        /// the custody stays stale for the rest of the session.
        /// </summary>
        internal static bool TryRebindCampaignPerkMembership(
            LivePersonalMutationAuthority authority,
            out MixedCharacterLiveCustody custody,
            out string error)
        {
            custody = null;
            error = "the admitted owner mixed-stat custody is unavailable";
            MixedCharacterLiveCustody candidate = active;
            if (authority == null || candidate == null || !candidate.isActive ||
                !authority.ValidateActive() ||
                !ReferenceEquals(authority.Handle, candidate.handle) ||
                !ReferenceEquals(authority.Player, candidate.actor) ||
                !ReferenceEquals(authority.Save, candidate.save) ||
                !ReferenceEquals(authority.Data, candidate.item) ||
                !ReferenceEquals(authority.Parameters, candidate.parameters) ||
                !authority.IsStillCurrentPassive() ||
                !candidate.IsStillCurrentPassive(allowWorldRootTransition: false,
                    allowCampaignReplacement: true))
                return false;
            if (candidate.campaign.IsStillCurrent(false))
                return TryGetCurrent(authority, out custody, out error);
            if (!PerkBonusProjection.TryCaptureCompleteMembership(candidate.save,
                    out PerkBonusProjection.CampaignPerkMembershipCapture perks,
                    out error) ||
                !CampaignMixedStatValues.TryCreate(perks, candidate.BodyCapacity,
                    out CampaignMixedStatValues updated, out error) ||
                !TryPublishCampaignReplacement(candidate, updated,
                    authority.IsStillCurrentPassive, out _))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the owner mixed-stat custody could not take the new perk membership";
                return false;
            }
            return TryGetCurrent(authority, out custody, out error);
        }

        internal static void RetirePending(CharacterHandleContinuation continuation)
        {
            lock (Gate)
            {
                if (pending != null &&
                    (continuation == null ||
                     ReferenceEquals(pending.continuation, continuation)))
                    pending = null;
                if (active != null &&
                    (continuation == null ||
                     ReferenceEquals(active.continuation, continuation)))
                    active = null;
            }
        }

        /// <summary>
        /// Passive precondition for the one-time typed existing-save host
        /// preparation. It must not retire or replace any mixed-character
        /// owner while introducing the local host's initial install
        /// continuation.
        /// </summary>
        internal static bool IsClearForNativeHostPreparation
        {
            get
            {
                lock (Gate)
                    return pending == null && active == null;
            }
        }

        internal bool IsStillCurrentPassive(
            bool allowWorldRootTransition,
            bool allowUnpublished = false,
            bool allowBuffRootReplacement = false,
            bool allowCampaignReplacement = false)
        {
            try
            {
                if (handle == null || continuation == null || campaign == null ||
                    ownerResiduals == null ||
                    !SteamIdCharacterResolver.IsSessionActive ||
                    SteamIdCharacterResolver.SessionGeneration != sessionGeneration ||
                    !SteamIdCharacterResolver.TryResume(continuation,
                        out SteamIdCharacterHandle resumed, out _) ||
                    !ReferenceEquals(resumed, handle) ||
                    !ReferenceEquals(MainGame.me, game) ||
                    !ReferenceEquals(game?.save, save) ||
                    !ReferenceEquals(GameSaveInventoryField?.GetValue(save), item) ||
                    !ReferenceEquals(ItemParamsField?.GetValue(item), parameters) ||
                    (!allowCampaignReplacement && !campaign.IsStillCurrent(false)))
                    return false;

                if (!isActive && preparation != null &&
                    !preparation.IsCurrentForMixedCustodyPassive)
                    return false;
                if (isActive && (liveLifetimePin == null || !liveLifetimePin()))
                    return false;

                if (!isActive)
                    return ReferenceEquals(worldRoot, game?.world_root) ||
                        (allowWorldRootTransition && ReferenceEquals(pending, this));

                return MainGame.game_started && actor != null &&
                    ReferenceEquals(game.player, actor) &&
                    ReferenceEquals(actor.data, item) &&
                    ReferenceEquals(game.world_root, worldRoot) &&
                    (allowBuffRootReplacement || ReferenceEquals(save.buffs, buffs)) &&
                    (allowUnpublished || ReferenceEquals(active, this));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SameResiduals(
            PersonalMixedStatResiduals left,
            PersonalMixedStatResiduals right)
        {
            if (left == null || right == null ||
                PersonalMixedStatResiduals.Count != 8)
                return false;
            for (int index = 0; index < PersonalMixedStatResiduals.Count; index++)
                if (!MixedCharacterStatComposition.SameFloatBits(
                        left.GetValue(index), right.GetValue(index)))
                    return false;
            return true;
        }
    }
}
