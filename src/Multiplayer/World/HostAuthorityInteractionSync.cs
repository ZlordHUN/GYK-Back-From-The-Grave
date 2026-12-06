using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Owns the narrow host-authoritative terminal transition for the stock
    /// prologue graved skull. Ordinary Interact calls are never forwarded to a
    /// different character.
    /// </summary>
    public class HostAuthorityInteractionSync : SyncBehaviour
    {
        private sealed class ApplicationScope : IDisposable
        {
            private readonly bool zeroHp;
            private bool disposed;

            public ApplicationScope(bool zeroHp)
            {
                this.zeroHp = zeroHp;
                lock (ApplicationStateSync)
                {
                    applyingDepth++;
                    if (zeroHp)
                        applyingZeroHpDepth++;
                }
            }

            public void Dispose()
            {
                lock (ApplicationStateSync)
                {
                    if (disposed)
                        return;

                    disposed = true;
                    if (zeroHp && applyingZeroHpDepth > 0)
                        applyingZeroHpDepth--;
                    if (applyingDepth > 0)
                        applyingDepth--;
                }
            }
        }

        public static HostAuthorityInteractionSync Instance =>
            GetInstance<HostAuthorityInteractionSync>();

        private const string StockObjectId = "graved_skull";
        private const string StockAfterZeroId = "0";
        private const string StockAfterZeroScript = "skull_spawn_after_dig";
        private const int MaximumRejectedDiagnosticsPerSession = 16;
        private const float FloatEpsilon = 0.0001f;

        // The closed list of object ids the terminal wire form accepts. It is
        // separate from the configured relay list on purpose: configuration
        // can make an id inert, never acceptable.
        private static readonly string[] AcceptedTerminalObjectIds =
        {
            StockObjectId
        };
        private static readonly object ApplicationStateSync = new object();
        private static readonly FieldInfo ChancedIdField =
            AccessTools.Field(typeof(ChancedStringValue), "_id");
        private static readonly FieldInfo ChancedSecondIdField =
            AccessTools.Field(typeof(ChancedStringValue), "_id2");
        private static readonly FieldInfo ChancedExpressionField =
            AccessTools.Field(typeof(ChancedStringValue), "_expression");
        private static readonly FieldInfo ChancedFlagField =
            AccessTools.Field(typeof(ChancedStringValue), "_chanced");

        private static int applyingDepth;
        private static int applyingZeroHpDepth;

        public static bool IsApplying
        {
            get
            {
                lock (ApplicationStateSync)
                    return applyingDepth > 0;
            }
        }

        /// <summary>
        /// True only during the synchronous host-side zero-HP call. Presentation
        /// scripts spawned by that call stay with the triggering client.
        /// </summary>
        public static bool IsApplyingZeroHpMutation
        {
            get
            {
                lock (ApplicationStateSync)
                    return applyingZeroHpDepth > 0;
            }
        }

        private readonly object sessionStateSync = new object();
        // Both are guarded by sessionStateSync; neither synchronizes itself.
        private readonly InteractionTerminalLedger terminalLedger =
            new InteractionTerminalLedger();
        private readonly InteractionRateWindow terminalRateWindow =
            new InteractionRateWindow();
        private readonly HashSet<string> hostAuthorityObjectIds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private ulong operationCounterEpoch;
        private ulong nextOperationId;
        private int rejectedDiagnosticCount;
        private int observedAdmissionDiagnosticCount;
        private bool loggedLegacyInteractionRequest;

        protected override string LogPrefix =>
            "[HostAuthorityInteractionSync]";

        protected override void OnAwake()
        {
            RefreshAuthorityList();
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance == null)
                return;

            SteamP2PManager.Instance.OnInteractionRequestReceived -=
                OnInteractionRequestReceived;
            SteamP2PManager.Instance.OnInteractionRequestReceived +=
                OnInteractionRequestReceived;
            SteamP2PManager.Instance.OnInteractionZeroHpReceived -=
                OnInteractionZeroHpReceived;
            SteamP2PManager.Instance.OnInteractionZeroHpReceived +=
                OnInteractionZeroHpReceived;
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance == null)
                return;

            SteamP2PManager.Instance.OnInteractionRequestReceived -=
                OnInteractionRequestReceived;
            SteamP2PManager.Instance.OnInteractionZeroHpReceived -=
                OnInteractionZeroHpReceived;
        }

        protected override void OnSyncEnabled()
        {
            if (!SessionAuthorityConfig.EnableHostAuthorityInteractions)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Disabled by config");
                return;
            }

            RefreshAuthorityList();
            ResetSessionState();
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Sync enabled for " +
                $"{hostAuthorityObjectIds.Count} object id(s)");
        }

        protected override void OnSyncDisabled()
        {
            ResetSessionState();
        }

        public void ResetSessionState()
        {
            lock (sessionStateSync)
            {
                terminalLedger.Reset();
                terminalRateWindow.Clear();
                operationCounterEpoch = 0UL;
                nextOperationId = 0UL;
                rejectedDiagnosticCount = 0;
                observedAdmissionDiagnosticCount = 0;
                loggedLegacyInteractionRequest = false;
            }
        }

        public static bool ShouldRelay(WorldGameObject wgo)
        {
            HostAuthorityInteractionSync instance = Instance;
            if (instance == null || !instance.IsSyncEnabled ||
                !IsFeatureConfiguredEnabled() || IsApplying)
                return false;
            if (WGOStateSync.IsProcessingRemote)
                return false;
            if (wgo == null || string.IsNullOrEmpty(wgo.obj_id))
                return false;
            return instance.hostAuthorityObjectIds.Contains(wgo.obj_id);
        }

        public static bool IsClientRelayActive()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null &&
                   onlineCoop.IsOnlineCoopEnabled &&
                   !onlineCoop.IsHost;
        }

        /// <summary>
        /// Validate only the serialized, inert stock prologue definition. This
        /// method reads raw expressions and private ChancedStringValue storage;
        /// it never evaluates a SmartExpression or interaction condition.
        /// </summary>
        public static bool IsValidatedStockGravedSkull(WorldGameObject wgo)
        {
            try
            {
                if (wgo == null || wgo.is_player ||
                    !string.Equals(
                        wgo.obj_id,
                        StockObjectId,
                        StringComparison.Ordinal))
                {
                    return false;
                }

                ObjectDefinition definition = wgo.obj_def;
                if (definition == null ||
                    !string.Equals(
                        definition.id,
                        StockObjectId,
                        StringComparison.Ordinal) ||
                    definition.type != ObjectDefinition.ObjType.Default)
                {
                    return false;
                }

                if (!HasRawExpression(definition.hp, "3"))
                    return false;

                ToolActions actions = definition.tool_actions;
                if (actions == null ||
                    actions.action_tools == null ||
                    actions.action_tools.Count != 1 ||
                    actions.action_tools[0] != ItemDefinition.ItemType.Hand ||
                    actions.action_k == null ||
                    actions.action_k.Count != 1 ||
                    Mathf.Abs(actions.action_k[0] - 1f) > FloatEpsilon)
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(definition.work) ||
                    definition.drop_items == null ||
                    definition.drop_items.Count != 0 ||
                    definition.drop_inventory_after_remove ||
                    definition.do_drop_after_dying_anim_finished ||
                    !string.IsNullOrEmpty(definition.drop_sound) ||
                    !IsExactEmpty(definition.set_param_after_hp_0) ||
                    !IsExactEmpty(definition.add_param_after_hp_0) ||
                    !IsExactEmpty(definition.set_param_after_hp_0_end) ||
                    !IsExactEmpty(definition.add_player_param_after_hp_0) ||
                    !HasNoRawExpression(
                        definition.add_player_param_after_hp_0_k))
                {
                    return false;
                }

                if (!IsExactStaticAfterZero(definition.after_hp_0) ||
                    !string.Equals(
                        definition.script_after_hp_0,
                        StockAfterZeroScript,
                        StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(definition.craft_after_hp_0) ||
                    definition.save_variation)
                {
                    return false;
                }

                if (definition.has_craft ||
                    definition.global_craft_control_access !=
                        ObjectDefinition.GlobalControlAccess.None ||
                    !string.IsNullOrEmpty(definition.craft_preset) ||
                    definition.interaction_type !=
                        ObjectDefinition.InteractionType.None ||
                    !string.IsNullOrEmpty(definition.attached_script) ||
                    definition.check_only_interactions ||
                    definition.can_insert_zombie ||
                    definition.player_cant_work ||
                    definition.need_unlock_work)
                {
                    return false;
                }

                return IsInertInteraction(definition.pre_interaction_1) &&
                       IsInertInteraction(definition.pre_interaction_2) &&
                       IsInertInteraction(definition.interaction_1) &&
                       IsInertInteraction(definition.interaction_2);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Sends one authenticated-session terminal operation. A true result only
        /// means the reliable transport accepted the packet; it is not a durable
        /// host receipt.
        /// </summary>
        public static bool RelayZeroHpActivity(WorldGameObject wgo)
        {
            HostAuthorityInteractionSync instance = Instance;
            if (instance == null || wgo == null ||
                !ShouldRelay(wgo) || !IsClientRelayActive() ||
                !IsValidatedStockGravedSkull(wgo))
            {
                return false;
            }

            long uniqueId = wgo.unique_id;
            if (uniqueId == 0L ||
                !TryGetCurrentActorOperationSession(
                    ActorOperationSessionRole.Client,
                    out ActorOperationSessionBinding binding))
            {
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolveLocal(
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                localHandle.SteamId != binding.LocalActorSteamId ||
                !instance.TryNextOperationId(
                    binding.Epoch,
                    out ulong operationId))
            {
                return false;
            }

            if (!InteractionTerminalCodec.TrySerialize(
                    binding.Epoch,
                    operationId,
                    uniqueId,
                    StockObjectId,
                    AcceptedTerminalObjectIds,
                    out byte[] payload))
            {
                return false;
            }

            bool accepted =
                SteamP2PManager.Instance?.SendInteractionZeroHpToHost(
                    payload) == true;
            if (accepted)
            {
                CoopMod.Logger.LogInfo(
                    "[HostAuthorityInteractionSync] Relayed validated " +
                    "graved-skull terminal operation");
            }

            return accepted;
        }

        /// <summary>
        /// Consume the one campaign/world side-effect grant associated with the
        /// exact committed stock graved-skull terminal receipt for this admitted
        /// actor. This is intentionally narrower than cutscene admission: it does
        /// not authorize arbitrary scripts, retries, or scheduled work.
        /// </summary>
        internal static bool TryConsumeCommittedGravedSkullSideEffectEvidence(
            CSteamID senderID,
            CharacterActorContext actor,
            out string rejectionCode)
        {
            rejectionCode = "invalid_evidence";
            HostAuthorityInteractionSync instance = Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (instance == null || !instance.IsSyncEnabled ||
                !instance.IsHost || !IsFeatureConfiguredEnabled() ||
                senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID ||
                online == null || !online.IsOnlineCoopEnabled ||
                !online.IsHost || !online.IsRemotePlayer(senderID))
            {
                rejectionCode = "invalid_host_or_actor";
                return false;
            }

            if (!TryGetCurrentActorOperationSession(
                    ActorOperationSessionRole.Host,
                    out ActorOperationSessionBinding binding))
            {
                rejectionCode = "invalid_session";
                return false;
            }

            if (!actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure _))
            {
                rejectionCode = "stale_actor";
                return false;
            }
            actorScope.Dispose();

            // The grant belongs to the admission that committed the terminal.
            // A context without a fully minted incarnation proves nothing.
            if (!PeerSessionKeyActorExtensions.TryFromActor(
                    actor,
                    out PeerSessionKey actorIncarnation))
            {
                rejectionCode = "invalid_host_or_actor";
                return false;
            }

            InteractionTerminalEvidenceResult evidence;
            lock (instance.sessionStateSync)
            {
                evidence = instance.terminalLedger
                    .TryConsumeSideEffectEvidence(
                        binding.Epoch,
                        senderID.m_SteamID,
                        StockObjectId,
                        actorIncarnation);
            }

            if (evidence != InteractionTerminalEvidenceResult.Consumed)
            {
                rejectionCode =
                    InteractionTerminalLedger.GetDiagnosticCode(evidence);
                return false;
            }

            rejectionCode = null;
            return true;
        }

        private void OnInteractionRequestReceived(
            CSteamID senderID,
            byte[] payload)
        {
            if (!IsSyncEnabled || !IsHost ||
                !IsFeatureConfiguredEnabled())
                return;

            lock (sessionStateSync)
            {
                if (loggedLegacyInteractionRequest)
                    return;
                loggedLegacyInteractionRequest = true;
            }

            // The payload is deliberately not parsed or included in diagnostics.
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Rejected obsolete interaction relay request");
        }

        private void OnInteractionZeroHpReceived(
            CSteamID senderID,
            byte[] payload)
        {
            if (!IsSyncEnabled || !IsHost ||
                !IsFeatureConfiguredEnabled())
                return;

            // The lane budget is charged first, before the request is decoded and
            // before the replay check (S13i). The sender has passed the funnel's
            // session and lobby gate, so only an admitted member can hold a
            // slot in the eight-actor table. A replay now costs a token, which is
            // harmless: a replay is dropped without effect either way.
            if (senderID == CSteamID.Nil)
            {
                LogRejectedTerminal("invalid_session");
                return;
            }

            InteractionAdmissionDecision rate =
                EvaluateTerminalRate(senderID.m_SteamID);
            if (InteractionAdmissionPolicy.IsEnforced(rate))
            {
                LogRejectedTerminal(
                    InteractionAdmissionPolicy.GetDiagnosticCode(rate));
                return;
            }

            if (!DeserializeZeroHp(
                    payload,
                    out ulong sessionEpoch,
                    out ulong operationId,
                    out long uniqueId,
                    out string objectId))
            {
                LogRejectedTerminal("invalid_payload");
                return;
            }

            if (!TryGetCurrentActorOperationSession(
                    ActorOperationSessionRole.Host,
                    out ActorOperationSessionBinding binding) ||
                binding.Epoch != sessionEpoch ||
                senderID == CSteamID.Nil ||
                senderID.m_SteamID == binding.LocalActorSteamId)
            {
                LogRejectedTerminal("invalid_session");
                return;
            }

            if (!SteamIdCharacterResolver.TryResolve(
                    senderID,
                    out SteamIdCharacterHandle actorHandle,
                    out CharacterHandleFailure _) ||
                actorHandle.SteamId != senderID.m_SteamID ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    actorHandle,
                    out CharacterActorContext actorContext,
                    out CharacterHandleFailure _))
            {
                LogRejectedTerminal("invalid_actor");
                return;
            }

            // The receipt is filed under the exact admission that asked, so
            // its follow-up grant cannot be spent by a later incarnation.
            if (!PeerSessionKeyActorExtensions.TryFromActor(
                    actorContext,
                    out PeerSessionKey actorIncarnation))
            {
                LogRejectedTerminal("invalid_actor");
                return;
            }

            var operationKey = new InteractionTerminalOperationKey(
                senderID.m_SteamID,
                operationId);
            var objectKey = new InteractionTerminalObjectKey(
                uniqueId,
                objectId);
            InteractionTerminalLedgerDisposition preflight =
                InspectTerminalLedger(
                    sessionEpoch,
                    operationKey,
                    objectKey);
            if (InteractionTerminalLedger.IsExactReplay(preflight))
                return;
            if (preflight != InteractionTerminalLedgerDisposition.Candidate)
            {
                LogRejectedTerminal(
                    InteractionTerminalLedger.GetDiagnosticCode(preflight));
                return;
            }

            WorldGameObject wgo = ResolveTarget(uniqueId, objectId);
            if (wgo == null || !IsValidatedStockGravedSkull(wgo))
            {
                LogRejectedTerminal("invalid_target");
                return;
            }

            InteractionAdmissionDecision reach =
                InteractionAdmissionPolicy.EvaluateReach(
                    CaptureAdmissionFacts(senderID, wgo));
            if (InteractionAdmissionPolicy.IsEnforced(reach))
            {
                LogRejectedTerminal(
                    InteractionAdmissionPolicy.GetDiagnosticCode(reach));
                return;
            }
            if (reach != InteractionAdmissionDecision.Admit)
            {
                LogObservedTerminalAdmission(
                    InteractionAdmissionPolicy.GetDiagnosticCode(reach));
            }

            if (!actorContext.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure _))
            {
                LogRejectedTerminal("stale_actor");
                return;
            }

            bool reserved = false;
            using (actorScope)
            {
                try
                {
                    InteractionTerminalLedgerDisposition disposition =
                        ReserveTerminalOperation(
                            sessionEpoch,
                            operationKey,
                            objectKey,
                            actorIncarnation);
                    if (InteractionTerminalLedger.IsExactReplay(disposition))
                        return;
                    if (disposition !=
                        InteractionTerminalLedgerDisposition.Execute)
                    {
                        LogRejectedTerminal(
                            InteractionTerminalLedger.GetDiagnosticCode(
                                disposition));
                        return;
                    }

                    reserved = true;
                    using (new ApplicationScope(true))
                        wgo.DoZeroHPActivity();

                    // This in-memory receipt records only that the synchronous
                    // dispatch returned. It is neither crash-durable nor proof
                    // that a game-owned delayed animation callback completed.
                    MarkTerminalReceipt(
                        sessionEpoch,
                        operationKey,
                        InteractionTerminalReceiptState.Committed);
                }
                catch
                {
                    if (reserved)
                    {
                        MarkTerminalReceipt(
                            sessionEpoch,
                            operationKey,
                            InteractionTerminalReceiptState.Indeterminate);
                    }
                    LogRejectedTerminal("apply_exception");
                }
            }
        }

        private WorldGameObject ResolveTarget(long uniqueId, string objectId)
        {
            if (uniqueId == 0L || string.IsNullOrEmpty(objectId) ||
                !hostAuthorityObjectIds.Contains(objectId))
            {
                return null;
            }

            if (WGORegistry.Instance != null &&
                WGORegistry.Instance.TryGet(
                    uniqueId,
                    out WorldGameObject indexed) &&
                string.Equals(
                    indexed.obj_id,
                    objectId,
                    StringComparison.Ordinal))
            {
                return indexed;
            }

            List<WorldGameObject> objects =
                WGORegistry.Instance?.SnapshotAll() ??
                MainGame.me?.GetListOfWorldObjects();
            if (objects == null)
                return null;

            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject wgo = objects[i];
                if (wgo != null && wgo.unique_id == uniqueId &&
                    string.Equals(
                        wgo.obj_id,
                        objectId,
                        StringComparison.Ordinal))
                {
                    return wgo;
                }
            }

            return null;
        }

        private void RefreshAuthorityList()
        {
            hostAuthorityObjectIds.Clear();
            string raw = SessionAuthorityConfig.HostAuthorityObjectIds;
            if (string.IsNullOrEmpty(raw))
                raw = StockObjectId;

            string[] parts = raw.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string value = parts[i].Trim();
                if (!string.IsNullOrEmpty(value))
                    hostAuthorityObjectIds.Add(value);
            }
        }

        private bool TryNextOperationId(
            ulong sessionEpoch,
            out ulong operationId)
        {
            operationId = 0UL;
            if (sessionEpoch == 0UL)
                return false;

            lock (sessionStateSync)
            {
                if (operationCounterEpoch != sessionEpoch)
                {
                    operationCounterEpoch = sessionEpoch;
                    nextOperationId = 0UL;
                }
                if (nextOperationId == ulong.MaxValue)
                    return false;

                nextOperationId++;
                operationId = nextOperationId;
                return operationId != 0UL;
            }
        }

        private InteractionTerminalLedgerDisposition InspectTerminalLedger(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey)
        {
            lock (sessionStateSync)
            {
                return terminalLedger.Inspect(
                    sessionEpoch,
                    operationKey,
                    objectKey);
            }
        }

        private InteractionTerminalLedgerDisposition ReserveTerminalOperation(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalObjectKey objectKey,
            PeerSessionKey actorIncarnation)
        {
            lock (sessionStateSync)
            {
                return terminalLedger.Reserve(
                    sessionEpoch,
                    operationKey,
                    objectKey,
                    actorIncarnation);
            }
        }

        private void MarkTerminalReceipt(
            ulong sessionEpoch,
            InteractionTerminalOperationKey operationKey,
            InteractionTerminalReceiptState state)
        {
            lock (sessionStateSync)
            {
                terminalLedger.TryMark(
                    sessionEpoch,
                    operationKey,
                    state);
            }
        }

        private InteractionAdmissionDecision EvaluateTerminalRate(
            ulong actorSteamId)
        {
            long now = GetMonotonicMilliseconds();
            lock (sessionStateSync)
            {
                return InteractionAdmissionPolicy.EvaluateRate(
                    terminalRateWindow,
                    actorSteamId,
                    now);
            }
        }

        private void LogObservedTerminalAdmission(string diagnosticCode)
        {
            lock (sessionStateSync)
            {
                if (observedAdmissionDiagnosticCount >=
                    MaximumRejectedDiagnosticsPerSession)
                {
                    return;
                }
                observedAdmissionDiagnosticCount++;
            }

            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Observed terminal admission " +
                $"({diagnosticCode}); not enforced");
        }

        private void LogRejectedTerminal(string diagnosticCode)
        {
            lock (sessionStateSync)
            {
                if (rejectedDiagnosticCount >=
                    MaximumRejectedDiagnosticsPerSession)
                {
                    return;
                }
                rejectedDiagnosticCount++;
            }

            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Rejected terminal operation " +
                $"({diagnosticCode})");
        }

        private static bool TryGetCurrentActorOperationSession(
            ActorOperationSessionRole expectedRole,
            out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!SteamManager.Initialized)
                return false;

            SteamLobbyManager lobbyManager = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobbyManager?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyManager?.IsInLobby != true || lobbyId == CSteamID.Nil)
                return false;

            CSteamID localActor = SteamUser.GetSteamID();
            CSteamID lobbyOwner = SteamMatchmaking.GetLobbyOwner(lobbyId);
            if (!ActorOperationSession.TryGetCurrent(
                    lobbyId.m_SteamID,
                    localActor.m_SteamID,
                    lobbyOwner.m_SteamID,
                    out binding,
                    out ActorOperationSessionFailure _) ||
                binding == null || binding.Role != expectedRole ||
                binding.Epoch == 0UL)
            {
                binding = null;
                return false;
            }

            return true;
        }

        private static bool IsFeatureConfiguredEnabled()
        {
            return SessionAuthorityConfig.EnableHostAuthorityInteractions;
        }

        /// <summary>
        /// The host's parse of a peer's terminal request. The grammar and the
        /// accepted ids live in <see cref="InteractionTerminalCodec"/>, where a
        /// portable test executes them; this member only names the list.
        /// </summary>
        private static bool DeserializeZeroHp(
            byte[] payload,
            out ulong sessionEpoch,
            out ulong operationId,
            out long uniqueId,
            out string objectId)
        {
            return InteractionTerminalCodec.TryDeserialize(
                payload,
                AcceptedTerminalObjectIds,
                out sessionEpoch,
                out operationId,
                out uniqueId,
                out objectId);
        }

        /// <summary>
        /// One reading of a monotonic clock for the rate window. The window
        /// itself never reads time, so it stays testable.
        /// </summary>
        private static long GetMonotonicMilliseconds()
        {
            return (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
                          1000.0 /
                          System.Diagnostics.Stopwatch.Frequency);
        }

        /// <summary>
        /// The host's own view of where the acting player's avatar and the
        /// target are. Any failure to read it yields unlocated facts, which
        /// the policy reports instead of guessing a position.
        /// </summary>
        private static InteractionAdmissionFacts CaptureAdmissionFacts(
            CSteamID senderID,
            WorldGameObject target)
        {
            try
            {
                WorldGameObject actor = OnlineCoopManager.Instance
                    ?.GetRemotePlayerComponent(senderID)?.wgo;
                if (actor == null || target == null)
                    return default(InteractionAdmissionFacts);

                Vector3 actorPosition = actor.transform.position;
                Vector3 targetPosition = target.transform.position;
                bool sameZone = string.Equals(
                    actor.GetMyWorldZoneId() ?? "",
                    target.GetMyWorldZoneId() ?? "",
                    StringComparison.Ordinal);
                return new InteractionAdmissionFacts(
                    true,
                    actorPosition.x,
                    actorPosition.y,
                    targetPosition.x,
                    targetPosition.y,
                    InteractionAdmissionPolicy.DefaultMaximumRange,
                    sameZone);
            }
            catch
            {
                return default(InteractionAdmissionFacts);
            }
        }

        private static bool HasRawExpression(
            SmartExpression expression,
            string expected)
        {
            return expression != null && expression.has_expression &&
                   string.Equals(
                       expression.GetRawExpressionString(),
                       expected,
                       StringComparison.Ordinal);
        }

        private static bool HasNoRawExpression(SmartExpression expression)
        {
            return expression != null && !expression.has_expression &&
                   string.IsNullOrEmpty(
                       expression.GetRawExpressionString());
        }

        private static bool IsExactEmpty(GameRes resources)
        {
            if (resources == null || resources.Types == null ||
                resources.Types.Count != 0)
            {
                return false;
            }

            return Mathf.Abs(resources.Get("hp", 0f)) <= FloatEpsilon &&
                   Mathf.Abs(resources.Get("progress", 0f)) <= FloatEpsilon &&
                   Mathf.Abs(resources.Get("money", 0f)) <= FloatEpsilon &&
                   Mathf.Abs(resources.Get("durability", 0f)) <= FloatEpsilon;
        }

        private static bool IsExactStaticAfterZero(
            ChancedStringValue value)
        {
            if (value == null || ChancedIdField == null ||
                ChancedSecondIdField == null ||
                ChancedExpressionField == null || ChancedFlagField == null)
            {
                return false;
            }

            string firstId = ChancedIdField.GetValue(value) as string;
            string secondId = ChancedSecondIdField.GetValue(value) as string;
            SmartExpression expression =
                ChancedExpressionField.GetValue(value) as SmartExpression;
            object chancedValue = ChancedFlagField.GetValue(value);
            if (!(chancedValue is bool) || (bool)chancedValue)
                return false;

            return string.Equals(
                       firstId,
                       StockAfterZeroId,
                       StringComparison.Ordinal) &&
                   string.IsNullOrEmpty(secondId) &&
                   (expression == null ||
                    (!expression.has_expression &&
                     string.IsNullOrEmpty(
                         expression.GetRawExpressionString())));
        }

        private static bool IsInertInteraction(
            ObjectInteractionDefinition interaction)
        {
            return interaction != null &&
                   string.IsNullOrEmpty(interaction.script) &&
                   string.IsNullOrEmpty(interaction.hint) &&
                   (interaction.condition == null ||
                    (!interaction.condition.has_expression &&
                     string.IsNullOrEmpty(
                         interaction.condition.GetRawExpressionString())));
        }

    }
}
