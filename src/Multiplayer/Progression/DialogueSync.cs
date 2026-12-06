using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Synchronizes dialogue and speech bubbles between online co-op players.
    /// Features:
    /// - Both players see the same dialogue when one initiates conversation (if close enough)
    /// - Either player can advance dialogue during cutscenes
    /// - Speech bubbles appear above the player who advanced the dialogue
    /// </summary>
    public class DialogueSync : SyncBehaviour
    {
        public static DialogueSync Instance => GetInstance<DialogueSync>();

        private const string MSG_DIALOGUE_START = "DLG_START:";
        private const string MSG_DIALOGUE_ADVANCE = "DLG_ADVANCE";
        private const string MSG_DIALOGUE_END = "DLG_END";
        private const string MSG_SPEECH_BUBBLE = "DLG_BUBBLE:";
        private const float SpeechDuplicateSuppressSeconds = 0.75f;
        private const float DIALOGUE_SYNC_DISTANCE = 1000f;
        private const int MaxActorBindingDiagnostics = 16;
        private const int MaxCleanupDiagnostics = 16;
        private const int MaxRemoteMenuActors = 16;
        private const int MaxPendingRemoteChoiceCandidates = 32;
        private const float PendingRemoteChoiceCandidateTimeout = 30f;
        private const float ActorBindingValidationInterval = 0.25f;
        private float lastLocalPresentationActivityAt = float.NegativeInfinity;
        private CharacterActorContext localPresentationActor;
        private RetainedDialoguePresentationAdapter retainedDialoguePresentation;
        private RetainedDialogueSessionCoordinator retainedDialogueCoordinator;
        private RetainedDialogueRecord selectedRemoteDialogueRecord;

        internal RetainedDialogueRecord SelectedRetainedDialogueLifetime =>
            selectedRemoteDialogueRecord;

        internal RetainedDialogueRecord CaptureSelectedRetainedBubbleOwner(
            CharacterActorContext actor)
        {
            if (actor == null || !IsExactActorAdmissionCurrent(actor))
                return null;

            RetainedDialogueRecord selected = selectedRemoteDialogueRecord;
            if (selected == null || selected.IsReleased)
                return null;

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            return ReferenceEquals(retained.Find(actor), selected) &&
                   retained.IsCurrent(selected) &&
                   selected.Actor is CharacterActorContext ownerActor &&
                   IsSameActorBinding(ownerActor, actor)
                ? selected
                : null;
        }

        internal bool RegisterSelectedRetainedBubble(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord exactRecord)
        {
            if (ReferenceEquals(bubble, null) || exactRecord == null ||
                !ReferenceEquals(selectedRemoteDialogueRecord, exactRecord) ||
                !TryCaptureCurrentActorIfPresent(out CharacterActorContext actor) ||
                !ReferenceEquals(
                    CaptureSelectedRetainedBubbleOwner(actor),
                    exactRecord))
            {
                return false;
            }

            return RetainedDialogueBubbleOwnership.Register(
                bubble,
                exactRecord,
                actor) != null;
        }

        internal bool IsRetainedBubbleForCurrentRecord(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord exactRecord,
            CharacterActorContext actor)
        {
            if (ReferenceEquals(bubble, null) || exactRecord == null ||
                actor == null ||
                !ReferenceEquals(selectedRemoteDialogueRecord, exactRecord) ||
                !IsExactActorAdmissionCurrent(actor))
            {
                return false;
            }

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            return retained.IsCurrent(exactRecord) &&
                   exactRecord.Actor is CharacterActorContext ownerActor &&
                   IsSameActorBinding(ownerActor, actor) &&
                   RetainedDialogueBubbleOwnership.IsOwnedBy(
                       bubble,
                       exactRecord,
                       actor);
        }

        internal bool ReleaseRetainedDialogueLifetime(
            RetainedDialogueRecord exactLifetime)
        {
            return exactLifetime != null &&
                   EnsureRetainedDialogueCoordinator().Release(exactLifetime);
        }

        public bool IsInSyncedDialogue { get; private set; }
        internal bool IsLocallyOwnedDialogue => IsInSyncedDialogue &&
            dialogueInitiator == SteamUser.GetSteamID();
        private CSteamID dialogueInitiator;
        public CSteamID LastDialogueAdvancer { get; private set; }
        public bool LocalPlayerLastAdvanced { get; private set; }
        public static bool IsApplyingAmbientSpeech =>
            applyingAmbientSpeechDepth > 0;

        private readonly Dictionary<string, float> recentSpeech = new Dictionary<string, float>();
        private readonly HashSet<int> remotelyAdvancedBubbles = new HashSet<int>();
        private bool remoteDialogueEndPending;
        private CharacterActorContext activeRemoteDialogueActor;
        private CSteamID pendingRemoteOptionSender = CSteamID.Nil;
        private CharacterActorContext pendingRemoteOptionActor;
        private ulong pendingRemoteOptionGeneration;
        private List<AnswerVisualData> pendingRemoteOptions;
        private int pendingRemoteHoverIndex = -1;
        private float nextActorBindingValidationAt;
        private int actorBindingDiagnosticCount;
        private int cleanupDiagnosticCount;
        private MethodInfo sayMethod;
        private Type bubbleTypeEnumType;
        private Type voiceIdEnumType;
        private static int applyingAmbientSpeechDepth;
        private ulong localMenuGenerationCounter;
        private bool localMenuGenerationExhaustionLogged;
        private RemoteMenuGrant activeRemoteMenuGrant;
        private readonly Dictionary<ulong, RemoteMenuHighWater>
            highestRemoteMenuGenerationByOwner =
                new Dictionary<ulong, RemoteMenuHighWater>();
        private readonly List<PendingRemoteChoiceCandidate>
            pendingRemoteChoiceCandidates =
                new List<PendingRemoteChoiceCandidate>();

        private sealed class RemoteMenuGrant : IRetainedDialogueMenuPayload
        {
            public CSteamID OwnerSender;
            public CharacterActorContext OwnerActor;
            public ulong Generation;
            public List<AnswerVisualData> Options;
            public bool ShowToLeft;
            public readonly List<string> AnswerIds = new List<string>();
            public bool ChoiceConsumed;
            public RetainedDialogueChoiceReservation ChoiceReservation;

            ulong IRetainedDialogueMenuPayload.OwnerSteamId =>
                OwnerSender.m_SteamID;
            object IRetainedDialogueMenuPayload.OwnerActor => OwnerActor;
            ulong IRetainedDialogueMenuPayload.Generation => Generation;
            object IRetainedDialogueMenuPayload.NativePayload => this;
        }

        private sealed class RetainedDialogueSink :
            IRetainedDialoguePresentationSink,
            IRetainedDialogueNativePresentation
        {
            private readonly DialogueSync owner;
            private readonly RetainedDialoguePresentationSink sink;

            public RetainedDialogueSink(DialogueSync owner)
            {
                this.owner = owner;
                sink = new RetainedDialoguePresentationSink(this);
            }

            public bool HasProtectedLocalPresentation(
                RetainedDialogueRecord record)
            {
                CharacterActorContext actor =
                    record?.Actor as CharacterActorContext;
                ulong ownerSteamId = record?.Owner.SteamId ?? 0UL;
                return (owner.IsInSyncedDialogue &&
                        owner.dialogueInitiator == SteamUser.GetSteamID()) ||
                       actor == null || ownerSteamId == 0UL ||
                       Patches.OnlineDialoguePatches
                           .HasVisibleLocalDialoguePresentationFor(
                               ownerSteamId,
                               actor,
                               record) ||
                       Patches.NpcInteractionSyncPatches
                           .HasLocalNpcDialoguePresentation() ||
                       Patches.CutsceneSyncPatches
                           .HasProtectedLocalCutscenePresentationFor(record);
            }

            public bool ShowMenu(
                RetainedDialogueRecord record,
                object menuPayload,
                ulong menuGeneration) =>
                sink.ShowMenu(record, menuPayload, menuGeneration);

            public void CloseMenu(
                RetainedDialogueRecord record,
                object menuPayload,
                ulong menuGeneration) =>
                sink.CloseMenu(record, menuPayload, menuGeneration);

            public bool HideBubble(RetainedDialogueRecord record, object bubble) =>
                sink.HideBubble(record, bubble);

            public bool IsActorAdmissionCurrent(object actor) =>
                actor is CharacterActorContext context &&
                owner.IsExactActorAdmissionCurrent(context);

            public bool ShowRemoteMenu(
                ulong ownerSteamId,
                object actor,
                ulong menuGeneration,
                object nativePayload)
            {
                RemoteMenuGrant grant = nativePayload as RemoteMenuGrant;
                CharacterActorContext actorContext = actor as CharacterActorContext;
                if (grant == null || actorContext == null ||
                    grant.OwnerSender.m_SteamID != ownerSteamId ||
                    grant.Generation != menuGeneration ||
                    !ReferenceEquals(grant.OwnerActor, actorContext))
                {
                    return false;
                }

                Patches.OnlineDialoguePatches.ShowRemoteAnswerPresentation(
                    grant.OwnerSender,
                    actorContext,
                    menuGeneration,
                    grant.Options,
                    grant.ShowToLeft);
                return true;
            }

            public bool IsRemoteMenuCurrent(
                ulong ownerSteamId,
                object actor,
                ulong menuGeneration)
            {
                return actor is CharacterActorContext actorContext &&
                       Patches.OnlineDialoguePatches.IsRemoteAnswerPresentationFor(
                           new CSteamID(ownerSteamId),
                           actorContext,
                           menuGeneration);
            }

            public void CloseRemoteMenu(
                ulong ownerSteamId,
                object actor,
                ulong menuGeneration)
            {
                if (actor is CharacterActorContext actorContext)
                {
                    Patches.OnlineDialoguePatches.CloseRemoteAnswerPresentation(
                        new CSteamID(ownerSteamId),
                        actorContext,
                        menuGeneration);
                }
            }

            public bool TryEnterBubbleOwnerScope(
                RetainedDialogueRecord record,
                object bubble,
                out IDisposable scope)
            {
                scope = null;
                CharacterActorScope actorScope = null;
                if (record?.Actor is not CharacterActorContext actorContext ||
                    !(bubble is SpeechBubbleGUI exactBubble) ||
                    !owner.IsExactActorAdmissionCurrent(actorContext) ||
                    !exactBubble.gameObject.activeInHierarchy ||
                    !actorContext.TryEnter(
                        out actorScope,
                        out CharacterHandleFailure _))
                {
                    return false;
                }

                scope = actorScope;
                return true;
            }

            public bool HideExactBubble(object actor, object bubble)
            {
                SpeechBubbleGUI exactBubble = bubble as SpeechBubbleGUI;
                if (exactBubble == null ||
                    !(actor is CharacterActorContext actorContext) ||
                    !owner.IsExactActorAdmissionCurrent(actorContext) ||
                    !exactBubble.gameObject.activeInHierarchy)
                {
                    return false;
                }

                if (!actorContext.TryResume(
                        out SteamIdCharacterHandle expectedHandle,
                        out CharacterHandleFailure _) ||
                    !CharacterActorScope.TryGetCurrent(
                        out SteamIdCharacterHandle currentHandle,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(expectedHandle, currentHandle))
                {
                    return false;
                }

                exactBubble.ForceHide(false);
                return true;
            }
        }

        private sealed class RemoteMenuHighWater
        {
            public CharacterActorContext OwnerActor;
            public ulong Generation;
        }

        private sealed class PendingRemoteChoiceCandidate
        {
            public CSteamID SenderID;
            public CharacterActorContext ChoiceActor;
            public ulong MenuOwnerSteamId;
            public CharacterActorContext MenuOwnerActor;
            public ulong MenuGeneration;
            public int ChoiceIndex;
            public string ChoiceText;
            public float ReceivedAt;
            public bool Conflicted;
        }

        protected override string LogPrefix => "[DialogueSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnDialogueMessage -= OnDialogueMessageReceived;
                SteamP2PManager.Instance.OnDialogueMessage += OnDialogueMessageReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnDialogueMessage -= OnDialogueMessageReceived;
            }
        }

        protected override void OnSyncEnabled()
        {
            ResetState();
        }

        protected override void OnSyncDisabled()
        {
            ResetState();
        }

        private void Update()
        {
            if (dialogueShadowCheckPending)
            {
                dialogueShadowCheckPending = false;
                CheckDialogueShadowDivergence();
            }

            if (!IsSyncEnabled || !IsOnline ||
                Time.realtimeSinceStartup < nextActorBindingValidationAt)
            {
                return;
            }

            nextActorBindingValidationAt =
                Time.realtimeSinceStartup + ActorBindingValidationInterval;
            PruneStaleRemoteActorBindings();
            PrunePendingRemoteChoiceCandidates();
            Patches.OnlineDialoguePatches
                .PruneStaleRemoteAnswerPresentation();
            EnsureRetainedDialoguePresentation().Reconcile();
            SyncRetainedDialogueProjection();
            EnsureRetainedDialoguePresentation().TryApplySelectedAdvance();
        }

        public bool ArePlayersCloseEnough()
        {
            if (!IsOnline) return false;

            var localPlayer = MainGame.me?.player;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (localPlayer == null || online == null)
                return false;

            List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                online.GetRemotePlayersSnapshot();
            for (int i = 0; i < remotes.Count; i++)
            {
                PlayerComponent remote = remotes[i].Value;
                if (remote != null &&
                    Vector3.Distance(
                        localPlayer.transform.position,
                        remote.transform.position) <= DIALOGUE_SYNC_DISTANCE)
                {
                    return true;
                }
            }
            return false;
        }

        // Record-only shadow of the dialogue ledger. No branch here reads it:
        // each event is filed under its peer, and a divergence from the
        // compatibility slots is only logged, once per peer and session.
        private static DialogueSessionShadow dialogueShadow;
        private bool dialogueShadowCheckPending;

        private DialogueSessionShadow GetDialogueShadow()
        {
            if (dialogueShadow != null)
                return dialogueShadow;

            var ledger = new DialogueSessionLedger(
                DialogueSessionLedger.DefaultMaxSessions,
                null);
            // Session scope: the hub releases the ledger on departure and at the
            // session boundaries, and a scene load leaves it alone.
            if (!PeerSessionReleaseHub.Shared.Register(ledger))
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Dialogue shadow was not registered for peer release");
            dialogueShadow = new DialogueSessionShadow(ledger);
            return dialogueShadow;
        }

        private bool TryShadowLocalKey(out PeerSessionKey key)
        {
            key = default(PeerSessionKey);
            return TryCaptureLocalDialogueActor(out CharacterActorContext localActor) &&
                   PeerSessionKeyActorExtensions.TryFromActor(localActor, out key);
        }

        // The session receipt of a paid answer. The menu owner files it before the native option debits and marks it
        // at the hand-off to the menu callback; from then on a failed broadcast cannot veto the branch (see
        // OnlineDialoguePatches). It sends nothing and decides nobody's price: the branch record only carries its digest.
        private static DialoguePaidChoiceLedger paidChoiceLedger;

        private DialoguePaidChoiceLedger GetPaidChoiceLedger()
        {
            if (paidChoiceLedger != null)
                return paidChoiceLedger;

            var receipts = new DialoguePaidChoiceLedger(
                DialoguePaidChoiceLedger.DefaultMaxOwners,
                null);
            // Session scope, like the dialogue shadow: the hub releases the receipts on departure and at the session
            // boundaries, and a scene load leaves them alone.
            if (!PeerSessionReleaseHub.Shared.Register(receipts))
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Paid answer receipts were not registered for peer release");
            paidChoiceLedger = receipts;
            return paidChoiceLedger;
        }

        /// <summary>
        /// File the receipt of a priced answer for the local menu owner, before the native option debits. False, with
        /// nothing filed, when the menu is not the local player's or when the ledger refuses the click (a replay, another
        /// price, a second answer of the menu, a stale menu or admission, a full table). The click must then stop before
        /// the debit. On success <paramref name="ownerKey"/> is the exact key the receipt was filed under: the mark and
        /// the settle name the receipt by it, so they do not depend on the admission as it looks after the debit.
        /// </summary>
        internal bool TryReservePaidChoice(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            string answerId,
            string priceDigest,
            out PeerSessionKey ownerKey,
            out DialoguePaidChoiceResult result)
        {
            ownerKey = default(PeerSessionKey);
            result = DialoguePaidChoiceResult.RejectedInvalid;
            if (!TryShadowLocalKey(out PeerSessionKey local))
                return false;
            if (local.SteamId != menuOwnerSteamId)
            {
                result = DialoguePaidChoiceResult.RejectedNotOwner;
                return false;
            }

            if (!GetPaidChoiceLedger().TryReserve(
                    local, local, menuGeneration, answerId, priceDigest, out result))
            {
                return false;
            }

            ownerKey = local;
            return true;
        }

        /// <summary>
        /// Mark the debit at the hand-off to the menu callback, on the exact key the receipt was filed under. True only
        /// when that receipt is held and still reserved. The caller has already decided that the branch runs, so a
        /// false answer only means the ledger has nothing to record.
        /// </summary>
        internal bool TryMarkPaidChoiceDebited(PeerSessionKey owner, ulong menuGeneration, string answerId)
        {
            return paidChoiceLedger != null &&
                   paidChoiceLedger.TryMarkDebited(owner, menuGeneration, answerId, out DialoguePaidChoiceResult _);
        }

        /// <summary>Settle the click when the native option returned. See <see cref="DialoguePaidChoiceLedger.TrySettle"/>.</summary>
        internal void SettlePaidChoice(
            PeerSessionKey owner,
            ulong menuGeneration,
            string answerId,
            bool callbackThrew)
        {
            if (paidChoiceLedger == null)
                return;

            if (paidChoiceLedger.TrySettle(
                    owner, menuGeneration, answerId, callbackThrew, out DialoguePaidChoiceResult result) &&
                callbackThrew)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Paid answer settled after a failed or unknown native call: the receipt stays {result} " +
                    "and a replayed click is refused");
            }
        }

        private string PaidChoiceDigestFor(PeerSessionKey owner, ulong menuGeneration, string answerId)
        {
            return paidChoiceLedger != null &&
                   paidChoiceLedger.TryGetState(owner, menuGeneration, answerId, out DialoguePaidChoiceState _, out string digest)
                ? digest
                : string.Empty;
        }

        private void ShadowDialogue(string what, Action<DialogueSessionShadow> record)
        {
            try
            {
                record(GetDialogueShadow());
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Dialogue shadow {what} failed; no behaviour changed: {ex.Message}");
            }

            dialogueShadowCheckPending = true;
        }

        private void RecordShadowRemoteAnswer(
            CharacterActorContext chooser,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            ShadowDialogue("answer", shadow =>
            {
                if (PeerSessionKeyActorExtensions.TryFromActor(chooser, out PeerSessionKey chooserKey) &&
                    shadow.TryFindSessionKey(menuOwnerSteamId, out PeerSessionKey owner))
                {
                    RecordShadowAcceptedAnswer(
                        shadow, owner, chooserKey, menuOwnerSteamId, menuGeneration, choiceIndex, choiceText,
                        string.Empty);
                }
            });
        }

        /// <summary>
        /// Files one answer in the shadow. The branch identity is filed only when
        /// the shadow accepted the answer, under the menu owner that filed it,
        /// with the price digest of a paid answer (empty when it charged nothing).
        /// Record only: no branch reads this back.
        /// </summary>
        private static void RecordShadowAcceptedAnswer(
            DialogueSessionShadow shadow,
            PeerSessionKey owner,
            PeerSessionKey chooser,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            string priceDigest)
        {
            if (shadow.RecordAnswer(owner, chooser, menuGeneration, choiceIndex, choiceText) !=
                DialogueLedgerResult.Accepted)
            {
                return;
            }

            shadow.RecordBranchChoice(new DialogueBranchIdentity(
                menuOwnerSteamId,
                menuGeneration,
                choiceIndex,
                choiceText,
                chooser.SteamId,
                priceDigest));
        }

        private void CheckDialogueShadowDivergence()
        {
            DialogueSessionShadow shadow = dialogueShadow;
            if (shadow == null)
                return;

            try
            {
                if (shadow.TryDescribeDivergence(
                        dialogueInitiator.m_SteamID,
                        LastDialogueAdvancer.m_SteamID,
                        out string message))
                {
                    CoopMod.Logger.LogInfo($"{LogPrefix} {message}");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Dialogue shadow divergence check failed: {ex.Message}");
            }
        }

        public void NotifyDialogueStart(string npcId)
        {
            if (!ShouldSyncDialogue()) return;

            CoopMod.Logger.LogInfo($"{LogPrefix} Local player started dialogue with {npcId}");

            ClearPendingRemoteOptions(CSteamID.Nil);
            ClearPlayerLineSpeaker();
            ownedCutsceneDialogueSession = false;
            dialogueInitiator = SteamUser.GetSteamID();
            LastDialogueAdvancer = dialogueInitiator;
            LocalPlayerLastAdvanced = true;
            IsInSyncedDialogue = true;
            lastLocalPresentationActivityAt = Time.realtimeSinceStartup;
            TryCaptureLocalDialogueActor(out localPresentationActor);

            ShadowDialogue("begin", shadow =>
            {
                if (TryShadowLocalKey(out PeerSessionKey owner))
                    shadow.RecordStart(owner, npcId, DialogueSessionOrigin.NpcInteraction);
            });

            string message = $"{MSG_DIALOGUE_START}{npcId}";
            BroadcastDialogueMessage(message);
        }

        private int lastOwnerAdvancedBubbleId;
        private int lastMirrorSteppedBubbleId;
        private int lastForwardedBubbleId;
        private float lastForwardedAt = float.NegativeInfinity;
        // Set when this player asked the owner to advance and the owner's advance
        // has not arrived yet. That advance is then this player's, so the next
        // player line is shown above this player.
        private bool forwardedAdvancePending;
        private const float ForwardedAdvanceAttributionSeconds = 2f;
        // The player whose click advanced the last line: the next player line is
        // shown above that player, and that player answers the next free answer
        // menu. The owner names it in each advance it broadcasts, so every peer
        // agrees. Ownership of the dialogue and LastDialogueAdvancer never change
        // with it.
        private CSteamID playerLineSpeaker = CSteamID.Nil;
        private CSteamID playerLineSpeakerDialogue = CSteamID.Nil;
        private bool applyingParticipantAdvance;

        private void SetPlayerLineSpeaker(CSteamID speaker)
        {
            playerLineSpeaker = speaker;
            playerLineSpeakerDialogue = dialogueInitiator;
            playerLineSpeakerSetAt = Time.realtimeSinceStartup;
        }

        // A player line follows the advance that names its speaker. Speech that
        // comes long after that advance is not the next line of the dialogue, so
        // it keeps its own speaker even if a session was left open.
        private float playerLineSpeakerSetAt = float.NegativeInfinity;
        private const float PlayerLineSpeakerRoutingSeconds = 20f;

        /// <summary>
        /// The participant line speaker for routing a player speech bubble:
        /// only while the advance that named it is recent.
        /// </summary>
        internal bool TryGetRecentParticipantLineSpeaker(out CSteamID speaker)
        {
            // The owner's next line can arrive before its advance that names
            // this player: a player line that follows this player's forwarded
            // click moments ago is this player's.
            if (forwardedAdvancePending && IsInSyncedDialogue &&
                dialogueInitiator != CSteamID.Nil &&
                dialogueInitiator != SteamUser.GetSteamID() &&
                Time.realtimeSinceStartup - lastForwardedAt <= ForwardedAdvanceAttributionSeconds)
            {
                speaker = SteamUser.GetSteamID();
                return true;
            }
            float age = Time.realtimeSinceStartup - playerLineSpeakerSetAt;
            if (age < 0f || age > PlayerLineSpeakerRoutingSeconds)
            {
                speaker = CSteamID.Nil;
                return false;
            }
            return TryGetParticipantLineSpeaker(out speaker);
        }

        // A dialogue's line speaker never carries into the next dialogue, even
        // one the same player owns.
        private void ClearPlayerLineSpeaker()
        {
            playerLineSpeaker = CSteamID.Nil;
            playerLineSpeakerDialogue = CSteamID.Nil;
            playerLineSpeakerSetAt = float.NegativeInfinity;
            forwardedAdvancePending = false;
        }

        // Set when this machine opened the shared dialogue of a cutscene it runs
        // as the dialogue owner. A cutscene has no native dialogue end, so that
        // session ends with the cutscene (EndOwnedCutsceneDialogue); left open,
        // its owner and line speaker would claim later unrelated player lines.
        private bool ownedCutsceneDialogueSession;

        /// <summary>
        /// The owner's cutscene finished: close the shared dialogue it opened.
        /// Each peer closes its own side; observers close theirs when their copy
        /// of the cutscene completes. A dialogue opened by an NPC interaction is
        /// left to its own end.
        /// </summary>
        internal void EndOwnedCutsceneDialogue(string scriptName)
        {
            if (!ownedCutsceneDialogueSession)
                return;
            ownedCutsceneDialogueSession = false;
            if (!IsLocallyOwnedDialogue)
                return;

            ClearPendingRemoteOptions(CSteamID.Nil);
            IsInSyncedDialogue = false;
            dialogueInitiator = CSteamID.Nil;
            LastDialogueAdvancer = CSteamID.Nil;
            LocalPlayerLastAdvanced = false;
            ClearPlayerLineSpeaker();
            lastLocalPresentationActivityAt = float.NegativeInfinity;
            localPresentationActor = null;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Closed the shared dialogue of the finished cutscene \"{scriptName}\"");
        }

        /// <summary>
        /// The player a player line should be shown above when that is not the
        /// dialogue's owner: a participant whose click advanced the last line.
        /// False when the owner advanced it, or outside a shared dialogue.
        /// </summary>
        internal bool TryGetParticipantLineSpeaker(out CSteamID speaker)
        {
            speaker = playerLineSpeaker;
            return IsInSyncedDialogue && speaker != CSteamID.Nil &&
                dialogueInitiator != CSteamID.Nil &&
                playerLineSpeakerDialogue == dialogueInitiator &&
                speaker != dialogueInitiator;
        }

        /// <summary>
        /// The local player is the participant the owner named as the speaker of
        /// the next player line in the owner's dialogue, so it answers the owner's
        /// next free answer menu.
        /// </summary>
        internal bool IsLocalChooserFor(ulong menuOwnerSteamId)
        {
            return TryGetAnswererFor(menuOwnerSteamId, out CSteamID answerer) &&
                answerer == SteamUser.GetSteamID();
        }

        /// <summary>
        /// The participant (not the owner) who answers the next free menu of the
        /// given owner's dialogue: the one whose click advanced its last line.
        /// </summary>
        internal bool TryGetAnswererFor(ulong menuOwnerSteamId, out CSteamID answerer)
        {
            answerer = CSteamID.Nil;
            return menuOwnerSteamId != 0UL &&
                dialogueInitiator.m_SteamID == menuOwnerSteamId &&
                TryGetParticipantLineSpeaker(out answerer);
        }

        /// <summary>The local player answers the next free menu of the owner's dialogue.</summary>
        internal bool IsLocalAnswerChooser => IsLocalChooserFor(dialogueInitiator.m_SteamID);

        /// <summary>
        /// The local player takes part in a shared dialogue that another player
        /// owns. Its clicks are forwarded to the owner instead of advancing the
        /// local bubble, which would desynchronise the conversation.
        /// </summary>
        internal bool ShouldForwardLocalAdvanceToOwner() =>
            IsInSyncedDialogue && ShouldSyncDialogue() &&
            dialogueInitiator != CSteamID.Nil &&
            dialogueInitiator != SteamUser.GetSteamID();

        // A click sent for a line whose advance never came (the owner was
        // still typing it, or the request was lost) left that line stuck: a
        // repeat on the same line was never sent again. A repeat is now sent
        // once the line has waited this long since the last request.
        private const float RepeatForwardSeconds = 1.5f;

        private bool IsRepeatForward(int bubbleId, float now)
        {
            if (now - lastForwardedAt < 0.2f)
                return true;
            if (bubbleId != lastForwardedBubbleId)
                return false;
            if (now - lastForwardedAt < RepeatForwardSeconds)
                return true;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} The line forwarded {now - lastForwardedAt:F1} s ago did not advance; sending the click again");
            return false;
        }

        /// <summary>Diagnostics only: how this player's clicks would be routed now.</summary>
        internal string DescribeClickRouting()
        {
            CSteamID local = SteamUser.GetSteamID();
            return $"shared={IsInSyncedDialogue}, nearbyOrLocked={ShouldSyncDialogue()}, " +
                $"owner={(dialogueInitiator == CSteamID.Nil ? "none" : dialogueInitiator == local ? "this player" : "another player")}, " +
                $"locallyOwned={IsLocallyOwnedDialogue}";
        }

        /// <summary>
        /// Sends one advance request to the dialogue owner for this bubble. A
        /// click within a short interval is not sent again, nor a repeat on the
        /// same bubble until RepeatForwardSeconds have passed.
        /// </summary>
        internal void RequestOwnerAdvance(SpeechBubbleGUI bubble)
        {
            if (!ShouldForwardLocalAdvanceToOwner() || bubble == null)
                return;
            int bubbleId = bubble.GetInstanceID();
            float now = Time.realtimeSinceStartup;
            if (IsRepeatForward(bubbleId, now))
                return;
            lastForwardedBubbleId = bubbleId;
            lastForwardedAt = now;
            forwardedAdvancePending = true;
            RecordLocalPresentationActivity();
            CoopMod.Logger.LogInfo($"{LogPrefix} Forwarded local advance to the dialogue owner");
            SteamP2PManager.Instance?.SendDialogueMessage(dialogueInitiator, MSG_DIALOGUE_ADVANCE);
        }

        /// <summary>
        /// A player who has joined a scene another player runs, when this
        /// machine's dialogue state does not name that player as the owner
        /// (the morgue scene after the donkey: the joined player's clicks were
        /// neither sent nor applied). The click goes to the scene's runner, who
        /// steps the line for everyone, as a forwarded click to the owner does.
        /// True when the click was taken (sent, or a repeat on the same line).
        /// </summary>
        internal bool RequestSceneRunnerAdvance(SpeechBubbleGUI bubble, CSteamID runner)
        {
            if (!IsOnline || bubble == null || runner == CSteamID.Nil ||
                runner == SteamUser.GetSteamID() || IsLocallyOwnedDialogue)
                return false;
            int bubbleId = bubble.GetInstanceID();
            float now = Time.realtimeSinceStartup;
            if (IsRepeatForward(bubbleId, now))
                return true;
            lastForwardedBubbleId = bubbleId;
            lastForwardedAt = now;
            RecordLocalPresentationActivity();
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Forwarded local advance to the scene's runner; this player's dialogue state " +
                $"did not name an owner (shared={IsInSyncedDialogue}, nearby or locked={ShouldSyncDialogue()}, " +
                $"owner={(dialogueInitiator == CSteamID.Nil ? "none" : dialogueInitiator == runner ? "runner" : "another player")})");
            SteamP2PManager.Instance?.SendDialogueMessage(runner, MSG_DIALOGUE_ADVANCE);
            return true;
        }

        /// <summary>
        /// The owner applies a participant's advance request as if it had
        /// clicked its current bubble, once per bubble, and broadcasts the
        /// advance so every peer steps.
        /// </summary>
        private void ApplyParticipantAdvanceRequest(CSteamID senderID, string senderName)
        {
            SpeechBubbleGUI bubble = FindActiveDialogueBubble();
            if (bubble == null || bubble.GetInstanceID() == lastOwnerAdvancedBubbleId)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Ignored {senderName}'s advance: no new line to advance");
                return;
            }
            lastOwnerAdvancedBubbleId = bubble.GetInstanceID();
            // The participant advanced this line, so the next player line is shown
            // above that participant. Set before the bubble closes: the next line
            // can open inside ForceHide.
            CSteamID previousSpeaker = playerLineSpeaker;
            SetPlayerLineSpeaker(senderID);
            applyingParticipantAdvance = true;
            try
            {
                try { bubble.ForceHide(false); }
                catch (Exception ex)
                {
                    SetPlayerLineSpeaker(previousSpeaker);
                    CoopMod.Logger.LogWarning($"{LogPrefix} Could not apply {senderName}'s advance: {ex.Message}");
                    return;
                }
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied {senderName}'s advance as the dialogue owner");
                NotifyDialogueAdvance();
            }
            finally { applyingParticipantAdvance = false; }
        }

        /// <summary>
        /// Names who advanced the line the owner's advance just ended: the player
        /// the owner named in the advance, when it is a player of this session.
        /// An advance without a name falls back to this player when it asked for
        /// that advance moments ago, and to the owner otherwise. The next player
        /// line is shown above that player.
        /// </summary>
        private void AttributeOwnerAdvance(CSteamID ownerID, ulong announcedSpeaker)
        {
            bool requestedHere = forwardedAdvancePending &&
                Time.realtimeSinceStartup - lastForwardedAt <= ForwardedAdvanceAttributionSeconds;
            forwardedAdvancePending = false;
            CSteamID announced = new CSteamID(announcedSpeaker);
            if (announcedSpeaker != 0UL &&
                (announced == SteamUser.GetSteamID() ||
                 OnlineCoopManager.Instance?.IsRemotePlayer(announced) == true))
            {
                SetPlayerLineSpeaker(announced);
                return;
            }
            SetPlayerLineSpeaker(requestedHere ? SteamUser.GetSteamID() : ownerID);
        }

        /// <summary>
        /// Broadcasts the owner's advance naming the player whose click it was.
        /// False when there is no speaker to name or no transport, so the caller
        /// sends the plain advance.
        /// </summary>
        private bool TryBroadcastAdvanceWithLineSpeaker()
        {
            SteamP2PManager p2p = SteamP2PManager.Instance;
            if (p2p == null || playerLineSpeaker == CSteamID.Nil ||
                playerLineSpeakerDialogue != dialogueInitiator)
                return false;
            var lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil)
                return false;
            CSteamID myID = SteamUser.GetSteamID();
            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (memberID != myID)
                    p2p.SendDialogueAdvanceTo(memberID, playerLineSpeaker.m_SteamID);
            }
            // Every peer starts the speaker's routing window at the advance
            // that names it (AttributeOwnerAdvance), so the owner does too. A
            // line ending on its timer named the speaker without restarting
            // the owner's window: 20 s later the owner put the next player
            // line above itself while the others put it above the speaker.
            playerLineSpeakerSetAt = Time.realtimeSinceStartup;
            return true;
        }

        /// <summary>
        /// The owner's line ended without a click (reading timer or script). Broadcast
        /// the advance so observers' cutscene copies, which hold their line, step with
        /// the owner. A line the owner already advanced for a participant's request
        /// is not announced twice. Does not change who advanced last.
        /// </summary>
        internal bool NotifyOwnerLineEnded(int bubbleId)
        {
            if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue() ||
                bubbleId == lastOwnerAdvancedBubbleId)
                return false;
            lastOwnerAdvancedBubbleId = bubbleId;
            // A line ending on its own is the scene moving on: it keeps the
            // stuck-control safety net from cutting a running scene short.
            RecordLocalPresentationActivity();
            CoopMod.Logger.LogInfo($"{LogPrefix} Owner's line ended by timer/script - broadcasting advance");
            if (!TryBroadcastAdvanceWithLineSpeaker())
                BroadcastDialogueMessage(MSG_DIALOGUE_ADVANCE);
            return true;
        }

        private void StepLocalMirrorCopyOnce()
        {
            SpeechBubbleGUI bubble = FindActiveDialogueBubble();
            if (bubble == null || bubble.GetInstanceID() == lastMirrorSteppedBubbleId)
                return;
            lastMirrorSteppedBubbleId = bubble.GetInstanceID();
            try
            {
                bubble.ForceHide(false);
                CoopMod.Logger.LogInfo($"{LogPrefix} Stepped the local cutscene copy for the owner's advance");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Could not step the local cutscene copy: {ex.Message}");
            }
        }

        /// <summary>The first visible dialogue bubble that is not already leaving.</summary>
        private static SpeechBubbleGUI FindActiveDialogueBubble()
        {
            if (SpeechBubbleGUI.all == null || SpeechBubbleGUI.all.Count == 0)
                return null;
            foreach (SpeechBubbleGUI bubble in new List<SpeechBubbleGUI>(SpeechBubbleGUI.all.Values))
            {
                if (bubble == null || !bubble.gameObject.activeInHierarchy ||
                    ContextualSpeechPresentation.IsActorOwnedBubble(bubble) ||
                    IsBubbleDisappearing(bubble))
                    continue;
                return bubble;
            }
            return null;
        }

        private static readonly System.Reflection.FieldInfo BubbleDisappearingField =
            typeof(SpeechBubbleGUI).GetField("_disappearing",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static bool IsBubbleDisappearing(SpeechBubbleGUI bubble) =>
            BubbleDisappearingField != null && (bool)BubbleDisappearingField.GetValue(bubble);

        public void NotifyDialogueAdvance()
        {
            CoopMod.Logger.LogInfo($"{LogPrefix} NotifyDialogueAdvance called");

            if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue())
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Ignored local advance outside the local owner's dialogue");
                return;
            }

            CoopMod.Logger.LogInfo($"{LogPrefix} Local player advanced dialogue - broadcasting to remote");

            EnsureDialogueSession(SteamUser.GetSteamID());
            RecordLocalPresentationActivity();
            LastDialogueAdvancer = SteamUser.GetSteamID();
            LocalPlayerLastAdvanced = true;
            // The owner's own click: its next player line is its own.
            if (!applyingParticipantAdvance)
                SetPlayerLineSpeaker(SteamUser.GetSteamID());

            ShadowDialogue("advance", shadow =>
            {
                if (TryShadowLocalKey(out PeerSessionKey owner))
                    shadow.RecordAdvance(owner, owner);
            });

            if (!TryBroadcastAdvanceWithLineSpeaker())
                BroadcastDialogueMessage(MSG_DIALOGUE_ADVANCE);
        }

        /// <summary>
        /// Give a cutscene that starts independently on both peers the same initial
        /// dialogue owner. The first player to advance a bubble takes ownership from
        /// here through the normal dialogue-advance messages.
        /// </summary>
        public void EnsureCutsceneDialogueOwner(CSteamID owner)
        {
            if (!IsOnline || owner == CSteamID.Nil)
                return;

            CSteamID localID = SteamUser.GetSteamID();
            if (owner == localID)
            {
                // Only a session this cutscene opens is the cutscene's to end; an
                // NPC conversation this player already owns keeps its own end.
                if (!IsLocallyOwnedDialogue)
                {
                    ownedCutsceneDialogueSession = true;
                    ClearPlayerLineSpeaker();
                }
                dialogueInitiator = localID;
                LastDialogueAdvancer = localID;
                LocalPlayerLastAdvanced = true;
                IsInSyncedDialogue = true;
                lastLocalPresentationActivityAt = Time.realtimeSinceStartup;
                TryCaptureLocalDialogueActor(out localPresentationActor);
                EnsureRetainedDialoguePresentation().Reconcile();
                return;
            }

            if (!TryEnterRemoteActor(
                    owner,
                    "cutscene dialogue owner",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
                RetainedDialogueRecord record =
                    BindRemoteDialogueActor(actor, "cutscene-dialogue");
                if (record != null)
                {
                        EnsureRetainedDialogueCoordinator().SelectIfVacant(record);
                }
            }
        }

        internal bool TryEnterRemoteDialoguePresentationActor(
            CSteamID senderID,
            out CharacterActorScope scope)
        {
            scope = null;
            RetainedDialogueRecord record = senderID == CSteamID.Nil
                ? null
                : EnsureRetainedDialoguePresentation().FindBySteamId(senderID.m_SteamID);
            CharacterActorContext actor = record?.Actor as CharacterActorContext;
            if (actor == null ||
                !EnsureRetainedDialoguePresentation().IsCurrent(record) ||
                HasDifferentCurrentActor(actor))
            {
                return false;
            }

            return TryEnterBoundActor(
                actor,
                senderID,
                "remote dialogue presentation",
                out scope);
        }

        internal bool TryGetRemoteDialogueActorContext(
            CSteamID senderID,
            out CharacterActorContext actor)
        {
            RetainedDialogueRecord record = senderID == CSteamID.Nil
                ? null
                : EnsureRetainedDialoguePresentation().FindBySteamId(senderID.m_SteamID);
            actor = record?.Actor as CharacterActorContext;
            if (actor == null ||
                !EnsureRetainedDialoguePresentation().IsCurrent(record) ||
                !IsActorBindingLive(actor, out CharacterHandleFailure _))
            {
                actor = null;
                return false;
            }

            return true;
        }

        public void NotifyDialogueChoice(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            if (!IsLocallyOwnedDialogue || !ShouldSyncDialogue() ||
                menuOwnerSteamId != localSteamId ||
                menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                LogActorBindingRejection(
                    "local dialogue choice without a live menu generation",
                    CharacterHandleFailure.InvalidHandle);
                return;
            }

            CoopMod.Logger.LogInfo($"{LogPrefix} Local player chose option {choiceIndex}: {choiceText}");

            EnsureDialogueSession(SteamUser.GetSteamID());
            RecordLocalPresentationActivity();
            LastDialogueAdvancer = SteamUser.GetSteamID();
            LocalPlayerLastAdvanced = true;

            ShadowDialogue("answer", shadow =>
            {
                if (TryShadowLocalKey(out PeerSessionKey chooser) &&
                    shadow.TryFindSessionKey(menuOwnerSteamId, out PeerSessionKey owner))
                {
                    RecordShadowAcceptedAnswer(
                        shadow, owner, chooser, menuOwnerSteamId, menuGeneration, choiceIndex, choiceText,
                        PaidChoiceDigestFor(chooser, menuGeneration, choiceText));
                }
            });

            SteamP2PManager.Instance?.SendDialogueChoice(
                menuOwnerSteamId,
                menuGeneration,
                choiceIndex,
                choiceText);
        }

        public ulong NotifyDialogueOptions(
            List<AnswerVisualData> answers,
            bool showToLeft,
            out bool requiresGeneratedLifetime,
            out List<string> generatedAnswerIds,
            out CharacterActorContext menuOwnerActor)
        {
            requiresGeneratedLifetime = false;
            generatedAnswerIds = null;
            menuOwnerActor = null;
            if (!ShouldSyncDialogue() || answers == null)
                return 0UL;

            List<AnswerVisualData> visibleAnswers =
                GetVisibleAnswers(answers);
            if (visibleAnswers.Count == 0)
                return 0UL;

            requiresGeneratedLifetime = true;

            // Prepare the exact local owner before allocating or publishing a
            // menu lifetime. Peers must never install a grant whose owner could
            // not bind the corresponding local GUI.
            if (!TryCaptureLocalDialogueActor(out menuOwnerActor) ||
                !IsExactActorAdmissionCurrent(menuOwnerActor))
            {
                menuOwnerActor = null;
                LogActorBindingRejection(
                    "local dialogue options without an exact owner admission",
                    CharacterHandleFailure.MissingActorContext);
                return 0UL;
            }

            if (!TryAllocateLocalMenuGeneration(
                    out ulong menuGeneration))
            {
                return 0UL;
            }

            generatedAnswerIds = new List<string>(visibleAnswers.Count);
            for (int i = 0; i < visibleAnswers.Count; i++)
                generatedAnswerIds.Add(visibleAnswers[i].id);

            CSteamID localID = SteamUser.GetSteamID();
            ClearPendingRemoteOptions(CSteamID.Nil);
            EnsureDialogueSession(localID);
            dialogueInitiator = localID;
            LastDialogueAdvancer = localID;
            LocalPlayerLastAdvanced = true;

            localPresentationActor = menuOwnerActor;
            RecordLocalPresentationActivity();
            EnsureRetainedDialoguePresentation().Reconcile();
            CharacterActorContext menuOwner = menuOwnerActor;
            List<string> answerIds = generatedAnswerIds;
            ShadowDialogue("menu", shadow =>
            {
                if (PeerSessionKeyActorExtensions.TryFromActor(menuOwner, out PeerSessionKey owner))
                    shadow.RecordMenu(owner, menuGeneration, answerIds, new[] { owner });
            });

            SteamP2PManager.Instance?.SendDialogueOptions(
                menuGeneration,
                visibleAnswers,
                showToLeft);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Broadcast {visibleAnswers.Count} visible " +
                $"dialogue options (menu={menuGeneration})");
            return menuGeneration;
        }

        public void NotifyDialogueHover(int choiceIndex)
        {
            if (!IsOnline ||
                !IsLocallyOwnedDialogue)
            {
                return;
            }

            SteamP2PManager.Instance?.SendDialogueHover(choiceIndex);
        }

        public void NotifyDialogueEnd()
        {
            // Only the initiating machine can announce this session's end.
            // Observer GUI cleanup must never terminate somebody else's dialogue.
            if (!IsLocallyOwnedDialogue) return;

            ShadowDialogue("end", shadow =>
            {
                if (TryShadowLocalKey(out PeerSessionKey owner))
                    shadow.RecordEnd(owner, owner);
            });

            BroadcastDialogueEnd("Dialogue ended");
        }

        internal void NotifyAuthoritativeDialogueEnd()
        {
            BroadcastDialogueEnd("Authoritative dialogue ended");
        }

        private void BroadcastDialogueEnd(string logMessage)
        {
            Patches.DialogueBranchSyncPatches.Reset();
            CoopMod.Logger.LogInfo($"{LogPrefix} {logMessage}");
            IsInSyncedDialogue = false;
            dialogueInitiator = CSteamID.Nil;
            LastDialogueAdvancer = CSteamID.Nil;
            LocalPlayerLastAdvanced = false;
            ClearPlayerLineSpeaker();
            ownedCutsceneDialogueSession = false;
            recentSpeech.Clear();
            lastLocalPresentationActivityAt = float.NegativeInfinity;
            localPresentationActor = null;

            TryDialogueCleanup(
                "local NPC dialogue end",
                () => Patches.NpcInteractionSyncPatches
                    .NotifyLocalNpcInteractionDialogueEnded());
            ClearPendingRemoteOptions(CSteamID.Nil);
            EnsureRetainedDialoguePresentation().Reconcile();
            SyncRetainedDialogueProjection();
            EnsureRetainedDialoguePresentation().TryApplySelectedAdvance();

            BroadcastDialogueMessage(MSG_DIALOGUE_END);
        }

        public void SyncSpeechBubble(long speakerId, string text, bool isPlayer)
        {
            if (!IsOnline || string.IsNullOrEmpty(text)) return;

            string speakerKey = BuildSpeakerKey(speakerId, string.Empty, Vector3.zero, 0, isPlayer);
            RecordRecentSpeech(speakerKey, text);
            SteamP2PManager.Instance?.SendDialogueBubble(speakerKey, text);
        }

        public void NotifyAmbientSpeechBubble(WorldGameObject speaker, string text, int bubbleType, bool sayAsPlayer)
        {
            if (IsApplyingAmbientSpeech || speaker == null || string.IsNullOrEmpty(text) || !IsOnline) return;
            if (Patches.CutsceneSyncPatches.ShouldSuppressAmbientSpeechRelay()) return;

            bool isPlayerSpeech = sayAsPlayer || speaker.is_player;

            long uniqueId = speaker.is_player ? 0L : speaker.unique_id;
            Vector3 position = speaker.transform != null ? speaker.transform.position : speaker.pos3;
            string speakerKey = BuildSpeakerKey(uniqueId, speaker.obj_id ?? string.Empty, position, bubbleType, isPlayerSpeech);
            RecordRecentSpeech(speakerKey, text);
            SteamP2PManager.Instance?.SendDialogueBubble(speakerKey, text);
            RememberRelayedContextualLine(speaker, speakerKey, text, bubbleType, isPlayerSpeech);
        }

        // The local keeper's last relayed contextual line (a refusal such as the
        // locked hatch): when its bubble closes here, its copies close too.
        private SpeechBubbleGUI relayedContextualLine;
        private string relayedContextualLineKey;
        private string relayedContextualLineText;

        // Per sender, the copy of that player's last contextual line shown here.
        private sealed class RelayedContextualCopy
        {
            internal SpeechBubbleGUI Bubble;
            internal string Text;
        }
        private readonly Dictionary<ulong, RelayedContextualCopy> relayedContextualCopies =
            new Dictionary<ulong, RelayedContextualCopy>();

        private static bool TryGetContextualPlayerBubble(
            WorldGameObject speaker,
            string text,
            int bubbleType,
            bool isPlayerSpeech,
            out SpeechBubbleGUI bubble)
        {
            bubble = null;
            return speaker != null && isPlayerSpeech &&
                ContextualSpeechPresentation.IsActorOwnedMessage(
                    text, (SpeechBubbleGUI.SpeechBubbleType)bubbleType, true) &&
                SpeechBubbleGUI.all != null &&
                SpeechBubbleGUI.all.TryGetValue(speaker.unique_id, out bubble) &&
                bubble != null &&
                ContextualSpeechPresentation.IsActorOwnedBubble(bubble);
        }

        private void RememberRelayedContextualLine(
            WorldGameObject speaker,
            string speakerKey,
            string text,
            int bubbleType,
            bool isPlayerSpeech)
        {
            if (!TryGetContextualPlayerBubble(
                    speaker, text, bubbleType, isPlayerSpeech,
                    out SpeechBubbleGUI bubble))
                return;
            relayedContextualLine = bubble;
            relayedContextualLineKey = speakerKey;
            relayedContextualLineText = text;
        }

        /// <summary>
        /// The local keeper's relayed contextual line started closing (a click
        /// or its reading timer): tell the other players to close their copy.
        /// </summary>
        internal void NotifyContextualSpeechClosed(SpeechBubbleGUI bubble)
        {
            if (ReferenceEquals(bubble, null) ||
                !ReferenceEquals(bubble, relayedContextualLine))
                return;
            string key = relayedContextualLineKey;
            string text = relayedContextualLineText;
            relayedContextualLine = null;
            relayedContextualLineKey = null;
            relayedContextualLineText = null;
            if (!IsOnline || string.IsNullOrEmpty(text))
                return;
            SteamP2PManager.Instance?.SendDialogueBubbleClosed(key, text);
        }

        private void HandleRemoteSpeechBubbleClosed(CSteamID senderID, string text)
        {
            if (!IsOnline ||
                !relayedContextualCopies.TryGetValue(
                    senderID.m_SteamID, out RelayedContextualCopy copy) ||
                !string.Equals(copy.Text, text, StringComparison.Ordinal))
                return;
            relayedContextualCopies.Remove(senderID.m_SteamID);
            SpeechBubbleGUI bubble = copy.Bubble;
            if (bubble == null || !bubble.gameObject.activeInHierarchy ||
                !ContextualSpeechPresentation.IsActorOwnedBubble(bubble))
                return;
            bubble.ForceHide(false);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Closed {SteamFriends.GetFriendPersonaName(senderID)}'s " +
                $"\"{text}\" line here: they closed theirs");
        }

        private bool ShouldSyncDialogue()
        {
            if (!IsOnline) return false;

            var gameLoadSync = GameLoadSync.Instance;
            // In the intro phase dialogue syncs regardless of distance. This runs
            // for every dialogue check, so it logs nothing.
            if (gameLoadSync != null && gameLoadSync.IsInIntroPhase)
                return true;

            try
            {
                // A locked player shares the scene it is locked in with every
                // player, wherever they are. Its own talk with an NPC locks it
                // too, but that talk is shared only with players nearby: a talk
                // across the map showed its lines and answers to the other
                // player (live 12-06). A cutscene the talk started is a scene.
                var pc = MainGame.me?.player_char;
                if (pc != null && !pc.control_enabled &&
                    (!Patches.NpcInteractionSyncPatches.HasLocalNpcDialoguePresentation() ||
                     Patches.CutsceneSyncPatches.HasActiveLocalCutscenePresentation()))
                    return true;
            }
            catch { }

            return ArePlayersCloseEnough();
        }

        private void BroadcastDialogueMessage(string message)
        {
            var lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobbyID == CSteamID.Nil) return;

            CSteamID myID = SteamUser.GetSteamID();
            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);

            for (int i = 0; i < memberCount; i++)
            {
                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (memberID != myID)
                {
                    SteamP2PManager.Instance?.SendDialogueMessage(memberID, message);
                }
            }
        }

        private void OnDialogueMessageReceived(CSteamID senderID, Network.Op op, Network.MsgReader reader)
        {
            switch (op)
            {
                case Network.Op.DialogueStart:
                    if (TryReadDialogueStart(ref reader, out string npcId))
                        HandleRemoteDialogueStart(senderID, npcId);
                    break;

                case Network.Op.DialogueAdvance:
                    // The owner's advance names the player whose click it was.
                    if (reader.Remaining == sizeof(ulong))
                        HandleRemoteDialogueAdvance(senderID, reader.ReadUInt64());
                    else if (TryReadEmptyDialoguePayload(ref reader, "dialogue advance"))
                        HandleRemoteDialogueAdvance(senderID);
                    break;

                case Network.Op.DialogueChoice:
                    if (TryReadDialogueChoice(
                            ref reader,
                            out ulong choiceMenuOwnerSteamId,
                            out ulong choiceMenuGeneration,
                            out int choiceIndex,
                            out string choiceText))
                    {
                        HandleRemoteDialogueChoice(
                            senderID,
                            choiceMenuOwnerSteamId,
                            choiceMenuGeneration,
                            choiceIndex,
                            choiceText);
                    }
                    break;

                case Network.Op.DialogueOptions:
                    if (TryReadDialogueOptions(
                            ref reader,
                            out ulong optionMenuGeneration,
                            out List<AnswerVisualData> options,
                            out bool showToLeft))
                    {
                        HandleRemoteDialogueOptions(
                            senderID,
                            optionMenuGeneration,
                            options,
                            showToLeft);
                    }
                    break;

                case Network.Op.DialogueHover:
                    if (TryReadDialogueHover(ref reader, out int hoverIndex))
                        HandleRemoteDialogueHover(senderID, hoverIndex);
                    break;

                case Network.Op.DialogueEnd:
                    if (TryReadEmptyDialoguePayload(ref reader, "dialogue end"))
                        HandleRemoteDialogueEnd(senderID);
                    break;

                case Network.Op.DialogueBubble:
                    if (TryReadDialogueBubble(ref reader, out string speakerId, out string text))
                    {
                        if (lastReadDialogueBubbleClosed)
                            HandleRemoteSpeechBubbleClosed(senderID, text);
                        else
                            HandleRemoteSpeechBubble(senderID, speakerId, text);
                    }
                    break;
            }
        }

        // Start, advance, hover, end and bubble frames are read whole, like
        // choice and options: a short, malformed or over-long payload is
        // refused here, before its handler, instead of throwing into the
        // receive funnel or acting on a frame with bytes left over.
        private bool TryReadDialogueStart(ref Network.MsgReader reader, out string npcId)
        {
            npcId = null;
            try
            {
                string candidate = reader.ReadString();
                if (reader.Remaining != 0)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue start with trailing payload bytes");
                }
                npcId = candidate;
                return true;
            }
            catch (Exception)
            {
                return RejectMalformedDialoguePayload(
                    "malformed dialogue start payload");
            }
        }

        private bool TryReadEmptyDialoguePayload(ref Network.MsgReader reader, string boundary)
        {
            return reader.Remaining == 0 ||
                RejectMalformedDialoguePayload(boundary + " with trailing payload bytes");
        }

        private bool TryReadDialogueHover(ref Network.MsgReader reader, out int choiceIndex)
        {
            choiceIndex = -1;
            if (reader.Remaining != sizeof(int))
            {
                return RejectMalformedDialoguePayload(
                    "dialogue hover with a short or over-long payload");
            }
            choiceIndex = reader.ReadInt32();
            return true;
        }

        // Whether the bubble frame TryReadDialogueBubble last accepted closes
        // the sender's line instead of showing one.
        private bool lastReadDialogueBubbleClosed;

        private bool TryReadDialogueBubble(
            ref Network.MsgReader reader,
            out string speakerId,
            out string text)
        {
            speakerId = null;
            text = null;
            lastReadDialogueBubbleClosed = false;
            try
            {
                string candidateSpeaker = reader.ReadString();
                string candidateText = reader.ReadString();
                // One trailing byte 1 marks the speaker closing that line.
                bool candidateClosed = false;
                if (reader.Remaining == 1)
                {
                    if (reader.ReadByte() != 1)
                        return RejectMalformedDialoguePayload(
                            "dialogue bubble with an unknown closed flag");
                    candidateClosed = true;
                }
                if (reader.Remaining != 0)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue bubble with trailing payload bytes");
                }
                speakerId = candidateSpeaker;
                text = candidateText;
                lastReadDialogueBubbleClosed = candidateClosed;
                return true;
            }
            catch (Exception)
            {
                return RejectMalformedDialoguePayload(
                    "malformed dialogue bubble payload");
            }
        }

        private bool TryReadDialogueChoice(
            ref Network.MsgReader reader,
            out ulong menuOwnerSteamId,
            out ulong menuGeneration,
            out int choiceIndex,
            out string choiceText)
        {
            menuOwnerSteamId = 0UL;
            menuGeneration = 0UL;
            choiceIndex = -1;
            choiceText = null;
            try
            {
                if (reader.Remaining < 25 ||
                    reader.ReadUInt32() !=
                        SteamP2PManager.DialogueMenuLifetimeMagic)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue choice with a missing codec marker");
                }

                menuOwnerSteamId = reader.ReadUInt64();
                menuGeneration = reader.ReadUInt64();
                if (menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                    menuGeneration >
                        SteamP2PManager.MaximumDialogueMenuGeneration)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue choice with an invalid menu lifetime");
                }

                choiceIndex = reader.ReadInt32();
                choiceText = reader.ReadString();
                if (choiceIndex < 0 || string.IsNullOrEmpty(choiceText) ||
                    reader.Remaining != 0)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue choice with invalid or trailing payload");
                }
                return true;
            }
            catch (Exception)
            {
                return RejectMalformedDialoguePayload(
                    "malformed dialogue choice payload");
            }
        }

        private bool TryReadDialogueOptions(
            ref Network.MsgReader reader,
            out ulong menuGeneration,
            out List<AnswerVisualData> options,
            out bool showToLeft)
        {
            menuGeneration = 0UL;
            options = null;
            showToLeft = false;
            try
            {
                if (reader.Remaining < 14 ||
                    reader.ReadUInt32() !=
                        SteamP2PManager.DialogueMenuLifetimeMagic)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue options with a missing codec marker");
                }

                menuGeneration = reader.ReadUInt64();
                if (menuGeneration == 0UL ||
                    menuGeneration >
                        SteamP2PManager.MaximumDialogueMenuGeneration)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue options with an invalid menu generation");
                }

                showToLeft = reader.ReadBool();
                int optionCount = reader.ReadByte();
                if (optionCount <= 0 || optionCount > 64)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue options with an invalid option count");
                }

                var decodedOptions =
                    new List<AnswerVisualData>(optionCount);
                for (int i = 0; i < optionCount; i++)
                    decodedOptions.Add(ReadAnswerVisualData(ref reader, 0));
                if (reader.Remaining != 0)
                {
                    return RejectMalformedDialoguePayload(
                        "dialogue options with trailing payload bytes");
                }

                options = decodedOptions;
                return true;
            }
            catch (Exception)
            {
                options = null;
                return RejectMalformedDialoguePayload(
                    "malformed dialogue options payload");
            }
        }

        private bool RejectMalformedDialoguePayload(string boundary)
        {
            LogActorBindingRejection(
                boundary,
                CharacterHandleFailure.InvalidHandle);
            return false;
        }

        private void HandleRemoteDialogueStart(CSteamID senderID, string npcId)
        {
            if (!TryEnterRemoteActor(
                    senderID,
                    "dialogue start",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            string senderName = SteamFriends.GetFriendPersonaName(senderID);
            CoopMod.Logger.LogInfo($"{LogPrefix} {senderName} started dialogue with {npcId}");

            ClearPendingRemoteOptions(actor);
            ClearPlayerLineSpeaker();
            RetainedDialogueRecord started =
                BindRemoteDialogueActor(actor, npcId, replaceCurrent: true);
            SyncRetainedDialogueProjection();
            BindRelayedOpeningLine(senderID, actor, started, npcId);
            ShadowDialogue("begin", shadow =>
            {
                if (PeerSessionKeyActorExtensions.TryFromActor(actor, out PeerSessionKey owner))
                    shadow.RecordStart(owner, npcId, DialogueSessionOrigin.NpcInteraction);
            });
            }
        }

        private void HandleRemoteDialogueAdvance(CSteamID senderID, ulong announcedLineSpeaker = 0UL)
        {
            if (!TryEnterRemoteActor(
                    senderID,
                    "dialogue advance",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            string senderName = SteamFriends.GetFriendPersonaName(senderID);
            CoopMod.Logger.LogInfo($"{LogPrefix} {senderName} advanced dialogue");
            // Any participant may advance shared dialogue: a non-owner's click
            // arrives here as a request, and the owner steps its own dialogue
            // once and re-broadcasts, so every peer steps exactly once.
            if (IsLocallyOwnedDialogue && ShouldSyncDialogue())
            {
                ApplyParticipantAdvanceRequest(senderID, senderName);
                return;
            }
            // An observer running its own copy of a mirrored cutscene steps the
            // copy once for each advance of the dialogue owner.
            if (senderID == dialogueInitiator &&
                Patches.CutsceneSyncPatches.IsRunningLocalMirrorCopy())
            {
                AttributeOwnerAdvance(senderID, announcedLineSpeaker);
                StepLocalMirrorCopyOnce();
                return;
            }
            if (senderID == dialogueInitiator)
                AttributeOwnerAdvance(senderID, announcedLineSpeaker);
            ShadowDialogue("advance", shadow =>
            {
                if (PeerSessionKeyActorExtensions.TryFromActor(actor, out PeerSessionKey owner))
                    shadow.RecordAdvance(owner, owner);
            });

            RetainedDialogueRecord record = BindRemoteDialogueActor(actor);
            if (record == null)
                return;

            bool selected = record == selectedRemoteDialogueRecord;
            if (selected && !IsLocallyOwnedDialogue)
            {
                EnsureDialogueSession(senderID);
                SyncRetainedDialogueProjection();
                if (Patches.CutsceneSyncPatches.TryBufferRemoteDialogueAdvance(senderID, actor) ||
                    Patches.NpcInteractionSyncPatches.TryBufferRemoteDialogueAdvance(senderID))
                {
                    return;
                }
            }

            if (EnsureRetainedDialoguePresentation().QueueAdvance(record, actor))
                EnsureRetainedDialoguePresentation().TryApplySelectedAdvance();
            }
        }

        private void HandleRemoteDialogueChoice(
            CSteamID senderID,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            // The participant whose click advanced the last line answers this
            // player's free menu: this player clicks that answer for it, outside
            // the participant's actor scope, like its own click.
            if (IsLocallyOwnedDialogue &&
                Patches.OnlineDialoguePatches.TryApplyLineSpeakerChoice(
                    senderID, SteamFriends.GetFriendPersonaName(senderID),
                    menuOwnerSteamId, menuGeneration, choiceText))
                return;
            if (!TryEnterRemoteActor(
                    senderID,
                    "dialogue choice",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            string senderName = SteamFriends.GetFriendPersonaName(senderID);
            CoopMod.Logger.LogInfo($"{LogPrefix} {senderName} chose option {choiceIndex}: {choiceText}");
            RemoteMenuGrant claimedRemoteGrant =
                TryClaimRemoteMenuChoice(
                    senderID,
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText);

            bool receivedGrantClaimed = claimedRemoteGrant != null;
            bool accepted = receivedGrantClaimed &&
                Patches.OnlineDialoguePatches
                    .TryCloseRemoteAnswerPresentation(
                        senderID,
                        actor,
                        menuOwnerSteamId,
                        menuGeneration,
                        choiceIndex,
                        choiceText);
            if (accepted)
            {
                CommitRemoteMenuChoiceClaim(claimedRemoteGrant);
                RecordShadowRemoteAnswer(
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText);
                AcceptRemoteDialogueChoice(senderID, actor);
                ClearPendingRemoteOptionsForMenu(
                    menuOwnerSteamId,
                    menuGeneration);
                return;
            }

            if (receivedGrantClaimed &&
                Patches.OnlineDialoguePatches.TryApplyRemoteOwnedChoice(
                    senderID,
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText))
            {
                CommitRemoteMenuChoiceClaim(claimedRemoteGrant);
                RecordShadowRemoteAnswer(
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText);
                AcceptRemoteDialogueChoice(senderID, actor);
                ClearPendingRemoteOptionsForMenu(
                    menuOwnerSteamId,
                    menuGeneration);
                return;
            }

            if (claimedRemoteGrant != null &&
                (Patches.CutsceneSyncPatches.TryBufferRemoteDialogueChoice(
                     senderID,
                     actor,
                     menuOwnerSteamId,
                     claimedRemoteGrant.OwnerActor,
                     menuGeneration,
                     choiceIndex,
                     choiceText,
                     claimedRemoteGrant.AnswerIds) ||
                 Patches.NpcInteractionSyncPatches
                     .TryBufferRemoteDialogueChoice(
                         senderID,
                         actor,
                         menuOwnerSteamId,
                         claimedRemoteGrant.OwnerActor,
                         menuGeneration,
                         choiceIndex,
                         choiceText,
                         claimedRemoteGrant.AnswerIds)))
            {
                // The immutable deferred operation is now the accepted action.
                // Retain one exact selected-record capability for its later
                // callback, and consume this menu before callback reentry.
                CommitRemoteMenuChoiceClaim(claimedRemoteGrant, deferred: true);
                RecordShadowRemoteAnswer(
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText);
                AcceptRemoteDialogueChoice(senderID, actor);
                ClearPendingRemoteOptionsForMenu(
                    menuOwnerSteamId,
                    menuGeneration);
                return;
            }

            ReleaseRemoteMenuChoiceClaim(claimedRemoteGrant);

            if (claimedRemoteGrant == null &&
                senderID.m_SteamID == menuOwnerSteamId &&
                TryQueuePendingRemoteChoiceCandidate(
                    senderID,
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText))
            {
                return;
            }

            LogActorBindingRejection(
                "dialogue choice without exact menu/session ownership",
                CharacterHandleFailure.InvalidHandle);
            }
        }

        private void HandleRemoteDialogueOptions(
            CSteamID senderID,
            ulong menuGeneration,
            List<AnswerVisualData> options,
            bool showToLeft)
        {
            PendingRemoteChoiceCandidate pendingChoice = null;
            if (!TryEnterRemoteActor(
                    senderID,
                    "dialogue options",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
                RetainedDialogueRecord record = BindRemoteDialogueActor(actor);
                CharacterActorContext retainedActor =
                    record?.Actor as CharacterActorContext;
                if (record == null || retainedActor == null ||
                    !IsSameActorBinding(retainedActor, actor) ||
                    !TryInstallRemoteMenuGrant(
                        senderID,
                        retainedActor,
                        menuGeneration,
                        options,
                        showToLeft,
                        out RemoteMenuGrant grant))
                {
                    return;
                }
                if (EnsureRetainedDialoguePresentation().TryPublishMenu(
                        record,
                        retainedActor,
                        menuGeneration,
                        grant.AnswerIds,
                        grant) != RetainedDialogueOutcome.Accepted)
                {
                    return;
                }
                SyncRetainedDialogueProjection();
                ShadowDialogue("menu", shadow =>
                {
                    if (PeerSessionKeyActorExtensions.TryFromActor(actor, out PeerSessionKey owner) &&
                        TryShadowLocalKey(out PeerSessionKey localKey))
                    {
                        shadow.RecordMenu(
                            owner,
                            menuGeneration,
                            grant.AnswerIds,
                            new[] { owner, localKey });
                    }
                });

                pendingChoice = TakePendingRemoteChoiceCandidate(
                    senderID,
                    actor,
                    menuGeneration);
            }

            // Do not attempt to enter the chooser while the exact menu owner is
            // still ambient. The replayed handler revalidates and enters the
            // chooser only after the owner scope has been disposed.
            if (pendingChoice != null)
            {
                HandleRemoteDialogueChoice(
                    pendingChoice.SenderID,
                    pendingChoice.MenuOwnerSteamId,
                    pendingChoice.MenuGeneration,
                    pendingChoice.ChoiceIndex,
                    pendingChoice.ChoiceText);
            }
        }

        internal bool ShowPendingRemoteDialogueOptions(
            CSteamID senderID)
        {
            if (senderID == CSteamID.Nil || HasDifferentCurrentActor(
                    pendingRemoteOptionActor))
                return false;

            RetainedDialogueRecord record =
                EnsureRetainedDialoguePresentation()
                    .FindBySteamId(senderID.m_SteamID);
            RemoteMenuGrant grant = record?.MenuPayload as RemoteMenuGrant;
            CharacterActorContext actor =
                record?.Actor as CharacterActorContext;
            if (record == null || record != selectedRemoteDialogueRecord ||
                grant == null || actor == null ||
                grant.OwnerSender != senderID ||
                grant.Generation == 0UL ||
                grant.OwnerActor == null ||
                !IsSameActorBinding(grant.OwnerActor, actor) ||
                !IsExactActorAdmissionCurrent(actor))
            {
                return false;
            }

            SyncRetainedDialogueProjection();
            EnsureRetainedDialoguePresentation().Reconcile();
            return Patches.OnlineDialoguePatches.IsRemoteAnswerPresentationFor(
                senderID,
                actor,
                grant.Generation);
        }

        private static bool MatchesAnswerIds(
            List<AnswerVisualData> options,
            List<string> answerIds)
        {
            if (options == null || answerIds == null ||
                options.Count == 0 || options.Count != answerIds.Count)
            {
                return false;
            }
            for (int i = 0; i < options.Count; i++)
            {
                if (!string.Equals(
                        options[i]?.id,
                        answerIds[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        internal void ClearPendingRemoteOptions(CSteamID senderID)
        {
            if (pendingRemoteOptionSender != senderID &&
                senderID != CSteamID.Nil)
            {
                return;
            }

            pendingRemoteOptionSender = CSteamID.Nil;
            pendingRemoteOptionActor = null;
            pendingRemoteOptionGeneration = 0UL;
            pendingRemoteOptions = null;
            pendingRemoteHoverIndex = -1;
        }

        internal void ClearPendingRemoteOptions(CharacterActorContext exactActor)
        {
            if (exactActor == null || pendingRemoteOptionActor == null ||
                !IsSameActorTokenOrCurrentBinding(
                    pendingRemoteOptionActor,
                    exactActor))
            {
                return;
            }

            ClearPendingRemoteOptions(CSteamID.Nil);
        }

        private void ClearPendingRemoteOptionsForMenu(
            ulong menuOwnerSteamId,
            ulong menuGeneration)
        {
            if (menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                pendingRemoteOptionSender.m_SteamID != menuOwnerSteamId ||
                pendingRemoteOptionGeneration != menuGeneration)
            {
                return;
            }

            ClearPendingRemoteOptions(pendingRemoteOptionActor);
        }

        private void HandleRemoteDialogueHover(
            CSteamID senderID,
            int choiceIndex)
        {
            if (pendingRemoteOptionSender == senderID &&
                pendingRemoteOptions != null)
            {
                if (HasDifferentCurrentActor(pendingRemoteOptionActor))
                    return;

                if (!TryEnterBoundActor(
                        pendingRemoteOptionActor,
                        senderID,
                        "dialogue option hover",
                        out CharacterActorScope scope))
                {
                    ClearPendingRemoteOptions(pendingRemoteOptionActor);
                    return;
                }

                using (scope)
                {
                pendingRemoteHoverIndex = choiceIndex;
                return;
                }
            }

            CharacterActorContext selectedActor =
                selectedRemoteDialogueRecord?.Actor as CharacterActorContext;
            RemoteMenuGrant selectedGrant =
                selectedRemoteDialogueRecord?.MenuPayload as RemoteMenuGrant;
            if (selectedActor == null || selectedGrant == null ||
                selectedGrant.OwnerSender != senderID ||
                selectedActor.SteamId != senderID.m_SteamID ||
                !IsExactActorAdmissionCurrent(selectedActor) ||
                !Patches.OnlineDialoguePatches.IsRemoteAnswerPresentationFor(
                    senderID,
                    selectedActor,
                    selectedGrant.Generation))
            {
                return;
            }

            Patches.OnlineDialoguePatches.ApplyRemoteAnswerHover(
                senderID,
                choiceIndex);
        }

        private void HandleRemoteDialogueEnd(CSteamID senderID)
        {
            if (!TryEnterRemoteActor(
                    senderID,
                    "dialogue end",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }
            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            if (record == null)
            {
                // The sender's scene end can close its dialogue here before
                // this end arrives. The NPC conversation it ran in still ends
                // now, or its input lease keeps the bars and controls until
                // the NPC's completion seconds later. Both calls check the
                // sender themselves and release only that sender's lease.
                bool endedNpcObservation =
                    Patches.NpcInteractionSyncPatches
                        .IsObservedNpcInteractionParticipating(senderID);
                TryDialogueCleanup(
                    "observed NPC dialogue end after its scene closed the dialogue",
                    () => Patches.NpcInteractionSyncPatches
                        .NotifyObservedNpcInteractionEnded(senderID));
                TryDialogueCleanup(
                    "retained NPC observation dialogue end after its scene closed the dialogue",
                    () => Patches.NpcInteractionSyncPatches
                        .NotifyRetainedNpcInteractionEndedForDialogue(senderID));
                if (endedNpcObservation)
                {
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} {SteamFriends.GetFriendPersonaName(senderID)} ended dialogue " +
                        "after their scene had already closed it here; ended the NPC conversation it ran in");
                }
                else
                {
                    LogActorBindingRejection(
                        "dialogue end without an exact retained owner lifetime",
                        CharacterHandleFailure.InvalidHandle);
                }
                scope.Dispose();
                PruneStaleRemoteActorBindings();
                return;
            }

            using (scope)
            {
            string senderName = SteamFriends.GetFriendPersonaName(senderID);
            CoopMod.Logger.LogInfo($"{LogPrefix} {senderName} ended dialogue");
            ShadowDialogue("end", shadow =>
            {
                if (PeerSessionKeyActorExtensions.TryFromActor(actor, out PeerSessionKey owner))
                    shadow.RecordEnd(owner, owner);
            });
            ClearPendingRemoteOptions(actor);
            TryDialogueCleanup(
                "observed NPC dialogue end",
                () => Patches.NpcInteractionSyncPatches
                    .NotifyObservedNpcInteractionEnded(senderID));
            TryDialogueCleanup(
                "retained NPC observation dialogue end",
                () => Patches.NpcInteractionSyncPatches
                    .NotifyRetainedNpcInteractionEndedForDialogue(senderID));

            bool wasSelected = record == selectedRemoteDialogueRecord;
            if (wasSelected &&
                Patches.CutsceneSyncPatches.HasActiveMirroredLocalCutscene())
            {
                record.EndPending = true;
                RemoteMenuGrant exactGrant =
                    record.MenuPayload as RemoteMenuGrant;
                if (exactGrant != null)
                {
                    EnsureRetainedDialoguePresentation().ClearMenu(
                        record,
                        actor,
                        exactGrant.Generation,
                        exactGrant);
                }
                remoteDialogueEndPending = true;
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Deferring remote dialogue end until the " +
                    "mirrored local FlowScript catches up");
                return;
            }

            EnsureRetainedDialoguePresentation().Release(record);
            SyncRetainedDialogueProjection();
            if (!wasSelected)
                return;

            bool endedDeferredCutscene = TryDialogueCleanupResult(
                "deferred cutscene dialogue end",
                () => Patches.CutsceneSyncPatches
                    .TryEndDeferredRemoteCutscene(senderID));
            bool endedDeferredNpcInteraction = TryDialogueCleanupResult(
                "deferred NPC dialogue end",
                () => Patches.NpcInteractionSyncPatches
                    .TryEndDeferredRemoteNpcInteraction(senderID));
            if (Patches.CutsceneSyncPatches.ShouldKeepLocalPlayerLocked(senderID))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Keeping local player locked because the remote FlowScript continues after dialogue");
            }
            else if (Patches.CutsceneSyncPatches.HasLiveRemoteCutsceneSession(senderID))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Remote FlowScript continues outside local participation; no control state to release");
            }
            else if (endedDeferredCutscene || endedDeferredNpcInteraction)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Remote dialogue ended outside local participation; no control state to release");
            }
            else if (EnsureRetainedDialoguePresentation().Selected == null &&
                     Patches.NpcInteractionSyncPatches
                         .IsObservedNpcInteractionParticipating(senderID))
            {
                // Control restoration is local presentation cleanup. Leave the
                // remote actor scope first so GS callbacks cannot inherit the
                // sender as authority for unrelated local cutscenes.
                scope.Dispose();
                Patches.CutsceneSyncPatches
                    .UnlockLocalPlayerAfterCutscene(actor);
            }
            else
            {
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Remote dialogue ended without a matching " +
                    "presentation lock; preserving local control state");
            }
            SyncRetainedDialogueProjection();
            EnsureRetainedDialoguePresentation().TryApplySelectedAdvance();
            }
        }

        private void HandleRemoteSpeechBubble(CSteamID senderID, string speakerId, string bubbleText)
        {
            if (string.IsNullOrEmpty(bubbleText) || !IsOnline) return;

            if (!TryEnterRemoteActor(
                    senderID,
                    "ambient speech",
                    out CharacterActorContext actor,
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            // One source of lines: while this machine runs its own copy of a
            // mirrored cutscene, the copy shows every line and the owner's
            // advances step it. A relayed copy of the same line would replace
            // the copy's bubble and step it a second time.
            if (Patches.CutsceneSyncPatches.IsRunningLocalMirrorCopy())
                return;
            if (!TryParseSpeakerKey(speakerId, out long uniqueId, out string objId, out Vector3 position, out int bubbleType, out bool sayAsPlayer))
                return;

            string fingerprint = BuildSpeechFingerprint(speakerId, bubbleText);
            if (WasRecentlySeen(fingerprint)) return;

            WorldGameObject speaker = ResolveSpeechSpeaker(senderID, uniqueId, objId, position, sayAsPlayer);
            if (speaker == null)
                return;

            try
            {
                SettleAdvancesBeforeRemoteLine(senderID, actor);
                lastAmbientBubbleShown = null;
                InvokeSay(speaker, bubbleText, bubbleType, sayAsPlayer);
                if (lastAmbientBubbleShown != null)
                {
                    if (lastRelayedLines.Count >= 64)
                        lastRelayedLines.Clear();
                    lastRelayedLines[senderID.m_SteamID] = new RelayedLine
                    {
                        Bubble = lastAmbientBubbleShown,
                        SpeakerObjId = speaker.obj_id
                    };
                }
                lastAmbientBubbleShown = null;
                RecordRecentSpeech(speakerId, bubbleText);
                if (TryGetContextualPlayerBubble(
                        speaker, bubbleText, bubbleType,
                        sayAsPlayer || speaker.is_player,
                        out SpeechBubbleGUI copy))
                {
                    relayedContextualCopies[senderID.m_SteamID] =
                        new RelayedContextualCopy { Bubble = copy, Text = bubbleText };
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Failed to apply ambient speech bubble: {ex.Message}");
            }
            }
        }

        // Per sender, the bubble of that player's last relayed line shown here
        // and the object that said it, and the bubble the relayed Say being
        // applied just showed.
        private sealed class RelayedLine
        {
            internal SpeechBubbleGUI Bubble;
            internal string SpeakerObjId;
        }
        private readonly Dictionary<ulong, RelayedLine> lastRelayedLines =
            new Dictionary<ulong, RelayedLine>();
        private SpeechBubbleGUI lastAmbientBubbleShown;

        /// <summary>
        /// The owner announces an NPC conversation after the interaction that
        /// opened it returns, so the NPC's first line (Gerry's hint) is relayed
        /// here before the conversation exists and shows with nothing to bind
        /// to. The owner's advance and end then had no line to close, and the
        /// line stayed open here. Bind that line to the new conversation when
        /// the same NPC said it and it is still showing.
        /// </summary>
        private void BindRelayedOpeningLine(
            CSteamID senderID,
            CharacterActorContext actor,
            RetainedDialogueRecord record,
            string npcId)
        {
            if (record == null || string.IsNullOrEmpty(npcId) ||
                !lastRelayedLines.TryGetValue(
                    senderID.m_SteamID,
                    out RelayedLine line) ||
                line == null ||
                !string.Equals(line.SpeakerObjId, npcId, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                SpeechBubbleGUI bubble = line.Bubble;
                if (bubble == null ||
                    !bubble.gameObject.activeInHierarchy ||
                    IsBubbleDisappearing(bubble) ||
                    ContextualSpeechPresentation.IsActorOwnedBubble(bubble))
                {
                    return;
                }

                if (EnsureRetainedDialoguePresentation().BindBubble(
                        record, actor, bubble))
                {
                    CoopMod.Logger.LogInfo(
                        $"{LogPrefix} Tied {SteamFriends.GetFriendPersonaName(senderID)}'s " +
                        $"opening line from {npcId} to their dialogue so it closes with it");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Could not tie the opening line from {npcId} to the dialogue: {ex.Message}");
            }
        }

        /// <summary>
        /// The sender sends one advance per line, before its next line, on one
        /// ordered channel. So when its next line arrives, an advance still
        /// queued here found no line to close: the line closed early here, or
        /// it was never bound (a scene's first line arrives before the first
        /// advance creates the dialogue record). Close what is still showing
        /// and drop the rest; applied to the new line, the advance closed every
        /// line the moment it showed (Gerry's dig-up showed nothing to a
        /// watching player).
        /// </summary>
        private void SettleAdvancesBeforeRemoteLine(
            CSteamID senderID,
            CharacterActorContext actor)
        {
            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            if (record == null || record.PendingAdvances <= 0)
                return;

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            int guard = RetainedDialoguePresentationAdapter.MaxPendingAdvances;
            while (record.PendingAdvances > 0 && guard-- > 0 &&
                   retained.Selected == record &&
                   retained.TryApplySelectedAdvance())
            {
            }

            int dropped = retained.DiscardPendingAdvances(record);
            if (dropped <= 0)
                return;

            bool closedPrevious = false;
            if (lastRelayedLines.TryGetValue(
                    senderID.m_SteamID,
                    out RelayedLine previousLine))
            {
                lastRelayedLines.Remove(senderID.m_SteamID);
                SpeechBubbleGUI previous = previousLine?.Bubble;
                try
                {
                    if (previous != null &&
                        previous.gameObject.activeInHierarchy &&
                        !IsBubbleDisappearing(previous) &&
                        !ContextualSpeechPresentation.IsActorOwnedBubble(previous))
                    {
                        previous.ForceHide(false);
                        closedPrevious = true;
                    }
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Could not close the previous relayed line: {ex.Message}");
                }
            }

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Dropped {dropped} advance(s) from " +
                $"{SteamFriends.GetFriendPersonaName(senderID)} that had no line " +
                "left to close here" +
                (closedPrevious ? "; closed their previous line" : string.Empty));
        }

        public void ApplyRemoteDialogueAdvanceNow()
        {
            if (!TryCaptureCurrentActor(
                    "immediate dialogue advance",
                    out CharacterActorContext actor))
            {
                return;
            }

            ApplyRemoteDialogueAdvanceNow(actor);
        }

        public void ApplyRemoteDialogueAdvanceNow(
            CharacterActorContext actor)
        {
            if (!TryEnterBoundActor(
                    actor,
                    actor == null ? CSteamID.Nil : new CSteamID(actor.SteamId),
                    "immediate dialogue advance",
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            if (record == null || record != selectedRemoteDialogueRecord)
                return;

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            if (record.PendingAdvances == 0 &&
                !retained.QueueAdvance(record, actor))
            {
                return;
            }
            retained.TryApplySelectedAdvance();
            }
        }

        /// <summary>
        /// Called after ShowMessage creates a fresh bubble. Remote input can arrive
        /// while the previous bubble is disappearing and before this one exists; in
        /// that gap it must remain queued rather than being discarded.
        /// </summary>
        public void NotifySpeechBubbleShown(SpeechBubbleGUI bubble)
        {
            if (bubble == null || ContextualSpeechPresentation.IsActorOwnedBubble(bubble))
                return;

            if (IsApplyingAmbientSpeech)
                lastAmbientBubbleShown = bubble;
            else
                RecordLocalPresentationActivity();
            remotelyAdvancedBubbles.Remove(bubble.GetInstanceID());
            if (TryCaptureCurrentActor(
                    "speech bubble lifetime",
                    out CharacterActorContext actor))
            {
                RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
                if (record != null)
                    EnsureRetainedDialoguePresentation().BindBubble(
                        record,
                        actor,
                        bubble);
            }
            EnsureRetainedDialoguePresentation().TryApplySelectedAdvance();
        }

        internal void RecordLocalPresentationActivity()
        {
            if (IsLocallyOwnedDialogue)
            {
                if (localPresentationActor == null)
                    TryCaptureLocalDialogueActor(out localPresentationActor);
                lastLocalPresentationActivityAt = Time.realtimeSinceStartup;
            }
        }

        internal bool HasRecentLocalPresentationActivity()
        {
            float age = Time.realtimeSinceStartup - lastLocalPresentationActivityAt;
            return IsLocallyOwnedDialogue && age >= 0f && age < 45f &&
                IsExactActorAdmissionCurrent(localPresentationActor);
        }

        public void NotifySpeechBubbleDestroyed(SpeechBubbleGUI bubble)
        {
            NotifySpeechBubbleDestroyed(
                bubble,
                selectedRemoteDialogueRecord);
        }

        internal void NotifySpeechBubbleDestroyed(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord exactRecord)
        {
            if (bubble != null)
            {
                remotelyAdvancedBubbles.Remove(bubble.GetInstanceID());
                if (exactRecord != null)
                    EnsureRetainedDialoguePresentation().ForgetBubble(
                        exactRecord,
                        bubble);
            }
        }

        internal void NotifyMirroredLocalCutsceneFinished(
            CharacterActorContext actor,
            RetainedDialogueRecord exactOriginRecord)
        {
            if (actor == null || exactOriginRecord == null ||
                !IsExactActorAdmissionCurrent(actor) ||
                !(exactOriginRecord.Actor is CharacterActorContext ownerActor) ||
                !IsSameActorBinding(ownerActor, actor))
            {
                LogActorBindingRejection(
                    "mirrored dialogue completion for a different exact origin record",
                    CharacterHandleFailure.ActorContextMismatch);
                return;
            }

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            if (!retained.IsCurrent(exactOriginRecord))
                return;

            bool wasSelected = ReferenceEquals(
                selectedRemoteDialogueRecord,
                exactOriginRecord);
            if (wasSelected)
                ClearPendingRemoteOptions(actor);
            bool deferredRemoteEnd = exactOriginRecord.EndPending;
            if (!EnsureRetainedDialogueCoordinator().Release(
                    exactOriginRecord))
            {
                return;
            }

            CoopMod.Logger.LogInfo(
                deferredRemoteEnd
                    ? $"{LogPrefix} Applied deferred remote dialogue end after the mirrored local FlowScript completed"
                    : $"{LogPrefix} Closed mirrored cutscene dialogue session when the local FlowScript completed");
        }

        public void ApplyRemoteDialogueChoiceNow(
            int choiceIndex,
            string choiceText,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            CharacterActorContext actor)
        {
            if (!TryEnterBoundActor(
                    actor,
                    actor == null ? CSteamID.Nil : new CSteamID(actor.SteamId),
                    "immediate dialogue choice",
                    out CharacterActorScope scope))
            {
                return;
            }

            using (scope)
            {
            CSteamID senderID = new CSteamID(actor.SteamId);
            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            RetainedDialogueDeferredChoiceAttempt deferredAttempt = null;
            bool claimedDeferredChoice = record != null &&
                record == selectedRemoteDialogueRecord &&
                record.Owner.SteamId == senderID.m_SteamID &&
                menuOwnerSteamId == senderID.m_SteamID &&
                retained.TryBeginDeferredChoice(
                    record,
                    actor,
                    menuGeneration,
                    choiceIndex,
                    choiceText,
                    out deferredAttempt);
            if (claimedDeferredChoice &&
                Patches.OnlineDialoguePatches.TryApplyRemoteOwnedChoice(
                    senderID,
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText))
            {
                retained.CompleteDeferredChoiceAttempt(deferredAttempt);
                RecordShadowRemoteAnswer(
                    actor,
                    menuOwnerSteamId,
                    menuGeneration,
                    choiceIndex,
                    choiceText);
                AcceptRemoteDialogueChoice(senderID, actor);
                CoopMod.Logger.LogInfo(
                    $"{LogPrefix} Triggered actor-owned multi-answer choice {choiceIndex}");
                return;
            }

            if (claimedDeferredChoice)
                retained.ReleaseDeferredChoiceAttempt(deferredAttempt);

            LogActorBindingRejection(
                "immediate dialogue choice without exact menu/session ownership",
                CharacterHandleFailure.InvalidHandle);
            }
        }

        private void AcceptRemoteDialogueChoice(
            CSteamID senderID,
            CharacterActorContext actor)
        {
            // A chooser is not a new conversation owner. The only admissible
            // chooser is the exact menu owner, and dialogue authority remains
            // the record's immutable initiator.
            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            if (record == null || record.Owner.SteamId != senderID.m_SteamID)
                return;
            SyncRetainedDialogueProjection();
        }

        internal bool TryGetRemoteDialogueMenuGrant(
            CSteamID ownerSender,
            CharacterActorContext ownerActor,
            out ulong menuGeneration,
            out List<string> answerIds)
        {
            menuGeneration = 0UL;
            answerIds = null;
            RetainedDialogueRecord record = GetCurrentRemoteRecord(ownerActor);
            RemoteMenuGrant grant = record?.MenuPayload as RemoteMenuGrant;
            if (grant == null || grant.ChoiceConsumed ||
                grant.Generation == 0UL ||
                grant.OwnerSender != ownerSender ||
                !IsSameActorBinding(grant.OwnerActor, ownerActor) ||
                !IsExactActorAdmissionCurrent(grant.OwnerActor) ||
                record.MenuGeneration != grant.Generation)
            {
                return false;
            }

            menuGeneration = grant.Generation;
            answerIds = new List<string>(grant.AnswerIds);
            return true;
        }

        private bool TryAllocateLocalMenuGeneration(
            out ulong menuGeneration)
        {
            menuGeneration = 0UL;
            if (localMenuGenerationCounter >=
                SteamP2PManager.MaximumDialogueMenuGeneration)
            {
                if (!localMenuGenerationExhaustionLogged)
                {
                    localMenuGenerationExhaustionLogged = true;
                    CoopMod.Logger.LogError(
                        $"{LogPrefix} Dialogue menu generation space is " +
                        "exhausted; new network menu grants fail closed");
                }
                return false;
            }

            localMenuGenerationCounter++;
            menuGeneration = localMenuGenerationCounter;
            return menuGeneration != 0UL;
        }

        private bool TryInstallRemoteMenuGrant(
            CSteamID ownerSender,
            CharacterActorContext ownerActor,
            ulong menuGeneration,
            List<AnswerVisualData> options,
            bool showToLeft,
            out RemoteMenuGrant installedGrant)
        {
            installedGrant = null;
            if (ownerSender == CSteamID.Nil || ownerActor == null ||
                ownerActor.SteamId != ownerSender.m_SteamID ||
                menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration ||
                options == null || options.Count == 0 ||
                options.Count > 64)
            {
                LogActorBindingRejection(
                    "dialogue options with an invalid menu generation",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            PruneStaleRemoteMenuHighWater();

            if (highestRemoteMenuGenerationByOwner.TryGetValue(
                    ownerSender.m_SteamID,
                    out RemoteMenuHighWater highWater) &&
                IsSameActorBinding(highWater.OwnerActor, ownerActor) &&
                menuGeneration <= highWater.Generation)
            {
                LogActorBindingRejection(
                    "stale or replayed dialogue options generation",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }
            if (!highestRemoteMenuGenerationByOwner.ContainsKey(
                    ownerSender.m_SteamID) &&
                highestRemoteMenuGenerationByOwner.Count >=
                    MaxRemoteMenuActors)
            {
                LogActorBindingRejection(
                    "dialogue menu owner capacity reached",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            var grant = new RemoteMenuGrant
            {
                OwnerSender = ownerSender,
                OwnerActor = ownerActor,
                Generation = menuGeneration,
                Options = options,
                ShowToLeft = showToLeft
            };
            for (int i = 0; i < options.Count; i++)
            {
                string answerId = options[i]?.id;
                if (string.IsNullOrEmpty(answerId))
                {
                    LogActorBindingRejection(
                        "dialogue options with an empty answer id",
                        CharacterHandleFailure.InvalidHandle);
                    return false;
                }
                grant.AnswerIds.Add(answerId);
            }

            highestRemoteMenuGenerationByOwner[ownerSender.m_SteamID] =
                new RemoteMenuHighWater
                {
                    OwnerActor = ownerActor,
                    Generation = menuGeneration
                };
            installedGrant = grant;
            return true;
        }

        internal bool TryClaimLocalChoiceForRemoteMenu(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText,
            CharacterActorContext localActor)
        {
            CharacterHandleFailure failure =
                CharacterHandleFailure.InvalidHandle;
            if (localActor == null ||
                !localActor.TryResume(
                    out SteamIdCharacterHandle localHandle,
                    out failure) ||
                !CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle currentHandle,
                    out failure) ||
                !object.ReferenceEquals(localHandle, currentHandle) ||
                localHandle.SteamId != SteamUser.GetSteamID().m_SteamID)
            {
                LogActorBindingRejection(
                    "local choice for a remote-owned menu",
                    failure);
                return false;
            }

            return TryClaimRemoteMenuChoice(
                new CSteamID(localHandle.SteamId),
                localActor,
                menuOwnerSteamId,
                menuGeneration,
                choiceIndex,
                choiceText) != null;
        }

        internal bool TryCaptureLocalDialogueActor(
            out CharacterActorContext localActor)
        {
            localActor = null;
            return SteamIdCharacterResolver.TryResolveLocal(
                       out SteamIdCharacterHandle localHandle,
                       out CharacterHandleFailure _) &&
                   SteamIdCharacterResolver.TryCaptureActorContext(
                       localHandle,
                       out localActor,
                       out CharacterHandleFailure _);
        }

        private RemoteMenuGrant TryClaimRemoteMenuChoice(
            CSteamID senderID,
            CharacterActorContext actor,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            if (senderID == CSteamID.Nil || menuOwnerSteamId == 0UL ||
                senderID.m_SteamID != menuOwnerSteamId || actor == null ||
                actor.SteamId != menuOwnerSteamId)
            {
                return null;
            }

            RetainedDialogueRecord record = GetCurrentRemoteRecord(actor);
            RemoteMenuGrant grant = record?.MenuPayload as RemoteMenuGrant;
            if (grant == null || grant.ChoiceConsumed ||
                menuGeneration == 0UL ||
                menuOwnerSteamId == 0UL ||
                grant.OwnerSender.m_SteamID != menuOwnerSteamId ||
                !IsExactActorAdmissionCurrent(grant.OwnerActor) ||
                grant.Generation != menuGeneration ||
                !IsSameActorBinding(grant.OwnerActor, actor) ||
                grant.Options == null ||
                grant.Options.Count != grant.AnswerIds.Count ||
                choiceIndex < 0 || choiceIndex >= grant.AnswerIds.Count ||
                choiceIndex >= grant.Options.Count ||
                !string.Equals(
                    grant.AnswerIds[choiceIndex],
                    choiceText,
                    StringComparison.Ordinal))
            {
                return null;
            }

            for (int i = 0; i < grant.AnswerIds.Count; i++)
            {
                if (i >= grant.Options.Count ||
                    !string.Equals(
                        grant.Options[i]?.id,
                        grant.AnswerIds[i],
                        StringComparison.Ordinal))
                {
                    return null;
                }
            }

            // Claim before invoking any GUI, script, or buffering callback. Those
            // callbacks can re-enter the network handler, and a duplicate must
            // never observe an unconsumed grant while the first application is
            // in flight. Only the fully non-mutating rejection path releases it.
            if (EnsureRetainedDialoguePresentation().TryReserveChoice(
                    record,
                    actor,
                    menuGeneration,
                    choiceIndex,
                    choiceText,
                    out RetainedDialogueChoiceReservation reservation) !=
                RetainedDialogueOutcome.Accepted)
            {
                return null;
            }
            grant.ChoiceReservation = reservation;
            grant.ChoiceConsumed = true;
            return grant;
        }

        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (!ReferenceEquals(Instance, this)) return;
            ForgetPeer(new CSteamID(peerSteamId));
        }

        /// <summary>
        /// Retires dialogue state only after its exact actor admission is stale.
        /// The transport's sequence-forget hook runs before actor revocation, so
        /// a still-current owner's menu high-water remains fenced there. The
        /// lifecycle prune below removes stale entries independently of retained
        /// dialogue records, including menus whose dialogue already ended.
        /// </summary>
        internal void ForgetPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;
            RetainedDialogueRecord record =
                EnsureRetainedDialoguePresentation().FindBySteamId(peer.m_SteamID);
            if (record != null && record.Owner.SteamId == peer.m_SteamID &&
                !IsExactActorAdmissionCurrent(
                    record.Actor as CharacterActorContext))
            {
                EnsureRetainedDialoguePresentation().Release(record);
                SyncRetainedDialogueProjection();
            }

            PruneStaleRemoteMenuHighWater();
        }

        private void ReleaseRemoteMenuChoiceClaim(RemoteMenuGrant claimedGrant)
        {
            if (claimedGrant == null || !claimedGrant.ChoiceConsumed)
            {
                return;
            }

            EnsureRetainedDialoguePresentation().ReleaseChoice(
                claimedGrant.ChoiceReservation);
            claimedGrant.ChoiceReservation = null;
            claimedGrant.ChoiceConsumed = false;
        }

        private void CommitRemoteMenuChoiceClaim(
            RemoteMenuGrant claimedGrant,
            bool deferred = false)
        {
            if (claimedGrant == null || !claimedGrant.ChoiceConsumed)
                return;

            if (deferred)
            {
                EnsureRetainedDialoguePresentation().CommitDeferredChoice(
                    claimedGrant.ChoiceReservation);
            }
            else
            {
                EnsureRetainedDialoguePresentation().CommitChoice(
                    claimedGrant.ChoiceReservation);
            }
            claimedGrant.ChoiceReservation = null;
        }

        private bool TryQueuePendingRemoteChoiceCandidate(
            CSteamID senderID,
            CharacterActorContext choiceActor,
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string choiceText)
        {
            PrunePendingRemoteChoiceCandidates();
            if (senderID == CSteamID.Nil || choiceActor == null ||
                choiceActor.SteamId != senderID.m_SteamID ||
                senderID.m_SteamID != menuOwnerSteamId ||
                !IsExactActorAdmissionCurrent(choiceActor) ||
                menuOwnerSteamId == 0UL || menuGeneration == 0UL ||
                menuGeneration >
                    SteamP2PManager.MaximumDialogueMenuGeneration ||
                choiceIndex < 0 || string.IsNullOrEmpty(choiceText) ||
                !TryCaptureMenuOwnerActor(
                    menuOwnerSteamId,
                    out CharacterActorContext menuOwnerActor))
            {
                return false;
            }

            if (highestRemoteMenuGenerationByOwner.TryGetValue(
                    menuOwnerSteamId,
                    out RemoteMenuHighWater highWater) &&
                IsSameActorBinding(
                    highWater.OwnerActor,
                    menuOwnerActor) &&
                menuGeneration <= highWater.Generation)
            {
                return false;
            }

            if (!IsSameActorBinding(choiceActor, menuOwnerActor))
                return false;

            for (int i = 0;
                 i < pendingRemoteChoiceCandidates.Count;
                 i++)
            {
                PendingRemoteChoiceCandidate existing =
                    pendingRemoteChoiceCandidates[i];
                if (existing.MenuOwnerSteamId != menuOwnerSteamId ||
                    existing.MenuGeneration != menuGeneration)
                {
                    continue;
                }

                bool exactDuplicate = !existing.Conflicted &&
                    existing.SenderID == senderID &&
                    IsSameActorBinding(
                        existing.ChoiceActor,
                        choiceActor) &&
                    IsSameActorBinding(
                        existing.MenuOwnerActor,
                        menuOwnerActor) &&
                    existing.ChoiceIndex == choiceIndex &&
                    string.Equals(
                        existing.ChoiceText,
                        choiceText,
                        StringComparison.Ordinal);
                if (!exactDuplicate)
                {
                    existing.Conflicted = true;
                    LogActorBindingRejection(
                        "conflicting early dialogue choice for one menu " +
                        "lifetime",
                        CharacterHandleFailure.InvalidHandle);
                }
                return true;
            }

            if (pendingRemoteChoiceCandidates.Count >=
                MaxPendingRemoteChoiceCandidates)
            {
                LogActorBindingRejection(
                    "early dialogue choice candidate capacity reached",
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            pendingRemoteChoiceCandidates.Add(
                new PendingRemoteChoiceCandidate
                {
                    SenderID = senderID,
                    ChoiceActor = choiceActor,
                    MenuOwnerSteamId = menuOwnerSteamId,
                    MenuOwnerActor = menuOwnerActor,
                    MenuGeneration = menuGeneration,
                    ChoiceIndex = choiceIndex,
                    ChoiceText = choiceText,
                    ReceivedAt = Time.realtimeSinceStartup
                });
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Retained an early dialogue choice for menu " +
                $"{menuOwnerSteamId}/{menuGeneration} until its exact " +
                "options snapshot arrives");
            return true;
        }

        private PendingRemoteChoiceCandidate TakePendingRemoteChoiceCandidate(
            CSteamID menuOwner,
            CharacterActorContext menuOwnerActor,
            ulong menuGeneration)
        {
            PrunePendingRemoteChoiceCandidates();
            for (int i = 0;
                 i < pendingRemoteChoiceCandidates.Count;
                 i++)
            {
                PendingRemoteChoiceCandidate candidate =
                    pendingRemoteChoiceCandidates[i];
                if (candidate.MenuOwnerSteamId !=
                        menuOwner.m_SteamID ||
                    candidate.MenuGeneration != menuGeneration)
                {
                    continue;
                }

                pendingRemoteChoiceCandidates.RemoveAt(i);
                if (candidate.Conflicted ||
                    !IsSameActorBinding(
                        candidate.MenuOwnerActor,
                        menuOwnerActor) ||
                    !IsExactActorAdmissionCurrent(
                        candidate.MenuOwnerActor) ||
                    !IsExactActorAdmissionCurrent(
                        candidate.ChoiceActor))
                {
                    LogActorBindingRejection(
                        "early dialogue choice whose owner or chooser " +
                        "admission changed",
                        CharacterHandleFailure.AdmissionChanged);
                    return null;
                }

                return candidate;
            }

            return null;
        }

        private void PrunePendingRemoteChoiceCandidates()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = pendingRemoteChoiceCandidates.Count - 1;
                 i >= 0;
                 i--)
            {
                PendingRemoteChoiceCandidate candidate =
                    pendingRemoteChoiceCandidates[i];
                if (candidate == null ||
                    now - candidate.ReceivedAt >
                        PendingRemoteChoiceCandidateTimeout ||
                    !IsExactActorAdmissionCurrent(
                        candidate.MenuOwnerActor) ||
                    !IsExactActorAdmissionCurrent(
                        candidate.ChoiceActor))
                {
                    pendingRemoteChoiceCandidates.RemoveAt(i);
                    LogActorBindingRejection(
                        "expired or stale early dialogue choice candidate",
                        CharacterHandleFailure.AdmissionChanged);
                }
            }
        }

        private bool TryCaptureMenuOwnerActor(
            ulong menuOwnerSteamId,
            out CharacterActorContext actor)
        {
            actor = null;
            if (menuOwnerSteamId == 0UL ||
                menuOwnerSteamId == SteamUser.GetSteamID().m_SteamID)
            {
                return false;
            }

            CSteamID owner = new CSteamID(menuOwnerSteamId);
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled &&
                   online.IsRemotePlayer(owner) &&
                   SteamIdCharacterResolver.TryResolve(
                       owner,
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   SteamIdCharacterResolver.TryCaptureActorContext(
                       handle,
                       out actor,
                       out CharacterHandleFailure _);
        }

        public void ResetState()
        {
            retainedDialogueCoordinator?.Reset();
            selectedRemoteDialogueRecord = null;
            Patches.OnlineDialoguePatches.ResetRemoteDialogueState();
            lastLocalPresentationActivityAt = float.NegativeInfinity;
            localPresentationActor = null;
            IsInSyncedDialogue = false;
            dialogueInitiator = CSteamID.Nil;
            LastDialogueAdvancer = CSteamID.Nil;
            LocalPlayerLastAdvanced = false;
            ClearPlayerLineSpeaker();
            ownedCutsceneDialogueSession = false;
            relayedContextualLine = null;
            relayedContextualLineKey = null;
            relayedContextualLineText = null;
            relayedContextualCopies.Clear();
            remotelyAdvancedBubbles.Clear();
            recentSpeech.Clear();
            activeRemoteDialogueActor = null;
            activeRemoteMenuGrant = null;
            pendingRemoteChoiceCandidates.Clear();
            ClearPendingRemoteOptions(CSteamID.Nil);
            highestRemoteMenuGenerationByOwner.Clear();
            nextActorBindingValidationAt = 0f;
            actorBindingDiagnosticCount = 0;
            cleanupDiagnosticCount = 0;
            dialogueShadow?.ForgetDivergenceLog();
            dialogueShadowCheckPending = false;
            // A restarted menu counter must not meet a receipt of the old count.
            paidChoiceLedger?.ReleaseAll(PeerRecordReleaseReason.LobbyExit);
            CoopMod.Logger.LogInfo($"{LogPrefix} State reset");
        }

        private bool TryEnterRemoteActor(
            CSteamID senderID,
            string boundary,
            out CharacterActorContext actor,
            out CharacterActorScope scope)
        {
            actor = null;
            scope = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (senderID == CSteamID.Nil ||
                online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                LogActorBindingRejection(
                    boundary,
                    CharacterHandleFailure.NotAdmitted);
                return false;
            }

            if (!SteamIdCharacterResolver.TryResolve(
                    senderID,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out actor,
                    out failure))
            {
                LogActorBindingRejection(boundary, failure);
                actor = null;
                return false;
            }

            return TryEnterBoundActor(
                actor,
                senderID,
                boundary,
                out scope);
        }

        private bool TryEnterBoundActor(
            CharacterActorContext actor,
            CSteamID expectedSender,
            string boundary,
            out CharacterActorScope scope)
        {
            scope = null;
            if (actor == null ||
                expectedSender == CSteamID.Nil ||
                actor.SteamId != expectedSender.m_SteamID)
            {
                LogActorBindingRejection(
                    boundary,
                    CharacterHandleFailure.InvalidHandle);
                return false;
            }

            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(expectedSender))
            {
                LogActorBindingRejection(
                    boundary,
                    CharacterHandleFailure.NotAdmitted);
                return false;
            }

            if (!actor.TryEnter(
                    out scope,
                    out CharacterHandleFailure failure))
            {
                LogActorBindingRejection(boundary, failure);
                return false;
            }

            return true;
        }

        private bool TryCaptureCurrentActor(
            string boundary,
            out CharacterActorContext actor)
        {
            actor = null;
            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out actor,
                    out failure))
            {
                LogActorBindingRejection(boundary, failure);
                return false;
            }

            return true;
        }

        private static bool TryCaptureCurrentActorIfPresent(
            out CharacterActorContext actor)
        {
            actor = null;
            return CharacterActorScope.TryGetCurrent(
                       out SteamIdCharacterHandle handle,
                       out CharacterHandleFailure _) &&
                   SteamIdCharacterResolver.TryCaptureActorContext(
                       handle,
                       out actor,
                       out CharacterHandleFailure _);
        }

        private RetainedDialoguePresentationAdapter EnsureRetainedDialoguePresentation()
        {
            if (retainedDialoguePresentation != null)
                return retainedDialoguePresentation;

            retainedDialogueCoordinator = new RetainedDialogueSessionCoordinator(
                actor =>
                {
                    CharacterActorContext context = actor as CharacterActorContext;
                    return PeerSessionKeyActorExtensions.TryFromActor(
                        context,
                        out PeerSessionKey owner)
                        ? owner
                        : default(PeerSessionKey);
                },
                actor => actor is CharacterActorContext context &&
                         IsExactActorAdmissionCurrent(context),
                (left, right) => left is CharacterActorContext leftContext &&
                                 right is CharacterActorContext rightContext &&
                                 IsSameActorTokenOrCurrentBinding(
                                     leftContext,
                                     rightContext),
                () =>
                {
                    SteamP2PManager transport = SteamP2PManager.Instance;
                    object worldNamespace = null;
                    ulong worldGeneration = 0UL;
                    bool active = transport != null &&
                        transport.TryGetActiveWorldGenerationNamespace(
                            out worldNamespace,
                            out worldGeneration);
                    return new RetainedDialogueWorldSnapshot(
                        active ? worldNamespace : null,
                        active ? worldGeneration : 0UL,
                        active);
                },
                (worldNamespace, worldGeneration, hasWorld) =>
                {
                    if (!hasWorld || worldNamespace == null || worldGeneration == 0UL)
                        return false;
                    SteamP2PManager transport = SteamP2PManager.Instance;
                    object currentNamespace = null;
                    ulong currentGeneration = 0UL;
                    bool active = transport != null &&
                        transport.TryGetActiveWorldGenerationNamespace(
                            out currentNamespace,
                            out currentGeneration);
                    return active &&
                           ReferenceEquals(currentNamespace, worldNamespace) &&
                           currentGeneration == worldGeneration;
                },
                steamId => SteamLobbyManager.Instance != null &&
                    SteamLobbyManager.Instance.GetLobbyOwner().m_SteamID == steamId,
                new RetainedDialogueSink(this),
                ApplyRetainedDialogueProjection,
                record =>
                {
                    CharacterActorContext actor =
                        record?.Actor as CharacterActorContext;
                    DetachActorBoundDialogueAncillaryState(actor);
                    Patches.OnlineDialoguePatches
                        .RetireRemoteChoiceMenuExactOwner(
                            record?.Owner.SteamId ?? 0UL,
                            actor);
                });
            retainedDialoguePresentation = retainedDialogueCoordinator.Presentation;
            return retainedDialoguePresentation;
        }

        private RetainedDialogueSessionCoordinator EnsureRetainedDialogueCoordinator()
        {
            EnsureRetainedDialoguePresentation();
            return retainedDialogueCoordinator;
        }

        private RetainedDialogueRecord BindRemoteDialogueActor(
            CharacterActorContext actor,
            string target = "implicit-dialogue",
            bool replaceCurrent = false)
        {
            if (actor == null || !IsExactActorAdmissionCurrent(actor))
                return null;

            string normalizedTarget = string.IsNullOrEmpty(target)
                ? "implicit-dialogue"
                : target;
            RetainedDialogueSessionCoordinator coordinator =
                EnsureRetainedDialogueCoordinator();
            RetainedDialoguePresentationAdapter retained = coordinator.Presentation;
            RetainedDialogueRecord current = coordinator.Find(actor);
            if (current != null &&
                (!replaceCurrent || string.Equals(
                    current.Target,
                    normalizedTarget,
                    StringComparison.Ordinal)))
                return current;

            // The adapter performs atomic retirement and admission revalidation.
            // Do not pre-drop here: a native cleanup callback may re-enter and
            // install a successor, which this outer receive must not overwrite.
            RetainedDialogueRecord bound = coordinator.Bind(
                actor,
                normalizedTarget,
                replaceCurrent);
            if (bound == null)
                LogActorBindingRejection(
                    "retained dialogue admission or world validation",
                    CharacterHandleFailure.InvalidHandle);
            return bound;
        }

        private void SyncRetainedDialogueProjection()
        {
            EnsureRetainedDialogueCoordinator().ReconcileAndProject();
        }

        private void ApplyRetainedDialogueProjection(
            RetainedDialogueRecord next)
        {
            if (IsLocallyOwnedDialogue)
                return;

            selectedRemoteDialogueRecord = next;
            if (next == null)
            {
                activeRemoteDialogueActor = null;
                activeRemoteMenuGrant = null;
                if (dialogueInitiator != CSteamID.Nil &&
                    dialogueInitiator != SteamUser.GetSteamID())
                {
                    IsInSyncedDialogue = false;
                    dialogueInitiator = CSteamID.Nil;
                    LastDialogueAdvancer = CSteamID.Nil;
                    LocalPlayerLastAdvanced = false;
                    remoteDialogueEndPending = false;
                    ClearPlayerLineSpeaker();
                }
                return;
            }

            CharacterActorContext actor = next.Actor as CharacterActorContext;
            if (actor == null)
                return;
            activeRemoteDialogueActor = actor;
            activeRemoteMenuGrant = next.MenuPayload as RemoteMenuGrant;
            dialogueInitiator = new CSteamID(next.Owner.SteamId);
            LastDialogueAdvancer = dialogueInitiator;
            LocalPlayerLastAdvanced = false;
            IsInSyncedDialogue = true;
            remoteDialogueEndPending = next.EndPending;
        }

        private RetainedDialogueRecord GetCurrentRemoteRecord(
            CharacterActorContext actor)
        {
            return actor == null
                ? null
                : EnsureRetainedDialoguePresentation().Find(actor);
        }

        private void PruneStaleRemoteActorBindings()
        {
            PruneStaleRemoteMenuHighWater();

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            IReadOnlyList<RetainedDialogueRecord> snapshot = retained.Snapshot();
            for (int i = 0; i < snapshot.Count; i++)
            {
                RetainedDialogueRecord record = snapshot[i];
                CharacterActorContext actor = record?.Actor as CharacterActorContext;
                if (actor == null)
                    continue;
                if (retained.IsCurrent(record) && IsActorBindingLive(
                        actor,
                        out CharacterHandleFailure _))
                {
                    continue;
                }

                if (!IsActorBindingLive(
                        actor,
                        out CharacterHandleFailure failure))
                {
                    LogActorBindingRejection(
                        "retained dialogue lifecycle",
                        failure);
                }
                DropActorBoundDialogueState(
                    actor,
                    "actor admission or world lifetime expired");
            }

            if (pendingRemoteOptionActor != null &&
                !IsActorBindingLive(
                    pendingRemoteOptionActor,
                    out CharacterHandleFailure optionFailure))
            {
                LogActorBindingRejection(
                    "pending dialogue options lifecycle",
                    optionFailure);
                ClearPendingRemoteOptions(pendingRemoteOptionActor);
            }

            retained.Reconcile();
            SyncRetainedDialogueProjection();
            retained.TryApplySelectedAdvance();
        }

        private void PruneStaleRemoteMenuHighWater()
        {
            if (highestRemoteMenuGenerationByOwner.Count == 0)
                return;

            var snapshot = new List<KeyValuePair<ulong, RemoteMenuHighWater>>(
                highestRemoteMenuGenerationByOwner);
            for (int i = 0; i < snapshot.Count; i++)
            {
                KeyValuePair<ulong, RemoteMenuHighWater> captured = snapshot[i];
                if (captured.Value == null ||
                    IsExactActorAdmissionCurrent(captured.Value.OwnerActor))
                {
                    continue;
                }

                // Currentness validation may re-enter dialogue handling and
                // install a successor for this Steam ID. Remove only the exact
                // high-water value that was checked above.
                if (highestRemoteMenuGenerationByOwner.TryGetValue(
                        captured.Key,
                        out RemoteMenuHighWater current) &&
                    ReferenceEquals(current, captured.Value))
                {
                    highestRemoteMenuGenerationByOwner.Remove(captured.Key);
                }
            }
        }

        private bool IsActorBindingLive(
            CharacterActorContext actor,
            out CharacterHandleFailure failure)
        {
            if (actor == null)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            CSteamID senderID = new CSteamID(actor.SteamId);
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null ||
                !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(senderID))
            {
                failure = CharacterHandleFailure.NotAdmitted;
                return false;
            }

            // Liveness is passive admission validation, not actor-scoped
            // execution. A current B scope must not make a retained A binding
            // look stale and trigger retirement while Update merely prunes.
            if (!actor.TryResume(
                    out SteamIdCharacterHandle resumed,
                    out failure))
            {
                return false;
            }

            if (!IsExactActorAdmissionCurrent(actor))
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            if (resumed == null || resumed.SteamId != actor.SteamId)
            {
                failure = CharacterHandleFailure.InvalidHandle;
                return false;
            }

            failure = CharacterHandleFailure.None;
            return true;
        }

        private bool IsExactActorAdmissionCurrent(
            CharacterActorContext actor)
        {
            if (actor == null || actor.SteamId == 0UL)
                return false;

            ulong localSteamId = SteamUser.GetSteamID().m_SteamID;
            SteamIdCharacterHandle handle;
            if (actor.SteamId == localSteamId)
            {
                if (!SteamIdCharacterResolver.TryResolveLocal(
                        out handle,
                        out CharacterHandleFailure _))
                {
                    return false;
                }
            }
            else
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                CSteamID senderID = new CSteamID(actor.SteamId);
                if (online == null || !online.IsOnlineCoopEnabled ||
                    !online.IsRemotePlayer(senderID) ||
                    !SteamIdCharacterResolver.TryResolve(
                        senderID,
                        out handle,
                        out CharacterHandleFailure _))
                {
                    return false;
                }
            }

            return SteamIdCharacterResolver.TryCaptureActorContext(
                       handle,
                       out CharacterActorContext currentActor,
                       out CharacterHandleFailure _) &&
                   IsSameActorBinding(currentActor, actor);
        }

        private void DropActorBoundDialogueState(
            CharacterActorContext actor,
            string reason)
        {
            if (actor == null)
                return;

            RetainedDialoguePresentationAdapter retained =
                EnsureRetainedDialoguePresentation();
            RetainedDialogueRecord exactRecord =
                retained.FindExactActor(actor);

            if (exactRecord != null)
            {
                retained.Release(exactRecord);
            }
            else
            {
                // No retained record will invoke its retirement hook. Clear
                // only state tied to this exact token before projection work.
                DetachActorBoundDialogueAncillaryState(
                    actor,
                    allowSameCurrentAdmission: false);
            }

            // Release/reconcile updates the compatibility projection. This
            // second pass is intentionally read-only with respect to the retired
            // token and picks up any valid successor installed by a callback.
            SyncRetainedDialogueProjection();

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Cleared actor-bound remote dialogue state ({reason})");
        }

        private void DetachActorBoundDialogueAncillaryState(
            CharacterActorContext actor,
            bool allowSameCurrentAdmission = true)
        {
            if (actor == null)
                return;

            if (pendingRemoteOptionActor != null &&
                MatchesRetiringActorToken(
                    pendingRemoteOptionActor,
                    actor,
                    allowSameCurrentAdmission))
            {
                ClearPendingRemoteOptions(CSteamID.Nil);
            }

            for (int i = pendingRemoteChoiceCandidates.Count - 1;
                 i >= 0;
                 i--)
            {
                PendingRemoteChoiceCandidate candidate =
                    pendingRemoteChoiceCandidates[i];
                if (candidate != null &&
                    (MatchesRetiringActorToken(
                         candidate.ChoiceActor,
                         actor,
                         allowSameCurrentAdmission) ||
                     MatchesRetiringActorToken(
                         candidate.MenuOwnerActor,
                         actor,
                         allowSameCurrentAdmission)))
                {
                    pendingRemoteChoiceCandidates.RemoveAt(i);
                }
            }

            if (activeRemoteDialogueActor != null &&
                MatchesRetiringActorToken(
                    activeRemoteDialogueActor,
                    actor,
                    allowSameCurrentAdmission))
            {
                activeRemoteDialogueActor = null;
            }
        }

        private static bool MatchesRetiringActorToken(
            CharacterActorContext candidate,
            CharacterActorContext retiringActor,
            bool allowSameCurrentAdmission)
        {
            return candidate != null && retiringActor != null &&
                   (ReferenceEquals(candidate, retiringActor) ||
                    (allowSameCurrentAdmission &&
                     candidate.IsSameCurrentAdmissionAs(retiringActor)));
        }

        private void LogActorBindingRejection(
            string boundary,
            CharacterHandleFailure failure)
        {
            if (actorBindingDiagnosticCount >= MaxActorBindingDiagnostics)
                return;

            actorBindingDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Rejected {boundary}: actor binding {failure}" +
                (actorBindingDiagnosticCount == MaxActorBindingDiagnostics
                    ? " (further actor-binding diagnostics suppressed)"
                    : string.Empty));
        }

        private void TryDialogueCleanup(
            string boundary,
            Action cleanup)
        {
            try
            {
                cleanup?.Invoke();
            }
            catch (Exception ex)
            {
                LogCleanupFailure(boundary, ex);
            }
        }

        private bool TryDialogueCleanupResult(
            string boundary,
            Func<bool> cleanup)
        {
            try
            {
                return cleanup?.Invoke() == true;
            }
            catch (Exception ex)
            {
                LogCleanupFailure(boundary, ex);
                return false;
            }
        }

        private void LogCleanupFailure(
            string boundary,
            Exception exception)
        {
            if (cleanupDiagnosticCount >= MaxCleanupDiagnostics)
                return;

            cleanupDiagnosticCount++;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Dialogue cleanup failed at {boundary}: " +
                exception.Message +
                (cleanupDiagnosticCount == MaxCleanupDiagnostics
                    ? " (further dialogue-cleanup diagnostics suppressed)"
                    : string.Empty));
        }

        private static bool IsSameActorBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return left != null && right != null &&
                   left.IsSameCurrentAdmissionAs(right);
        }

        private static bool IsSameActorTokenOrCurrentBinding(
            CharacterActorContext left,
            CharacterActorContext right)
        {
            return left != null && right != null &&
                   (ReferenceEquals(left, right) ||
                    left.IsSameCurrentAdmissionAs(right));
        }

        private static bool HasDifferentCurrentActor(
            CharacterActorContext expected)
        {
            return expected != null &&
                   CharacterActorScope.TryGetCurrent(
                       out SteamIdCharacterHandle current,
                       out CharacterHandleFailure _) &&
                   current.SteamId != expected.SteamId;
        }

        private static List<AnswerVisualData> GetVisibleAnswers(
            List<AnswerVisualData> answers)
        {
            var result = new List<AnswerVisualData>();
            var save = MainGame.me?.save;

            for (int i = 0; i < answers.Count && result.Count < 64; i++)
            {
                AnswerVisualData answer = answers[i];
                if (answer == null || string.IsNullOrEmpty(answer.id))
                    continue;

                bool unlocked =
                    answer.id[0] != '@' ||
                    (save?.unlocked_phrases != null &&
                     save.unlocked_phrases.Contains(answer.id));
                bool blacklisted =
                    save?.black_list_of_phrases != null &&
                    save.black_list_of_phrases.Contains(answer.id);

                if (unlocked && !blacklisted)
                    result.Add(answer);
            }

            return result;
        }

        private static AnswerVisualData ReadAnswerVisualData(
            ref MsgReader reader,
            int depth)
        {
            if (depth > 1)
                throw new InvalidOperationException(
                    "Remote dialogue option nesting exceeds the supported depth");

            bool multiple = reader.ReadBool() && depth == 0;
            AnswerVisualData answer = multiple
                ? (AnswerVisualData)new MultipleAnswerVisualData()
                : new AnswerVisualData();

            answer.id = reader.ReadString();
            answer.icon_price = reader.ReadString();
            answer.icon_lock = reader.ReadString();
            answer.icon_reward = reader.ReadString();
            answer.can_be_picked = reader.ReadBool();
            answer.inside_price_is_red = reader.ReadBool();
            answer.price_txt = reader.ReadString();
            answer.icon_price_quality = reader.ReadString();
            answer.icon_reward_quality = reader.ReadString();
            answer.icon_lock_quality = reader.ReadString();
            answer.n_price = reader.ReadInt32();
            answer.n_reward = reader.ReadInt32();
            answer.n_lock = reader.ReadInt32();

            int childCount = reader.ReadByte();
            if (childCount > 32)
                throw new InvalidOperationException(
                    $"Remote dialogue option has invalid child count {childCount}");

            for (int i = 0; i < childCount; i++)
                answer.answer_visual_datas.Add(
                    ReadAnswerVisualData(ref reader, depth + 1));

            return answer;
        }

        private void EnsureDialogueSession(CSteamID advancer)
        {
            if (IsInSyncedDialogue)
                return;

            IsInSyncedDialogue = true;
            if (dialogueInitiator == CSteamID.Nil)
                dialogueInitiator = advancer;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Established implicit synced dialogue session from dialogue advancement");
        }

        /// <summary>
        /// Chooses the local object that says a remote bubble, for the sender the
        /// transport authenticated. Fails closed, and logs one line per refusal.
        ///
        /// A key names a player when its unique id is 0 or its sayAsPlayer flag is
        /// set. Such a line is spoken only by the sender's own avatar, the remote
        /// player object bound to that Steam ID, and is refused when none is bound.
        /// A key that resolves to a player object is accepted only when that object
        /// is the sender's own avatar.
        ///
        /// Any other key is an NPC line. It is refused only when an owned NPC
        /// interaction on this machine names the NPC and belongs to another player
        /// (Patches.NpcInteractionSyncPatches.IsNpcSpeakerOwnedByAnother). Every
        /// other NPC line is ambient: it stays cosmetic and is accepted.
        /// </summary>
        private WorldGameObject ResolveSpeechSpeaker(CSteamID senderID, long uniqueId, string objId, Vector3 position, bool sayAsPlayer)
        {
            WorldGameObject senderAvatar = OnlineCoopManager.Instance?.GetRemotePlayer(senderID);
            if (uniqueId == 0L || sayAsPlayer)
            {
                if (senderAvatar != null) return senderAvatar;
                LogRefusedSpeech(senderID, "player line, and the sender has no bound avatar");
                return null;
            }

            WorldGameObject resolved = NativeWgoIdResolver.TryResolveExactWithoutCustomTag(
                uniqueId, objId, out WorldGameObject exact, out _)
                ? exact
                : null;
            if (resolved == null && senderAvatar != null && senderAvatar.is_player &&
                senderAvatar.unique_id == uniqueId &&
                string.Equals(senderAvatar.obj_id ?? string.Empty,
                    objId ?? string.Empty, StringComparison.Ordinal))
            {
                // Sender avatars are session-owned presentations and can live
                // outside the complete campaign WGO list. Admit only this
                // sender's exact avatar identity; NPCs still require native-ID
                // resolution above.
                resolved = senderAvatar;
            }
            if (resolved == null)
            {
                // Never put unresolved NPC dialogue over the local player's head. A
                // newly spawned NPC may miss one bubble while its registry entry catches
                // up, but assigning that line to a player changes the cutscene's roles.
                CoopMod.Logger.LogWarning($"{LogPrefix} Could not resolve ambient speech speaker uid={uniqueId} obj='{objId}'");
                return null;
            }

            if (resolved.is_player)
            {
                if (!object.ReferenceEquals(resolved, senderAvatar))
                {
                    LogRefusedSpeech(senderID, "line names a player other than the sender");
                    return null;
                }
            }
            else if (Patches.NpcInteractionSyncPatches.IsNpcSpeakerOwnedByAnother(
                         resolved, objId, senderID.m_SteamID))
            {
                LogRefusedSpeech(senderID, "NPC line named by an interaction owned by another player");
                return null;
            }

            return resolved;
        }

        private void LogRefusedSpeech(CSteamID senderID, string reason)
        {
            CoopMod.Logger.LogWarning($"{LogPrefix} Refused ambient speech from {senderID.m_SteamID}: {reason}");
        }

        private void InvokeSay(WorldGameObject speaker, string text, int bubbleType, bool sayAsPlayer)
        {
            EnsureSayMethod();
            if (sayMethod == null) return;

            object bubbleEnum = bubbleTypeEnumType != null ? Enum.ToObject(bubbleTypeEnumType, bubbleType) : null;
            object voiceEnum = voiceIdEnumType != null ? Enum.ToObject(voiceIdEnumType, 0) : null;
            object[] args = new object[7] { text, null, null, bubbleEnum, voiceEnum, sayAsPlayer, null };

            int previousDepth = applyingAmbientSpeechDepth;
            if (applyingAmbientSpeechDepth < int.MaxValue)
                applyingAmbientSpeechDepth++;
            try
            {
                sayMethod.Invoke(speaker, args);
            }
            finally
            {
                applyingAmbientSpeechDepth = previousDepth < 0
                    ? 0
                    : previousDepth;
            }
        }

        private void EnsureSayMethod()
        {
            if (sayMethod != null) return;

            MethodInfo[] methods = typeof(WorldGameObject).GetMethods(BindingFlags.Instance | BindingFlags.Public);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo method = methods[i];
                if (method.Name != "Say") continue;

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length < 7) continue;

                sayMethod = method;
                bubbleTypeEnumType = parameters[3].ParameterType;
                voiceIdEnumType = parameters[4].ParameterType;
                return;
            }
        }

        private static string BuildSpeakerKey(long uniqueId, string objId, Vector3 position, int bubbleType, bool sayAsPlayer)
        {
            string encodedObjId = Convert.ToBase64String(Encoding.UTF8.GetBytes(objId ?? string.Empty));
            return string.Join("|", new[]
            {
                uniqueId.ToString(CultureInfo.InvariantCulture),
                encodedObjId,
                position.x.ToString("R", CultureInfo.InvariantCulture),
                position.y.ToString("R", CultureInfo.InvariantCulture),
                position.z.ToString("R", CultureInfo.InvariantCulture),
                bubbleType.ToString(CultureInfo.InvariantCulture),
                sayAsPlayer ? "1" : "0"
            });
        }

        private static bool TryParseSpeakerKey(string speakerKey, out long uniqueId, out string objId, out Vector3 position, out int bubbleType, out bool sayAsPlayer)
        {
            uniqueId = 0L;
            objId = string.Empty;
            position = Vector3.zero;
            bubbleType = 0;
            sayAsPlayer = false;

            string[] parts = (speakerKey ?? string.Empty).Split('|');
            if (parts.Length == 1)
                return long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uniqueId);

            if (parts.Length < 7) return false;

            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out uniqueId))
                return false;

            try { objId = Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])); }
            catch { objId = string.Empty; }

            float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float x);
            float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float y);
            float.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float z);
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out bubbleType);
            sayAsPlayer = parts[6] == "1";
            position = new Vector3(x, y, z);
            return true;
        }

        private void RecordRecentSpeech(string speakerKey, string text)
        {
            PruneRecentSpeech();
            recentSpeech[BuildSpeechFingerprint(speakerKey, text)] = Time.realtimeSinceStartup;
        }

        private bool WasRecentlySeen(string fingerprint)
        {
            PruneRecentSpeech();
            return recentSpeech.ContainsKey(fingerprint);
        }

        private void PruneRecentSpeech()
        {
            if (recentSpeech.Count == 0) return;

            float cutoff = Time.realtimeSinceStartup - SpeechDuplicateSuppressSeconds;
            var stale = new List<string>();
            foreach (var pair in recentSpeech)
            {
                if (pair.Value < cutoff) stale.Add(pair.Key);
            }

            for (int i = 0; i < stale.Count; i++)
                recentSpeech.Remove(stale[i]);
        }

        private static string BuildSpeechFingerprint(string speakerKey, string text)
        {
            return (speakerKey ?? string.Empty) + "\n" + (text ?? string.Empty);
        }
    }
}
