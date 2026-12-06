using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    public partial class OnlineDialoguePatches
    {
        // Track which bubbles were NOT disappearing before DoAnimations ran.
        // If they become _disappearing=true AFTER DoAnimations, the local player dismissed them.
        private static HashSet<int> bubblesNotDisappearingBefore = new HashSet<int>();
        // DoAnimations clears LazyInput as soon as it sees an advance key. Capture
        // that input in the prefix so keyboard/controller advances are not
        // misclassified as timer-driven dismissals by the postfix.
        private static HashSet<int> bubblesWithAdvanceInputBefore = new HashSet<int>();
        // Bubbles created while applying a remote speech packet are observational.
        // Until the local player joins that scene, dismissing one must not drive the
        // authoritative dialogue forward.
        private static HashSet<int> remotelySynchronizedBubbles = new HashSet<int>();
        // When this game started holding a shared line for the dialogue's owner
        // (KeepHoldingSharedLine), by bubble.
        private static readonly Dictionary<int, float> sharedLineHeldSince = new Dictionary<int, float>();
        private const float SharedLineHoldCapSeconds = 60f;

        // Implemented in OnlineDialoguePatches.SceneRunnerForward.cs, which the
        // source-linked harnesses do not compile; there the call compiles away.
        static partial void TryForwardClickToSceneRunner(
            SpeechBubbleGUI bubble,
            ref bool forwarded);

        // Same file: logs, once per bubble, a click that reached a shared
        // dialogue's bubble but was neither forwarded nor blocked, so the
        // game's own bubble handling took it.
        static partial void ReportUnforwardedSharedClick(
            SpeechBubbleGUI bubble,
            bool actorOwned,
            bool forwardable,
            bool notJoined,
            bool relayedCopy);

        public sealed class SpeechBubblePresentationState
        {
            public CSteamID NameTagOwner = CSteamID.Nil;
            public CharacterActorScope ActorScope;
            public bool ActorOwnedContextualSpeech;
            internal RetainedDialogueRecord RetainedOwnerRecord;
        }

        private static RetainedDialogueRecord CaptureRetainedBubbleOwner(
            DialogueSync dialogueSync)
        {
            if (dialogueSync == null ||
                !CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out CharacterActorContext actor,
                    out CharacterHandleFailure _))
            {
                return null;
            }

            return dialogueSync.CaptureSelectedRetainedBubbleOwner(actor);
        }

        /// <summary>
        /// The actual speech-bubble protection predicate shared by the local
        /// projection scan and the retained owner scan. A bubble is exempted
        /// only when the current selected record, world and actor admission
        /// match its exact native-bubble registration.
        /// </summary>
        internal static bool IsProtectedLocalDialogueBubbleForRecord(
            SpeechBubbleGUI bubble,
            RetainedDialogueRecord retainedRecord,
            CharacterActorContext actor)
        {
            if (ReferenceEquals(bubble, null) ||
                !bubble.gameObject.activeInHierarchy ||
                ContextualSpeechPresentation.IsActorOwnedBubble(bubble) ||
                remotelySynchronizedBubbles.Contains(bubble.GetInstanceID()))
            {
                return false;
            }

            return retainedRecord == null ||
                   DialogueSync.Instance?.IsRetainedBubbleForCurrentRecord(
                       bubble,
                       retainedRecord,
                       actor) != true;
        }

        /// <summary>
        /// BEFORE DoAnimations: record which bubbles are NOT yet disappearing.
        /// DoAnimations is the private method on SpeechBubbleGUI that handles all input
        /// (LazyInput.GetKeyDown(Back), GetKeyDown(Select), AND Input.GetMouseButtonDown(0))
        /// and transitions the bubble through typewriter → hold → disappear phases.
        /// </summary>
        [HarmonyPatch(typeof(SpeechBubbleGUI), "DoAnimations")]
        [HarmonyPrefix]
        public static bool SpeechBubbleGUI_DoAnimations_Prefix(
            SpeechBubbleGUI __instance,
            bool ____disappearing,
            ref float ____hold_time,
            out bool __state)
        {
            // Native disappearance may destroy the bubble (and its registry entry)
            // before our postfix. Retain this invocation's provenance separately.
            __state = ContextualSpeechPresentation.IsActorOwnedBubble(__instance);
            // Only track if we're in online coop
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            // Record that this bubble was NOT disappearing before DoAnimations ran
            if (!____disappearing)
            {
                int instanceId = __instance.GetInstanceID();
                DialogueSync dialogue = DialogueSync.Instance;
                bool forwardable = !__state && dialogue != null &&
                    dialogue.ShouldForwardLocalAdvanceToOwner();
                // A player who has not joined the owner's live scene only
                // watches it: the lines show, but a click neither steps them
                // nor reaches the owner (only participants advance).
                bool notJoined =
                    CutsceneSyncPatches.IsAwaitingLocalParticipation() ||
                    NpcInteractionSyncPatches.IsAwaitingLocalParticipation();
                bool remoteCutsceneObserver = notJoined &&
                    (forwardable || remotelySynchronizedBubbles.Contains(instanceId));
                bool remoteNpcObserver =
                    NpcInteractionSyncPatches.ShouldBlockLocalDialogueInput() &&
                    (!__state || remotelySynchronizedBubbles.Contains(instanceId));
                // One source of lines: a line shown here while another player owns
                // the shared dialogue never ends by this game's own reading timer;
                // only the owner's advance (its click, its timer, or a forwarded
                // click) closes it. A line that ran out here first left this player
                // nothing to read or click while the owner's line was still up
                // (Gerry's dig-up: the dialogue "stopped" on the other screen). A
                // mirrored copy holds until the owner advances, as before; a
                // watched line holds at most SharedLineHoldCapSeconds.
                if (forwardable &&
                    ____hold_time >= 0f && ____hold_time < 0.5f &&
                    (CutsceneSyncPatches.IsRunningLocalMirrorCopy() ||
                     KeepHoldingSharedLine(instanceId)))
                {
                    ____hold_time = 0.5f;
                }
                if (forwardable && !notJoined && HasLocalAdvanceInput())
                {
                    // Any participant may advance shared dialogue, but only the
                    // owner steps it: forward the click and leave the local bubble
                    // to the owner's advance, so no copy runs ahead.
                    bubblesNotDisappearingBefore.Remove(instanceId);
                    bubblesWithAdvanceInputBefore.Remove(instanceId);
                    dialogue.RequestOwnerAdvance(__instance);
                    return false;
                }
                if (!__state && !forwardable && !notJoined && dialogue != null &&
                    HasLocalAdvanceInput())
                {
                    // A participant of a scene another player runs whose
                    // dialogue state lost the owner: its click still goes to
                    // the scene's runner instead of stepping only this copy.
                    bool forwarded = false;
                    TryForwardClickToSceneRunner(__instance, ref forwarded);
                    if (forwarded)
                    {
                        bubblesNotDisappearingBefore.Remove(instanceId);
                        bubblesWithAdvanceInputBefore.Remove(instanceId);
                        return false;
                    }
                }
                if ((remoteCutsceneObserver || remoteNpcObserver) &&
                    HasLocalAdvanceInput())
                {
                    // DoAnimations interprets any click/select/back input as either a
                    // typewriter skip or a dismissal. Skip the method for this input
                    // frame so an observer cannot mutate the bubble at all.
                    bubblesNotDisappearingBefore.Remove(instanceId);
                    bubblesWithAdvanceInputBefore.Remove(instanceId);
                    CoopMod.Logger.LogInfo(
                        "[OnlineDialogue] Blocked input on observed speech bubble until local player joins the cutscene");
                    return false;
                }

                bubblesNotDisappearingBefore.Add(instanceId);
                if (HasLocalAdvanceInput())
                {
                    bubblesWithAdvanceInputBefore.Add(instanceId);
                    ReportUnforwardedSharedClick(__instance, __state, forwardable,
                        notJoined, remotelySynchronizedBubbles.Contains(instanceId));
                }
                else
                {
                    bubblesWithAdvanceInputBefore.Remove(instanceId);
                }
            }

            return true;
        }

        /// <summary>
        /// Whether a watched shared line may keep waiting for the owner's advance:
        /// true for its first SharedLineHoldCapSeconds, so a line whose advance
        /// never arrives still closes.
        /// </summary>
        private static bool KeepHoldingSharedLine(int instanceId)
        {
            float now = Time.realtimeSinceStartup;
            if (!sharedLineHeldSince.TryGetValue(instanceId, out float since))
            {
                if (sharedLineHeldSince.Count >= 64)
                    sharedLineHeldSince.Clear();
                sharedLineHeldSince[instanceId] = now;
                return true;
            }
            return now - since < SharedLineHoldCapSeconds;
        }

        /// <summary>
        /// AFTER DoAnimations: check if the bubble just started disappearing.
        /// If it transitioned from not-disappearing to disappearing during DoAnimations,
        /// it means the LOCAL player advanced the dialogue (via any input method).
        ///
        /// This approach is superior to patching LazyInput.GetKeyDown because:
        /// - It catches mouse clicks (Input.GetMouseButtonDown(0) bypasses LazyInput)
        /// - It only fires when the bubble ACTUALLY dismisses (not on typewriter skip)
        /// - It works for keyboard, gamepad, AND mouse input
        /// </summary>
        [HarmonyPatch(typeof(SpeechBubbleGUI), "DoAnimations")]
        [HarmonyPostfix]
        public static void SpeechBubbleGUI_DoAnimations_Postfix(
            SpeechBubbleGUI __instance,
            bool ____disappearing,
            bool __state)
        {
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            int instanceId = __instance.GetInstanceID();

            if (__state)
            {
                // An interaction hint may finish its own native callback, but must not
                // claim the shared dialogue, broadcast an advance or refresh it.
                bool startedClosing = ____disappearing &&
                    bubblesNotDisappearingBefore.Contains(instanceId);
                bubblesNotDisappearingBefore.Remove(instanceId);
                bubblesWithAdvanceInputBefore.Remove(instanceId);
                if (____disappearing)
                {
                    bool relayedCopy = remotelySynchronizedBubbles.Remove(instanceId);
                    // The speaker closed their own line (click or reading timer):
                    // the copies other players see close with it.
                    if (startedClosing && !relayedCopy)
                        DialogueSync.Instance?.NotifyContextualSpeechClosed(__instance);
                }
                return;
            }

            if (____disappearing)
                sharedLineHeldSince.Remove(instanceId);

            // Check if this bubble just transitioned to disappearing DURING DoAnimations
            if (____disappearing && bubblesNotDisappearingBefore.Remove(instanceId))
            {
                // Only notify if the player actually pressed a button this frame.
                // FlowScript cutscenes auto-dismiss bubbles via timer — those should
                // NOT reset LocalPlayerLastAdvanced, or the remote redirect breaks.
                bool playerPressedButton = bubblesWithAdvanceInputBefore.Remove(instanceId);

                if (playerPressedButton)
                {
                    bool remoteBubble = remotelySynchronizedBubbles.Contains(instanceId);
                    bool remoteCutsceneObserver =
                        remoteBubble &&
                        CutsceneSyncPatches.IsAwaitingLocalParticipation();
                    bool remoteNpcObserver =
                        NpcInteractionSyncPatches.ShouldBlockLocalDialogueInput();
                    if (remoteCutsceneObserver || remoteNpcObserver)
                    {
                        CoopMod.Logger.LogInfo(
                            "[OnlineDialogue] Ignored click on observed speech bubble until local player joins the cutscene");
                    }
                    else
                    {
                        CoopMod.Logger.LogInfo("[OnlineDialogue] Local player dismissed speech bubble — broadcasting advance to remote");
                        DialogueSync.Instance?.NotifyDialogueAdvance();
                    }
                }
                else
                {
                    // The owner's line ended by its reading timer or the script. Observers
                    // running their own copy of the cutscene hold their copy's line until
                    // told, so tell them (without changing who advanced last).
                    if (DialogueSync.Instance?.NotifyOwnerLineEnded(instanceId) != true)
                        CoopMod.Logger.LogInfo("[OnlineDialogue] Bubble auto-dismissed (timer/script) — not broadcasting");
                }
            }
            else if (!____disappearing)
            {
                // Bubble is still alive (e.g., typewriter skip happened but no dismiss)
                // Clean up tracking — will be re-added next frame by prefix
                bubblesNotDisappearingBefore.Remove(instanceId);
                bubblesWithAdvanceInputBefore.Remove(instanceId);
            }
            // A relayed line stays marked as relayed until DestroyBubble
            // forgets it. Unmarked while it faded out, it counted as this
            // player's own open dialogue: a remote scene that ended during the
            // fade kept the watching player's controls locked for good.
        }

        /// <summary>
        /// Route synchronized player speech to whichever player last advanced the
        /// dialogue. This must assign both directions: remotely replayed speech is
        /// initially linked to its sender, which may not be the current owner.
        /// </summary>
        [HarmonyPatch(typeof(SpeechBubbleGUI), "ShowMessage",
            new System.Type[] { typeof(long), typeof(string), typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool), typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool), typeof(SmartSpeechEngine.VoiceID) })]
        [HarmonyPrefix]
        public static bool SpeechBubbleGUI_ShowMessage_Prefix(
            ref long speaker_id,
            ref Transform link,
            string txt,
            SpeechBubbleGUI.SpeechBubbleType type,
            bool is_player,
            out SpeechBubblePresentationState __state)
        {
            __state = new SpeechBubblePresentationState
            {
                ActorOwnedContextualSpeech =
                    ContextualSpeechPresentation.IsActorOwnedMessage(txt, type, is_player)
            };
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;

            if (__state.ActorOwnedContextualSpeech)
                return true;

            var dialogueSync = DialogueSync.Instance;
            __state.RetainedOwnerRecord = CaptureRetainedBubbleOwner(dialogueSync);

            // Native NPC/scene speech already executes inside the actor scope
            // installed by its interaction/cutscene callback. Capture only that
            // exact selected retained lifetime; do not relabel it as relayed.
            if (!is_player)
                return true;

            // A participant (not the owner) advanced the last line: show this
            // player line above that participant, who also answers the next
            // free answer menu. The dialogue's owner does not change.
            if (dialogueSync != null &&
                dialogueSync.TryGetRecentParticipantLineSpeaker(out CSteamID lineSpeaker) &&
                TryRouteToLineSpeaker(onlineCoop, lineSpeaker, ref speaker_id, ref link, __state))
                return true;

            if (dialogueSync == null ||
                !dialogueSync.IsInSyncedDialogue ||
                dialogueSync.LastDialogueAdvancer == CSteamID.Nil)
                return true;

            CharacterActorScope actorScope = null;
            if (!dialogueSync.LocalPlayerLastAdvanced &&
                !dialogueSync.TryEnterRemoteDialoguePresentationActor(
                    dialogueSync.LastDialogueAdvancer,
                    out actorScope))
            {
                return false;
            }
            __state.ActorScope = actorScope;
            if (actorScope != null)
            {
                // The routed actor scope is the provenance for this mirrored
                // player line, even when the callback entered from another
                // scene scope before routing.
                __state.RetainedOwnerRecord = CaptureRetainedBubbleOwner(
                    dialogueSync);
            }

            WorldGameObject owner = dialogueSync.LocalPlayerLastAdvanced
                ? MainGame.me?.player
                : onlineCoop.GetRemotePlayer(dialogueSync.LastDialogueAdvancer);
            CSteamID ownerSteamID = dialogueSync.LocalPlayerLastAdvanced
                ? SteamUser.GetSteamID()
                : dialogueSync.LastDialogueAdvancer;
            bool usedFormationAnchor = onlineCoop.TryGetRedEyeIntroDialogueAnchor(
                ownerSteamID,
                out Transform dialogueAnchor);
            if (!usedFormationAnchor)
                dialogueAnchor = owner?.bubble_pos_tf;
            if (owner != null && dialogueAnchor != null)
            {
                speaker_id = owner.unique_id;
                link = dialogueAnchor;
                __state.NameTagOwner = ownerSteamID;
                CoopMod.Logger.LogInfo(
                    $"[OnlineDialogue] Routed speech bubble to " +
                    $"{(dialogueSync.LocalPlayerLastAdvanced ? "local" : "remote")} " +
                    $"dialogue advancer{(usedFormationAnchor ? " via intro formation anchor" : "")}");
            }
            return true;
        }

        private static bool TryRouteToLineSpeaker(OnlineCoopManager onlineCoop, CSteamID speakerID,
            ref long speakerId, ref Transform link, SpeechBubblePresentationState state)
        {
            bool local = speakerID == SteamUser.GetSteamID();
            WorldGameObject speaker = local
                ? MainGame.me?.player
                : onlineCoop.GetRemotePlayer(speakerID);
            if (speaker == null || !TryGetPlayerDialogueAnchor(onlineCoop, speakerID, out Transform anchor))
                return false;
            speakerId = speaker.unique_id;
            link = anchor;
            state.NameTagOwner = speakerID;
            CoopMod.Logger.LogInfo(
                $"[OnlineDialogue] Routed speech bubble to the {(local ? "local" : "remote")} player who advanced");
            return true;
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), "ShowMessage",
            new System.Type[] { typeof(long), typeof(string), typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool), typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool), typeof(SmartSpeechEngine.VoiceID) })]
        [HarmonyPostfix]
        public static void SpeechBubbleGUI_ShowMessage_Postfix(
            long speaker_id,
            SpeechBubblePresentationState __state,
            bool __runOriginal)
        {
            // A rejected actor/prefix must not relabel a previous bubble sharing
            // this speaker's ID, or let it consume unrelated queued dialogue input.
            if (!__runOriginal) return;
            CSteamID nameTagOwner =
                __state?.NameTagOwner ?? CSteamID.Nil;
            SpeechBubbleGUI bubble = null;
            if (SpeechBubbleGUI.all != null &&
                SpeechBubbleGUI.all.TryGetValue(speaker_id, out bubble) &&
                bubble != null)
            {
                // A reused bubble starts a new line: its hold starts over.
                sharedLineHeldSince.Remove(bubble.GetInstanceID());
                // Register before NotifySpeechBubbleShown can consume a queued
                // shared advance. Incoming speech keeps its admitted sender anchor.
                DialogueSync dialogueSync = DialogueSync.Instance;
                dialogueSync?.RegisterSelectedRetainedBubble(
                    bubble,
                    __state?.RetainedOwnerRecord);
                ContextualSpeechPresentation.Register(
                    bubble, __state?.ActorOwnedContextualSpeech == true);
                if (DialogueSync.IsApplyingAmbientSpeech)
                    remotelySynchronizedBubbles.Add(bubble.GetInstanceID());

                if (nameTagOwner != CSteamID.Nil)
                {
                    OnlineCoopManager.Instance?.SuppressPlayerNameTagForBubble(
                        nameTagOwner,
                        bubble.GetInstanceID());
                }

                NameTagManager.EnsureBelowSpeechBubble(bubble);
                DialogueSync.Instance?.NotifySpeechBubbleShown(bubble);
            }
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), "ShowMessage",
            new System.Type[] { typeof(long), typeof(string), typeof(Transform), typeof(GJCommons.VoidDelegate), typeof(bool), typeof(bool), typeof(SpeechBubbleGUI.SpeechBubbleType), typeof(bool), typeof(SmartSpeechEngine.VoiceID) })]
        [HarmonyFinalizer]
        public static System.Exception SpeechBubbleGUI_ShowMessage_Finalizer(
            System.Exception __exception,
            SpeechBubblePresentationState __state)
        {
            __state?.ActorScope?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.DestroyBubble))]
        [HarmonyPrefix]
        internal static void SpeechBubbleGUI_DestroyBubble_Prefix(
            SpeechBubbleGUI __instance,
            out RetainedDialogueBubbleOwnership.Token __state)
        {
            __state = RetainedDialogueBubbleOwnership.Capture(__instance);
        }

        [HarmonyPatch(typeof(SpeechBubbleGUI), nameof(SpeechBubbleGUI.DestroyBubble))]
        [HarmonyPostfix]
        internal static void SpeechBubbleGUI_DestroyBubble_Postfix(
            SpeechBubbleGUI __instance,
            RetainedDialogueBubbleOwnership.Token __state)
        {
            RetainedDialogueBubbleOwnership.Token currentOwnership =
                RetainedDialogueBubbleOwnership.Capture(__instance);
            if (currentOwnership != null &&
                !ReferenceEquals(currentOwnership, __state))
            {
                // Native destruction re-entered and this exact object now
                // belongs to a successor presentation. Do not let this old
                // postfix clear any ID-keyed or owner-bound successor state.
                return;
            }

            if (__state != null &&
                !RetainedDialogueBubbleOwnership.ForgetExact(
                    __instance,
                    __state))
            {
                currentOwnership =
                    RetainedDialogueBubbleOwnership.Capture(__instance);
                if (currentOwnership != null &&
                    !ReferenceEquals(currentOwnership, __state))
                {
                    return;
                }
            }

            ContextualSpeechPresentation.Forget(__instance);
            if (__instance != null)
            {
                int instanceId = __instance.GetInstanceID();
                bubblesNotDisappearingBefore.Remove(instanceId);
                bubblesWithAdvanceInputBefore.Remove(instanceId);
                remotelySynchronizedBubbles.Remove(instanceId);
            }

            DialogueSync dialogueSync = DialogueSync.Instance;
            if (__state != null)
            {
                dialogueSync?.NotifySpeechBubbleDestroyed(
                    __instance,
                    __state.Record);
            }
            else
            {
                dialogueSync?.NotifySpeechBubbleDestroyed(__instance);
            }

            if (__instance != null)
            {
                int instanceId = __instance.GetInstanceID();
                OnlineCoopManager.Instance?.RestorePlayerNameTagForBubble(
                    instanceId);
                currentOwnership =
                    RetainedDialogueBubbleOwnership.Capture(__instance);
                if (currentOwnership != null &&
                    !ReferenceEquals(currentOwnership, __state))
                {
                    return;
                }
            }

            NameTagManager.RestoreDefaultRenderDepthIfNoSpeechBubbles();
            currentOwnership =
                RetainedDialogueBubbleOwnership.Capture(__instance);
            if (currentOwnership != null &&
                !ReferenceEquals(currentOwnership, __state))
            {
                return;
            }
        }

    }
}
