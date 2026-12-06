using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using HarmonyLib;
using NodeCanvas.Framework;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Bind the two audited connected npc_inquisitor body_max increment nodes
    /// to a short-lived prepared owner/campaign producer adapter. All other
    /// AddPlayerParam nodes retain their native callback and the generic
    /// GameRes boundary continues to reject mixed primitives.
    /// </summary>
    [HarmonyPatch(typeof(Flow_AddPlayerParam), "RegisterPorts")]
    internal static class CampaignBodyCapacityFlowProducerPatches
    {
        private const int MaxPendingContinuations = 32;
        private const int MaxHostRequestNoncesPerActor = 32;
        private const int MaxHostFlowWaitersPerOccurrence = 16;
        private const int MaxRevisionReissues = 3;
        private const int PendingLifetimeFrames = 900;
        private const int RetryIntervalFrames = 30;
        private static readonly Dictionary<ulong, PendingContinuation> Pending =
            new Dictionary<ulong, PendingContinuation>();
        private static readonly Dictionary<CampaignBodyCapacityOccurrence, AcceptedOccurrence>
            AcceptedByHost = new Dictionary<CampaignBodyCapacityOccurrence, AcceptedOccurrence>();
        private static readonly Dictionary<ulong, Dictionary<ulong, CampaignBodyCapacityOccurrence>>
            HostRequestNonces = new Dictionary<ulong, Dictionary<ulong, CampaignBodyCapacityOccurrence>>();
        private static readonly HashSet<CampaignBodyCapacityOccurrence>
            HostOccurrencesBeingApplied = new HashSet<CampaignBodyCapacityOccurrence>();
        private static readonly Dictionary<CampaignBodyCapacityOccurrence,
            List<PendingHostFlowContinuation>> PendingHostFlowContinuations =
                new Dictionary<CampaignBodyCapacityOccurrence,
                    List<PendingHostFlowContinuation>>();
        private static ActorOperationSessionBinding acceptedHostSession;
        private static ulong acceptedHostWorldGenerationId;
        private static ActorOperationSessionBinding clientNonceSession;
        private static ulong nextClientNonce;

        private sealed class PendingContinuation
        {
            internal ulong Nonce;
            internal CampaignBodyCapacityOccurrence Occurrence;
            internal ActorOperationSessionBinding Session;
            internal LivePersonalMutationAuthority Authority;
            internal BoundProducer Producer;
            internal Flow Flow;
            internal ulong AcceptedRevision;
            internal ulong ExpectedRevision;
            internal float AcceptedBodyCapacity;
            internal ulong RetryRevision;
            internal float RetryBodyCapacity;
            internal int RevisionReissues;
            internal bool HasResult;
            internal bool AwaitingRetryBaseline;
            internal int CreatedFrame;
            internal int NextRetryFrame;
        }

        private sealed class AcceptedOccurrence
        {
            internal ulong Revision;
            internal float BodyCapacity;
            internal bool Ready;
        }

        private sealed class PendingHostFlowContinuation
        {
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal LivePersonalMutationAuthority Authority;
            internal BoundProducer Producer;
            internal Flow Flow;
        }

        /// <summary>
        /// Admission for the remote request sender. This identity/session pin is
        /// intentionally separate from the host's local mutation authority.
        /// </summary>
        internal sealed class AuthenticatedSenderAdmission
        {
            private readonly CSteamID sender;
            private readonly SteamP2PManager transport;
            private readonly SteamLobbyManager lobby;
            private readonly OnlineCoopManager online;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldPresentationMembership.PeerParticipationToken participation;
            private readonly SteamIdCharacterHandle handle;
            private readonly CharacterActorContext actorContext;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly object worldRoot;

            private AuthenticatedSenderAdmission(
                CSteamID sender,
                SteamP2PManager transport,
                SteamLobbyManager lobby,
                OnlineCoopManager online,
                ActorOperationSessionBinding session,
                WorldPresentationMembership.PeerParticipationToken participation,
                SteamIdCharacterHandle handle,
                CharacterActorContext actorContext,
                MainGame game,
                GameSave save,
                object worldRoot)
            {
                this.sender = sender;
                this.transport = transport;
                this.lobby = lobby;
                this.online = online;
                this.session = session;
                this.participation = participation;
                this.handle = handle;
                this.actorContext = actorContext;
                this.game = game;
                this.save = save;
                this.worldRoot = worldRoot;
            }

            internal static bool TryCapture(
                SteamP2PManager transport,
                CSteamID sender,
                CampaignBodyCapacityIntentMessage message,
                out AuthenticatedSenderAdmission admission)
            {
                admission = null;
                if (transport == null || sender == CSteamID.Nil || message == null ||
                    message.Kind != CampaignBodyCapacityIntentKind.Request ||
                    sender.m_SteamID != message.ActorSteamId ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance))
                    return false;

                // Save exact roots before the world-participation query, which
                // can validate callback-capable native/lobby state.
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                MainGame game = MainGame.me;
                GameSave save = game?.save;
                object worldRoot = game?.world_root;
                if (lobby == null || online == null || game == null ||
                    save == null || worldRoot == null || !MainGame.game_started ||
                    !transport.TryCaptureCampaignBodyIntentParticipant(
                        sender, out WorldPresentationMembership.PeerParticipationToken participation))
                    return false;
                ActorOperationSessionBinding session = participation.Session;
                if (session?.Role != ActorOperationSessionRole.Host ||
                    !message.MatchesSession(session) ||
                    !SteamIdCharacterResolver.TryResolve(
                        sender, out SteamIdCharacterHandle handle,
                        out CharacterHandleFailure _) ||
                    !SteamIdCharacterResolver.TryCaptureActorContext(
                        handle, out CharacterActorContext actorContext,
                        out CharacterHandleFailure _))
                    return false;

                var candidate = new AuthenticatedSenderAdmission(
                    sender, transport, lobby, online, session, participation, handle,
                    actorContext, game, save, worldRoot);
                if (!candidate.ValidateActive()) return false;
                admission = candidate;
                return true;
            }

            internal bool Matches(
                SteamP2PManager candidateTransport,
                CSteamID candidateSender,
                ActorOperationSessionBinding candidateSession,
                CampaignBodyCapacityIntentMessage message) =>
                ReferenceEquals(transport, candidateTransport) &&
                sender == candidateSender && ReferenceEquals(session, candidateSession) &&
                message != null && message.ActorSteamId == sender.m_SteamID &&
                message.MatchesSession(session);

            /// <summary>Active peer/lobby checks precede the final passive pin.</summary>
            internal bool ValidateActive()
            {
                try
                {
                    if (!IsStillCurrentPassive() ||
                        !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                        !lobby.IsInLobby ||
                        lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                        !transport.IsCurrentLobbyMember(sender) ||
                        !lobby.IsPeerCompatibilityValidated(sender) ||
                        !online.IsHost ||
                        !transport.IsCampaignBodyIntentParticipantCurrent(participation))
                        return false;
                    return IsStillCurrentPassive();
                }
                catch (Exception)
                {
                    return false;
                }
            }

            /// <summary>
            /// Callback-free exact identity, session, actor-admission and
            /// native-world fence used from within prepared mutation callbacks.
            /// </summary>
            internal bool IsStillCurrentPassive()
            {
                try
                {
                    return ReferenceEquals(transport, SteamP2PManager.Instance) &&
                        ReferenceEquals(lobby, SteamLobbyManager.Instance) &&
                        ReferenceEquals(online, OnlineCoopManager.Instance) &&
                        online.IsHost && session.Role == ActorOperationSessionRole.Host &&
                        ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                        participation != null && participation.IsCurrentPassive() &&
                        ReferenceEquals(game, MainGame.me) && MainGame.game_started &&
                        ReferenceEquals(game.save, save) &&
                        ReferenceEquals(game.world_root, worldRoot) &&
                        SteamIdCharacterResolver.IsSessionActive &&
                        actorContext.TryResume(
                            out SteamIdCharacterHandle currentHandle,
                            out CharacterHandleFailure _) &&
                        ReferenceEquals(currentHandle, handle) &&
                        currentHandle.SteamId == sender.m_SteamID;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private static readonly BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;
        private static readonly BindingFlags InstanceMethods =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly FieldInfo NodePositionField =
            FindNodePositionField();

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase __originalMethod)
        {
            MethodInfo expected = AccessTools.Method(
                typeof(Flow_AddPlayerParam), "RegisterPorts", Type.EmptyTypes);
            MethodInfo actual = __originalMethod as MethodInfo;
            if (expected == null || actual == null || !actual.Equals(expected) ||
                actual.DeclaringType != typeof(Flow_AddPlayerParam) ||
                !string.Equals(actual.Name, "RegisterPorts", StringComparison.Ordinal) ||
                actual.GetParameters().Length != 0 ||
                actual.ReturnType != typeof(void) || instructions == null)
                throw new InvalidOperationException(
                    "unsupported Flow_AddPlayerParam registration target");

            ConstructorInfo handlerConstructor = typeof(FlowHandler).GetConstructor(
                new[] { typeof(object), typeof(IntPtr) });
            MethodInfo addInput = typeof(FlowNode).GetMethod(
                "AddFlowInput", InstanceMethods, null,
                new[] { typeof(string), typeof(FlowHandler), typeof(string) }, null);
            MethodInfo bind = typeof(CampaignBodyCapacityFlowProducerPatches).GetMethod(
                nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic, null,
                new[] { typeof(FlowHandler), typeof(Flow_AddPlayerParam) }, null);
            if (handlerConstructor == null || addInput == null || bind == null)
                throw new InvalidOperationException(
                    "Flow_AddPlayerParam registration members changed");

            var code = new List<CodeInstruction>();
            var significant = new List<int>();
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction == null)
                    throw new InvalidOperationException(
                        "Flow_AddPlayerParam registration contains a null instruction");
                var copy = new CodeInstruction(instruction.opcode, instruction.operand);
                copy.labels.AddRange(instruction.labels);
                copy.blocks.AddRange(instruction.blocks);
                if (copy.opcode != OpCodes.Nop)
                    significant.Add(code.Count);
                code.Add(copy);
            }

            int handlers = 0;
            int addInputs = 0;
            int insertion = -1;
            for (int index = 0; index < significant.Count; index++)
            {
                CodeInstruction instruction = code[significant[index]];
                if (Equals(instruction.operand, addInput)) addInputs++;
                if (!Equals(instruction.operand, handlerConstructor)) continue;
                handlers++;
                if (instruction.opcode != OpCodes.Newobj || index < 1 ||
                    index + 2 >= significant.Count ||
                    code[significant[index - 1]].opcode != OpCodes.Ldftn ||
                    !Equals(code[significant[index + 1]].operand, string.Empty) ||
                    !Equals(code[significant[index + 2]].operand, addInput))
                    throw new InvalidOperationException(
                        "Flow_AddPlayerParam callback binding shape changed");
                insertion = significant[index];
            }
            if (handlers != 1 || addInputs != 1 || insertion < 0)
                throw new InvalidOperationException(
                    "Flow_AddPlayerParam must register exactly one native In callback");

            var result = new List<CodeInstruction>(code.Count + 2);
            for (int index = 0; index < code.Count; index++)
            {
                result.Add(code[index]);
                if (index != insertion) continue;
                result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                result.Add(new CodeInstruction(OpCodes.Call, bind));
            }
            return result;
        }

        private static FlowHandler Bind(
            FlowHandler native,
            Flow_AddPlayerParam node)
        {
            if (native == null || node == null)
                return native;
            return flow =>
            {
                // RegisterPorts constructs this delegate before the FlowCanvas
                // owner assigns graphAgent and before all sibling ports are
                // necessarily materialized. Pin the runtime node source when
                // the registered callback actually runs.
                var binding = new BoundProducer(node);
                if (!binding.TryHandle(flow, out bool handled))
                {
                    native(flow);
                    return;
                }
                if (!handled)
                    native(flow);
            };
        }

        internal static void HandleHostIntent(
            SteamP2PManager transport,
            CSteamID sender,
            ActorOperationSessionBinding session,
            AuthenticatedSenderAdmission senderAdmission,
            CampaignBodyCapacityIntentMessage message)
        {
            if (transport == null || sender == CSteamID.Nil || session == null ||
                session.Role != ActorOperationSessionRole.Host || message == null ||
                senderAdmission == null ||
                !senderAdmission.Matches(transport, sender, session, message) ||
                !senderAdmission.ValidateActive() ||
                message.Kind != CampaignBodyCapacityIntentKind.Request ||
                !message.MatchesSession(session) || !message.IsValid ||
                sender.m_SteamID != message.ActorSteamId ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !transport.IsStateReceiverSessionBound(session))
                return;

            if (!TryRetainOnlyCurrentHostSession(session, transport,
                    out ulong worldGenerationId))
                return;
            HostRequestNonces.TryGetValue(sender.m_SteamID,
                out Dictionary<ulong, CampaignBodyCapacityOccurrence> nonces);
            if (nonces != null && nonces.TryGetValue(message.Nonce,
                    out CampaignBodyCapacityOccurrence priorOccurrence))
            {
                if (priorOccurrence != message.Occurrence)
                {
                    SendHostResult(transport, sender, session, senderAdmission, message,
                        accepted: false);
                    return;
                }
                if (AcceptedByHost.TryGetValue(message.Occurrence,
                        out AcceptedOccurrence priorAccepted) && priorAccepted.Ready)
                {
                    if (!IsCurrentHostWorldGeneration(session, transport,
                            worldGenerationId))
                        return;
                    PlayerParitySync duplicateParity = PlayerParitySync.Instance;
                    if (duplicateParity != null)
                        duplicateParity.SendLocalSnapshot(force: true);
                    SendHostResult(transport, sender, session, senderAdmission, message,
                        accepted: true);
                }
                else if (!HostOccurrencesBeingApplied.Contains(message.Occurrence) &&
                    !AcceptedByHost.ContainsKey(message.Occurrence))
                {
                    SendHostResult(transport, sender, session, senderAdmission, message,
                        accepted: false);
                }
                return;
            }

            // Reserve the authenticated request nonce before callbacks can
            // reenter this handler with the same request.
            RememberHostNonce(sender.m_SteamID, message.Nonce,
                message.Occurrence);

            if (AcceptedByHost.TryGetValue(message.Occurrence,
                    out AcceptedOccurrence accepted) && accepted.Ready)
            {
                PlayerParitySync duplicateAcceptedParity = PlayerParitySync.Instance;
                if (duplicateAcceptedParity != null)
                    duplicateAcceptedParity.SendLocalSnapshot(force: true);
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: true);
                return;
            }

            PlayerParitySync parity = PlayerParitySync.Instance;
            if (parity == null ||
                !parity.TryGetCurrentCampaignBodyCapacity(
                    requireHost: true, out ulong revision,
                    out float currentBodyCapacity))
                return;
            if (message.ExpectedRevision != revision)
            {
                parity.SendLocalSnapshot(force: true);
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: false, canRetry: true);
                return;
            }

            if (!CampaignBodyCapacityProducerPolicy.TryGetOccurrenceSite(
                    message.Occurrence, out float x, out float y))
                return;
            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null)
            {
                LogRefusal(string.IsNullOrEmpty(error)
                    ? "the host owner authority is unavailable" : error);
                return;
            }
            bool hasCurrentCustody = MixedCharacterLiveCustody.TryGetCurrent(
                authority, out MixedCharacterLiveCustody currentCustody,
                out error);
            bool currentProjection = hasCurrentCustody &&
                parity.IsCurrentHostCampaignBodyCapacityPassive(
                    revision, currentBodyCapacity, authority, currentCustody);
            if (!currentProjection)
            {
                LogRefusal(string.IsNullOrEmpty(error)
                    ? "the current campaign body-capacity owner pin changed before the host intent"
                    : error);
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: false);
                return;
            }

            if (!senderAdmission.ValidateActive() ||
                !senderAdmission.IsStillCurrentPassive())
                return;

            // Bind the member's request to the host's accepted session, the
            // enrollment's live head, this operation and the host's own target
            // before the occurrence is reserved or any callback-capable reader
            // runs. A typed session that cannot authenticate refuses the request
            // here; an untyped session keeps the original route.
            if (MixedStatOperationBindings.TryCapture(
                    MixedStatOperationKind.InquisitorBodyIncrement,
                    message.Nonce, authority.Handle?.SteamId ?? 0UL,
                    authority.Parameters, authority.IsStillCurrentPassive,
                    sender.m_SteamID, senderAdmission.IsStillCurrentPassive,
                    session, out MixedStatOperationBinding binding,
                    out error) == MixedStatBindingStatus.Refused)
            {
                LogRefusal(error);
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: false);
                return;
            }

            if (!TryReserveHostOccurrence(message.Occurrence, session,
                    worldGenerationId))
            {
                // The exact event may already be in its native/C/R publication
                // callback. Do not acknowledge either success or refusal until
                // that one owner finishes; the member retries this same nonce.
                return;
            }

            bool changed;
            if (!PersonalBuffState.TryApplyInquisitorBodyCapacityIncrement(
                    authority, "npc_inquisitor", "npc_inquisitor", "body_max",
                    1f, x, y,
                    () => IsHostIntentCurrent(transport, session, sender, message,
                        senderAdmission, worldGenerationId, revision,
                        currentBodyCapacity, authority, currentCustody),
                    binding,
                    out MixedCharacterLiveCustody publishedCustody,
                    out changed, out error) || !changed || publishedCustody == null)
            {
                if (!string.IsNullOrEmpty(error)) LogRefusal(error);
                ReleaseHostOccurrenceReservation(message.Occurrence, session,
                    worldGenerationId);
                DiscardHostFlowContinuations(message.Occurrence, session,
                    worldGenerationId);
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: false);
                return;
            }

            // The native/C/R publication has already succeeded. Commit the
            // semantic occurrence before invoking revision, snapshot, or
            // transport callbacks so sender departure cannot make this +1
            // eligible for replay.
            if (!RecordAppliedHostOccurrence(message.Occurrence, session,
                    worldGenerationId, revision,
                    publishedCustody.BodyCapacity.Value))
            {
                LogRefusal("the applied body-capacity occurrence outlived its host world custody");
                return;
            }

            try
            {
                parity.NotifyLocalCampaignMutation();
            }
            catch (Exception ex)
            {
                LogRefusal("campaign revision callback failed after body-capacity publication: " +
                    ex.Message);
            }
            try
            {
                parity.SendLocalSnapshot(force: true);
            }
            catch (Exception ex)
            {
                LogRefusal("campaign snapshot callback failed after body-capacity publication: " +
                    ex.Message);
            }

            if (TryCapturePublishedHostProjection(parity, authority,
                    out ulong acceptedRevision, out float acceptedBody,
                    out MixedCharacterLiveCustody publishedCurrentCustody))
            {
                DrainHostFlowContinuations(message.Occurrence, session,
                    worldGenerationId, transport, acceptedRevision, acceptedBody,
                    authority, publishedCurrentCustody);
            }
            else
            {
                DiscardHostFlowContinuations(message.Occurrence, session,
                    worldGenerationId);
                LogRefusal("the applied body-capacity occurrence was retained, but the current host projection changed");
            }

            // Response eligibility is checked only after the canonical event
            // is final. A departed/re-admitted peer gets no stale response,
            // but its departure never erases the applied occurrence receipt.
            if (IsCurrentHostWorldGeneration(session, transport,
                    worldGenerationId))
                SendHostResult(transport, sender, session, senderAdmission, message,
                    accepted: true);
        }

        internal static void HandleHostResult(
            ActorOperationSessionBinding session,
            CampaignBodyCapacityIntentMessage message)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Client ||
                message == null || message.Kind != CampaignBodyCapacityIntentKind.Result ||
                message.ActorSteamId != session.LocalActorSteamId ||
                message.LobbyId != session.LobbyId ||
                message.HostSteamId != session.HostSteamId ||
                message.SessionEpoch != session.Epoch ||
                !Pending.TryGetValue(message.Nonce,
                    out PendingContinuation pending) ||
                !ReferenceEquals(pending.Session, session) ||
                pending.Occurrence != message.Occurrence)
                return;

            if (!message.Accepted)
            {
                if (message.CanRetry &&
                    message.CanonicalRevision > pending.ExpectedRevision &&
                    pending.RevisionReissues < MaxRevisionReissues)
                {
                    pending.RetryRevision = message.CanonicalRevision;
                    pending.RetryBodyCapacity = message.CanonicalBodyCapacity;
                    pending.AwaitingRetryBaseline = true;
                    pending.NextRetryFrame = Time.frameCount;
                    return;
                }

                Pending.Remove(message.Nonce);
                LogRefusal("host refused the exact campaign body-capacity occurrence");
                // The requesting player never sees the host's reason. A typed
                // session reports the refusal, an untyped one stays as it was.
                if (MixedStatOperationBindings.IsTypedSession(session))
                    ReportBindingRefusedToPlayer(pending.Authority);
                return;
            }

            pending.AcceptedRevision = message.CanonicalRevision;
            pending.AcceptedBodyCapacity = message.CanonicalBodyCapacity;
            pending.HasResult = true;
        }

        internal static void PumpPendingContinuations()
        {
            if (Pending.Count == 0) return;
            var nonces = new List<ulong>(Pending.Keys);
            for (int index = 0; index < nonces.Count; index++)
            {
                ulong nonce = nonces[index];
                if (!Pending.TryGetValue(nonce,
                        out PendingContinuation pending))
                    continue;
                if (Time.frameCount - pending.CreatedFrame > PendingLifetimeFrames ||
                    !IsPendingOwnerCurrent(pending))
                {
                    Pending.Remove(nonce);
                    continue;
                }

                if (pending.HasResult)
                {
                    PlayerParitySync parity = PlayerParitySync.Instance;
                    if (parity == null ||
                        !parity.IsCurrentInstalledCampaignBodyCapacity(
                            pending.AcceptedRevision,
                            pending.AcceptedBodyCapacity))
                        continue;
                    if (!IsPendingOwnerCurrent(pending) ||
                        !pending.Producer.IsStillCurrent(requireRunning: true))
                    {
                        Pending.Remove(nonce);
                        continue;
                    }

                    Pending.Remove(nonce);
                    pending.Producer.Continue(pending.Flow);
                    continue;
                }

                if (pending.AwaitingRetryBaseline)
                {
                    PlayerParitySync parity = PlayerParitySync.Instance;
                    if (parity == null ||
                        !parity.IsCurrentInstalledCampaignBodyCapacity(
                            pending.RetryRevision, pending.RetryBodyCapacity))
                        continue;
                    if (!IsPendingOwnerCurrent(pending) ||
                        !pending.Producer.IsStillCurrent(requireRunning: true) ||
                        pending.RetryRevision == 0UL ||
                        nextClientNonce == ulong.MaxValue)
                    {
                        Pending.Remove(nonce);
                        continue;
                    }

                    Pending.Remove(nonce);
                    pending.Nonce = ++nextClientNonce;
                    pending.ExpectedRevision = pending.RetryRevision;
                    pending.RetryRevision = 0UL;
                    pending.RetryBodyCapacity = 0f;
                    pending.RevisionReissues++;
                    pending.AwaitingRetryBaseline = false;
                    pending.HasResult = false;
                    pending.CreatedFrame = Time.frameCount;
                    pending.NextRetryFrame = Time.frameCount + RetryIntervalFrames;
                    Pending[pending.Nonce] = pending;
                    SendPendingRequest(pending);
                    continue;
                }

                if (Time.frameCount < pending.NextRetryFrame) continue;
                pending.NextRetryFrame = Time.frameCount + RetryIntervalFrames;
                SendPendingRequest(pending);
            }
        }

        private static bool TryQueueClientContinuation(
            BoundProducer producer,
            Flow flow,
            CampaignBodyCapacityOccurrence occurrence,
            LivePersonalMutationAuthority authority)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            PlayerParitySync parity = PlayerParitySync.Instance;
            if (transport == null || Pending.Count >= MaxPendingContinuations ||
                parity == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                session.Role != ActorOperationSessionRole.Client ||
                !producer.IsStillCurrent(requireRunning: true) ||
                !authority.IsStillCurrentPassive() ||
                !parity.TryGetCurrentCampaignBodyCapacity(
                    requireHost: false, out ulong revision, out _))
            {
                LogRefusal("the client source, session, or installed campaign projection is unavailable");
                return false;
            }

            if (!ReferenceEquals(clientNonceSession, session))
            {
                clientNonceSession = session;
                nextClientNonce = 0UL;
                Pending.Clear();
            }
            if (nextClientNonce == ulong.MaxValue)
            {
                LogRefusal("the campaign body-capacity request nonce space was exhausted");
                return false;
            }
            ulong nonce = ++nextClientNonce;
            var pending = new PendingContinuation
            {
                Nonce = nonce,
                Occurrence = occurrence,
                Session = session,
                Authority = authority,
                Producer = producer,
                Flow = flow,
                ExpectedRevision = revision,
                CreatedFrame = Time.frameCount,
                NextRetryFrame = Time.frameCount + RetryIntervalFrames
            };
            Pending.Add(nonce, pending);
            if (!SendPendingRequest(pending))
            {
                // Keep the exact continuation bounded and retry only while its
                // graph, actor, session and source roots remain current.
                pending.NextRetryFrame = Time.frameCount + RetryIntervalFrames;
            }
            return true;
        }

        private static bool SendPendingRequest(PendingContinuation pending)
        {
            if (pending == null || !IsPendingOwnerCurrent(pending) ||
                !CampaignBodyCapacityIntentMessage.TryCreateRequest(
                    pending.Session, pending.Nonce,
                    pending.ExpectedRevision,
                    pending.Occurrence,
                    out CampaignBodyCapacityIntentMessage message))
                return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null && transport.TrySendCampaignBodyCapacityIntent(
                message, pending.Session,
                () => IsPendingOwnerCurrent(pending) &&
                    pending.Producer.IsStillCurrent(requireRunning: true));
        }

        private static void SendHostResult(
            SteamP2PManager transport,
            CSteamID target,
            ActorOperationSessionBinding session,
            AuthenticatedSenderAdmission senderAdmission,
            CampaignBodyCapacityIntentMessage request,
            bool accepted,
            bool canRetry = false)
        {
            PlayerParitySync parity = PlayerParitySync.Instance;
            if (transport == null || parity == null || senderAdmission == null ||
                !senderAdmission.Matches(transport, target, session, request) ||
                !senderAdmission.ValidateActive())
            {
                LogRefusal("the host result transport or parity owner is unavailable");
                return;
            }
            if (!parity.TryGetCurrentCampaignBodyCapacity(
                    requireHost: true, out ulong revision, out float bodyCapacity))
            {
                LogRefusal("the host result has no current campaign body-capacity projection");
                return;
            }
            if (!CampaignBodyCapacityIntentMessage.TryCreateResult(
                    session, request.ActorSteamId, request.Nonce,
                    request.Occurrence, accepted, canRetry, revision, bodyCapacity,
                    out CampaignBodyCapacityIntentMessage response))
            {
                LogRefusal("the typed campaign body-capacity result failed validation");
                return;
            }

            if (LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority, out _) !=
                LivePersonalMutationResolution.Authorized || authority == null)
            {
                LogRefusal("the host result owner authority is no longer current");
                return;
            }

            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody custody, out _))
            {
                LogRefusal("the host result has no current mixed-stat custody");
                return;
            }
            if (!senderAdmission.ValidateActive() ||
                !senderAdmission.IsStillCurrentPassive())
                return;
            if (!transport.TrySendCampaignBodyCapacityResult(
                response, session, target,
                () => senderAdmission.IsStillCurrentPassive() &&
                    ReferenceEquals(acceptedHostSession, session) &&
                    parity.IsCurrentHostCampaignBodyCapacityPassive(
                        revision, bodyCapacity, authority, custody)))
            {
                bool sessionCurrent = ReferenceEquals(acceptedHostSession, session);
                bool projectionCurrent =
                    parity.IsCurrentHostCampaignBodyCapacityPassive(
                        revision, bodyCapacity, authority, custody);
                LogRefusal("the host result changed before the bounded transport send " +
                    "(session=" + sessionCurrent + ", projection=" +
                    projectionCurrent + ")");
            }
        }

        private static bool IsHostIntentCurrent(
            SteamP2PManager transport,
            ActorOperationSessionBinding session,
            CSteamID sender,
            CampaignBodyCapacityIntentMessage message,
            AuthenticatedSenderAdmission senderAdmission,
            ulong expectedWorldGenerationId,
            ulong expectedRevision,
            float expectedBodyCapacity,
            LivePersonalMutationAuthority authority,
            MixedCharacterLiveCustody custody)
        {
            PlayerParitySync parity = PlayerParitySync.Instance;
            return parity != null &&
                parity.IsCurrentHostCampaignBodyCapacityPassive(
                    expectedRevision, expectedBodyCapacity, authority, custody) &&
                transport != null && session != null && message != null &&
                IsCurrentHostWorldGeneration(session, transport,
                    expectedWorldGenerationId) &&
                ReferenceEquals(transport, SteamP2PManager.Instance) &&
                ReferenceEquals(acceptedHostSession, session) &&
                transport.IsStateReceiverSessionBound(session) &&
                senderAdmission != null &&
                senderAdmission.Matches(transport, sender, session, message) &&
                senderAdmission.IsStillCurrentPassive() &&
                authority != null && authority.IsStillCurrentPassive() &&
                message.IsValid && message.Kind == CampaignBodyCapacityIntentKind.Request &&
                message.ActorSteamId == sender.m_SteamID &&
                message.SessionEpoch == session.Epoch &&
                message.ExpectedRevision == expectedRevision;
        }

        private static bool IsPendingOwnerCurrent(PendingContinuation pending)
        {
            if (pending == null || pending.Session == null ||
                pending.Authority == null || pending.Producer == null)
                return false;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null &&
                transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) &&
                ReferenceEquals(session, pending.Session) &&
                session.Role == ActorOperationSessionRole.Client &&
                pending.Authority.ValidateActive() &&
                pending.Authority.IsStillCurrentPassive() &&
                pending.Producer.IsStillCurrent(requireRunning: true) &&
                ReferenceEquals(clientNonceSession, session);
        }

        // The retained host occurrence/nonce tables are per world, not per
        // application session: a synchronized load can replace the native world
        // while the authenticated session object stays identical, and the same
        // fixed Inquisitor node may legitimately fire again in the successor
        // world. A missing native-root proof is not generation zero and must not
        // clear accepted custody; only a positively admitted generation can
        // replace the current table.
        private static bool TryRetainOnlyCurrentHostSession(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            out ulong worldGenerationId)
        {
            worldGenerationId = 0UL;
            if (session == null || transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out object sessionNamespace, out worldGenerationId) ||
                worldGenerationId == 0UL ||
                !ReferenceEquals(sessionNamespace, session))
                return false;

            if (ReferenceEquals(acceptedHostSession, session) &&
                acceptedHostWorldGenerationId == worldGenerationId) return true;
            acceptedHostSession = session;
            acceptedHostWorldGenerationId = worldGenerationId;
            AcceptedByHost.Clear();
            HostRequestNonces.Clear();
            HostOccurrencesBeingApplied.Clear();
            PendingHostFlowContinuations.Clear();
            return true;
        }

        private static bool IsCurrentHostWorldGeneration(
            ActorOperationSessionBinding session, SteamP2PManager transport,
            ulong expectedWorldGenerationId)
        {
            return session != null && transport != null &&
                expectedWorldGenerationId != 0UL &&
                transport.TryGetActiveWorldGenerationNamespace(
                    out object sessionNamespace, out ulong generationId) &&
                generationId == expectedWorldGenerationId &&
                ReferenceEquals(sessionNamespace, session);
        }

        private static bool IsHostWorldCustodyCurrent(
            ActorOperationSessionBinding session, ulong worldGenerationId)
        {
            return session != null && worldGenerationId != 0UL &&
                ReferenceEquals(acceptedHostSession, session) &&
                acceptedHostWorldGenerationId == worldGenerationId;
        }

        private static void RememberHostNonce(
            ulong actorSteamId,
            ulong nonce,
            CampaignBodyCapacityOccurrence occurrence)
        {
            if (!HostRequestNonces.TryGetValue(actorSteamId,
                    out Dictionary<ulong, CampaignBodyCapacityOccurrence> values))
            {
                values = new Dictionary<ulong, CampaignBodyCapacityOccurrence>();
                HostRequestNonces.Add(actorSteamId, values);
            }
            if (values.ContainsKey(nonce)) return;
            if (values.Count >= MaxHostRequestNoncesPerActor)
            {
                ulong oldest = ulong.MaxValue;
                foreach (ulong priorNonce in values.Keys)
                    if (priorNonce < oldest) oldest = priorNonce;
                if (oldest != ulong.MaxValue) values.Remove(oldest);
            }
            values.Add(nonce, occurrence);
        }

        private static bool TryReserveHostOccurrence(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session, ulong worldGenerationId)
        {
            if (!IsHostWorldCustodyCurrent(session, worldGenerationId) ||
                AcceptedByHost.ContainsKey(occurrence) ||
                HostOccurrencesBeingApplied.Contains(occurrence))
                return false;
            return HostOccurrencesBeingApplied.Add(occurrence);
        }

        private static void ReleaseHostOccurrenceReservation(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session, ulong worldGenerationId)
        {
            if (!IsHostWorldCustodyCurrent(session, worldGenerationId)) return;
            HostOccurrencesBeingApplied.Remove(occurrence);
        }

        private static bool RecordAppliedHostOccurrence(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session, ulong worldGenerationId,
            ulong revision,
            float bodyCapacity)
        {
            if (!IsHostWorldCustodyCurrent(session, worldGenerationId)) return false;
            AcceptedByHost[occurrence] = new AcceptedOccurrence
            {
                Revision = revision,
                BodyCapacity = bodyCapacity,
                Ready = true
            };
            ReleaseHostOccurrenceReservation(occurrence, session,
                worldGenerationId);
            return true;
        }

        private static bool TryCapturePublishedHostProjection(
            PlayerParitySync parity,
            LivePersonalMutationAuthority authority,
            out ulong revision,
            out float bodyCapacity,
            out MixedCharacterLiveCustody custody)
        {
            revision = 0UL;
            bodyCapacity = 0f;
            custody = null;
            return parity != null && authority != null &&
                authority.IsStillCurrentPassive() &&
                parity.TryGetCurrentCampaignBodyCapacity(
                    requireHost: true, out revision, out bodyCapacity) &&
                MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out custody, out _) &&
                parity.IsCurrentHostCampaignBodyCapacityPassive(
                    revision, bodyCapacity, authority, custody);
        }

        private static bool TryQueueHostFlowContinuation(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session,
            ulong worldGenerationId,
            SteamP2PManager transport,
            LivePersonalMutationAuthority authority,
            BoundProducer producer,
            Flow flow)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                authority == null || producer == null ||
                !IsHostWorldCustodyCurrent(session, worldGenerationId) ||
                !HostOccurrencesBeingApplied.Contains(occurrence) ||
                !authority.IsStillCurrentPassive() ||
                !producer.IsStillCurrent(requireRunning: true) ||
                !IsCurrentHostWorldGeneration(session, transport,
                    worldGenerationId))
                return false;

            if (!PendingHostFlowContinuations.TryGetValue(occurrence,
                    out List<PendingHostFlowContinuation> waiters))
            {
                waiters = new List<PendingHostFlowContinuation>();
                PendingHostFlowContinuations.Add(occurrence, waiters);
            }
            if (waiters.Count >= MaxHostFlowWaitersPerOccurrence)
                return false;
            waiters.Add(new PendingHostFlowContinuation
            {
                Session = session,
                WorldGenerationId = worldGenerationId,
                Authority = authority,
                Producer = producer,
                Flow = flow
            });
            return true;
        }

        private static void DrainHostFlowContinuations(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session,
            ulong worldGenerationId,
            SteamP2PManager transport,
            ulong revision,
            float bodyCapacity,
            LivePersonalMutationAuthority originalAuthority,
            MixedCharacterLiveCustody publishedCustody)
        {
            if (!IsHostWorldCustodyCurrent(session, worldGenerationId) ||
                !IsCurrentHostWorldGeneration(session, transport,
                    worldGenerationId))
                return;
            if (!PendingHostFlowContinuations.TryGetValue(occurrence,
                    out List<PendingHostFlowContinuation> waiters))
                return;
            PendingHostFlowContinuations.Remove(occurrence);
            PlayerParitySync parity = PlayerParitySync.Instance;
            if (waiters == null || parity == null) return;
            for (int index = 0; index < waiters.Count; index++)
            {
                PendingHostFlowContinuation waiter = waiters[index];
                if (waiter == null || !ReferenceEquals(waiter.Session, session) ||
                    waiter.WorldGenerationId != worldGenerationId ||
                    !IsHostWorldCustodyCurrent(session, worldGenerationId) ||
                    !ReferenceEquals(acceptedHostSession, session) ||
                    !ReferenceEquals(waiter.Authority?.Player, originalAuthority?.Player) ||
                    !ReferenceEquals(waiter.Authority?.Data, originalAuthority?.Data) ||
                    !ReferenceEquals(waiter.Authority?.Parameters, originalAuthority?.Parameters) ||
                    waiter.Authority == null ||
                    !waiter.Authority.IsStillCurrentPassive() ||
                    !waiter.Producer.IsStillCurrent(requireRunning: true) ||
                    !parity.IsCurrentHostCampaignBodyCapacityPassive(
                        revision, bodyCapacity, waiter.Authority, publishedCustody) ||
                    !IsCurrentHostWorldGeneration(session, transport,
                        worldGenerationId))
                    continue;
                waiter.Producer.Continue(waiter.Flow);
            }
        }

        private static void DiscardHostFlowContinuations(
            CampaignBodyCapacityOccurrence occurrence,
            ActorOperationSessionBinding session, ulong worldGenerationId)
        {
            if (!IsHostWorldCustodyCurrent(session, worldGenerationId)) return;
            PendingHostFlowContinuations.Remove(occurrence);
        }

        private sealed class BoundProducer
        {
            private readonly Flow_AddPlayerParam node;
            private readonly ValueInput<string> parameter;
            private readonly ValueInput<float> amount;
            private readonly FlowOutput output;
            private readonly Graph graph;
            private readonly FlowScriptController controller;
            private readonly CustomFlowScript script;
            private readonly Transform sourceTransform;
            private readonly GameObject sourceObject;
            private readonly string scriptName;
            private readonly string graphName;
            private readonly float positionX;
            private readonly float positionY;

            internal BoundProducer(Flow_AddPlayerParam node)
            {
                this.node = node;
                parameter = node.GetInputPort("Param name") as ValueInput<string>;
                amount = node.GetInputPort("Value") as ValueInput<float>;
                output = node.GetOutputPort("Out") as FlowOutput;
                graph = node.graph;
                controller = node.graphAgent as FlowScriptController;
                script = controller == null
                    ? null
                    : controller.GetComponent<CustomFlowScript>();
                sourceTransform = controller == null ? null : controller.transform;
                sourceObject = controller == null ? null : controller.gameObject;
                scriptName = script?.script_name ?? string.Empty;
                graphName = graph == null ? string.Empty : graph.name;
                if (!TryReadNodePosition(node, out Vector2 position))
                {
                    positionX = float.NaN;
                    positionY = float.NaN;
                }
                else
                {
                    positionX = position.x;
                    positionY = position.y;
                }
            }

            internal bool TryHandle(Flow flow, out bool handled)
            {
                handled = false;
                if (!CampaignBodyCapacityProducerPolicy.TryGetOccurrence(
                        scriptName, graphName,
                        parameter == null || parameter.isConnected
                            ? string.Empty : parameter.value,
                        amount == null || amount.isConnected
                            ? float.NaN : amount.value,
                        positionX, positionY,
                        out CampaignBodyCapacityOccurrence occurrence))
                    return false;

                handled = true;
                LivePersonalMutationResolution resolution =
                    LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                        out LivePersonalMutationAuthority authority,
                        out string error);
                if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
                {
                    handled = false;
                    return true;
                }
                if (resolution != LivePersonalMutationResolution.Authorized ||
                    authority == null || output == null ||
                    !IsStillCurrent())
                {
                    LogRefusal(error);
                    return true;
                }

                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null || !transport.TryGetStateReceiverSession(
                        out ActorOperationSessionBinding session))
                {
                    if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                    {
                        // The campaign may still be on its ordinary offline
                        // native route. An enabled coop session without an
                        // application binding is never allowed to fall through.
                        handled = false;
                        return true;
                    }
                    LogRefusal("the current multiplayer application session is unavailable");
                    return true;
                }
                if (session.Role == ActorOperationSessionRole.Host)
                {
                    HandleLocalHostOccurrence(
                        session, occurrence, authority, this, flow, out error);
                    if (!string.IsNullOrEmpty(error)) LogRefusal(error);
                    return true;
                }

                TryQueueClientContinuation(this, flow, occurrence, authority);
                return true;
            }

            internal void Continue(Flow flow)
            {
                if (continued || output == null ||
                    !IsStillCurrent(requireRunning: true))
                    return;
                continued = true;
                output.Call(flow);
            }

            private bool continued;

            internal bool IsStillCurrent(bool requireRunning)
            {
                if (node == null || graph == null || controller == null ||
                    script == null || sourceTransform == null || sourceObject == null ||
                    parameter == null || amount == null || output == null ||
                    !controller.enabled || !controller.gameObject.activeInHierarchy ||
                    !script.enabled ||
                    !ReferenceEquals(node.graph, graph) ||
                    !ReferenceEquals(node.graphAgent, controller) ||
                    !ReferenceEquals(controller.graph, graph) ||
                    !ReferenceEquals(graph.agent, controller) ||
                    !ReferenceEquals(controller.transform, sourceTransform) ||
                    !ReferenceEquals(controller.gameObject, sourceObject) ||
                    !ReferenceEquals(script.gameObject, sourceObject) ||
                    !string.Equals(script.script_name, scriptName, StringComparison.Ordinal) ||
                    !string.Equals(graph.name, graphName, StringComparison.Ordinal) ||
                    !ReferenceEquals(node.GetInputPort("Param name"), parameter) ||
                    !ReferenceEquals(node.GetInputPort("Value"), amount) ||
                    !ReferenceEquals(node.GetOutputPort("Out"), output) ||
                    parameter.isConnected || amount.isConnected ||
                    !string.Equals(parameter.value, "body_max", StringComparison.Ordinal) ||
                    amount.value != 1f ||
                    !TryReadNodePosition(node, out Vector2 position) ||
                    position.x != positionX || position.y != positionY)
                    return false;

                return !requireRunning || (graph.isRunning && !graph.isPaused);
            }

            private bool IsStillCurrent() => IsStillCurrent(requireRunning: true);
        }

        private static void HandleLocalHostOccurrence(
            ActorOperationSessionBinding session,
            CampaignBodyCapacityOccurrence occurrence,
            LivePersonalMutationAuthority authority,
            BoundProducer producer,
            Flow flow,
            out string error)
        {
            error = "host Inquisitor body-capacity occurrence was not admitted";
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                authority == null)
                return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding currentSession) ||
                !ReferenceEquals(currentSession, session) ||
                !TryRetainOnlyCurrentHostSession(session, transport,
                    out ulong worldGenerationId))
                return;

            if (producer == null || !producer.IsStillCurrent(requireRunning: true))
                return;
            if (AcceptedByHost.TryGetValue(occurrence,
                    out AcceptedOccurrence acceptedOccurrence))
            {
                if (!acceptedOccurrence.Ready)
                {
                    if (HostOccurrencesBeingApplied.Contains(occurrence) &&
                        TryQueueHostFlowContinuation(
                            occurrence, session, worldGenerationId, transport,
                            authority, producer, flow))
                        error = string.Empty;
                    return;
                }
                PlayerParitySync acceptedParity = PlayerParitySync.Instance;
                if (acceptedParity == null ||
                    !authority.IsStillCurrentPassive() ||
                    !producer.IsStillCurrent(requireRunning: true) ||
                    !acceptedParity.TryGetCurrentCampaignBodyCapacity(
                        requireHost: true, out ulong existingRevision,
                        out float existingBodyCapacity) ||
                    !MixedCharacterLiveCustody.TryGetCurrent(
                        authority, out MixedCharacterLiveCustody acceptedCustody, out _) ||
                    !acceptedParity.IsCurrentHostCampaignBodyCapacityPassive(
                        existingRevision, existingBodyCapacity, authority, acceptedCustody) ||
                    !IsCurrentHostWorldGeneration(session, transport,
                        worldGenerationId))
                    return;
                producer.Continue(flow);
                error = string.Empty;
                return;
            }

            if (!CampaignBodyCapacityProducerPolicy.TryGetOccurrenceSite(
                    occurrence, out float x, out float y))
                return;
            PlayerParitySync parity = PlayerParitySync.Instance;
            if (parity == null ||
                !parity.TryGetCurrentCampaignBodyCapacity(
                    requireHost: true, out ulong expectedRevision,
                    out float expectedBodyCapacity) ||
                !MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody currentCustody,
                    out error) ||
                !parity.IsCurrentHostCampaignBodyCapacityPassive(
                    expectedRevision, expectedBodyCapacity, authority,
                    currentCustody))
                return;
            // The host's own player started this occurrence. Bind it to the
            // accepted session, the enrollment's live head, this operation and the
            // exact target before the occurrence is reserved. A refusal reports to
            // the player; an untyped session keeps the original route.
            if (MixedStatOperationBindings.TryCapture(
                    MixedStatOperationKind.InquisitorBodyIncrement,
                    (ulong)(byte)occurrence,
                    authority.Handle?.SteamId ?? 0UL, authority.Parameters,
                    authority.IsStillCurrentPassive, 0UL,
                    () => producer.IsStillCurrent(requireRunning: true),
                    session, out MixedStatOperationBinding binding,
                    out error) == MixedStatBindingStatus.Refused)
            {
                ReportBindingRefusedToPlayer(authority);
                return;
            }

            if (!TryReserveHostOccurrence(occurrence, session, worldGenerationId))
            {
                if (HostOccurrencesBeingApplied.Contains(occurrence) &&
                    TryQueueHostFlowContinuation(
                        occurrence, session, worldGenerationId, transport,
                        authority, producer, flow))
                    error = string.Empty;
                else
                    error = "the exact Inquisitor occurrence is already being applied";
                return;
            }
            if (!PersonalBuffState.TryApplyInquisitorBodyCapacityIncrement(
                    authority, "npc_inquisitor", "npc_inquisitor", "body_max",
                    1f, x, y,
                    () => ReferenceEquals(acceptedHostSession, session) &&
                        IsCurrentHostWorldGeneration(session, transport,
                            worldGenerationId) &&
                        transport.IsStateReceiverSessionBound(session) &&
                        authority.IsStillCurrentPassive() &&
                        parity.IsCurrentHostCampaignBodyCapacityPassive(
                            expectedRevision, expectedBodyCapacity, authority,
                            currentCustody) &&
                        producer.IsStillCurrent(requireRunning: true),
                    binding,
                    out MixedCharacterLiveCustody publishedCustody,
                    out bool changed, out error) || !changed ||
                publishedCustody == null)
            {
                ReleaseHostOccurrenceReservation(occurrence, session,
                    worldGenerationId);
                DiscardHostFlowContinuations(occurrence, session,
                    worldGenerationId);
                // Tell the player only when the failure is the binding's own: the
                // head moved, the session or enrollment changed, or a typed
                // campaign appeared. Every other failure keeps today's silence.
                if (!binding.TryRecheckActive(out _))
                    ReportBindingRefusedToPlayer(authority);
                return;
            }

            // Reserve the semantic occurrence immediately after the verified
            // native/C/R/buff publication and before any revision or transport
            // callback can reenter the same source on another peer.
            if (!RecordAppliedHostOccurrence(occurrence, session,
                    worldGenerationId, expectedRevision,
                    publishedCustody.BodyCapacity.Value))
            {
                error = "the applied body-capacity occurrence outlived its host world custody";
                return;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            try
            {
                parity.NotifyLocalCampaignMutation();
            }
            catch (Exception ex)
            {
                LogRefusal("campaign revision callback failed after local body-capacity publication: " +
                    ex.Message);
            }
            if (online?.IsHost == true && online.IsOnlineCoopEnabled)
            {
                try
                {
                    parity.SendLocalSnapshot(force: true);
                }
                catch (Exception ex)
                {
                    LogRefusal("campaign snapshot callback failed after local body-capacity publication: " +
                        ex.Message);
                }
            }

            if (!TryCapturePublishedHostProjection(parity, authority,
                    out ulong acceptedRevision, out float acceptedBody,
                    out MixedCharacterLiveCustody latestCustody) ||
                !producer.IsStillCurrent(requireRunning: true) ||
                !IsHostWorldCustodyCurrent(session, worldGenerationId) ||
                !IsCurrentHostWorldGeneration(session, transport,
                    worldGenerationId))
            {
                DiscardHostFlowContinuations(occurrence, session,
                    worldGenerationId);
                error = "the applied body-capacity occurrence was retained, but its current Flow continuation changed";
                return;
            }
            if (!changed)
            {
                error = "host body-capacity producer did not change the canonical campaign value";
                return;
            }
            producer.Continue(flow);
            DrainHostFlowContinuations(
                occurrence, session, worldGenerationId, transport,
                acceptedRevision, acceptedBody, authority, latestCustody);
            error = string.Empty;
        }

        private static bool TryReadNodePosition(FlowNode node, out Vector2 position)
        {
            position = default(Vector2);
            if (node == null || NodePositionField == null)
                return false;
            try
            {
                object value = NodePositionField.GetValue(node);
                if (!(value is Vector2)) return false;
                position = (Vector2)value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static FieldInfo FindNodePositionField()
        {
            for (Type current = typeof(FlowNode); current != null;
                 current = current.BaseType)
            {
                FieldInfo field = current.GetField("_position", InstanceFields);
                if (field != null && field.FieldType == typeof(Vector2))
                    return field;
            }
            return null;
        }

        private const int RefusalFeedbackFrames = 120;
        private static int lastRefusalFeedbackFrame = -RefusalFeedbackFrames;

        // Feedback for an Inquisitor increment the typed campaign refused: the
        // game's own floating bubble over the character plus one short chat line.
        // A refused occurrence can repeat, so notices within a couple of seconds
        // share one. The notice never decides anything and never throws.
        private static void ReportBindingRefusedToPlayer(
            LivePersonalMutationAuthority authority)
        {
            int frame = Time.frameCount;
            if (frame >= lastRefusalFeedbackFrame &&
                frame - lastRefusalFeedbackFrame < RefusalFeedbackFrames)
                return;
            lastRefusalFeedbackFrame = frame;

            try
            {
                WorldGameObject player = authority?.Player;
                if (player != null)
                    EffectBubblesManager.ShowImmediately(
                        player.bubble_pos,
                        "Wait a moment",
                        EffectBubblesManager.BubbleColor.Red,
                        true,
                        -1f,
                        false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CampaignBodyCapacity] The refusal bubble could not be shown: " +
                    ex.Message);
            }

            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    "[System] The Inquisitor's reward was not applied because the " +
                    "shared campaign changed. Try again in a moment.");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CampaignBodyCapacity] The refusal chat line could not be shown: " +
                    ex.Message);
            }
        }

        private static void LogRefusal(string error)
        {
            CoopMod.Logger.LogWarning(
                "[CampaignBodyCapacity] Deferred connected Inquisitor capacity increment: " +
                (error ?? "producer or actor authority changed"));
        }
    }
}
