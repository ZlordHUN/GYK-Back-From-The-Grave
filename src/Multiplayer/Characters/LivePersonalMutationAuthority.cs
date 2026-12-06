using System;
using System.Reflection;
using System.Threading;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    internal enum LivePersonalMutationResolution
    {
        Unrelated,
        OfflineOrPreSpawn,
        Authorized,
        Rejected
    }

    /// <summary>
    /// A short-lived proof for primitive writes to the current local live
    /// character. This is deliberately separate from pre-spawn profile install
    /// authority: save projection and freshly prepared characters remain valid
    /// before the ordinary live actor exists.
    /// </summary>
    internal sealed class LivePersonalMutationAuthority
    {
        [ThreadStatic]
        private static LivePersonalMutationAuthority callbackPin;

        private static readonly FieldInfo ItemParamsField =
            typeof(Item).GetField("_params",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private readonly MainGame game;
        private readonly OnlineCoopManager manager;
        private readonly WorldGameObject player;
        private readonly Item data;
        private readonly GameSave save;
        private readonly GameRes parameters;
        private readonly SteamIdCharacterHandle handle;
        private readonly ulong sessionGeneration;
        private readonly bool hadAmbientActor;
        private readonly bool onlineCoopEnabled;

        private LivePersonalMutationAuthority(
            MainGame game,
            OnlineCoopManager manager,
            WorldGameObject player,
            Item data,
            GameSave save,
            GameRes parameters,
            SteamIdCharacterHandle handle,
            ulong sessionGeneration,
            bool hadAmbientActor,
            bool onlineCoopEnabled)
        {
            this.game = game;
            this.manager = manager;
            this.player = player;
            this.data = data;
            this.save = save;
            this.parameters = parameters;
            this.handle = handle;
            this.sessionGeneration = sessionGeneration;
            this.hadAmbientActor = hadAmbientActor;
            this.onlineCoopEnabled = onlineCoopEnabled;
        }

        internal WorldGameObject Player => player;
        internal Item Data => data;
        internal GameSave Save => save;
        internal GameRes Parameters => parameters;
        internal SteamIdCharacterHandle Handle => handle;
        internal bool OnlineCoopEnabled => onlineCoopEnabled;

        internal static LivePersonalMutationResolution TryCreateForGameRes(
            GameRes candidate,
            out LivePersonalMutationAuthority authority,
            out string error)
        {
            authority = null;
            error = string.Empty;
            if (candidate == null || ItemParamsField?.FieldType != typeof(GameRes))
                return LivePersonalMutationResolution.Unrelated;

            MainGame currentGame = MainGame.me;
            WorldGameObject currentPlayer = currentGame?.player;
            Item currentData = currentPlayer?.data;
            GameRes currentParams = ReadParams(currentData);
            if (currentGame == null || currentPlayer == null || currentData == null)
                return LivePersonalMutationResolution.Unrelated;

            bool currentTarget = ReferenceEquals(candidate, currentParams);
            bool pinnedTarget = callbackPin != null &&
                ReferenceEquals(candidate, callbackPin.parameters);
            if (!currentTarget && !pinnedTarget)
                return LivePersonalMutationResolution.Unrelated;
            if (callbackPin != null && (!currentTarget ||
                    !callbackPin.MatchesRoots(currentGame, currentPlayer,
                        currentData, currentGame.save, currentParams)))
            {
                error = "the callback-pinned local actor or parameter root was replaced";
                return LivePersonalMutationResolution.Rejected;
            }

            OnlineCoopManager currentManager = OnlineCoopManager.Instance;
            bool sessionActive = SteamIdCharacterResolver.IsSessionActive;
            bool coopContext = sessionActive ||
                currentManager?.IsOnlineCoopEnabled == true;
            if (!coopContext)
                return LivePersonalMutationResolution.OfflineOrPreSpawn;
            if (!MainGame.game_started || currentManager == null || !sessionActive)
            {
                error = "the live local character session is not ready or admitted";
                return LivePersonalMutationResolution.Rejected;
            }

            return TryCreate(currentGame, currentManager, currentPlayer, currentData,
                currentGame.save, currentParams, out authority, out error);
        }

        internal static LivePersonalMutationResolution TryCreateForLocalPlayer(
            out LivePersonalMutationAuthority authority,
            out string error)
        {
            authority = null;
            error = string.Empty;
            MainGame currentGame = MainGame.me;
            WorldGameObject currentPlayer = currentGame?.player;
            Item currentData = currentPlayer?.data;
            GameRes currentParams = ReadParams(currentData);
            if (currentGame == null || currentPlayer == null || currentData == null ||
                currentParams == null)
                return LivePersonalMutationResolution.Rejected;

            OnlineCoopManager currentManager = OnlineCoopManager.Instance;
            bool sessionActive = SteamIdCharacterResolver.IsSessionActive;
            bool coopContext = sessionActive ||
                currentManager?.IsOnlineCoopEnabled == true;
            if (!coopContext)
                return LivePersonalMutationResolution.OfflineOrPreSpawn;
            if (!MainGame.game_started || currentManager == null || !sessionActive)
            {
                error = "the live local character session is not ready or admitted";
                return LivePersonalMutationResolution.Rejected;
            }

            return TryCreate(currentGame, currentManager, currentPlayer, currentData,
                currentGame.save, currentParams, out authority, out error);
        }

        private static LivePersonalMutationResolution TryCreate(
            MainGame game,
            OnlineCoopManager manager,
            WorldGameObject player,
            Item data,
            GameSave save,
            GameRes parameters,
            out LivePersonalMutationAuthority authority,
            out string error)
        {
            authority = null;
            error = "the live local character admission is unavailable";
            if (game == null || manager == null || player == null || data == null ||
                save == null || parameters == null ||
                !ReferenceEquals(game, MainGame.me) ||
                !ReferenceEquals(game.player, player) ||
                !ReferenceEquals(player.data, data) ||
                !ReferenceEquals(ReadParams(data), parameters) ||
                !ReferenceEquals(game.save, save))
                return LivePersonalMutationResolution.Rejected;

            if (callbackPin != null && !callbackPin.MatchesRoots(
                    game, player, data, save, parameters))
            {
                error = "the callback-pinned local actor or parameter root was replaced";
                return LivePersonalMutationResolution.Rejected;
            }

            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle,
                    out WorldGameObject resolvedPlayer,
                    out CharacterHandleFailure failure) ||
                !ReferenceEquals(resolvedPlayer, player))
            {
                error = "the live local actor is not authenticated (" + failure + ")";
                return LivePersonalMutationResolution.Rejected;
            }

            bool hadAmbientActor = false;
            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle ambient,
                    out CharacterHandleFailure ambientFailure))
            {
                hadAmbientActor = true;
                if (!ReferenceEquals(ambient, handle))
                {
                    error = "a different character actor owns the current call";
                    return LivePersonalMutationResolution.Rejected;
                }
            }
            else if (ambientFailure != CharacterHandleFailure.MissingActorContext)
            {
                error = "the current character actor scope is poisoned or invalid (" +
                    ambientFailure + ")";
                return LivePersonalMutationResolution.Rejected;
            }

            PlayerComponent localComponent = manager.LocalPlayerComponent;
            if (localComponent != null && !ReferenceEquals(localComponent.wgo, player))
            {
                error = "the online session's local player root was replaced";
                return LivePersonalMutationResolution.Rejected;
            }

            var candidate = new LivePersonalMutationAuthority(
                game, manager, player, data, save, parameters, handle,
                SteamIdCharacterResolver.SessionGeneration, hadAmbientActor,
                manager.IsOnlineCoopEnabled);
            if (!candidate.IsStillCurrentPassive())
            {
                error = "the live local actor changed while its admission was captured";
                return LivePersonalMutationResolution.Rejected;
            }
            authority = candidate;
            error = string.Empty;
            return LivePersonalMutationResolution.Authorized;
        }

        /// <summary>
        /// Whether a primitive write to the local player's own personal state may run now. Offline and
        /// pre-spawn play is allowed; otherwise only the live authorized local player, the same proof that
        /// <see cref="TryCreateForLocalPlayer"/> returns, may write the player it names.
        /// </summary>
        internal static bool IsLocalPlayerPersonalWriteAllowed(WorldGameObject player)
        {
            var resolution = TryCreateForLocalPlayer(out LivePersonalMutationAuthority authority, out _);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                return true;
            return resolution == LivePersonalMutationResolution.Authorized &&
                authority != null && ReferenceEquals(authority.Player, player);
        }

        /// <summary>
        /// Run all Steam/session checks before the caller's final passive proof.
        /// No native resolver is called by <see cref="IsStillCurrentPassive"/>.
        /// </summary>
        internal bool ValidateActive()
        {
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle resolvedHandle,
                    out WorldGameObject resolvedPlayer,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resolvedHandle, handle) ||
                !ReferenceEquals(resolvedPlayer, player))
                return false;
            return IsStillCurrentPassive();
        }

        /// <summary>
        /// Callback-free terminal check over the exact actor, session and native
        /// roots captured by the preceding active admission.
        /// </summary>
        internal bool IsStillCurrentPassive()
        {
            try
            {
                if (!IsSameWorldPassive() ||
                    !ReferenceEquals(player.data, data) ||
                    !ReferenceEquals(ReadParams(data), parameters))
                    return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Callback-free proof that this exact live world, session and authenticated actor remain current. Unlike
        /// <see cref="IsStillCurrentPassive"/>, it deliberately does not require the personal data or parameter roots.
        /// </summary>
        internal bool IsSameWorldPassive()
        {
            try
            {
                if (!ReferenceEquals(game, MainGame.me) ||
                    !ReferenceEquals(manager, OnlineCoopManager.Instance) ||
                    manager.IsOnlineCoopEnabled != onlineCoopEnabled ||
                    !MainGame.game_started ||
                    !SteamIdCharacterResolver.IsSessionActive ||
                    SteamIdCharacterResolver.SessionGeneration != sessionGeneration ||
                    !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.player, player))
                    return false;

                PlayerComponent localComponent = manager.LocalPlayerComponent;
                if (localComponent != null && !ReferenceEquals(localComponent.wgo, player))
                    return false;

                if (CharacterActorScope.TryGetCurrent(
                        out SteamIdCharacterHandle ambient,
                        out CharacterHandleFailure failure))
                    return ReferenceEquals(ambient, handle);
                return !hadAmbientActor &&
                    failure == CharacterHandleFailure.MissingActorContext;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal bool TryEnterCallbackScope(
            out CallbackScope scope,
            out string error)
        {
            scope = null;
            error = "the live personal callback scope could not be entered";
            if (!ValidateActive())
                return false;

            LivePersonalMutationAuthority previous = callbackPin;
            if (previous != null && !SameRoots(previous))
            {
                error = "a different callback-pinned actor is already active";
                return false;
            }
            if (!SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out CharacterActorContext context,
                    out CharacterHandleFailure failure) ||
                !context.TryEnter(out CharacterActorScope actorScope, out failure))
            {
                error = "the current local actor scope could not be pinned (" +
                    failure + ")";
                return false;
            }

            callbackPin = this;
            if (!IsStillCurrentPassive())
            {
                callbackPin = previous;
                actorScope.Dispose();
                error = "the local actor changed while its callback pin was entered";
                return false;
            }

            scope = new CallbackScope(this, previous, actorScope);
            error = string.Empty;
            return true;
        }

        private bool SameRoots(LivePersonalMutationAuthority other)
        {
            return other != null &&
                ReferenceEquals(game, other.game) &&
                ReferenceEquals(manager, other.manager) &&
                ReferenceEquals(player, other.player) &&
                ReferenceEquals(data, other.data) &&
                ReferenceEquals(save, other.save) &&
                ReferenceEquals(parameters, other.parameters) &&
                ReferenceEquals(handle, other.handle) &&
                sessionGeneration == other.sessionGeneration &&
                onlineCoopEnabled == other.onlineCoopEnabled;
        }

        private bool MatchesRoots(
            MainGame candidateGame,
            WorldGameObject candidatePlayer,
            Item candidateData,
            GameSave candidateSave,
            GameRes candidateParameters)
        {
            return ReferenceEquals(game, candidateGame) &&
                ReferenceEquals(player, candidatePlayer) &&
                ReferenceEquals(data, candidateData) &&
                ReferenceEquals(save, candidateSave) &&
                ReferenceEquals(parameters, candidateParameters);
        }

        internal sealed class CallbackScope : IDisposable
        {
            private readonly LivePersonalMutationAuthority authority;
            private readonly LivePersonalMutationAuthority previous;
            private CharacterActorScope actorScope;

            internal CallbackScope(
                LivePersonalMutationAuthority authority,
                LivePersonalMutationAuthority previous,
                CharacterActorScope actorScope)
            {
                this.authority = authority;
                this.previous = previous;
                this.actorScope = actorScope;
            }

            public void Dispose()
            {
                CharacterActorScope scope = actorScope;
                if (scope == null) return;
                actorScope = null;
                if (ReferenceEquals(callbackPin, authority))
                    callbackPin = previous;
                scope.Dispose();
            }
        }

        internal static GameRes ReadParams(Item item)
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
    }
}
