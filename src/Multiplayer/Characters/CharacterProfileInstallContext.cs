using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    internal enum PreparedProfileParameterWriteResolution
    {
        NotInScope,
        Authorized,
        Rejected
    }

    internal enum PreparedProfileParameterWriteLane
    {
        Character,
        TransferReset,
        LocalDevice
    }

    /// <summary>
    /// One pre-spawn install, bound to an exact preparation, admission and native
    /// target. A durable Steam-ID handle alone is not permission to resume an
    /// old load after reconnect or after a newer load replaces its target.
    /// </summary>
    internal sealed class CharacterProfileInstallContext
    {
        [ThreadStatic]
        private static CharacterProfileInstallContext activeParameterInstall;
        [ThreadStatic]
        private static PreparedProfileParameterWriteLane activeParameterWriteLane;

        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameSaveInventoryField =
            typeof(GameSave).GetField("_inventory",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private readonly CharacterHandleContinuation continuation;
        private readonly CharacterActorContext actor;
        private readonly MainGame game;
        private readonly GameSave save;
        private readonly Item player;
        private readonly GameRes parameters;
        private readonly ulong sessionGeneration;
        private readonly Func<bool> isCurrentPreparation;
        private readonly Func<bool> isCurrentPreparationPassive;
        private readonly Func<bool> isCurrentLiveLifetimePassive;
        private readonly Func<bool> isCurrentPostSpawnHandoffPassive;
        // 0 = available, 1 = completed, 2 = consumed/refused or in progress.
        private int postSpawnHandoffState;
        private bool invalidated;

        private CharacterProfileInstallContext(
            CharacterHandleContinuation continuation,
            SteamIdCharacterHandle handle,
            CharacterActorContext actor,
            MainGame game,
            GameSave save,
            Item player,
            ulong sessionGeneration,
            Func<bool> isCurrentPreparation,
            Func<bool> isCurrentPreparationPassive,
            Func<bool> isCurrentLiveLifetimePassive,
            Func<bool> isCurrentPostSpawnHandoffPassive)
        {
            this.continuation = continuation;
            Handle = handle;
            this.actor = actor;
            this.game = game;
            this.save = save;
            this.player = player;
            parameters = ReadParams(player);
            this.sessionGeneration = sessionGeneration;
            this.isCurrentPreparation = isCurrentPreparation;
            this.isCurrentPreparationPassive = isCurrentPreparationPassive;
            this.isCurrentLiveLifetimePassive = isCurrentLiveLifetimePassive;
            this.isCurrentPostSpawnHandoffPassive = isCurrentPostSpawnHandoffPassive;
        }

        internal SteamIdCharacterHandle Handle { get; }
        internal CharacterHandleContinuation Continuation => continuation;
        internal MainGame Game => game;
        internal GameSave Save => save;
        internal Item Player => player;
        internal GameRes Parameters => parameters;
        internal ulong SessionGeneration => sessionGeneration;

        internal bool IsStillCurrentPassive =>
            IsPreparedTargetCurrentPassive(requireActorScope: true);
        internal bool IsCurrentAfterScopePassive =>
            IsPreparedTargetCurrentPassive(requireActorScope: false);
        internal bool IsCurrentForMixedCustodyPassive
        {
            get
            {
                if (ReferenceEquals(activeParameterInstall, this))
                    return IsStillCurrentPassive;
                int handoffState = Volatile.Read(ref postSpawnHandoffState);
                return handoffState == 1
                    ? IsLiveLifetimeStillCurrentPassive
                    : handoffState == 2 ? false : IsCurrentAfterScopePassive;
            }
        }
        internal bool RequiresPostSpawnHandoff =>
            isCurrentPostSpawnHandoffPassive != null;
        internal bool HasCompletedPostSpawnHandoff =>
            Volatile.Read(ref postSpawnHandoffState) == 1;
        internal bool IsLiveLifetimeStillCurrentPassive
        {
            get
            {
                try { return isCurrentLiveLifetimePassive != null &&
                    isCurrentLiveLifetimePassive(); }
                catch (Exception) { return false; }
            }
        }
        internal Func<bool> LiveLifetimePassivePin => isCurrentLiveLifetimePassive;

        internal static bool TryCreate(
            CharacterHandleContinuation continuation,
            Func<bool> isCurrentPreparation,
            out CharacterProfileInstallContext context,
            out string error)
        {
            return TryCreate(continuation, isCurrentPreparation,
                isCurrentPreparation, out context, out error);
        }

        internal static bool TryCreate(
            CharacterHandleContinuation continuation,
            Func<bool> isCurrentPreparation,
            Func<bool> isCurrentPreparationPassive,
            out CharacterProfileInstallContext context,
            out string error)
        {
            return TryCreate(continuation, isCurrentPreparation,
                isCurrentPreparationPassive, isCurrentPreparationPassive,
                out context, out error);
        }

        internal static bool TryCreate(
            CharacterHandleContinuation continuation,
            Func<bool> isCurrentPreparation,
            Func<bool> isCurrentPreparationPassive,
            Func<bool> isCurrentLiveLifetimePassive,
            out CharacterProfileInstallContext context,
            out string error)
        {
            return TryCreate(continuation, isCurrentPreparation,
                isCurrentPreparationPassive, isCurrentLiveLifetimePassive,
                null, out context, out error);
        }

        internal static bool TryCreate(
            CharacterHandleContinuation continuation,
            Func<bool> isCurrentPreparation,
            Func<bool> isCurrentPreparationPassive,
            Func<bool> isCurrentLiveLifetimePassive,
            Func<bool> isCurrentPostSpawnHandoffPassive,
            out CharacterProfileInstallContext context,
            out string error)
        {
            context = null;
            error = string.Empty;
            if (activeParameterInstall != null)
            {
                error = "A prepared profile parameter install is already active on this thread.";
                return false;
            }
            if (isCurrentPreparation == null || !isCurrentPreparation())
            {
                error = "The character preparation has been replaced.";
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle handle, out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(handle,
                    out Item target, out failure) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle,
                    out CharacterActorContext actor, out failure))
            {
                error = "The character install admission is unavailable (" + failure + ").";
                return false;
            }
            GameSave save = MainGame.me?.save;
            if (save == null || target.GetParams() == null)
            {
                error = "The character install target is unavailable.";
                return false;
            }
            ulong sessionGeneration = SteamIdCharacterResolver.SessionGeneration;
            var candidate = new CharacterProfileInstallContext(
                continuation, handle, actor, MainGame.me, save, target,
                sessionGeneration, isCurrentPreparation,
                isCurrentPreparationPassive, isCurrentLiveLifetimePassive,
                isCurrentPostSpawnHandoffPassive);
            if (!candidate.IsCurrent(target, save, out error))
                return false;
            if (!candidate.IsPreparedTargetCurrentPassive(requireActorScope: false))
            {
                error = "The character install admission changed during preparation.";
                return false;
            }
            context = candidate;
            return true;
        }

        /// <summary>
        /// Completes the received-client mixed-custody handoff only after the
        /// exact spawned actor owns this installed Item. It does not consult the
        /// short native read-window predicate, which has already closed by this
        /// point; the captured handoff and promoted live-lifetime pins remain
        /// mandatory.
        /// </summary>
        internal bool TryCompletePostSpawnHandoff(
            WorldGameObject exactActor, Func<bool> exactRestoreCurrent)
        {
            if (!RequiresPostSpawnHandoff || exactActor == null ||
                exactRestoreCurrent == null ||
                Interlocked.CompareExchange(ref postSpawnHandoffState, 2, 0) != 0)
                return false;

            try
            {
                if (invalidated || activeParameterInstall != null ||
                    !exactRestoreCurrent() ||
                    !IsLiveLifetimeStillCurrentPassive ||
                    isCurrentPostSpawnHandoffPassive == null ||
                    !isCurrentPostSpawnHandoffPassive() ||
                    !IsPostSpawnHandoffTargetCurrent(exactActor))
                    return false;

                Volatile.Write(ref postSpawnHandoffState, 1);
                return true;
            }
            catch (Exception)
            {
                // A failed or throwing transition stays consumed. A later
                // callback cannot revive this context by restoring its values.
                return false;
            }
        }

        private bool IsPostSpawnHandoffTargetCurrent(WorldGameObject exactActor) =>
            !invalidated && exactActor != null &&
            ReferenceEquals(game, MainGame.me) &&
            ReferenceEquals(game?.save, save) &&
            ReferenceEquals(game?.player, exactActor) &&
            ReferenceEquals(exactActor.data, player) &&
            ReferenceEquals(GameSaveInventoryField?.GetValue(save), player) &&
            ReferenceEquals(ReadParams(player), parameters) &&
            SteamIdCharacterResolver.IsPassivelyCurrent(
                Handle, continuation, sessionGeneration);

        internal bool IsCurrent(Item target, GameSave targetSave, out string error)
        {
            error = string.Empty;
            if (!isCurrentPreparation())
            {
                error = "The character preparation has been replaced.";
                return false;
            }
            if (!ReferenceEquals(save, targetSave) || !ReferenceEquals(player, target) ||
                !ReferenceEquals(save, MainGame.me?.save) ||
                !ReferenceEquals(parameters, player.GetParams()))
            {
                error = "The character install target has been replaced.";
                return false;
            }
            if (!SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle resumed, out CharacterHandleFailure failure) ||
                !ReferenceEquals(resumed, Handle) ||
                !SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(Handle,
                    out Item resolved, out failure) || !ReferenceEquals(resolved, player))
            {
                error = "The character install admission changed (" + failure + ").";
                return false;
            }
            // Native/Steam boundary calls above may run callbacks. Recheck the
            // pinned references and attempt after the last external read.
            if (!isCurrentPreparation() || !ReferenceEquals(save, MainGame.me?.save) ||
                !ReferenceEquals(parameters, player.GetParams()) ||
                !SteamIdCharacterResolver.TryResume(continuation, out resumed, out failure) ||
                !ReferenceEquals(resumed, Handle))
            {
                error = "The character preparation changed during target resolution.";
                return false;
            }
            return true;
        }

        internal bool CanMutate(Item target, GameSave targetSave)
        {
            return IsCurrent(target, targetSave, out _) &&
                CharacterActorScope.IsCurrentActor(Handle);
        }

        internal bool TryEnter(Item target, GameSave targetSave,
            out CharacterActorScope scope, out string error)
        {
            scope = null;
            if (!IsCurrent(target, targetSave, out error))
                return false;
            if (!actor.TryEnter(out CharacterActorScope entered, out CharacterHandleFailure failure))
            {
                error = "The character install actor is unavailable (" + failure + ").";
                return false;
            }
            if (!IsCurrent(target, targetSave, out error))
            {
                entered.Dispose();
                return false;
            }
            scope = entered;
            return true;
        }

        /// <summary>
        /// Enters the exact prepared profile target for ordinary character-owned
        /// parameter setters. Contextual mixed atoms use their typed prepared
        /// publication path and are never authorized by this primitive scope.
        /// </summary>
        internal bool TryEnterPreparedParameterMutation(
            Item target,
            GameSave targetSave,
            out IDisposable scope,
            out string error)
        {
            return TryEnterPreparedParameterMutation(target, targetSave,
                PreparedProfileParameterWriteLane.Character, out scope, out error);
        }

        internal bool TryEnterPreparedParameterMutation(
            Item target,
            GameSave targetSave,
            PreparedProfileParameterWriteLane lane,
            out IDisposable scope,
            out string error)
        {
            scope = null;
            if (activeParameterInstall != null)
            {
                error = "A prepared profile parameter install is already active on this thread.";
                return false;
            }
            if (!TryEnter(target, targetSave,
                    out CharacterActorScope actorScope, out error))
                return false;

            activeParameterInstall = this;
            activeParameterWriteLane = lane;
            if (!IsPreparedTargetCurrentPassive(requireActorScope: true))
            {
                activeParameterInstall = null;
                activeParameterWriteLane = PreparedProfileParameterWriteLane.Character;
                actorScope.Dispose();
                error = "The prepared profile parameter target changed before installation.";
                return false;
            }

            scope = new PreparedParameterMutationScope(
                this, actorScope, lane, Thread.CurrentThread.ManagedThreadId);
            error = string.Empty;
            return true;
        }

        internal static PreparedProfileParameterWriteResolution
            TryAuthorizeParameterWrite(GameRes candidate, string key, float? value,
                bool clearing, bool additive)
        {
            CharacterProfileInstallContext context = activeParameterInstall;
            if (context != null)
            {
                if (ReferenceEquals(candidate, context.parameters))
                {
                    if (!context.IsPreparedTargetCurrentPassive(requireActorScope: true) ||
                        clearing)
                        return PreparedProfileParameterWriteResolution.Rejected;
                    StateOwnershipKind ownership = StateOwnershipPolicy
                        .ClassifyPlayerGameResParameter(key).Ownership;
                    switch (activeParameterWriteLane)
                    {
                        case PreparedProfileParameterWriteLane.Character:
                            return ownership == StateOwnershipKind.Character
                                ? PreparedProfileParameterWriteResolution.Authorized
                                : PreparedProfileParameterWriteResolution.Rejected;
                        case PreparedProfileParameterWriteLane.TransferReset:
                            return !additive && value.HasValue && value.Value == 0f &&
                                PlayerGameResTransferReset.IsApprovedResetKey(key)
                                ? PreparedProfileParameterWriteResolution.Authorized
                                : PreparedProfileParameterWriteResolution.Rejected;
                        case PreparedProfileParameterWriteLane.LocalDevice:
                            return !additive && value.HasValue &&
                                LocalConfigurationGameResStore.IsValidPreparedInstallValue(
                                    key, value.Value)
                                ? PreparedProfileParameterWriteResolution.Authorized
                                : PreparedProfileParameterWriteResolution.Rejected;
                        default:
                            return PreparedProfileParameterWriteResolution.Rejected;
                    }
                }

                // While a profile install is active, neither a replacement
                // saved-player bag nor the live player's distinct bag may borrow
                // its admission. Unrelated scratch bags remain ordinary scratch.
                if (context.IsCurrentLocalCharacterBag(candidate))
                    return PreparedProfileParameterWriteResolution.Rejected;
                return PreparedProfileParameterWriteResolution.NotInScope;
            }

            // In an active coop pre-spawn load, the save's own-player Item is not
            // an ambient live actor. It is writable only inside the exact prepared
            // install above; offline native loading keeps its ordinary route.
            if (IsUnscopedPreSpawnSavePlayerBag(candidate))
                return PreparedProfileParameterWriteResolution.Rejected;
            return PreparedProfileParameterWriteResolution.NotInScope;
        }

        internal static bool IsPlayerInstallTarget(GameRes candidate)
        {
            CharacterProfileInstallContext context = activeParameterInstall;
            if (context != null)
                return context.IsCurrentLocalCharacterBag(candidate);

            if (IsUnscopedPreSpawnSavePlayerBag(candidate))
                return true;

            try
            {
                MainGame currentGame = MainGame.me;
                if (currentGame == null)
                    return false;
                Item saved = GameSaveInventoryField?.GetValue(currentGame.save) as Item;
                return ReferenceEquals(candidate, ReadParams(saved)) ||
                    ReferenceEquals(candidate, ReadParams(currentGame.player?.data));
            }
            catch (Exception)
            {
                // If the roots cannot be read, do not let a vector adapter treat
                // an ambiguous player bag as scratch state.
                return true;
            }
        }

        internal static bool IsActivePreparedLocalDeviceTarget(GameRes candidate)
        {
            CharacterProfileInstallContext context = activeParameterInstall;
            return context != null &&
                activeParameterWriteLane == PreparedProfileParameterWriteLane.LocalDevice &&
                ReferenceEquals(candidate, context.parameters) &&
                context.IsPreparedTargetCurrentPassive(requireActorScope: true);
        }

        internal static PreparedProfileParameterWriteResolution
            TryAuthorizeParameterWrite(GameRes candidate, string key, bool clearing)
            => TryAuthorizeParameterWrite(candidate, key, null, clearing,
                additive: false);

        private bool IsPreparedTargetCurrentPassive(bool requireActorScope)
        {
            if (invalidated)
                return false;

            bool preparationCurrent;
            Item currentSavedPlayer;
            try
            {
                // This is the terminal callback-free pin. Preparation validity
                // is an identity-only captured continuation check supplied by
                // the owner, and native roots are read from their backing fields
                // directly so no logging/native getter can retire the attempt
                // after its cached validity was accepted.
                preparationCurrent = isCurrentPreparationPassive != null &&
                    isCurrentPreparationPassive();
                currentSavedPlayer = GameSaveInventoryField?.GetValue(save) as Item;
            }
            catch (Exception)
            {
                invalidated = true;
                return false;
            }

            bool actorCurrent = true;
            if (requireActorScope)
            {
                actorCurrent = CharacterActorScope.TryGetCurrent(
                        out SteamIdCharacterHandle ambient,
                        out CharacterHandleFailure failure) &&
                    ReferenceEquals(ambient, Handle) &&
                    failure == CharacterHandleFailure.None;
            }

            bool scopeCurrent = requireActorScope
                ? ReferenceEquals(activeParameterInstall, this)
                : activeParameterInstall == null;
            bool current = preparationCurrent && actorCurrent && scopeCurrent &&
                ReferenceEquals(game, MainGame.me) &&
                ReferenceEquals(save, game?.save) &&
                ReferenceEquals(currentSavedPlayer, player) &&
                ReferenceEquals(ReadParams(player), parameters) &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration == sessionGeneration;
            if (!current)
                invalidated = true;
            return current;
        }

        private bool IsCurrentLocalCharacterBag(GameRes candidate)
        {
            try
            {
                if (candidate == null || game == null ||
                    !ReferenceEquals(game, MainGame.me))
                    return false;
                Item saved = GameSaveInventoryField?.GetValue(game.save) as Item;
                Item live = game.player?.data;
                return ReferenceEquals(candidate, ReadParams(saved)) ||
                    ReferenceEquals(candidate, ReadParams(live));
            }
            catch (Exception)
            {
                // An unreadable local root cannot be separated from a replaced
                // character target while a prepared install is active.
                return true;
            }
        }

        private static bool IsUnscopedPreSpawnSavePlayerBag(GameRes candidate)
        {
            if (candidate == null || MainGame.game_started ||
                !SteamIdCharacterResolver.IsSessionActive)
                return false;
            try
            {
                MainGame game = MainGame.me;
                Item savedPlayer = GameSaveInventoryField?.GetValue(game?.save) as Item;
                return game != null && ReferenceEquals(game, MainGame.me) &&
                    ReferenceEquals(candidate, ReadParams(savedPlayer));
            }
            catch (Exception)
            {
                // Fail closed for the ambiguous prepared save-player target.
                return true;
            }
        }

        private static GameRes ReadParams(Item item)
        {
            try
            {
                return ItemParamsField?.GetValue(item) as GameRes;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class PreparedParameterMutationScope : IDisposable
        {
            private readonly CharacterProfileInstallContext context;
            private readonly int ownerThreadId;
            private readonly PreparedProfileParameterWriteLane lane;
            private CharacterActorScope actorScope;

            internal PreparedParameterMutationScope(
                CharacterProfileInstallContext context,
                CharacterActorScope actorScope,
                PreparedProfileParameterWriteLane lane,
                int ownerThreadId)
            {
                this.context = context;
                this.actorScope = actorScope;
                this.lane = lane;
                this.ownerThreadId = ownerThreadId;
            }

            public void Dispose()
            {
                if (Thread.CurrentThread.ManagedThreadId != ownerThreadId ||
                    !ReferenceEquals(activeParameterInstall, context))
                    return;
                activeParameterInstall = null;
                if (activeParameterWriteLane == lane)
                    activeParameterWriteLane = PreparedProfileParameterWriteLane.Character;
                CharacterActorScope current = actorScope;
                actorScope = null;
                current?.Dispose();
            }
        }
    }
}
