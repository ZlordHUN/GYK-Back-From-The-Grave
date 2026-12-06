using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class PlayerParamSyncPatches
    {
        internal enum PrimitiveTargetKind
        {
            Unrelated,
            PreparedInstall,
            OfflineLocalPlayer,
            OnlineLivePlayer
        }

        internal sealed class PrimitiveMutationState
        {
            internal PrimitiveTargetKind Kind;
            internal GameRes Parameters;
            internal LivePersonalMutationAuthority Authority;
            internal MainGame Game;
            internal WorldGameObject Player;
            internal Item Data;
            internal GameSave Save;
            internal bool HadCampaignParameters;
            internal bool RequiresHostSimulation;
            internal GraveyardKeeperCoop.Network.OnlineCoopManager HostManager;
            internal HostCampaignCheckpointWritePermit HostCheckpointWrite;
            internal LivePersonalMutationAuthority.CallbackScope CallbackScope;
            internal RelationshipWriteReceipt RelationshipWrite;
        }

        internal sealed class MorgueCountRepairPrimitiveWritePermitScope : IDisposable
        {
            private readonly GameRes parameters;
            private readonly string key;
            private readonly int expectedOldCount;
            private readonly int desiredCount;
            private readonly Func<bool> isCurrent;
            private bool claimed;
            private bool disposed;

            internal MorgueCountRepairPrimitiveWritePermitScope(
                GameRes parameters,
                string key,
                int expectedOldCount,
                int desiredCount,
                Func<bool> isCurrent)
            {
                this.parameters = parameters;
                this.key = key;
                this.expectedOldCount = expectedOldCount;
                this.desiredCount = desiredCount;
                this.isCurrent = isCurrent;
            }

            internal bool MatchesPrimitive(
                GameRes candidate,
                string key,
                float value)
            {
                return !disposed &&
                    ReferenceEquals(candidate, parameters) &&
                    string.Equals(key, this.key, StringComparison.Ordinal) &&
                    value == desiredCount - expectedOldCount;
            }

            internal bool TryClaimPrimitive()
            {
                if (disposed || claimed ||
                    !ReferenceEquals(currentMorgueCountRepairPermit, this))
                {
                    return false;
                }

                claimed = true;
                return true;
            }

            internal bool IsCurrentAfterCallbackChecks(
                GameRes candidate,
                string key,
                float value)
            {
                if (!claimed || !MatchesPrimitive(candidate, key, value) ||
                    !ReferenceEquals(currentMorgueCountRepairPermit, this))
                {
                    return false;
                }

                // The actual primitive prefix has completed its callback-
                // capable Steam/admission checks. The caller's predicate reads
                // the raw parameter vector and checks the exact passive roots.
                try
                {
                    return isCurrent != null && isCurrent();
                }
                catch (Exception)
                {
                    return false;
                }
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                if (ReferenceEquals(currentMorgueCountRepairPermit, this))
                    currentMorgueCountRepairPermit = null;
            }
        }

        internal sealed class PlayerWrapperMutationState
        {
            internal PlayerWrapperMutationState Parent;
            internal PrimitiveTargetKind Kind;
            internal WorldGameObject Receiver;
            internal MainGame Game;
            internal WorldGameObject Player;
            internal Item Data;
            internal GameSave Save;
            internal GameRes Parameters;
            internal LivePersonalMutationAuthority Authority;
            internal LivePersonalMutationAuthority.CallbackScope CallbackScope;
            internal bool OriginalRan;
            internal bool PostfixSeen;
            internal bool Failed;
            internal bool Finalized;
            internal bool LocalConfigurationClear;
            internal readonly HashSet<string> LocalConfigurationKeys =
                new HashSet<string>(StringComparer.Ordinal);
            internal bool CampaignMutation;
            internal readonly HashSet<string> RelationshipKeys =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        internal sealed class RelationshipWriteReceipt
        {
            internal RelationshipWriteReceipt Parent;
            internal LivePersonalMutationAuthority Authority;
            internal GameRes Parameters;
            internal string Key;
            internal string OtherKey;
            internal float Value;
            internal bool OriginalRan;
        }

        private static int lastRelationshipNotificationFrame = -1;
        private static string lastRelationshipNotificationKey;
        private static float lastRelationshipNotificationValue;
        private static int relationshipReconciliationDepth;
        [ThreadStatic]
        private static PlayerWrapperMutationState currentWrapperMutation;
        [ThreadStatic]
        private static RelationshipWriteReceipt currentRelationshipWrite;
        [ThreadStatic]
        private static HostCampaignCheckpointWritePermit currentHostCampaignCheckpointWrite;
        [ThreadStatic]
        private static MorgueCountRepairPrimitiveWritePermitScope currentMorgueCountRepairPermit;

        internal static MorgueCountRepairPrimitiveWritePermitScope
            CurrentMorgueCountRepairPrimitiveWritePermit =>
                currentMorgueCountRepairPermit;

        /// <summary>
        /// Admission captured when an authenticated host checkpoint is received.
        /// It binds subsequent host-simulation writes to that exact host session
        /// and the local actor/parameter roots that were current at receive time.
        /// The ordinary live-player authority still revalidates the local actor
        /// immediately before each native write.
        /// </summary>
        internal sealed class HostCampaignCheckpointAdmission
        {
            private readonly ulong authenticatedHostSteamId;
            private readonly OnlineCoopManager online;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding session;
            private readonly MainGame game;
            private readonly WorldGameObject player;
            private readonly Item data;
            private readonly GameSave save;
            private readonly GameRes parameters;

            private HostCampaignCheckpointAdmission(
                ulong authenticatedHostSteamId,
                OnlineCoopManager online,
                SteamP2PManager transport,
                ActorOperationSessionBinding session,
                MainGame game,
                WorldGameObject player,
                Item data,
                GameSave save,
                GameRes parameters)
            {
                this.authenticatedHostSteamId = authenticatedHostSteamId;
                this.online = online;
                this.transport = transport;
                this.session = session;
                this.game = game;
                this.player = player;
                this.data = data;
                this.save = save;
                this.parameters = parameters;
            }

            internal static bool TryCapture(
                ulong authenticatedHostSteamId,
                OnlineCoopManager online,
                out HostCampaignCheckpointAdmission admission)
            {
                admission = null;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (authenticatedHostSteamId == 0UL || online == null ||
                    !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                    !online.IsOnlineCoopEnabled || online.IsHost ||
                    transport == null ||
                    !transport.TryGetStateReceiverSession(
                        out ActorOperationSessionBinding session))
                {
                    return false;
                }

                MainGame game = MainGame.me;
                WorldGameObject player = game?.player;
                Item data = player?.data;
                GameSave save = game?.save;
                GameRes parameters = data?.GetParams();
                if (!MainGame.game_started || game == null || player == null ||
                    data == null || save == null || parameters == null ||
                    session.Role != ActorOperationSessionRole.Client ||
                    session.HostSteamId != authenticatedHostSteamId ||
                    session.LocalActorSteamId == authenticatedHostSteamId)
                {
                    return false;
                }

                var candidate = new HostCampaignCheckpointAdmission(
                    authenticatedHostSteamId, online, transport, session,
                    game, player, data, save, parameters);
                if (!candidate.IsCurrent(parameters))
                    return false;
                admission = candidate;
                return true;
            }

            internal bool IsCurrent(GameRes destination = null)
            {
                try
                {
                    return (destination == null ||
                            ReferenceEquals(destination, parameters)) &&
                        ReferenceEquals(online, OnlineCoopManager.Instance) &&
                        online.IsOnlineCoopEnabled && !online.IsHost &&
                        ReferenceEquals(transport, SteamP2PManager.Instance) &&
                        session != null &&
                        session.Role == ActorOperationSessionRole.Client &&
                        session.HostSteamId == authenticatedHostSteamId &&
                        session.LocalActorSteamId != authenticatedHostSteamId &&
                        transport.IsStateReceiverSessionBound(session) &&
                        MainGame.game_started &&
                        ReferenceEquals(game, MainGame.me) &&
                        ReferenceEquals(game?.player, player) &&
                        ReferenceEquals(player?.data, data) &&
                        ReferenceEquals(game?.save, save) &&
                        ReferenceEquals(data?.GetParams(), parameters);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool TryEnterParameterSet(
                GameRes destination,
                string key,
                float value,
                out IDisposable scope)
            {
                scope = null;
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(
                        StateOwnershipPolicy
                            .CanonicalizePlayerGameResParameterKey(key));
                if (rule.Mutation != StateMutationRule.CampaignHostSimulation ||
                    destination == null || string.IsNullOrEmpty(key) ||
                    !StateOwnershipPolicy.IsFiniteReplicatedValue(value) ||
                    currentHostCampaignCheckpointWrite != null ||
                    !IsCurrent(destination))
                {
                    return false;
                }

                var permit = new HostCampaignCheckpointWritePermit(
                    this, destination, key, value);
                currentHostCampaignCheckpointWrite = permit;
                if (!IsCurrent(destination))
                {
                    currentHostCampaignCheckpointWrite = null;
                    return false;
                }

                scope = permit;
                return true;
            }
        }

        /// <summary>
        /// One-use permission for exactly one Set on the admitted local GameRes.
        /// A reentrant different key, value, Add, Clear, target, or retired session
        /// cannot consume this permission.
        /// </summary>
        internal sealed class HostCampaignCheckpointWritePermit : IDisposable
        {
            private readonly HostCampaignCheckpointAdmission admission;
            private readonly GameRes parameters;
            private readonly string key;
            private readonly float value;
            private bool claimed;
            private bool disposed;
            private bool completed;

            internal HostCampaignCheckpointWritePermit(
                HostCampaignCheckpointAdmission admission,
                GameRes parameters,
                string key,
                float value)
            {
                this.admission = admission;
                this.parameters = parameters;
                this.key = key;
                this.value = value;
            }

            internal bool TryClaim(
                GameRes candidate,
                string candidateKey,
                float? candidateValue,
                bool clearing,
                bool additive)
            {
                if (disposed || claimed || clearing || additive ||
                    !ReferenceEquals(candidate, parameters) ||
                    !string.Equals(candidateKey, key, StringComparison.Ordinal) ||
                    !candidateValue.HasValue ||
                    !SameFloatBits(candidateValue.Value, value))
                {
                    return false;
                }

                claimed = true;
                return true;
            }

            internal bool IsCurrent => !disposed && claimed &&
                ReferenceEquals(currentHostCampaignCheckpointWrite, this) &&
                admission.IsCurrent(parameters);

            internal bool Completed => completed;

            internal void MarkSuccessfulMutation()
            {
                if (IsCurrent)
                    completed = true;
            }

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;
                if (ReferenceEquals(currentHostCampaignCheckpointWrite, this))
                    currentHostCampaignCheckpointWrite = null;
            }
        }

        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo GameResHpField = GetScalarField("_hp");
        private static readonly FieldInfo GameResProgressField = GetScalarField("_progress");
        private static readonly FieldInfo GameResMoneyField = GetScalarField("_money");
        private static readonly FieldInfo GameResDurabilityField = GetScalarField("_durability");

        private static void MarkDirty(
            string paramName,
            Func<bool> isStillCurrent = null,
            PrimitiveMutationState primitiveState = null)
        {
            if (isStillCurrent != null && !isStillCurrent())
                return;
            StateOwnershipRule rule =
                StateOwnershipPolicy.ClassifyPlayerGameResParameter(paramName);
            if (rule.Ownership != StateOwnershipKind.Campaign)
                return;

            bool isRelationship = IsRelationshipParameter(paramName);
            if (isRelationship && !PrepareRelationshipMutation(
                    paramName,
                    isStillCurrent,
                    primitiveState?.Player,
                    primitiveState?.Parameters,
                    primitiveState?.Save,
                    primitiveState?.Authority))
                return;

            if (isStillCurrent != null && !isStillCurrent())
                return;
            PublishChangedCampaignSnapshot(
                force: isRelationship,
                isStillCurrent: isStillCurrent);
        }

        private static void PublishChangedCampaignSnapshot(
            bool force = false,
            Func<bool> isStillCurrent = null)
        {
            if (isStillCurrent != null && !isStillCurrent())
                return;
            var parity = GraveyardKeeperCoop.Multiplayer.PlayerParitySync.Instance;
            parity?.NotifyLocalCampaignMutation();
            if (isStillCurrent != null && !isStillCurrent())
                return;
            parity?.SendLocalSnapshot(force);
        }

        private static bool ContainsCampaignParameter(GameRes gameRes)
        {
            if (gameRes?.Types == null)
                return false;

            for (int i = 0; i < gameRes.Types.Count; i++)
            {
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(gameRes.Types[i]);
                if (rule.Ownership == StateOwnershipKind.Campaign)
                    return true;
            }

            return false;
        }

        private static PlayerWrapperMutationState BeginLocalPlayerWrapperMutation(
            WorldGameObject instance)
        {
            var state = new PlayerWrapperMutationState
            {
                Parent = currentWrapperMutation,
                Receiver = instance
            };

            if (instance != null &&
                TryResolveLocalPlayerProjection(instance, out WorldGameObject player))
            {
                MainGame game = MainGame.me;
                Item data = player?.data;
                GameSave save = game?.save;
                GameRes parameters = data?.GetParams();
                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForGameRes(
                        parameters,
                        out LivePersonalMutationAuthority authority,
                        out _);

                LivePersonalMutationAuthority.CallbackScope callbackScope = null;
                if (resolution == LivePersonalMutationResolution.Authorized &&
                    authority != null && authority.TryEnterCallbackScope(
                        out callbackScope, out _))
                {
                    if (authority.IsStillCurrentPassive())
                    {
                        state.Kind = PrimitiveTargetKind.OnlineLivePlayer;
                        state.Game = game;
                        state.Player = player;
                        state.Data = data;
                        state.Save = save;
                        state.Parameters = parameters;
                        state.Authority = authority;
                        state.CallbackScope = callbackScope;
                        callbackScope = null;
                    }
                    callbackScope?.Dispose();
                }
                else if (resolution ==
                         LivePersonalMutationResolution.OfflineOrPreSpawn &&
                         ReferenceEquals(game, MainGame.me) &&
                         ReferenceEquals(game?.player, player) &&
                         ReferenceEquals(player?.data, data) &&
                         ReferenceEquals(game?.save, save) &&
                         ReferenceEquals(data?.GetParams(), parameters))
                {
                    state.Kind = PrimitiveTargetKind.OfflineLocalPlayer;
                    state.Game = game;
                    state.Player = player;
                    state.Data = data;
                    state.Save = save;
                    state.Parameters = parameters;
                }
            }

            // Keep an explicit frame even for unrelated targets so reentrant
            // scratch/NPC work cannot be attributed to an enclosing player call.
            currentWrapperMutation = state;
            return state;
        }

        private static bool IsWrapperMutationCurrent(
            PlayerWrapperMutationState state)
        {
            if (state == null || state.Kind == PrimitiveTargetKind.Unrelated ||
                state.Kind == PrimitiveTargetKind.PreparedInstall ||
                state.Game == null || state.Player == null || state.Data == null ||
                state.Save == null || state.Parameters == null ||
                !ReferenceEquals(state.Game, MainGame.me) ||
                !ReferenceEquals(state.Game?.player, state.Player) ||
                !ReferenceEquals(state.Player?.data, state.Data) ||
                !ReferenceEquals(state.Game?.save, state.Save) ||
                !ReferenceEquals(state.Data?.GetParams(), state.Parameters))
                return false;

            return state.Kind == PrimitiveTargetKind.OnlineLivePlayer
                ? state.Authority != null && state.Authority.IsStillCurrentPassive()
                : !IsSyncEnabled() && !SteamIdCharacterResolver.IsSessionActive;
        }

        private static bool SameWrapperRoots(
            PlayerWrapperMutationState left,
            PlayerWrapperMutationState right)
        {
            if (left == null || right == null ||
                !ReferenceEquals(left.Game, right.Game) ||
                !ReferenceEquals(left.Player, right.Player) ||
                !ReferenceEquals(left.Data, right.Data) ||
                !ReferenceEquals(left.Save, right.Save) ||
                !ReferenceEquals(left.Parameters, right.Parameters))
                return false;

            if (left.Kind == PrimitiveTargetKind.OfflineLocalPlayer ||
                right.Kind == PrimitiveTargetKind.OfflineLocalPlayer)
            {
                return left.Kind == PrimitiveTargetKind.OfflineLocalPlayer &&
                    right.Kind == PrimitiveTargetKind.OfflineLocalPlayer &&
                    left.Authority == null && right.Authority == null &&
                    !IsSyncEnabled() &&
                    !SteamIdCharacterResolver.IsSessionActive;
            }

            return left.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                right.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                left.Authority != null && right.Authority != null &&
                ReferenceEquals(left.Authority.Handle, right.Authority.Handle);
        }

        private static void RecordWrappedPrimitiveMutation(
            GameRes parameters,
            string key,
            bool clear,
            PrimitiveMutationState primitiveState)
        {
            PlayerWrapperMutationState wrapper = currentWrapperMutation;
            if (wrapper == null || wrapper.Kind == PrimitiveTargetKind.Unrelated ||
                !ReferenceEquals(parameters, wrapper.Parameters) ||
                !IsWrapperMutationCurrent(wrapper))
                return;

            if (wrapper.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                (primitiveState?.Authority == null ||
                 !primitiveState.Authority.IsStillCurrentPassive() ||
                 !ReferenceEquals(primitiveState.Authority.Player, wrapper.Player) ||
                 !ReferenceEquals(primitiveState.Authority.Data, wrapper.Data) ||
                 !ReferenceEquals(primitiveState.Authority.Save, wrapper.Save) ||
                 !ReferenceEquals(primitiveState.Authority.Parameters, wrapper.Parameters) ||
                 !ReferenceEquals(primitiveState.Authority.Handle, wrapper.Authority.Handle)))
                return;

            if (clear)
            {
                wrapper.LocalConfigurationClear = true;
                return;
            }

            StateOwnershipRule rule = StateOwnershipPolicy
                .ClassifyPlayerGameResParameter(key);
            if (rule.Ownership == StateOwnershipKind.LocalConfiguration)
            {
                wrapper.LocalConfigurationKeys.Add(
                    StateOwnershipPolicy
                        .CanonicalizePlayerGameResParameterKey(key));
                return;
            }
            if (rule.Ownership != StateOwnershipKind.Campaign)
                return;
            if (IsRelationshipParameter(key))
            {
                wrapper.RelationshipKeys.Add(
                    StateOwnershipPolicy
                        .CanonicalizePlayerGameResParameterKey(key));
            }
            else
            {
                wrapper.CampaignMutation = true;
            }
        }

        private static void EndLocalPlayerWrapperMutation(
            PlayerWrapperMutationState state,
            bool failed)
        {
            if (state == null || state.Finalized)
                return;
            state.Finalized = true;
            state.Failed |= failed;

            bool wasTop = ReferenceEquals(currentWrapperMutation, state);
            if (wasTop)
                currentWrapperMutation = state.Parent;
            else
                state.Failed = true;

            try
            {
                bool succeeded = wasTop && !state.Failed &&
                    state.PostfixSeen && state.OriginalRan &&
                    IsWrapperMutationCurrent(state);
                if (!succeeded)
                    return;

                if (state.Parent != null)
                {
                    if (!SameWrapperRoots(state, state.Parent) ||
                        !IsWrapperMutationCurrent(state.Parent))
                        return;
                    state.Parent.LocalConfigurationClear |=
                        state.LocalConfigurationClear;
                    foreach (string key in state.LocalConfigurationKeys)
                        state.Parent.LocalConfigurationKeys.Add(key);
                    state.Parent.CampaignMutation |= state.CampaignMutation;
                    foreach (string key in state.RelationshipKeys)
                        state.Parent.RelationshipKeys.Add(key);
                    return;
                }

                Func<bool> isStillCurrent = () => IsWrapperMutationCurrent(state);
                if ((state.LocalConfigurationClear ||
                     state.LocalConfigurationKeys.Count > 0) &&
                    state.Parameters != null && isStillCurrent())
                {
                    GraveyardKeeperCoop.Multiplayer.LocalConfigurationGameResStore
                        .CaptureMutationBatch(state.Parameters,
                            state.LocalConfigurationKeys,
                            state.LocalConfigurationClear, isStillCurrent);
                }

                if (!IsSyncEnabled() || !isStillCurrent())
                    return;

                bool shouldPublish = state.CampaignMutation;
                bool force = false;
                string[] relationshipKeys =
                    new List<string>(state.RelationshipKeys).ToArray();
                for (int i = 0; i < relationshipKeys.Length; i++)
                {
                    if (!isStillCurrent())
                        return;
                    if (PrepareRelationshipMutation(
                            relationshipKeys[i], isStillCurrent,
                            state.Player, state.Parameters, state.Save,
                            state.Authority))
                    {
                        shouldPublish = true;
                        force = true;
                    }
                }

                if (shouldPublish && isStillCurrent())
                    PublishChangedCampaignSnapshot(force, isStillCurrent);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParamSync] Failed to finalize a local player " +
                    "parameter transaction: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message));
            }
            finally
            {
                state.CallbackScope?.Dispose();
                state.CallbackScope = null;
            }
        }

        private static bool IsRelationshipParameter(string paramName)
        {
            return !string.IsNullOrEmpty(paramName) &&
                   paramName.StartsWith(
                       StateOwnershipPolicy.RelationshipParameterPrefix,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool PrepareRelationshipMutation(
            string paramName,
            Func<bool> isStillCurrent = null,
            WorldGameObject pinnedPlayer = null,
            GameRes pinnedParameters = null,
            GameSave pinnedSave = null,
            LivePersonalMutationAuthority pinnedAuthority = null)
        {
            if (!IsRelationshipParameter(paramName))
                return false;

            LivePersonalMutationAuthority authority = pinnedAuthority;
            WorldGameObject player = pinnedPlayer;
            if (player == null && !TryResolveLocalPlayerProjection(out player))
                return false;
            GameRes playerParams = pinnedParameters ?? player?.data?.GetParams();
            if (playerParams == null)
                return false;

            if (authority == null)
            {
                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForGameRes(
                        playerParams, out authority, out _);
                if (resolution != LivePersonalMutationResolution.Authorized ||
                    authority == null)
                    return false;
            }

            LivePersonalMutationAuthority.CallbackScope callbackScope;
            if (!authority.TryEnterCallbackScope(out callbackScope, out _))
                return false;
            try
            {
                Func<bool> stillCurrent = () =>
                    (isStillCurrent == null || isStillCurrent()) &&
                    authority.IsStillCurrentPassive() &&
                    ReferenceEquals(player?.data, authority.Data) &&
                    ReferenceEquals(playerParams, authority.Parameters) &&
                    (pinnedSave == null || ReferenceEquals(pinnedSave, authority.Save));
                if (!stillCurrent())
                    return false;

                relationshipReconciliationDepth++;
                try
                {
                    ReconcileRelationshipAlias(
                        paramName,
                        player,
                        playerParams,
                        pinnedSave ?? authority.Save,
                        stillCurrent,
                        authority);
                }
                finally
                {
                    relationshipReconciliationDepth--;
                }

                if (!stillCurrent() ||
                    !TryReadRawGameResValue(playerParams, paramName, out float value) ||
                    !stillCurrent())
                    return false;
                int frame = UnityEngine.Time.frameCount;
                if (lastRelationshipNotificationFrame == frame &&
                    string.Equals(
                        lastRelationshipNotificationKey,
                        paramName,
                        StringComparison.OrdinalIgnoreCase) &&
                    lastRelationshipNotificationValue == value)
                {
                    return false;
                }

                lastRelationshipNotificationFrame = frame;
                lastRelationshipNotificationKey = paramName;
                lastRelationshipNotificationValue = value;
                CoopMod.Logger.LogInfo(
                    $"[PlayerParamSync] Local shared relationship changed {paramName}={value:F0}; sending immediately");
                return true;
            }
            finally
            {
                callbackScope.Dispose();
            }
        }

        private static void ReconcileRelationshipAlias(
            string changedKey,
            WorldGameObject pinnedPlayer = null,
            GameRes pinnedParameters = null,
            GameSave pinnedSave = null,
            Func<bool> isStillCurrent = null,
            LivePersonalMutationAuthority authority = null)
        {
            const string prefix = "_rel_";
            if (string.IsNullOrEmpty(changedKey) ||
                !changedKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            WorldGameObject player = pinnedPlayer;
            if (player == null &&
                !TryResolveLocalPlayerProjection(out player))
                return;
            if (isStillCurrent != null && !isStillCurrent())
                return;
            GameRes playerParams = pinnedParameters ?? player?.data?.GetParams();
            if (playerParams == null)
                return;
            if (isStillCurrent != null && !isStillCurrent())
                return;

            string changedId = changedKey.Substring(prefix.Length);
            string changedDisplayedKey = GetDisplayedRelationshipKey(changedId);
            if (isStillCurrent != null && !isStillCurrent())
                return;
            ReconcileRelationshipKeys(
                playerParams,
                changedKey,
                changedDisplayedKey,
                authority,
                isStillCurrent);
            if (isStillCurrent != null && !isStillCurrent())
                return;

            var knownNpcs = (pinnedSave ?? MainGame.me?.save)
                ?.known_npcs?.npcs;
            if (knownNpcs == null)
                return;

            for (int i = 0; i < knownNpcs.Count; i++)
            {
                KnownNPC npc = knownNpcs[i];
                if (npc == null || string.IsNullOrEmpty(npc.npc_id))
                    continue;

                string rawKey = prefix + npc.npc_id;
                string displayedKey = GetDisplayedRelationshipKey(npc.npc_id);
                if (isStillCurrent != null && !isStillCurrent())
                    return;
                if (string.Equals(changedKey, rawKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(changedKey, displayedKey, StringComparison.OrdinalIgnoreCase))
                {
                    ReconcileRelationshipKeys(
                        playerParams, rawKey, displayedKey,
                        authority, isStillCurrent);
                    if (isStillCurrent != null && !isStillCurrent())
                        return;
                }
            }
        }

        private static void ReconcileKnownNpcRelationship(KnownNPC npc)
        {
            if (npc == null || string.IsNullOrEmpty(npc.npc_id))
                return;

            TryResolveLocalPlayerProjection(out WorldGameObject player);
            GameRes playerParams = player?.data?.GetParams();
            if (playerParams == null)
                return;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForGameRes(
                    playerParams, out LivePersonalMutationAuthority authority,
                    out _);
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope callbackScope,
                    out _))
                return;

            try
            {
                string rawKey = "_rel_" + npc.npc_id;
                string displayedKey = GetDisplayedRelationshipKey(npc.npc_id);
                if (!authority.IsStillCurrentPassive())
                    return;
                bool changed = ReconcileRelationshipKeys(
                    playerParams, rawKey, displayedKey, authority,
                    authority.IsStillCurrentPassive);
                if (changed && authority.IsStillCurrentPassive())
                {
                    var primitiveState = new PrimitiveMutationState
                    {
                        Kind = PrimitiveTargetKind.OnlineLivePlayer,
                        Parameters = playerParams,
                        Authority = authority,
                        Game = MainGame.me,
                        Player = authority.Player,
                        Data = authority.Data,
                        Save = authority.Save
                    };
                    MarkDirty(rawKey, authority.IsStillCurrentPassive, primitiveState);
                }
            }
            finally
            {
                callbackScope.Dispose();
            }
        }

        private static string GetDisplayedRelationshipKey(string npcId)
        {
            ObjectDefinition definition =
                GameBalance.me?.GetDataOrNull<ObjectDefinition>(npcId);
            string displayedId = definition != null &&
                                 !string.IsNullOrEmpty(definition.npc_alias)
                ? definition.npc_alias
                : npcId;
            return "_rel_" + displayedId;
        }

        private static bool ReconcileRelationshipKeys(
            GameRes playerParams,
            string firstKey,
            string secondKey,
            LivePersonalMutationAuthority authority,
            Func<bool> isStillCurrent)
        {
            if (playerParams == null || authority == null ||
                string.IsNullOrEmpty(firstKey) ||
                string.IsNullOrEmpty(secondKey) ||
                string.Equals(firstKey, secondKey, StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(playerParams, authority.Parameters) ||
                !authority.IsStillCurrentPassive() ||
                (isStillCurrent != null && !isStillCurrent()))
            {
                return false;
            }

            playerParams.Get(firstKey, 0f);
            if (!authority.IsStillCurrentPassive() ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;
            playerParams.Get(secondKey, 0f);
            if (!authority.IsStillCurrentPassive() ||
                (isStillCurrent != null && !isStillCurrent()) ||
                !TryReadRawGameResValue(playerParams, firstKey, out float first) ||
                !TryReadRawGameResValue(playerParams, secondKey, out float second))
                return false;

            bool changed = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                float canonical = Math.Max(first, second);
                if (!StateOwnershipPolicy.IsFiniteReplicatedValue(canonical) ||
                    !authority.IsStillCurrentPassive() ||
                    (isStillCurrent != null && !isStillCurrent()))
                    return false;

                if (first != canonical)
                {
                    if (!WriteRelationshipAlias(
                            playerParams, firstKey, secondKey, canonical,
                            authority, isStillCurrent))
                        return false;
                    changed = true;
                }
                if (!TryReadRawGameResValue(playerParams, firstKey, out first) ||
                    !TryReadRawGameResValue(playerParams, secondKey, out second))
                    return false;
                canonical = Math.Max(first, second);
                if (second != canonical)
                {
                    if (!WriteRelationshipAlias(
                            playerParams, secondKey, firstKey, canonical,
                            authority, isStillCurrent))
                        return false;
                    changed = true;
                }
                if (!TryReadRawGameResValue(playerParams, firstKey, out first) ||
                    !TryReadRawGameResValue(playerParams, secondKey, out second))
                    return false;
                if (first == second)
                    break;
            }

            if (changed && first == second && authority.IsStillCurrentPassive() &&
                (isStillCurrent == null || isStillCurrent()))
            {
                CoopMod.Logger.LogInfo(
                    $"[PlayerParamSync] Reconciled relationship aliases " +
                    $"{firstKey}={first:F0}, {secondKey}={second:F0}");
                return true;
            }
            return false;
        }

        private static bool WriteRelationshipAlias(
            GameRes playerParams,
            string targetKey,
            string otherKey,
            float value,
            LivePersonalMutationAuthority authority,
            Func<bool> isStillCurrent)
        {
            if (!authority.IsStillCurrentPassive() ||
                (isStillCurrent != null && !isStillCurrent()))
                return false;
            if (!TryReadRawGameResValue(
                    playerParams, targetKey, out float before))
                return false;
            if (before == value)
                return true;

            var receipt = new RelationshipWriteReceipt
            {
                Parent = currentRelationshipWrite,
                Authority = authority,
                Parameters = playerParams,
                Key = targetKey,
                OtherKey = otherKey,
                Value = value
            };
            currentRelationshipWrite = receipt;
            try
            {
                if (!authority.IsStillCurrentPassive() ||
                    (isStillCurrent != null && !isStillCurrent()))
                    return false;
                playerParams.Set(targetKey, value);
            }
            finally
            {
                currentRelationshipWrite = receipt.Parent;
            }

            return receipt.OriginalRan &&
                authority.IsStillCurrentPassive() &&
                (isStillCurrent == null || isStillCurrent()) &&
                TryReadRawGameResValue(playerParams, targetKey, out float after) &&
                SameFloatBits(after, value);
        }

        private static bool IsSyncEnabled()
        {
            var onlineCoop = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled;
        }

        private static bool TryResolveLocalPlayerProjection(
            out WorldGameObject player)
        {
            player = null;
            if (IsSyncEnabled())
            {
                return SteamIdCharacterResolver
                    .TryResolveCurrentLocalWorldObject(
                        out SteamIdCharacterHandle _,
                        out player,
                        out CharacterHandleFailure _);
            }

            player = MainGame.me?.player;
            return player?.data != null;
        }

        private static bool TryResolveLocalPlayerProjection(
            WorldGameObject candidate,
            out WorldGameObject player)
        {
            player = null;
            // This is a rejection-only native-reference prefilter, not authority.
            // NPC/tool/reward scratch operations never need to query Steam.
            if (candidate == null ||
                !ReferenceEquals(candidate, MainGame.me?.player))
                return false;

            return TryResolveLocalPlayerProjection(out player) &&
                   ReferenceEquals(candidate, player);
        }

        private static bool TryResolveLocalPlayerParams(
            GameRes candidate,
            out WorldGameObject player)
        {
            player = null;
            WorldGameObject projected = MainGame.me?.player;
            // Clone and campaign projection build temporary GameRes instances
            // using hundreds of Set calls. Reject them before the resolver's
            // Steam account checks; never cache a live-player authority result.
            if (candidate == null || projected?.data == null ||
                !ReferenceEquals(candidate, projected.data.GetParams()))
                return false;

            return TryResolveLocalPlayerProjection(out player) &&
                   ReferenceEquals(projected, player) &&
                   player?.data != null &&
                   ReferenceEquals(candidate, player.data.GetParams());
        }

        internal static bool TryBeginMorgueCountRepairPrimitiveWrite(
            GameRes parameters,
            string key,
            int expectedOldCount,
            int desiredCount,
            Func<bool> isCurrent,
            out MorgueCountRepairPrimitiveWritePermitScope permit)
        {
            permit = null;
            if (parameters == null || string.IsNullOrEmpty(key) ||
                isCurrent == null ||
                !ReferenceEquals(currentMorgueCountRepairPermit, null))
            {
                return false;
            }

            try
            {
                if (!isCurrent())
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            if (!ReferenceEquals(currentMorgueCountRepairPermit, null))
                return false;

            var candidate = new MorgueCountRepairPrimitiveWritePermitScope(
                parameters,
                key,
                expectedOldCount,
                desiredCount,
                isCurrent);
            currentMorgueCountRepairPermit = candidate;
            permit = candidate;
            return true;
        }

        private static bool AllowPlayerParameterPrimitive(
            GameRes parameters,
            string key,
            float? value,
            bool clearing,
            bool additive,
            out PrimitiveMutationState state)
        {
            state = null;
            HostCampaignCheckpointWritePermit hostCheckpointWrite =
                currentHostCampaignCheckpointWrite;
            if (hostCheckpointWrite != null &&
                !hostCheckpointWrite.TryClaim(
                    parameters, key, value, clearing, additive))
            {
                hostCheckpointWrite = null;
            }
            if (hostCheckpointWrite != null &&
                !hostCheckpointWrite.IsCurrent)
                return false;

            PreparedProfileParameterWriteResolution preparedInstall =
                CharacterProfileInstallContext.TryAuthorizeParameterWrite(
                    parameters, key, value, clearing, additive);
            if (hostCheckpointWrite != null &&
                preparedInstall !=
                    PreparedProfileParameterWriteResolution.NotInScope)
                return false;
            if (preparedInstall ==
                PreparedProfileParameterWriteResolution.Authorized)
            {
                state = new PrimitiveMutationState
                {
                    Kind = PrimitiveTargetKind.PreparedInstall,
                    Parameters = parameters
                };
                return true;
            }
            if (preparedInstall ==
                PreparedProfileParameterWriteResolution.Rejected)
                return false;

            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForGameRes(
                    parameters,
                    out LivePersonalMutationAuthority authority,
                    out _);
            if (hostCheckpointWrite != null &&
                resolution != LivePersonalMutationResolution.Authorized)
                return false;
            if (resolution == LivePersonalMutationResolution.Unrelated)
            {
                state = new PrimitiveMutationState
                {
                    Kind = PrimitiveTargetKind.Unrelated,
                    Parameters = parameters
                };
                return true;
            }
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
            {
                state = CreateOfflinePrimitiveState(parameters, clearing);
                return true;
            }
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null)
                return false;

            if (hostCheckpointWrite != null &&
                !hostCheckpointWrite.IsCurrent)
                return false;

            if (!authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope callbackScope,
                    out _))
                return false;

            bool callbackScopeTransferred = false;
            try
            {
                if (clearing)
                {
                    // Finish every callback-capable admission step before scanning
                    // the exact native vector and the full Clear result.
                    if (!authority.ValidateActive() ||
                        !CanClearLivePlayerParameters(parameters, authority) ||
                        !authority.IsStillCurrentPassive())
                    {
                        return false;
                    }
                    state = new PrimitiveMutationState
                    {
                        Kind = PrimitiveTargetKind.OnlineLivePlayer,
                        Parameters = parameters,
                        Authority = authority,
                        CallbackScope = callbackScope,
                        HadCampaignParameters = false
                    };
                    callbackScopeTransferred = true;
                    return true;
                }

                if (!IsValidLivePlayerParameterInput(parameters, key, value) ||
                    !authority.IsStillCurrentPassive())
                {
                    return false;
                }

                if (additive)
                {
                    // These native-style reads deliberately precede the final
                    // active resolver. Their return values are advisory only;
                    // the actual native storage is re-read callback-free below.
                    authority.Parameters.Get(key, 0f);
                    authority.Parameters.Get(key, 0f);
                }

                if (!authority.ValidateActive() ||
                    !TryValidateLivePlayerParameterWrite(
                        parameters, key, value, additive, authority,
                        hostCheckpointWrite) ||
                    !authority.IsStillCurrentPassive())
                {
                    return false;
                }

                string canonicalKey = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(key);
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonicalKey);
                bool authoritativeHostCheckpoint =
                    hostCheckpointWrite != null && rule.Mutation ==
                        StateMutationRule.CampaignHostSimulation &&
                    hostCheckpointWrite.IsCurrent;
                GraveyardKeeperCoop.Network.OnlineCoopManager hostManager =
                    rule.Mutation == StateMutationRule.CampaignHostSimulation &&
                    !authoritativeHostCheckpoint
                        ? GraveyardCoopCurrentManager()
                        : null;
                if (hostManager != null &&
                    (!hostManager.IsHost ||
                     !ReferenceEquals(hostManager, GraveyardCoopCurrentManager()) ||
                     !authority.IsStillCurrentPassive()))
                {
                    return false;
                }

                if (rule.Mutation == StateMutationRule.CampaignHostSimulation &&
                    (hostManager == null && !authoritativeHostCheckpoint ||
                     (hostCheckpointWrite != null &&
                      !hostCheckpointWrite.IsCurrent)))
                {
                    return false;
                }

                state = new PrimitiveMutationState
                {
                    Kind = PrimitiveTargetKind.OnlineLivePlayer,
                    Parameters = parameters,
                    Authority = authority,
                    Game = MainGame.me,
                    Player = authority.Player,
                    Data = authority.Data,
                    Save = authority.Save,
                    CallbackScope = callbackScope,
                    HostCheckpointWrite = authoritativeHostCheckpoint
                        ? hostCheckpointWrite
                        : null,
                    RelationshipWrite = currentRelationshipWrite != null &&
                        string.Equals(currentRelationshipWrite.Key, key,
                            StringComparison.Ordinal)
                            ? currentRelationshipWrite
                            : null,
                    RequiresHostSimulation = hostManager != null,
                    HostManager = hostManager
                };
                callbackScopeTransferred = true;
                return true;
            }
            finally
            {
                if (!callbackScopeTransferred)
                    callbackScope.Dispose();
            }
        }

        private static PrimitiveMutationState CreateOfflinePrimitiveState(
            GameRes parameters,
            bool clearing)
        {
            if (!TryResolveLocalPlayerParams(
                    parameters, out WorldGameObject player))
            {
                return new PrimitiveMutationState
                {
                    Kind = PrimitiveTargetKind.Unrelated,
                    Parameters = parameters
                };
            }

            MainGame game = MainGame.me;
            Item data = player?.data;
            return new PrimitiveMutationState
            {
                Kind = PrimitiveTargetKind.OfflineLocalPlayer,
                Parameters = parameters,
                Game = game,
                Player = player,
                Data = data,
                Save = game?.save,
                HadCampaignParameters = clearing &&
                    ContainsCampaignParameter(parameters)
            };
        }

        private static bool TryValidateLivePlayerParameterWrite(
            GameRes parameters,
            string key,
            float? value,
            bool additive,
            LivePersonalMutationAuthority authority,
            HostCampaignCheckpointWritePermit hostCheckpointWrite)
        {
            if (!IsValidLivePlayerParameterInput(parameters, key, value) ||
                authority == null ||
                !ReferenceEquals(parameters, authority.Parameters))
                return false;

            string canonical = StateOwnershipPolicy
                .CanonicalizePlayerGameResParameterKey(key);
            if (string.IsNullOrEmpty(canonical) ||
                canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                return false;

            StateOwnershipRule rule = StateOwnershipPolicy
                .ClassifyPlayerGameResParameter(canonical);
            if (!rule.IsClassified ||
                rule.Ownership == StateOwnershipKind.Unclassified ||
                rule.Ownership == StateOwnershipKind.ContextualSplit)
                return false;

            bool authoritativeHostCheckpoint =
                rule.Mutation == StateMutationRule.CampaignHostSimulation &&
                hostCheckpointWrite != null && hostCheckpointWrite.IsCurrent;
            float effectiveValue = value.Value;
            if (additive)
            {
                // GameRes.Add uses exact case-sensitive storage lookup, then
                // applies float addition directly to that slot or starts at 0.
                // Match those native semantics from the pinned raw fields.
                if (!TryReadRawGameResValue(
                        authority.Parameters, key, out float current))
                    return false;
                effectiveValue = current + value.Value;
                if (!StateOwnershipPolicy.IsFiniteReplicatedValue(effectiveValue))
                    return false;
            }

            if (!IsValidLivePlayerParameterValue(
                    canonical, rule, effectiveValue, authority,
                    authoritativeHostCheckpoint))
                return false;

            if (currentRelationshipWrite != null &&
                string.Equals(currentRelationshipWrite.Key, key,
                    StringComparison.Ordinal) &&
                !IsValidPinnedRelationshipWrite(
                    currentRelationshipWrite, parameters, key, effectiveValue))
                return false;

            if (rule.Mutation == StateMutationRule.CampaignHostSimulation &&
                !authoritativeHostCheckpoint)
            {
                GraveyardKeeperCoop.Network.OnlineCoopManager manager =
                    GraveyardCoopCurrentManager();
                if (manager == null || !manager.IsHost ||
                    !ReferenceEquals(manager,
                        GraveyardKeeperCoop.Network.OnlineCoopManager.Instance))
                    return false;
            }

            return authority.IsStillCurrentPassive();
        }

        private static bool IsValidLivePlayerParameterInput(
            GameRes parameters,
            string key,
            float? value)
        {
            if (parameters == null || string.IsNullOrEmpty(key) ||
                !string.Equals(key, key.Trim(), StringComparison.Ordinal) ||
                key.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                !value.HasValue ||
                !StateOwnershipPolicy.IsFiniteReplicatedValue(value.Value))
                return false;

            string canonical = StateOwnershipPolicy
                .CanonicalizePlayerGameResParameterKey(key);
            if (string.IsNullOrEmpty(canonical) ||
                canonical.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                return false;
            if (StateOwnershipPolicy
                    .IsCataloguedPersonalGrantReceiptParameterKey(canonical) &&
                !string.Equals(key, canonical, StringComparison.Ordinal))
                return false;
            StateOwnershipRule rule = StateOwnershipPolicy
                .ClassifyPlayerGameResParameter(canonical);
            return rule.IsClassified &&
                rule.Ownership != StateOwnershipKind.Unclassified &&
                rule.Ownership != StateOwnershipKind.ContextualSplit;
        }

        private static bool IsValidLivePlayerParameterValue(
            string key,
            StateOwnershipRule rule,
            float value,
            LivePersonalMutationAuthority authority,
            bool allowAuthoritativeHostSimulation = false)
        {
            if (!StateOwnershipPolicy.IsFiniteReplicatedValue(value))
                return false;

            switch (rule.Ownership)
            {
                case StateOwnershipKind.Campaign:
                    if (!StateOwnershipPolicy.TryGetPlayerGameResValueDomain(
                            key, out StateValueDomain domain) ||
                        !domain.IsValid(value))
                        return false;
                    return rule.Mutation !=
                               StateMutationRule.CampaignHostSimulation ||
                           allowAuthoritativeHostSimulation ||
                           GraveyardCoopCurrentManager()?.IsHost == true;

                case StateOwnershipKind.Character:
                    return IsValidCharacterParameterValue(
                        key, value, authority?.Save);

                case StateOwnershipKind.LocalConfiguration:
                    return GraveyardKeeperCoop.Multiplayer
                        .LocalConfigurationGameResStore
                        .IsValidPreparedInstallValue(key, value);

                case StateOwnershipKind.SessionRuntime:
                case StateOwnershipKind.Derived:
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value,
                        -PersonalCharacterParameters.MaxScalarMagnitude,
                        PersonalCharacterParameters.MaxScalarMagnitude);

                default:
                    return false;
            }
        }

        private static bool IsValidCharacterParameterValue(
            string key,
            float value,
            GameSave save)
        {
            if (StateOwnershipPolicy
                .IsCataloguedPersonalGrantReceiptParameterKey(key))
            {
                return StateOwnershipPolicy.TryGetPlayerGameResValueDomain(
                           key, out StateValueDomain receiptDomain) &&
                       receiptDomain.IsValid(value);
            }

            if (!PersonalCharacterParameters.IsExplicitKey(key))
                return PersonalCharacterParameters.IsFiniteInRange(
                    value,
                    -PersonalCharacterParameters.MaxScalarMagnitude,
                    PersonalCharacterParameters.MaxScalarMagnitude);

            switch (key)
            {
                case "hp":
                case "money":
                case "progress":
                    // These are the four GameRes-owned scalar fields. The
                    // character-record validator permits the original signed
                    // magnitude for hp/progress/money; Item's distinct health
                    // and progress fields have separate profile rules.
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value,
                        -PersonalCharacterParameters.MaxScalarMagnitude,
                        PersonalCharacterParameters.MaxScalarMagnitude);
                case "durability":
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value, 0f, 1f);
                case "tired":
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value, 0f, 1f);
                case "inventory_size":
                    return PersonalCharacterParameters.IsFiniteInRange(
                            value, 0f, 1024f) && value == (int)value;
                case "energy":
                    return IsValidMaximumStat(save?.max_energy) &&
                        PersonalCharacterParameters.IsFiniteInRange(
                            value, -save.max_energy, save.max_energy);
                case "tiredness":
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value, 0f, 10000f);
                case "sanity":
                    return IsValidMaximumStat(save?.max_sanity) &&
                        PersonalCharacterParameters.IsFiniteInRange(
                            value, -save.max_sanity, save.max_sanity);
                case "r":
                case "g":
                case "b":
                case "v":
                case "gratitude_points":
                    return PersonalCharacterParameters.IsFiniteInRange(
                        value, 0f,
                        PersonalCharacterParameters.MaxScalarMagnitude);
                default:
                    return false;
            }
        }

        private static bool IsValidMaximumStat(int? value)
        {
            return value.HasValue && value.Value > 0 &&
                value.Value <= 10000;
        }

        private static FieldInfo GetScalarField(string name)
        {
            return typeof(GameRes).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        }

        private static bool TryReadRawGameResVector(
            GameRes parameters,
            out List<string> types,
            out List<float> values,
            out float hp,
            out float progress,
            out float money,
            out float durability)
        {
            types = null;
            values = null;
            hp = 0f;
            progress = 0f;
            money = 0f;
            durability = 0f;
            if (parameters == null || GameResTypesField == null ||
                GameResValuesField == null || GameResHpField == null ||
                GameResProgressField == null || GameResMoneyField == null ||
                GameResDurabilityField == null)
                return false;

            try
            {
                types = GameResTypesField.GetValue(parameters) as List<string>;
                values = GameResValuesField.GetValue(parameters) as List<float>;
                if (types == null || values == null || types.Count != values.Count)
                    return false;
                hp = (float)GameResHpField.GetValue(parameters);
                progress = (float)GameResProgressField.GetValue(parameters);
                money = (float)GameResMoneyField.GetValue(parameters);
                durability = (float)GameResDurabilityField.GetValue(parameters);
                return true;
            }
            catch (Exception)
            {
                types = null;
                values = null;
                return false;
            }
        }

        internal static bool TryReadRawGameResValue(
            GameRes parameters,
            string rawKey,
            out float value)
        {
            value = 0f;
            if (parameters == null || rawKey == null)
                return false;
            if (!TryReadRawGameResVector(
                    parameters, out List<string> types, out List<float> values,
                    out float hp, out float progress, out float money,
                    out float durability))
                return false;

            switch (rawKey)
            {
                case "hp": value = hp; return true;
                case "progress": value = progress; return true;
                case "money": value = money; return true;
                case "durability": value = durability; return true;
            }

            int index = types.IndexOf(rawKey);
            value = index >= 0 ? values[index] : 0f;
            return true;
        }

        private static bool IsValidPinnedRelationshipWrite(
            RelationshipWriteReceipt receipt,
            GameRes parameters,
            string key,
            float requestedValue)
        {
            if (receipt == null || receipt.Authority == null ||
                !ReferenceEquals(receipt.Parameters, parameters) ||
                !ReferenceEquals(receipt.Authority.Parameters, parameters) ||
                !string.Equals(receipt.Key, key, StringComparison.Ordinal) ||
                !SameFloatBits(receipt.Value, requestedValue) ||
                !receipt.Authority.IsStillCurrentPassive())
                return false;

            if (!TryReadRawGameResValue(parameters, receipt.Key, out float first) ||
                !TryReadRawGameResValue(
                    parameters, receipt.OtherKey, out float second))
                return false;
            float canonical = Math.Max(first, second);
            return requestedValue == canonical && first != requestedValue &&
                receipt.Authority.IsStillCurrentPassive();
        }

        private static bool CanClearLivePlayerParameters(
            GameRes parameters,
            LivePersonalMutationAuthority authority)
        {
            if (parameters == null || authority == null ||
                !ReferenceEquals(parameters, authority.Parameters))
                return false;

            if (!TryReadRawGameResVector(
                    parameters, out List<string> types, out List<float> values,
                    out _, out _, out _, out _))
                return false;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < types.Count; index++)
            {
                string rawKey = types[index];
                if (string.IsNullOrEmpty(rawKey) ||
                    !string.Equals(rawKey, rawKey.Trim(), StringComparison.Ordinal) ||
                    rawKey.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                    return false;
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(rawKey);
                if (string.IsNullOrEmpty(canonical) ||
                    !seen.Add(canonical))
                    return false;

                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(canonical);
                // Clear is a whole-vector operation. It has no campaign or
                // contextual-split authority, and derived values must remain
                // under their producer's recomputation lane.
                if (!rule.IsClassified ||
                    rule.Ownership == StateOwnershipKind.Unclassified ||
                    rule.Ownership == StateOwnershipKind.ContextualSplit ||
                    rule.Ownership == StateOwnershipKind.Campaign ||
                    rule.Ownership == StateOwnershipKind.Derived ||
                    rule.Mutation == StateMutationRule.CampaignHostSimulation ||
                    rule.Mutation == StateMutationRule.RecomputeOnly ||
                    rule.Mutation == StateMutationRule.Reject ||
                    !IsValidLivePlayerParameterValue(
                        canonical, rule, 0f, authority))
                    return false;
            }

            string[] dedicated = StateOwnershipPolicy
                .GetDedicatedPlayerGameResScalarKeys();
            for (int index = 0; index < dedicated.Length; index++)
            {
                string key = dedicated[index];
                StateOwnershipRule rule = StateOwnershipPolicy
                    .ClassifyPlayerGameResParameter(key);
                float clearedValue = string.Equals(
                    key, "durability", StringComparison.Ordinal)
                    ? 1f
                    : 0f;
                if (rule.Ownership != StateOwnershipKind.Character ||
                    !IsValidLivePlayerParameterValue(
                        key, rule, clearedValue, authority))
                    return false;
            }

            return authority.IsStillCurrentPassive();
        }

        private static bool SameFloatBits(float left, float right)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(right), 0);
        }

        internal static bool TryCaptureHostCampaignCheckpointAdmission(
            ulong authenticatedHostSteamId,
            GraveyardKeeperCoop.Network.OnlineCoopManager online,
            out HostCampaignCheckpointAdmission admission)
        {
            return HostCampaignCheckpointAdmission.TryCapture(
                authenticatedHostSteamId, online, out admission);
        }

        internal static void SetHostCampaignCheckpointParameter(
            HostCampaignCheckpointAdmission admission,
            GameRes destination,
            string key,
            float value)
        {
            if (admission == null ||
                !admission.TryEnterParameterSet(
                    destination, key, value, out IDisposable scope))
            {
                throw new InvalidOperationException(
                    "The authenticated host checkpoint session or target was retired before its host-simulation write");
            }

            try
            {
                destination.Set(key, value);
                if (!((HostCampaignCheckpointWritePermit)scope).Completed)
                    throw new InvalidOperationException(
                        "The authenticated host checkpoint parameter Set was not admitted and applied");
            }
            finally
            {
                scope.Dispose();
            }
        }

        private static GraveyardKeeperCoop.Network.OnlineCoopManager
            GraveyardCoopCurrentManager()
        {
            return GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
        }

        private static void PersistLocalConfigurationMutation(
            GameRes playerParams,
            string key,
            PrimitiveMutationState state)
        {
            Func<bool> isStillCurrent = () =>
                IsSuccessfulPrimitiveMutation(playerParams, true, state);
            if (!isStillCurrent())
            {
                return;
            }

            GraveyardKeeperCoop.Multiplayer.LocalConfigurationGameResStore
                .CaptureMutation(playerParams, key, isStillCurrent);
        }

        private static bool IsSuccessfulPrimitiveMutation(
            GameRes parameters,
            bool runOriginal,
            PrimitiveMutationState state)
        {
            if (!runOriginal || state == null ||
                !ReferenceEquals(parameters, state.Parameters))
                return false;

            switch (state.Kind)
            {
                case PrimitiveTargetKind.OnlineLivePlayer:
                    return state.Authority != null &&
                        state.Authority.IsStillCurrentPassive() &&
                        (state.HostCheckpointWrite != null
                            ? state.HostCheckpointWrite.IsCurrent
                            : !state.RequiresHostSimulation ||
                         (state.HostManager != null &&
                          state.HostManager.IsHost &&
                          ReferenceEquals(state.HostManager,
                              GraveyardCoopCurrentManager())));

                case PrimitiveTargetKind.OfflineLocalPlayer:
                    return ReferenceEquals(state.Game, MainGame.me) &&
                        ReferenceEquals(state.Game?.player, state.Player) &&
                        ReferenceEquals(state.Player?.data, state.Data) &&
                        ReferenceEquals(state.Game?.save, state.Save) &&
                        ReferenceEquals(state.Data?.GetParams(), parameters);

                default:
                    return false;
            }
        }

        private static void RecordRelationshipSetExecution(
            GameRes parameters,
            string key,
            bool runOriginal,
            PrimitiveMutationState state)
        {
            RelationshipWriteReceipt receipt = state?.RelationshipWrite;
            if (!runOriginal || receipt == null ||
                !ReferenceEquals(receipt, currentRelationshipWrite) ||
                !ReferenceEquals(receipt.Parameters, parameters) ||
                !string.Equals(receipt.Key, key, StringComparison.Ordinal) ||
                !IsSuccessfulPrimitiveMutation(parameters, true, state) ||
                !TryReadRawGameResValue(parameters, key, out float stored) ||
                !SameFloatBits(stored, receipt.Value))
                return;
            receipt.OriginalRan = true;
        }

        private static void DisposePrimitiveCallbackScope(
            PrimitiveMutationState state)
        {
            LivePersonalMutationAuthority.CallbackScope scope =
                state?.CallbackScope;
            if (scope == null)
                return;
            state.CallbackScope = null;
            scope.Dispose();
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(GameRes))]
        [HarmonyPrefix]
        internal static void AddToParams_GameRes_Prefix(
            WorldGameObject __instance,
            out PlayerWrapperMutationState __state)
        {
            __state = BeginLocalPlayerWrapperMutation(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(GameRes))]
        [HarmonyPostfix]
        internal static void AddToParams_GameRes_Postfix(
            bool __runOriginal,
            PlayerWrapperMutationState __state)
        {
            RecordPlayerWrapperPostfix(__state, __runOriginal);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(GameRes))]
        [HarmonyFinalizer]
        internal static Exception AddToParams_GameRes_Finalizer(
            Exception __exception,
            PlayerWrapperMutationState __state)
        {
            EndLocalPlayerWrapperMutation(__state, __exception != null);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static void AddToParams_StringFloat_Prefix(
            WorldGameObject __instance,
            out PlayerWrapperMutationState __state)
        {
            __state = BeginLocalPlayerWrapperMutation(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(string), typeof(float))]
        [HarmonyPostfix]
        internal static void AddToParams_StringFloat_Postfix(
            bool __runOriginal,
            PlayerWrapperMutationState __state)
        {
            RecordPlayerWrapperPostfix(__state, __runOriginal);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(string), typeof(float))]
        [HarmonyFinalizer]
        internal static Exception AddToParams_StringFloat_Finalizer(
            Exception __exception,
            PlayerWrapperMutationState __state)
        {
            EndLocalPlayerWrapperMutation(__state, __exception != null);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "SubParam", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static void SubParam_Prefix(
            WorldGameObject __instance,
            out PlayerWrapperMutationState __state)
        {
            __state = BeginLocalPlayerWrapperMutation(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SubParam", typeof(string), typeof(float))]
        [HarmonyPostfix]
        internal static void SubParam_Postfix(
            bool __runOriginal,
            PlayerWrapperMutationState __state)
        {
            RecordPlayerWrapperPostfix(__state, __runOriginal);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SubParam", typeof(string), typeof(float))]
        [HarmonyFinalizer]
        internal static Exception SubParam_Finalizer(
            Exception __exception,
            PlayerWrapperMutationState __state)
        {
            EndLocalPlayerWrapperMutation(__state, __exception != null);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static void SetParam_StringFloat_Prefix(
            WorldGameObject __instance,
            out PlayerWrapperMutationState __state)
        {
            __state = BeginLocalPlayerWrapperMutation(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(string), typeof(float))]
        [HarmonyPostfix]
        internal static void SetParam_StringFloat_Postfix(
            bool __runOriginal,
            PlayerWrapperMutationState __state)
        {
            RecordPlayerWrapperPostfix(__state, __runOriginal);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(string), typeof(float))]
        [HarmonyFinalizer]
        internal static Exception SetParam_StringFloat_Finalizer(
            Exception __exception,
            PlayerWrapperMutationState __state)
        {
            EndLocalPlayerWrapperMutation(__state, __exception != null);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(GameRes))]
        [HarmonyPrefix]
        internal static void SetParam_GameRes_Prefix(
            WorldGameObject __instance,
            out PlayerWrapperMutationState __state)
        {
            __state = BeginLocalPlayerWrapperMutation(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(GameRes))]
        [HarmonyPostfix]
        internal static void SetParam_GameRes_Postfix(
            bool __runOriginal,
            PlayerWrapperMutationState __state)
        {
            RecordPlayerWrapperPostfix(__state, __runOriginal);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(GameRes))]
        [HarmonyFinalizer]
        internal static Exception SetParam_GameRes_Finalizer(
            Exception __exception,
            PlayerWrapperMutationState __state)
        {
            EndLocalPlayerWrapperMutation(__state, __exception != null);
            return __exception;
        }

        private static void RecordPlayerWrapperPostfix(
            PlayerWrapperMutationState state,
            bool runOriginal)
        {
            if (state == null || state.Finalized)
                return;
            state.PostfixSeen = true;
            state.OriginalRan = runOriginal;
            if (!runOriginal || !IsWrapperMutationCurrent(state))
                state.Failed = true;
        }

        // Every additive player resource eventually reaches this primitive.
        // Restrict by reference identity so inventories, NPCs and WGOs do not
        // turn this into a global GameRes hot-path hook.
        [HarmonyPatch(typeof(GameRes), "Add", typeof(string), typeof(float))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        internal static bool GameRes_Add_Prefix(
            GameRes __instance,
            string stype,
            float value,
            out PrimitiveMutationState __state)
        {
            MorgueCountRepairPrimitiveWritePermitScope morguePermit =
                currentMorgueCountRepairPermit;
            bool isMorgueRepairPrimitive = morguePermit != null &&
                morguePermit.MatchesPrimitive(__instance, stype, value);
            if (isMorgueRepairPrimitive &&
                !morguePermit.TryClaimPrimitive())
            {
                __state = null;
                return false;
            }

            if (!AllowPlayerParameterPrimitive(__instance, stype, value,
                    false, additive: true, out __state))
            {
                return false;
            }

            // AllowPlayerParameterPrimitive performs callback-capable Steam
            // and actor admission. The scoped morgue repair must still name
            // the exact host campaign roots and expected old count after those
            // queries, at the last patch boundary before GameRes.Add mutates.
            return !isMorgueRepairPrimitive ||
                morguePermit.IsCurrentAfterCallbackChecks(
                    __instance, stype, value);
        }

        [HarmonyPatch(typeof(GameRes), "Add", typeof(string), typeof(float))]
        [HarmonyPostfix]
        internal static void GameRes_Add_Postfix(
            GameRes __instance,
            string stype,
            bool __runOriginal,
            PrimitiveMutationState __state)
        {
            try
            {
                if (!IsSuccessfulPrimitiveMutation(
                        __instance, __runOriginal, __state))
                    return;
                if (currentWrapperMutation != null)
                {
                    RecordWrappedPrimitiveMutation(
                        __instance, stype, clear: false,
                        primitiveState: __state);
                    return;
                }
                PersistLocalConfigurationMutation(__instance, stype, __state);
                if (!IsSyncEnabled() ||
                    relationshipReconciliationDepth > 0 ||
                    GraveyardKeeperCoop.Multiplayer.PlayerParitySync.Instance
                        ?.IsApplyingSynchronizedCampaignState == true)
                    return;

                if (__state.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                    !__state.Authority.IsStillCurrentPassive())
                    return;
                if (__state.Kind == PrimitiveTargetKind.OnlineLivePlayer)
                    MarkDirty(stype, () => IsSuccessfulPrimitiveMutation(
                        __instance, true, __state), __state);
                else
                    MarkDirty(stype);
            }
            finally
            {
                DisposePrimitiveCallbackScope(__state);
            }
        }

        [HarmonyPatch(typeof(GameRes), "Add", typeof(string), typeof(float))]
        [HarmonyFinalizer]
        internal static Exception GameRes_Add_Finalizer(
            Exception __exception,
            PrimitiveMutationState __state)
        {
            DisposePrimitiveCallbackScope(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(GameRes), "Set", typeof(string), typeof(float))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        internal static bool GameRes_Set_Prefix(
            GameRes __instance,
            string type,
            float value,
            out PrimitiveMutationState __state)
        {
            return AllowPlayerParameterPrimitive(__instance, type, value,
                false, additive: false, out __state);
        }

        [HarmonyPatch(typeof(GameRes), "Set", typeof(string), typeof(float))]
        [HarmonyPostfix]
        internal static void GameRes_Set_Postfix(
            GameRes __instance,
            string type,
            bool __runOriginal,
            PrimitiveMutationState __state)
        {
            try
            {
                if (!IsSuccessfulPrimitiveMutation(
                        __instance, __runOriginal, __state))
                    return;

                __state?.HostCheckpointWrite?.MarkSuccessfulMutation();

                RecordRelationshipSetExecution(
                    __instance, type, __runOriginal, __state);
                if (currentWrapperMutation != null)
                {
                    RecordWrappedPrimitiveMutation(
                        __instance, type, clear: false,
                        primitiveState: __state);
                    return;
                }
                PersistLocalConfigurationMutation(__instance, type, __state);
                if (!IsSyncEnabled() ||
                    relationshipReconciliationDepth > 0 ||
                    GraveyardKeeperCoop.Multiplayer.PlayerParitySync.Instance
                        ?.IsApplyingSynchronizedCampaignState == true)
                    return;

                if (__state.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                    !__state.Authority.IsStillCurrentPassive())
                    return;
                if (__state.Kind == PrimitiveTargetKind.OnlineLivePlayer)
                    MarkDirty(type, () => IsSuccessfulPrimitiveMutation(
                        __instance, true, __state), __state);
                else
                    MarkDirty(type);
            }
            finally
            {
                DisposePrimitiveCallbackScope(__state);
            }
        }

        [HarmonyPatch(typeof(GameRes), "Set", typeof(string), typeof(float))]
        [HarmonyFinalizer]
        internal static Exception GameRes_Set_Finalizer(
            Exception __exception,
            PrimitiveMutationState __state)
        {
            DisposePrimitiveCallbackScope(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(GameRes), "Clear")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        internal static bool GameRes_Clear_Prefix(
            GameRes __instance,
            out PrimitiveMutationState __state)
        {
            if (!AllowPlayerParameterPrimitive(__instance, null, null,
                    true, additive: false, out __state))
                return false;
            return true;
        }

        [HarmonyPatch(typeof(GameRes), "Clear")]
        [HarmonyPostfix]
        internal static void GameRes_Clear_Postfix(
            GameRes __instance,
            bool __runOriginal,
            PrimitiveMutationState __state)
        {
            try
            {
                if (!IsSuccessfulPrimitiveMutation(
                        __instance, __runOriginal, __state))
                    return;
                if (currentWrapperMutation != null)
                {
                    RecordWrappedPrimitiveMutation(
                        __instance, null, clear: true,
                        primitiveState: __state);
                    return;
                }
                if (__state.Kind == PrimitiveTargetKind.OnlineLivePlayer &&
                    !__state.Authority.IsStillCurrentPassive())
                    return;
                if (GraveyardKeeperCoop.Multiplayer.PlayerParitySync.Instance
                        ?.IsApplyingSynchronizedCampaignState == true)
                    return;
                GraveyardKeeperCoop.Multiplayer.LocalConfigurationGameResStore
                    .CaptureClear(__instance, () =>
                        IsSuccessfulPrimitiveMutation(__instance, true, __state));
                if (__state.HadCampaignParameters && IsSyncEnabled())
                    PublishChangedCampaignSnapshot();
            }
            finally
            {
                DisposePrimitiveCallbackScope(__state);
            }
        }

        [HarmonyPatch(typeof(GameRes), "Clear")]
        [HarmonyFinalizer]
        internal static Exception GameRes_Clear_Finalizer(
            Exception __exception,
            PrimitiveMutationState __state)
        {
            DisposePrimitiveCallbackScope(__state);
            return __exception;
        }


        // Dialogue answer rewards bypass WorldGameObject.AddToParams and write
        // through player.data directly. Gerry's beer reward is one such SmartRes
        // (_rel is expanded to _rel_<npc id> when the answer is presented).
        // The prefix decides whether the native write runs. Its state is true
        // only for an allowed GameRes write on this client's own local player,
        // and the postfix marks the campaign snapshot dirty only for that case.
        [HarmonyPatch(typeof(WorldGameObject), "ReceiveSmartRes")]
        [HarmonyPrefix]
        internal static bool ReceiveSmartRes_Prefix(
            WorldGameObject __instance,
            SmartRes res,
            out bool __state)
        {
            bool allowed = TryAuthorizeSmartResWrite(
                __instance, res, out bool ownLocalGameRes);
            __state = allowed && ownLocalGameRes;
            return allowed;
        }

        [HarmonyPatch(typeof(WorldGameObject), "ReceiveSmartRes")]
        [HarmonyPostfix]
        internal static void ReceiveSmartRes_Postfix(
            bool __state,
            SmartRes res)
        {
            if (!__state || res?.res == null || !IsSyncEnabled())
                return;

            MarkDirty(res.res.type);
        }

        // Dialogue answer prices reach WorldGameObject.RemoveSmartRes, which subtracts
        // the GameRes key on the player's data directly (user decision 39). The prefix
        // skips a relationship price (`_rel` or `_rel_<npc>`) on this client's own
        // player during a co-op session, and logs each skipped key once per session.
        // Outside the spend fence below, every other price runs natively: single-player,
        // items, and the derived keys graveyard_quality and church_quality (decision R).
        //
        // The spend fence comes first: while this machine applies another player's
        // dialogue choice, or an observer replay is on the call stack, no price (a
        // GameRes or an item) is charged to this machine's own player. The two facts
        // come from ObserverSpendSignals, registered by the dialogue and replay patches;
        // a signal that is missing or throws counts as active (fail closed). Only the
        // own player is decided here: a chest or an NPC price is untouched, and so is
        // everything in single-player.
        [HarmonyPatch(typeof(WorldGameObject), "RemoveSmartRes")]
        [HarmonyPrefix]
        internal static bool RemoveSmartRes_Prefix(
            WorldGameObject __instance,
            SmartRes res)
        {
            return TryAuthorizeSmartResPrice(__instance, res);
        }

        private static readonly HashSet<string> skippedRelationshipPriceKeys =
            new HashSet<string>(StringComparer.Ordinal);

        private static readonly HashSet<string> skippedObserverPriceKeys =
            new HashSet<string>(StringComparer.Ordinal);

        private static bool TryAuthorizeSmartResPrice(
            WorldGameObject target,
            SmartRes res)
        {
            if (res == null)
                return true;
            bool itemPrice = res.res_type == SmartRes.ResType.Item;
            if (!itemPrice && res.res_type != SmartRes.ResType.GameRes)
                return true;

            // Fail closed: if the co-op state cannot be read, a session is treated as live.
            bool coopLive;
            try
            {
                coopLive = IsSyncEnabled() || SteamIdCharacterResolver.IsSessionActive;
            }
            catch (Exception)
            {
                coopLive = true;
            }
            if (!coopLive)
            {
                skippedRelationshipPriceKeys.Clear();
                skippedObserverPriceKeys.Clear();
                return true;
            }

            // An item price has no GameRes key; the relationship test below is then false and the price runs natively.
            string key = itemPrice ? null : res.res?.type;
            if (SpendFenceRefuses(target, itemPrice, key))
                return false;

            if (!IsRelationshipPriceKey(key))
                return true;

            bool onLocalPlayer;
            try
            {
                WorldGameObject localPlayer = MainGame.me?.player;
                onLocalPlayer = localPlayer != null &&
                    ReferenceEquals(target, localPlayer);
            }
            catch (Exception)
            {
                onLocalPlayer = true;
            }
            if (!onLocalPlayer)
                return true;

            if (skippedRelationshipPriceKeys.Add(key))
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParamSync] Skipped a dialogue relationship price on " +
                    "this player during co-op (" + key + "). The native write did not run.");
            }
            return false;
        }

        private static bool IsRelationshipPriceKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return false;
            return string.Equals(key, "_rel", StringComparison.Ordinal) ||
                key.StartsWith("_rel_", StringComparison.Ordinal);
        }

        /// <summary>
        /// The observer spend fence for one answer price in a live co-op session. True means the price must not run: this
        /// machine is applying another player's dialogue choice, or an observer replay is on the call stack, and the price
        /// would be charged to this machine's own player. The two facts are read once, here, from ObserverSpendSignals (a
        /// signal that is missing or throws counts as active); only the local player is decided, so a chest or an NPC price
        /// and everything outside a fence pass untouched. An unreadable local player counts as the local player.
        /// </summary>
        private static bool SpendFenceRefuses(WorldGameObject target, bool itemPrice, string key)
        {
            bool applyingRemoteChoice = ObserverSpendSignals.ApplyingRemoteChoice();
            bool replayCaused = ObserverSpendSignals.ReplayCaused();
            if (!applyingRemoteChoice && !replayCaused)
                return false;

            bool targetIsLocalPlayer;
            try
            {
                WorldGameObject localPlayer = MainGame.me?.player;
                targetIsLocalPlayer = localPlayer != null &&
                    ReferenceEquals(target, localPlayer);
            }
            catch (Exception)
            {
                targetIsLocalPlayer = true;
            }
            if (!ObserverReplayPolicy.PriceSkipped(targetIsLocalPlayer, applyingRemoteChoice, replayCaused))
                return false;

            string fencedKey = itemPrice ? "an item" : "'" + key + "'";
            if (skippedObserverPriceKeys.Add(fencedKey))
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParamSync] Skipped a dialogue price on this player while another " +
                    "player's choice or an observer replay was running (" + fencedKey + "). " +
                    "The native write did not run.");
            }
            return true;
        }

        /// <summary>
        /// True when the target is a remote player's projection. The decision 7 SmartRes guard and the replay damage guard
        /// (ObserverReplayFlowPatches.DamageRefused) both use this check.
        /// </summary>
        internal static bool IsRemotePlayerProjection(WorldGameObject target)
        {
            if (target == null)
                return false;
            OnlineCoopManager manager = OnlineCoopManager.Instance;
            if (manager == null)
                return false;
            foreach (var remote in manager.GetRemotePlayersSnapshot())
            {
                if (ReferenceEquals(remote.Value?.wgo, target))
                    return true;
            }
            return false;
        }

        // Executable guard for player.receive-smart-res. Scope:
        //  1. No co-op session (single-player, offline): allow, as before.
        //  2. A SmartRes that is not a GameRes: allow. Its own route owns it.
        //  3. A remote player's projection: refuse, logged once per reason.
        //  4. This client's local player: allow only while its live
        //     authority is Authorized for that same projection.
        //  5. Any other target (NPC, world object, no local link): allow.
        //     A null target or SmartRes faults in the native call anyway,
        //     so it is refused here.
        private static readonly HashSet<string> refusedSmartResReasons =
            new HashSet<string>(StringComparer.Ordinal);

        private static bool TryAuthorizeSmartResWrite(
            WorldGameObject target,
            SmartRes res,
            out bool ownLocalGameRes)
        {
            ownLocalGameRes = false;
            if (!IsSyncEnabled() && !SteamIdCharacterResolver.IsSessionActive)
                return true;

            if (res == null)
                return RefuseSmartResWrite("missing SmartRes");
            if (res.res_type != SmartRes.ResType.GameRes)
                return true;
            if (target == null)
                return RefuseSmartResWrite("missing SmartRes target");

            if (IsRemotePlayerProjection(target))
                return RefuseSmartResWrite(
                    "target is a remote player projection");

            WorldGameObject localPlayer = MainGame.me?.player;
            if (localPlayer == null || !ReferenceEquals(target, localPlayer))
                return true;

            if (LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out _) != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !ReferenceEquals(authority.Player, target))
                return RefuseSmartResWrite("co-op session is not current");

            ownLocalGameRes = true;
            return true;
        }

        private static bool RefuseSmartResWrite(string reason)
        {
            if (refusedSmartResReasons.Add(reason))
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParamSync] Skipped a dialogue SmartRes write: " +
                    reason + ". The native write did not run.");
            }
            return false;
        }

        [HarmonyPatch(typeof(NPCItemGUI), "Draw")]
        [HarmonyPrefix]
        internal static void NpcItemGui_Draw_Prefix(KnownNPC npc)
        {
            ReconcileKnownNpcRelationship(npc);
        }

        [HarmonyPatch(typeof(NPCItemGUI), "Draw")]
        [HarmonyPostfix]
        internal static void NpcItemGui_Draw_Postfix(KnownNPC npc)
        {
            if (npc == null ||
                string.IsNullOrEmpty(npc.npc_id) ||
                npc.npc_id.IndexOf("skull", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            ObjectDefinition definition =
                GameBalance.me?.GetDataOrNull<ObjectDefinition>(npc.npc_id);
            string displayedKey = GetDisplayedRelationshipKey(npc.npc_id);
            TryResolveLocalPlayerProjection(out WorldGameObject player);
            GameRes playerParams = player?.data?.GetParams();
            var observed = new StringBuilder();
            if (playerParams != null)
            {
                foreach (string type in playerParams.Types)
                {
                    if (string.IsNullOrEmpty(type) ||
                        !type.StartsWith("_rel_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (observed.Length > 0)
                        observed.Append(", ");
                    observed.Append(type)
                        .Append('=')
                        .Append(playerParams.Get(type, 0f).ToString("F0"));
                }
            }

            CoopMod.Logger.LogInfo(
                $"[PlayerParamSync] Known NPC relationship read npc={npc.npc_id}, " +
                $"alias={definition?.npc_alias ?? ""}, key={displayedKey}, " +
                $"value={WorldGameObject.GetRelation(npc.npc_id)}, " +
                $"stored=[{observed}]");
        }

        /// <summary>
        /// A member does not run a forced execution. The call is handed to the
        /// host (gamelogics.request:v1), and the host's own postfix publishes the
        /// campaign parameters the run changed. The native call returns false here.
        /// </summary>
        [HarmonyPatch(typeof(GameLogics), "ForceExecute", new System.Type[] { typeof(string) })]
        [HarmonyPrefix]
        internal static bool ForceExecute_Prefix(GameLogics __instance, string id,
            ref bool __result)
        {
            return GameLogicsRequestRoute.RunForceExecutePrefix(__instance,
                id, ref __result);
        }

        [HarmonyPatch(typeof(GameLogics), "ForceExecuteCond")]
        [HarmonyPrefix]
        internal static bool ForceExecuteCond_Prefix(GameLogics __instance,
            string id, ref bool __result)
        {
            return GameLogicsRequestRoute.RunForceExecuteCondPrefix(
                __instance, id, ref __result);
        }

        [HarmonyPatch(typeof(GameLogics), "ForceExecute", new System.Type[] { typeof(string) })]
        [HarmonyPostfix]
        internal static void ForceExecute_Postfix()
        {
            if (!IsSyncEnabled() || GameLogicsRequestRoute.RoutesHere()) return;
            PublishChangedCampaignSnapshot();
        }

        [HarmonyPatch(typeof(GameLogics), "ForceExecuteCond")]
        [HarmonyPostfix]
        internal static void ForceExecuteCond_Postfix()
        {
            if (!IsSyncEnabled() || GameLogicsRequestRoute.RoutesHere()) return;
            PublishChangedCampaignSnapshot();
        }
    }
}
