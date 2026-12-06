using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Synchronizes NPC interactions (donkey intro, Gerry talk, etc.) between online coop players.
    ///
    /// Problem: FlowScript cutscenes triggered via WGO interaction don't go through
    /// GS.RunFlowScript or AttachFlowScript — they use FireEvent -> _fsc.SendEvent,
    /// which isn't hooked by <see cref="CutsceneSyncPatches"/>. Result: one player sees
    /// the donkey cutscene + walk-off + corpse, the other sees nothing. Save state
    /// diverges.
    ///
    /// Solution: Intercept <see cref="WorldGameObject.Interact"/> on NPCs and broadcast
    /// enough identity info (custom_tag + obj_id + position) for the other peer to
    /// resolve its copy. The host validates story-critical donkey interactions, then
    /// the requesting client runs the player-bound FlowScript and temporarily becomes
    /// the visual source for the donkey. Other players observe it through dialogue and
    /// visual sync without running a second copy against the wrong player context.
    /// </summary>
    [HarmonyPatch]
    public static partial class NpcInteractionSyncPatches
    {
        private const float ApprovedDonkeyStartupRetrySeconds = 0.5f;
        private const int MaxConcurrentInteractionDiagnostics = 16;
        private const int MaxDeferredDialogueOps = 64;
        private static ApprovedDonkeyInteractionToken approvedDonkeyInteractionToken;
        private static bool isLocalNpcInteractionActive;
        private static CharacterActorContext localNpcInteractionActor;
        private static float localNpcInteractionStartedAt;
        private static string localNpcInteractionTag = "";
        private static string localNpcInteractionObjId = "";
        // The one selected observed interaction (P2). It is the only
        // remote owner that holds the native presentation. Every other remote
        // owner keeps a RetainedNpcObservationRecord (Retention.cs), and departure
        // and session boundaries release those records through the peer hub.
        private static CSteamID observedNpcInteractionSender = CSteamID.Nil;
        private static CharacterActorContext observedNpcInteractionActor;
        private static float observedNpcInteractionStartedAt;
        private static string observedNpcInteractionTag = "";
        private static string observedNpcInteractionObjId = "";
        private static bool observedNpcInteractionParticipating;
        private static bool observedNpcInteractionMirrorsLocalExecution;
        private static object observedNpcPresentationIdentity;
        private static ObservedMovementPresentation observedNpcMovementPresentation;
        private static object observedNpcMovementPresentationIdentity;
        private static CutsceneSyncPatches.ObservedControlLease
            observedNpcInteractionControlLease;
        private const float NpcInteractionActivationDistance = 350f;
        private const float PendingNpcInteractionTimeout = 20f;
        private const float DeferredFastForwardStepTimeout = 2f;
        private const float DeferredFastForwardStepDelay = 0.08f;
        private const float ClientDonkeyRequestTimeout = 8f;
        private const float NpcAnimationWindowTimeout = 120f;
        private const float CompletionSettleSeconds = 0.35f;
        private const float CompletionMaxWaitSeconds = 20f;
        private const float MovingActorReleaseSeconds = 3f;
        private const string FirstDonkeyQuestId = "go_to_talk_with_donkey_first_time";
        private const string FirstDonkeyIntroEvent = "intro";
        private const string MetDonkeyPlayerParam = "met_donkey";
        private const string FirstCemeteryQuestId =
            "go_to_graveyard_and_talk_with_skull";
        private const string CemeteryGerryObjId = "talking_skull";
        private const string CemeteryTutorialEvent = "tutor_cemetery";
        private const string CemeteryWaitParam = "skull_wait_in_cemetery";
        private const string FirstBurialWaitParam = "waiting_for_first_bureal";
        private const string BishopObjId = "npc_bishop";
        private const string BishopIntroEvent = "intro";
        private const string MetBishopPlayerParam = "met_bishop";
        private const string ChurchLevelPlayerParam = "church_level";
        private const string GraveToolsPlayerParam =
            "take_tools_from_grave_chest";
        private const string GraveToolsQuestId =
            "take_tools_from_grave_chest";
        private const string BishopQualityTaskId = "bishop_5_qual";
        private const string KrezvoldObjId = "npc_blacksmith";
        private const string KrezvoldTaskId = "blacksmith_slimes";
        private const string KrezvoldLetterIntroEvent = "intro";
        private const string HoradricObjId = "npc_tavern owner";
        private const string HoradricLetterTaskId = "horadric_letter";
        private const string HoradricAfterSlimeEvent = "after_slime";
        private const string HoradricLetterReadyParam = "letter_to_bs";

        private static PendingRemoteNpcInteraction pendingRemoteNpcInteraction;
        private static bool clientDonkeyRequestPending;
        private static float clientDonkeyRequestSentAt;
        private static CharacterActorContext clientDonkeyRequestActor;
        private static CSteamID clientDonkeyRequestHost = CSteamID.Nil;
        private static bool clientDonkeyApprovalReceived;
        private static string clientDonkeyApprovalTag = "";
        private static string clientDonkeyApprovalObjId = "";
        private static Vector3 clientDonkeyApprovalPosition;
        private static float clientDonkeyStartupLastAttemptAt;
        private static string clientDonkeyStartupLastFailure = "";
        private static int concurrentInteractionDiagnosticCount;
        private static string pendingLocalCompletionTag = "";
        private static string pendingLocalCompletionObjId = "";
        private static CharacterActorContext pendingLocalCompletionActor;
        private static float pendingLocalCompletionAt;
        private static float localCompletionRequestedAt;
        private static float localCompletionSettledAt;

        private sealed class PendingRemoteNpcInteraction
        {
            public CSteamID SenderID;
            public CharacterActorContext Actor;
            public string Tag;
            public string ObjId;
            public Vector3 NpcWorldPos;
            public Vector3 JoinWorldPos;
            public bool HasJoinWorldPos;
            public string OriginZoneId;
            public bool HasScope;
            public byte Facing;
            public float ReceivedAt;
            public bool ObserveLiveDialogue;
            public object PresentationIdentity;
            public readonly List<DeferredDialogueOp> BufferedDialogueOps = new List<DeferredDialogueOp>();
        }

        private sealed class ApprovedDonkeyInteractionToken
        {
            public SteamIdCharacterHandle Actor;
            public WorldGameObject Player;
            public WorldGameObject Donkey;
            public bool Consumed;
        }

        /// <summary>Subscribe to network events.</summary>
        public static void Enable()
        {
            ResetNpcDialoguePresentationPolicy();
            CleanupAllRemoteNpcInteraction(
                "NPC interaction sync enabled for a new session",
                restoreControls: true);
            AbortLocalNpcInteractionUnderBoundActor(
                "NPC interaction sync enabled for a new session",
                restoreControls: true,
                notifyRemoteCompletion: false);
            ClearClientDonkeyRequest();
            approvedDonkeyInteractionToken = null;
            isLocalNpcInteractionActive = false;
            localNpcInteractionActor = null;
            localNpcInteractionStartedAt = 0f;
            localNpcInteractionTag = "";
            localNpcInteractionObjId = "";
            ResetObservedNpcInteractionFields();
            concurrentInteractionDiagnosticCount = 0;
            pendingLocalCompletionTag = "";
            pendingLocalCompletionObjId = "";
            pendingLocalCompletionActor = null;
            pendingLocalCompletionAt = 0f;
            localCompletionRequestedAt = 0f;
            localCompletionSettledAt = 0f;
            var p2p = SteamP2PManager.Instance;
            if (p2p != null)
            {
                p2p.OnNpcInteractionReceived -= OnRemoteNpcInteraction;
                p2p.OnNpcInteractionReceived += OnRemoteNpcInteraction;
                p2p.OnNpcInteractionCompleteReceived -= OnRemoteNpcInteractionComplete;
                p2p.OnNpcInteractionCompleteReceived += OnRemoteNpcInteractionComplete;
            }
            // Session boundaries reach the retained records through the hub.
            RegisterRetainedNpcPeerRecords();
            CoopMod.Logger.LogInfo("[NpcInteractionSync] Enabled");
        }

        /// <summary>Unsubscribe from network events.</summary>
        public static void Disable()
        {
            ResetNpcDialoguePresentationPolicy();
            var p2p = SteamP2PManager.Instance;
            if (p2p != null)
            {
                p2p.OnNpcInteractionReceived -= OnRemoteNpcInteraction;
                p2p.OnNpcInteractionCompleteReceived -= OnRemoteNpcInteractionComplete;
            }
            approvedDonkeyInteractionToken = null;
            CleanupAllRemoteNpcInteraction(
                "NPC interaction sync disabled",
                restoreControls: true);
            AbortLocalNpcInteractionUnderBoundActor(
                "NPC interaction sync disabled",
                restoreControls: true,
                notifyRemoteCompletion: false);
            ClearClientDonkeyRequest();
            isLocalNpcInteractionActive = false;
            localNpcInteractionActor = null;
            localNpcInteractionStartedAt = 0f;
            localNpcInteractionTag = "";
            localNpcInteractionObjId = "";
            ResetObservedNpcInteractionFields();
            ResetRetainedNpcObservations();
            UnregisterRetainedNpcPeerRecords();
            pendingLocalCompletionTag = "";
            pendingLocalCompletionObjId = "";
            pendingLocalCompletionActor = null;
            pendingLocalCompletionAt = 0f;
            localCompletionRequestedAt = 0f;
            localCompletionSettledAt = 0f;
            CoopMod.Logger.LogInfo("[NpcInteractionSync] Disabled");
        }

        [HarmonyPatch(
            typeof(SteamP2PManager),
            nameof(SteamP2PManager.OnPeerLeftLobby))]
        [HarmonyPostfix]
        private static void OnPeerLeftLobby_Postfix(CSteamID peer)
        {
            RetireRetainedNpcObservationsForPeer(peer);
            RetainedNpcObservationRecord retainedOwner =
                activeRetainedNpcObservation;
            bool retainedTransportDeparted = retainedOwner != null &&
                retainedOwner.AuthenticatedSenderSteamId == peer.m_SteamID;
            if (retainedOwner != null &&
                (retainedOwner.Owner.SteamId == peer.m_SteamID ||
                 retainedTransportDeparted))
            {
                CleanupSelectedRetainedNpcInteraction(
                    retainedOwner,
                    observedNpcPresentationIdentity,
                    "the retained NPC owner or authenticated relay left the lobby",
                    restoreControls: true);
            }

            if ((pendingRemoteNpcInteraction != null &&
                 pendingRemoteNpcInteraction.SenderID == peer) ||
                (observedNpcInteractionSender == peer &&
                 activeRetainedNpcObservation == null))
            {
                CleanupRemoteNpcInteractionUnderBoundActor(
                    peer,
                    "the bound character left the lobby",
                    restoreControls: true,
                    preserveOtherCutscene: false);
            }

            if (clientDonkeyRequestPending &&
                clientDonkeyRequestHost == peer)
            {
                RejectClientDonkeyRequest(
                    "the authoritative host left the lobby");
            }
        }

        /// <summary>
        /// Prefix on WorldGameObject.Interact. When the local player initiates an interaction
        /// with an NPC, broadcast it so the remote machine can observe the same interaction.
        /// A client-side donkey interaction is a request to the authoritative host, so
        /// the original local interaction must not consume a different story event.
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.Interact))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Normal)]
        public static bool Interact_Prefix(WorldGameObject __instance, WorldGameObject other_obj, bool interaction_start)
        {
            // InteractionComponent can return true even when this inner call is
            // rejected. Each attempt must earn its own one-use announcement.
            pendingLocalDialogueStart = null;
            bool applicableClientDonkey = false;
            try
            {
                if (TryConsumeApprovedDonkeyInteractionToken(
                        __instance,
                        other_obj,
                        interaction_start))
                {
                    return true;
                }
                if (!interaction_start) return true; // Only broadcast the start of an interaction

                var onlineCoop = OnlineCoopManager.Instance;
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return true;

                if (__instance == null) return true;

                // Establish the fail-closed client Donkey classification before
                // inspecting mutable definition/player state. Any exception or
                // malformed definition after this point must not fall through to
                // vanilla and consume an unapproved interaction event.
                string tag = __instance.custom_tag ?? "";
                string objId = __instance.obj_id ?? "";
                bool isDonkey = IsDonkeyIdentity(tag, objId);
                applicableClientDonkey = isDonkey && !onlineCoop.IsHost;

                if (__instance.obj_def == null)
                    return !applicableClientDonkey;
                if (!__instance.obj_def.IsNPC())
                    return !applicableClientDonkey;

                // Only broadcast when the LOCAL player is the one interacting.
                // Otherwise we'd re-broadcast events triggered by the remote player proxy.
                var localPlayer = MainGame.me?.player;
                if (localPlayer == null || other_obj == null)
                    return !applicableClientDonkey;
                if (other_obj != localPlayer)
                    return !applicableClientDonkey;

                // Native moving Bishop interactions select the generic event,
                // not the queued intro. Its single refusal has no player-control
                // restoration callback and must not acquire a 120-second lane.
                if (IsStandaloneNativeNpcInteraction(__instance))
                    return true;

                Vector3 pos = __instance.transform.position;
                string zoneId = GetLocalPlayerZoneId();

                if (applicableClientDonkey)
                {
                    if (isLocalNpcInteractionActive ||
                        observedNpcInteractionSender != CSteamID.Nil ||
                        pendingRemoteNpcInteraction != null)
                    {
                        ReportConcurrentInteractionRejection(
                            "client Donkey request",
                            "another NPC interaction already owns the presentation lane");
                        return false;
                    }

                    float now = Time.realtimeSinceStartup;
                    CSteamID requestHost =
                        SteamLobbyManager.Instance?.GetLobbyOwner() ??
                        CSteamID.Nil;
                    if (requestHost == CSteamID.Nil)
                    {
                        RejectClientDonkeyRequest(
                            "the authoritative host is unavailable");
                        return false;
                    }

                    if (clientDonkeyRequestPending &&
                        now - clientDonkeyRequestSentAt < ClientDonkeyRequestTimeout)
                    {
                        if (clientDonkeyRequestHost != requestHost)
                        {
                            RejectClientDonkeyRequest(
                                "the authoritative host changed while awaiting approval");
                        }
                        else if (TryResolveClientDonkeyRequestActor(
                                     out SteamIdCharacterHandle _,
                                     out WorldGameObject _,
                                     out CharacterHandleFailure pendingFailure))
                        {
                            CoopMod.Logger.LogInfo("[NpcInteractionSync] Suppressed duplicate client donkey request while awaiting host");
                            return false;
                        }
                        else
                        {
                            RejectClientDonkeyRequest(
                                $"requesting character changed while awaiting host ({pendingFailure})");
                        }
                    }

                    if (!TryCaptureLocalInteractionActor(
                            other_obj,
                            out CharacterActorContext requestingActor,
                            out CharacterHandleFailure captureFailure))
                    {
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Rejected client donkey request " +
                            $"because the local character could not be captured ({captureFailure})");
                        return false;
                    }

                    clientDonkeyRequestActor = requestingActor;
                    clientDonkeyRequestHost = requestHost;
                    clientDonkeyRequestPending = true;
                    clientDonkeyRequestSentAt = now;
                    CoopMod.Logger.LogInfo("[NpcInteractionSync] Client requested host approval for donkey interaction");
                    bool sent;
                    try
                    {
                        sent = SteamP2PManager.Instance?
                            .SendNpcInteractionToHost(
                                tag,
                                objId,
                                pos,
                                zoneId) ?? false;
                    }
                    catch (System.Exception)
                    {
                        RejectClientDonkeyRequest(
                            "transport failed while sending the request");
                        return false;
                    }
                    if (!sent)
                    {
                        RejectClientDonkeyRequest(
                            "request could not be sent to the host");
                    }
                    return false;
                }

                if (clientDonkeyRequestPending ||
                    isLocalNpcInteractionActive ||
                    observedNpcInteractionSender != CSteamID.Nil ||
                    pendingRemoteNpcInteraction != null)
                {
                    ReportConcurrentInteractionRejection(
                        "local NPC interaction",
                        "another NPC interaction already owns the presentation lane");
                    return false;
                }

                if (!TryCaptureLocalInteractionActor(
                        other_obj,
                        out CharacterActorContext localInteractionActor,
                        out CharacterHandleFailure localActorFailure))
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Rejected local NPC interaction " +
                        "because its exact character admission could not be " +
                        $"captured ({localActorFailure})");
                    return false;
                }

                // Only the host/local-authority path may repair the one-shot
                // Donkey event before vanilla consumes it. A requesting client
                // reaches the equivalent repair only after host approval in
                // StartAcceptedClientDonkeyInteraction.
                if (isDonkey)
                {
                    DonkeyCartCorpseVisualGuard.Ensure(__instance);
                    EnsureFirstDonkeyIntroEvent(__instance, "local interaction");
                }

                EnsureFirstCemeteryTutorialEvent(
                    __instance,
                    "local interaction");
                EnsureFirstBishopIntroEvent(
                    __instance,
                    "local interaction");
                EnsureKrezvoldLetterIntroEvent(
                    __instance,
                    "local interaction");
                EnsureHoradricAfterSlimeEvent(
                    __instance,
                    "local interaction");

                CoopMod.Logger.LogInfo($"[NpcInteractionSync] Local interact with NPC tag='{tag}', obj_id='{objId}' — broadcasting");
                LogBishopTalkFlags(__instance);
                SteamP2PManager.Instance?.SendNpcInteraction(tag, objId, pos, zoneId);

                localCompletionRequestedAt = 0f;
                localCompletionSettledAt = 0f;
                NpcVisualSync.Instance?.BeginLocalCutsceneActorSession(
                    __instance,
                    $"NPC interaction {objId}");
                isLocalNpcInteractionActive = true;
                localNpcInteractionActor = localInteractionActor;
                localNpcInteractionStartedAt = Time.realtimeSinceStartup;
                localNpcInteractionTag = tag;
                localNpcInteractionObjId = objId;
                RememberLocalNpcInteractionNpc(__instance);
                RecordLocalDialogueStart(__instance, other_obj);

                if (isDonkey)
                {
                    CoopMod.Logger.LogInfo("[NpcInteractionSync] Host donkey interaction - sent authoritative observation, now sending walk-to");
                    SendCutsceneWalkToLocalPlayer();
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[NpcInteractionSync] Interact prefix threw: {ex}");
                // Once this is known to be an applicable client Donkey request,
                // every exception suppresses vanilla. It may be retried only via
                // a fresh request/approval path.
                if (applicableClientDonkey)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Handle an NPC interaction broadcast by the remote player. Resolve the
        /// matching local NPC for presentation and bind delayed observation work
        /// to the initiating character admission. A remote presentation WGO is
        /// never substituted as actor-owned character state.
        /// </summary>
        private static void OnRemoteNpcInteraction(
            CSteamID senderID,
            string tag,
            string objId,
            Vector3 expectedPos,
            string originZoneId,
            bool hasScope,
            CSteamID interactionOwner)
        {
            bool beganObservedInteraction = false;
            try
            {
                var onlineCoop = OnlineCoopManager.Instance;
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return;
                // A sender that is not a remote player is dropped silently, as
                // before; the warning below is for a claimed owner that differs.
                if (!onlineCoop.IsRemotePlayer(senderID)) return;
                if (!NpcInteractionAdmissionPolicy.Admits(
                        onlineCoop.IsOnlineCoopEnabled,
                        onlineCoop.IsRemotePlayer(senderID),
                        senderID.m_SteamID,
                        interactionOwner.m_SteamID,
                        IsCurrentLobbyHost(senderID)))
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Rejected NPC interaction whose " +
                        "claimed owner differed from the authenticated sender " +
                        "without a current-host relay");
                    return;
                }

                bool isDonkey = IsDonkeyIdentity(tag, objId);

                if (isDonkey && onlineCoop.IsHost)
                {
                    if (observedNpcInteractionSender != CSteamID.Nil ||
                        pendingRemoteNpcInteraction != null ||
                        HasLocalNpcVisualAuthority())
                    {
                        ReportConcurrentInteractionRejection(
                            "host Donkey approval",
                            "an NPC interaction already owns the presentation lane");
                        return;
                    }

                    if (!TryCaptureRemoteInteractionActor(
                            senderID,
                            out CharacterActorContext senderActor,
                            out CharacterHandleFailure captureFailure))
                    {
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Host rejected client donkey " +
                            "request because its character admission was not current " +
                            $"({captureFailure})");
                        return;
                    }
                    if (!TryRevalidateRemoteInteractionActor(
                            senderID,
                            senderActor,
                            out CharacterHandleFailure revalidateFailure))
                    {
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Host rejected client donkey " +
                            "request because its character admission became stale " +
                            $"({revalidateFailure})");
                        return;
                    }

                    WorldGameObject donkey = ResolveNpc(tag, objId, expectedPos);
                    if (donkey == null)
                    {
                        CoopMod.Logger.LogWarning("[NpcInteractionSync] Host rejected client donkey request because the donkey could not be resolved");
                        return;
                    }

                    DonkeyCartCorpseVisualGuard.Ensure(donkey);
                    if (!TryBeginObservedNpcAnimationWindow(
                            senderID,
                            senderActor,
                            tag,
                            objId))
                    {
                        return;
                    }
                    beganObservedInteraction = true;
                    try
                    {
                        SteamP2PManager transport = SteamP2PManager.Instance;
                        if (transport == null)
                            throw new System.InvalidOperationException(
                                "NPC interaction transport is unavailable");
                        transport.SendNpcInteraction(
                            donkey.custom_tag ?? tag ?? "",
                            donkey.obj_id ?? objId ?? "",
                            donkey.transform.position,
                            originZoneId ?? "",
                            senderID);
                    }
                    catch (System.Exception ex)
                    {
                        CleanupRemoteNpcInteractionUnderBoundActor(
                            senderID,
                            "host approval transport failed",
                            restoreControls: false);
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Host could not send Donkey " +
                            $"approval: {ex.Message}");
                        return;
                    }

                    if (!ShouldActivatePendingNpcInteraction(
                            expectedPos,
                            originZoneId,
                            hasScope,
                            out string hostDeferReason))
                    {
                        pendingRemoteNpcInteraction = new PendingRemoteNpcInteraction
                        {
                            SenderID = senderID,
                            Actor = senderActor,
                            Tag = tag ?? "",
                            ObjId = objId ?? "",
                            NpcWorldPos = expectedPos,
                            JoinWorldPos = Vector3.zero,
                            HasJoinWorldPos = false,
                            OriginZoneId = originZoneId ?? "",
                            HasScope = hasScope,
                            Facing = 0,
                            ReceivedAt = Time.realtimeSinceStartup,
                            ObserveLiveDialogue = true,
                            PresentationIdentity = observedNpcPresentationIdentity
                        };
                        CoopMod.Logger.LogInfo(
                            $"[NpcInteractionSync] Host approved client-owned donkey flow outside local scope; observing while free ({hostDeferReason})");
                        return;
                    }

                    if (ReplayRemoteNpcInteraction(
                            senderID,
                            tag,
                            objId,
                            expectedPos,
                            true))
                    {
                        if (!TryBeginImmediateObservedParticipation(
                                senderID,
                                senderActor,
                                cinematic: true,
                                out CharacterHandleFailure hostParticipationFailure))
                        {
                            CleanupRemoteNpcInteractionUnderBoundActor(
                                senderID,
                                "approved Donkey participation lost its exact " +
                                $"actor binding ({hostParticipationFailure})",
                                restoreControls: true,
                                preserveOtherCutscene: false);
                        }
                    }
                    else
                    {
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Host could not replay the " +
                            "approved donkey interaction; remaining a live observer");
                    }
                    return;
                }

                if (isDonkey &&
                    clientDonkeyRequestPending &&
                    senderID == clientDonkeyRequestHost &&
                    clientDonkeyRequestHost ==
                        (SteamLobbyManager.Instance?.GetLobbyOwner() ??
                         CSteamID.Nil))
                {
                    if (!TryEnterClientDonkeyRequestActor(
                            out CharacterActorScope actorScope,
                            out SteamIdCharacterHandle requestingActor,
                            out CharacterHandleFailure resumeFailure))
                    {
                        RejectClientDonkeyRequest(
                            $"requesting character is no longer admitted ({resumeFailure})");
                        return;
                    }

                    using (actorScope)
                    {
                        if (interactionOwner.m_SteamID == requestingActor.SteamId)
                        {
                            CoopMod.Logger.LogInfo("[NpcInteractionSync] Host accepted donkey interaction request");
                            clientDonkeyApprovalReceived = true;
                            clientDonkeyApprovalTag = tag ?? "";
                            clientDonkeyApprovalObjId = objId ?? "";
                            clientDonkeyApprovalPosition = expectedPos;
                            clientDonkeyStartupLastAttemptAt = 0f;
                            TryStartAcceptedClientDonkeyInteraction(
                                force: true);
                            return;
                        }
                    }

                    // This is a different host-authoritative interaction, not a
                    // decision for the request which already owns this client's
                    // pending lane. Do not discard or overwrite the first exact
                    // participant while its approval may still be in flight.
                    ReportConcurrentInteractionRejection(
                        "host-relayed Donkey interaction",
                        "the relay belongs to another character while a local request is pending");
                    return;
                }

                if ((observedNpcInteractionSender == interactionOwner &&
                     observedNpcInteractionSender != CSteamID.Nil) ||
                    (pendingRemoteNpcInteraction != null &&
                     pendingRemoteNpcInteraction.SenderID == interactionOwner))
                {
                    // A duplicate from the selected owner cannot become a
                    // second queued lifetime. Competing owners are retained
                    // below; TickRetainedNpcObservations preserves local and
                    // selected-lane priority until promotion is safe.
                    return;
                }

                if (!TryCaptureRemoteInteractionActor(
                        interactionOwner,
                        out CharacterActorContext remoteActor,
                        out CharacterHandleFailure remoteActorFailure))
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Dropped remote NPC interaction " +
                        "because its exact character admission could not be " +
                        $"captured ({remoteActorFailure})");
                    return;
                }

                RetainRemoteNpcObservation(
                    senderID,
                    interactionOwner,
                    remoteActor,
                    tag,
                    objId,
                    expectedPos,
                    originZoneId,
                    hasScope,
                    isDonkey);
            }
            catch (System.Exception ex)
            {
                if (beganObservedInteraction)
                {
                    CleanupRemoteNpcInteractionUnderBoundActor(
                        interactionOwner,
                        "remote interaction setup threw",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                }
                CoopMod.Logger.LogError($"[NpcInteractionSync] Error handling remote NPC interaction: {ex}");
            }
        }

        private static bool TryStartAcceptedClientDonkeyInteraction(bool force)
        {
            if (!clientDonkeyRequestPending ||
                !clientDonkeyApprovalReceived ||
                clientDonkeyRequestActor == null)
            {
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (!force &&
                now - clientDonkeyStartupLastAttemptAt <
                    ApprovedDonkeyStartupRetrySeconds)
            {
                return false;
            }
            clientDonkeyStartupLastAttemptAt = now;

            if (isLocalNpcInteractionActive ||
                observedNpcInteractionSender != CSteamID.Nil ||
                pendingRemoteNpcInteraction != null)
            {
                ReportConcurrentInteractionRejection(
                    "approved client Donkey startup",
                    "another NPC interaction still owns the presentation lane");
                return false;
            }

            if (!TryEnterClientDonkeyRequestActor(
                    out CharacterActorScope actorScope,
                    out SteamIdCharacterHandle requestingActor,
                    out CharacterHandleFailure actorFailure))
            {
                if (IsDefinitiveActorIdentityFailure(actorFailure))
                {
                    RejectClientDonkeyRequest(
                        $"the approved character admission changed ({actorFailure})");
                    return false;
                }
                ReportRetainedApprovedDonkeyStartup(
                    $"exact character admission unavailable ({actorFailure})");
                return false;
            }

            using (actorScope)
            {
                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                        requestingActor,
                        out WorldGameObject localPlayer,
                        out CharacterHandleFailure liveFailure))
                {
                    if (IsDefinitiveActorIdentityFailure(liveFailure))
                    {
                        RejectClientDonkeyRequest(
                            $"the approved local character changed ({liveFailure})");
                        return false;
                    }
                    ReportRetainedApprovedDonkeyStartup(
                        $"exact local character unavailable ({liveFailure})");
                    return false;
                }

                WorldGameObject donkey = ResolveNpc(
                    clientDonkeyApprovalTag,
                    clientDonkeyApprovalObjId,
                    clientDonkeyApprovalPosition);
                if (donkey == null)
                {
                    ReportRetainedApprovedDonkeyStartup(
                        "Donkey WGO temporarily unavailable");
                    return false;
                }

                bool interactionEventsWereNull =
                    donkey.custom_interaction_events == null;
                List<string> interactionEventsSnapshot =
                    interactionEventsWereNull
                        ? null
                        : new List<string>(donkey.custom_interaction_events);
                bool invocationAttempted = false;
                var token = new ApprovedDonkeyInteractionToken
                {
                    Actor = requestingActor,
                    Player = localPlayer,
                    Donkey = donkey
                };

                try
                {
                    if (approvedDonkeyInteractionToken != null)
                    {
                        ReportRetainedApprovedDonkeyStartup(
                            "another exact one-shot token is active");
                        return false;
                    }

                    DonkeyCartCorpseVisualGuard.Ensure(donkey);
                    EnsureFirstDonkeyIntroEvent(
                        donkey,
                        "host-approved client interaction");
                    localCompletionRequestedAt = 0f;
                    localCompletionSettledAt = 0f;
                    isLocalNpcInteractionActive = true;
                    localNpcDialogueEnded = false;
                    localNpcInteractionActor = clientDonkeyRequestActor;
                    localNpcInteractionStartedAt = Time.realtimeSinceStartup;
                    localNpcInteractionTag = clientDonkeyApprovalTag;
                    localNpcInteractionObjId = clientDonkeyApprovalObjId;
                    RememberLocalNpcInteractionNpc(donkey);
                    NpcVisualSync.Instance?.BeginLocalCutsceneActorSession(
                        donkey,
                        "host-approved donkey interaction");

                    approvedDonkeyInteractionToken = token;
                    CoopMod.Logger.LogInfo(
                        "[NpcInteractionSync] Client invoking the exact " +
                        "host-approved Donkey interaction");
                    invocationAttempted = true;
                    donkey.Interact(localPlayer, true);

                    if (!token.Consumed)
                    {
                        RollBackApprovedDonkeyStartup(
                            donkey,
                            interactionEventsWereNull,
                            interactionEventsSnapshot,
                            "approved Donkey invocation did not consume its exact token",
                            notifyRemoteCompletion: true);
                        ClearClientDonkeyRequest();
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Approved Donkey invocation did " +
                            "not consume its exact token; it was rolled back and " +
                            "will not be invoked again");
                        return false;
                    }

                    try
                    {
                        DialogueSync.Instance?.NotifyDialogueStart(
                            string.IsNullOrEmpty(clientDonkeyApprovalObjId)
                                ? "donkey"
                                : clientDonkeyApprovalObjId);
                    }
                    catch (System.Exception ex)
                    {
                        // Dialogue transport/presentation failure occurs after the
                        // exact vanilla call returned. It must not reclassify that
                        // completed call as an indeterminate invocation or tear
                        // down the still-running local FlowScript.
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Approved Donkey interaction " +
                            $"started but dialogue notification failed: {ex.Message}");
                    }
                    SendCutsceneWalkToLocalPlayer(localPlayer);
                    ClearClientDonkeyRequest();
                    return true;
                }
                catch (System.Exception ex)
                {
                    if (!invocationAttempted)
                    {
                        RollBackApprovedDonkeyStartup(
                            donkey,
                            interactionEventsWereNull,
                            interactionEventsSnapshot,
                            "approved Donkey startup failed before invocation",
                            notifyRemoteCompletion: false);
                        CoopMod.Logger.LogWarning(
                            "[NpcInteractionSync] Rolled back partial approved " +
                            $"Donkey startup; exact request retained: {ex.Message}");
                        return false;
                    }

                    if (!token.Consumed)
                    {
                        RollBackApprovedDonkeyStartup(
                            donkey,
                            interactionEventsWereNull,
                            interactionEventsSnapshot,
                            "approved Donkey invocation failed before consuming its exact token",
                            notifyRemoteCompletion: true);
                    }
                    else
                    {
                        AbortLocalNpcInteractionUnderBoundActor(
                            "host-approved Donkey invocation threw after its exact token was consumed",
                            restoreControls: true,
                            notifyRemoteCompletion: true);
                    }
                    // The call boundary was crossed. Whether another Harmony
                    // prefix or vanilla threw is indeterminate, so never retry it.
                    // Actor-safe teardown has already closed the local lane when
                    // vanilla consumed the token and may have partially started.
                    ClearClientDonkeyRequest();
                    CoopMod.Logger.LogError(
                        "[NpcInteractionSync] Approved Donkey invocation became " +
                        $"indeterminate and will not be retried: {ex}");
                    return false;
                }
                finally
                {
                    if (object.ReferenceEquals(
                            approvedDonkeyInteractionToken,
                            token))
                    {
                        approvedDonkeyInteractionToken = null;
                    }
                }
            }
        }

        private static bool TryConsumeApprovedDonkeyInteractionToken(
            WorldGameObject donkey,
            WorldGameObject player,
            bool interactionStart)
        {
            ApprovedDonkeyInteractionToken token =
                approvedDonkeyInteractionToken;
            if (token == null || token.Consumed || !interactionStart ||
                token.Actor == null ||
                !CharacterActorScope.IsCurrentActor(token.Actor) ||
                !object.ReferenceEquals(token.Donkey, donkey) ||
                !object.ReferenceEquals(token.Player, player))
            {
                return false;
            }

            token.Consumed = true;
            approvedDonkeyInteractionToken = null;
            return true;
        }

        private static void ReportRetainedApprovedDonkeyStartup(
            string reason)
        {
            if (string.Equals(
                    clientDonkeyStartupLastFailure,
                    reason ?? string.Empty,
                    System.StringComparison.Ordinal))
            {
                return;
            }

            clientDonkeyStartupLastFailure = reason ?? string.Empty;
            CoopMod.Logger.LogWarning(
                "[NpcInteractionSync] Retained approved Donkey request: " +
                clientDonkeyStartupLastFailure);
        }

        private static void RollBackApprovedDonkeyStartup(
            WorldGameObject donkey,
            bool interactionEventsWereNull,
            List<string> interactionEventsSnapshot,
            string reason,
            bool notifyRemoteCompletion)
        {
            if (donkey != null)
            {
                if (interactionEventsWereNull)
                {
                    donkey.custom_interaction_events = null;
                }
                else
                {
                    donkey.custom_interaction_events =
                        interactionEventsSnapshot == null
                            ? new List<string>()
                            : new List<string>(interactionEventsSnapshot);
                }
            }

            AbortLocalNpcInteractionUnderBoundActor(
                reason,
                restoreControls: true,
                notifyRemoteCompletion: notifyRemoteCompletion);
        }

        private static void AbortLocalNpcInteractionUnderBoundActor(
            string reason,
            bool restoreControls,
            bool notifyRemoteCompletion)
        {
            bool hadLocalInteraction =
                isLocalNpcInteractionActive || localNpcInteractionActor != null;
            if (!hadLocalInteraction)
                return;

            CharacterActorContext actor = localNpcInteractionActor;
            string tag = localNpcInteractionTag;
            string objId = localNpcInteractionObjId;
            ClearLocalNpcInteractionFields();

            if (restoreControls)
                RestoreLocalNpcInteractionControls(actor, reason);

            if (notifyRemoteCompletion &&
                (!string.IsNullOrEmpty(tag) || !string.IsNullOrEmpty(objId)))
            {
                try
                {
                    SteamP2PManager.Instance?.SendNpcInteractionComplete(
                        tag,
                        objId);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Could not publish aborted NPC " +
                        $"interaction completion: {ex.Message}");
                }
            }

            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Aborted local NPC interaction: {reason}");
        }

        private static void ClearLocalNpcInteractionFields()
        {
            isLocalNpcInteractionActive = false;
            localNpcInteractionActor = null;
            localNpcInteractionStartedAt = 0f;
            localNpcInteractionTag = "";
            localNpcInteractionObjId = "";
            localCompletionRequestedAt = 0f;
            localCompletionSettledAt = 0f;
            ForgetLocalNpcInteractionNpc();
        }

        private static void RestoreLocalNpcInteractionControls(
            CharacterActorContext actor,
            string reason)
        {
            CharacterActorScope actorScope = null;
            CharacterHandleFailure actorFailure =
                CharacterHandleFailure.InvalidHandle;
            if (actor == null ||
                !actor.TryEnter(out actorScope, out actorFailure))
            {
                CoopMod.Logger.LogWarning(
                    "[NpcInteractionSync] Did not restore local controls for " +
                    $"'{reason}' because the exact actor admission was unavailable " +
                    $"({actorFailure})");
                return;
            }

            using (actorScope)
            {
                if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                        actorScope.Handle,
                        out WorldGameObject localPlayer,
                        out CharacterHandleFailure liveFailure) ||
                    !object.ReferenceEquals(localPlayer, MainGame.me?.player))
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Did not restore local controls for " +
                        $"'{reason}' because the exact local character was unavailable " +
                        $"({liveFailure})");
                    return;
                }

                BaseCharacterComponent playerComponent =
                    MainGame.me?.player_char;
                try
                {
                    playerComponent?.StopMovement();
                    playerComponent?.astar?.Clear();
                    if (playerComponent != null)
                    {
                        playerComponent.player_controlled_by_script = false;
                        playerComponent.can_be_locally_controlled = true;
                        playerComponent.control_enabled = true;
                    }
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to restore local NPC " +
                        $"interaction control flags: {ex.Message}");
                }

                try
                {
                    GS.SetPlayerEnable(true, true);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to restore local NPC " +
                        $"interaction presentation: {ex.Message}");
                }
            }
        }

        private static bool TryCaptureLocalInteractionActor(
            WorldGameObject expectedLocalPlayer,
            out CharacterActorContext context,
            out CharacterHandleFailure failure)
        {
            context = null;
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle handle,
                    out WorldGameObject localPlayer,
                    out failure))
            {
                return false;
            }
            if (!object.ReferenceEquals(localPlayer, expectedLocalPlayer))
            {
                failure = CharacterHandleFailure.LiveCharacterUnavailable;
                return false;
            }

            return SteamIdCharacterResolver.TryCaptureActorContext(
                handle,
                out context,
                out failure);
        }

        private static bool IsDefinitiveActorIdentityFailure(
            CharacterHandleFailure failure)
        {
            switch (failure)
            {
                case CharacterHandleFailure.LiveCharacterUnavailable:
                case CharacterHandleFailure.ActorContextWrongThread:
                case CharacterHandleFailure.None:
                    return false;
                default:
                    return true;
            }
        }

        private static bool TryEnterClientDonkeyRequestActor(
            out CharacterActorScope scope,
            out SteamIdCharacterHandle handle,
            out CharacterHandleFailure failure)
        {
            scope = null;
            handle = null;
            if (clientDonkeyRequestActor == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            if (!clientDonkeyRequestActor.TryEnter(out scope, out failure))
                return false;

            handle = scope.Handle;
            return true;
        }

        private static bool TryResolveClientDonkeyRequestActor(
            out SteamIdCharacterHandle handle,
            out WorldGameObject localPlayer,
            out CharacterHandleFailure failure)
        {
            localPlayer = null;
            if (!TryEnterClientDonkeyRequestActor(
                    out CharacterActorScope scope,
                    out handle,
                    out failure))
                return false;

            using (scope)
            {
                return SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out localPlayer,
                    out failure);
            }
        }

        private static bool TryEnterLocalNpcInteractionActor(
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (!isLocalNpcInteractionActive ||
                localNpcInteractionActor == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }
            if (!localNpcInteractionActor.TryEnter(out scope, out failure))
                return false;
            if (scope.Handle == null ||
                scope.Handle.SteamId != localNpcInteractionActor.SteamId)
            {
                scope.Dispose();
                scope = null;
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            return true;
        }

        private static bool TryCaptureRemoteInteractionActor(
            CSteamID actorSteamId,
            out CharacterActorContext context,
            out CharacterHandleFailure failure)
        {
            context = null;
            if (!SteamIdCharacterResolver.TryResolve(
                    actorSteamId,
                    out SteamIdCharacterHandle handle,
                    out failure))
            {
                return false;
            }
            if (handle.SteamId != actorSteamId.m_SteamID)
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            return SteamIdCharacterResolver.TryCaptureActorContext(
                handle,
                out context,
                out failure);
        }

        private static bool TryRevalidateRemoteInteractionActor(
            CSteamID actorSteamId,
            CharacterActorContext context,
            out CharacterHandleFailure failure)
        {
            if (actorSteamId == CSteamID.Nil || context == null ||
                context.SteamId != actorSteamId.m_SteamID)
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }
            if (!context.TryEnter(
                    out CharacterActorScope scope,
                    out failure))
            {
                return false;
            }

            using (scope)
            {
                if (scope.Handle == null ||
                    scope.Handle.SteamId != actorSteamId.m_SteamID)
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    return false;
                }
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool TryValidateCurrentActor(
            CSteamID senderID,
            CharacterActorContext actor,
            out CharacterHandleFailure failure)
        {
            if (!TryResumeExactActor(senderID, actor, out failure) ||
                !CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle current,
                    out failure) ||
                !actor.TryResume(
                    out SteamIdCharacterHandle resumed,
                    out failure) ||
                !object.ReferenceEquals(current, resumed))
            {
                if (failure == CharacterHandleFailure.None)
                    failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool TryResumeExactActor(
            CSteamID senderID,
            CharacterActorContext actor,
            out CharacterHandleFailure failure)
        {
            if (senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID)
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            if (!actor.TryResume(
                    out SteamIdCharacterHandle handle,
                    out failure) ||
                handle == null || handle.SteamId != senderID.m_SteamID)
            {
                if (failure == CharacterHandleFailure.None)
                    failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool IsSameActorBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return left != null && right != null &&
                   left.SteamId == right.SteamId &&
                   left.SessionGeneration == right.SessionGeneration &&
                   left.AdmissionGeneration == right.AdmissionGeneration;
        }

        private static void ClearClientDonkeyRequest()
        {
            clientDonkeyRequestPending = false;
            clientDonkeyRequestSentAt = 0f;
            clientDonkeyRequestActor = null;
            clientDonkeyRequestHost = CSteamID.Nil;
            clientDonkeyApprovalReceived = false;
            clientDonkeyApprovalTag = "";
            clientDonkeyApprovalObjId = "";
            clientDonkeyApprovalPosition = Vector3.zero;
            clientDonkeyStartupLastAttemptAt = 0f;
            clientDonkeyStartupLastFailure = "";
        }

        private static void RejectClientDonkeyRequest(string reason)
        {
            bool hadPendingRequest =
                clientDonkeyRequestPending || clientDonkeyRequestActor != null;
            ClearClientDonkeyRequest();
            if (hadPendingRequest)
            {
                CoopMod.Logger.LogWarning(
                    $"[NpcInteractionSync] Rejected client donkey request: {reason}");
            }
        }

        /// <summary>
        /// Repair saves produced before remote Gerry finalization replayed Donkey's
        /// on_came_to_cemetery event. Those saves have the first-Donkey quest but no queued
        /// intro interaction, so vanilla falls through to the later oil/leave menu.
        /// </summary>
        private static void EnsureFirstDonkeyIntroEvent(
            WorldGameObject donkey,
            string source)
        {
            var save = MainGame.me?.save;
            var player = MainGame.me?.player;
            if (donkey == null || save?.quests == null || player == null ||
                !save.quests.IsQuestCurrent(FirstDonkeyQuestId) ||
                player.GetParam(MetDonkeyPlayerParam, 0f) >= 1f)
            {
                return;
            }

            if (donkey.custom_interaction_events == null)
            {
                donkey.custom_interaction_events = new List<string>();
            }

            int introIndex = donkey.custom_interaction_events.IndexOf(
                FirstDonkeyIntroEvent);
            if (introIndex == 0)
            {
                return;
            }

            string previousEvents = donkey.custom_interaction_events.Count == 0
                ? "none"
                : string.Join(",", donkey.custom_interaction_events.ToArray());
            if (introIndex > 0)
            {
                donkey.custom_interaction_events.RemoveAt(introIndex);
            }
            donkey.custom_interaction_events.Insert(0, FirstDonkeyIntroEvent);

            SpawnSync.Instance?.NotifyInteractionEventsChanged(donkey);
            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Restored missing first-Donkey intro event " +
                $"({source}; previous events={previousEvents})");
        }

        /// <summary>
        /// Repair saves where a client-owned autopsy flow placed cemetery Gerry but
        /// the one-shot interaction event was not retained by the host save. The
        /// active quest and its vanilla player flags make this recovery unambiguous.
        /// </summary>
        private static void EnsureFirstCemeteryTutorialEvent(
            WorldGameObject npc,
            string source)
        {
            QuestSystem quests = MainGame.me?.save?.quests;
            WorldGameObject player = MainGame.me?.player;
            if (npc == null || player == null || quests == null ||
                !string.Equals(
                    npc.obj_id,
                    CemeteryGerryObjId,
                    System.StringComparison.Ordinal) ||
                !quests.IsQuestCurrent(FirstCemeteryQuestId) ||
                player.GetParam(CemeteryWaitParam, 0f) < 1f ||
                player.GetParam(FirstBurialWaitParam, 0f) >= 1f)
            {
                return;
            }

            if (npc.custom_interaction_events == null)
                npc.custom_interaction_events = new List<string>();

            int eventIndex = npc.custom_interaction_events.IndexOf(
                CemeteryTutorialEvent);
            if (eventIndex == 0)
                return;

            string previousEvents = npc.custom_interaction_events.Count == 0
                ? "none"
                : string.Join(",", npc.custom_interaction_events.ToArray());
            if (eventIndex > 0)
                npc.custom_interaction_events.RemoveAt(eventIndex);
            npc.custom_interaction_events.Insert(0, CemeteryTutorialEvent);
            npc.RedrawBubble(null);

            SpawnSync.Instance?.NotifyInteractionEventsChanged(npc);
            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Restored missing cemetery tutorial event " +
                $"({source}; previous events={previousEvents})");
        }

        /// <summary>
        /// Bishop's arrival normally queues the one-shot "intro" interaction from
        /// on_came_to_finish. A client-owned arrival can lose that transient queue
        /// while the Bishop still reaches the graveyard, causing the first talk to
        /// fall through to the ordinary answer menu. The intro writes met/church
        /// markers and starts the grave-tools quest. Its dialogue flag is later
        /// cleared when the trunk opens, so either an active or succeeded quest
        /// also proves that the cinematic conversation already ran.
        /// </summary>
        private static void EnsureFirstBishopIntroEvent(
            WorldGameObject npc,
            string source)
        {
            WorldGameObject player = MainGame.me?.player;
            if (npc == null || player == null ||
                !string.Equals(
                    npc.obj_id,
                    BishopObjId,
                    System.StringComparison.Ordinal))
            {
                return;
            }

            if (HasCompletedFirstBishopIntro())
                return;

            if (npc.custom_interaction_events == null)
                npc.custom_interaction_events = new List<string>();

            int introIndex = npc.custom_interaction_events.IndexOf(
                BishopIntroEvent);
            if (introIndex == 0)
                return;

            string previousEvents = npc.custom_interaction_events.Count == 0
                ? "none"
                : string.Join(",", npc.custom_interaction_events.ToArray());
            if (introIndex > 0)
                npc.custom_interaction_events.RemoveAt(introIndex);
            npc.custom_interaction_events.Insert(0, BishopIntroEvent);
            npc.RedrawBubble(null);

            SpawnSync.Instance?.NotifyInteractionEventsChanged(npc);
            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Restored missing first-Bishop intro event " +
                $"({source}; previous events={previousEvents}, " +
                $"met={player.GetParam(MetBishopPlayerParam, 0f):F0}, " +
                $"church={player.GetParam(ChurchLevelPlayerParam, 0f):F0}, " +
                $"tools={player.GetParam(GraveToolsPlayerParam, 0f):F0})");
        }

        /// <summary>
        /// The Bishop's own script picks his reply from his flags and the player's: on_the_way_now
        /// or locked gives "on my way", the grave-tools step gives "take the tools",
        /// first_time_preaching the preaching talk, otherwise his ordinary talk. Logged on
        /// each local talk so a refused talk can be traced to the flag that caused it.
        /// </summary>
        private static void LogBishopTalkFlags(WorldGameObject npc)
        {
            WorldGameObject player = MainGame.me?.player;
            if (npc == null || player == null ||
                !string.Equals(npc.obj_id, BishopObjId, System.StringComparison.Ordinal))
                return;

            string events = npc.custom_interaction_events == null ||
                            npc.custom_interaction_events.Count == 0
                ? "none"
                : string.Join(",", npc.custom_interaction_events.ToArray());
            CoopMod.Logger.LogInfo(
                "[NpcInteractionSync] Bishop talk flags: " +
                $"on_the_way_now={npc.GetParam("on_the_way_now", 0f):F0}, " +
                $"locked={npc.GetParam("locked", 0f):F0}, " +
                $"bishop_in_graveyard={npc.GetParam("bishop_in_graveyard", 0f):F0}, " +
                $"first_time_preaching={player.GetParam("first_time_preaching", 0f):F0}, " +
                $"met_bishop={player.GetParam(MetBishopPlayerParam, 0f):F0}, " +
                $"events={events}, point={npc.cur_gd_point ?? "<null>"}");
        }

        /// <summary>
        /// Durable proof that the one-shot first Bishop conversation completed.
        /// The departure repair uses the same proof as the interaction repair so
        /// it can never remove the Bishop before the player receives the prologue
        /// progression written by that conversation.
        /// </summary>
        internal static bool HasCompletedFirstBishopIntro()
        {
            WorldGameObject player = MainGame.me?.player;
            GameSave save = MainGame.me?.save;
            if (player == null || save == null)
                return false;

            QuestSystem quests = save.quests;
            bool graveToolsStepReached =
                player.GetParam(GraveToolsPlayerParam, 0f) >= 1f ||
                quests?.IsQuestCurrent(GraveToolsQuestId) == true ||
                quests?.IsQuestSucced(GraveToolsQuestId) == true;
            string bishopNpcId =
                StoryCatalogRuntime.ResolveKnownNpcId(BishopObjId);
            KnownNPC bishop = save.known_npcs?.GetNPC(bishopNpcId);
            KnownNPC.TaskState.State bishopTaskState = bishop == null
                ? KnownNPC.TaskState.State.Unknown
                : bishop.GetQuestState(BishopQualityTaskId);
            bool bishopTaskReached =
                bishopTaskState == KnownNPC.TaskState.State.Visible ||
                bishopTaskState == KnownNPC.TaskState.State.Complete;
            bool introFlagsReached =
                player.GetParam(MetBishopPlayerParam, 0f) >= 1f &&
                player.GetParam(ChurchLevelPlayerParam, 0f) >= 1f;
            return graveToolsStepReached || bishopTaskReached || introFlagsReached;
        }

        /// <summary>
        /// Horadric queues Krezvold's one-shot intro when he hands over the letter.
        /// Restore only that event when the durable task and WGO state prove the
        /// letter handoff happened but Krezvold's tutorial has not started.
        /// </summary>
        private static void EnsureKrezvoldLetterIntroEvent(
            WorldGameObject npc,
            string source)
        {
            if (!IsNpcIdentityMatch(npc, KrezvoldObjId, KrezvoldObjId))
                return;

            GameSave save = MainGame.me?.save;
            KnownNPCList knownNpcs = save?.known_npcs;
            KnownNPC horadric = knownNpcs?.GetNPC(
                StoryCatalogRuntime.ResolveKnownNpcId(HoradricObjId));
            KnownNPC krezvold = knownNpcs?.GetNPC(
                StoryCatalogRuntime.ResolveKnownNpcId(KrezvoldObjId));
            if (horadric == null || krezvold == null ||
                horadric.GetQuestState(HoradricLetterTaskId) !=
                    KnownNPC.TaskState.State.Visible ||
                krezvold.GetQuestState(KrezvoldTaskId) !=
                    KnownNPC.TaskState.State.Unknown)
            {
                return;
            }

            WorldGameObject horadricWgo = WorldMap.GetWorldGameObjectByObjId(
                HoradricObjId,
                true);
            if (horadricWgo?.data == null ||
                horadricWgo.GetParam(HoradricLetterReadyParam, 0f) < 1f)
            {
                return;
            }

            RestoreInteractionEventFirst(
                npc,
                KrezvoldLetterIntroEvent,
                "Krezvold letter intro",
                source);
        }

        /// <summary>
        /// Completing Krezvold's slime task queues Horadric's after_slime event.
        /// A lost transient event otherwise leaves Horadric's task incomplete and
        /// prevents the beer handoff even though the tutorial is already finished.
        /// </summary>
        private static void EnsureHoradricAfterSlimeEvent(
            WorldGameObject npc,
            string source)
        {
            if (!IsNpcIdentityMatch(npc, HoradricObjId, HoradricObjId))
                return;

            KnownNPCList knownNpcs = MainGame.me?.save?.known_npcs;
            KnownNPC krezvold = knownNpcs?.GetNPC(
                StoryCatalogRuntime.ResolveKnownNpcId(KrezvoldObjId));
            KnownNPC horadric = knownNpcs?.GetNPC(
                StoryCatalogRuntime.ResolveKnownNpcId(HoradricObjId));
            if (krezvold == null || horadric == null ||
                krezvold.GetQuestState(KrezvoldTaskId) !=
                    KnownNPC.TaskState.State.Complete ||
                horadric.GetQuestState(HoradricLetterTaskId) ==
                    KnownNPC.TaskState.State.Complete)
            {
                return;
            }

            RestoreInteractionEventFirst(
                npc,
                HoradricAfterSlimeEvent,
                "Horadric post-slime",
                source);
        }

        private static void RestoreInteractionEventFirst(
            WorldGameObject npc,
            string eventName,
            string description,
            string source)
        {
            if (npc.custom_interaction_events == null)
                npc.custom_interaction_events = new List<string>();

            int eventIndex = npc.custom_interaction_events.IndexOf(eventName);
            if (eventIndex == 0)
                return;

            string previousEvents = npc.custom_interaction_events.Count == 0
                ? "none"
                : string.Join(",", npc.custom_interaction_events.ToArray());
            if (eventIndex > 0)
                npc.custom_interaction_events.RemoveAt(eventIndex);
            npc.custom_interaction_events.Insert(0, eventName);
            npc.RedrawBubble(null);

            SpawnSync.Instance?.NotifyInteractionEventsChanged(npc);
            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Restored missing {description} event " +
                $"({source}; previous events={previousEvents})");
        }

        private static bool ReplayRemoteNpcInteraction(
            CSteamID senderID,
            string tag,
            string objId,
            Vector3 expectedPos,
            bool isDonkey,
            WorldGameObject expectedNpc = null)
        {
            bool replayStarted = false;
            try
            {
                var onlineCoop = OnlineCoopManager.Instance;
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled) return false;

                WorldGameObject npc = ResolveNpc(tag, objId, expectedPos);
                if (npc == null ||
                    (expectedNpc != null &&
                     !object.ReferenceEquals(expectedNpc, npc)))
                {
                    CoopMod.Logger.LogWarning($"[NpcInteractionSync] Could not resolve NPC for tag='{tag}', obj_id='{objId}', pos={expectedPos} — interaction dropped");
                    return false;
                }

                if (isDonkey)
                {
                    DonkeyCartCorpseVisualGuard.Ensure(npc);
                }

                WorldGameObject remotePresentationWgo =
                    onlineCoop.GetRemotePlayer(senderID);
                if (remotePresentationWgo == null)
                {
                    CoopMod.Logger.LogWarning("[NpcInteractionSync] Remote presentation WGO is null — cannot present interaction");
                    return false;
                }

                if (expectedNpc != null &&
                    !object.ReferenceEquals(
                        expectedNpc,
                        ResolveNpc(tag, objId, expectedPos)))
                {
                    return false;
                }

                CoopMod.Logger.LogInfo($"[NpcInteractionSync] Observing remote NPC interaction with '{npc.obj_id}' (tag='{npc.custom_tag}') — live-shared via dialogue/visual sync, not replayed");

                replayStarted = true;
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[NpcInteractionSync] Error replaying remote NPC interaction: {ex}");
            }

            return replayStarted;
        }

        public static bool TryDeferCutsceneWalk(CSteamID senderID, Vector3 joinWorldPos, byte facing)
        {
            var pending = pendingRemoteNpcInteraction;
            if (pending == null || pending.SenderID != senderID)
            {
                return RetainDeferredNpcWalk(
                    senderID,
                    joinWorldPos,
                    facing);
            }
            if (!TryEnterPendingRemoteInteractionActor(
                    pending,
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                CleanupRemoteNpcInteraction(
                    pending,
                    pending.PresentationIdentity,
                    $"character admission became stale ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return false;
            }

            using (actorScope)
            {
                pending.JoinWorldPos = joinWorldPos;
                pending.HasJoinWorldPos = true;
                pending.HasScope = true;
                pending.Facing = facing;
            }
            CoopMod.Logger.LogInfo($"[NpcInteractionSync] Deferring CutsceneWalkTo for pending NPC interaction '{GetPendingNpcLabel(pending)}'");
            return true;
        }

        public static bool TryBufferRemoteDialogueAdvance(CSteamID senderID)
        {
            var pending = pendingRemoteNpcInteraction;
            if (pending == null || pending.SenderID != senderID)
            {
                return false;
            }

            if (pending.ObserveLiveDialogue)
            {
                return false;
            }
            if (pending.BufferedDialogueOps.Count >=
                MaxDeferredDialogueOps)
            {
                ReportConcurrentInteractionRejection(
                    "deferred dialogue advance",
                    "buffer capacity reached");
                return true;
            }
            if (!TryEnterPendingRemoteInteractionActor(
                    pending,
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                CleanupRemoteNpcInteraction(
                    pending,
                    pending.PresentationIdentity,
                    $"character admission became stale ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return false;
            }

            using (actorScope)
            {
                pending.BufferedDialogueOps.Add(
                    DeferredDialogueOp.CreateAdvance());
            }
            CoopMod.Logger.LogInfo($"[NpcInteractionSync] Buffered dialogue advance for deferred NPC interaction '{GetPendingNpcLabel(pending)}' (ops={pending.BufferedDialogueOps.Count})");
            return true;
        }

        public static bool TryBufferRemoteDialogueChoice(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            CharacterActorContext menuOwnerActor,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            IList<string> menuAnswerIds)
        {
            if (menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                ReportConcurrentInteractionRejection(
                    "deferred dialogue choice",
                    "missing generated menu lifetime");
                return false;
            }

            var pending = pendingRemoteNpcInteraction;
            if (pending == null ||
                pending.SenderID.m_SteamID != menuOwnerSteamId ||
                !IsSameActorBinding(pending.Actor, menuOwnerActor))
            {
                return false;
            }

            if (!DeferredDialogueOp.TryCreateChoice(
                    menuOwnerSteamId,
                    menuOwnerActor,
                    menuGeneration,
                    choiceIndex,
                    choiceText,
                    actor,
                    menuAnswerIds,
                    out DeferredDialogueOp choiceOp))
            {
                ReportConcurrentInteractionRejection(
                    "deferred dialogue choice",
                    "missing exact immutable menu snapshot");
                return false;
            }

            if (pending.ObserveLiveDialogue)
            {
                return false;
            }
            if (pending.BufferedDialogueOps.Count >=
                MaxDeferredDialogueOps)
            {
                ReportConcurrentInteractionRejection(
                    "deferred dialogue choice",
                    "buffer capacity reached");
                return true;
            }
            bool chooserCurrent = TryValidateCurrentActor(
                senderID,
                actor,
                out CharacterHandleFailure actorFailure);
            bool ownerCurrent = TryResumeExactActor(
                pending.SenderID,
                pending.Actor,
                out CharacterHandleFailure ownerFailure);
            if (!chooserCurrent || !ownerCurrent)
            {
                ReportConcurrentInteractionRejection(
                    "deferred dialogue choice",
                    "chooser or menu-owner admission became stale (" +
                    actorFailure + "/" + ownerFailure + ")");
                return false;
            }

            pending.BufferedDialogueOps.Add(choiceOp);
            CoopMod.Logger.LogInfo($"[NpcInteractionSync] Buffered dialogue choice {choiceIndex} for deferred NPC interaction '{GetPendingNpcLabel(pending)}' (ops={pending.BufferedDialogueOps.Count})");
            return true;
        }

        public static bool TryEndDeferredRemoteNpcInteraction(CSteamID senderID)
        {
            var pending = pendingRemoteNpcInteraction;
            if (pending == null || pending.SenderID != senderID)
            {
                return false;
            }

            if (!TryEnterPendingRemoteInteractionActor(
                    pending,
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                CleanupRemoteNpcInteraction(
                    pending,
                    pending.PresentationIdentity,
                    $"deferred end found a stale actor admission ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return false;
            }
            using (actorScope)
            {
                CleanupRemoteNpcInteraction(
                    pending,
                    pending.PresentationIdentity,
                    "remote dialogue ended before local participation",
                    restoreControls: true);
            }
            CoopMod.Logger.LogInfo(
                $"[NpcInteractionSync] Remote dialogue ended while NPC interaction " +
                $"'{GetPendingNpcLabel(pending)}' was out of scope; discarded deferred cinematic");
            return true;
        }

        internal static bool IsAwaitingLocalParticipation()
        {
            return pendingRemoteNpcInteraction != null;
        }

        private static bool TryBeginObservedNpcAnimationWindow(
            CSteamID senderID,
            CharacterActorContext actor,
            string tag,
            string objId)
        {
            if (senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID ||
                observedNpcInteractionSender != CSteamID.Nil ||
                pendingRemoteNpcInteraction != null)
            {
                ReportConcurrentInteractionRejection(
                    "remote NPC observation",
                    "the actor binding was invalid or the lane was already occupied");
                return false;
            }
            if (!TryRevalidateRemoteInteractionActor(
                    senderID,
                    actor,
                    out CharacterHandleFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    "[NpcInteractionSync] Rejected remote NPC observation " +
                    $"because its exact actor admission was stale ({failure})");
                return false;
            }

            NpcVisualSync.Instance?.InvalidateNpcVisualCacheRetirements();

            observedNpcInteractionSender = senderID;
            observedNpcInteractionActor = actor;
            observedNpcInteractionStartedAt = Time.realtimeSinceStartup;
            observedNpcInteractionTag = tag ?? "";
            observedNpcInteractionObjId = objId ?? "";
            observedNpcInteractionParticipating = false;
            observedNpcInteractionMirrorsLocalExecution = false;
            observedNpcPresentationIdentity = new object();
            observedNpcDialogueEnded = false;
            return true;
        }

        private static bool TryBeginImmediateObservedParticipation(
            CSteamID senderID,
            CharacterActorContext actor,
            bool cinematic,
            out CharacterHandleFailure failure)
        {
            if (senderID == CSteamID.Nil || actor == null ||
                actor.SteamId != senderID.m_SteamID ||
                observedNpcInteractionSender != senderID ||
                !object.ReferenceEquals(observedNpcInteractionActor, actor))
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }
            if (!actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out failure))
            {
                return false;
            }

            using (actorScope)
            {
                if (actorScope.Handle == null ||
                    actorScope.Handle.SteamId != senderID.m_SteamID ||
                    observedNpcInteractionParticipating)
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    return false;
                }

                CutsceneSyncPatches.ObservedControlLease controlLease =
                    cinematic
                        ? CutsceneSyncPatches.LockLocalPlayerForCutscene()
                        : null;
                if (cinematic && controlLease == null)
                {
                    failure = CharacterHandleFailure.InvalidHandle;
                    return false;
                }

                // Keep the ownership transition in the same exact actor scope as
                // the control lease. A later callback can therefore release only
                // this admission's presentation lane.
                observedNpcInteractionControlLease = controlLease;
                observedNpcInteractionParticipating = true;
                // ReplayRemoteNpcInteraction only resolves presentation actors;
                // it never runs the observer's FlowScript. Keep receiving the
                // owner's NPC stream, and leave ordinary observers free to move.
                observedNpcInteractionMirrorsLocalExecution = false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private static bool IsCurrentLobbyHost(CSteamID peer)
        {
            return peer != CSteamID.Nil &&
                   peer == (SteamLobbyManager.Instance?.GetLobbyOwner() ??
                            CSteamID.Nil);
        }

        private static void ReportConcurrentInteractionRejection(
            string boundary,
            string reason)
        {
            if (concurrentInteractionDiagnosticCount >=
                MaxConcurrentInteractionDiagnostics)
            {
                return;
            }

            concurrentInteractionDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                $"[NpcInteractionSync] Rejected concurrent {boundary}: {reason}");
        }

        private static void CleanupRemoteNpcInteraction(
            CSteamID expectedActor,
            string reason,
            bool restoreControls,
            bool preserveOtherCutscene = true)
        {
            bool activeMatches =
                observedNpcInteractionSender != CSteamID.Nil &&
                (expectedActor == CSteamID.Nil ||
                 observedNpcInteractionSender == expectedActor);
            PendingRemoteNpcInteraction pending =
                pendingRemoteNpcInteraction;
            bool pendingMatches = pending != null &&
                (expectedActor == CSteamID.Nil ||
                 pending.SenderID == expectedActor);
            if (!activeMatches && !pendingMatches)
                return;

            CSteamID actor = activeMatches
                ? observedNpcInteractionSender
                : pending.SenderID;
            CleanupRemoteNpcInteractionCore(
                actor,
                reason,
                activeMatches,
                pendingMatches,
                clearDialogue: true);
        }

        private static void CleanupRemoteNpcInteractionUnderBoundActor(
            CSteamID expectedActor,
            string reason,
            bool restoreControls,
            bool preserveOtherCutscene = true)
        {
            CharacterActorScope actorScope = null;
            CharacterHandleFailure actorFailure =
                CharacterHandleFailure.ActorContextMismatch;
            bool entered = false;

            if (observedNpcInteractionSender == expectedActor)
            {
                entered = TryEnterObservedNpcInteractionActor(
                    out actorScope,
                    out actorFailure);
            }
            else
            {
                PendingRemoteNpcInteraction pending =
                    pendingRemoteNpcInteraction;
                if (pending != null && pending.SenderID == expectedActor)
                {
                    entered = TryEnterPendingRemoteInteractionActor(
                        pending,
                        out actorScope,
                        out actorFailure);
                }
            }

            if (!entered)
            {
                // There is no trustworthy actor left to enter. Teardown is still
                // required, but it must not preserve locks/follow state on behalf
                // of a stale or divergent admission.
                CleanupRemoteNpcInteraction(
                    expectedActor,
                    reason + $" (actorless teardown: {actorFailure})",
                    restoreControls,
                    preserveOtherCutscene: false);
                return;
            }

            using (actorScope)
            {
                CleanupRemoteNpcInteraction(
                    expectedActor,
                    reason,
                    restoreControls,
                    preserveOtherCutscene);
            }
        }

        private static void CleanupAllRemoteNpcInteraction(
            string reason,
            bool restoreControls)
        {
            CSteamID activeActor = observedNpcInteractionSender;
            if (activeActor != CSteamID.Nil)
            {
                CleanupRemoteNpcInteractionUnderBoundActor(
                    activeActor,
                    reason,
                    restoreControls,
                    preserveOtherCutscene: false);
            }
            PendingRemoteNpcInteraction pending =
                pendingRemoteNpcInteraction;
            if (pending != null)
            {
                CleanupRemoteNpcInteractionUnderBoundActor(
                    pending.SenderID,
                    reason,
                    restoreControls,
                    preserveOtherCutscene: false);
            }

            pendingRemoteNpcInteraction = null;
            ResetObservedNpcInteractionFields();
        }

        internal static bool IsObservedNpcInteractionParticipating(
            CSteamID senderID)
        {
            return senderID != CSteamID.Nil &&
                   observedNpcInteractionSender == senderID &&
                   observedNpcInteractionParticipating;
        }

        /// <summary>
        /// Where the NPC of <paramref name="senderID"/>'s conversation stands, while this player takes part in it.
        /// A participant faces that NPC instead of copying the facing of the player who started the conversation.
        /// </summary>
        internal static bool TryGetObservedNpcInteractionPoint(CSteamID senderID, out Vector2 point)
        {
            point = Vector2.zero;
            if (!IsObservedNpcInteractionParticipating(senderID))
                return false;
            WorldGameObject self = MainGame.me?.player;
            if (self == null)
                return false;
            WorldGameObject npc = ResolveNpc(observedNpcInteractionTag, observedNpcInteractionObjId,
                self.transform.position);
            if (npc == null || ReferenceEquals(npc, self))
                return false;
            point = npc.pos;
            return true;
        }

        internal static void NotifyLocalNpcInteractionDialogueEnded()
        {
            if (!isLocalNpcInteractionActive)
                return;
            localNpcDialogueEnded = true;
            if (MainGame.me?.player_char?.control_enabled != true)
            {
                return;
            }

            RequestLocalInteractionCompletion(
                "dialogue ended with player control already enabled");
        }

        private static void OnRemoteNpcInteractionComplete(
            CSteamID senderID,
            string tag,
            string objId)
        {
            // A completion is taken only from an online remote player; any
            // other sender (nil, this machine, a stranger, an offline session)
            // retires and ends nothing.
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (!NpcInteractionAdmissionPolicy.AdmitsCompletion(
                    onlineCoop != null && onlineCoop.IsOnlineCoopEnabled,
                    onlineCoop != null && onlineCoop.IsRemotePlayer(senderID),
                    senderID.m_SteamID))
            {
                return;
            }

            RetireRetainedNpcCompletedTarget(
                senderID,
                tag,
                objId);

            RetainedNpcObservationRecord retainedOwner =
                activeRetainedNpcObservation;
            if (retainedOwner != null &&
                retainedOwner.Owner.SteamId == senderID.m_SteamID &&
                IsNpcIdentityMatch(
                    tag,
                    objId,
                    retainedOwner.Tag,
                    retainedOwner.ObjectId))
            {
                CleanupSelectedRetainedNpcInteraction(
                    retainedOwner,
                    observedNpcPresentationIdentity,
                    $"remote NPC interaction '{objId}' completed",
                    restoreControls: true);
                return;
            }

            if (observedNpcInteractionSender == CSteamID.Nil ||
                observedNpcInteractionSender != senderID)
            {
                return;
            }
            if (!IsNpcIdentityMatch(
                    tag,
                    objId,
                    observedNpcInteractionTag,
                    observedNpcInteractionObjId))
            {
                return;
            }

            if (!TryEnterObservedNpcInteractionActor(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                if (activeRetainedNpcObservation != null)
                {
                    CleanupSelectedRetainedNpcInteraction(
                        activeRetainedNpcObservation,
                        observedNpcPresentationIdentity,
                        $"completion found a stale actor admission ({actorFailure})",
                        restoreControls: true);
                }
                else
                {
                    CleanupRemoteNpcInteraction(
                        senderID,
                        $"completion found a stale actor admission ({actorFailure})",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                }
                return;
            }

            using (actorScope)
            {
                // Completion is accepted only while the exact admission which
                // began this observation remains current.
                CleanupRemoteNpcInteraction(
                    senderID,
                    $"remote NPC interaction '{objId}' completed",
                    restoreControls: true);
            }
        }

        internal static bool HasLocalNpcVisualAuthority()
        {
            return isLocalNpcInteractionActive;
        }

        internal static bool IsLocalCutsceneNpcActor(WorldGameObject wgo)
        {
            return HasLocalNpcVisualAuthority() &&
                   wgo != null &&
                   IsNpcIdentityMatch(
                       wgo,
                       localNpcInteractionTag,
                       localNpcInteractionObjId);
        }

        internal static bool TryGetLocalDonkeyVisualActor(
            out WorldGameObject donkey)
        {
            donkey = null;
            if (!HasLocalNpcVisualAuthority() ||
                !IsDonkeyIdentity(
                    localNpcInteractionTag,
                    localNpcInteractionObjId))
            {
                return false;
            }

            donkey = ResolveNpc(
                localNpcInteractionTag,
                localNpcInteractionObjId,
                Vector3.zero);
            return DonkeyCartCorpseVisualGuard.IsDonkey(donkey);
        }

        internal static bool TryCaptureLocalDonkeyDepartureActor(
            WorldGameObject donkey,
            out CharacterActorContext actor)
        {
            actor = null;
            if (!TryGetLocalDonkeyVisualActor(out WorldGameObject currentDonkey) ||
                !object.ReferenceEquals(currentDonkey, donkey) ||
                !TryEnterLocalNpcInteractionActor(out CharacterActorScope scope,
                    out CharacterHandleFailure _))
                return false;

            using (scope)
                actor = localNpcInteractionActor;
            return actor != null;
        }

        internal static bool HasActiveMirroredLocalInteraction()
        {
            if (observedNpcInteractionSender == CSteamID.Nil ||
                !observedNpcInteractionMirrorsLocalExecution)
            {
                return false;
            }

            TickObservedRemoteNpcInteraction();
            return observedNpcInteractionSender != CSteamID.Nil &&
                   observedNpcInteractionMirrorsLocalExecution;
        }

        internal static bool IsAuthoritativeNpcAnimationWindowActive()
        {
            if (!isLocalNpcInteractionActive)
                return false;

            if (!TryEnterLocalNpcInteractionActor(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                AbortLocalNpcInteractionUnderBoundActor(
                    $"local actor admission became stale ({actorFailure})",
                    restoreControls: true,
                    notifyRemoteCompletion: false);
                return false;
            }

            bool isWithinWindow;
            using (actorScope)
            {
                isWithinWindow =
                    Time.realtimeSinceStartup - localNpcInteractionStartedAt <=
                    NpcAnimationWindowTimeout;
            }
            if (isWithinWindow)
                return true;

            AbortLocalNpcInteractionUnderBoundActor(
                "authoritative NPC animation window timed out",
                restoreControls: true,
                notifyRemoteCompletion: true);
            return false;
        }

        internal static bool ShouldBlockLocalDialogueInput()
        {
            return pendingRemoteNpcInteraction != null ||
                   (observedNpcInteractionSender != CSteamID.Nil &&
                    !observedNpcDialogueEnded &&
                    !isLocalNpcInteractionActive);
        }

        /// <summary>
        /// Resolve a WorldGameObject from the identity hints we broadcast. Prefers
        /// custom_tag (unique for story NPCs like donkey), falls back to obj_id +
        /// nearest-to-position match for generic NPCs.
        /// </summary>
        private static WorldGameObject ResolveNpc(string tag, string objId, Vector3 expectedPos)
        {
            // 1. Custom tag lookup (preferred for story NPCs)
            if (!string.IsNullOrEmpty(tag))
            {
                try
                {
                    var byTag = WorldMap.GetWorldGameObjectByCustomTag(tag, true);
                    if (byTag != null) return byTag;
                }
                catch { /* fallthrough */ }
            }

            // 2. obj_id lookup (unique singletons like "donkey")
            if (!string.IsNullOrEmpty(objId))
            {
                try
                {
                    var byId = WorldMap.GetWorldGameObjectByObjId(objId, true);
                    if (byId != null) return byId;
                }
                catch { /* fallthrough */ }

                // 3. Nearest-match: if there are multiple WGOs with this obj_id, pick
                //    the one closest to the position the sender had.
                WorldGameObject best = null;
                float bestDist = float.MaxValue;
                var all = WorldMap.GetWorldGameObjectsByObjId(objId);
                if (all != null)
                {
                    foreach (var wgo in all)
                    {
                        if (wgo == null) continue;
                        float d = (wgo.transform.position - expectedPos).sqrMagnitude;
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = wgo;
                        }
                    }
                }
                return best;
            }

            return null;
        }

        private static bool IsNpcIdentityMatch(
            WorldGameObject wgo,
            string tag,
            string objId)
        {
            if (wgo == null)
                return false;

            if (!string.IsNullOrEmpty(tag) &&
                string.Equals(
                    wgo.custom_tag,
                    tag,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !string.IsNullOrEmpty(objId) &&
                   string.Equals(
                       wgo.obj_id,
                       objId,
                       System.StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNpcIdentityMatch(
            string firstTag,
            string firstObjId,
            string secondTag,
            string secondObjId)
        {
            if (!string.IsNullOrEmpty(firstTag) &&
                !string.IsNullOrEmpty(secondTag) &&
                string.Equals(
                    firstTag,
                    secondTag,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !string.IsNullOrEmpty(firstObjId) &&
                   !string.IsNullOrEmpty(secondObjId) &&
                   string.Equals(
                       firstObjId,
                       secondObjId,
                       System.StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDonkeyIdentity(string tag, string objId)
        {
            return string.Equals(tag, "donkey", System.StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(objId, "donkey", System.StringComparison.OrdinalIgnoreCase);
        }

        private static void TickPendingRemoteNpcInteraction()
        {
            var pending = pendingRemoteNpcInteraction;
            if (pending == null)
            {
                return;
            }

            if (!TryEnterPendingRemoteInteractionActor(
                    pending,
                    out CharacterActorScope validationScope,
                    out CharacterHandleFailure validationFailure))
            {
                CleanupRemoteNpcInteraction(
                    pending,
                    pending.PresentationIdentity,
                    $"character admission became stale ({validationFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return;
            }
            using (validationScope)
            {
                // Identity-only validation. This does not create a script receipt
                // or carry actor context across a frame/coroutine boundary.
                float age = Time.realtimeSinceStartup - pending.ReceivedAt;
                if (age > PendingNpcInteractionTimeout)
                {
                    CoopMod.Logger.LogInfo(
                        $"[NpcInteractionSync] Deferred NPC interaction " +
                        $"'{GetPendingNpcLabel(pending)}' expired after {age:F1}s without local participation");
                    ClearPendingRemoteNpcInteraction(
                        pending,
                        "activation timeout");
                    return;
                }

                Vector3 activationPos = GetPendingActivationPosition(pending);
                if (ShouldActivatePendingNpcInteraction(
                        activationPos,
                        pending.OriginZoneId,
                        pending.HasScope,
                        out string reason))
                {
                    ActivatePendingRemoteNpcInteraction(reason);
                }
            }
        }

        private static void ClearPendingRemoteNpcInteraction(
            PendingRemoteNpcInteraction pending,
            string reason)
        {
            if (pending == null ||
                !object.ReferenceEquals(pendingRemoteNpcInteraction, pending))
            {
                return;
            }

            CleanupRemoteNpcInteraction(
                pending.SenderID,
                reason,
                restoreControls: true);
        }

        private static IEnumerator FastForwardBufferedDialogue(
            List<DeferredDialogueOp> bufferedOps,
            string npcLabel,
            CharacterActorContext actor)
        {
            yield return null;

            for (int i = 0; i < bufferedOps.Count; i++)
            {
                var op = bufferedOps[i];
                float deadline = Time.realtimeSinceStartup + DeferredFastForwardStepTimeout;
                while (!HasActiveDialogueUI() && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                }

                if (op.Type == DeferredDialogueOpType.Choice)
                {
                    DialogueSync.Instance?.ApplyRemoteDialogueChoiceNow(
                        op.ChoiceIndex,
                        op.ChoiceText,
                        op.MenuOwnerSteamId,
                        op.MenuGeneration,
                        op.ChoiceActor);
                    CoopMod.Logger.LogInfo($"[NpcInteractionSync] Fast-forwarded deferred choice {op.ChoiceIndex} for '{npcLabel}' ({i + 1}/{bufferedOps.Count})");
                }
                else
                {
                    DialogueSync.Instance?.ApplyRemoteDialogueAdvanceNow();
                    CoopMod.Logger.LogInfo($"[NpcInteractionSync] Fast-forwarded deferred dialogue advance for '{npcLabel}' ({i + 1}/{bufferedOps.Count})");
                }

                yield return new WaitForSeconds(DeferredFastForwardStepDelay);
            }
        }

        private static bool HasActiveDialogueUI()
        {
            if (SpeechBubbleGUI.all != null && SpeechBubbleGUI.all.Count > 0)
            {
                return true;
            }

            var multiAnswer = GUIElements.me?.multi_answer;
            return multiAnswer != null && multiAnswer.gameObject.activeInHierarchy;
        }

        private static bool ShouldActivatePendingNpcInteraction(Vector3 originWorldPos, string originZoneId, bool hasScope, out string reason)
        {
            reason = "";

            if (!hasScope || (originWorldPos == Vector3.zero && string.IsNullOrEmpty(originZoneId)))
            {
                reason = "no scope metadata";
                return true;
            }

            var localPlayer = MainGame.me?.player;
            if (localPlayer == null)
            {
                reason = "local player unavailable";
                return false;
            }

            string localZoneId = GetLocalPlayerZoneId();
            if (!string.IsNullOrEmpty(originZoneId) &&
                !string.Equals(localZoneId, originZoneId, System.StringComparison.OrdinalIgnoreCase))
            {
                reason = $"zone mismatch local='{localZoneId}' origin='{originZoneId}'";
                return false;
            }

            float distance = Distance2D(localPlayer.transform.position, originWorldPos);
            if (distance > NpcInteractionActivationDistance)
            {
                reason = $"distance {distance:F1} > {NpcInteractionActivationDistance:F1}";
                return false;
            }

            reason = $"in scope distance={distance:F1}, zone='{localZoneId}'";
            return true;
        }

        private static Vector3 GetPendingActivationPosition(PendingRemoteNpcInteraction pending)
        {
            if (pending.HasJoinWorldPos)
            {
                return pending.JoinWorldPos;
            }

            return pending.NpcWorldPos;
        }

        private static string GetPendingNpcLabel(PendingRemoteNpcInteraction pending)
        {
            if (pending == null)
            {
                return "";
            }

            if (!string.IsNullOrEmpty(pending.Tag))
            {
                return pending.Tag;
            }

            return pending.ObjId ?? "";
        }

        private static string GetLocalPlayerZoneId()
        {
            try
            {
                return MainGame.me?.player?.GetMyWorldZone()?.id ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static float Distance2D(Vector3 a, Vector3 b)
        {
            return Vector2.Distance(new Vector2(a.x, a.y), new Vector2(b.x, b.y));
        }

        private static void SendCutsceneWalkToLocalPlayer(
            WorldGameObject resolvedLocalPlayer = null)
        {
            try
            {
                var localPlayer = resolvedLocalPlayer ?? MainGame.me?.player;
                var character = localPlayer?.components?.character;
                if (localPlayer == null || character == null)
                {
                    CoopMod.Logger.LogWarning("[NpcInteractionSync] Cannot send donkey CutsceneWalkTo - local player/facing unavailable");
                    return;
                }

                SteamP2PManager.Instance?.SendCutsceneWalkTo(localPlayer.transform.position, (byte)character.anim_direction);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[NpcInteractionSync] Failed to send donkey CutsceneWalkTo: {ex.Message}");
            }
        }

        public static void TickRemoteDonkeyStateSync()
        {
            if (clientDonkeyRequestPending)
            {
                CSteamID currentHost =
                    SteamLobbyManager.Instance?.GetLobbyOwner() ??
                    CSteamID.Nil;
                if (currentHost == CSteamID.Nil ||
                    currentHost != clientDonkeyRequestHost)
                {
                    RejectClientDonkeyRequest(
                        "the authoritative host changed while awaiting approval");
                }
                else if (clientDonkeyApprovalReceived)
                {
                    TryStartAcceptedClientDonkeyInteraction(force: false);
                }
                else if (Time.realtimeSinceStartup - clientDonkeyRequestSentAt >=
                    ClientDonkeyRequestTimeout)
                {
                    RejectClientDonkeyRequest(
                        "host approval timed out; local interaction may be retried");
                }
                else if (!TryResolveClientDonkeyRequestActor(
                             out SteamIdCharacterHandle _,
                             out WorldGameObject _,
                             out CharacterHandleFailure failure))
                {
                    RejectClientDonkeyRequest(
                        $"requesting character changed while awaiting host ({failure})");
                }
            }

            TickObservedRemoteNpcInteraction();
            TickSpeechOnlyLocalInteraction();
            TickPendingLocalInteractionCompletion();

            if (pendingLocalCompletionAt > 0f &&
                Time.realtimeSinceStartup >= pendingLocalCompletionAt)
            {
                PublishPendingLocalInteractionCompletion();
            }

            TickPendingRemoteNpcInteraction();
            TickRetainedNpcObservations();
        }

        public static bool ShouldBypassCutsceneWalkScopeCheck()
        {
            return false;
        }

        private static void RequestLocalInteractionCompletion(
            string reason)
        {
            if (!isLocalNpcInteractionActive ||
                localCompletionRequestedAt > 0f)
                return;

            localCompletionRequestedAt = Time.realtimeSinceStartup;
            localCompletionSettledAt = 0f;
            CoopMod.Logger.LogInfo(
                $"[NpcInteractionSync] NPC interaction " +
                $"'{localNpcInteractionObjId}' requested completion ({reason}); " +
                "waiting for enrolled actors to settle");
        }

        private static void TickPendingLocalInteractionCompletion()
        {
            if (!isLocalNpcInteractionActive ||
                localCompletionRequestedAt <= 0f)
            {
                return;
            }

            if (!TryEnterLocalNpcInteractionActor(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                AbortLocalNpcInteractionUnderBoundActor(
                    $"completion actor admission became stale ({actorFailure})",
                    restoreControls: true,
                    notifyRemoteCompletion: false);
                return;
            }

            float now = Time.realtimeSinceStartup;
            float waitingFor = now - localCompletionRequestedAt;
            float maximumWait = IsDonkeyIdentity(localNpcInteractionTag, localNpcInteractionObjId)
                ? NpcAnimationWindowTimeout : CompletionMaxWaitSeconds;
            bool moving;
            using (actorScope)
            {
                if (DialogueSync.Instance?.HasRecentLocalPresentationActivity() == true &&
                    OnlineDialoguePatches.HasVisibleLocalDialoguePresentation())
                {
                    // Temporary unlocks from a tutorial popup can occur between lines.
                    // Do not turn one into completion of the still-active dialogue.
                    localCompletionSettledAt = 0f;
                    return;
                }
                moving =
                    NpcVisualSync.Instance?.AreLocalCutsceneActorsMoving() == true;
            }

            if (waitingFor < CompletionSettleSeconds || moving)
            {
                localCompletionSettledAt = 0f;
                // The initiator already has control back and no line is
                // showing: an actor still walking off (the donkey leaving for
                // town after its intro walks for minutes) must not keep every
                // observer locked. It finishes its walk on its own.
                if (moving && waitingFor >= MovingActorReleaseSeconds &&
                    MainGame.me?.player_char?.control_enabled == true)
                {
                    FinalizeLocalInteractionCompletion(
                        "player control is back; actors still walking finish on their own");
                    return;
                }
                if (waitingFor < maximumWait)
                    return;
            }
            else if (localCompletionSettledAt <= 0f)
            {
                localCompletionSettledAt = now;
                return;
            }
            else if (now - localCompletionSettledAt <
                     CompletionSettleSeconds)
            {
                return;
            }

            FinalizeLocalInteractionCompletion(
                waitingFor >= maximumWait
                    ? "actor settle timeout"
                    : "actors settled");
        }

        private static void FinalizeLocalInteractionCompletion(
            string reason)
        {
            // NpcVisualSync needs one update to publish the epoch-closing final
            // pose before observers discard this initiator as their visual source.
            pendingLocalCompletionTag = localNpcInteractionTag;
            pendingLocalCompletionObjId = localNpcInteractionObjId;
            pendingLocalCompletionActor = localNpcInteractionActor;
            pendingLocalCompletionAt =
                Time.realtimeSinceStartup + 0.20f;

            CoopMod.Logger.LogInfo(
                $"[NpcInteractionSync] NPC interaction " +
                $"'{localNpcInteractionObjId}' ending ({reason}); " +
                "final visual pose will precede completion");

            // An earlier explicit dialogue end may have left only an actor tail.
            // Its final pose cannot close a newer conversation by the same player.
            if (TryCloseLocalNpcDialoguePresentation())
                DialogueSync.Instance?.NotifyDialogueEnd();
            ClearLocalNpcInteractionFields();
        }

        private static void PublishPendingLocalInteractionCompletion()
        {
            CharacterActorContext actor = pendingLocalCompletionActor;
            CharacterActorScope actorScope = null;
            CharacterHandleFailure actorFailure =
                CharacterHandleFailure.InvalidHandle;
            if (actor == null ||
                !actor.TryEnter(out actorScope, out actorFailure))
            {
                pendingLocalCompletionTag = "";
                pendingLocalCompletionObjId = "";
                pendingLocalCompletionActor = null;
                pendingLocalCompletionAt = 0f;
                CoopMod.Logger.LogWarning(
                    "[NpcInteractionSync] Dropped delayed NPC completion because " +
                    "its exact actor admission was stale " +
                    $"({actorFailure})");
                return;
            }

            using (actorScope)
            {
                try
                {
                    SteamP2PManager.Instance?.SendNpcInteractionComplete(
                        pendingLocalCompletionTag,
                        pendingLocalCompletionObjId);
                }
                catch (System.Exception ex)
                {
                    pendingLocalCompletionAt =
                        Time.realtimeSinceStartup + 0.5f;
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Retained delayed NPC completion " +
                        $"after transport failure: {ex.Message}");
                    return;
                }
            }

            pendingLocalCompletionTag = "";
            pendingLocalCompletionObjId = "";
            pendingLocalCompletionActor = null;
            pendingLocalCompletionAt = 0f;
        }

        [HarmonyPatch(typeof(GS), nameof(GS.SetPlayerEnable))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        public static bool GS_SetPlayerEnable_Prefix(bool player_enabled, bool affect_cinematic)
        {
            if (player_enabled)
            {
                RequestLocalInteractionCompletion(
                    "player control restored");
            }

            return true;
        }
    }
}
